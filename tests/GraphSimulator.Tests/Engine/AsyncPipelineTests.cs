using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Modules.Copilot;
using Microsoft.Extensions.Time.Testing;

namespace GraphSimulator.Tests.Engine;

/// <summary>
/// The request path is asynchronous end to end: LLM calls are awaited (never blocked on) with the store gate released,
/// cancellation reaches the HTTP call, failures fall back to extractive answers, and re-entrant/concurrent requests are
/// serialized without deadlocks. The "LLM" is a stub OpenAI-compatible endpoint returning canned JSON.
/// </summary>
public sealed class AsyncPipelineTests
{
    private const string Root = "https://graph.microsoft.com/v1.0";
    private static readonly string Megan = TestHost.Token("u1", "User.Read");
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task LlmCall_IsAwaitedWithTheGateReleased_SoOtherRequestsAreServedMeanwhile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var stub = new StubChatServer();
        var engine = await CreateAsync(stub.Endpoint);

        var ask = engine.SendAsync("POST", $"{Root}/me/ask", Megan, new JsonObject { ["prompt"] = "What is the Q4 budget?" }).AsTask();
        await stub.Arrived.WaitAsync(Patience, ct);

        // The model is "thinking": a blocking implementation would hold the store and this would time out.
        var me = await engine.SendAsync("GET", $"{Root}/me", Megan).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.False(ask.IsCompleted);

        stub.Reply("The Q4 budget is 1.2M EUR [1].");
        var answer = await ask.WaitAsync(Patience, ct);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("The Q4 budget is 1.2M EUR [1].", answer.Body!["text"]!.GetValue<string>());
        Assert.Equal("stub-model", answer.Body!["model"]!.GetValue<string>());
        Assert.True(answer.Body!["grounded"]!.GetValue<bool>());

        // The grounding prompt was rendered from state before the gate was released.
        var userMessage = stub.LastRequest!["messages"]![1]!["content"]!.GetValue<string>();
        Assert.Contains("[1] Q4 Budget.docx: The Q4 budget is 1.2M EUR.", userMessage, StringComparison.Ordinal);
        Assert.Contains("Question: What is the Q4 budget?", userMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LlmCall_ObservesRequestCancellation_AndLeavesTheEngineUsable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var stub = new StubChatServer();
        var engine = await CreateAsync(stub.Endpoint);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var ask = engine.HandleAsync(
            SimRequest.Create("POST", $"{Root}/me/ask", new JsonObject { ["prompt"] = "budget?" }.ToJsonString(), Megan),
            request.Token).AsTask();
        await stub.Arrived.WaitAsync(Patience, ct);
        await request.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask.WaitAsync(Patience, ct));

        // The gate was re-acquired and released on the way out.
        var me = await engine.SendAsync("GET", $"{Root}/me", Megan).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task UnreachableLlm_FallsBackToExtractiveAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await CreateAsync($"http://127.0.0.1:{StubChatServer.FreePort()}/v1/chat/completions");

