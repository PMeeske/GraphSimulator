using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Modules.Copilot;
using GraphSimulator.Core.Modules.Flows;

namespace GraphSimulator.Tests.Engine;

/// <summary>
/// Cloud flows (<c>flow</c> step, Workflow Definition Language) and the agent turn with tools (<c>orchestrate</c> step).
/// The flow is the shape an agent uses to reach a PC over a synced folder: write a request file, poll for the answer
/// file, answer the agent, clean up.
/// </summary>
public sealed class FlowAndAgentTests
{
    private sealed class Scope : IWorkflowScope
    {
        public Dictionary<string, JsonNode?> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, JsonNode?> Outputs { get; } = new(StringComparer.OrdinalIgnoreCase);

        public DateTimeOffset Now => TestHost.Now;

        public JsonNode? TriggerOutputs { get; init; }

        public JsonNode? CurrentItem => null;

        public bool TryGetVariable(string name, out JsonNode? value) => Variables.TryGetValue(name, out value);

        public JsonNode? ActionOutputs(string name) => Outputs.GetValueOrDefault(name);

        public JsonNode? Parameter(string name) => null;

        public Guid NewGuid() => Guid.Parse("00000000-0000-0000-0000-00000000000a");
    }

    private static Scope NewScope() => new()
    {
        TriggerOutputs = new JsonObject
        {
            ["headers"] = new JsonObject { ["X-MS-APIM-Tokens"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"$ConnectionKey\":\"Key abc\"}")) },
            ["body"] = new JsonObject { ["text"] = "notes_search", ["text_1"] = "{\"query\":\"Contoso\"}" },
        },
    };

    private static JsonNode? Render(string template, Scope scope) => WorkflowExpression.Render(JsonValue.Create(template), scope);

    [Fact]
    public void Expressions_of_a_request_file_flow_evaluate_like_the_service()
    {
        var scope = NewScope();
        scope.Variables["requestId"] = "r-1";
        scope.Variables["responseText"] = string.Empty;
        scope.Outputs["Get_meta"] = new JsonObject { ["statusCode"] = 200, ["body"] = new JsonObject { ["Id"] = "b!42", ["Name"] = "r-1.json" } };

        Assert.Equal(
            "{\"id\":\"r-1\",\"tool\":\"notes_search\",\"args\":{\"query\":\"Contoso\"}}",
            Render("@{concat('{\"id\":\"', variables('requestId'), '\",\"tool\":\"', triggerBody()?['text'], '\",\"args\":', if(empty(triggerBody()?['text_1']), '{}', triggerBody()?['text_1']), '}')}", scope)!.GetValue<string>());
        Assert.Equal("Key abc", Render("@json(decodeBase64(triggerOutputs().headers['X-MS-APIM-Tokens']))['$ConnectionKey']", scope)!.GetValue<string>());
        Assert.Equal("b!42", Render("@outputs('Get_meta')?['body/Id']", scope)!.GetValue<string>());
        Assert.Null(Render("@outputs('Get_meta')?['body/Missing']", scope));
        Assert.False(Render("@not(empty(variables('responseText')))", scope)!.GetValue<bool>());
        Assert.Equal("/rpc/responses/r-1.json", Render("@{concat('/rpc/responses/', variables('requestId'), '.json')}", scope)!.GetValue<string>());

        // A whole "@expr" keeps its type; "@{expr}" and mixed text are strings; "@@" is a literal at-sign; '' is a quote.
        Assert.Equal(3, Render("@add(1, 2)", scope)!.GetValue<long>());
        Assert.Equal("3", Render("@{add(1, 2)}", scope)!.GetValue<string>());
        Assert.Equal("@home, it's 3", Render("@@home, @{concat('it''s ', string(add(1, 2)))}", scope)!.GetValue<string>());
        Assert.IsType<JsonObject>(Render("@json('{\"a\":1}')", scope));
    }

    [Fact]
    public void An_unescaped_quote_or_an_unknown_function_is_an_invalid_template()
    {
        // The quote in "user's" ends the string literal: what follows is not a comma or a closing parenthesis.
        var broken = Assert.Throws<WorkflowExpressionException>(() => WorkflowExpression.Parse("if(empty(variables('r')), 'the user's own computer', variables('r'))"));
        Assert.Contains("is not valid: the string character 's' at position", broken.Message, StringComparison.Ordinal);
        Assert.Throws<WorkflowExpressionException>(() => WorkflowExpression.Parse("concat('a' 'b')"));
        var unbalanced = Assert.Throws<WorkflowExpressionException>(() => WorkflowExpression.Parse("concat('a', variables('b')"));
        Assert.Contains("expected token 'RightParenthesis' and actual 'EndOfData'", unbalanced.Message, StringComparison.Ordinal);
        Assert.NotNull(WorkflowExpression.Parse("if(empty(variables('r')), 'the user''s own computer', variables('r'))"));

        var unknown = Assert.Throws<WorkflowExpressionException>(() => WorkflowExpression.Parse("noSuchFunction('x')"));
        Assert.Contains("The template function 'noSuchFunction' is not defined or not valid.", unknown.Message, StringComparison.Ordinal);

        // A missing property is an error without '?', as on the service.
        var scope = NewScope();
        scope.Outputs["A"] = new JsonObject { ["body"] = new JsonObject() };
        Assert.Throws<WorkflowExpressionException>(() => Render("@outputs('A')['body']['nope']", scope));
        Assert.Throws<WorkflowExpressionException>(() => Render("@variables('neverInitialized')", scope));
    }

    private const string FlowJson = """
        {
          "properties": {
            "connectionReferences": { "shared_files": { "runtimeSource": "invoker", "connection": { "connectionReferenceLogicalName": "cr_files" }, "api": { "name": "shared_files" } } },
            "definition": {
              "triggers": { "manual": { "type": "Request", "kind": "Skills", "inputs": { "schema": { "type": "object" } } } },
              "actions": {
                "Init_id": { "runAfter": {}, "type": "InitializeVariable", "inputs": { "variables": [ { "name": "requestId", "type": "string", "value": "@{triggerBody()?['id']}" } ] } },
                "Init_text": { "runAfter": { "Init_id": ["Succeeded"] }, "type": "InitializeVariable", "inputs": { "variables": [ { "name": "responseText", "type": "string", "value": "" } ] } },
                "Create_request": {
                  "runAfter": { "Init_text": ["Succeeded"] }, "type": "OpenApiConnection",
                  "inputs": {
                    "host": { "connectionName": "shared_files", "operationId": "CreateFile", "apiId": "/providers/Microsoft.PowerApps/apis/shared_files" },
                    "parameters": { "folderPath": "/rpc/requests", "name": "@{concat(variables('requestId'), '.json')}", "body": "@{concat('{\"tool\":\"', triggerBody()?['text'], '\"}')}" },
                    "authentication": { "type": "Raw", "value": "@json(decodeBase64(triggerOutputs().headers['X-MS-APIM-Tokens']))['$ConnectionKey']" }
                  }
                },
                "Wait_for_response": {
                  "runAfter": { "Create_request": ["Succeeded"] }, "type": "Until",
                  "expression": "@not(empty(variables('responseText')))", "limit": { "count": 5, "timeout": "PT90S" },
                  "actions": {
                    "Delay": { "runAfter": {}, "type": "Wait", "inputs": { "interval": { "count": 2, "unit": "Second" } } },
                    "Read_response": {
                      "runAfter": { "Delay": ["Succeeded"] }, "type": "OpenApiConnection",
                      "inputs": { "host": { "connectionName": "shared_files", "operationId": "GetFileContentByPath", "apiId": "/providers/Microsoft.PowerApps/apis/shared_files" },
                                  "parameters": { "path": "@{concat('/rpc/responses/', variables('requestId'), '.json')}" } }
                    },
                    "Set_text": { "runAfter": { "Read_response": ["Succeeded"] }, "type": "SetVariable", "inputs": { "name": "responseText", "value": "@{string(outputs('Read_response')?['body'])}" } }
                  }
                },
                "Respond": {
                  "runAfter": { "Wait_for_response": ["Succeeded", "TimedOut", "Failed", "Skipped"] }, "type": "Response", "kind": "Skills",
                  "inputs": { "statusCode": 200, "schema": { "type": "object" }, "body": { "resultjson": "@{if(empty(variables('responseText')), '{\"ok\":false,\"error\":\"no answer\"}', variables('responseText'))}" } }
                },
                "Get_meta": {
                  "runAfter": { "Respond": ["Succeeded", "Skipped", "Failed"] }, "type": "OpenApiConnection",
                  "inputs": { "host": { "connectionName": "shared_files", "operationId": "GetFileMetadataByPath", "apiId": "/providers/Microsoft.PowerApps/apis/shared_files" },
                              "parameters": { "path": "@{concat('/rpc/responses/', variables('requestId'), '.json')}" } }
                },
                "Delete_response": {
                  "runAfter": { "Get_meta": ["Succeeded"] }, "type": "OpenApiConnection",
                  "inputs": { "host": { "connectionName": "shared_files", "operationId": "DeleteFile", "apiId": "/providers/Microsoft.PowerApps/apis/shared_files" },
                              "parameters": { "id": "@outputs('Get_meta')?['body/Id']" } }
                }
              }
            }
          }
        }
        """;

    // A file store behind a "connector": the answer file of request "late" appears on the third read, "never" has none.
    private static string Model(string llm = "") => $$"""
        tenant:
          id: 11111111-1111-1111-1111-111111111111
        settings:
          auth:
            requireToken: false
            enforcePermissions: false
            validateLifetime: false   # these tests run on the system clock (a Wait is a real delay)
        {{llm}}
        types:
          simFile:
            open: true
            key: id
        programs:
          connectorOperation:
            - "let(op=action.operationId, p=action.parameters)"
            - if: "op eq 'CreateFile'"
              then:
                - "create(in='/files', value=object('id', replace(concat(p.folderPath, '/', p.name), '/', '!'), 'path', concat(p.folderPath, '/', p.name), 'content', p.body, 'key', action.authentication.value, 'reads', 0))"
                - "let(actionResult=object('statusCode', 200, 'body', object('Id', concat('id:', p.name), 'Path', concat(p.folderPath, '/', p.name))))"
            - if: "op eq 'GetFileContentByPath'"
              then:
                - "let(request=first(filter(query('/files'), 'startswith(x.path, ''/rpc/requests/'')')))"
                - "let(reads=request.reads add 1)"
                - "update(entity=request, set=object('reads', reads))"
                - "let(answer=first(filter(query('/files'), 'x.path eq p.path')))"
                - if: "answer eq null and reads eq 3 and not(contains(request.path, 'never'))"
                  then: "create(in='/files', value=object('id', replace(p.path, '/', '!'), 'path', p.path, 'content', '{\"ok\":true,\"result\":[\"Onboarding.md\"]}'), as='answer')"
                - if: "answer eq null"
                  then: "respond(status=404, body=object('status', 404, 'message', 'File not found'))"
                - "let(actionResult=object('statusCode', 200, 'body', answer.content))"
            - if: "op eq 'GetFileMetadataByPath'"
              then:
                - "let(answer=first(filter(query('/files'), 'x.path eq p.path')))"
                - if: "answer eq null"
                  then: "respond(status=404, body=object('status', 404, 'message', 'File not found'))"
                - "let(actionResult=object('statusCode', 200, 'body', object('Id', answer.id, 'Name', last(split(answer.path, '/')))))"
            - if: "op eq 'DeleteFile'"
              then:
                - "delete(at=concat('/files/', p.id))"
                - "let(actionResult=object('statusCode', 200))"
        services:
          graph:
            hosts: [sim.example.test]
            annotations: false
            resources:
              files:
                collection: simFile
                keys: [id]
              runFlow:
                action:
                  status: 200
                  steps:
                    - flow:
                        definition: "${body.flow}"
                        triggerBody: "${body.trigger}"
                        triggerHeaders: "${object('X-MS-APIM-Tokens', base64('{\"$ConnectionKey\":\"Key abc\"}'))}"
                        timeScale: "${coalesce(body.timeScale, 0.001)}"
                      do:
                        - run: connectorOperation
                      as: flowRun
                    - "return(object('run', flowRun, 'files', mapitems(query('/files'), 'object(''path'', x.path, ''key'', x.key, ''content'', x.content)')))"
              checkFlow:
                action:
                  status: 200
                  steps:
                    - "return(object('errors', flowerrors(body.flow)))"
              ask:
                action:
                  status: 200
                  steps:
                    - orchestrate:
                        instructions: "You answer from the vault."
                        tools: "${array(object('name', 'vault_call', 'description', 'Calls a vault tool', 'parameters', object('type', 'object', 'properties', object('text', object('type', 'string')))))}"
                        messages: "${array(object('role', 'user', 'content', body.text))}"
                        maxSteps: 4
                      do:
                        - "let(toolResult=object('ok', true, 'echo', call.arguments.text, 'tool', call.name))"
                      as: turn
                    - "return(turn)"
        """;

    private static async Task<SimulationEngine> EngineAsync(string llm = "")
    {
        // The system clock: a Wait is a real (scaled) delay, which a fake clock would never complete.
        var engine = new SimulationEngine(SimulationModel.FromYaml(Model(llm))).Use(new CopilotModule()).Use(new FlowModule());
        return await engine.InitializeAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<JsonNode> PostAsync(SimulationEngine engine, string action, JsonObject body)
    {
        var result = await engine.SendAsync("POST", $"https://sim.example.test/{action}", TestHost.Token("u1"), body);
        Assert.True(result.IsSuccess, $"{(int)result.StatusCode} {result.SerializeBody()}");
        return result.Body!;
    }

    [Fact]
    public async Task A_flow_writes_the_request_polls_for_the_answer_responds_and_cleans_up()
    {
        var engine = await EngineAsync();
        var answer = await PostAsync(engine, "runFlow", new JsonObject
        {
            ["flow"] = JsonNode.Parse(FlowJson),
            ["trigger"] = new JsonObject { ["id"] = "late", ["text"] = "notes_search" },
        });

        var run = answer["run"]!;
        Assert.Equal("Succeeded", run["status"]!.GetValue<string>());
        Assert.Null(run["error"]);
        Assert.Equal(200, run["response"]!["statusCode"]!.GetValue<int>());
        Assert.Equal("{\"ok\":true,\"result\":[\"Onboarding.md\"]}", run["response"]!["body"]!["resultjson"]!.GetValue<string>());
        Assert.Equal(3, run["actions"]!["Wait_for_response"]!["iterations"]!.GetValue<int>());
        Assert.Equal(6, run["waitedSeconds"]!.GetValue<double>());
        Assert.Equal("Succeeded", run["actions"]!["Delete_response"]!["status"]!.GetValue<string>());

        // The request went through the connector with the caller's connection key; the answer file was removed again.
        var files = answer["files"]!.AsArray();
        var request = Assert.Single(files);
        Assert.Equal("/rpc/requests/late.json", request!["path"]!.GetValue<string>());
        Assert.Equal("{\"tool\":\"notes_search\"}", request["content"]!.GetValue<string>());
        Assert.Equal("Key abc", request["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_until_timeout_counts_flow_time_once_also_when_waits_take_real_time()
    {
        // Ten waits of 0.1 s fill a timeout of one second. With timeScale 1 the waits also take real time, which must
        // not be counted a second time (the loop would stop after five).
        var flow = FlowJson
            .Replace("\"limit\": { \"count\": 5, \"timeout\": \"PT90S\" }", "\"limit\": { \"count\": 100, \"timeout\": \"PT1S\" }", StringComparison.Ordinal)
            .Replace("\"interval\": { \"count\": 2, \"unit\": \"Second\" }", "\"interval\": { \"count\": 0.1, \"unit\": \"Second\" }", StringComparison.Ordinal);
        Assert.Contains("PT1S", flow, StringComparison.Ordinal);
        Assert.Contains("0.1", flow, StringComparison.Ordinal);

        var engine = await EngineAsync();
        var answer = await PostAsync(engine, "runFlow", new JsonObject
        {
            ["flow"] = JsonNode.Parse(flow),
            ["trigger"] = new JsonObject { ["id"] = "never", ["text"] = "bridge_ping" },
            ["timeScale"] = 1,
        });

        var iterations = answer["run"]!["actions"]!["Wait_for_response"]!["iterations"]!.GetValue<int>();
        Assert.InRange(iterations, 9, 10);
    }

    [Fact]
    public async Task Without_an_answer_the_flow_gives_up_at_its_limit_and_still_responds()
    {
        var engine = await EngineAsync();
        var answer = await PostAsync(engine, "runFlow", new JsonObject
        {
            ["flow"] = JsonNode.Parse(FlowJson),
            ["trigger"] = new JsonObject { ["id"] = "never", ["text"] = "bridge_ping" },
        });

        var run = answer["run"]!;
        Assert.Equal("{\"ok\":false,\"error\":\"no answer\"}", run["response"]!["body"]!["resultjson"]!.GetValue<string>());
        Assert.Equal(5, run["actions"]!["Wait_for_response"]!["iterations"]!.GetValue<int>());
        Assert.Equal(10, run["waitedSeconds"]!.GetValue<double>());
        Assert.Equal("Skipped", run["actions"]!["Set_text"]!["status"]!.GetValue<string>());
        Assert.Equal("Skipped", run["actions"]!["Delete_response"]!["status"]!.GetValue<string>());

        // The clean-up found no file: the run ends failed although the caller got its answer.
        Assert.Equal("Failed", run["status"]!.GetValue<string>());
        Assert.Equal("Get_meta", run["error"]!["action"]!.GetValue<string>());
        Assert.Equal("404", run["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Template_validation_names_the_action_with_the_broken_expression()
    {
        var engine = await EngineAsync();
        var valid = await PostAsync(engine, "checkFlow", new JsonObject { ["flow"] = JsonNode.Parse(FlowJson) });
        Assert.Empty(valid["errors"]!.AsArray());

        var broken = JsonNode.Parse(FlowJson)!;
        broken["properties"]!["definition"]!["actions"]!["Respond"]!["inputs"]!["body"]!["resultjson"] =
            "@{if(empty(variables('responseText')), '{\"error\":\"no answer from the user's own computer\"}', variables('responseText'))}";
        var refused = await PostAsync(engine, "checkFlow", new JsonObject { ["flow"] = broken.DeepClone() });
        var error = Assert.Single(refused["errors"]!.AsArray());
        Assert.Equal("Respond", error!["action"]!.GetValue<string>());
        Assert.Equal("InvalidTemplate", error["code"]!.GetValue<string>());
        Assert.Contains("The template action 'Respond' is not valid", error["message"]!.GetValue<string>(), StringComparison.Ordinal);

        // Run anyway (a definition that was never validated): the action fails, no response reaches the caller.
        var answer = await PostAsync(engine, "runFlow", new JsonObject { ["flow"] = broken, ["trigger"] = new JsonObject { ["id"] = "late", ["text"] = "x" } });
        Assert.Equal("InvalidTemplate", answer["run"]!["actions"]!["Respond"]!["code"]!.GetValue<string>());
        Assert.Null(answer["run"]!["response"]);
    }

    [Fact]
    public async Task An_action_type_the_simulator_does_not_run_fails_as_not_implemented()
    {
        var engine = await EngineAsync();
        var flow = JsonNode.Parse("""{ "definition": { "actions": { "Parse": { "runAfter": {}, "type": "ParseJson", "inputs": { "content": "{}" } } } } }""");
        var answer = await PostAsync(engine, "runFlow", new JsonObject { ["flow"] = flow, ["trigger"] = new JsonObject() });
        Assert.Equal("Failed", answer["run"]!["status"]!.GetValue<string>());
        Assert.Equal("NotImplemented", answer["run"]!["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_a_model_the_agent_turn_says_so_and_calls_no_tool()
    {
        var engine = await EngineAsync();
        var turn = await PostAsync(engine, "ask", new JsonObject { ["text"] = "What do I know about Contoso?" });
        Assert.Equal("no_model", turn["finish"]!.GetValue<string>());
        Assert.Null(turn["text"]);
        Assert.Empty(turn["toolCalls"]!.AsArray());
    }

    [Fact]
    public async Task The_model_picks_a_tool_the_program_runs_it_and_the_result_goes_back_to_the_model()
    {
        await using var model = new ScriptedChatServer(
            new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = null,
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "call_7",
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = "vault_call", ["arguments"] = "{\"text\":\"notes_search\"}" },
                }),
            },
            new JsonObject { ["role"] = "assistant", ["content"] = "Found it in Onboarding.md." });
        var engine = await EngineAsync($"copilot:\n  llm:\n    enabled: true\n    endpoint: {model.Endpoint}\n    model: scripted\n");

        var turn = await PostAsync(engine, "ask", new JsonObject { ["text"] = "What do I know about Contoso?" });

        Assert.Equal("stop", turn["finish"]!.GetValue<string>());
        Assert.Equal("Found it in Onboarding.md.", turn["text"]!.GetValue<string>());
        Assert.Equal(2, turn["steps"]!.GetValue<int>());
        var call = Assert.Single(turn["toolCalls"]!.AsArray());
        Assert.Equal("vault_call", call!["name"]!.GetValue<string>());
        Assert.Equal("notes_search", call["arguments"]!["text"]!.GetValue<string>());
        Assert.Equal("notes_search", call["result"]!["echo"]!.GetValue<string>());

        // First round: instructions, the user's turn and the tool definition. Second round: the tool's result.
        var first = model.Requests[0];
        Assert.Equal("system", first["messages"]![0]!["role"]!.GetValue<string>());
        Assert.Equal("What do I know about Contoso?", first["messages"]![1]!["content"]!.GetValue<string>());
        Assert.Equal("vault_call", first["tools"]![0]!["function"]!["name"]!.GetValue<string>());
        var toolMessage = model.Requests[1]["messages"]!.AsArray().Last()!;
        Assert.Equal("tool", toolMessage["role"]!.GetValue<string>());
        Assert.Equal("call_7", toolMessage["tool_call_id"]!.GetValue<string>());
        Assert.Contains("\"echo\":\"notes_search\"", toolMessage["content"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    /// <summary>An OpenAI-compatible chat-completions endpoint that answers with the scripted messages, in order.</summary>
    private sealed class ScriptedChatServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Queue<JsonObject> _script;
        private readonly Task _loop;

        public ScriptedChatServer(params JsonObject[] script)
        {
            _script = new Queue<JsonObject>(script);
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Endpoint = $"http://127.0.0.1:{port}/v1/chat/completions";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = ServeAsync();
        }

        public string Endpoint { get; }

        public List<JsonNode> Requests { get; } = [];

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _listener.Close();
            await _loop.ConfigureAwait(false);
        }

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync().ConfigureAwait(false);
                    using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                    {
                        Requests.Add(JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false))!);
                    }

                    var message = _script.Count > 0 ? _script.Dequeue() : new JsonObject { ["role"] = "assistant", ["content"] = "(script exhausted)" };
                    var body = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message }) };
                    var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                // Listener stopped.
            }
        }
    }
}
