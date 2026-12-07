# Spec: simulating the Teams bot channel (Bot Connector + Azure Bot Service auth) in GraphSimulator

Status: research spec, ready to implement. Written 2026-12-04.
Scope: make a **real, unmodified** Teams bot work against GraphSimulator through Dev Proxy 4.1. The bot can be built
with the Microsoft 365 Agents SDK for .NET (the primary target), the Teams SDK, or the legacy Bot Framework SDK v4. A
persona posts in a simulated chat or channel. The simulator then POSTs a signed Activity to the bot. The bot replies
through the simulated Bot Connector, and the reply becomes a `chatMessage` in Graph state.

Baseline versions, checked on nuget.org with `dotnet package search --exact-match` on 2026-12-04:

| Package | Latest stable | Notes |
|---|---|---|
| `Microsoft.Agents.Hosting.AspNetCore`, `Microsoft.Agents.Authentication.Msal`, `Microsoft.Agents.Builder`, `Microsoft.Agents.Core`, `Microsoft.Agents.Connector`, `Microsoft.Agents.Extensions.Teams`, `Microsoft.Agents.Extensions.MSTeams` | **1.9.205** | Prereleases `1.10.x-beta` exist. Source tag `v1.9.205` was released 2026-10-19. |
| `Microsoft.Teams.Apps` (Teams SDK) | **2.2.1** | Source tag `v2.2.1` was released 2026-11-10. |
| `Microsoft.Bot.Builder.Integration.AspNet.Core` (legacy BF SDK v4) | 4.23.1 | Archived. See §8. |
| `Microsoft.AspNetCore.Authentication.JwtBearer` | 11.0.0 | |

Version sources: the nuget.org package listing [53] and the GitHub releases [43][55].

All Agents SDK source references below are pinned to tag `v1.9.205`, which is what the stable packages ship. The
`main` branch of Agents-for-net is already `1.10-beta`.

---

## 0. Decisions that matter most (read first)

1. **Inbound token = a classic ABS token.** Use `iss = https://api.botframework.com`, `aud = <bot appId GUID>`, a
   `serviceurl` claim, plus `nbf`/`exp`. Sign it RS256 with a key that is published at
   `https://login.botframework.com/v1/.well-known/keys`. Do **not** add `ver` together with an `appid`/`azp` that
   differs from `aud`. The Agents SDK would classify that token as agent-to-agent and would request the wrong outbound
   token (§2.3.2).
2. **Botframework JWKS keys must not carry an `issuer` member, and must carry `endorsements: ["msteams"]`.**
   `EnableAadSigningKeyIssuerValidation()` (Agents SDK, Teams SDK) checks a key's `issuer` against the token and
   requires a `tid` claim whenever that member is present [44]. The legacy BF SDK rejects a key with no endorsement
   for the activity's `channelId` [51]. The simulator's existing Entra JWKS adds `issuer` to its key, so publish a
   **separate** botframework JWKS document. Use a **distinct RSA key pair** for it. With distinct keys, a token
   signed for one issuer cannot validate against the other issuer's metadata, which keeps the negative tests
   meaningful (§6 C3).
3. **Serve both metadata paths.** The Agents SDK and the BF SDK fetch `/v1/.well-known/openidconfiguration` [25][52].
   The Teams SDK fetches `/v1/.well-known/openid-configuration` (with a hyphen) [46].
4. **`serviceUrl` must be byte-identical in the activity and in the `serviceurl` claim**, with a canonical lowercase
   host and a trailing `/`. Each SDK compares it differently:
   - Agents SDK: host only, and a mismatch only logs a warning unless the OutboundHostValidator is enabled [27].
   - Teams SDK: exact ordinal string compare [48].
   - BF SDK: whole-string compare, case-insensitive, and the claim is mandatory [50].
5. **The bot answers `202 Accepted` for messages and replies later on a separate connection.** The Agents SDK
   `CloudAdapter` queues non-invoke activities in the background and returns 202 [27]. The simulator must therefore
   dispatch to the bot **outside** its store gate, so the bot's reply request can take the gate.
6. **The connector must return `200` or `202` for DELETE, not `204`.** For POST and PUT it must return `200`, `201` or
   `202` with a JSON body `{"id": "..."}`. The Agents SDK treats any other status as an error, and DELETE accepts only
   200 and 202 [30].
7. **The simulated Entra must accept `botframework.com` as a tenant** (for multi-tenant bots) and must have a resource
   principal for `https://api.botframework.com` [1][11]. Today `EntraProtocolHandler.IsKnownTenant` accepts only
   `common`, `organizations`, `consumers`, the tenant GUID and the tenant domain, so a multi-tenant bot currently gets
   `invalid_tenant`.
8. **The Agents SDK only validates inbound tokens outside the Development environment.**
   `AddAgentAuthorization(..., forceEnable: null)` enables JWT validation only when the environment is not
   Development [38]. E2E runs must pass `forceEnable: true` or set `ASPNETCORE_ENVIRONMENT=Production`.

---

## 1. Actors, hosts and flow

```
persona (Graph POST chatMessage)                                   real bot process (ASP.NET Core, :3978)
        │ HTTPS via Dev Proxy                                         ▲  1. POST /api/messages  (direct HTTP, no proxy)
        ▼                                                             │     Authorization: Bearer <ABS JWT>
Dev Proxy 4.1 ──► GraphSimulatorPlugin ── BotChannelDispatcher ───────┘
                  │  graph.microsoft.com            (after the chatMessage commits, outside the store gate)
                  │  login.microsoftonline.com      ◄── 3. bot: client_credentials token  (via Dev Proxy)
                  │  login.botframework.com         ◄── 2. bot: OpenID metadata + JWKS     (via Dev Proxy)
                  │  smba.trafficmanager.net        ◄── 4. bot: POST v3/conversations/{id}/activities[/{replyTo}]
                  ▼                                        (via Dev Proxy) → becomes chatMessage from.application(bot)
            SimulationEngine (YAML packs, in-memory state)
```

- Steps 2 and 3 are cached by the bot. Step 2 is the OpenID `ConfigurationManager`, which auto-refreshes every 12 h
  by default [24]. Step 3 is MSAL plus the per-resource cache in `MsalAuth`, which refreshes a token 30 s before it
  expires [33].
- Dev Proxy only intercepts the URLs listed in `urlsToWatch` [17]. Add the new hosts in §4 to the plugin entry.
- The plugin's own `HttpClient` that calls the bot must bypass any proxy (`UseProxy = false`), like the simulator's
  existing LLM client. Otherwise the request loops back into Dev Proxy.

---

## 2. Inbound: channel → bot

### 2.1 HTTP request

```http
POST {messagingEndpoint}                       e.g. http://localhost:3978/api/messages
Content-Type: application/json; charset=utf-8
Authorization: (scheme "Bearer", then a space, then the JWT from §2.2)

<Activity JSON, §2.4>
```

How the bot answers. In the Agents SDK, the `CloudAdapter` does the following [27]:

- `405` for a non-POST request.
- `400` when the activity fails validation. The required fields are `type`, `conversation.id`, `channelId` and
  `from.id` [35]. Invoke, event and command activities also need `name`.
- `400` when the `serviceUrl` check fails and the OutboundHostValidator is enabled.
- Otherwise it queues message and conversationUpdate activities and returns **`202`** with an empty body.
- `invoke` activities, and activities with `deliveryMode` `expectReplies` or `stream`, are processed inline. The
  response body is the invoke response or the replies.

JwtBearer returns `401` when authorization is enabled and the token is missing or invalid.

### 2.2 Inbound bearer token (what the simulator mints)

The spec of the ABS → bot token [1]:

- It is sent in `Authorization: Bearer`.
- `iss` = `https://api.botframework.com`.
- `aud` = the bot's Microsoft App ID.
- It must be inside its validity window. Clients allow 5 minutes of clock skew.
- It is RS256-signed with a key from the OpenID keys document.
- It has a `serviceurl` claim equal to the activity's `serviceUrl`.

The doc's example header carries `typ`, `alg`, `x5t` and `kid` [1].

```jsonc
// header
{ "alg": "RS256", "typ": "JWT", "kid": "<botframework key id>", "x5t": "<same as kid>" }
// payload (minimal = what the docs require; do NOT add ver/appid/azp/tid)
{
  "serviceurl": "https://smba.trafficmanager.net/teams/",
  "nbf": 1764843330,
  "exp": 1764846930,              // ~1 h (the docs' example spans 3900 s)
  "iss": "https://api.botframework.com",
  "aud": "5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90"   // bot appId; MUST be a GUID for the Agents SDK
}
```

