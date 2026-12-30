---
name: "[Dev Task] [SAP Ariba][KloudIdentity] SAP Ariba SCIM integration — auth method SAPAriba = 11 (connector, Mgt-Portal, UI), SAPAribaIntegration for users with group assignment as user action steps, realm configuration"
description: "One plan for the whole approved LLD (r2). Wave 1: SAP-00a connector auth method (SAPAriba = 11, SAPAribaAuthStrategy with token cache, Bearer + x-anId header branch, DI); SAP-00b Mgt-Portal storage of the step (entity, table + migration, command / query / validators, factory and flow-query cases, D21 rules); SAP-00c UI 'SAP Ariba' step form; SAP-01 SAPAribaIntegration with the shared request sender (fixed Accept, 401 → invalidate + retry once); SAP-02 SCIM user body, scim+json, create conflict, identifier; SAP-03 PatchOp update of patched attributes only, deactivate, delete 409, required attributes never removed, ThirdPartyUser 404 log; group assignment steps (CREATE step 2 Assign Group; EDIT step 2 Assign Group, step 3 Remove User from Group). Wave 2 (SAP-04 / SAP-05 group integration) removed by review. Wave 3: SAP-06 realm configuration, secret rotation, test-realm run — LLD ⑦ D1–D10, D13 (group id encoding), D15–D21; ⑨; ⑪; ⑫; ⑬; ⑭ T-1–T-13, T-20–T-28 + T-30–T-35; ⑮; ⑯."
---

# SAP Ariba SCIM Integration — Implementation Plan (all waves)

## Source and verification note

This plan comes from `.docs/sap-ariba-scim-integration-lld.html` (**LLD draft r2, 29 Dec 2026, approved 30 Dec 2026**). It covers every task of LLD ⑮ in one plan:

