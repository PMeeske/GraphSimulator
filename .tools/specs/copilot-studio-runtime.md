# Copilot Studio agent runtime in GraphSimulator

What `packs/copilotstudio.yaml` (+ `Modules/Flows`, `Modules/CopilotStudio`, the `orchestrate` step of `Modules/Copilot`)
simulates, where each part comes from, and what is the simulator's own invention. Read this before changing the pack.

## Sources

The client side is taken from the Microsoft 365 Agents SDK for JavaScript, package `agents-copilotstudio-client`
(`github.com/microsoft/Agents-for-js`, `packages/agents-copilotstudio-client/src/`, read 2026-12-06):

| File | What the simulator takes from it |
|---|---|
| `powerPlatformEnvironment.ts` | The environment's own host: environment id, lower case, dashes removed; all but the last two characters, a dot, the last two, then `.environment.api.powerplatform.com` (production cloud). |
| `scopeHelper.ts` | Token audience `https://api.powerplatform.com`, delegated permission `CopilotStudio.Copilots.Invoke`. |
| `strategies/publishedBotStrategy.ts` | `/copilotstudio/dataverse-backed/authenticated/bots/{schema}/conversations[/{conversationId}]`, `api-version=2022-03-01-preview`. |
| `conversationEndpointDiscovery.ts` | `GET /copilotstudio/agents/{schema}/conversation-endpoints` answers `{ createConversation, executeTurn, continueTurn, subscribe? }`; the client checks each URL (https, same host family, `{conversationId}` only in the per-conversation ones). |
| `copilotStudioClient.ts` | Start: `POST` with `{ emitStartConversationEvent }`; turn: `POST` with `{ activity }`; both `Accept: text/event-stream`; the conversation id comes back in the `x-ms-conversationid` header; the body is server-sent events `event: activity` / `data: <Activity JSON>`, closed by `event: end`. |

The flow side follows the Workflow Definition Language of Azure Logic Apps / Power Automate (schema
`schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json`), the format of the
Dataverse column `workflow.clientdata`. Dataverse tables and messages (bots, botcomponents, workflows,
connectionreferences, `ImportSolution`, `PvaPublish`, `GrantAccess`) are in `packs/dataverse.yaml`; connections and the
connector runtime in `packs/powerapps.yaml` (`.tools/specs/powerplatform-routes.md`).

## What an agent is

The Dataverse bot with that schema name in the environment's organization, once it is published (`PvaPublish`).
Before that the discovery endpoint answers 404 `BotNotFound`.

- Instructions: `bots.configuration` → `agentSettings.instructions.segments[].value`.
- Tools: the bot's active botcomponents, by the `kind` in their YAML `data`:
  - `TaskDialog` with `action.kind: InvokeFlowTaskAction` → a cloud flow (`workflows({flowId}).clientdata`).
  - `ConnectorTool` → one operation of a first-party connector (program `rtConnectorOperation`).
  - `McpTool` → the tools of an MCP server behind a custom connector (`tools/list`, `tools/call` through the connector runtime).
- Who may talk to it: everyone when `accesscontrolpolicy` is 0 or 3; otherwise the owner and the people it was shared
  with (`GrantAccess`). Others get 403. Security-group sharing is not modelled.
- Tools run with the asking person's own connection (the agents this was built for use invoker authentication). A person
  without a signed-in connection for the tool's connector gets a reply that asks them to connect.

## One turn

1. The model decides (`orchestrate` step): the instructions, the conversation so far and the tools go to the configured
   chat-completions endpoint (`copilot.llm`); tool calls are run and their results handed back until the model answers
   or `settings.copilotStudio.maxOrchestrationSteps` is reached.
2. Without a model (`copilot.llm.enabled: false`, the default) the agent says so and names its tools. It never picks a
   tool by itself. `/call <tool> <json>` runs one tool directly; tests of the plumbing use that.
3. The reply: one `event` activity named `DynamicPlanStepFinished` per tool that ran, then the `message` activity.

**The model is not simulated.** Whole conversations need `copilot.llm` pointed at a model endpoint (a real one or a
stand-in of your own); its name is in `channelData.model` of every reply, and the agent chat shows it.

## Cloud flows

`flow: { definition, triggerBody, triggerHeaders, timeScale } do: <program> as: <run>` runs one flow with a request
trigger. Action types: InitializeVariable, SetVariable, IncrementVariable, AppendToStringVariable, AppendToArrayVariable,
Compose, OpenApiConnection, Wait, Until, If, Scope, Foreach, Response, Terminate (any other type fails its action with
`NotImplemented`); `runAfter` with Succeeded / Failed / Skipped / TimedOut. Every
`OpenApiConnection` runs the `do:` program with `action = { operationId, apiId, parameters, authentication, ... }`.

- A `Wait` lasts `interval × timeScale` of real time (`settings.copilotStudio.flowTimeScale`, default 1). Limits such as
  an `Until` timeout count unscaled flow time: what the waits asked for plus what the other actions really took.
- `flowerrors(clientdata)` lists what template validation refuses. Turning a flow on (`PATCH workflows(id)
  { statecode: 1 }`) is answered 400 `0x80060467` with `InvalidTemplate` when an expression does not parse.
- OneDrive for Business operations (`CreateFile`, `GetFileContentByPath`, `GetFileMetadataByPath`, `GetFileContent`,
  `GetFileMetadata`, `DeleteFile`) act on the simulated OneDrive of the connection's owner through Graph.

## The simulator's own (not taken from a source)

- The **value of the plan-step events** (`{ tool, label, kind, component, arguments, observation, flow, state }`) and
  `channelData` of the reply (`{ finish, model, connectionRequired, connectionApi, environmentId }`). The real service
  reports plan steps to clients too, in its own shape; nothing here should be read as that shape.
- The **texts** the agent says without a model, when a connection is missing, and for the two error cases
  (`OpenAIModelUnavailable`, `GenAIToolPlannerMaxStepsReached`: real error codes, modelled wording).
- The **wording of the InvalidTemplate error** follows the service's ("The template language expression '…' is not valid:
  the string character '…' at position '…' is not expected."); that the real service refuses at exactly the Dataverse
  state change was not checked against a tenant.
- `/call <tool> <json>`.
- No Conversation Start topic: a new conversation says nothing until the person writes.

## Not simulated

Topics and their trigger phrases, generative answers over knowledge sources, adaptive cards, the `subscribe` endpoint
(not offered by discovery), `continueTurn` beyond its URL, agent flows with other triggers, flow run history, licence
and message-capacity checks, security-group sharing, channels (Teams, Microsoft 365 Copilot).

## Tests

| What | Where |
|---|---|
| Expressions, flow runs, limits, the `orchestrate` loop | `tests/GraphSimulator.Tests/Engine/FlowAndAgentTests.cs` |