- The Agents SDK refuses to start if any `TokenValidation:Audiences` value is not a GUID [24]. The Teams SDK also
  accepts `api://{clientId}` and `api://botid-{clientId}` as audiences [45].
- Why there is no `ver`/`appid`: `AgentClaims.IsAgentClaim` returns true when a `ver` claim is present, `aud` is not
  `https://api.botframework.com`, and `appid` (ver 1.0) or `azp` (ver 2.0) differs from `aud` [26]. In that case the
  outbound token is requested for `api://{appid}` with scope `{appid}/.default` instead of the Bot Framework scope
  [26][29]. Leaving `ver` out keeps the token on the ABS path.
- Cache one token per (bot, serviceUrl) and re-mint it 5 minutes before `exp`.

**OpenID metadata**, served at `GET https://login.botframework.com/v1/.well-known/openidconfiguration` and also at
`.../v1/.well-known/openid-configuration` for the Teams SDK. The content follows the docs' example [1]:

```json
{
  "issuer": "https://api.botframework.com",
  "authorization_endpoint": "https://invalid.botframework.com",
  "jwks_uri": "https://login.botframework.com/v1/.well-known/keys",
  "id_token_signing_alg_values_supported": ["RS256"],
  "token_endpoint_auth_methods_supported": ["private_key_jwt"]
}
```

**JWKS**, served at `GET https://login.botframework.com/v1/.well-known/keys`. It is standard JWK plus an
`endorsements` array per key [1]:

```json
{ "keys": [ {
  "kty": "RSA", "use": "sig", "kid": "<kid>", "x5t": "<kid>",
  "n": "<base64url modulus>", "e": "AQAB",
  "x5c": ["<base64 DER of a currently-valid self-signed cert>"],
  "endorsements": ["msteams"]
} ] }
```

- No `issuer` member. If one is present, `EnableAadSigningKeyIssuerValidation` requires a `tid` claim in the token
  and an issuer match [44].
- If `x5c` is present, the certificate must be inside its validity period. The validator checks the signing key's
  lifetime [44]. The existing `SigningKeys` certificate is valid from today−1d to today+2y, so it qualifies.
- Bots must refresh the keys at least every 24 h, and new keys can appear at any time [1].

### 2.3 How each SDK validates. Config keys, checks and hosts contacted

#### 2.3.1 Microsoft 365 Agents SDK (.NET, 1.9.205)

Validation is wired by `AddAgentAspNetAuthentication`. This helper ships as sample code (`samples/Shared/AspNetExtensions.cs`),
not in a package. Every sample links it in, and you copy it into your project [24][40].

Config section `TokenValidation` [24]:

| Key | Default | Effect |
|---|---|---|
| `Audiences` (required) | none | Must be GUIDs, or startup fails. Becomes `ValidAudiences`. |
| `TenantId` | none | Adds `https://sts.windows.net/{tid}/` and `https://login.microsoftonline.com/{tid}/v2.0` to the issuers. |
| `ValidIssuers` | `https://api.botframework.com` plus `sts.windows.net` and `login.microsoftonline.com/.../v2.0` for the tenants `d6d49420-f39b-4df7-a1dc-d59a935871db`, `f8cdef31-a31e-4b4a-93e4-5f571e91255a` and `69e9b82d-4842-4902-8d1e-abc5b98a55e8` | Overrides the issuer list. |
| `AzureBotServiceTokenHandling` | `true` | When the token's `iss` is the BF issuer, use `AzureBotServiceOpenIdMetadataUrl`. |
| `AzureBotServiceOpenIdMetadataUrl` | `https://login.botframework.com/v1/.well-known/openidconfiguration` | ABS keys. |
| `OpenIdMetadataUrl` | `https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration` | Keys for every non-BF token. |
| `OpenIdMetadataRefresh` | 12 h | `ConfigurationManager.AutomaticRefreshInterval`. |
| `IsGov`, `AzureBotServiceOnly`, `AllowDynamicTenantIssuers`, `AllowedCallers` | false / empty | `AllowedCallers` applies only to non-BF tokens. |

The JwtBearer parameters are `ValidateIssuer`, `ValidateAudience`, `ValidateLifetime` and `ValidateIssuerSigningKey`,
all true, with `ClockSkew = 5 min`, `RequireSignedTokens` and `EnableAadSigningKeyIssuerValidation()` [24]. For
non-BF tokens, `OnTokenValidated` additionally requires `tid` to match the issuer's tenant [24][26]. The metadata is
fetched with `new HttpClient()` [24]. Only the default proxy and the default trust store apply to it, so see §5.4.

After authentication, `CloudAdapter.ValidateServiceUrl` compares the host of the `serviceurl` claim with the host of
`activity.serviceUrl`. A mismatch is a warning, unless `OutboundHostValidator:Enabled=true` turns it into a 400 [27].
When the OutboundHostValidator is enabled, its built-in allowlist contains `botframework.com`,
`smba.trafficmanager.net`, `teams.microsoft.com`, `teams.microsoft.us`, `graph.microsoft.com`, `sharepoint.com`,
`svc.ms` and `blob.core.windows.net`. It blocks loopback and private addresses unless `AllowPrivateNetworkAddresses`
is set [28]. Keep it **disabled** for the simulator (§7).

Hosts the Agents SDK contacts:

- `login.botframework.com`, for the metadata and JWKS above.
- `login.microsoftonline.com`:
  - the common v2 metadata, but only if a non-BF token arrives;
  - the token endpoint, §3.1.
- The activity's `serviceUrl`, for the connector calls in §3.2.
- `api.botframework.com` (the user token service), but only when OAuth/SSO is used [25][29].

#### 2.3.2 Outbound-audience selection (why the inbound claims matter)

`RestChannelServiceClientFactory` chooses the audience and scopes for the connector token as follows [29][26]:

- If `IsAgent()` is true, it uses `api://{appid}` with scope `{appid}/.default`.
- Otherwise it uses `https://api.botframework.com`, and the scopes come from the connection's configured `Scopes`.

The connection itself is chosen through `ConnectionsMap` by `serviceUrl`.

Anonymous mode applies only when the inbound identity has **no claims at all**. If auth is not configured but a bearer
token is sent, the SDK still parses the token's claims without validating them [39]. The SDK then still acquires an
outbound token [32].

#### 2.3.3 Teams SDK (`Microsoft.Teams.Apps` 2.2.1) differences

- Config lives in the `AzureAd` section: `ClientId`, `TenantId`, `Instance`, and `ClientCredentials:0` with
  `SourceType: ClientSecret` and `ClientSecret` [46][57]. The legacy `Teams` section is deprecated in favour of
  `AzureAd` [46]. Optional keys `BotFramework:OpenIdMetadataUrl` and `BotFramework:BotTokenIssuer` override the
  defaults [46].
- The default BF metadata URL is `https://login.botframework.com/v1/.well-known/openid-configuration`, with a hyphen
  [46].
- For non-BF issuers, the keys come from `{Instance}{tid ?? "botframework.com"}/v2.0/.well-known/openid-configuration`
  [45]. Valid audiences are `clientId`, `api://clientId` and `api://botid-clientId` [45].
- Entra-issued (non-BF) tokens whose caller app is not the Agent 365 platform app `5a807f24-c9de-44ee-a3a7-329e88a00ffc`
  are flagged as a disallowed caller [45]. This is another reason to keep the classic BF issuer.
- `BotApplication` throws when the `serviceurl` claim is present and differs **ordinally** from
  `activity.ServiceUrl.ToString()` [48].
- The outbound token is an app-only token for scope `https://api.botframework.com/.default`, acquired through
  Microsoft.Identity.Web [47].
- Connector paths:
  - `POST {serviceUrl}/v3/conversations/{id}/activities/`, with a **trailing slash**.
  - `PUT .../activities/{activityId}`.
  - The experimental `POST .../v3/conversations/{chatOrChannelId}/replyChains/{rootActivityId}` [49].
- IDs are escaped with `Uri.EscapeDataString` [49].

#### 2.3.4 Legacy Bot Framework SDK v4 differences

- `ChannelValidation` requires a `serviceurl` claim. It throws `Missing serviceurl claim` or `serviceurl claim
  mismatch` when the claim is absent, or when it does not equal the activity's `serviceUrl` (whole string,
  case-insensitive) [50].
- `JwtTokenExtractor` looks up the signing key's endorsements. It throws when the key has no endorsement for the
  activity's `channelId`, or, outside the emulator and skill paths, when the key has no endorsements at all [51]. The
  docs require a 403 in that case [1].
- Its default multi-tenant authority is `https://login.microsoftonline.com/botframework.com`, with OAuth scope
  `https://api.botframework.com` [52].

