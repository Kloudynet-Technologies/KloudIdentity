---
name: Development Task (Plan-First)
about: Technical implementation plan for AI-assisted development
title: "[Dev Task] [FatcaIntegration] REST Integration - FATCA user provisioning (lookup before create, active handling, multi-step update)"
labels: "Dev-Task, Plan-Pending"
assignees: ""
---

> GitHub issue: [#190](https://github.com/Kloudynet-Technologies/KloudIdentity/issues/190)

## 🟥 PART 1: ARCHITECTURAL CONTEXT & INTENT

**Introduction:**
FATCA is a user management API backed by Keycloak. KloudIdentity must provision its users from Entra ID. FATCA's API doesn't fit the generic `RESTIntegrationV4` behaviour:

- **Get user** is a `POST` search (`/api/users/getUsers`) that returns a `data[]` list, not a `GET` by id.
- **Create, update details and update roles** all go to one endpoint (`/api/users/maker/initiateUserUpdateRequest`). The body's `action` value (`CREATE_USER` / `UPDATE_USER` / `UPDATE_USER_ROLE`) picks the operation, so an update takes **two steps**.
- **Disable, Enable and Delete** are `POST /api/users/maker/initiateUserAccessRequest/{username}/{ACTION}` with a `{ agentCode, branchId }` body, and those values differ per user.
- Every reply is `{ status, data, timestamp, message }`. A failure can come back as **HTTP 200 with `status: false`**.
- FATCA **drops the email domain** from `username` on create (`testuser6@pnb.com.my` is stored as `testuser6`).

The integration must handle these user events:

| # | Event | Required behaviour |
|---|---|---|
| 1 | Create | Normal create. **Look the user up first.** If the user already exists in FATCA, update them instead of creating (pattern: `TungstenAPEssentialsIntegration`, branch `backup/master-1.0`). |
| 2 | Update | Multi-step: update details (`UPDATE_USER`) and update roles (`UPDATE_USER_ROLE`). |
| 3 | Soft delete | Inside `UpdateAsync`, call **Disable** internally. Disable is not an action step. |
| 4 | Unassign from the Entra app | Call **Disable** internally. Not an action step. |
| 5 | Reassign to the Entra app | Call **Enable** internally. Not an action step. |

Soft delete (3) and unassign (4) reach the endpoint as the **same** SCIM request (`PATCH active=false`), so one code path covers both. Reassign (5) arrives as `PATCH active=true`.

**Endpoint & Inputs:**

| Purpose | Verb + path | Body |
|---|---|---|
| Token | POST `{authBase}/realms/subsystem/protocol/openid-connect/token` | form: `grant_type=client_credentials`, `client_id`, `client_secret` |
| Get user | POST `{base}/api/users/getUsers` | `{ "username": "<id>" }` → `data[]` |
| Create | POST `{base}/api/users/maker/initiateUserUpdateRequest` | `username, firstName, lastName, email, branchId, agentCode, staffNo, roles[], action=CREATE_USER` |
| Update details | POST `{base}/api/users/maker/initiateUserUpdateRequest` | `username, firstName, lastName, email, branchId, agentCode, staffNo, action=UPDATE_USER` |
| Update roles | POST `{base}/api/users/maker/initiateUserUpdateRequest` | `username, roles[], action=UPDATE_USER_ROLE` |
| Disable | POST `{base}/api/users/maker/initiateUserAccessRequest/{username}/DISABLE_USER` | `{ agentCode, branchId }` |
| Enable | POST `{base}/api/users/maker/initiateUserAccessRequest/{username}/ENABLE_USER` | `{ agentCode, branchId }` |
| Delete | POST `{base}/api/users/maker/initiateUserAccessRequest/{username}/DELETE_USER` | `{ agentCode, branchId }` |

**Auth/Permissions:**
- OAuth2 **client credentials** against Keycloak (`client_id = fatca-backend`). The service account holds `FATCA_ROLE_IT_ADMIN`, so changes apply immediately rather than waiting for a checker's approval.
- The existing `OAuth2Strategy` (`GrantType = ClientCredentials`) covers this: it posts form-urlencoded and reads the secret from Key Vault (`KeyVaultReference` + `EncryptedData`). **No custom auth code.**
- Configure **Scopes** as an empty list or a single scope. `OAuth2Strategy` joins scopes with `,` and throws on a null list.
- Tokens last 900 s and aren't cached (a new token per operation, as for other OAuth2 apps).

**Architectural Boundaries:**
- **Target Service:** FATCA user management API (dev: `fatcaserver-dev-01-cloud`, auth: `authserver-dev-01-cloud`).
- **Core Patterns:** A subclass overrides the behaviour. New `FatcaIntegration : RESTIntegrationV4` in `KN.KloudIdentity.Mapper/MapperCore/IntegrationMethods/PNB/`, the same pattern as `ASNBKioskIntegration` and `ASNBBoIntegration`.
- **Routing:** By AppId through `IntegrationBaseFactory` and `IntegrationMappings.AppIdToIntegration` (`"<fatcaAppId>": "FatcaIntegration"`; the factory matches the **class name**). **No new `IntegrationMethods` enum value.** `CreateUserV4`, `GetUserV4`, `UpdateUserV4` and `DeleteUserV4` hard-code `REST || SOAP || SOAPEagle` to pick the multi-step path, so a new enum value would mean changing every caller.
- **Callers (unchanged):** `CreateUserV4` calls `ProvisionAsync` once per CREATE step. `UpdateUserV4` calls `UpdateAsync` once per EDIT step and fills `IPatchOperationContext`. `DeleteUserV4` calls `DeleteAsync` once per DELETE step. `GetUserV4` calls `GetAsync` with the GET step.
- **Lifetime:** Integrations are `AddScoped`, so one instance serves one SCIM request. Instance fields may hold per-request state, as `_deprovisionedDuringUpdate` does in `ASNBBoIntegration`.

**MgtPortal / App Configuration (action steps):**

| Action | Step | Verb | Endpoint | Mapping rows (destination `urn:kn:ki:schema:<field>`) |
|---|---|---|---|---|
| CREATE / USER | 1 | POST | `{base}/api/users/maker/initiateUserUpdateRequest` | `username`, `firstName`, `lastName`, `email`, `branchId`, `agentCode`, `staffNo`, `roles` (source `Roles`); `action` = **Constant** `CREATE_USER`; **`Identifier` → `data.username`** |
| GET / USER | 1 | POST | `{base}/api/users/getUsers` | `username` |
| EDIT / USER | 1 | POST | `{base}/api/users/maker/initiateUserUpdateRequest` | `username`, `firstName`, `lastName`, `email`, `branchId`, `agentCode`, `staffNo`; `action` = **Constant** `UPDATE_USER` |
| EDIT / USER | 2 | POST | `{base}/api/users/maker/initiateUserUpdateRequest` | `username`, `roles` (source `Roles`); `action` = **Constant** `UPDATE_USER_ROLE` |
| DELETE / USER | 1 | POST | `{base}/api/users/maker/initiateUserAccessRequest/{0}/DELETE_USER` | none (the body is built at runtime) |

> **Identifier row:** destination `urn:kn:ki:schema:data.username`, with a **dot** and not a colon. `GetIDValue` reads the response with `SelectToken("data.username")`, and a colon would make `JSONParserUtilV2` build a nested `data` object. Put it on the **CREATE step only**. Without it, the fallback in `GetIDValue` finds `data.id` (FATCA's *request record* id, e.g. `2389`) and stores that as the user's Identifier.
>
> **Disable and Enable are not configured.** Their URLs are derived from the DELETE step endpoint by replacing the last segment `DELETE_USER` → `DISABLE_USER` / `ENABLE_USER`.
>
> **Entra mapping for `userName`:** send the **bare username** (e.g. `Item(Split([userPrincipalName], "@"), 1)`). FATCA drops the domain anyway, and a matching value keeps the Entra matching attribute, the stored Identifier and the lookup before create consistent.

---

## 🟨 PART 2: IMPLEMENTATION PHASES (MILESTONES)

*Run these phases in order. Each phase must build and pass its tests before the next one starts.*

### Phase 1: Class skeleton, constants, DI and routing

**Logic:**
- Add the constants to [`AppConstant.cs`](../../KN.KloudIdentity.Mapper/Utils/AppConstant.cs), next to the `AsnbBo*` / `AsnbKiosk*` constants:
  - Field names: `FatcaUsernameFieldName = "username"`, `FatcaRolesFieldName = "roles"`, `FatcaActionFieldName = "action"`, `FatcaAgentCodeFieldName = "agentCode"`, `FatcaBranchIdFieldName = "branchId"`, `FatcaIsActiveFieldName = "isActive"`, `FatcaDataFieldName = "data"`, `FatcaStatusFieldName = "status"`, `FatcaKeycloakStatusFieldName = "keycloakStatus"`, `FatcaMessageFieldName = "message"`.
  - Action values: `FatcaActionUpdateUser = "UPDATE_USER"`, `FatcaActionUpdateUserRole = "UPDATE_USER_ROLE"`, `FatcaActionDisableUser = "DISABLE_USER"`, `FatcaActionEnableUser = "ENABLE_USER"`, `FatcaActionDeleteUser = "DELETE_USER"`.
- Create `KN.KloudIdentity.Mapper/MapperCore/IntegrationMethods/PNB/FatcaIntegration.cs`:
  - Namespace `KN.KloudIdentity.Mapper.MapperCore`.
  - `public class FatcaIntegration : RESTIntegrationV4`.
  - Constructor: the base parameters (`IAuthContext`, `IHttpClientFactory`, `IConfiguration`, `IKloudIdentityLogger`, `IOptions<AppSettings>`) plus **`IPatchOperationContext`**, stored in a private readonly field. Set `IntegrationMethod = IntegrationMethods.REST`.
  - Per-request state fields (filled in later phases): `JObject? _fatcaUser` (cached lookup), `bool _accessHandled`, `bool _skipRemainingEditSteps`, `bool _existingUserHandled`.
- Register it in [`ServiceExtension.cs`](../../KN.KloudIdentity.Mapper/Utils/ServiceExtension.cs) next to the other PNB integrations: `services.AddScoped<IIntegrationBaseV2, FatcaIntegration>();`
- Routing: add `"<fatcaAppId>": "FatcaIntegration"` to `IntegrationMappings.AppIdToIntegration` in `Microsoft.SCIM.WebHostSample/appsettings.json` and in Azure App Configuration for each environment.

**Agent Instruction:** "Create only the constants, the class skeleton with its constructor and fields, the DI registration and the routing entry. Do not override any method yet."

**Checkpoint:** The solution builds, and `IntegrationBaseFactory.GetIntegration(REST, "<fatcaAppId>")` returns `FatcaIntegration`. Add a factory test.

---

### Phase 2: Reply checks, payload mapping and `GetAsync`

**Sub-step 2a: `EnsureFatcaSuccess(string responseBody, string operation, AppConfig appConfig, string correlationId)` (private)**
- Parse the body as a `JObject`. If it isn't valid JSON → `InvalidOperationException`.
- If `status != true`, or `data.keycloakStatus == false` (when present) → log `Error` with `message`, then throw `HttpRequestException($"FATCA {operation} failed: {message}")`.
- Call it **after** the HTTP success check in every FATCA call (this phase and later ones). The base `ProvisionAsync` / `UpdateAsync` don't check `status`, so later phases wrap or reproduce the send to call it (see 3a, 4d, 5b).

**Sub-step 2b: `MapAndPreparePayloadAsync` override (the `(schema, resource, cancellationToken)` overload, as `ASNBBoIntegration` does)**
- `var jPayload = (JObject)base result`.
- **Roles:** if the schema has a row whose destination is `roles`, set `jPayload["roles"] = new JArray(distinct, non-empty resource.Roles[].Value)`, following `ASNBBoIntegration`. Leave it out when `resource.Roles` is null and roles weren't patched (see 4c).
- **Identifier row:** remove the `"data.username"` key that `JSONParserUtilV2` writes for the `Identifier` row, or skip rows with `SourceValue == "Identifier"` before base mapping. This guards against FATCA rejecting unknown fields; we have also asked the FATCA team to confirm that unknown fields are ignored.

**Sub-step 2c: `FindFatcaUserAsync(string username, AppConfig appConfig, ActionStep getStep, string correlationId, CancellationToken ct)` → `JObject` (protected)**
- If `username` is empty or whitespace → throw `ArgumentException`. **Never** send an empty `username`, because FATCA then returns **all** users.
- Return `_fatcaUser` if it is cached for the same username, ignoring case.
- POST `{ "username": username }` to `getStep.EndPoint` with `CreateHttpClientAsync` and `PrepareHttpContent`.
- Non-success HTTP → log, then throw `HttpRequestException`. Then call `EnsureFatcaSuccess`.
- From `data[]`, pick the entry whose `username` equals the requested username **exactly, ignoring case**. `getUsers` is a search, so `testuser6` must not match `testuser60`.
- No match → `NotFoundException($"User not found with identifier: {username}")`.
- Cache it in `_fatcaUser` and return it.
- `GetGetStep(AppConfig)` helper: the GET/USER action step with the lowest `StepOrder`. Throw `InvalidOperationException` if none is configured.

**Sub-step 2d: `GetAsync(identifier, appConfig, actionStep, correlationId, ct)` override**
- `var user = await FindFatcaUserAsync(identifier, appConfig, actionStep, ...)`.
- Return `new Core2EnterpriseUser { Identifier = user["username"], UserName = user["username"] }`.
- Log a `LogType.Read` entry with `CreateLogAsync`, as the base does.

**Agent Instruction:** "Implement only the reply check, the payload override, the lookup helper and `GetAsync`. Do not touch create, update or delete yet."

**Checkpoint:** Unit tests pass: exact match ignoring case; partial match only → `NotFoundException`; empty `data` → `NotFoundException`; empty identifier → throws with no HTTP call; HTTP 200 with `status:false` → throws; roles mapped to a string array; `data.username` not in the request body.

---

### Phase 3: `ChangeAccessAsync` and `DeleteAsync`

**Sub-step 3a: `ChangeAccessAsync(string username, string action, AppConfig appConfig, string correlationId, CancellationToken ct)` (private)**
- Build the URL from the DELETE/USER step endpoint (`GetDeleteStep(appConfig)`; throw if missing):
  - Format `{0}` with `Uri.EscapeDataString(username)`.
  - Replace the **last path segment** (`DELETE_USER`) with `action`. If the last segment isn't `DELETE_USER`, throw `InvalidOperationException` and name the endpoint.
- `var user = await FindFatcaUserAsync(username, ...)`. Body: `{ agentCode: user.agentCode, branchId: user.branchId }`.
- POST it, check HTTP success, then `EnsureFatcaSuccess`.
- After a successful `DISABLE_USER` / `ENABLE_USER`, update the cached `_fatcaUser["isActive"]` to `false` / `true`.
- Write a `CreateLogAsync` entry (`LogType.Edit` for Disable/Enable, `LogType.Deprovision` for Delete).

**Sub-step 3b: `DeleteAsync(identifier, appId, appConfig, actionStep, correlationId, ct)` override**
- `await ChangeAccessAsync(identifier, AppConstant.FatcaActionDeleteUser, ...)`. Use `actionStep.EndPoint` as the URL template so the configured step drives the call.

**Agent Instruction:** "Implement only the access-change helper and `DeleteAsync`. Disable and Enable must not be added as action steps or configuration."

**Checkpoint:** Tests pass: the Delete URL and body (agentCode and branchId come from getUsers); DISABLE and ENABLE URLs derived from the DELETE endpoint; a DELETE endpoint that doesn't end in `DELETE_USER` → throws; `status:false` → throws.

---

### Phase 4: `UpdateAsync` (multi-step update, soft delete, unassign, reassign)

**Signature:** the V2 overload `UpdateAsync(dynamic payload, Core2EnterpriseUser resource, string appId, AppConfig appConfig, ActionStep actionStep, string correlationId, CancellationToken ct)`.

**Sub-step 4a: Access handling (first call in the request only, guarded by `_accessHandled`)**
- `activeSet = _patchOperationContext.IsCaptured && _patchOperationContext.IsSet(nameof(Core2EnterpriseUser.Active))`.
- **Never** check `!resource.Active` alone. `UpdateUserV4` builds the user from the PATCH, so `Active` is `false` whenever the PATCH leaves it out. `ASNBBoIntegration` documents this pitfall, and `UTSArchivalSQLIntegration` uses the correct check.
- `activeSet && !resource.Active` → `ChangeAccessAsync(DISABLE_USER)`, then set `_skipRemainingEditSteps = true` and return. *(Covers soft delete and unassign.)*
- `activeSet && resource.Active` → `FindFatcaUserAsync`. If `isActive == false` → `ChangeAccessAsync(ENABLE_USER)`. Then continue. *(Covers reassign. Calling Enable only when the user is inactive makes repeated `active=true` safe.)*
- `!activeSet` → no access call.
- Set `_accessHandled = true`.

**Sub-step 4b: Skip guard**
- If `_skipRemainingEditSteps` → return without doing anything.

**Sub-step 4c: Decide whether this step runs**
- Read the step's action from its Constant row whose destination is `action`.
- `UPDATE_USER_ROLE` → run only if `IsPatched(nameof(Core2EnterpriseUser.Roles))`. Otherwise skip, because an empty `roles` list must never be sent.
- `UPDATE_USER` → run only if at least one non-Constant row (other than `username`) has `IsPatched(row.SourceValue)`. Otherwise skip.
- If the PATCH wasn't captured (not called through `UpdateUserV4`) → run the step as mapped.

**Sub-step 4d: Build the body and send it**
- `jPayload = clone of payload`.
- **Always** set `jPayload["username"] = resource.Identifier`. A PATCH rarely contains `userName`, and the stored Identifier is the FATCA username.
- `UPDATE_USER`: for each non-Constant row whose `SourceValue` isn't patched, fill the value from the FATCA record (`FindFatcaUserAsync`) under the same field name (`firstName`, `lastName`, `email`, `branchId`, `agentCode`, `staffNo`). FATCA then doesn't receive nulls for fields that didn't change.
- `UPDATE_USER_ROLE`: `roles` comes from `resource.Roles` (Phase 2b).
- Send through `base.UpdateAsync(jPayload, resource, appId, appConfig, actionStep, correlationId, ct)`. To run `EnsureFatcaSuccess` on the body, reproduce the base send in a private `SendFatcaAsync` (POST, read the body, check HTTP success, then `EnsureFatcaSuccess`). Don't change `RESTIntegrationV4`.

**Agent Instruction:** "Implement `UpdateAsync` exactly as in 4a–4d. Use `IPatchOperationContext` for every 'was this changed' decision. Do not change `UpdateUserV4` or `RESTIntegrationV4`."

**Checkpoint:** The Part 4 update tests pass.

---

### Phase 5: `ProvisionAsync` (look up before create)

**Reference:** `TungstenAPEssentialsIntegration.ProvisionAsync` (branch `backup/master-1.0`, `MapperCore/IntegrationMethods/Tug/`, lines 109–129). Tungsten **returns** an existing user without updating it, because its `ReplaceAsync` call is commented out. FATCA **updates** the existing user.

**Signature:** `ProvisionAsync(dynamic payload, string appId, AppConfig appConfig, ActionStep actionStep, string correlationId, CancellationToken ct)`.

**Sub-step 5a: Guards**
- If `_existingUserHandled` → return `null`. `CreateUserV4` keeps the identifier it already has when it gets `null`.
- If `!IsFirstCreateStep(appConfig, actionStep)` → `base.ProvisionAsync(...)`. The lookup runs only on the first create step.
- `username = payload["username"]`. If it is empty → `InvalidOperationException`, and no lookup is made.

**Sub-step 5b: Look up**
- `try { existing = await FindFatcaUserAsync(username, appConfig, GetGetStep(appConfig), ...) }`
- `catch (NotFoundException)` → **create**: POST the payload (the base send logic plus `EnsureFatcaSuccess`), then read the Identifier with `GetIDValue` (`data.username`). Return `new Core2EnterpriseUser { Identifier = id }`.
- Any other exception → let it fail. **Don't** create anyway.

**Sub-step 5c: The user exists → update instead of create**
- If `existing.isActive == false` → `ChangeAccessAsync(ENABLE_USER)`. Assigning the user in Entra means they should be active.
- `existingUsername = existing["username"]`.
- For each EDIT/USER step in `StepOrder`:
  - `body` = for each row in the step: a Constant row adds `destination = SourceValue`; any other row copies `payload[destination]` when present. Then set `body["username"] = existingUsername`.
  - Skip `UPDATE_USER_ROLE` if the body has no `roles`, or `roles` is empty.
  - `await SendFatcaAsync(body, editStep, ...)`.
- `_existingUserHandled = true`.
- Log `Information` ("User already exists in FATCA – updated instead of created") and write a `LogType.Provision` entry.
- Return `new Core2EnterpriseUser { Identifier = existingUsername }`.

> `ProvisionAsync` receives only the payload, not the Entra user, so the update bodies are built from the create payload. The EDIT step mappings decide which fields go into each body.

**Agent Instruction:** "Implement the lookup before create exactly as in 5a–5c. Do not change `CreateUserV4`."

**Checkpoint:** The Part 4 create tests pass.

---

### Phase 6: Configuration, documentation and an end-to-end check

**Logic:**
- Configure the FATCA app in MgtPortal as in Part 1: OAuth2 auth step, action steps and mapping rows.
- Configure the Entra provisioning mappings: bare `userName`; `active` keeps the default `Switch([IsSoftDeleted], ...)`; roles from appRoleAssignments; the extension attributes for `branchId`, `agentCode` and `staffNo` as agreed with FATCA.
- Run each Part 4 scenario against FATCA dev with Entra "Provision on demand".

**Agent Instruction:** "Do not change code in this phase except to fix defects found by the end-to-end run. Log any change of logic in the Anti-Drift Log."

**Checkpoint:** Every scenario in the Part 4 event table behaves as listed against FATCA dev.

---

## 🟦 PART 3: TECHNICAL CONSTRAINTS & GUARDRAILS

- **Coding Standards:** File-scoped namespace `KN.KloudIdentity.Mapper.MapperCore`. Follow `ASNBBoIntegration` / `ASNBKioskIntegration` for style, Serilog structured logging (`[FatcaIntegration]` prefix, `AppId`, `CorrelationID`) and `CreateLogAsync` audit entries. Field names and action values come from `AppConstant`, never inline strings.
- **Scope:** Change **only** `FatcaIntegration.cs`, `AppConstant.cs`, `ServiceExtension.cs` (one line), the routing configuration and the new tests. **Don't change** `RESTIntegrationV4`, the V4 callers (`CreateUserV4`, `GetUserV4`, `UpdateUserV4`, `DeleteUserV4`), `JSONParserUtilV2`, `OAuth2Strategy` or the `IntegrationMethods` enum.
- **Shared fallback:** **Don't** add `username` to `possibleKeys` in `RESTIntegrationV4.GetIDValue`. It changes the resolved ID for every REST app without an Identifier mapping. Navitaire would resolve `username` instead of `userKey`, and `RESTIntegrationV4IdResolutionTests` would fail.
- **Security:**
  - Keep the client secret in Key Vault only. Never put it in code, `appsettings.json`, tests or logs.
  - Never log access tokens or the `password` field of FATCA replies (the create reply returns an encrypted password).
  - Log usernames only at `Information` level and above as needed. Don't log whole reply bodies from `getUsers`.
  - Escape the username in the URL path (`Uri.EscapeDataString`).
- **Correctness:**
  - Use `IPatchOperationContext.IsSet` / `IsPatched` for every "was this changed" decision. Never infer it from default values on `resource`.
  - Every FATCA call runs `EnsureFatcaSuccess`. HTTP 200 isn't enough.
  - Never call `getUsers` with an empty `username`.
  - Pick users from `data[]` by exact match ignoring case, never by `data[0]`.
- **Performance:** Look the user up **at most once per request** (`_fatcaUser` cache). Use `IHttpClientFactory` through `CreateHttpClientAsync` only.
- **Prohibited:** `new HttpClient()`; Disable/Enable as configured action steps; a new `IntegrationMethods` value; swallowing non-`NotFoundException` errors in the lookup before create; sending `roles: []`.

---

## 🟩 PART 4: VERIFICATION & DEFINITION OF DONE

**Expected Output:**
- **Create:** the SCIM `201` carries `id` = the FATCA username (`data.username`, or the existing `data[].username`).
- **Get:** a `Core2EnterpriseUser` with `Identifier` and `UserName` = the FATCA username. Not found → SCIM `404`.
- **Update / Delete:** SCIM success with no body. Any FATCA `status:false` turns into an error.

**Entra events → FATCA calls:**

| Entra event | What Entra sends | FATCA calls |
|---|---|---|
| Assign, user not in FATCA | POST | getUsers → CREATE_USER |
| Assign, user in FATCA and active | POST | getUsers → UPDATE_USER → UPDATE_USER_ROLE |
| Assign, user in FATCA and disabled | POST | getUsers → ENABLE_USER → UPDATE_USER → UPDATE_USER_ROLE |
| Attribute change | PATCH | (getUsers) → UPDATE_USER and/or UPDATE_USER_ROLE, only for what changed |
| Soft delete | PATCH `active=false` | getUsers → DISABLE_USER only |
| Unassign | PATCH `active=false` | getUsers → DISABLE_USER only |
| Reassign | PATCH `active=true` (+ attributes) | getUsers → ENABLE_USER (if inactive) → updates |
| Hard delete | DELETE | getUsers → DELETE_USER |

**Unit Test Scenarios** (`KN.KloudIdentity.MapperTests/MapperCore/PNB/FatcaIntegrationTests.cs`, mocked `HttpMessageHandler` as in `ASNBBoIntegrationTests`; `IPatchOperationContext` captured from real `PatchRequest2` operations):

*Routing and mapping*
- [ ] **Routing:** `IntegrationBaseFactory` resolves `FatcaIntegration` for the FATCA AppId.
- [ ] **Roles:** `resource.Roles` → `"roles": ["FATCA_ROLE_TELLER", ...]` (distinct, no empty values).
- [ ] **Identifier row:** `data.username` isn't in the outgoing body.

*Get*
- [ ] **Happy Path:** an exact match ignoring case returns the user.
- [ ] **Partial match:** `testuser6` with only `testuser60` in `data[]` → `NotFoundException`.
- [ ] **Empty data:** → `NotFoundException`.
- [ ] **Empty identifier:** → throws, with no HTTP call.
- [ ] **HTTP 200 with `status:false`:** → throws.

*Create*
- [ ] **New user:** getUsers (not found) → CREATE_USER. Identifier = `data.username`, not `data.id`.
- [ ] **Existing active user:** getUsers → UPDATE_USER + UPDATE_USER_ROLE, **no** CREATE_USER. Identifier = the existing username.
- [ ] **Existing disabled user:** getUsers → ENABLE_USER → UPDATE_USER → UPDATE_USER_ROLE.
- [ ] **Lookup failure (HTTP 500):** throws, and CREATE_USER is **not** called.
- [ ] **Empty username in the payload:** throws, with no getUsers call.

*Update*
- [ ] **`active=false`:** DISABLE_USER only. Both EDIT steps send no HTTP request.
- [ ] **`active=true` on a disabled user:** ENABLE_USER, then the updates for what changed.
- [ ] **`active=true` on an active user:** no ENABLE_USER.
- [ ] **PATCH without `active`:** no access call, even though `resource.Active == false`.
- [ ] **Only roles changed:** UPDATE_USER_ROLE only.
- [ ] **Only details changed:** UPDATE_USER only, and the fields that didn't change are filled from getUsers.
- [ ] **`username`:** always `resource.Identifier` in the update bodies.
- [ ] **One lookup:** getUsers is called at most once per request.

*Delete / access*
- [ ] **Delete:** POST `.../{username}/DELETE_USER` with agentCode and branchId from getUsers.
- [ ] **Derived URLs:** DISABLE_USER and ENABLE_USER are built from the DELETE endpoint. A DELETE endpoint that doesn't end in `DELETE_USER` → throws.
- [ ] **Resilience:** `status:false` or `keycloakStatus:false` on any access call → throws with the FATCA `message`.

**Definition of Done:**
- [ ] `dotnet build Microsoft.SCIM.sln` succeeds and all `KN.KloudIdentity.MapperTests` tests pass, including `RESTIntegrationV4IdResolutionTests` unchanged.
- [ ] Every row of the event table is verified against FATCA dev (Phase 6).
- [ ] The open questions in Part 5 are answered, and any resulting change is logged in the Anti-Drift Log.

---

## ⬜ PART 5: IMPACT & DEPENDENCIES

- **Impacted Components:**
  - New: `KN.KloudIdentity.Mapper/MapperCore/IntegrationMethods/PNB/FatcaIntegration.cs`, `KN.KloudIdentity.MapperTests/MapperCore/PNB/FatcaIntegrationTests.cs`.
  - Edited: `KN.KloudIdentity.Mapper/Utils/AppConstant.cs`, `KN.KloudIdentity.Mapper/Utils/ServiceExtension.cs`, `Microsoft.SCIM.WebHostSample/appsettings.json` and Azure App Configuration (`IntegrationMappings`).
  - Configuration: the FATCA app in MgtPortal (auth step, action steps, mappings), the Entra enterprise app provisioning mappings, and Key Vault (client secret).
  - Not affected: other REST apps, the V4 callers, the shared ID fallback.
- **Dependent Tasks / Open questions for the FATCA team:**
  - [ ] Does `initiateUserUpdateRequest` ignore unknown JSON fields? (Phase 2b removes `data.username` anyway.)
  - [ ] Can `DELETE_USER` run on an active user, or must the user be disabled first? If it must, Phase 3b calls DISABLE_USER first.
  - [ ] On `UPDATE_USER`, are fields that are left out or `null` ignored, or do they clear the stored value? This decides whether the merge in 4d is required.
  - [ ] Do `ENABLE_USER` and `DISABLE_USER` fail when the user is already in that state?
  - [ ] Is `branchId` required for `UPDATE_USER_ROLE`? The Postman collection sends it. If it is required, add it from the lookup in 4d / 5c.
  - [ ] Do `branchId`, `agentCode` and `staffNo` come from Entra extension attributes, or are they constants?
  - [ ] The FATCA AppId and the dev, UAT and prod base URLs.
- **Anti-Drift Log:**
  - *(Plan)* Considered a new `IntegrationMethods.FATCA`; rejected because every V4 caller hard-codes the multi-step path.
  - *(Plan)* Considered adding `username` to the shared `possibleKeys` fallback; rejected because it would break Navitaire and other REST apps. Using the Identifier → `data.username` mapping on the CREATE step instead.
  - *(Plan)* Considered Disable and Enable as action steps; rejected per the requirement. Their URLs are derived from the DELETE step endpoint.
  - *(Plan)* The lookup before create follows Tungsten, but updates the existing user, where Tungsten only returns it.
  - *(Phase 1)* The per-request state fields (`_fatcaUser`, `_accessHandled`, `_skipRemainingEditSteps`, `_existingUserHandled`) are added in the phase that first uses each one, not in the skeleton, to avoid unused-field warnings. The routing AppId is the placeholder `fatca` until the real FATCA AppId is known.
  - *(Phase 2)* A `roles` mapping row is taken out **before** base mapping and the array is built from `resource.Roles`, rather than the base value being replaced afterwards. A `Roles` row mapped as a String makes `JSONParserUtilV2` try to convert the role list to a string, which throws. The row's destination type therefore doesn't matter.
  - *(Phase 2)* `GetAsync` returns `Identifier` = the identifier it was asked for (what Entra holds), and `UserName` = FATCA's `data[].username`. The plan said `data[].username` for both; matching ignores case, so keeping Entra's value avoids an id that differs only in case.
  - *(Phase 3)* The access URL path uses **FATCA's spelling** of the username (`data[].username`), not the identifier as Entra sent it. The URL is built by editing the template text rather than with `UriBuilder`, which can escape an already-escaped username a second time. `DeleteAsync` accepts only a POST step (FATCA's delete is a POST), as `ASNBBoIntegration` does. After a successful action the cached record is updated (`isActive`), or cleared after a delete.
  - *(Phase 4)* **Disable is skipped when FATCA already has the user inactive**, as Enable is skipped for an active user, so repeated soft-delete / unassign syncs make no extra call. The EDIT steps are still skipped.
  - *(Phase 4)* Whether a step runs is decided from its **mapping rows**, not by reading its `action` constant. A step runs when the PATCH changes any non-constant row other than `username` and `Identifier`. This gives the same result for the two FATCA steps and still works if the configuration moves fields between steps.
  - *(Phase 4)* **All roles removed:** FATCA can't be sent `roles: []`, so the roles change is dropped with a warning and the user keeps their FATCA roles. Removing every role requires a manual action in FATCA, or Disable/unassign.
  - *(Phase 4)* EDIT steps are sent with `SendFatcaAsync` (HTTP check plus `EnsureFatcaSuccess`) rather than `base.UpdateAsync`, which doesn't check FATCA's `status`. `RESTIntegrationV4` is unchanged.
  - *(Phase 5)* **ID safeguard:** if the CREATE step has no `Identifier` row, the ID is read directly from `data.username` (with a warning) rather than through the shared `GetIDValue` fallback, which would pick FATCA's request record `data.id`. With the row mapped, `GetIDValue` is used as configured.
  - *(Phase 5)* The new user is created with `SendFatcaAsync` (HTTP check plus `EnsureFatcaSuccess`) rather than `base.ProvisionAsync`, which doesn't check FATCA's `status`.
  - *(Phase 5)* **Existing user:** an EDIT step is sent only with the fields the create payload contains (`roles` only when non-empty). A step with none of its fields in the payload is skipped, so a user with no roles in Entra gets `UPDATE_USER` only. With no EDIT steps configured, the existing user is linked without an update (with a warning).
