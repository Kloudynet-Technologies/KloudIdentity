using System.Security.Authentication;
using System.Text;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper.Common.Encryption;
using KN.KloudIdentity.Mapper.Common.Exceptions;
using KN.KloudIdentity.Mapper.Domain;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.Domain.Authentication;
using KN.KloudIdentity.Mapper.Domain.Mapping;
using KN.KloudIdentity.Mapper.Infrastructure.ExternalAPICalls.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.SCIM;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace KN.KloudIdentity.Mapper.MapperCore;

public class ASNBKioskIntegration : RESTIntegrationV4
{
    private readonly ISecretManager _secretManager;
    private readonly AppSettings _appSettings;
    private const string TokenAuthPath = "/TokenAuth/Authenticate";
    private const string SchemaUrnPrefix = "urn:kn:ki:schema:";
    private const string KioskLoginField = "login";

    public ASNBKioskIntegration(
        IAuthContext authContext,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IKloudIdentityLogger logger,
        IOptions<AppSettings> appSettings,
        ISecretManager secretManager)
        : base(authContext, httpClientFactory, configuration, logger, appSettings)
    {
        _secretManager = secretManager;
        _appSettings = appSettings.Value;
        IntegrationMethod = IntegrationMethods.REST;
    }

    public override async Task<dynamic> GetAuthenticationAsync(
        AppConfig config,
        SCIMDirections direction = SCIMDirections.Outbound,
        CancellationToken cancellationToken = default,
        params dynamic[] args)
    {
        //Locate the Basic auth step and extract credentials
        var basicStep = config.AuthenticationFlow?.Steps
            .FirstOrDefault(s => s.AuthenticationMethod == AuthenticationMethods.Basic)
            ?? throw new AuthenticationException(
                $"No Basic authentication step found in flow for app {config.AppId}.");

        var auth = JsonConvert.DeserializeObject<BasicAuthentication>(
            basicStep.AuthenticationDetails.ToString())
            ?? throw new AuthenticationException(
                $"Failed to deserialize BasicAuthentication details for app {config.AppId}.");

        if (string.IsNullOrWhiteSpace(auth.KeyVaultReference))
            throw new AuthenticationException($"BasicAuthentication.KeyVaultReference is required for app {config.AppId}.");

        if (auth.EncryptedData?.IV == null)
            throw new AuthenticationException(
                $"BasicAuthentication.EncryptedData.IV is required for app {config.AppId}.");

        var encryptedPassword = await _secretManager.GetSecretAsync(auth.KeyVaultReference);
        var password = EncryptionHelper.Decrypt(
            encryptedPassword,
            _appSettings.EncryptionKey,
            auth.EncryptedData.IV);

        // Derive ASNB auth URL from any configured User action step endpoint.
        // Prefer GET (most stable URL shape), fall back to any other User action.
        // This prevents failure when the app is configured with only CREATE actions.
        var getEndpoint = config.Actions?
            .Where(a => a.ActionTarget == ActionTargets.USER)
            .OrderBy(a => a.ActionName == ActionNames.GET ? 0 : 1)
            .SelectMany(a => a.ActionSteps ?? Enumerable.Empty<ActionStep>())
            .Select(s => s.EndPoint)
            .FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));

        if (string.IsNullOrWhiteSpace(getEndpoint))
            throw new InvalidOperationException(
                $"No User action step endpoint configured for app {config.AppId}. Cannot derive ASNB auth URL.");

        var authUrl = BuildAuthUrl(getEndpoint);

        // POST credentials to ASNB auth endpoint
        using var authClient = _httpClientFactory.CreateClient();

        var requestBody = JsonConvert.SerializeObject(new
        {
            userNameOrEmailAddress = auth.Username,
            password
        });

        using var httpContent = new StringContent(requestBody, Encoding.UTF8, "application/json");
        var response = await authClient.PostAsync(authUrl, httpContent, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new AuthenticationException(
                $"ASNB Kiosk auth HTTP call failed for app {config.AppId}. " +
                $"StatusCode: {response.StatusCode}, Body: {responseBody}");

        // Parse and validate the token
        JObject responseJson;
        try
        {
            responseJson = JObject.Parse(responseBody);
        }
        catch (JsonException ex)
        {
            throw new AuthenticationException(
                $"ASNB Kiosk auth response was not valid JSON for app {config.AppId}. Body: {responseBody}",
                ex);
        }

        if (responseJson["success"]?.Value<bool>() != true)
        {
            var error = responseJson["error"]?.ToString() ?? "Unknown error";
            throw new AuthenticationException(
                $"ASNB Kiosk authentication failed for app {config.AppId}: {error}");
        }

        var accessToken = responseJson["result"]?["accessToken"]?.ToString();
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new AuthenticationException(
                $"ASNB Kiosk auth response missing accessToken for app {config.AppId}.");

        Log.Information("ASNB Kiosk auth token acquired successfully for app {AppId}", config.AppId);

        return new Dictionary<int, string> { [basicStep.StepOrder] = accessToken };
    }

    /// <summary>
    /// The Kiosk API has no "get one user" endpoint: the configured GET step returns every user
    /// (<c>result.kmsUserList</c>). The user is found by matching <c>login</c> to the identifier,
    /// ignoring case; no match throws <see cref="NotFoundException"/>.
    /// </summary>
    public override async Task<Core2EnterpriseUser> GetAsync(
        string identifier,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        if (actionStep == null)
            throw new ArgumentNullException(nameof(actionStep));

        if (string.IsNullOrWhiteSpace(actionStep.EndPoint))
            throw new ArgumentException("ActionStep endpoint must be provided for GET operation.");

        if (string.IsNullOrWhiteSpace(identifier))
            throw new ArgumentException("Identifier must be provided for GET operation.", nameof(identifier));

        var client = await CreateHttpClientAsync(appConfig, SCIMDirections.Outbound, cancellationToken);
        var response = await client.GetAsync(actionStep.EndPoint, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            Log.Error(
                "[ASNBKioskIntegration] GET all users failed. AppId: {AppId}, CorrelationID: {CorrelationID}, StatusCode: {StatusCode}, Response: {ResponseBody}",
                appConfig.AppId, correlationId, response.StatusCode, content);

            throw new HttpRequestException($"GET user failed: {response.StatusCode} - {content}");
        }

        JObject responseJson;
        try
        {
            responseJson = JObject.Parse(content);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"ASNB Kiosk GET all users response was not valid JSON for app {appConfig.AppId}.", ex);
        }

        if (responseJson["success"]?.Value<bool>() == false)
        {
            throw new HttpRequestException(
                $"GET user failed: ASNB Kiosk reported an error for app {appConfig.AppId}: {responseJson["error"]}");
        }

        if (responseJson["result"]?["kmsUserList"] is not JArray users)
        {
            throw new InvalidOperationException(
                $"ASNB Kiosk GET all users response has no result.kmsUserList for app {appConfig.AppId}.");
        }

        var matches = users
            .OfType<JObject>()
            .Where(u => string.Equals(u["login"]?.ToString(), identifier, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            Log.Information(
                "[ASNBKioskIntegration] User {Identifier} not found in {Count} Kiosk users. AppId: {AppId}, CorrelationID: {CorrelationID}",
                identifier, users.Count, appConfig.AppId, correlationId);

            throw new NotFoundException($"User not found with identifier: {identifier}");
        }

        if (matches.Count > 1)
        {
            Log.Warning(
                "[ASNBKioskIntegration] {Count} Kiosk users share login {Identifier}; using the first. AppId: {AppId}, CorrelationID: {CorrelationID}",
                matches.Count, identifier, appConfig.AppId, correlationId);
        }

        var login = matches[0]["login"]!.ToString();

        return new Core2EnterpriseUser
        {
            Identifier = login,
            UserName = login
        };
    }

    /// <summary>
    /// Builds the payload via the standard mapping pipeline, then applies the Kiosk-specific
    /// active/status inversion (see <see cref="ApplyKioskStatus"/>).
    /// </summary>
    public override async Task<dynamic> MapAndPreparePayloadAsync(
        IList<AttributeSchema> schema,
        Core2EnterpriseUser resource,
        CancellationToken cancellationToken = default)
    {
        var payload = await base.MapAndPreparePayloadAsync(schema, resource, cancellationToken);
        JObject jPayload = payload as JObject ?? JObject.FromObject(payload);

        ApplyKioskStatus(jPayload, schema, resource);
        ApplyKioskLogin(jPayload, resource);

        return jPayload;
    }

    /// <summary>
    /// A PATCH only carries the attributes that changed, so on an update <c>userName</c> is usually empty
    /// and the mapped <c>login</c> comes out missing. The Kiosk identifier is the login (set at create),
    /// so it is used as the login when the payload has none.
    /// A create always has a <c>userName</c>, so it is never touched here (its Identifier is a placeholder).
    /// </summary>
    private static void ApplyKioskLogin(JObject jPayload, Core2EnterpriseUser resource)
    {
        if (!string.IsNullOrWhiteSpace(resource.UserName) || string.IsNullOrWhiteSpace(resource.Identifier))
            return;

        var existing = jPayload.Property(KioskLoginField, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(existing?.Value?.ToString()))
            return;

        jPayload[existing?.Name ?? KioskLoginField] = resource.Identifier;

        Log.Information(
            "[ASNBKioskIntegration] No login in the payload; using Identifier '{Login}' as login.",
            resource.Identifier);
    }

    /// <summary>
    /// Entra sends active=true, but the Kiosk app expects 0 = Active and 1 = Suspended.
    /// The destination field is taken from the schema entry whose source is <c>active</c>;
    /// its schema URN prefix is stripped (urn:kn:ki:schema:status -> status).
    /// </summary>
    private static void ApplyKioskStatus(JObject jPayload, IList<AttributeSchema> schema, Core2EnterpriseUser resource)
    {
        var activeField = schema
            .FirstOrDefault(s => string.Equals(s.SourceValue?.Trim(), "active", StringComparison.OrdinalIgnoreCase))
            ?.DestinationField;

        if (string.IsNullOrWhiteSpace(activeField))
        {
            Log.Warning(
                "[ASNBKioskIntegration] No schema attribute mapped from 'active'; skipping status inversion for resource {ResourceId}.",
                resource.Identifier);
            return;
        }

        // Kiosk: 0 = Active, 1 = Suspended (inverse of Entra's boolean).
        var kioskStatus = resource.Active ? 0 : 1;
        // The mapped destination is a schema URN (urn:kn:ki:schema:status); strip the prefix to get "status".
        string urnPrefix = SchemaUrnPrefix;
        string statusField = activeField.StartsWith(urnPrefix, StringComparison.OrdinalIgnoreCase)
            ? activeField.Remove(0, urnPrefix.Length)
            : activeField;

        if (!string.Equals(activeField, statusField, StringComparison.Ordinal))
            jPayload.Remove(activeField);

        jPayload[statusField] = kioskStatus;

        Log.Information(
            "[ASNBKioskIntegration] Mapped Active={Active} (from '{Field}') to '{StatusField}'={Status} for resource {ResourceId}.",
            resource.Active, activeField, statusField, kioskStatus, resource.Identifier);
    }

    private static string BuildAuthUrl(string getEndpoint)
    {
        var uri = new Uri(getEndpoint);
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        var apiIndex = Array.FindIndex(
            segments,
            s => s.Equals("api", StringComparison.OrdinalIgnoreCase));

        if (apiIndex < 0)
            throw new InvalidOperationException(
                $"Cannot derive ASNB auth URL: '/api' segment not found in endpoint '{getEndpoint}'.");

        var basePath = string.Join("/", segments.Take(apiIndex + 1));
        return $"{uri.Scheme}://{uri.Authority}/{basePath}{TokenAuthPath}";
    }
}