### 2.4 Activity JSON the simulator sends

These rules come from the Activity protocol spec [4].

- Channels **MUST** include `serviceUrl` (A2300). Agents treat it as stable (A2304).
- Include `timestamp` in UTC with a `Z` (A2040, A2043).
- Include `conversation.isGroup`, `conversation.name` and `conversation.conversationType` when available (A2081,
  A2084).
- Use the same account IDs everywhere, so agents can compare `membersAdded[].id` with `recipient.id` (A7510).

Common Teams fields, mirrored from the documented payloads [2][10]:

- `channelId: "msteams"`.
- `from`: `{id: "29:…", name, aadObjectId}`.
- `recipient`: `{id: "28:<appId>", name}`.
- `channelData.tenant.id`.
- `conversation.tenantId`.
- `entities[]` with `clientInfo`.
- `locale`.

IDs used below: tenant `b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b` (simulator default); bot appId
`5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90` (a new fixture).

**(a) Personal (1:1) message.** The shape follows the docs' personal example [2]. Personal conversation IDs are
opaque `a:…` strings [2][54].

```json
{
  "type": "message",
  "id": "1764843330123",
  "timestamp": "2026-12-04T10:15:30.123Z",
  "localTimestamp": "2026-12-04T11:15:30.123+01:00",
  "serviceUrl": "https://smba.trafficmanager.net/teams/",
  "channelId": "msteams",
  "from": { "id": "29:1q8…megan", "name": "Megan Bowen", "aadObjectId": "<megan user id>" },
  "conversation": { "conversationType": "personal", "tenantId": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b", "id": "a:1Xk…" },
  "recipient": { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90", "name": "Echo Bot" },
  "textFormat": "plain",
  "text": "hello",
  "attachments": [ { "contentType": "text/html", "content": "<p>hello</p>" } ],
  "entities": [ { "type": "clientInfo", "locale": "en-US", "country": "US", "platform": "Web", "timezone": "Europe/Berlin" } ],
  "channelData": { "tenant": { "id": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b" } },
  "locale": "en-US",
  "localTimezone": "Europe/Berlin"
}
```

**(b) Group chat with an @mention.** Mentions travel as `entities` of type `mention`, with `mentioned {id, name}` and
`text`. The message text contains `<at>…</at>` markup [6]. Group chat IDs use the `19:…@thread.v2` form [54].

```json
{
  "type": "message", "id": "1764843400456", "timestamp": "2026-12-04T10:16:40.456Z",
  "serviceUrl": "https://smba.trafficmanager.net/teams/", "channelId": "msteams",
  "from": { "id": "29:1q8…megan", "name": "Megan Bowen", "aadObjectId": "<megan user id>" },
  "conversation": { "isGroup": true, "conversationType": "groupChat", "tenantId": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b",
                    "id": "19:3f2a…@thread.v2", "name": "Launch prep" },
  "recipient": { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90", "name": "Echo Bot" },
  "textFormat": "plain",
  "text": "<at>Echo Bot</at> ping",
  "entities": [
    { "type": "mention", "text": "<at>Echo Bot</at>",
      "mentioned": { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90", "name": "Echo Bot" } },
    { "type": "clientInfo", "locale": "en-US" }
  ],
  "channelData": { "tenant": { "id": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b" } },
  "locale": "en-US"
}
```

How the Agents SDK strips mentions [36][37]:

- `RemoveMentionText(recipient.id)` removes the mention text **only** for mentions whose `mentioned.id` equals
  `recipient.id` exactly. It removes `mention.text` from `activity.text` with a case-insensitive regex. When `text` is
  null, it removes `<at>{mentioned.name}</at>`.
- `NormalizeMentions` (default `true`) also strips the bot's mention entities and removes the remaining `<at>` tags.
- `RemoveRecipientMention` also defaults to `true`.

So `mentioned.id` must be exactly `28:<appId>`, and `entity.text` must occur verbatim in `text`.

**(c) Channel post that @mentions the bot.**

- The conversation is the channel thread: `19:…@thread.tacv2`, with `;messageid=<rootId>` for a thread [6][10].
- `channelData.team.id` is the General channel thread ID. `team.aadGroupId` is the Graph team (group) ID [10].
- The value of `;messageid=` for a brand-new root post (its own ID) is an assumption based on the docs' channel
  example. It is unverified.

```json
{
  "type": "message", "id": "1764843500789", "timestamp": "2026-12-04T10:18:20.789Z",
  "serviceUrl": "https://smba.trafficmanager.net/teams/", "channelId": "msteams",
  "from": { "id": "29:1q8…megan", "name": "Megan Bowen", "aadObjectId": "<megan user id>" },
  "conversation": { "isGroup": true, "conversationType": "channel", "tenantId": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b",
                    "id": "19:7c1d…@thread.tacv2;messageid=1764843500789" },
  "recipient": { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90", "name": "Echo Bot" },
  "textFormat": "plain",
  "text": "<at>Echo Bot</at> status?",
  "entities": [ { "type": "mention", "text": "<at>Echo Bot</at>",
                  "mentioned": { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90", "name": "Echo Bot" } } ],
  "channelData": {
    "channel": { "id": "19:7c1d…@thread.tacv2", "name": "Retail" },
    "team": { "id": "19:a0b1…@thread.tacv2", "name": "Mark 8 Project Team", "aadGroupId": "<graph team id>" },
    "tenant": { "id": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b" }
  },
  "locale": "en-US"
}
```

**(d) Install events.** The rules come from the docs' payloads and handler table [10]:

- **Personal install**: send a `conversationUpdate` whose `membersAdded` contains both the bot `28:<appId>` and the
  user `29:…`. The conversation is the personal `a:…` conversation.
