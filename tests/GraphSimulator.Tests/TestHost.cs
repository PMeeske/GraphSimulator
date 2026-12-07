using System.Buffers.Text;
using System.Text;
using System.Text.Json.Nodes;
using GraphSimulator.Core;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Model;
using Microsoft.Extensions.Time.Testing;

namespace GraphSimulator.Tests;

/// <summary>Unsigned dev tokens (the claims-only validator ignores signatures by design) and engine helpers.</summary>
internal static class TestHost
{
    public static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    public const string TenantId = "11111111-1111-1111-1111-111111111111";

    public static string Token(string oid, params string[] scopes) => TokenFor("https://graph.microsoft.com", oid, scopes);

    public static string TokenFor(string audience, string oid, params string[] scopes) => Encode(new JsonObject
    {
        ["aud"] = audience,
        ["iss"] = $"https://sts.windows.net/{TenantId}/",
        ["tid"] = TenantId,
        ["oid"] = oid,
        ["scp"] = string.Join(' ', scopes),
        ["exp"] = Now.AddHours(1).ToUnixTimeSeconds(),
    });

    public static ValueTask<SimulationEngine> EngineAsync(params string[] yaml) =>
        new SimulationEngine(SimulationModel.FromYaml(yaml), new FakeTimeProvider(Now)).InitializeAsync(TestContext.Current.CancellationToken);

    /// <summary>An engine with modules attached (e.g. the outbound <c>http</c> step) before initialization.</summary>
    public static ValueTask<SimulationEngine> EngineWithAsync(IEnumerable<ISimulationModule> modules, params string[] yaml)
    {
        var engine = new SimulationEngine(SimulationModel.FromYaml(yaml), new FakeTimeProvider(Now));
        foreach (var module in modules)
        {
            engine.Use(module);
        }

        return engine.InitializeAsync(TestContext.Current.CancellationToken);
    }

    public static ValueTask<GraphResult> SendAsync(this SimulationEngine engine, string method, string url, string token, object? body = null) =>
        engine.HandleAsync(SimRequest.Create(method, url, body switch
        {
            null => null,
            string text => text,
            JsonNode node => node.ToJsonString(),
            _ => throw new ArgumentException("Body must be a string or JsonNode.", nameof(body)),
        }, token), TestContext.Current.CancellationToken);

    private static string Encode(JsonObject claims)
    {
        static string Segment(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
        return $"{Segment("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{Segment(claims.ToJsonString())}.";
    }
}
