# GraphSimulator

A stateful, offline simulator for **Microsoft Graph / Microsoft 365**, **Entra ID**, the **Microsoft 365 Copilot APIs**,
**Work IQ** (MCP, A2A, REST) and **Azure** (ARM plus data planes such as Key Vault), shipped as a
[Dev Proxy](https://learn.microsoft.com/microsoft-cloud/dev/dev-proxy/overview) plugin.

An independent test tool. It is not a Microsoft product and is not affiliated with, endorsed by or sponsored by
Microsoft (see "Legal" at the end).

Point an agent, an SDK or curl at the real Microsoft endpoints through Dev Proxy. Tokens, permissions, mail,
OneDrive, Teams, Copilot retrieval, ARM deployments and Key Vault secrets then behave like the real services: they
return proper OData payloads and status codes (200/201/202/204/400/401/403/404), and **state persists across calls**.
LLM traffic to `api.openai.com` is rewritten to a local OpenAI-compatible model server (Ollama). An agent can then
run its whole tool loop on your machine.

Everything the simulator does is declared in YAML under [`packs/`](packs/): the resources, types, permissions,
business rules and seed data. The business logic is written as YAML step lists or `|` pipe strings. At load time
it is compiled into async Kleisli arrows, and a failing or halting stage short-circuits the chain. The C# code
supplies only the primitives.

```
client (curl / Graph SDK / Microsoft Agent Framework)
   │  HTTPS via proxy
   ▼
Dev Proxy 4.1 ──► RewritePlugin ───────── api.openai.com/v1/* ─► http://localhost:11434/v1/*  (Ollama)
            └──► GraphSimulatorPlugin ─── graph / login / workiq / management / *.vault ─► SimulationEngine
                                                                                         (YAML packs, in-memory state)
```

## Repository layout

| Path | What |
|---|---|
| `src/GraphSimulator.Core` | Host-agnostic engine: YAML DSL compiler, resource store, URL AST + visitors (GET/POST/PATCH/PUT/DELETE), OData writer, auth/permissions, protocol modules (Entra, ARM, Copilot, MCP, A2A). |
| `src/GraphSimulator.DevProxyPlugin` | `GraphSimulatorPlugin` (`BasePlugin<GraphSimulatorPluginConfiguration>`): adapts Dev Proxy requests to the engine. |
| `src/GraphSimulator.Cli` | `graphsim`: validate a model, make calls, mint tokens, run request scripts, or serve over plain HTTP without Dev Proxy. |
| `samples/GraphSimulator.Agent` | A Microsoft Agent Framework mail agent that uses the Microsoft Graph SDK; all traffic goes through Dev Proxy. |
| `packs/` | The simulation: `simulator.yaml` (manifest, settings) plus `graph/*`, `identity`, `copilot`, `workiq`, `azure`, `azure-dataplane`, `azure-cli` (the release metadata the Azure CLI reads at its first start), `powerplatform`, `dataverse`, `powerapps`, `copilotstudio` and `seed`. |
| `devproxyrc.json`, `devproxy/llm-rewrites.json` | The Dev Proxy configuration. |
| `tests/GraphSimulator.Tests` | xUnit v3 tests: Kleisli/Result laws, the DSL, model validation, OData end to end, and the async pipeline. |
| `.tools/devproxy_e2e.py` | End-to-end run through a real Dev Proxy (curl scenario + agent). |
| `ui/pack-studio`, `.tools/pack_studio.py` | Pack Studio: a local browser UI for the packs (see "Pack Studio"). |
| `ui/teams-web`, `.tools/teams_web.py` | A team chat test client (a stand-in for a Microsoft Teams client, with its own look) against the simulated Graph, served by a loopback gateway. |
| `ui/copilot-web`, `.tools/copilot_web.py` | Agent chat: talk to published Copilot Studio agents (see "Copilot Studio agents and the agent chat"). |
| `tests/e2e`, `tests/winsandbox` | Feature packs over HTTP and the Windows sandbox smoke (see "Testing"). |

## Setup

Requirements:

- .NET 11 SDK (`global.json` pins `11.0.100` with `latestFeature` roll-forward).
- Dev Proxy **4.1.0-beta.2 or later**. Dev Proxy 4.1 runs on .NET 11 and can only load plugins built for its own runtime or older.
- For the LLM: [Ollama](https://ollama.com) with a tool-calling model, e.g. `ollama pull llama3.2`.

How the solution was created (see `.tools/scaffold.py`):

```bash
dotnet new globaljson --sdk-version 11.0.100 --roll-forward latestFeature
dotnet new sln -n GraphSimulator
dotnet new classlib -n GraphSimulator.Core           -o src/GraphSimulator.Core           -f net11.0
dotnet new classlib -n GraphSimulator.DevProxyPlugin -o src/GraphSimulator.DevProxyPlugin -f net11.0
dotnet new console  -n GraphSimulator.Cli            -o src/GraphSimulator.Cli            -f net11.0
dotnet new console  -n GraphSimulator.Agent          -o samples/GraphSimulator.Agent      -f net11.0
dotnet new xunit    -n GraphSimulator.Tests          -o tests/GraphSimulator.Tests        -f net11.0
dotnet sln add src/* samples/GraphSimulator.Agent tests/GraphSimulator.Tests
dotnet reference add src/GraphSimulator.Core --project src/GraphSimulator.DevProxyPlugin
dotnet reference add src/GraphSimulator.Core --project src/GraphSimulator.Cli
dotnet reference add src/GraphSimulator.Core --project tests/GraphSimulator.Tests
dotnet package add YamlDotNet --version 18.1.0 --project src/GraphSimulator.Core
dotnet package add DevProxy.Abstractions --version 4.1.0-beta.2 --project src/GraphSimulator.DevProxyPlugin
dotnet package add Microsoft.Agents.AI.OpenAI --version 1.28.0 --project samples/GraphSimulator.Agent
dotnet package add Microsoft.Graph --version 6.12.0 --project samples/GraphSimulator.Agent
```

The plugin project compiles against `DevProxy.Abstractions` without shipping it (`<Private>false</Private>`,
`<ExcludeAssets>runtime</ExcludeAssets>`, plus a target that drops transitive native assets). Dev Proxy loads the
plugin into its own `AssemblyLoadContext`, so the plugin must share Dev Proxy's copy of the abstractions;
`EnableDynamicLoading` copies only the plugin's private dependencies (YamlDotNet). The build output is three
assemblies: the plugin, `GraphSimulator.Core` and `YamlDotNet`.

Build and test:

```bash
dotnet build GraphSimulator.slnx
dotnet test --project tests/GraphSimulator.Tests
dotnet run --project src/GraphSimulator.Cli -- validate packs/simulator.yaml
```

## Run with Dev Proxy

```bash
# from the repository root (Dev Proxy picks up ./devproxyrc.json)
ollama serve &                      # only needed for LLM calls
devproxy-beta                       # 'devproxy' once 4.1 is stable; listens on 127.0.0.1:8000
```

Dev Proxy re-signs intercepted HTTPS with its own root certificate. On Linux, either trust it system-wide with
`devproxy-beta cert ensure` (sudo), or export it and pass it to clients explicitly:

```bash
devproxy-beta cert export --file devproxy-root.pem
```

### devproxyrc.json

| Plugin | Watches | Does |
|---|---|---|
| `RewritePlugin` (built in) | `https://api.openai.com/*` | Rewrites `^https://api\.openai\.com/v1/(.*)$` to `http://localhost:11434/v1/$1`: chat completions go to Ollama's OpenAI-compatible endpoint (`devproxy/llm-rewrites.json`). |
| `GraphSimulatorPlugin` | Graph (all clouds), `login.*` / `sts.windows.net`, IMDS `169.254.169.254`, `workiq.svc.cloud.microsoft`, `management.*`, `*.vault.*` | Answers from the simulation. |

Plugin section `graphSimulator`:

| Setting | Default | Meaning |
|---|---|---|
| `manifest` | `packs/simulator.yaml` | Simulation manifest, relative to the config file. |
| `unimplementedRoutes` | `notFound` | `notFound`: a route that no pack implements returns a **404 OData error** (`{"error":{"code":...,"message":...}}`); this is the graceful fallback. `passThrough`: the request goes on to the real service. |

Startup fails fast if the model is invalid: Dev Proxy refuses to start and logs every DSL error with its YAML path.
`asSystemProxy` is `false`, so only clients that you explicitly point at the proxy are simulated.

### curl scenario

```bash
P="--proxy http://127.0.0.1:8000 --cacert devproxy-root.pem"
TENANT=b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b          # packs/simulator.yaml
G=https://graph.microsoft.com/v1.0

# Sign in through the simulated Entra ID. ROPC with the seeded sample public client; the seeded users' password is
# in packs/seed.yaml (simulator fixture, not a real credential).
TOKEN=$(curl -s $P https://login.microsoftonline.com/$TENANT/oauth2/v2.0/token \
  -d client_id=3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c -d grant_type=password \
  -d username=megan@contoso.com --data-urlencode "password=$GRAPHSIM_PASSWORD" \
  --data-urlencode "scope=https://graph.microsoft.com/User.Read https://graph.microsoft.com/Mail.ReadWrite" | jq -r .access_token)
H="Authorization: Bearer $TOKEN"

curl -s $P -H "$H" "$G/me?\$select=displayName,mail"                                         # 200
curl -s $P -H "$H" "$G/me/messages?\$top=2&\$select=subject,from&\$orderby=receivedDateTime%20desc"
ID=$(curl -s $P -H "$H" -H 'Content-Type: application/json' "$G/me/messages" \
  -d '{"subject":"Hello","body":{"contentType":"text","content":"Draft via Dev Proxy"},
       "toRecipients":[{"emailAddress":{"address":"adele@contoso.com"}}]}' | jq -r .id)        # 201, isDraft: true
curl -s $P -H "$H" -X PATCH -H 'Content-Type: application/json' "$G/me/messages/$ID" -d '{"subject":"Hello (edited)"}'
curl -s $P -H "$H" "$G/me/messages/$ID?\$select=subject"                                      # state persisted
curl -s $P -H "$H" -X DELETE "$G/me/messages/$ID" -w '%{http_code}\n'                         # 204
curl -s $P -H "$H" "$G/me/notARealSegment"                                                    # 400 BadRequest (unknown segment)

# The local LLM through the same proxy (rewritten to Ollama):
curl -s $P https://api.openai.com/v1/chat/completions -H 'Content-Type: application/json' \
  -d '{"model":"llama3.2","messages":[{"role":"user","content":"Say hi"}]}'
```

Auth notes:

- Requests **without** a token get the service's own 401 (`settings.auth.requireToken: true`): Graph answers
  `InvalidAuthenticationToken`, ARM `AuthenticationFailed`, Work IQ the RFC 9728 challenge; Dataverse, Key Vault,
  Power Platform and Power Apps answer from their packs (`requireToken: false` on the service). The `uploadUrl` of an
  upload session is pre-authenticated (`anonymous: true` on the resource), as is the copy monitor URL.
  Set `settings.auth.requireToken: false` to run tokenless requests as `settings.auth.defaultUser` with full access
  (convenient for curl, nothing an application under test should lean on).
- A URL segment the model does not have gets the service's own answer (`unknownSegment` of the service: Graph 400
  `BadRequest`, Dataverse 404 `0x8006088a`; otherwise 404 `RouteNotImplemented`). Either way the request is marked
  `notSimulated` in the trace and `(route not simulated)` in the Dev Proxy log.
- The Copilot APIs (retrieval, chat, meeting insights, Work IQ turns) need a Microsoft 365 Copilot licence: the user's
  `assignedPlans` must carry `settings.copilot.licensePlan`. `/subscribedSkus`, `assignLicense` and `licenseDetails`
  are simulated; every seeded persona holds Microsoft 365 E5 and Copilot.
- A token's `scp`/`roles` are enforced: a User.Read-only token reading `/me/messages` gets a 403 `ErrorAccessDenied`.
- As in Entra v2, a token carries **every scope already consented** for that client and resource (`autoConsent`
  records grants in `/oauth2PermissionGrants`).

### Agent sample (Microsoft Agent Framework + Graph SDK)

`samples/GraphSimulator.Agent` is a mail assistant built on [Microsoft Agent Framework](https://learn.microsoft.com/agent-framework/)
(MAF 1.28, `Microsoft.Agents.AI.OpenAI`), Semantic Kernel's successor. It is a `ChatClientAgent` over the OpenAI
**Chat Completions** client, since that is the API local OpenAI-compatible servers implement. Its tools are
`whoami`, `list_messages`, `read_message`, `create_draft` and `send_mail`:

- Each tool is a C# method exposed with `AIFunctionFactory.Create` and makes one Microsoft Graph SDK call.
- The framework's function-invocation loop executes the calls the model chooses.
- A function-calling middleware (`agent.AsBuilder().Use(...)`) prints each call and its result.

All three HTTP clients go through Dev Proxy:

- sign-in to `login.microsoftonline.com`: the simulated Entra ID
- tools to `graph.microsoft.com`: the simulated Graph
- the model at `api.openai.com`: rewritten to Ollama

`send_mail` has a real side effect, so it is wrapped in `ApprovalRequiredAIFunction`. When the model calls it, the
run ends with a `ToolApprovalRequestContent` instead of an answer. The sample then asks you `[y/N]` and passes your
decision back with `CreateResponse(approved)` in the same `AgentSession`. Without an interactive console the call is
rejected, and the framework tells the model not to retry it.

```bash
export DEVPROXY_URL=http://127.0.0.1:8000
export DEVPROXY_ROOT_CERT=$PWD/devproxy-root.pem   # TLS is validated against this root only; omit if trusted system-wide
export GRAPHSIM_PASSWORD='…'                        # seeded user password (packs/seed.yaml)
dotnet run --project samples/GraphSimulator.Agent -- "Check my three newest emails and draft a reply to the newest one"
```

```
signed in as megan@contoso.com (scopes: Mail.ReadWrite Mail.Send User.Read)
user> Check my three newest emails and draft a reply to the newest one
tool> list_messages(top=3)
   <- [{"id":"AAMkAG…","subject":"Retail launch budget question","from":"adele@contoso.com",…}, …]
tool> create_draft(to=adele@contoso.com, subject=Re: Retail launch budget question, body=…)
   <- {"id":"AAMkAG…","subject":"Re: Retail launch budget question","to":"adele@contoso.com","isDraft":true}
agent> Drafted 'Re: Retail launch budget question' to adele@contoso.com …
```

```
user> Send Adele a short note confirming the retail launch budget.
approve> send_mail(to=adele@contoso.com, subject=Retail launch budget confirmed, body=…)? [y/N] y
   approved
tool> send_mail(to=adele@contoso.com, subject=Retail launch budget confirmed, body=…)
   <- "Sent 'Retail launch budget confirmed' to adele@contoso.com."
```

The draft, or the sent mail in Adele's inbox, now exists in the simulated tenant: `GET /me/messages` or
`GET /users/{adele}/messages` returns it.

| Variable | Default |
|---|---|
| `GRAPHSIM_AGENT_MODEL` | `llama3.2` (any Ollama model with tool calling) |
| `GRAPHSIM_AGENT_APPROVE` | `ask`: prompt on a console, reject when non-interactive. `never` rejects every send; `always` approves every send (unattended runs against the simulator only). |
| `GRAPHSIM_USERNAME` / `GRAPHSIM_CLIENT_ID` / `GRAPHSIM_TENANT` | `megan@contoso.com` / the seeded sample client / the simulated tenant |
| `GRAPHSIM_ACCESS_TOKEN` | Skips sign-in. Use a token from the same running simulator, because signing keys are generated per run. |
| `OPENAI_API_KEY` | A placeholder (local models ignore it) |

ROPC is used only because the tenant is simulated. Against real tenants, use MSAL or Azure.Identity.

## Copilot answers and the LLM

The Copilot Chat API and Work IQ `ask` answer through the async DSL steps `answer` and `complete`. With
`copilot.llm.enabled: false` (the default), answers are **extractive**: the best supporting passage from each
ranked hit, with a citation. That output is deterministic and needs no model. To have a model write the answer,
enable `copilot.llm` in `packs/copilot.yaml` or set these variables in Dev Proxy's environment:

| Variable | Default |
|---|---|
| `GRAPHSIM_LLM_ENABLED` | `false` |
| `GRAPHSIM_LLM_ENDPOINT` | `http://localhost:11434/v1/chat/completions` |
| `GRAPHSIM_LLM_MODEL` | `llama3.2` |
| `GRAPHSIM_LLM_API_KEY` | none. The key is read from the environment or config only and never stored or logged. |

The simulator's model client bypasses proxies, so it doesn't loop back through Dev Proxy. If the model fails or
times out, the answer falls back to extractive; if the request is cancelled, so is the model call.

## The DSL in one page

```yaml
permissions:                         # delegated (self/other) and application scopes per access kind
  mail:
    read:  { self: [Mail.ReadBasic, Mail.Read, Mail.ReadWrite], app: [Mail.Read, Mail.ReadWrite] }
    send:  { self: [Mail.Send], app: [Mail.Send] }

types:                               # entity types: properties, defaults, computed values
  message:
    odataType: '#microsoft.graph.message'
    properties:
      bodyPreview: { type: string, computed: "preview(item.body)" }

services:
  graph:
    resources:
      users:
        children:
          sendMail:
            action:                  # business logic = a program of steps
              permissions: mail
              access: send
              status: 202
              steps:
                - "let(msg=body.message, sender=owner, saveToSentItems=coalesce(body.saveToSentItems, true))"
                - validate: "msg ne null"
                  status: 400
                  code: ErrorInvalidRequest
                  message: "The message parameter is required."
                - "run(deliverMail)"   # reusable program, also used by the seed
```

- **Steps**: `let`, `assign`, `set`/`unset`, `validate`, `fail`, `if`, `foreach`, `create`/`update`/`delete`,
  `request` (calls another simulated endpoint), `run` (a named program), `respond`/`return`, `log`, and the async
  `answer`/`complete` (LLM) steps. They can be written as a YAML list or chained with `|`, as in
  `"let(msg=item, sender=owner) | run(deliverMail) | delete(entity=item)"`.
- **Expressions** use an OData-like syntax with functions (`coalesce`, `filter`, `query`, `iif`, `concat`, `guid`,
  `now`, `kql`, `rank`, ...). Expressions are pure and synchronous; anything that does I/O is a step.
- Packs merge in include order (objects merge, arrays concatenate), so a later pack can add children, hooks or seed
  steps to an earlier one.
- The model is validated as a whole at load: every error, each with its YAML path, is reported in one pass.

What's covered: directory (users, groups, applications, service principals), mail, calendar, contacts, OneDrive and
SharePoint (including `root:/path:` addressing and content), Teams and chats, Planner/To Do, Search, Entra ID
(token endpoint with RS256 + JWKS, consent, app roles), Copilot Retrieval, Chat and interaction history, Work IQ
(MCP tools, A2A `SendMessage`/`message/send`, REST conversations), ARM (generic resources, RBAC, template
deployments) and Key Vault secrets (versions, soft delete, recover, data-plane RBAC).

Entra grants: ROPC and client credentials are exercised end to end through Dev Proxy (`.tools/devproxy_e2e.py`).
Device code, authorization code + PKCE, refresh tokens and on-behalf-of are implemented but not yet covered by tests.

## Design notes

- **Async end to end.** Each request awaits `SimulationEngine.HandleAsync(request, ct)`, using Dev Proxy's
  cancellation token. DSL arrows are `StepContext → ValueTask<Result<StepContext>>`: pure steps complete
  synchronously, I/O steps await. Nothing blocks on a task. State access goes through an async re-entrant gate
  (`StoreGate`) instead of `lock`, and the gate is released while a model call is in flight. One exception:
  Dev Proxy's host itself waits synchronously on plugin `InitializeAsync`; the plugin awaits its model load there.
- **Visitor pattern.** URLs parse into a typed AST (root → collection → entity → navigation → operation).
  `IGraphNodeVisitor<TResult>` has GET/POST/PATCH/PUT/DELETE visitors for HTTP, plus a synchronous resolver
  for internal path lookups.
- **Errors** follow the real services: Graph and Key Vault use OData `{"error":{"code","message","innerError"}}`,
  Entra uses `AADSTS`-coded OAuth errors, and ARM uses ARM error envelopes.

## Copilot Studio agents and the agent chat

`packs/copilotstudio.yaml` runs published Copilot Studio agents: the conversation API the Microsoft 365 Agents SDK
uses (`https://{environment}.environment.api.powerplatform.com/copilotstudio/...`, server-sent events), with the agent
taken from Dataverse (the published bot, its instructions and its tools). Tools are cloud flows (the flow's own
definition is run: variables, conditions, loops, waits, connector operations), operations of first-party connectors
(OneDrive for Business acts on the simulated OneDrive) and MCP tools behind a custom connector. Each tool runs with the
asking person's own connection. Contract, sources and limits: `.tools/specs/copilot-studio-runtime.md`.

Which tool an agent uses is the language model's decision (`copilot.llm`, off by default). Without a model the agent
says so; `/call <tool> <json>` runs one tool directly. Whole conversations need `copilot.llm` pointed at a model
endpoint (a real one or a stand-in of your own).

```bash
python3 .tools/graphsim.py serve --port 5480 &
python3 .tools/copilot_web.py --target http://localhost:5480     # http://127.0.0.1:5491/  (or --proxy URL --ca PEM through Dev Proxy)
```

The agent chat (`ui/copilot-web`) is the stand-in for the chat surface of Microsoft 365 Copilot or Teams: sign in as a
persona, see the agents shared with you, ask, open what the agent did for an answer, and connect your own account when
a tool needs it. A per-run manifest can change settings of the packs it includes under `overrides:` (for example the
model endpoint or `settings.copilotStudio.flowTimeScale`).

## Pack Studio

A browser UI for reading and changing the packs. It runs on this machine only (127.0.0.1) and needs no install.

```bash
python3 .tools/pack_studio.py                         # http://127.0.0.1:8790/ on packs/
python3 .tools/pack_studio.py --packs DIR --port N    # another packs directory (for example a copy to try things on)
python3 .tools/pack_studio.py --read-only             # browse only, every write is refused
```

| View | Shows |
|---|---|
| Map | Every service with its hosts, auth posture (token required, answers tokenless, anonymous) and top-level routes, and which service's steps touch another service's store. |
| Routes | The route tree of a service: collections, singletons, actions, functions, views, fragments. |
| Logic | Every step list and program as a flow, with the failure codes a `validate` or `fail` step answers. |
| Types, Permissions, Config | Types with their base chain, permission sets with the scopes per principal, and the settings of `simulator.yaml` as a form. |
| Files, Problems, Changes | The raw YAML, findings such as an unused program, and the diff of everything not yet saved. |

A save goes through the Changes view. The server copies the whole packs directory, swaps the changed files in and loads
it with the real engine (`graphsim validate`); only a model the engine accepts is written. The write is atomic, it is
refused when the file changed on disk since it was loaded, and the previous version is kept under
`<packs>/../.pack-studio-backups/`. Saving needs the built CLI (`dotnet build`); without it a save is refused.
`--no-engine` saves without that check and marks the result as unvalidated.

## Testing

```bash
dotnet test --project tests/GraphSimulator.Tests     # unit + engine tests (no model, no network)
python3 .tools/devproxy_e2e.py                        # real Dev Proxy: curl scenario + agent, stubbed model
python3 tests/e2e/run.py --devproxy --work DIR        # every feature pack over HTTP through Dev Proxy
WINSANDBOX_DEVPROXY_PEM=PEM python3 tests/winsandbox/smoke.py                # the Windows sandbox smoke
python3 .tools/record_e2e.py --out DIR                                    # every lane, one screen recording each (index.html)
```

The recorded run exits 0 when every lane passed and 1 when one failed. A lane may report findings about an app under
test with exit code 2: the run then exits 2 and counts that lane apart in its report (`--findings-ok` counts such
lanes as passed).

The Windows sandboxes (`.tools/winsandbox`) sign their person in when Windows starts, so a recording shows that
person's desktop: a PC console (`guest/pcview.ps1`) with every command the tests run on that PC, its output and exit
code, and Explorer windows on the folders a test opens. Commands appear as the host logs them, secrets masked.
Jobs of `sandbox.run` run in the person's desktop session while they are signed in (otherwise as a batch job).

`devproxy_e2e.py` copies `devproxyrc.json`, points the LLM rewrite at a local stub that speaks the chat-completions
protocol and scripts the model's tool calls, runs Dev Proxy with an isolated HOME (its own root certificate; the
system trust store is untouched), then:

- runs the curl scenario above: sign-in (ROPC and client credentials), CRUD, persistence, the 404 fallback,
  delegated and app-only 403s, 401 and the rewrite
- runs the agent three times: a draft (checked in Graph state), a non-interactive send (must be rejected, nothing
  delivered) and an approved send (delivered exactly once)

Running against a real Ollama model is a manual step (see "Agent sample").

## Legal

- **Not affiliated.** GraphSimulator is an independent project. It is not made, endorsed, sponsored or approved by
  Microsoft. Product names are used only to say which interfaces the simulator stands in for.
- **Trademarks.** Azure, Copilot, Dataverse, Entra, Microsoft, Microsoft 365, Microsoft Graph, Microsoft Teams,
  OneDrive, Power Platform, SharePoint and Windows are trademarks of the Microsoft group of companies. The two web
  clients under `ui/` are test clients with their own look; they use no Microsoft logo, icon or design.
- **No Microsoft service is replaced.** The simulator answers with made-up data of a made-up tenant, for developing
  and testing your own software on your own machine. It gives no access to a Microsoft service and is no substitute
  for the licences those services need. Use of the real services is governed by their own terms, among them the
  [Microsoft APIs Terms of Use](https://learn.microsoft.com/legal/microsoft-apis/terms-of-use).
- **Windows sandboxes.** `.tools/winsandbox` downloads the Windows 11 Enterprise Evaluation image from Microsoft and
  ships none of it. Whether your use of that image is covered is decided by the licence terms shown with it, not by
  this repository; read them, and use a Windows licence that covers test use if they do not fit.
- **Third-party material.** See [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).
- **Licence of this repository.** MIT, see [`LICENSE`](LICENSE). It covers the code and packs of this repository, not
  the third-party material above and no trademark of anyone.