- **Team install**: send a `conversationUpdate` with `membersAdded: [{ "id": "28:<appId>" }]`.
  - The conversation is the selected channel, with `isGroup: true` and `conversationType: "channel"`.
  - `channelData` contains `settings.selectedChannel.id`, `team {id, name, aadGroupId}` and `tenant`.
  - Optionally add `eventType: "teamMemberAdded"` (the handler table's event). The docs' own install sample omits it.
- **Also send** an `installationUpdate` with `"action": "add"`, the same conversation and channelData, and
  `channelData.settings.backgroundInstall` when applicable [10][7].
- Uninstall sends `installationUpdate` with `"action": "remove"` [10].
- Use `id: "f:<guid>"` for event activities, as in the docs [10].

```json
{
  "type": "conversationUpdate", "id": "f:9a3c2f0e-6b1d-4c7a-8e2f-0d1c2b3a4f5e", "timestamp": "2026-12-04T10:10:00.000Z",
  "serviceUrl": "https://smba.trafficmanager.net/teams/", "channelId": "msteams",
  "from": { "id": "29:1q8…megan", "aadObjectId": "<megan user id>" },
  "conversation": { "conversationType": "personal", "tenantId": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b", "id": "a:1Xk…" },
  "recipient": { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90", "name": "Echo Bot" },
  "membersAdded": [ { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90" },
                    { "id": "29:1q8…megan", "aadObjectId": "<megan user id>" } ],
  "channelData": { "tenant": { "id": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b" } }
}
```

Other Teams events, out of scope for v1 but with the same envelope:

- `messageUpdate` with `channelData.eventType` `editMessage` or `undeleteMessage`.
- `messageDelete` with `softDeleteMessage`.
- `conversationUpdate` with `channelCreated`, `channelRenamed`, `channelDeleted`, `teamRenamed`, `teamArchived`, and
  so on [2][10].

### 2.5 ID formats and mapping to Graph state (simulator design)

| Concept | Bot Framework form | Graph form | Mapping rule |
|---|---|---|---|
| Bot account | `28:<appId>` [2] | `teamworkApplicationIdentity {id: appId, applicationIdentityType: "bot"}` [20] | Fixed. |
| User account | `29:<opaque>` [2] + `aadObjectId` | user `id` | `29:` + base64url(SHA-256(tenantId + "\|" + userId))[..43]. The connector must also accept a raw `aadObjectId` as a member ID, as docs allow when creating conversations [7]. |
| Personal conversation | `a:<opaque>` [2][54] | chat `19:<guid>_<guid>@unq.gbl.spaces` [22] | `a:` + base64url(chatId) (reversible). Store the map. |
| Group chat | `19:…@thread.v2` [54] | chat ID `19:…@thread.v2` | Identity (the simulator already mints `@thread.v2` group chat IDs). |
| Channel | `19:…@thread.tacv2` (`;messageid=<root>` for a thread) [10][6] | channel ID | Split on `;messageid=` to find the channel and the root message. |
| Team | `channelData.team.id` = General channel thread ID; `aadGroupId` = Graph team ID [10] | team ID | Look up the General channel of the team. |
| Message activity ID | numeric string, for example `1485983408511` [2] | `chatMessage.id` | Use the **same** value in both directions. The connector's `{"id"}` response is the new `chatMessage.id`. |

### 2.6 When the simulator delivers an activity

- The bot must be installed in the conversation's scope (`personal`, `groupChat` or `team`) [23]. Model this as
  `teamsAppInstallation` under `/users/{id}/teamwork/installedApps`, `/chats/{id}/installedApps` and
  `/teams/{id}/installedApps`. Today the pack's `installedApps` is a stub that returns `[]`.
- Personal chat with the bot: every user message is delivered.
- Group chats and channels: deliver only messages that @mention the bot. With RSC
  (`ChatMessage.Read.Chat` / `ChannelMessage.Read.Group`), deliver all messages; RSC-delivered messages may not contain
  a mention [6].
- Never deliver messages whose `from.application.id` is the bot. This prevents echo loops.
- Graph → activity conversion:
  - An HTML body `<at id="0">Echo Bot</at> ping` whose first `mentions` entry has `mentioned.application.id == appId` [21] becomes
    `text: "<at>Echo Bot</at> ping"` plus a mention entity, as in §2.4(b).
  - Keep the original HTML as the first attachment, with `contentType: text/html` [2].

### 2.7 Handling the bot's HTTP response

- `202` or `200`: delivered. Record the delivery with the activity ID, the bot and the HTTP status (for assertions).
- `401` or `403`: auth failure. Log it at error level with the token's `iss`, `aud` and `kid`. Do not retry.
- `400`: invalid activity or `serviceUrl` rejected (§2.1). Log the body.
- Connection refused or timeout (bot not running): log a warning. Optionally queue and retry with backoff, which the
  real ABS does in some form.
- `invoke`: parse the body as `{status, body}` (InvokeResponse). This is out of scope for the echo bot.

---

## 3. Outbound: bot → connector

### 3.1 Token acquisition by the bot

The scope is always `https://api.botframework.com/.default` [1][11][47].

| Bot type | Request | Source |
|---|---|---|
| Single-tenant (recommended; new multi-tenant bots are deprecated, §8) | `POST https://login.microsoftonline.com/{botTenantId}/oauth2/v2.0/token` with `grant_type=client_credentials&client_id=…&client_secret=…&scope=https%3A%2F%2Fapi.botframework.com%2F.default` | [1][11] |
| Multi-tenant | the same against `https://login.microsoftonline.com/botframework.com/oauth2/v2.0/token` | [1][11] |
| User-assigned managed identity | MSI endpoint with `resource=https://api.botframework.com&client_id=<msi client id>`. In the Agents SDK this is `AuthType: UserManagedIdentity`, which calls `AcquireTokenForManagedIdentity(resourceUrl)` [33]. The simulator already serves IMDS `169.254.169.254/metadata/identity/oauth2/token`. | [1][11][33] |

Agents SDK specifics:

- `Connections:{name}:Settings` keys are `AuthType` (default `ClientSecret`), `ClientId`, `ClientSecret`,
  `AuthorityEndpoint`, `TenantId` and `Scopes` [11].
- With `AuthorityEndpoint` set, MSAL uses it as the authority. Otherwise it uses `https://login.microsoftonline.com/{TenantId}`
  [33].
- MSAL's `HttpClient` comes from `IHttpClientFactory` under the name **`MSALClientFactory`** [34].
- The token response must be standard JSON: `token_type`, `expires_in`, `ext_expires_in` and `access_token` [1].
  The simulator already emits this.
- MSAL may first call instance discovery (`/common/discovery/instance`), which the simulator already implements
  (unverified for this exact MSAL version).

Token the connector receives. The docs' example has `aud: https://api.botframework.com`,
`iss: https://sts.windows.net/<tenant>/` and `appid: <bot appId>` [1].

Simulator changes:

1. Seed a resource service principal with `servicePrincipalNames: ["https://api.botframework.com"]` so that
   `ResolveResource` succeeds. Its access tokens should be v1 tokens (`iss=https://sts.windows.net/{tid}/`, `appid`).
2. Accept the tenant aliases `botframework.com` and `d6d49420-f39b-4df7-a1dc-d59a935871db` in `IsKnownTenant`. For
   those, issue `iss=https://sts.windows.net/d6d49420-f39b-4df7-a1dc-d59a935871db/` and `tid` set to the same GUID.
   The docs' example issuer is this tenant [1].
3. Seed the bot's application and service principal (appId and secret) in the simulated tenant.

### 3.2 Connector REST API (host `smba.trafficmanager.net`, any path prefix)

`serviceUrl` prefixes vary: `/teams/`, `/amer/`, `/emea/`, `/amer-client-ss.msg/` and so on [2][7][10]. Route on
everything after `/v3/`. Paths are relative to `serviceUrl`. The Agents SDK encodes IDs with
`HttpUtility.UrlEncode`, giving lowercase `%3a`, `%40`, `%3b`, `%3d`, while the Teams SDK uses `Uri.EscapeDataString`
[30][49]. So **percent-decode each path segment** before lookup, and accept an optional trailing `/`.

| Op | Method + path | Request | Success response | SDK expectations |
|---|---|---|---|---|
| Reply to activity | `POST v3/conversations/{conversationId}/activities/{activityId}` | Activity | `201` `{"id":"<newMessageId>"}` | Used when `replyToId` is set, which the SDK does for normal replies [32]. Accepts 200/201/202. An empty body becomes `{"id":""}` [30]. |
| Send to conversation | `POST v3/conversations/{conversationId}/activities` (Teams SDK adds a trailing `/`) | Activity | `201` `{"id":…}` | [5][30][49] |
| Update activity | `PUT v3/conversations/{conversationId}/activities/{activityId}` | Activity (`type: message`, new `text`) | `200` `{"id":…}` | Return a JSON body; the SDK reads it [30]. |
| Delete activity | `DELETE v3/conversations/{conversationId}/activities/{activityId}` | none | **`200`** (or `202`), empty | `204` throws in the Agents SDK [30]. |
| Create conversation | `POST v3/conversations` | `ConversationParameters {bot, members[], channelData.tenant.id, isGroup, tenantId, topicName, activity}` [5][7] | `201` `{"id":"a:…", "activityId"?, "serviceUrl"?}` (`ConversationResourceResponse`) [5][7] | Accepts 200/201/202 [30]. |
| Get members | `GET v3/conversations/{conversationId}/members` | none | `200` `[ChannelAccount…]` | Only 200 is accepted [30]. |
| Get member | `GET v3/conversations/{conversationId}/members/{memberId}` | none | `200` ChannelAccount | [5] |
| Paged members | `GET v3/conversations/{conversationId}/pagedmembers?pageSize=&continuationToken=` | none | `200` `{"members":[…],"continuationToken":null}` | [5][31] |
| Activity members | `GET v3/conversations/{conversationId}/activities/{activityId}/members` | none | `200` `[…]` | [5][31] |
| Teams: team details | `GET v3/teams/{teamId}` | none | `200` `{id, name, aadGroupId, channelCount, memberCount, type}` | Used by `TeamsInfo` [42]. |
| Teams: channel list | `GET v3/teams/{teamId}/conversations` | none | `200` `{"conversations":[{id, name, type}]}` | [42] |
| Teams SDK reply chain (experimental) | `POST v3/conversations/{chatOrChannelId}/replyChains/{rootActivityId}` | Activity | `201` `{"id":…}` | [49] |
| Not implemented | anything else, for example `v1/meetings/…` or `v3/batch/…` [42] | | `405` or `404` with `ErrorResponse` | Errors use `{"error":{"code","message"}}` [5]. |

Typical reply the simulator will receive from the Agents SDK echo bot. The shape is derived from the incoming
conversation reference: `from`/`recipient` swapped, `replyToId` = incoming `id`, and `inputHint` defaulting to
`acceptingInput` [32].

```http
POST https://smba.trafficmanager.net/teams/v3/conversations/a%3a1Xk…/activities/1764843330123
Authorization: (scheme "Bearer", then the bot's Entra access token; aud https://api.botframework.com)
Content-Type: application/json; charset=utf-8

{ "type": "message", "channelId": "msteams", "serviceUrl": "https://smba.trafficmanager.net/teams/",
  "from": { "id": "28:5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90", "name": "Echo Bot" },
  "recipient": { "id": "29:1q8…megan", "name": "Megan Bowen", "aadObjectId": "<megan user id>" },
  "conversation": { "conversationType": "personal", "tenantId": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b", "id": "a:1Xk…" },
  "replyToId": "1764843330123", "text": "echo: hello", "inputHint": "acceptingInput" }
```

Response: `201 {"id":"1764843331456"}`.

`ChannelAccount` for member APIs: `{id, name, aadObjectId, role}` [5]. The Teams extensions also read `givenName`,
`surname`, `email`, `userPrincipalName` and `userRole`; fill these from the Graph user.

Activity types the connector must accept:

- `message`. Persist it.
- `typing`. Return `200`/`201` with an ID and do **not** persist it. `StartTypingTimer` defaults to false in the
  Agents SDK [37], but the Teams SDK sample sends typing [56].
- `invokeResponse` never reaches the connector [32].
- Anything else: accept and log it.

### 3.3 Auth checks on connector calls

The docs say that a token which is well-formed, unexpired and issued by the Entra login service is authorized, and
that further checks ensure the token belongs to the bot that sent the request [1]. The simulator should implement:

1. Missing or malformed `Authorization: Bearer` → `401` with ErrorResponse code `Unauthorized`.
2. The JWT signature validates against the simulator's Entra signing key. `alg` is RS256. `exp`/`nbf` hold with
   5 minutes of skew. Otherwise → `401`.
3. `aud` is `https://api.botframework.com` (optionally also the Bot Framework resource appId GUID). Otherwise → `401`.
4. `iss` is `https://sts.windows.net/{tid}/` or `https://login.microsoftonline.com/{tid}/v2.0`, for `tid` in
   {simulated tenant, `d6d49420-f39b-4df7-a1dc-d59a935871db`}. Otherwise → `401`.
5. The caller app ID (`appid` for v1, `azp` for v2) equals the bot registered for that conversation, which is the
   bot whose `28:` ID was the activity's `recipient`. Otherwise → `403`.
6. The conversation exists → otherwise `404`. The activity ID exists for update, delete and reply → otherwise `404`.

### 3.4 Turning a reply into Graph state

- Chat (personal or group):
  - `POST` an internal `create(in='/chats/{chatId}/messages')` with
    `from = {"application": {"id": appId, "displayName": botName, "applicationIdentityType": "bot"}, "user": null}`
    [19][20].
  - `body = {"contentType": "html", "content": <escaped text>}`.
  - Chats have no threads; Graph `replyToId` applies only to channel messages [18].
- Channel: if the conversation ID has `;messageid=R`, create the message as a reply of `R` (Graph `replyToId = R`).
  Otherwise create a new root post [18].
- Bot mentions in the reply (`<at>Name</at>` plus a mention entity) become `<at id="0">Name</at>` with
  `mentions[] = [{id: 0, mentionText, mentioned: {user: …}}]` [21].
- Attachments with `contentType: application/vnd.microsoft.card.adaptive` go into `chatMessage.attachments` unchanged,
  with the content serialized as a string.
- The `from` default in `teams.yaml` derives from `caller.oid`. Bypass it with a system-caller create that sets `from`
  explicitly.
- `PUT` updates `body` and `lastEditedDateTime`. `DELETE` sets `deletedDateTime`, as `softDelete` does.

---

## 4. Hosts to simulate and route through Dev Proxy

| Host | Paths | Returns | Status today |
|---|---|---|---|
| `login.botframework.com` | `GET /v1/.well-known/openidconfiguration`, `GET /v1/.well-known/openid-configuration`, `GET /v1/.well-known/keys` | §2.2 documents | **new** |
| `smba.trafficmanager.net` | `{prefix}/v3/conversations/…`, `{prefix}/v3/teams/…` | §3.2 | **new** |
| `login.microsoftonline.com` | `/{tenant}/oauth2/v2.0/token` (client credentials, scope `https://api.botframework.com/.default`), `/common/discovery/instance`, `/common/v2.0/.well-known/openid-configuration` | existing handler | **extend**: `botframework.com` tenant alias, the Bot Framework resource SP |
| `169.254.169.254` | `/metadata/identity/oauth2/token?resource=https://api.botframework.com` | MSI token | existing; needs the resource SP |
| `graph.microsoft.com` | chats, channels, messages, `installedApps` | Graph state | **extend** `installedApps` and bot delivery hooks |
| `api.botframework.com` | user token service (`api/usertoken/*`) [31] | only for OAuth/SSO bots | optional, not v1 |
| `smba.infra.gcc.teams.microsoft.com`, `smba.infra.gov.teams.microsoft.us`, `smba.infra.dod.teams.microsoft.us` | sovereign `/teams` [7] | §3.2 | optional |

Add these entries to `urlsToWatch` of `GraphSimulatorPlugin` in `devproxyrc.json`:

```json
"https://login.botframework.com/*",
"https://smba.trafficmanager.net/*",
"https://api.botframework.com/*"
```

New pack data. The YAML shape is to be decided; suggested `packs/bots.yaml`:

```yaml
bots:
  - appId: 5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90
    name: Echo Bot
    appType: SingleTenant            # SingleTenant | MultiTenant | UserAssignedMSI
    messagingEndpoint: http://localhost:3978/api/messages
    serviceUrl: https://smba.trafficmanager.net/teams/   # canonical: lowercase host + trailing slash
    rsc: []                          # e.g. [ChatMessage.Read.Chat, ChannelMessage.Read.Group]
    teamsAppId: 0d8c…                # appCatalogs/teamsApps id whose definition references the bot
settings:
  botChannel:
    dispatchTimeoutSeconds: 15
    tokenLifetimeSeconds: 3600
```

Seed: the bot's application and service principal (with a `_secrets` entry), the resource SP for
`https://api.botframework.com`, and an app-catalog `teamsApp` entry. Persist the botframework signing key across runs
if possible (§7, risk R5).

---

## 5. Minimal sample: an Agents SDK echo bot on .NET 11

Suggested location for later: `samples/GraphSimulator.TeamsBot` (not created by this research task). It uses packages
`Microsoft.Agents.Hosting.AspNetCore` and `Microsoft.Agents.Authentication.Msal` at **1.9.205**, the latest stable
release [53].

The packages target `net8.0;net10.0`, which a `net11.0` app can consume. `Hosting.AspNetCore` already brings in
`Microsoft.AspNetCore.Authentication.JwtBearer`, `Microsoft.IdentityModel.Validators` and
`System.IdentityModel.Tokens.Jwt` transitively. The sample's copied `AspNetExtensions.cs` needs these.

### 5.1 `GraphSimulator.TeamsBot.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Agents.Hosting.AspNetCore" Version="1.9.205" />
    <PackageReference Include="Microsoft.Agents.Authentication.Msal" Version="1.9.205" />
  </ItemGroup>
</Project>
```

### 5.2 `Program.cs`

This is async end to end, with no blocking waits. The pattern follows the EmptyAgent sample [40]:
`AddAgentDefaults` → `AddAgent` → `AddAgentAuthorization(b => b.AddAgentAspNetAuthentication())` → `UseAgents` →
`MapDefaultAgentEndpoints` (`POST /api/messages`) [38].

```csharp
using GraphSimulator.TeamsBot;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.Agents.Storage;

var builder = WebApplication.CreateBuilder(args);

// Every SDK HttpClient made by IHttpClientFactory (MSAL "MSALClientFactory", the Bot Connector client) goes through
// Dev Proxy, and TLS is validated against the Dev Proxy root only. The JWT metadata client is covered in AspNetExtensions.
if (DevProxySettings.Current is { } proxy)
{
    builder.Services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(proxy.CreateHandler));
}