        var answer = await engine.SendAsync("POST", $"{Root}/me/ask", Megan, new JsonObject { ["prompt"] = "What is the Q4 budget?" })
            .AsTask().WaitAsync(Patience, ct);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("extractive", answer.Body!["model"]!.GetValue<string>());
        Assert.Contains("The Q4 budget is 1.2M EUR.", answer.Body!["text"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestStep_ReentersTheEngine_WithoutDeadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await CreateAsync("http://127.0.0.1:9/unused", enabled: false);

        var echo = await engine.SendAsync("POST", $"{Root}/me/echo", Megan, new JsonObject()).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(HttpStatusCode.OK, echo.StatusCode);
        Assert.Equal(200, echo.Body!["status"]!.GetValue<int>());
        Assert.Equal("Megan Bowen", echo.Body!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConcurrentRequests_AreSerializedConsistently()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = await TestHost.EngineAsync(MailModel.Yaml(MailModel.SendMailAsPipe));
        var token = TestHost.Token("u1", "User.Read", "Mail.ReadWrite");

        var created = await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            engine.SendAsync("POST", $"{Root}/me/messages", token, new JsonObject { ["subject"] = $"m{i}" }).AsTask()))
            .WaitAsync(Patience, ct);

        Assert.All(created, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(40, created.Select(r => r.Body!["id"]!.GetValue<string>()).Distinct().Count());
        Assert.Equal("40", (await engine.SendAsync("GET", $"{Root}/me/messages/$count", token)).Text);
    }

    [Fact]
    public async Task AsyncKleisli_SequenceHaltsAtTheFirstHalt_AndIsAssociative()
    {
        var ct = TestContext.Current.CancellationToken;
        Func<int, ValueTask<Result<int>>> inc = x => new(Result.Ok(x + 1));
        Func<int, ValueTask<Result<int>>> twice = async x =>
        {
            await Task.Yield();
            return Result.Ok(x * 2);
        };
        Func<int, ValueTask<Result<int>>> stop = _ => new(Result.Halt<int>(GraphResult.NoContent()));

        var left = await inc.Then(twice).Then(inc)(3).AsTask().WaitAsync(Patience, ct);
        var right = await inc.Then(twice.Then(inc))(3).AsTask().WaitAsync(Patience, ct);
        var sequenced = await AsyncKleisli.Sequence([inc, twice, inc])(3).AsTask().WaitAsync(Patience, ct);
        Assert.Equal("Ok(9)", left.ToString());
        Assert.Equal(left.ToString(), right.ToString());
        Assert.Equal(left.ToString(), sequenced.ToString());

        var calls = 0;
        Func<int, ValueTask<Result<int>>> counted = x =>
        {
            calls++;
            return new(Result.Ok(x));
        };
        var halted = await AsyncKleisli.Sequence([inc, stop, counted])(1).AsTask().WaitAsync(Patience, ct);
        Assert.True(halted.IsHalt);
        Assert.Equal(0, calls);
    }

    private static async Task<SimulationEngine> CreateAsync(string endpoint, bool enabled = true)
    {
        var yaml = Model
            .Replace("__ENABLED__", enabled ? "true" : "false", StringComparison.Ordinal)
            .Replace("__ENDPOINT__", endpoint, StringComparison.Ordinal);
        var engine = new SimulationEngine(SimulationModel.FromYaml(yaml), new FakeTimeProvider(TestHost.Now)).Use(new CopilotModule());
        return await engine.InitializeAsync(TestContext.Current.CancellationToken);
    }

    private const string Model = """
        tenant:
          id: 11111111-1111-1111-1111-111111111111
        settings:
          auth:
            requireToken: true
        copilot:
          llm:
            enabled: __ENABLED__
            endpoint: __ENDPOINT__
            model: stub-model
            timeoutSeconds: 60
        permissions:
          users:
            read: { self: [User.Read], other: [User.Read], app: [User.Read.All] }
            write: { self: [User.Read], other: [User.Read], app: [User.Read.All] }
        types:
          user:
            principal: true
            odataType: '#microsoft.graph.user'
            properties:
              id: string readOnly
              displayName: string
        services:
          graph:
            hosts: [graph.microsoft.com]
            versions: [v1.0]
            audiences: [https://graph.microsoft.com]
            resources:
              me:
                alias: /users/${caller.oid}
                delegatedOnly: true
              users:
                collection: user
                permissions: users
                children:
                  ask:
                    action:
                      permissions: users
                      status: 200
                      steps:
                        - "answer(prompt=body.prompt, hits=array(object('name', 'Q4 Budget.docx', 'body', 'The Q4 budget is 1.2M EUR.')), fields=array('body'), as='reply')"
                        - "return(reply)"
                  echo:
                    action:
                      permissions: users
                      status: 200
                      steps:
                        - "request(path='/me', as='me')"
                        - "return(object('status', me.status, 'name', me.body.displayName))"
        seed:
          - "create(in='/users', value=object('id', 'u1', 'displayName', 'Megan Bowen'))"
        """;

    /// <summary>An OpenAI-compatible chat-completions endpoint that answers only when told to.</summary>
    private sealed class StubChatServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _loop;

        public StubChatServer()
        {
            var port = FreePort();
            Endpoint = $"http://127.0.0.1:{port}/v1/chat/completions";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = ServeAsync();
        }

        public string Endpoint { get; }

        public JsonNode? LastRequest { get; private set; }

        public Task Arrived => _arrived.Task;

        public void Reply(string text) => _reply.TrySetResult(text);

        public static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            _reply.TrySetResult("(disposed)");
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
                        LastRequest = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false));
                    }

                    _arrived.TrySetResult();
                    var text = await _reply.Task.ConfigureAwait(false);
                    var body = new JsonObject
                    {
                        ["id"] = "chatcmpl-stub",
                        ["object"] = "chat.completion",
                        ["model"] = "stub-model",
                        ["choices"] = new JsonArray(new JsonObject
                        {
                            ["index"] = 0,
                            ["finish_reason"] = "stop",
                            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text },
                        }),
                    };
                    var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                // Listener stopped, or the client went away (cancellation test).
            }
        }
    }
}
