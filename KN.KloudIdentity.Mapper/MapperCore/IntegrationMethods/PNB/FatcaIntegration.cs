using KN.KI.LogAggregator.Library;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper.Common;
using KN.KloudIdentity.Mapper.Common.Exceptions;
using KN.KloudIdentity.Mapper.Domain;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.Domain.Mapping;
using KN.KloudIdentity.Mapper.MapperCore.User;
using KN.KloudIdentity.Mapper.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.SCIM;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace KN.KloudIdentity.Mapper.MapperCore;

/// <summary>
/// FATCA user management (Keycloak-backed) REST integration, routed by AppId through
/// <para>
/// FATCA differs from the generic <see cref="RESTIntegrationV4"/> flow: get user is a POST search returning
/// <c>data[]</c>; create, update details and update roles share one endpoint selected by the body's
/// <c>action</c>; disable / enable / delete are <c>initiateUserAccessRequest/{username}/{ACTION}</c> calls that
/// need the user's <c>agentCode</c> and <c>branchId</c>; and failures can arrive as HTTP 200 with
/// <c>status: false</c>. Disable and Enable are called internally (soft delete, unassign, reassign) and are
/// not configured as action steps.
/// </para>
/// One instance serves one SCIM request (DI-scoped), so instance fields hold per-request state.
/// See <c>.github/prompts/plan-190-fatca-integration.md</c> (issue #190).
/// </summary>
public class FatcaIntegration : RESTIntegrationV4
{
    // Destination prefix of mapping rows, as stripped by JSONParserUtilV2.
    private const string SchemaUrnPrefix = "urn:kn:ki:schema:";

    // Mapping rows with this source only tell GetIDValue where the id is in the create reply.
    private const string IdentifierSourceValue = "Identifier";

    // Records which attributes the current PATCH targets (filled by UpdateUserV4), so that an attribute left
    // out of the PATCH can be told apart from one set to false / empty. Used from Phase 4 on.
    private readonly IPatchOperationContext _patchOperationContext;
    private readonly AppSettings _settings;

    // Per-request cache of the FATCA user record, so getUsers is called at most once per request.
    private JObject? _fatcaUser;

    // UpdateUserV4 calls UpdateAsync once per EDIT step: access (active) is handled on the first call that
    // succeeds (a failed attempt is retried by the next step), and after a disable the remaining EDIT steps are skipped.
    private bool _accessHandled;
    private bool _skipRemainingEditSteps;

    // Set when a create found the user already in FATCA and updated it instead; later CREATE steps are skipped.
    private bool _existingUserHandled;

    public FatcaIntegration(
        IAuthContext authContext,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IKloudIdentityLogger logger,
        IOptions<AppSettings> appSettings,
        IPatchOperationContext patchOperationContext)
        : base(authContext, httpClientFactory, configuration, logger, appSettings)
    {
        _patchOperationContext = patchOperationContext;
        _settings = appSettings.Value;
        IntegrationMethod = IntegrationMethods.REST;
    }

    #region Payload mapping

    /// <summary>
    /// Builds the payload with the standard mapping pipeline, with two FATCA-specific changes:
    /// <list type="bullet">
    /// <item><c>Identifier</c> rows (e.g. <c>Identifier → data.username</c> on the CREATE step) are left out of the
    /// request body. They only tell <c>GetIDValue</c> where the id is in the reply, and the base builder would
    /// otherwise send them as a <c>"data.username"</c> key.</item>
    /// <item>A row whose destination is <c>roles</c> becomes a string array of the user's distinct
    /// appRoleAssignment values (<see cref="Core2UserBase.Roles"/>). The base builder cannot convert the role
    /// list to a scalar. When the user has no role values the key is left out: an empty <c>roles</c> array is
    /// never sent.</item>
    /// </list>
    /// </summary>
    public override async Task<dynamic> MapAndPreparePayloadAsync(
        IList<AttributeSchema> schema,
        Core2EnterpriseUser resource,
        CancellationToken cancellationToken = default)
    {
        var rows = schema ?? [];
        var mapsRoles = rows.Any(IsRolesRow);

        var baseRows = rows
            .Where(r => !IsIdentifierRow(r) && !IsRolesRow(r))
            .ToList();

        var payload = await base.MapAndPreparePayloadAsync(baseRows, resource, cancellationToken);
        JObject jPayload = payload as JObject ?? JObject.FromObject(payload);

        if (mapsRoles)
        {
            var roles = GetRoleValues(resource);
            if (roles.Count > 0)
            {
                jPayload[AppConstant.FatcaRolesFieldName] = new JArray(roles);
            }
            else
            {
                Log.Information(
                    "[FatcaIntegration] No role values for resource {ResourceId}; 'roles' left out of the payload.",
                    resource.Identifier);
            }
        }

        return jPayload;
    }