builder.Services.AddSingleton<IStorage, MemoryStorage>();

builder.AddAgentDefaults()
    .AddAgent<EchoAgent>()
    // forceEnable: validate inbound JWTs even in Development (the default only enables it outside Development).
    .AddAgentAuthorization(b => b.AddAgentAspNetAuthentication(), forceEnable: true);

var app = builder.Build();
app.UseAgents();                 // UseAuthentication + UseAuthorization (+ header propagation)
app.MapDefaultAgentEndpoints();  // GET / and POST /api/messages, requiring auth because authorization is configured
await app.RunAsync();
```

### 5.3 `EchoAgent.cs`

```csharp
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Core.Models;

namespace GraphSimulator.TeamsBot;

public sealed class EchoAgent : AgentApplication
{
    public EchoAgent(AgentApplicationOptions options) : base(options)
    {
        OnConversationUpdate(ConversationUpdateEvents.MembersAdded, WelcomeAsync);
        OnActivity(ActivityTypes.Message, EchoAsync, rank: RouteRank.Last);
    }

    // Teams sends membersAdded containing the bot itself when the app is installed (personal, group chat, team).
    private static async Task WelcomeAsync(ITurnContext turnContext, ITurnState turnState, CancellationToken cancellationToken)
    {
        foreach (var member in turnContext.Activity.MembersAdded ?? [])
        {
            if (member.Id == turnContext.Activity.Recipient.Id)
            {
                await turnContext.SendActivityAsync("Hi! I echo what you say. In channels and group chats, @mention me.",
                    cancellationToken: cancellationToken);
            }
        }
    }

