using System.Security.Authentication;
using System.Text;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper.Common.Encryption;
using KN.KloudIdentity.Mapper.Domain;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.Domain.Authentication;
using KN.KloudIdentity.Mapper.Domain.Mapping;
using KN.KloudIdentity.Mapper.Infrastructure.ExternalAPICalls.Abstractions;
using KN.KloudIdentity.Mapper.Utils;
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
    private const string SchemaUrnPrefix = "urn:kn:ki:schema:";
    private const int MaxLoggedBodyLength = 500;
    private const int KioskSuspendedStatus = 1; // 0 = Active, 1 = Suspended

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

        return jPayload;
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

    /// <summary>
    /// Sends the update, with one Kiosk-specific change for suspend / deprovision requests: when the payload has
    /// <c>status</c> = 1 (suspended) and <c>groupID</c> = 0, <c>groupID</c> is sent as JSON null. An unassigned user
    /// has no group, the mapper turns the empty value into 0, and Kiosk rejects that with "Invalid GroupID!".
    /// A payload with any other status, or a non-zero groupID, is sent as it is.
    /// </summary>
    public override async Task UpdateAsync(
        dynamic payload,
        Core2EnterpriseUser resource,
        string appId,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        JObject jPayload = payload as JObject ?? JObject.FromObject(payload);

        if (IsSuspendedWithoutGroup(jPayload))
        {
            // Copy first: the caller's payload object is left unchanged.
            jPayload = (JObject)jPayload.DeepClone();
            // The property already exists (IsSuspendedWithoutGroup found it), so its own spelling is kept.
            jPayload.Property(AppConstant.AsnbKioskGroupIdFieldName, StringComparison.OrdinalIgnoreCase)!.Value =
                JValue.CreateNull();

            Log.Information(
                "[ASNBKioskIntegration] Suspend/deprovision update: {GroupField} 0 sent as null for resource {ResourceId}. AppId: {AppId}, CorrelationID: {CorrelationID}",
                AppConstant.AsnbKioskGroupIdFieldName, resource.Identifier, appId, correlationId);
        }

        await base.UpdateAsync(jPayload, resource, appId, appConfig, actionStep, correlationId, cancellationToken);
    }

    private static bool IsSuspendedWithoutGroup(JObject payload) =>
        IsInteger(payload.GetValue(AppConstant.AsnbKioskStatusFieldName, StringComparison.OrdinalIgnoreCase),
            KioskSuspendedStatus)
        && IsInteger(payload.GetValue(AppConstant.AsnbKioskGroupIdFieldName, StringComparison.OrdinalIgnoreCase), 0);

    private static bool IsInteger(JToken? token, long expected) =>
        token is { Type: JTokenType.Integer } && token.Value<long>() == expected;

    /// <summary>
    /// The Kiosk API has no get-by-id endpoint, only GetAllUsers. The configured GET endpoint is called and the
    /// user whose <c>login</c> equals the SCIM identifier is picked from <c>result.kmsUserList</c>.
    /// </summary>
    public override async Task<Core2EnterpriseUser> GetAsync(
        string identifier,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actionStep);

        if (string.IsNullOrWhiteSpace(identifier))
            throw new ArgumentException($"Identifier is null or empty. AppId: {appConfig.AppId}", nameof(identifier));

        if (string.IsNullOrWhiteSpace(actionStep.EndPoint))
            throw new ArgumentException("ActionStep endpoint must be provided for GET operation.", nameof(actionStep));

        var client = await CreateHttpClientAsync(appConfig, SCIMDirections.Outbound, cancellationToken);
        using var response = await client.GetAsync(actionStep.EndPoint, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            Log.Error(
                "[ASNBKioskIntegration] GetAllUsers failed. Identifier: {Identifier}, AppId: {AppId}, CorrelationID: {CorrelationID}, StatusCode: {StatusCode}, Response: {ResponseBody}",
                identifier, appConfig.AppId, correlationId, response.StatusCode,
                body.Length <= MaxLoggedBodyLength ? body : body[..MaxLoggedBodyLength] + "...(truncated)");
            // The body is left out of the exception: this endpoint returns the whole user list.
            throw new HttpRequestException($"GET user failed: {response.StatusCode}");
        }

        JObject json;
        try
        {
            json = JObject.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Kiosk GetAllUsers response was not valid JSON for app {appConfig.AppId}.", ex);
        }

        // "result" is a JSON null (not a C# null) in Kiosk error replies, so it must be tested as an object.
        if ((json["result"] as JObject)?[AppConstant.AsnbKioskUserListFieldName] is not JArray users)
            throw new InvalidOperationException(
                $"Kiosk GetAllUsers response has no result.kmsUserList for app {appConfig.AppId}.");

        var match = users.OfType<JObject>().FirstOrDefault(u =>
            string.Equals(u[AppConstant.AsnbKioskLoginFieldName]?.ToString()?.Trim(), identifier.Trim(), StringComparison.OrdinalIgnoreCase));

        if (match == null)
        {
            Log.Information(
                "[ASNBKioskIntegration] No Kiosk user with login {Identifier} among {Count} users. AppId: {AppId}, CorrelationID: {CorrelationID}",
                identifier, users.Count, appConfig.AppId, correlationId);
            throw new Common.Exceptions.NotFoundException($"User not found with identifier: {identifier}");
        }

        var login = match[AppConstant.AsnbKioskLoginFieldName]!.ToString();
        return new Core2EnterpriseUser
        {
            Identifier = identifier,
            UserName = login
        };
    }

    private static string BuildAuthUrl(string getEndpoint)
    {
        var uri = new Uri(getEndpoint);
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        var apiIndex = Array.FindIndex(
            segments,
            s => s.Equals(AppConstant.AsnbKioskApiPathSegment, StringComparison.OrdinalIgnoreCase));

        if (apiIndex < 0)
            throw new InvalidOperationException(
                $"Cannot derive ASNB auth URL: '/api' segment not found in endpoint '{getEndpoint}'.");

        var basePath = string.Join("/", segments.Take(apiIndex + 1));
        return $"{uri.Scheme}://{uri.Authority}/{basePath}{AppConstant.AsnbKioskTokenAuthPath}";
    }
}
