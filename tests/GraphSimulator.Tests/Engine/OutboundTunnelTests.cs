using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Modules.Http;

namespace GraphSimulator.Tests.Engine;

/// <summary>
/// <c>settings.outbound.tunnels</c>: a public https host mapped to a loopback origin, like a quick tunnel in front of a
/// local server. The origin sees the public Host and X-Forwarded-Proto; non-loopback origins are refused at load.
/// </summary>
public sealed class OutboundTunnelTests
{
    private static ValueTask<SimulationEngine> Engine(string origin) => TestHost.EngineWithAsync([new OutboundHttpModule()], Model(origin));

    private static string Model(string origin) => $$"""
        tenant:
          id: 11111111-1111-1111-1111-111111111111
        settings:
          auth:
            requireToken: false
            enforcePermissions: false
          outbound:
            tunnels:
              bridge.example.test: "{{origin}}"
        services:
          runtime:
            hosts: [runtime.example.test]
            annotations: false
            resources:
              invoke:
                action:
                  status: 200
                  steps:
                    - http:
                        method: POST
                        url: "https://bridge.example.test/mcp?x=1"
                        headers:
                          x-api-key: "k"
                        body: "${body}"
                      as: call
                    - "return(object('status', call.status, 'body', call.body, 'error', call.error))"
        """;

    [Fact]
    public async Task Tunnel_forwards_to_the_loopback_origin_with_the_public_host()
    {
        // A minimal HTTP/1.1 origin on loopback (HttpListener would reject the public Host header itself).
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var seen = new JsonObject();
        async Task ServeOnceAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            var stream = client.GetStream();
            var buffer = new byte[64 * 1024];
            var received = new List<byte>();
            int headerEnd;
            while ((headerEnd = IndexOf(received, "\r\n\r\n"u8.ToArray())) < 0)
            {
                var n = await stream.ReadAsync(buffer);
                received.AddRange(buffer.AsSpan(0, n).ToArray());
            }

            var head = Encoding.ASCII.GetString([.. received.Take(headerEnd)]).Split("\r\n");
            var headers = head.Skip(1).Select(l => l.Split(':', 2)).ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var length = int.Parse(headers.GetValueOrDefault("Content-Length", "0"), System.Globalization.CultureInfo.InvariantCulture);
            while (received.Count < headerEnd + 4 + length)
            {
                var n = await stream.ReadAsync(buffer);
                received.AddRange(buffer.AsSpan(0, n).ToArray());
            }

            seen["host"] = headers.GetValueOrDefault("Host");
            seen["proto"] = headers.GetValueOrDefault("X-Forwarded-Proto");
            seen["key"] = headers.GetValueOrDefault("x-api-key");
            seen["path"] = head[0].Split(' ')[1];
            seen["body"] = Encoding.UTF8.GetString([.. received.Skip(headerEnd + 4).Take(length)]);
            var reply = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"tools\":[]}}"u8.ToArray();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {reply.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(reply);
        }

        var server = ServeOnceAsync(); // runs up to its first await (the accept) and continues when the engine connects

        var engine = await Engine($"http://127.0.0.1:{port}");
        var result = await engine.SendAsync("POST", "https://runtime.example.test/invoke", token: null!,
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" });
        await server.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(200, result.Body?["status"]?.GetValue<int>());
        Assert.NotNull(result.Body?["body"]?["result"]?["tools"]);
        Assert.Equal("bridge.example.test", seen["host"]?.GetValue<string>());
        Assert.Equal("https", seen["proto"]?.GetValue<string>());
        Assert.Equal("k", seen["key"]?.GetValue<string>());
        Assert.Equal("/mcp?x=1", seen["path"]?.GetValue<string>());
        Assert.Contains("tools/list", seen["body"]?.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tunnel_to_an_unreachable_origin_is_a_failure_value_not_an_exception()
    {
        var engine = await Engine($"http://127.0.0.1:{FreePort()}");
        var result = await engine.SendAsync("POST", "https://runtime.example.test/invoke", token: null!, new JsonObject());
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(0, result.Body?["status"]?.GetValue<int>());
        Assert.False(string.IsNullOrEmpty(result.Body?["error"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Inbound_request_to_the_public_name_reaches_the_origin_and_its_answer_comes_back_unchanged()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var head = string.Empty;
        async Task ServeOnceAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            var stream = client.GetStream();
            var buffer = new byte[64 * 1024];
            var received = new List<byte>();
            while (IndexOf(received, "\r\n\r\n{}"u8.ToArray()) < 0)
            {
                var n = await stream.ReadAsync(buffer);
                received.AddRange(buffer.AsSpan(0, n).ToArray());
            }

            head = Encoding.ASCII.GetString([.. received]);
            var reply = "{\"error\":\"unauthorized\"}"u8.ToArray();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nWWW-Authenticate: ApiKey\r\nContent-Length: {reply.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(reply);
        }

        var server = ServeOnceAsync();
        var module = new OutboundHttpModule();
        await TestHost.EngineWithAsync([module], Model($"http://127.0.0.1:{port}"));
        var request = new SimRequest("POST", new Uri("https://bridge.example.test/mcp?x=1"))
        {
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "application/json", ["x-api-key"] = "k", ["Host"] = "bridge.example.test" },
            Body = "{}",
            BodyBytes = "{}"u8.ToArray(),
        };

        var result = await module.ForwardInboundAsync(request, TestContext.Current.CancellationToken);
        await server.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(module.IsTunnelHost("bridge.example.test"));
        Assert.NotNull(result);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Equal("{\"error\":\"unauthorized\"}", result.SerializeBody());
        Assert.Equal("ApiKey", result.Headers["WWW-Authenticate"]);
        Assert.StartsWith("POST /mcp?x=1 HTTP/1.1", head, StringComparison.Ordinal);
        Assert.Contains("Host: bridge.example.test\r\n", head, StringComparison.Ordinal);
        Assert.Contains("X-Forwarded-Proto: https\r\n", head, StringComparison.Ordinal);
        Assert.Contains("x-api-key: k\r\n", head, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inbound_request_is_a_502_when_the_origin_is_down_and_not_a_tunnel_matter_for_other_hosts()
    {
        var module = new OutboundHttpModule();
        await TestHost.EngineWithAsync([module], Model($"http://127.0.0.1:{FreePort()}"));

        var down = await module.ForwardInboundAsync(new SimRequest("GET", new Uri("https://bridge.example.test/mcp")), TestContext.Current.CancellationToken);
        var other = await module.ForwardInboundAsync(new SimRequest("GET", new Uri("https://runtime.example.test/invoke")), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, down?.StatusCode);
        Assert.Null(other);
        Assert.False(module.IsTunnelHost("runtime.example.test"));
    }

    [Theory]
    [InlineData("https://bridge.tunnel.example")]
    [InlineData("http://10.0.0.5:8787")]
    [InlineData("file:///etc/passwd")]
    public async Task Tunnel_origin_must_be_loopback(string origin) =>
        await Assert.ThrowsAnyAsync<DslException>(async () => await Engine(origin));

    private static int IndexOf(List<byte> data, byte[] pattern)
    {
        for (var i = 0; i + pattern.Length <= data.Count; i++)
        {
            if (pattern.Select((b, j) => data[i + j] == b).All(x => x))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}