    // AgentApplicationOptions.RemoveRecipientMention/NormalizeMentions (both default true) have already removed
    // "<at>Echo Bot</at>" from Activity.Text, so "@Echo Bot ping" arrives as "ping".
    private static async Task EchoAsync(ITurnContext turnContext, ITurnState turnState, CancellationToken cancellationToken)
    {
        var text = (turnContext.Activity.Text ?? string.Empty).Trim();
        await turnContext.SendActivityAsync(MessageFactory.Text($"echo: {text}"), cancellationToken);
    }
}
```

### 5.4 Proxy and trust (`DevProxySettings.cs`), plus the one patch to `AspNetExtensions.cs`

Copy `samples/Shared/AspNetExtensions.cs` (MIT) from Agents-for-net `v1.9.205` [24]. It creates its OpenID
`ConfigurationManager`s with `new HttpClient()`, which ignores `IHttpClientFactory` defaults [24]. Replace both
occurrences of `new HttpClient()` with `DevProxySettings.CreateMetadataClient()`.

The settings class mirrors `samples/GraphSimulator.Agent/AgentOptions.cs` (same env vars `DEVPROXY_URL` and
`DEVPROXY_ROOT_CERT`, and the same custom-root chain check):

```csharp
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace GraphSimulator.TeamsBot;

public sealed record DevProxySettings(Uri ProxyUrl, X509Certificate2? Root)
{
    public static DevProxySettings? Current { get; } = FromEnvironment();

    public static HttpClient CreateMetadataClient() =>
        Current is { } proxy ? new HttpClient(proxy.CreateHandler()) : new HttpClient();

    public SocketsHttpHandler CreateHandler()
    {
        var handler = new SocketsHttpHandler { Proxy = new WebProxy(ProxyUrl), UseProxy = true };
        if (Root is { } root)
        {
            // Never disables validation: the chain must end in the Dev Proxy root, and the host name must match.
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => IsIssuedBy(root, certificate, errors);
        }

        return handler;
    }

    private static DevProxySettings? FromEnvironment()
    {
        var url = Environment.GetEnvironmentVariable("DEVPROXY_URL");
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var rootPath = Environment.GetEnvironmentVariable("DEVPROXY_ROOT_CERT");
        return new DevProxySettings(new Uri(url),
            string.IsNullOrEmpty(rootPath) ? null : X509Certificate2.CreateFromPem(File.ReadAllText(rootPath)));
    }

    private static bool IsIssuedBy(X509Certificate2 root, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            return false;
        }

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}
```

`ConfigureHttpClientDefaults` configures **all** `HttpClient` instances created by the factory [16]. That covers
MSAL's `MSALClientFactory` client [34] and the connector client named after `RestChannelServiceClientFactory` [29].

**Zero-code alternative, for black-box or unmodified bots.** On Linux, `HttpClient.DefaultProxy` is read from
`HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY` and `NO_PROXY`. This covers `new HttpClient()` and the default factory
handlers alike [14]. .NET on Linux finds trusted roots through OpenSSL, which honours `SSL_CERT_FILE` and
`SSL_CERT_DIR`. .NET falls back to `/etc/ssl/certs` only when `SSL_CERT_DIR` is **not** explicitly set and the default
directory has no usable certificates [15]. To pin trust to the Dev Proxy root, set
`SSL_CERT_FILE=<scratch>/devproxy-root.pem` **and** `SSL_CERT_DIR=<scratch>/empty-dir`. This only works if every host
the bot talks to is intercepted by Dev Proxy; a pass-through host would then fail TLS, which is the desired strictness.
Never install the Dev Proxy root in the system store, and run Dev Proxy with an isolated `HOME`.

### 5.5 `appsettings.json`

The key names come from the Agents SDK docs and the EmptyAgent sample [11][41]. `AgentApplication` options default
to `RemoveRecipientMention: true`, `NormalizeMentions: true` and `StartTypingTimer: false` [37].
`OutboundHostValidator` defaults to off [28].

```jsonc
{
  "TokenValidation": {
    "Audiences": [ "5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90" ],   // bot appId (GUID)
    "TenantId": "b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b"
    // ValidIssuers left empty => https://api.botframework.com + ABS tenants + this tenant's v1/v2 issuers
  },
  "AgentApplication": {
    "StartTypingTimer": false,
    "RemoveRecipientMention": true,
    "NormalizeMentions": true
  },
  "Connections": {
    "ServiceConnection": {
      "Settings": {
        "AuthType": "ClientSecret",
        "AuthorityEndpoint": "https://login.microsoftonline.com/b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b",
        // multi-tenant variant: "https://login.microsoftonline.com/botframework.com"
        "ClientId": "5f0c3b7e-8a41-4d2c-9e6b-1a7d2c4e8f90",
        "ClientSecret": "",   // supplied via env Connections__ServiceConnection__Settings__ClientSecret (never committed)
        "Scopes": [ "https://api.botframework.com/.default" ]
      }
    }
  },
  "ConnectionsMap": [ { "ServiceUrl": "*", "Connection": "ServiceConnection" } ],
  "OutboundHostValidator": { "Enabled": false },
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "Microsoft.Agents": "Debug",
      "Microsoft.AspNetCore.Authentication": "Information"
    }
  }
}
```

### 5.6 Running it against the simulator

```bash
export ASPNETCORE_URLS=http://localhost:3978
export DEVPROXY_URL=http://127.0.0.1:8000
export DEVPROXY_ROOT_CERT=$SCRATCH/devproxy-root.pem        # from: devproxy-beta cert export --file …
export Connections__ServiceConnection__Settings__ClientSecret="$GRAPHSIM_BOT_SECRET"   # seeded fixture secret
dotnet run --project samples/GraphSimulator.TeamsBot
```

### 5.7 Teams SDK and BF SDK variants of the same bot

- **Teams SDK 2.2.1**:
  - Hosting is `WebApplication.CreateSlimBuilder` → `Services.AddTeamsBotApplication()` →
    `UseTeamsBotApplication()` → `teamsApp.OnMessage(...)` [56].
  - Config: `AzureAd__ClientId`, `AzureAd__TenantId`, `AzureAd__Instance=https://login.microsoftonline.com/` and
    `AzureAd__ClientCredentials__0__{SourceType=ClientSecret, ClientSecret}` [57].
  - It needs the hyphenated metadata path, an exact `serviceurl` match and the trailing-slash
    `/activities/` route [46][48][49].
- **BF SDK 4.23.1**: needs `endorsements: ["msteams"]` on the key and an exact `serviceurl` claim [50][51]. For a
  multi-tenant app the token authority is `botframework.com` [52].

---

## 6. End-to-end test plan

Extend `.tools/devproxy_e2e.py` with a `teams-bot` stage. Use an isolated `HOME` and the exported root. Print `ok`/`FAIL`
lines and finish with `ALL OK`. No step may rely on the real internet.

**Setup**

1. `graphsim validate packs/simulator.yaml`. It must accept the new `bots` pack.
2. Start `devproxy-beta` with the extended `urlsToWatch`. Assert that the log shows the plugin-loaded line.
3. Export the Dev Proxy root to `$SCRATCH/devproxy-root.pem`.
4. Build the sample bot outside the repo's build tree, or in the repo once the sample is accepted. Start it with
   §5.6 and wait until `GET http://localhost:3978/` returns 200.

**A. Protocol checks with curl through the proxy** (proxy + `--cacert`):