| Wave | Task | Repo | LLD decisions | LLD tests |
|---|---|---|---|---|
| 1 | SAP-00a auth method (connector) | KloudIdentity | D2, D3, D10, D16, D17 | T-1, T-3, T-20 (strategy), T-21–T-26 |
| 1 | SAP-00b auth method storage | KloudIdentity-Mgt-Portal | D2, D17, D21 | Portal tests (⑭ note) |
| 1 | SAP-00c auth step form | KloudIdentity-UI | D2, D21 | UI tests (⑭ note) |
| 1 | SAP-01 integration class, transport, retry | KloudIdentity | D1, D3 (sender), D16, D18 | T-2, T-4, T-20 |
| 1 | SAP-02 user body, content type, create | KloudIdentity | D4, D5, D8, D9, D15 | T-5, T-6, T-12, T-13 |
| 1 | SAP-03 update, deactivate, delete | KloudIdentity | D6, D7, D19, D20 | T-7–T-11, T-27, T-28 |
| 1 | SAP-02 / SAP-03 group assignment steps (create step 2; update steps 2 and 3) | KloudIdentity | D13 (encoding); review decision (PART 2C #6) | T-30–T-35 |
| ~~2~~ | ~~SAP-04 app-routed group path~~ — removed by review | — | ~~D11~~ | ~~T-19~~ |
| ~~2~~ | ~~SAP-05 group integration~~ — removed by review | — | ~~D11, D12, D14~~ | ~~T-14–T-18, T-29~~ |
| 3 | SAP-06 configuration, rotation, test-realm run | all (manual) | D10, D17, D21 | ⑯ checklist |

GitHub: parent Kloudynet-Technologies/KloudIdentity#197. Tasks:
- KloudIdentity: SAP-00a #198, SAP-01 #199, SAP-02 #200, SAP-03 #201, SAP-06 #204. SAP-04 #202 and SAP-05 #203 are no longer needed (group integration removed by review; group membership is handled by the user action steps under SAP-02 / SAP-03).
- KloudIdentity-Mgt-Portal: SAP-00b #613.
- KloudIdentity-UI: SAP-00c #85.

Verified on 30 Dec 2026. Every file this plan touches was read before it was written:
- **KloudIdentity** `origin/dev-2.0 260f6a9`: `AuthenticationMethods.cs`, `APIKeyAuthentication.cs`, `OAuth2Authentication.cs`, `TokenResponse.cs`, `EncryptedData.cs`, `IAuthStrategy.cs`, `IAuthContext.cs`, `ApiKeyStrategy.cs`, `EncryptionHelper.cs`, `OAuth2Strategy.cs`, `AuthContextV2.cs`, `HttpClientExtensions.cs`, `ServiceExtension.cs`, `AppConstant.cs`, `AppSettings.cs`, `appsettings.json`, `IntegrationBaseFactory.cs`, `RESTIntegrationV4.cs`, `ASNBKioskIntegration.cs`, `UpdateUserV4.cs`, `PatchOperationContext.cs`, `JSONParserUtilV2.cs`, `NonSCIMGroupProvider.cs`, `UpdateGroup.cs`, `OperationsBase.cs`, `IGetFullAppConfigQuery.cs`, the domain `Action` / `ActionStep` / `AppConfig` / `AuthenticationFlow*` / `AttributeSchema` models, the SCIM `Core2Group` / `Member` / `PatchRequest2` / `PatchOperation2Combined` / `IPatch` types, and the tests `AuthContextV2Tests.cs`, `ASNBKioskIntegrationTests.cs`.
- **KloudIdentity-Mgt-Portal** `origin/dev-2.0 4dbf73cf`: the whole `SoapTokenPlacement` set (entity, DTO, strategy, command + handler, query + handler + result, validators, repository + interface, EF configuration), the `APIKey` V2 command handler (secret pattern), `AuthBase`, `EncryptedData`, `KNContext`, `DependancyInjection.cs`, `AuthenticationStrategyFactory`, `GetAuthenticationFlowQueryHandler`, `AuthenticationFlowStepDtoValidator`, `EditIntegrationMethodURIsCommandHandler`, the migrations folder and `CreateAPIKeyAuthCommandV2HandlerTests`.
- **KloudIdentity-UI** `origin/dev`: `applications/types.ts`, `credentials/types.ts`, `credentials/authMethods.ts`, `credentials/AuthDetailsFields.tsx`, `applications/outbound/types.ts`, `outbound/AuthenticationMethodTab.tsx`, `outbound/methods/RestAuthStepFields.tsx`.

No drift from the LLD's ⑤ anchors.

**Revision 30 Dec 2026 (plan review on KloudIdentity#205):** the SAP-05 group integration is not required. Group membership is sent as extra user action steps instead: **Create User** — step 1 `POST /Users`, step 2 **Assign Group**; **Update User** — step 1 `PATCH /Users/{id}`, step 2 **Assign Group**, step 3 **Remove User from Group**. SAP-04 (which existed only to route SAP-05) is removed with it. `NonSCIMGroupProvider`, the legacy group classes and `AppSettings` are no longer touched. The Portal and UI parts are unchanged (the steps are configured in the existing action-step editor).

## Implementation Placement

| Item | Location |
|---|---|
| Repos / bases | KloudIdentity `dev-2.0`; KloudIdentity-Mgt-Portal `dev-2.0` (`src/Backend`); KloudIdentity-UI `dev` |
| Connector auth (SAP-00a) | `KN.KloudIdentity.Mapper.Domain/Authentication/AuthenticationMethods.cs` (`SAPAriba = 11`), new `SAPAribaAuthentication.cs`; new `KN.KloudIdentity.Mapper/Auth/SAPAribaAuthStrategy.cs`, `IAribaTokenInvalidator.cs`; one branch in `Utils/HttpClientExtensions.cs`; `Utils/AppConstant.cs` new `#region SAP Ariba Integration` (all Ariba constants); `Utils/ServiceExtension.cs` `AddSapAribaAuthentication()` |
| Portal (SAP-00b) | `KN.KI.Domain/Authentication/Entities/AuthenticationMethods.cs` (`SAPAriba = 11`), new `SAPAribaAuthentication.cs`; `KN.KI.Application/Authentication/…` new DTO, endpoint rules, validators, `CreateSAPAribaAuthCommandV2` + handler, `SAPAribaAuthStrategy`, `GetSAPAribaAuthQueryV2` + handler + result; one case each in `AuthenticationStrategyFactory`, `GetAuthenticationFlowQueryHandler`, `AuthenticationFlowStepDtoValidator`; one guard in `EditIntegrationMethodURIsCommandHandler`; `KN.KI.Infrastructure/…` new repository + interface, `SAPAribaAuthConfiguration`, `KNContext` DbSet, DI line, migration `Add_SAPAriba_Authentication` |
| UI (SAP-00c) | `src/features/applications/types.ts`, `credentials/types.ts`, `credentials/authMethods.ts`, `applications/outbound/types.ts`, `outbound/methods/RestAuthStepFields.tsx` (`AuthenticationMethodTab.tsx` picks it up unchanged) |
| Users (SAP-01–03) | new `KN.KloudIdentity.Mapper/MapperCore/IntegrationMethods/PNB/SAPAribaRequestSender.cs`, `SAPAribaIntegration.cs` (builds its own SCIM bodies; no separate payload class); `ServiceExtension.cs` registrations; `Microsoft.SCIM.WebHostSample/appsettings.json` `AppIdToIntegration` |
| Group assignment steps (SAP-02 / SAP-03) | inside `SAPAribaIntegration.cs` (`ProvisionAsync` / `UpdateAsync` group-step branch) (`BuildMemberPatch`, group-step keys); no group class, no provider change |
| Connector tests | new `KN.KloudIdentity.MapperTests/Auth/SerilogCapture.cs`, `Auth/SAPAribaAuthStrategyTests.cs`, `Utils/HttpClientExtensionsTests.cs`, `MapperCore/PNB/SAPAribaTestHttp.cs`, `SAPAribaPayloadTests.cs`, `SAPAribaIntegrationTests.cs`, `SAPAribaGroupStepTests.cs` |
| Portal / UI tests | `KN.KI.UnitTests/Application/Authentication/Commands/V2/CreateSAPAribaAuthCommandV2HandlerTests.cs`, `…/Queries/V2/GetSAPAribaAuthQueryV2HandlerTests.cs`; UI `src/features/credentials/authMethods.sapAriba.test.ts` |
| Delivery | Each repo's work is its own PR (LLD ⑮). Deploy order Mgt-Portal → UI → connector. Wave 1 ships users with their group assignment steps; Wave 3 configures and tests the realms |

## 🟥 PART 1: ARCHITECTURAL CONTEXT & INTENT

The REST integration (`RESTIntegrationV4`) can reach Ariba's URLs. It cannot produce Ariba's token call, its SCIM bodies or a SCIM PatchOp, and its update path would send unpatched attributes with default values (LLD ⑥ G1–G9). So the design adds:
- a new **auth method** `SAPAriba` across the three repos;
- one app-specific **user class** on the Kiosk pattern, which also sends the **group assignment steps** of the user's CREATE and EDIT actions.

No generic class changes behaviour for any other app.

**Auth (SAP-00a/b/c, D2, D3, D10).** Ariba's token call is `POST {TokenUrl}?grant_type=openapi_2lo` with `Authorization: Basic base64(clientId:clientSecret)` and an empty form body. `OAuth2Strategy` posts the credentials in the body with `client_credentials`, so it cannot be used (G1).

Step 1 of the realm's outbound flow becomes a `SAPAriba` step, so that:
- the Portal shows the flow that actually runs;
- users, group assignment and any later Ariba API get the token through `AuthContextV2.GetTokenListAsync`;
- the form shows only Ariba's fields (Client ID, Client secret, Token URL, ANID).

Step 2 stays the existing `APIKey` step with `AuthHeaderName = apiKey`.

**Header branch.** A new enum value would fall to the last `else` of `SetAuthenticationHeaders` (`Authorization: <token>` with no scheme, G2). One additive branch sets `Bearer` and the realm's `x-anId` from the step's `AnId`.

**Token lifecycle (D3).** The cache lives inside the strategy, because a strategy receives only the step details, never the app id.
- **Key:** `TokenUrl + ClientId`.
- **Lifetime:** `expires_in − 120 s`, minimum 30 s; 1440 s when `expires_in` is missing.
- **Parallel requests:** one lock per key, so a burst makes one token call.
- **Key Vault:** the cache is read before Key Vault.
- **Refresh token:** never used.
- **401:** handled by `IAribaTokenInvalidator`; the concrete strategy is registered once, with both interfaces on the same scoped instance.
- **Pods:** each pod keeps its own token.

The Portal stores the step like every other method: its own entity and table, the client secret in Key Vault ("*" in the row), and a case in the flow query that builds the details the connector reads.

**Users (SAP-01–03).** `SAPAribaIntegration : RESTIntegrationV4`, routed by `AppIdToIntegration`, `IntegrationMethod = REST`.
- **Transport.** Every call goes through `SAPAribaRequestSender`, which:
  - builds the client from the auth flow (Bearer + `x-anId` + `apiKey`);
  - adds the fixed `Accept: application/scim+json` (D18);
  - on a 401, evicts the token, builds a new client and retries once (D3).
- **Mapping.** It supplies flat values under plain Ariba names (D4); its `MapAndPreparePayloadAsync` override and static payload helpers in the same class turn them into:
  - the SCIM user (schemas, nested `name`, one work email with `primary`, phone types work / fax, the colon URN extension blocks);
  - the PatchOp: only attributes `IPatchOperationContext` reports as patched (D6), never removing `userName`, `active` or the only email (D20).
- **Deprovision (D7, Kiosk behaviour).**
  - Entra disable / unassign → `replace active false`.
  - Entra DELETE → hard `DELETE`.
  - 409 on delete = already gone.
- **Create conflict (D15).** It is resolved by a `userName eq` filter lookup, so Entra retries are idempotent.
- **404 on PATCH / PUT / DELETE.** One GET distinguishes Ariba's ThirdPartyUser limitation (D19, Warning). The call still fails.

**Group assignment (review decision, replaces SAP-04 / SAP-05).** Entra group provisioning is not used for Ariba. Membership is part of the user flow, through extra action steps that `CreateUserV4` / `UpdateUserV4` already run in `StepOrder`:
- **Create User:** step 1 `POST /Users`; step 2 **Assign Group** = `PATCH /Groups/{groupId}` `{op: add, path: members, value: [{type: User, value: <userName>}]}`, immediately after the user is created.
- **Update User:** step 1 `PATCH /Users/{id}`; step 2 **Assign Group** (`op: add`); step 3 **Remove User from Group** (`op: remove`).
- A step is a group step when its mapping has the destination `assignGroupId` (add) or `removeGroupId` (remove); the step's endpoint is `…/Groups/{0}` and `{0}` is the mapped group id, double-encoded (D13). The member value is the user's `userName`, mapped on the same step.
- The group id comes from the step's mapping (Direct from an Entra attribute, or a Constant), so each realm decides which group is assigned or removed without code.
- An empty group id → the step sends nothing (Information). On update a group step runs only when a Direct attribute of that step was patched, so an unrelated PATCH does not re-send membership.
- `add` answered with 409 (already a member) and `remove` answered with 404 / 409 (not a member) are success + Warning; any other non-2xx fails the step (the step's `IsMandatory` decides whether the flow continues).
- No group class, no `NonSCIMGroupProvider` change, no member resolution, no chunking: one member per call.

**Configuration (SAP-06, D10).** Use one app id per realm, each with its own auth flow, ANID and actions. `appsettings.json` carries only the two class mappings: no headers, no secrets. The test-realm client secret and application key are rotated before go-live (D17).

## 🟨 PART 2: CANONICAL CONTRACT

**Enum (connector, Mgt-Portal and UI share the numeric value):**

| Name | Value | Meaning |
|---|---|---|
| `AuthenticationMethods.SAPAriba` / UI `AuthenticationMethod.SAPAriba` | 11 | SAP Ariba token step: `openapi_2lo` token, `Bearer` + `x-anId` headers. Label "SAP Ariba" |

**Step details. The Portal flow query returns them; the connector deserializes them into `SAPAribaAuthentication`:**

| Property | Type | Rule |
|---|---|---|
| `ClientId` | string | required; part of the cache key |
| `TokenUrl` | string | required, absolute `https` (e.g. `https://api.ariba.com/v2/oauth/token`); part of the cache key |
| `AnId` | string | required; sent as `x-anId` on every SCIM call |
| `KeyVaultReference` | string | `secret-SAPAriba-{recordId}`; Key Vault reference of the encrypted client secret |
| `EncryptedData` | `{ EncryptedValue: "*", IV }` | IV decrypts the client secret with `KI:EncryptionKey` |
| `ClientSecret` (UI ↔ Portal only) | string | the secret on save; `"*"` keeps the stored one; always `"*"` when read |

**Token call and cache:**
```
POST {TokenUrl}?grant_type=openapi_2lo          ("&grant_type=…" when TokenUrl already has a query)
Authorization: Basic base64(ClientId:clientSecret)
Content-Type: application/x-www-form-urlencoded   (empty body)
200 → { "access_token": "…", "expires_in": 1440, … }   (read as JObject)
cache key  ariba-token:{TokenUrl trimmed, lower-case}:{ClientId trimmed}
lifetime   expires_in − 120 s (min 30 s); missing / 0 → 1320 s + Warning
```

**Every SCIM call:**
```
Authorization: Bearer <token>     x-anId: <AnId>     apiKey: <application key>
Accept: application/scim+json     Content-Type: application/scim+json; charset=utf-8   (POST / PUT / PATCH)
```

**Mapping destinations (D4):** `urn:kn:ki:schema:` + one of:
- `userName`, `active`, `displayName`;
- `givenName`, `familyName`;
- `email`, `phoneWork`, `phoneFax`;
- `locale`, `timezone`;
- `managerId`, `passwordAdapter` (Constant `PasswordAdapter1`), `userUuid`.

CREATE step: `Identifier → …:id`. GET step: `UserName → …:userName`.

**User operations:**

| Entra | Ariba | Rule |
|---|---|---|
| POST /Users | `POST /Users` (D4 body) | reply `id` = KI identifier (D8); 409 / "already exists" → `GET /Users?filter=userName eq "x"` → its id, Warning (D15) |
| GET /Users/{id} | `GET /Users/{id}` | 404 → `NotFoundException` |
| PATCH /Users/{id} | `PATCH /Users/{id}` PatchOp | patched attributes only; `emails`, `phoneNumbers`, `name` replaced whole (a half-patched `name` / phone list is merged with the user from one GET); cleared optional → `remove`; cleared `userName` / `active` / email → skipped + Warning (D20); nothing patched → no call |
| disable / unassign | `PATCH` `replace active false` | (D7) |
| PUT /Users/{id} | `PUT /Users/{id}` (D4 body) | every attribute overwritten |
| DELETE /Users/{id} | `DELETE /Users/{id}` | 409 → success + Warning (D7) |
| 404 on PATCH / PUT / DELETE | one `GET /Users/{id}` | `passwordAdapter = ThirdPartyUser` → Warning "KBA 3741522"; the call fails either way (D19) |

**Group assignment steps (USER actions; group id double-encoded, D13):**

| Flow | Step | Ariba call | Rule |
|---|---|---|---|
| Create User | 1 | `POST /Users` | as above |
| Create User | 2 Assign Group | `PATCH /Groups/{groupId}` `{op: "add", path: "members", value: [{type: "User", value: <userName>}]}` | runs right after step 1; empty group id → no call; 409 → success + Warning |
| Update User | 1 | `PATCH /Users/{id}` | as above |
| Update User | 2 Assign Group | `PATCH /Groups/{groupId}` `op: "add"` | only when a Direct row of the step is patched; 409 → success + Warning |
| Update User | 3 Remove User from Group | `PATCH /Groups/{groupId}` `op: "remove"`, same value | only when a Direct row of the step is patched; 404 / 409 → success + Warning |

Group-step mapping destinations (`urn:kn:ki:schema:` +): `assignGroupId` (add) or `removeGroupId` (remove), plus `userName`. Endpoint `…/Groups/{0}`, verb PATCH.

**Settings (connector):**
```
IntegrationMappings.AppIdToIntegration      { "<appId>": "SAPAribaIntegration" }
```

**Interfaces:**
```
IAribaTokenInvalidator { void Invalidate(object authConfig); }
SAPAribaAuthStrategy : IAuthStrategy, IAribaTokenInvalidator
SAPAribaRequestSender  CreateClientAsync(appConfig) · SendAsync(appConfig, buildRequest, operation, corrId)  (401 → invalidate + one retry)
```

**Errors (LLD ⑫):**

| Case | Result | Log |
|---|---|---|
| Missing / invalid step field | `ArgumentException` naming the field | — |
| Token call non-2xx / no `access_token` | `AuthenticationException`; nothing cached | Error: token host, status |
| 401 on a SCIM call | invalidate, new client, retry once; then fail | Warning on retry; Error on the second 401 (hint: region pair, D21) |
| 400 / 412 / 413 / 5xx | `HttpRequestException` with status and body ≤ 500 chars | Error: AppId, CorrelationID, operation, status, truncated body |
| Group step without `userName` | nothing sent, `ArgumentException` | — |
| Group step: add 409 / remove 404 or 409 | success | Warning: group id, AppId, CorrelationID |

## 🟨 PART 2B: IMPLEMENTATION PHASES (MILESTONES)

### Wave 1 — SAP-00a (KloudIdentity)

#### Phase 1: Contracts
- **Logic:**
  - `SAPAriba = 11` with a doc comment;
  - the `SAPAribaAuthentication` record and `IAribaTokenInvalidator`;
  - every SAP Ariba constant of the plan in a new `#region SAP Ariba Integration` of `AppConstant`: grant type, `x-anId`, cache prefix, skew / fallback / minimum lifetimes, the media type, schema URNs, PatchOp URN, `ThirdPartyUser`, body log limit.
- **Agent Instruction:** "Add only the enum value, the record, the interface and the constants."
- **Checkpoint:** solution builds. Commit `feat(auth): add SAPAriba auth method contracts (SAP-00a)`.

#### Phase 2: Strategy
- **Logic:** `SAPAribaAuthStrategy(IOptions<AppSettings>, ISecretManager, IHttpClientFactory, IMemoryCache)` does, in order:
  1. validate the details;
  2. on a cache hit, return the token;
  3. take the key's lock and read the cache again;
  4. read and decrypt the secret;
  5. send the token call through `IHttpClientFactory`;
  6. if the reply is non-2xx, not JSON, or has no token, throw `AuthenticationException`;
  7. cache the token for `ComputeLifetime(expires_in)`.

  `Invalidate(object)` removes the key.
- **Agent Instruction:** "The Basic header and the secret exist only in local variables; never log them, the token or the reply body."
- **Checkpoint:** T-1, T-3, T-21, T-22, T-25, T-26 (first half), T-20 (strategy leg) green. Commit `feat(auth): add SAPAribaAuthStrategy with token cache (SAP-00a)`.

#### Phase 3: Header branch
- **Logic:** before the final `else` of `SetAuthenticationHeaders`, add `else if (method == AuthenticationMethods.SAPAriba)`. It:
  - deserializes the details;
  - requires `AnId`;
  - sets `Bearer`;
  - removes, then adds, `x-anId`.
- **Agent Instruction:** "Add the branch only. Do not reorder, reformat or change any other branch."
- **Checkpoint:** T-23, T-24 green. Commit `feat(auth): set Bearer and x-anId for the SAPAriba method (SAP-00a)`.

#### Phase 4: Registration
- **Logic:** `AddSapAribaAuthentication()`:
  - `AddScoped<SAPAribaAuthStrategy>()`;
  - `IAuthStrategy` and `IAribaTokenInvalidator` as factories returning that instance.

  It is called right after `DotRezAuthStrategy`.
- **Agent Instruction:** "Do not register the strategy directly as `IAuthStrategy` (that would create a second instance)."
- **Checkpoint:** T-26 (same instance in one scope) green; Release build clean. Commit `feat(auth): register SAPAribaAuthStrategy (SAP-00a)`.

### Wave 1 — SAP-00b (KloudIdentity-Mgt-Portal)

#### Phase 5: Store and return the SAPAriba step
- **Logic:**
  - **Enum and entity:** enum `SAPAriba = 11`; entity `SAPAribaAuthentication : AuthBase` with `ClientId`, `TokenUrl`, `AnId`, owned `EncryptedData ClientSecret`, `KeyVaultReference`.
  - **Table:** EF configuration (table `SAPAribaAuthentication`), `KNContext` DbSet, repository + interface, DI, migration `Add_SAPAriba_Authentication`.
  - **Validation:** `SAPAribaAuthDto` + validator; `CreateSAPAribaAuthCommandV2` + validator (all fields required; `TokenUrl` absolute https).
  - **Save:** handler with the APIKey-V2 secret flow: Key Vault reference `secret-SAPAriba-{recordId}`; `"*"` keeps the stored secret and IV; the row stores `"*"`. An unknown token host is logged as a Warning (D21).
  - **Read:** `GetSAPAribaAuthQueryV2` + handler + result, returning `ClientId`, `TokenUrl`, `AnId`, `KeyVaultReference`, `EncryptedData` and `ClientSecret = "*"`.
  - **Wiring:** Portal `SAPAribaAuthStrategy` (save strategy); one case each in `AuthenticationStrategyFactory`, `GetAuthenticationFlowQueryHandler` and `AuthenticationFlowStepDtoValidator`.
  - **D21:** `SAPAribaEndpointRules`, plus one guard in `EditIntegrationMethodURIsCommandHandler` that rejects an action endpoint repeating `/api/mds/v1/prod`.
- **Agent Instruction:** "Copy the SoapTokenPlacement set file by file and the APIKey V2 secret handling. Generate the migration with `dotnet ef`; the diff must contain only the new table."
- **Checkpoint:** Portal tests green; the flow query for a SAPAriba step returns the contract of PART 2; Release build clean. Commits `feat(auth): add SAPAriba authentication storage (SAP-00b)`, `feat(auth): add SAPAriba migration (SAP-00b)`.

### Wave 1 — SAP-00c (KloudIdentity-UI)

#### Phase 6: "SAP Ariba" step form
- **Logic:**
  - **Types:** enum `SAPAriba = 11` + label; `anId` in `AuthDetailsDraft` and `emptyAuthDetails`.
  - **`authMethods.ts`:**
    - `SPECS[SAPAriba]` = Client ID, Client secret (masked), Token URL, ANID, all required;
    - label and help for `anId`;
    - the https rule in `validateAuthDetails`;
    - a `SAPAriba` case in `authDetailsPayload` and `toAuthDetailsDraft`;
    - `sapAribaTokenUrlWarning` (D21, a warning, not an error).
  - **`outbound/types.ts`:** `SAPAriba` added to `outboundAuthenticationMethods`.
  - **`RestAuthStepFields.tsx`:**
    - `SAPAriba` in `restAuthMethods` / `restAuthMethodLabel`;
    - validated and rendered through the shared kit (`AuthDetailsFields`), plus the token-host warning line.
- **Agent Instruction:** "Outbound only; the inbound tab is not changed. `AuthenticationMethodTab.tsx` needs no edit."
- **Checkpoint:** lint, type-check and the new vitest file green. Commit `feat(auth): add SAP Ariba outbound auth step (SAP-00c)`.

### Wave 1 — SAP-01 / SAP-02 / SAP-03 (KloudIdentity)

#### Phase 7: SAP-01 — sender, class, registration, mapping
- **Logic:**
  - **`SAPAribaRequestSender`:**
    - `CreateClientAsync`: `GetTokenListAsync(Outbound)` → `SetAuthenticationHeaders` per step → fixed `Accept`;
    - `SendAsync`: on a 401, invalidate every SAPAriba step, build a new client and retry once with a freshly built request;
    - static helpers: `ScimContent`, `FormatEndpoint` (encode once; twice for groups), `CollectionEndpoint`, `FilterEndpoint` (quoted, escaped), `Truncate` (500), `IsConflict`.
  - **`SAPAribaIntegration : RESTIntegrationV4`:**
    - overrides `CreateHttpClientAsync` (the sender) and `PrepareHttpContent` (scim+json);
    - no `GetAuthenticationAsync` override.
  - **Registration:** `SAPAribaRequestSender` and `IIntegrationBaseV2 → SAPAribaIntegration`.
  - **appsettings:** `saparibabuyer` / `saparibasourcing` → `SAPAribaIntegration`.
- **Checkpoint:** T-2, T-4, T-20 green. Commit `feat(sap-ariba): add SAPAribaIntegration and request sender (SAP-01)`.

#### Phase 8: SAP-02 — user body, content type, create
- **Logic:**
  - **`SAPAribaIntegration.BuildUser`** (static helper of the `MapAndPreparePayloadAsync` override): D4 shape; empty values left out; `active` boolean (true when not mapped); extension schemas added only when their value exists; colon URN keys written verbatim.
  - **`MapAndPreparePayloadAsync`:** base mapper → `BuildUser`.
  - **`ProvisionAsync`:**
    - requires `userName` and a POST step;
    - a 2xx reply → base `GetIDValue` (first create step only);
    - a conflict → `userName eq` lookup;
    - a non-first create step → null;
    - a group step (Phase 10) → the Assign Group call, null.
  - **`GetAsync`:** GET `/Users/{id}`; 404 → `NotFoundException`.
- **Checkpoint:** T-5, T-6, T-12, T-13 green. Commit `feat(sap-ariba): build SCIM user body and handle create conflicts (SAP-02)`.

#### Phase 9: SAP-03 — PatchOp, deactivate, delete, ThirdPartyUser
- **Logic:**
  - **Patched set:** `UpdateAsync` re-maps the flat values from the EDIT step's schemas, then builds the patched set from the Direct rows whose `IsPatched(SourceValue)` is true (`passwordAdapter`, a Constant, never).
    - Not captured → keys with a value, no removes, Warning.
  - **Merge:** a half-patched `name` / phone list → one GET for the current user.
  - **Ops:** `BuildPatch` (D6, D20): skipped keys logged; no op → no call.
  - **`ReplaceAsync`:** PUT.
  - **`DeleteAsync`:** DELETE; 409 → success; a non-DELETE step keeps the base soft-delete.
  - **404 on PATCH / PUT / DELETE:** D19 GET + Warning, then fail.
- **Checkpoint:** T-7–T-11, T-27, T-28 green. Commit `feat(sap-ariba): send SCIM PatchOp for patched attributes (SAP-03)`.

#### Phase 10: SAP-02 / SAP-03 — group assignment steps
- **Logic:**
  - **Payload helpers (in `SAPAribaIntegration`):** keys `assignGroupId`, `removeGroupId`; `IsGroupStep(flat)`; `BuildMemberPatch(op, userName)` = PatchOp `{op, path: "members", value: [{type: "User", value: userName}]}`; `BuildGroupStep(flat)` = `{ op, groupId, userName }` (internal, never sent).
  - **`MapAndPreparePayloadAsync`:** a group step returns `BuildGroupStep`; every other step returns `BuildUser` (unchanged).
  - **`ProvisionAsync`:** a group step on CREATE (step 2) → `PATCH {endpoint with groupId double-encoded}` add; returns null, so the identifier from step 1 is kept.
  - **`UpdateAsync`:** a group step on EDIT (step 2 add, step 3 remove) → runs only when a Direct row of the step is patched (not captured → when the group id has a value); then the same PATCH.
  - **Rules:** `userName` required on a group step (`ArgumentException`); empty group id → no call, Information; add 409 → success + Warning; remove 404 / 409 → success + Warning; other non-2xx → `HttpRequestException` (truncated body); 401 → sender retry.
  - **Logs:** `[SAPAribaIntegration]` Information "User assigned to group" / "User removed from group" with group id, AppId, CorrelationID; audit `CreateLogAsync` (`LogType.Provision` on create, `LogType.Edit` on update).
- **Agent Instruction:** "Do not add a group class, an `AppSettings` property or any `NonSCIMGroupProvider` change."
- **Checkpoint:** T-30–T-35 green. Commit `feat(sap-ariba): add group assignment steps to user create and update (SAP-02 / SAP-03)`.

### Wave 3 — SAP-06 (all, manual)

#### Phase 11: Configuration, rotation, test-realm run
- **Logic:**
  - deploy Mgt-Portal → UI → connector;
  - rotate the test-realm client secret and application key first;
  - per realm in the Portal: REST outbound, step 1 SAP Ariba (Client ID, secret, Token URL, ANID), step 2 API key (`apiKey`), USER actions on `https://openapi.ariba.com/api/mds/v1/prod/scim/…` (base path not repeated), mapping per D4: CREATE step 1 `POST …/Users`, step 2 Assign Group `PATCH …/Groups/{0}` (`assignGroupId`, `userName`); EDIT step 1 `PATCH …/Users/{0}`, step 2 Assign Group (`assignGroupId`, `userName`), step 3 Remove User from Group (`removeGroupId`, `userName`); Entra group provisioning left off for these apps;
  - the LLD ⑯ checklist on the test realm before Wave 1 is closed (id vs userName, charset, conflict body, ANIDs, site variant; add of an existing member and remove of a non-member return codes);
  - a runbook note in the ops wiki.
- **Checkpoint:** ⑯ answered and recorded; a test user is created, assigned to its group, moved to another group and removed from the first one on the test realm.

## 🟧 PART 2C: DEVIATIONS FROM THE LLD

| # | Plan | LLD | Why |
|---|---|---|---|
| 1 | The token reply is read as a `JObject` (`access_token`, `expires_in`); no new type | The review's sketch names `AribaTokenResponse` | The existing `TokenResponse.ExpiresIn` is a non-nullable `int`, so `"expires_in": null` would fail instead of taking D3's 1440 s fallback. |
| 2 | `Invalidate(object authConfig)` | The review's sketch uses `dynamic` | Same behaviour; the interface stays free of `dynamic` dispatch. |
| 3 | T-3 is checked on the cache entry's expiry and `ComputeLifetime`, plus a real-cache "within lifetime → no call" test | T-3: "after `expires_in − 120 s` → new call" | `IMemoryCache` has no clock a test can move; the expiry written proves the rule deterministically. |
| 4 | A half-patched `name` (only givenName or only familyName) or phone list (only work or only fax) is merged with the user from one `GET` before the whole object / array is replaced | D6: "replace per changed top-level attribute" | `UpdateUserV4` applies the PATCH to an empty user, so a plain replace of `name` with only the patched half would wipe the other half in Ariba. Filtered paths are rejected by Ariba (400, review's Postman test), so a merge is the only safe way. |
| 5 | `SAPAribaIntegration` overrides `ProvisionAsync`, `GetAsync`, `UpdateAsync`, `ReplaceAsync` and `DeleteAsync` | ⑨ says the base `ProvisionAsync` / `GetAsync` / `ReplaceAsync` / `DeleteAsync` run | The base methods throw on any non-2xx before the class could apply the 401 retry (D3), the create conflict (D15), the delete 409 (D7) or the ThirdPartyUser check (D19). The overrides keep the base's step checks, identifier logic (`GetIDValue`, `IsFirstCreateStep`) and audit logs. |
| 6 | No group integration (SAP-04 / SAP-05 removed, D11, D12, D14, T-14–T-19, T-29 dropped). Group membership is sent by user action steps: CREATE step 2 Assign Group; EDIT step 2 Assign Group, step 3 Remove User from Group | ⑨ / ⑩ / ⑮: Wave 2 group integration through `IGroupIntegration` and `SAPAribaGroupIntegration` | Plan review decision on KloudIdentity#205: SAP-05 is not required; membership follows the user's create / update. D13 (double-encoded group ids) still applies. New tests T-30–T-35. |
| 7 | `UpdateAsync` re-maps the flat values from the EDIT step's schemas | D6 builds the PatchOp "from the D4 SCIM body" | The payload `UpdateUserV4` passes is already the D4 body (from `MapAndPreparePayloadAsync`), whose flat keys are gone; the patched set is matched on the mapping rows' destinations. Same result. |
| 8 | D21 region pair: the Portal logs a Warning and the UI shows a warning when the token host is not a known Ariba token host, and names the API host that pairs with it | D21: "token host and action host must be the same region pair — a warning" | The auth step and the actions are saved by separate requests, so neither save sees the other's host. The doubled base path is rejected in `EditIntegrationMethodURIsCommandHandler` for every app (that path is never valid). |
| 9 | New `SAPAribaRequestSender` (client, Accept, 401 retry, encoding / filter / truncation helpers) | ⑧ lists no shared component | Keeps the auth and retry rule in one place for user and group-step calls, and testable without the integration class. |
| 10 | `active` defaults to `true` in the create / replace body when not mapped | D4: "`active` is a boolean" | Ariba requires `active` on create; Entra always maps it, so this only guards a missing mapping. |
| 11 | One plan for all waves and repos | ⑮: "plans are written per wave" | Requested: one plan, delivered phase by phase. Each repo's work is still its own PR, in the deploy order of ⑮. |

## 🟦 PART 3: TECHNICAL CONSTRAINTS & GUARDRAILS
- **Additive only.**
  - **Connector shared code:** one enum value, one header branch and DI lines.
  - **Not touched:** `OAuth2Strategy`, `ApiKeyStrategy`, `AuthContextV2`, `RESTIntegrationV4`, `JSONParserUtilV2`, `UpdateUserV4`, `CreateUserV4`, `AppSettings`, `NonSCIMGroupProvider`, the legacy group classes, any other `SetAuthenticationHeaders` branch.
  - **Portal shared code:** one enum value, one case in each of three switch points, one DI line, one DbSet and the base-path guard.
- **HTTP:**
  - never `new HttpClient()`; use `IHttpClientFactory.CreateClient()`;
  - never `refresh_token`;
  - cache before Key Vault.
- **Encoding:** filter values are quoted and escaped; group ids are double-encoded; user ids are encoded once. No Entra value is put into a URL unencoded.
- **Group steps:** one member per call; the group id only from the step's mapping; nothing sent when it is empty.
- **Logging (blocking gate):**
  - prefixes `[SAPAribaAuthStrategy]`, `[SAPAriba]` (sender), `[SAPAribaIntegration]`, with AppId and CorrelationID;
  - Information on success paths, Warning on retry / conflict / 409 / already-member / not-a-member / skipped required attributes / ThirdPartyUser / fallback lifetime, Error on failures;
  - bodies truncated to 500 characters; never a token, secret, Basic value, client id, application key or user list;
  - every success writes the existing audit entry (`CreateLogAsync` / `CreateLogEntity`).
- **Secrets:** Key Vault only, through the Portal and `ISecretManager`. Nothing secret in `appsettings`, tests, plans, commits or PRs; tests use fake values. The real Ariba credentials from the application note are never copied anywhere and are rotated before go-live.
- **Repo hygiene:** never stage `appsettings.Development.json`, a local `.csproj` change or the UI `.env.example`; stage by explicit path.

## 🟩 PART 4: VERIFICATION & DEFINITION OF DONE

| Artifact | Task |
|---|---|
| `SAPAriba = 11`, `SAPAribaAuthentication`, `IAribaTokenInvalidator`, `SAPAribaAuthStrategy`, header branch, `AddSapAribaAuthentication()`, Ariba constants | SAP-00a |
| Portal enum, entity, table + migration, repository, DTO, rules, validators, command / query + handlers, save strategy, factory / flow-query / step-validator cases, base-path guard | SAP-00b |
| UI enum + label, `anId` draft field, SAP Ariba spec / payload / read-back / https rule / token-host warning, outbound picker | SAP-00c |
| `SAPAribaRequestSender`, `SAPAribaIntegration`, registrations, `AppIdToIntegration` entries | SAP-01 |
| `MapAndPreparePayloadAsync` override + `BuildUser`, create / get overrides | SAP-02 |
| `BuildPatch`, update / replace / delete overrides, D19 check | SAP-03 |
| Group assignment steps: `BuildMemberPatch`, `BuildGroupStep`, create step 2 (SAP-02), update steps 2 and 3 (SAP-03) | SAP-02 / SAP-03 |
| Realm configuration, rotation, ⑯ results, runbook note | SAP-06 |

**Verification scenarios (LLD ⑭):**
- [ ] **T-1** token request: `POST`, `?grant_type=openapi_2lo`, `Basic base64(id:secret)`, form content type, empty body.
- [ ] **T-2** SCIM client: `Bearer <token>`, `apiKey`, `x-anId` from the step's `AnId`, `Accept: application/scim+json`.
- [ ] **T-3** within the lifetime → no second token call; cache expiry = `expires_in − 120 s`.
- [ ] **T-4** 401 → one invalidation, one retry; a second 401 fails.
- [ ] **T-5** create body: schemas, nested `name`, one work email with `primary`, colon-URN extension blocks, boolean `active`, empty values omitted.
- [ ] **T-6** `Content-Type: application/scim+json` on POST / PUT / PATCH.
- [ ] **T-7** PATCH of displayName only → one `replace`; `active` not sent.
- [ ] **T-8** PATCH of email → `replace emails` with the whole array.
- [ ] **T-9** PATCH `active=false` / `true` → `replace active` only, boolean.
- [ ] **T-10** nothing mapped is patched → no HTTP call.
- [ ] **T-11** delete → `DELETE`; 409 → success.
- [ ] **T-12** the create reply's `id` becomes the identifier.
- [ ] **T-13** create 409 → `userName eq` lookup → existing id.
- ~~T-14–T-19~~ removed with the group integration (PART 2C #6).
- [ ] **T-20** no secret, token, application key or full body in captured logs (strategy and integration legs).
- [ ] **T-21** 20 parallel token calls on an empty cache → one token request.
- [ ] **T-22** cache hit → no `ISecretManager` call.
- [ ] **T-23** `SAPAriba` branch → `Bearer` and exactly one `x-anId`.
- [ ] **T-24** `OAuth2`, `APIKey`, `Basic`, `Bearer`, an unknown method and `None` → headers unchanged.
- [ ] **T-25** `expires_in` missing / 0 → 1320 s; 100 → 30 s.
- [ ] **T-26** after `Invalidate` the next call fetches a new token; `IAuthStrategy` (SAPAriba) and `IAribaTokenInvalidator` are one instance per scope.
- [ ] **T-27** PATCH clearing `userName`, `active` or the only email → no `remove` op.
- [ ] **T-28** 404 on PATCH for a ThirdPartyUser → distinct Warning, call fails; 404 for a missing user → normal error.
- ~~T-29~~ removed with the group integration (PART 2C #6).
- [ ] **T-30** CREATE step 2 (Assign Group) → `PATCH /Groups/{id}` with `op: add`, `path: members`, `value: [{type: User, value: <userName>}]`, scim+json; the identifier from step 1 is kept.
- [ ] **T-31** EDIT step 2 (Assign Group) and step 3 (Remove User from Group) with the group attribute patched → one `add` to the new group, one `remove` from the old group, in step order.
- [ ] **T-32** empty group id → no HTTP call; EDIT group step whose Direct rows are not patched → no HTTP call.
- [ ] **T-33** group id `A/B` → `A%252FB` in the path (D13).
- [ ] **T-34** add 409 → success + Warning; remove 404 / 409 → success + Warning; add 400 → `HttpRequestException` with the truncated body.
- [ ] **T-35** group step without `userName` → `ArgumentException`, nothing sent; 401 on a group step → invalidate + one retry.
- [ ] **Portal:** new step → secret in Key Vault, row `"*"`; edit with `"*"` keeps secret and IV; non-https `TokenUrl` rejected; doubled base path rejected; the flow query returns the PART 2 contract with `ClientSecret = "*"`.
- [ ] **UI:** SAP Ariba listed in the outbound picker; four required fields, secret masked; payload carries only those fields; https rule; token-host warning.
- [ ] **Deviation 4:** a givenName-only PATCH keeps Ariba's familyName; a fax-only PATCH keeps the work phone.

```bash
# connector
cd /d/workspace/KloudIdentity
dotnet build Microsoft.SCIM.sln -c Release
dotnet test KN.KloudIdentity.MapperTests/KN.KloudIdentity.MapperTests.csproj -c Release --no-build --filter "FullyQualifiedName~SAPAriba|FullyQualifiedName~HttpClientExtensionsTests|FullyQualifiedName~AuthContextV2Tests|FullyQualifiedName~ASNBKioskIntegrationTests|FullyQualifiedName~RESTIntegrationV4"
# Mgt-Portal
cd /d/workspace/KloudIdentity-Mgt-Portal/src/Backend
dotnet build -c Release
dotnet test KN.KI.UnitTests -c Release --no-build --filter "FullyQualifiedName~SAPAriba|FullyQualifiedName~AuthenticationFlow|FullyQualifiedName~AuthenticationStrategyFactory"
# UI
cd /d/workspace/KloudIdentity-UI
npm run lint && npx tsc --noEmit && npx vitest run src/features/credentials/authMethods.sapAriba.test.ts
```

Each new test is checked to fail when its line of production code is broken, then restored. Kiosk, BO, REST V4, group and existing auth tests stay green unchanged. All tests are local and mocked; nothing calls Ariba or writes to Azure.

## ⬜ PART 5: IMPACT & DEPENDENCIES
- **Impacted components:**
  - connector: `HttpClientExtensions` (one branch), DI, `appsettings.json` (two mapping lines);
  - Portal: three switch points, DI, context, the base-path guard;
  - UI: the outbound step picker.
  - No existing app's behaviour changes.
- **Order:** SAP-00a → SAP-01 → SAP-02 → SAP-03 inside the connector; group assignment steps (Phase 10) after SAP-03; SAP-00b and SAP-00c in parallel in their repos; SAP-06 last.
- **Deploy:** Mgt-Portal (with migration) → UI → connector. The connector may merge first (an unused enum value and unmapped classes harm nothing). A realm can be configured only after the Portal and UI are deployed.
- **Contract between repos:** the enum value 11 and the step-detail names of PART 2 (`ClientId`, `TokenUrl`, `AnId`, `KeyVaultReference`, `EncryptedData`; `ClientSecret` UI ↔ Portal).
- **Before Wave 1 is closed:** ⑯ item 1 (`id` vs `userName`) answered on the test realm (D8).

**Anti-drift log**
- **Auth and headers:**
  - Do NOT override `GetAuthenticationAsync` for Ariba (LLD r1 did; r2 removed it).
  - Do NOT key the token cache by app id, read Key Vault before the cache, add a distributed cache or use `refresh_token`.
  - Do NOT put `x-anId`, `Accept` or any secret in `AppIntegrationConfigs` / `appsettings.json` (D10, D17, D18).
  - Do NOT change any other branch of `SetAuthenticationHeaders`, or `RESTIntegrationV4`, `JSONParserUtilV2`, `CreateUserV4`, `UpdateUserV4`, `NonSCIMGroupProvider` or the legacy group classes.
- **User calls:**
  - Do NOT send a filtered path (`emails[type eq "work"].value`); Ariba returns 400. Replace the whole array.
  - Do NOT treat a 404 on PATCH / PUT / DELETE as success, even for a ThirdPartyUser (D19).
  - Do NOT `remove` `userName`, `active` or the only email (D20).
  - Do NOT patch `passwordAdapter`; it is a Constant.
- **Group assignment:**
  - Do NOT add a group integration class, `AppIdToGroupIntegration` or a provider route (removed by review).
  - Do NOT put a group id in a URL without double encoding (D13).
  - Do NOT send a group step on update when none of its Direct attributes was patched.
- **Logs:** Do NOT log tokens, secrets, the application key, the client id or full bodies (D16).