    /// <summary>Distinct, non-empty appRoleAssignment values of the user, in their original order.</summary>
    protected static List<string> GetRoleValues(Core2EnterpriseUser resource) =>
        resource.Roles?
            .Select(r => r?.Value?.Trim())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

    /// <summary>Destination field of a mapping row without the schema URN prefix (e.g. <c>roles</c>).</summary>
    protected static string GetDestinationName(AttributeSchema row)
    {
        var destination = row.DestinationField ?? string.Empty;
        return destination.StartsWith(SchemaUrnPrefix, StringComparison.OrdinalIgnoreCase)
            ? destination[SchemaUrnPrefix.Length..]
            : destination;
    }

    private static bool IsIdentifierRow(AttributeSchema row) =>
        row.MappingType != MappingTypes.Constant
        && string.Equals(row.SourceValue?.Trim(), IdentifierSourceValue, StringComparison.OrdinalIgnoreCase);

    private static bool IsRolesRow(AttributeSchema row) =>
        row.MappingType != MappingTypes.Constant
        && string.Equals(GetDestinationName(row), AppConstant.FatcaRolesFieldName, StringComparison.OrdinalIgnoreCase);

    #endregion

    #region Create user

    /// <summary>
    /// Creates the user, looking them up first (as <c>TungstenAPEssentialsIntegration</c> does), so a user who is
    /// already in FATCA is not created twice:
    /// <list type="bullet">
    /// <item>Not in FATCA: <c>CREATE_USER</c>. The identifier is read from the reply (<c>data.username</c>).</item>
    /// <item>Already in FATCA: <c>ENABLE_USER</c> when inactive, then every EDIT step with the create payload's
    /// values (<c>UPDATE_USER</c>, <c>UPDATE_USER_ROLE</c>). The identifier is FATCA's username.</item>
    /// </list>
    /// A lookup failure other than "not found" fails the create: the user is never created blindly.
    /// </summary>
    public override async Task<Core2EnterpriseUser?> ProvisionAsync(
        dynamic payload,
        string appId,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actionStep);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionStep.EndPoint);

        if (_existingUserHandled)
        {
            Log.Information(
                "[FatcaIntegration] User already existed and was updated; CREATE step {StepOrder} skipped. AppId: {AppId}, CorrelationID: {CorrelationID}",
                actionStep.StepOrder, appId, correlationId);
            return null;
        }

        JObject source = payload as JObject ?? JObject.FromObject((object)payload);
        var jPayload = (JObject)source.DeepClone();

        var username = jPayload.Value<string>(AppConstant.FatcaUsernameFieldName)?.Trim();
        if (string.IsNullOrWhiteSpace(username))
            throw new InvalidOperationException(
                $"The FATCA create payload has no '{AppConstant.FatcaUsernameFieldName}'; map one on the CREATE step. AppId: {appId}");

        // Only the first CREATE step creates the account (and returns the id); a later one is sent as it is.
        if (!IsFirstCreateStep(appConfig, actionStep))
        {
            await SendFatcaAsync(jPayload, username, appConfig, actionStep, correlationId, cancellationToken);
            return null;
        }

        JObject existing;
        try
        {
            existing = await FindFatcaUserAsync(username, appConfig, GetGetStep(appConfig), correlationId,
                cancellationToken);
        }
        catch (NotFoundException)
        {
            return await CreateNewUserAsync(jPayload, username, appConfig, actionStep, correlationId,
                cancellationToken);
        }

        return await UpdateExistingUserAsync(jPayload, existing, appConfig, correlationId, cancellationToken);
    }

    private async Task<Core2EnterpriseUser> CreateNewUserAsync(JObject payload, string username, AppConfig appConfig,
        ActionStep createStep, string correlationId, CancellationToken cancellationToken)
    {
        var reply = await SendFatcaAsync(payload, username, appConfig, createStep, correlationId, cancellationToken);

        string? id;
        var identifierRow = (createStep.UserAttributeSchemas ?? []).FirstOrDefault(IsIdentifierRow);
        if (identifierRow != null)
        {
            id = reply.SelectToken(GetDestinationName(identifierRow))?.ToString();
        }
        else
        {
            Log.Warning(
                "[FatcaIntegration] No Identifier row on CREATE step {StepOrder}; reading data.username from the reply. AppId: {AppId}, CorrelationID: {CorrelationID}",
                createStep.StepOrder, appConfig.AppId, correlationId);
            id = reply.SelectToken($"data.{AppConstant.FatcaUsernameFieldName}")
                ?.Value<string>();
        }

          if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException(
                $"FATCA CREATE_USER reply has no username for the new user. AppId: {appConfig.AppId}");
                
        Log.Information(
            "[FatcaIntegration] User created in FATCA. Identifier: {Identifier}, AppId: {AppId}, CorrelationID: {CorrelationID}",
            id, appConfig.AppId, correlationId);

        _ = CreateLogAsync(appConfig.AppId,
            "Create User",
            $"User created successfully for ID {id}",
            LogType.Provision,
            LogSeverities.Information,
            correlationId);

        return new Core2EnterpriseUser { Identifier = id };
    }

    /// <summary>
    /// The user is already in FATCA: enable them if inactive, then send every EDIT step with the values of the
    /// create payload. The EDIT step mappings decide which fields go into each body; constants (the step's
    /// <c>action</c>) come from the step itself.
    /// </summary>
    private async Task<Core2EnterpriseUser> UpdateExistingUserAsync(JObject payload, JObject existing,
        AppConfig appConfig, string correlationId, CancellationToken cancellationToken)
    {
        var existingUsername = existing.Value<string>(AppConstant.FatcaUsernameFieldName)!;

        Log.Information(
            "[FatcaIntegration] User {Username} already exists in FATCA; updating instead of creating. AppId: {AppId}, CorrelationID: {CorrelationID}",
            existingUsername, appConfig.AppId, correlationId);

        if (existing[AppConstant.FatcaIsActiveFieldName] is { Type: JTokenType.Boolean } isActive
            && !isActive.Value<bool>())
        {
            await ChangeAccessAsync(existingUsername, AppConstant.FatcaActionEnableUser, appConfig, correlationId,
                cancellationToken: cancellationToken);
        }

        var editSteps = appConfig.Actions?
            .Where(a => a is { ActionTarget: ActionTargets.USER, ActionName: ActionNames.EDIT })
            .SelectMany(a => a.ActionSteps ?? [])
            .OrderBy(s => s.StepOrder)
            .ToList() ?? [];

        if (editSteps.Count == 0)
        {
            Log.Warning(
                "[FatcaIntegration] No EDIT steps configured; existing user {Username} is linked without an update. AppId: {AppId}, CorrelationID: {CorrelationID}",
                existingUsername, appConfig.AppId, correlationId);
        }

        foreach (var editStep in editSteps)
        {
            var rows = (editStep.UserAttributeSchemas ?? []).ToList();
            var body = new JObject();

            foreach (var row in rows.Where(r => r.MappingType == MappingTypes.Constant))
                body[GetDestinationName(row)] = row.SourceValue;

            // Only fields the create payload has; roles are present only when non-empty (MapAndPreparePayloadAsync).
            var dataFields = rows.Where(IsUserDataRow)
                .Select(GetDestinationName)
                .Where(payload.ContainsKey)
                .ToList();

            if (dataFields.Count == 0)
            {
                Log.Information(
                    "[FatcaIntegration] Create payload has no value for EDIT step {StepOrder}; step skipped for existing user {Username}. AppId: {AppId}, CorrelationID: {CorrelationID}",
                    editStep.StepOrder, existingUsername, appConfig.AppId, correlationId);
                continue;
            }

            foreach (var field in dataFields)
                body[field] = payload[field]!.DeepClone();

            body[AppConstant.FatcaUsernameFieldName] = existingUsername;

            // Same optional-step handling as UpdateUserV4 / CreateUserV4: an optional step's failure is logged and the
            // remaining steps still run; a mandatory step's failure aborts the create.
            try
            {
                await SendFatcaAsync(body, existingUsername, appConfig, editStep, correlationId, cancellationToken);
            }
            catch (Exception ex) when (editStep.IsMandatory == false)
            {
                Log.Warning(ex,
                    "[FatcaIntegration] Optional EDIT step {StepOrder} failed for existing user {Username} and was skipped. AppId: {AppId}, CorrelationID: {CorrelationID}",
                    editStep.StepOrder, existingUsername, appConfig.AppId, correlationId);
            }
        }

        _existingUserHandled = true;

        _ = CreateLogAsync(appConfig.AppId,
            "Create User",
            $"User already existed for ID {existingUsername}; updated instead of created",
            LogType.Provision,
            LogSeverities.Information,
            correlationId);

        return new Core2EnterpriseUser { Identifier = existingUsername };
    }

    #endregion

    #region Get user

    /// <summary>
    /// FATCA has no get-by-id endpoint: the GET step is a POST search (<c>{ "username": "..." }</c>) returning
    /// <c>data[]</c>. The user whose <c>username</c> equals the identifier (ignoring case) is picked from it.
    /// </summary>
    public override async Task<Core2EnterpriseUser> GetAsync(
        string identifier,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actionStep);

        var user = await FindFatcaUserAsync(identifier, appConfig, actionStep, correlationId, cancellationToken);

        _ = CreateLogAsync(appConfig.AppId,
            "Get User",
            $"User retrieved successfully for the id {identifier}",
            LogType.Read,
            LogSeverities.Information,
            correlationId);

        return new Core2EnterpriseUser
        {
   
            Identifier = identifier,
            UserName = user.Value<string>(AppConstant.FatcaUsernameFieldName) ?? identifier,       
            Active = user[AppConstant.FatcaIsActiveFieldName] is not { Type: JTokenType.Boolean } isActive || isActive.Value<bool>()
        };
    }

    /// <summary>
    /// Looks the user up with the GET step (POST <c>{ "username": username }</c>) and returns the
    /// <c>data[]</c> entry whose <c>username</c> equals <paramref name="username"/>, ignoring case.
    /// The result is cached for the rest of the request.
    /// </summary>
    /// <exception cref="ArgumentException">The username is empty. FATCA returns every user for an empty
    /// username, so the call is never made.</exception>
    /// <exception cref="NotFoundException">No entry matches exactly.</exception>
    protected virtual async Task<JObject> FindFatcaUserAsync(
        string username,
        AppConfig appConfig,
        ActionStep getStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException(
                $"FATCA username is empty; getUsers is not called with an empty username. AppId: {appConfig.AppId}",
                nameof(username));

        ArgumentNullException.ThrowIfNull(getStep);

        if (string.IsNullOrWhiteSpace(getStep.EndPoint))
            throw new ArgumentException("GET action step endpoint must be provided for the FATCA user lookup.",
                nameof(getStep));

        var requested = username.Trim();

        if (_fatcaUser != null && IsSameUsername(_fatcaUser, requested))
            return _fatcaUser;

        var client = await CreateHttpClientAsync(appConfig, SCIMDirections.Outbound, cancellationToken);
        var body = new JObject { [AppConstant.FatcaUsernameFieldName] = requested };
        var content = PrepareHttpContent(body, GetContentType(appConfig.AppId));

        using var request = new HttpRequestMessage(HttpMethod.Post, getStep.EndPoint) { Content = content };
        using var response = await client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // The body is left out of the log: getUsers replies can hold many user records.
            Log.Error(
                "[FatcaIntegration] getUsers failed. Username: {Username}, AppId: {AppId}, CorrelationID: {CorrelationID}, StatusCode: {StatusCode}",
                requested, appConfig.AppId, correlationId, response.StatusCode);
            throw new HttpRequestException($"FATCA getUsers failed: {response.StatusCode}");
        }

        var reply = EnsureFatcaSuccess(responseBody, "getUsers", appConfig, correlationId);

        var match = (reply["data"] as JArray)?
            .OfType<JObject>()
            .FirstOrDefault(u => IsSameUsername(u, requested));

        if (match == null)
        {
            Log.Information(
                "[FatcaIntegration] No FATCA user with username {Username}. AppId: {AppId}, CorrelationID: {CorrelationID}",
                requested, appConfig.AppId, correlationId);
            throw new NotFoundException($"User not found with identifier: {requested}");
        }

        _fatcaUser = match;
        return match;
    }

    /// <summary>The GET/USER action step with the lowest step order.</summary>
    protected static ActionStep GetGetStep(AppConfig appConfig) =>
        GetFirstStep(appConfig, ActionNames.GET)
        ?? throw new InvalidOperationException(
            $"No GET action step configured for USER in app {appConfig.AppId}; the FATCA user lookup needs it.");

    /// <summary>The USER action step of <paramref name="actionName"/> with the lowest step order, if any.</summary>
    protected static ActionStep? GetFirstStep(AppConfig appConfig, ActionNames actionName) =>
        appConfig.Actions?
            .Where(a => a.ActionTarget == ActionTargets.USER && a.ActionName == actionName)
            .SelectMany(a => a.ActionSteps ?? [])
            .OrderBy(s => s.StepOrder)
            .FirstOrDefault();

    private static bool IsSameUsername(JObject user, string username) =>
        string.Equals(user.Value<string>(AppConstant.FatcaUsernameFieldName)?.Trim(), username,
            StringComparison.OrdinalIgnoreCase);

    #endregion

    #region Update user

    /// <summary>
    /// Runs one EDIT step (<c>UPDATE_USER</c> or <c>UPDATE_USER_ROLE</c>) for a SCIM PATCH, and handles
    /// <c>active</c> on the first step of the request:
    /// <list type="bullet">
    /// <item><c>active=false</c> (soft delete or unassign): <c>DISABLE_USER</c>, then every EDIT step is skipped.</item>
    /// <item><c>active=true</c> (reassign): <c>ENABLE_USER</c> when FATCA has the user inactive, then the steps run.</item>
    /// <item><c>active</c> not in the PATCH: no access call.</item>
    /// </list>
    /// A step runs only when the PATCH changes one of the attributes it maps. Its body always carries the stored
    /// username; attributes the PATCH leaves out are filled from the FATCA record, so FATCA never receives nulls
    /// for values that did not change.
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
        ArgumentNullException.ThrowIfNull(actionStep);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionStep.EndPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Identifier);

        if (!_accessHandled)
        {
            // Marked handled only once it succeeds: UpdateUserV4 swallows a failure of an optional step and goes on,
            // so the next EDIT step retries the access change and, if mandatory, propagates its error.
            try
            {
                await HandleAccessAsync(resource, appConfig, correlationId, cancellationToken);
                _accessHandled = true;
            }
            catch
            {
                _skipRemainingEditSteps = false;
                throw;
            }
        }

        if (_skipRemainingEditSteps)
        {
            Log.Information(
                "[FatcaIntegration] User {Identifier} was disabled in this request; EDIT step {StepOrder} skipped. AppId: {AppId}, CorrelationID: {CorrelationID}",
                resource.Identifier, actionStep.StepOrder, appId, correlationId);
            return;
        }

        // Copy first: the caller's payload object is left unchanged.
        JObject source = payload as JObject ?? JObject.FromObject((object)payload);
        var jPayload = (JObject)source.DeepClone();

        var rows = (actionStep.UserAttributeSchemas ?? []).ToList();
        var dataRows = rows.Where(IsUserDataRow).ToList();

        if (_patchOperationContext.IsCaptured)
        {
            var patchedRows = dataRows.Where(r => _patchOperationContext.IsPatched(r.SourceValue)).ToList();

            // FATCA cannot be sent an empty roles list: when every role was removed, the roles change is dropped.
            if (patchedRows.Any(IsRolesRow) && jPayload[AppConstant.FatcaRolesFieldName] is not JArray { Count: > 0 })
            {
                Log.Warning(
                    "[FatcaIntegration] The PATCH leaves user {Identifier} with no roles; FATCA cannot be sent an empty roles list, so the roles change is not sent. AppId: {AppId}, CorrelationID: {CorrelationID}",
                    resource.Identifier, appId, correlationId);
                patchedRows.RemoveAll(IsRolesRow);
            }

            if (patchedRows.Count == 0)
            {
                Log.Information(
                    "[FatcaIntegration] The PATCH changes no attribute mapped by EDIT step {StepOrder}; step skipped for user {Identifier}. AppId: {AppId}, CorrelationID: {CorrelationID}",
                    actionStep.StepOrder, resource.Identifier, appId, correlationId);
                return;
            }

            var unpatchedRows = dataRows.Except(patchedRows).ToList();
            if (unpatchedRows.Count > 0)
            {
                var fatcaUser = await FindFatcaUserAsync(resource.Identifier, appConfig, GetGetStep(appConfig),
                    correlationId, cancellationToken);

                foreach (var row in unpatchedRows)
                {
                    var field = GetDestinationName(row);
                    jPayload[field] = fatcaUser[field]?.DeepClone() ?? JValue.CreateNull();
                }
            }
        }

        jPayload[AppConstant.FatcaUsernameFieldName] = resource.Identifier;

        await SendFatcaAsync(jPayload, resource.Identifier, appConfig, actionStep, correlationId, cancellationToken);

        _ = CreateLogAsync(appConfig.AppId,
            $"Update User (Step {actionStep.StepOrder})",
            $"User update successfully for the id {resource.Identifier}",
            LogType.Edit,
            LogSeverities.Information,
            correlationId);
    }

    /// <summary>
    /// SCIM PUT (ReplaceUserV4, once per EDIT step). The base implementation checks only the HTTP status, so a FATCA
    /// HTTP 200 with <c>status:false</c> or <c>data.keycloakStatus:false</c> was reported as a successful replace;
    /// <see cref="SendFatcaAsync"/> checks both. As in <see cref="UpdateAsync"/>, the body carries the username
    /// Entra holds as the identifier.
    /// </summary>
    public override async Task<Core2EnterpriseUser> ReplaceAsync(
        dynamic payload,
        Core2EnterpriseUser resource,
        string appId,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actionStep);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionStep.EndPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Identifier);

        // Copy first: the caller's payload object is left unchanged.
        JObject source = payload as JObject ?? JObject.FromObject((object)payload);
        var body = (JObject)source.DeepClone();
        body[AppConstant.FatcaUsernameFieldName] = resource.Identifier;

        await SendFatcaAsync(body, resource.Identifier, appConfig, actionStep, correlationId, cancellationToken);

        _ = CreateLogAsync(appConfig.AppId,
            $"Replace User (Step {actionStep.StepOrder})",
            $"User replaced successfully for the id {resource.Identifier}",
            LogType.Edit,
            LogSeverities.Information,
            correlationId);

        return resource;
    }

    /// <summary>
    /// Applies a PATCH of <c>active</c>: disable (soft delete / unassign) or enable (reassign), each only when
    /// FATCA has the user in the other state, so repeated syncs do not call FATCA again. Uses
    /// <see cref="IPatchOperationContext.IsSet"/>: <see cref="Core2EnterpriseUser.Active"/> alone is false
    /// whenever the PATCH leaves <c>active</c> out.
    /// </summary>
    private async Task HandleAccessAsync(Core2EnterpriseUser resource, AppConfig appConfig, string correlationId,
        CancellationToken cancellationToken)
    {
        if (!_patchOperationContext.IsCaptured
            || !_patchOperationContext.IsSet(nameof(Core2EnterpriseUser.Active)))
            return;

        var fatcaUser = await FindFatcaUserAsync(resource.Identifier, appConfig, GetGetStep(appConfig),
            correlationId, cancellationToken);
        var isActive = fatcaUser[AppConstant.FatcaIsActiveFieldName] is { Type: JTokenType.Boolean } token
            ? token.Value<bool>()
            : (bool?)null;

        if (!resource.Active)
        {
            // Every EDIT step is skipped once the user is inactive in FATCA, whether or not FATCA had to be called.
            // Set only after DISABLE_USER succeeds, so a failed disable is never reported as done.
            if (isActive == false)
            {
                Log.Information(
                    "[FatcaIntegration] User {Identifier} is already inactive in FATCA; DISABLE_USER not sent. AppId: {AppId}, CorrelationID: {CorrelationID}",
                    resource.Identifier, appConfig.AppId, correlationId);
                _skipRemainingEditSteps = true;
                return;
            }

            await ChangeAccessAsync(resource.Identifier, AppConstant.FatcaActionDisableUser, appConfig, correlationId,
                cancellationToken: cancellationToken);
            _skipRemainingEditSteps = true;
            return;
        }

        if (isActive == false)
        {
            await ChangeAccessAsync(resource.Identifier, AppConstant.FatcaActionEnableUser, appConfig, correlationId,
                cancellationToken: cancellationToken);
        }
    }

    /// <summary>
    /// Sends <paramref name="body"/> to the step's endpoint (<c>{0}</c> becomes the escaped identifier) and checks
    /// both the HTTP status and FATCA's <c>status</c>.
    /// </summary>
    protected async Task<JObject> SendFatcaAsync(
        JObject body,
        string identifier,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        var httpMethod = actionStep.HttpVerb switch
        {
            HttpVerbs.POST => HttpMethod.Post,
            HttpVerbs.PUT => HttpMethod.Put,
            HttpVerbs.PATCH => HttpMethod.Patch,
            _ => throw new NotSupportedException(
                $"Action step with StepOrder {actionStep.StepOrder}, HttpVerb {actionStep.HttpVerb}, EndPoint '{actionStep.EndPoint}' is not supported for FATCA. Expected POST, PUT or PATCH.")
        };

        var endpoint = actionStep.EndPoint.Replace("{0}", Uri.EscapeDataString(identifier), StringComparison.Ordinal);
        var operation = body.Value<string>("action") ?? $"step {actionStep.StepOrder}";

        var client = await CreateHttpClientAsync(appConfig, SCIMDirections.Outbound, cancellationToken);
        var content = PrepareHttpContent(body, GetContentType(appConfig.AppId));

        using var request = new HttpRequestMessage(httpMethod, endpoint) { Content = content };
        using var response = await client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            Log.Error(
                "[FatcaIntegration] {Operation} failed. Identifier: {Identifier}, AppId: {AppId}, CorrelationID: {CorrelationID}, StatusCode: {StatusCode}, Response: {ResponseBody}",
                operation, identifier, appConfig.AppId, correlationId, response.StatusCode, responseBody);
            throw new HttpRequestException($"FATCA {operation} failed: {response.StatusCode} - {responseBody}");
        }

        return EnsureFatcaSuccess(responseBody, operation, appConfig, correlationId);
    }

    /// <summary>
    /// A row carrying user data: not a constant (e.g. <c>action</c>), not the <c>Identifier</c> row and not
    /// <c>username</c>, which is always the stored identifier.
    /// </summary>
    private static bool IsUserDataRow(AttributeSchema row) =>
        row.MappingType != MappingTypes.Constant
        && !IsIdentifierRow(row)
        && !string.Equals(GetDestinationName(row), AppConstant.FatcaUsernameFieldName,
            StringComparison.OrdinalIgnoreCase);

    #endregion

    #region Access changes (disable / enable / delete)

    /// <summary>
    /// Deletes the user with the configured DELETE step
    /// (POST <c>.../initiateUserAccessRequest/{0}/DELETE_USER</c>). The body needs the user's
    /// <c>agentCode</c> and <c>branchId</c>, which differ per user, so they are read from FATCA first.
    /// </summary>
    public override async Task DeleteAsync(
        string identifier,
        string appId,
        AppConfig appConfig,
        ActionStep actionStep,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actionStep);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionStep.EndPoint);

        if (actionStep.HttpVerb != HttpVerbs.POST)
        {
            throw new NotSupportedException(
                $"Action step with StepOrder {actionStep.StepOrder}, HttpVerb {actionStep.HttpVerb}, EndPoint '{actionStep.EndPoint}' is not supported for FATCA delete. Expected HttpVerb: POST.");
        }

        await ChangeAccessAsync(identifier, AppConstant.FatcaActionDeleteUser, appConfig, correlationId,
            actionStep.EndPoint, cancellationToken);
    }

    /// <summary>
    /// Disables, enables or deletes the user: POST <c>{ agentCode, branchId }</c> to
    /// <c>.../initiateUserAccessRequest/{username}/{action}</c>. Disable and Enable are not configured as action
    /// steps: their URL is the DELETE step endpoint with the last path segment (<c>DELETE_USER</c>) replaced
    /// by <paramref name="action"/>. <c>agentCode</c> and <c>branchId</c> come from the FATCA user record.
    /// </summary>
    /// <param name="endpointTemplate">The DELETE endpoint template to use; when null, the app's DELETE/USER
    /// step endpoint.</param>
    protected virtual async Task ChangeAccessAsync(
        string username,
        string action,
        AppConfig appConfig,
        string correlationId,
        string? endpointTemplate = null,
        CancellationToken cancellationToken = default)
    {
        var template = endpointTemplate
                       ?? GetFirstStep(appConfig, ActionNames.DELETE)?.EndPoint
                       ?? throw new InvalidOperationException(
                           $"No DELETE action step configured for USER in app {appConfig.AppId}; the FATCA {action} URL is derived from it.");

        var user = await FindFatcaUserAsync(username, appConfig, GetGetStep(appConfig), correlationId,
            cancellationToken);

        // FATCA's own spelling of the username goes into the path.
        var fatcaUsername = user.Value<string>(AppConstant.FatcaUsernameFieldName) ?? username.Trim();
        var url = BuildAccessUrl(template, fatcaUsername, action);

        var body = new JObject
        {
            ["agentCode"] = user["agentCode"]?.DeepClone(),
            ["branchId"] = user["branchId"]?.DeepClone()
        };

        if (string.IsNullOrWhiteSpace(body.Value<string>("agentCode"))
            || string.IsNullOrWhiteSpace(body.Value<string>("branchId")))
        {
            Log.Warning(
                "[FatcaIntegration] FATCA user {Username} has no agentCode or branchId; sending {Action} with the values it has. AppId: {AppId}, CorrelationID: {CorrelationID}",
                fatcaUsername, action, appConfig.AppId, correlationId);
        }

        var client = await CreateHttpClientAsync(appConfig, SCIMDirections.Outbound, cancellationToken);
        var content = PrepareHttpContent(body, GetContentType(appConfig.AppId));

        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        using var response = await client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            Log.Error(
                "[FatcaIntegration] {Action} failed. Username: {Username}, AppId: {AppId}, CorrelationID: {CorrelationID}, StatusCode: {StatusCode}, Response: {ResponseBody}",
                action, fatcaUsername, appConfig.AppId, correlationId, response.StatusCode, responseBody);
            throw new HttpRequestException($"FATCA {action} failed: {response.StatusCode} - {responseBody}");
        }

        EnsureFatcaSuccess(responseBody, action, appConfig, correlationId);

        // Keep the cached record in step with FATCA for the rest of the request.
        if (action == AppConstant.FatcaActionDeleteUser)
            _fatcaUser = null;
        else if (action == AppConstant.FatcaActionDisableUser)
            user[AppConstant.FatcaIsActiveFieldName] = false;
        else if (action == AppConstant.FatcaActionEnableUser)
            user[AppConstant.FatcaIsActiveFieldName] = true;

        Log.Information(
            "[FatcaIntegration] {Action} succeeded for user {Username}. AppId: {AppId}, CorrelationID: {CorrelationID}",
            action, fatcaUsername, appConfig.AppId, correlationId);

        var isDelete = action == AppConstant.FatcaActionDeleteUser;
        _ = CreateLogAsync(appConfig.AppId,
            isDelete ? "Delete User" : $"Change User Access ({action})",
            isDelete
                ? $"User deleted successfully for the id {fatcaUsername}"
                : $"{action} completed successfully for the id {fatcaUsername}",
            isDelete ? LogType.Deprovision : LogType.Edit,
            LogSeverities.Information,
            correlationId);
    }

    /// <summary>
    /// Builds <c>.../initiateUserAccessRequest/{username}/{action}</c> from the DELETE endpoint template:
    /// <c>{0}</c> becomes the escaped username and the last path segment, which must be <c>DELETE_USER</c>,
    /// becomes <paramref name="action"/>.
    /// </summary>
    protected static string BuildAccessUrl(string endpointTemplate, string username, string action)
    {
        if (!endpointTemplate.Contains("{0}", StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"FATCA DELETE endpoint '{endpointTemplate}' has no {{0}} placeholder for the username.");

        // Work on the template text: the username is escaped once and never re-escaped.
        var queryStart = endpointTemplate.IndexOf('?');
        var path = (queryStart >= 0 ? endpointTemplate[..queryStart] : endpointTemplate).TrimEnd('/');
        var query = queryStart >= 0 ? endpointTemplate[queryStart..] : string.Empty;

        var deleteSuffix = "/" + AppConstant.FatcaActionDeleteUser;
        if (!path.EndsWith(deleteSuffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"FATCA DELETE endpoint '{endpointTemplate}' must end with {deleteSuffix}; the {action} URL is derived from it.");

        var url = path[..^AppConstant.FatcaActionDeleteUser.Length] + action + query;
        url = url.Replace("{0}", Uri.EscapeDataString(username), StringComparison.Ordinal);

        if (!Uri.IsWellFormedUriString(url, UriKind.Absolute))
            throw new InvalidOperationException($"FATCA DELETE endpoint '{endpointTemplate}' is not an absolute URL.");

        return url;
    }

    #endregion

    #region FATCA reply handling

    /// <summary>
    /// FATCA replies <c>{ status, data, timestamp, message }</c> and can report a failure with HTTP 200.
    /// Returns the parsed reply when <c>status</c> is <c>true</c> and, where present, <c>data.keycloakStatus</c>
    /// is not <c>false</c>; otherwise throws with FATCA's <c>message</c>.
    /// </summary>
    protected static JObject EnsureFatcaSuccess(string responseBody, string operation, AppConfig appConfig,
        string correlationId)
    {
        JObject reply;
        try
        {
            reply = JObject.Parse(responseBody);
        }
        catch (JsonException ex)
        {
            Log.Error(
                "[FatcaIntegration] FATCA {Operation} reply was not valid JSON. AppId: {AppId}, CorrelationID: {CorrelationID}",
                operation, appConfig.AppId, correlationId);
            throw new InvalidOperationException($"FATCA {operation} reply was not valid JSON.", ex);
        }

        var message = reply.Value<string>("message") ?? "No message";
        var status = reply["status"];

        if (status is not { Type: JTokenType.Boolean } || !status.Value<bool>())
        {
            Log.Error(
                "[FatcaIntegration] FATCA {Operation} returned status {Status}: {Message}. AppId: {AppId}, CorrelationID: {CorrelationID}",
                operation, status?.ToString(Formatting.None) ?? "missing", message, appConfig.AppId, correlationId);
            throw new HttpRequestException($"FATCA {operation} failed: {message}");
        }

        if (reply["data"] is JObject data
            && data["keycloakStatus"] is { Type: JTokenType.Boolean } keycloakStatus
            && !keycloakStatus.Value<bool>())
        {
            Log.Error(
                "[FatcaIntegration] FATCA {Operation} returned keycloakStatus false: {Message}. AppId: {AppId}, CorrelationID: {CorrelationID}",
                operation, message, appConfig.AppId, correlationId);
            throw new HttpRequestException($"FATCA {operation} failed in Keycloak: {message}");
        }

        return reply;
    }

    private string? GetContentType(string appId) =>
        _settings.AppIntegrationConfigs?.FirstOrDefault(x => x.AppId == appId)?.HttpSettings?.ContentType;

    #endregion
}