| # | Request | Assert |
|---|---|---|
| A1 | `GET https://login.botframework.com/v1/.well-known/openidconfiguration` and the same URL with `openid-configuration` | 200. `issuer == https://api.botframework.com`. `jwks_uri` as in §2.2. |
| A2 | `GET https://login.botframework.com/v1/.well-known/keys` | 200. ≥1 RSA key. Each key has `kid`, `n`, `e` and `endorsements ∋ "msteams"`, and **no** `issuer`. |
| A3 | `POST https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token` (client credentials, bot secret, scope `https://api.botframework.com/.default`) | 200. The decoded JWT has `aud == https://api.botframework.com`, `appid == botAppId`, `iss == https://sts.windows.net/{tenant}/`. |
| A4 | A3 against the `botframework.com` tenant | 200. `iss == https://sts.windows.net/d6d49420-f39b-4df7-a1dc-d59a935871db/`. |
| A5 | `POST https://smba.trafficmanager.net/teams/v3/conversations/{conv}/activities` with no token | 401 with `{"error":{"code":…}}`. |
| A6 | A5 with a token for a **different** app | 403. |
| A7 | A5 with the bot token, `{"type":"message","text":"proactive hi"}` | 201 `{"id":…}`. A Graph `GET /chats/{chatId}/messages` shows `from.application.id == botAppId` and `applicationIdentityType == "bot"`. |
| A8 | `PUT …/activities/{id}` with `{"type":"message","text":"edited"}`, then `DELETE …/activities/{id}` | PUT returns 200 `{"id"}` and Graph shows the body `edited` with `lastEditedDateTime` set. DELETE returns **200** and Graph shows `deletedDateTime`. |
| A9 | `GET …/v3/conversations/{conv}/members` | 200, an array containing the user `29:…` with `aadObjectId` (and the bot, in group chats). |
| A10 | The A7 path with uppercase `%3A` encoding, and with a trailing slash | It must reach the same conversation (encoding tolerance). |

**B. Real bot round trips** (bot running, auth enforced):

| # | Action | Assert (poll Graph up to 15 s) |
|---|---|---|
| B1 | Install the bot for Megan in personal scope (`POST /users/{megan}/teamwork/installedApps`) | The simulator log shows `conversationUpdate` delivered with HTTP 202. The personal chat `19:…@unq.gbl.spaces` contains the welcome message from the bot. |
| B2 | Megan posts `hello` to the personal chat through Graph (ROPC token) | A new message has `from.application.id == botAppId` and a body containing `echo: hello`. The Dev Proxy log shows one `POST …/v3/conversations/a%3a…/activities/{helloId}` whose `{helloId}` equals the Graph ID of Megan's message. |
| B3 | Megan posts `again` | The reply is `echo: again`. The token endpoint is **not** called a second time (MSAL cache): the count of `oauth2/v2.0/token` requests for the bot client ID stays 1. The metadata and keys are fetched at most once. |
| B4 | Install in a group chat. Megan posts `<at id="0">Echo Bot</at> ping` with a mention of the bot application | The reply is exactly `echo: ping`; the mention was stripped. |
| B5 | Same group chat, a message **without** a mention | No bot message within 5 s, and no delivery logged. |
| B6 | Install in a team. Megan posts a root message in the Retail channel that @mentions the bot | `GET /teams/{t}/channels/{c}/messages/{rootId}/replies` contains `echo: …` from the bot. No new root post was created by the bot. |
| B7 | The bot posts a reply that the simulator then sees | No delivery back to the bot (loop guard). |

**C. Negative auth through the real bot**

| # | Fault injected by the simulator (debug setting) | Assert |
|---|---|---|
| C1 | Inbound token signed with an unpublished key | The bot returns 401 and no reply appears. The bot log shows a signature or key error. |
| C2 | `aud` = another GUID | 401. |
| C3 | `iss` = `https://login.microsoftonline.com/{tenant}/v2.0` (Entra) signed with the botframework key | 401. The Agents SDK resolves keys from the common v2 metadata for this issuer, and the botframework key is not published there (distinct key pair, §0.2). Even if the key were shared, the Entra JWKS key's `issuer` member forces a `tid` claim check [44]. |
| C4 | `serviceurl` claim host ≠ activity host | Agents SDK: 202 and a reply, plus a warning in the bot log (`OutboundHostValidator` off) [27]. Repeat with `OutboundHostValidator:Enabled=true`: 400. |
| C5 | `exp` 10 min in the past | 401, because it exceeds the 5-minute skew. |
| C6 | Token has `ver:"1.0"` and `appid` ≠ `aud` | The reply attempt requests scope `{appid}/.default` (visible in the Dev Proxy log), which documents the §2.3.2 pitfall. Expected failure: `invalid_resource` (AADSTS500011) from the simulated Entra, unless that app ID is registered as a resource. |

**D. Cleanliness**

- The Dev Proxy log has zero plugin exceptions.
- The bot log has no `Unhandled exception during turn processing` [27].
- The simulator's delivery records match the replies: every delivered message got exactly one reply.

---

## 7. Open questions and risks

- **R1. ABS's migration to Entra-issued tokens.** The Agents SDK keeps `AzureBotServiceTokenHandling=true` "until
  Azure Bot Service sends Entra ID tokens exclusively", and it preloads issuers for three ABS tenants [24]. Neither
  docs nor source state the exact claim set of those Entra tokens (`ver`, `azp`/`appid`, `tid`). If they carry
  `azp ≠ aud` with `ver`, the Agents SDK's `IsAgentClaim` would misclassify them [26]. Keep the classic issuer as the
  default and put an Entra-issuer mode behind a flag once the real claims are known.
- **R2. Exact claim set of real ABS tokens.** The docs list `aud`, `iss`, `nbf`, `exp` and `serviceurl`, and say that
  "actual fields may vary" [1]. Extra claims could flip SDK branches; keep them minimal.
- **R3. Which inbound `serviceUrl` real Teams uses in Dec 2026.** Documented payloads show regional URLs (`/amer/`,
  `/emea/`, `/amer-client-ss.msg/`). The global `/teams/` is documented for proactive messages [2][7][10]. Make it
  configurable per bot, and test at least one regional value.
- **R4. Real Teams connector status codes and bodies.** Examples: 201 vs 200, empty bodies, the error codes Teams
  returns. The docs only list generic codes [5]. The SDK tolerates 200/201/202 and empty bodies [30].
- **R5. Signing keys are regenerated on every simulator run.**
  - The bot caches the JWKS for up to 12 h by default [24].
  - MSAL plus `MsalAuth` cache the connector token until 30 s before expiry [33].
  - If Dev Proxy restarts while the bot keeps running, inbound validation may fail until the metadata refreshes, and
    the bot's cached outbound token fails the connector's signature check.
  - Mitigation: persist the botframework and Entra keys (PEM in the scratch dir), or always restart the bot together
    with the simulator in e2e.
- **R6. Deadlocks and ordering.**
  - The bot returns 202 and calls back asynchronously [27]. The dispatcher must not hold `StoreGate` while awaiting
    the bot.
  - For `invoke` and `expectReplies`, the bot's HTTP response arrives after the bot has already called the
    connector.
  - Dispatch from an after-commit hook on a background task that carries its own cancellation token.
- **R7. Development environment.** `AddAgentAuthorization` skips JWT validation in Development unless
  `forceEnable: true` [38]. Without validation the SDK still trusts unvalidated claims for outbound calls [39], so a
  "passing" e2e would not prove the auth path. Assert that `401` occurs in C1 to prove validation is on.
- **R8. The OutboundHostValidator does real DNS** for allowed hosts when it is enabled, and rejects private
  addresses [28]. Offline or sandboxed runs should keep it disabled.
- **R9. Proxy environment variables leak.** `HTTPS_PROXY` in the bot's environment also proxies any other outbound
  call, including the bot's own LLM traffic. Set `NO_PROXY=localhost,127.0.0.1` [14]. Prefer the in-code handler
  (§5.4) for the sample.
- **R10. Mention fidelity.** The SDK removes mentions by matching `mentioned.id == recipient.id` and the exact entity
  `text` [36]. Teams docs show both `<at>Name</at>` and `<at>@Name</at>` forms [6]. Generate the entity `text` from
  the same string you put into `text`.
- **R11. Personal chat ID formats.** The order of the two GUIDs in `19:{a}_{b}@unq.gbl.spaces` is not documented
  [22]. The simulator just needs a stable, reversible `a:` ↔ chat ID map.
- **R12. Teams SDK reply chains** (`replyChains`, plus `channelData.chat.id`, `channelData.channel.id` and
  `channelData.replyChain.id`) are experimental [49]. Add channelData fields only once they are confirmed in real
  payloads.
- **R13. Teams-specific helpers** (`TeamsInfo.GetMemberAsync`, `GetTeamDetailsAsync`, paged members, meetings,
  batch) call more connector routes [42]. Return a well-formed 404 or 405 ErrorResponse for unimplemented routes, so
  bots fail loudly rather than hang.

---

## 8. Deprecations and timeline

- **Multi-tenant bot creation deprecated after July 31, 2025.** Existing multi-tenant bots keep working. New bots
  should be single-tenant or user-assigned managed identity [12]. The simulator should still support the
  `botframework.com` authority for those existing bots [11].
- **Bot Framework SDK:**
  - The SDK and the Emulator are archived on GitHub and no longer updated.
  - Support tickets are no longer serviced as of **December 31, 2025**.
  - Microsoft points to the Microsoft 365 Agents SDK, and to the Teams SDK for Teams-only agents [13].
- **Agents SDK constant:** `AuthenticationConstants.BotFrameworkScope` is `[Obsolete]`. Use `BotFrameworkAudience`
  or `BotFrameworkDefaultScope` [25].
- **Teams SDK config:** the `Teams` section is deprecated in favour of `AzureAd` [46].

## Sources

[1] https://learn.microsoft.com/en-us/azure/bot-service/rest-api/bot-framework-rest-connector-authentication — Authentication with the Bot Connector API
[2] https://learn.microsoft.com/en-us/microsoftteams/platform/bots/build-conversational-capability — Teams: build conversational capability (conversation basics)
[4] https://github.com/microsoft/Agents/blob/main/specs/activity/protocol-activity.md — Activity protocol spec (microsoft/Agents)
[5] https://learn.microsoft.com/en-us/azure/bot-service/rest-api/bot-framework-rest-connector-api-reference — Bot Connector REST API reference
[6] https://learn.microsoft.com/en-us/microsoftteams/platform/bots/how-to/conversations/channel-and-group-conversations — Teams: channel and group conversations
[7] https://learn.microsoft.com/en-us/microsoftteams/platform/bots/how-to/conversations/send-proactive-messages — Teams: send proactive messages
[10] https://learn.microsoft.com/en-us/microsoftteams/platform/bots/agent-activity-handler-reference — Teams: agent events and activity handlers
[11] https://learn.microsoft.com/en-us/microsoft-365/agents-sdk/configure-authentication-msal — Agents SDK: configure MSAL authentication (.NET)
[12] https://learn.microsoft.com/en-us/azure/bot-service/bot-service-manage-overview — Azure Bot Service: manage a bot (multi-tenant deprecation)
[13] https://learn.microsoft.com/en-us/azure/bot-service/what-is-new — Bot Framework SDK: what's new (archived, support end)
[14] https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy — HttpClient.DefaultProxy
[15] https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography — Cross-platform cryptography (.NET) - Linux root store
[16] https://learn.microsoft.com/en-us/dotnet/api/microsoft.extensions.dependencyinjection.httpclientfactoryservicecollectionextensions.configurehttpclientdefaults — ConfigureHttpClientDefaults
[17] https://learn.microsoft.com/en-us/microsoft-cloud/dev/dev-proxy/technical-reference/proxy-settings — Dev Proxy settings
[18] https://learn.microsoft.com/en-us/graph/api/resources/chatmessage — Graph chatMessage
[19] https://learn.microsoft.com/en-us/graph/api/resources/chatmessagefromidentityset — Graph chatMessageFromIdentitySet
[20] https://learn.microsoft.com/en-us/graph/api/resources/teamworkapplicationidentity — Graph teamworkApplicationIdentity
[21] https://learn.microsoft.com/en-us/graph/api/resources/chatmessagemention — Graph chatMessageMention
[22] https://learn.microsoft.com/en-us/graph/api/userscopeteamsappinstallation-get-chat — Graph: get chat between user and teamsApp
[23] https://learn.microsoft.com/en-us/microsoftteams/platform/bots/agent-scopes — Teams: agent scopes
[24] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/samples/Shared/AspNetExtensions.cs — Agents-for-net v1.9.205 AspNetExtensions.cs
[25] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Core/Microsoft.Agents.Authentication/AuthenticationConstants.cs — Agents-for-net AuthenticationConstants.cs
[26] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Core/Microsoft.Agents.Authentication/AgentClaims.cs — Agents-for-net AgentClaims.cs
[27] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Hosting/AspNetCore/CloudAdapter.cs — Agents-for-net CloudAdapter.cs
[28] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Builder/Microsoft.Agents.Builder/OutboundHostValidator.cs — Agents-for-net OutboundHostValidator.cs
[29] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Builder/Microsoft.Agents.Builder/RestChannelServiceClientFactory.cs — Agents-for-net RestChannelServiceClientFactory.cs
[30] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Client/Microsoft.Agents.Connector/RestClients/ConversationsRestClient.cs — Agents-for-net ConversationsRestClient.cs
[31] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Client/Microsoft.Agents.Connector/RestClients/RestApiPaths.cs — Agents-for-net RestApiPaths.cs
[32] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Builder/Microsoft.Agents.Builder/ChannelServiceAdapterBase.cs — Agents-for-net ChannelServiceAdapterBase.cs
[33] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Authentication/Authentication.Msal/MsalAuth.cs — Agents-for-net MsalAuth.cs
[34] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Authentication/Authentication.Msal/MSALHttpClientFactory.cs — Agents-for-net MSALHttpClientFactory.cs
[35] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Core/Microsoft.Agents.Core/Validation/ActivityValidation.cs — Agents-for-net ActivityValidation.cs
[36] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Core/Microsoft.Agents.Core/Models/EntityExtension.cs — Agents-for-net EntityExtension.cs (mentions)
[37] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Builder/Microsoft.Agents.Builder/App/AgentApplicationOptions.cs — Agents-for-net AgentApplicationOptions.cs
[38] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Hosting/AspNetCore/AgentHostExtensions.cs — Agents-for-net AgentHostExtensions.cs
[39] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Hosting/AspNetCore/HttpHelper.cs — Agents-for-net HttpHelper.cs
[40] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/samples/EmptyAgent/Program.cs — Agents-for-net EmptyAgent Program.cs
[41] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/samples/EmptyAgent/appsettings.json — Agents-for-net EmptyAgent appsettings.json
[42] https://github.com/microsoft/Agents-for-net/blob/v1.9.205/src/libraries/Extensions/Microsoft.Agents.Extensions.Teams/Connector/RestTeamsOperations.cs — Agents-for-net RestTeamsOperations.cs
[43] https://github.com/microsoft/Agents-for-net/releases/tag/v1.9.205 — Agents-for-net v1.9.205 release
[44] https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/blob/dev/src/Microsoft.IdentityModel.Validators/AadTokenValidationParametersExtension.cs — IdentityModel AadTokenValidationParametersExtension.cs
[45] https://github.com/microsoft/teams.net/blob/v2.2.1/src/Microsoft.Teams.Core/Hosting/JwtExtensions.cs — teams.net v2.2.1 JwtExtensions.cs
[46] https://github.com/microsoft/teams.net/blob/v2.2.1/src/Microsoft.Teams.Core/Hosting/BotConfig.cs — teams.net BotConfig.cs
[47] https://github.com/microsoft/teams.net/blob/v2.2.1/src/Microsoft.Teams.Core/Hosting/BotAuthenticationHandler.cs — teams.net BotAuthenticationHandler.cs
[48] https://github.com/microsoft/teams.net/blob/v2.2.1/src/Microsoft.Teams.Core/BotApplication.cs — teams.net BotApplication.cs
[49] https://github.com/microsoft/teams.net/blob/v2.2.1/src/Microsoft.Teams.Core/ConversationClient.cs — teams.net ConversationClient.cs
[50] https://github.com/microsoft/botbuilder-dotnet/blob/main/libraries/Microsoft.Bot.Connector/Authentication/ChannelValidation.cs — botbuilder-dotnet ChannelValidation.cs
[51] https://github.com/microsoft/botbuilder-dotnet/blob/main/libraries/Microsoft.Bot.Connector/Authentication/JwtTokenExtractor.cs — botbuilder-dotnet JwtTokenExtractor.cs
[52] https://github.com/microsoft/botbuilder-dotnet/blob/main/libraries/Microsoft.Bot.Connector/Authentication/AuthenticationConstants.cs — botbuilder-dotnet AuthenticationConstants.cs
[53] https://www.nuget.org/packages/Microsoft.Agents.Hosting.AspNetCore — NuGet Microsoft.Agents.Hosting.AspNetCore
[54] https://github.com/microsoft/teams-sdk/discussions/2729 — teams-sdk discussion 2729 (a: conversation ids)
[55] https://github.com/microsoft/teams.net/releases/tag/v2.2.1 — teams.net v2.2.1 release
[56] https://github.com/microsoft/teams.net/blob/v2.2.1/samples/TeamsBot/Program.cs — teams.net TeamsBot sample Program.cs
[57] https://github.com/microsoft/teams.net/blob/v2.2.1/samples/TeamsBot/Properties/launchSettings.TEMPLATE.json — teams.net TeamsBot launchSettings template
