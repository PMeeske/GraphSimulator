namespace GraphSimulator.DevProxyPlugin;

/// <summary>What the plugin does with a watched request that no simulated service or route implements.</summary>
public enum UnimplementedRouteBehavior
{
    /// <summary>Answer with the simulator's OData error (<c>404</c>, <c>{"error":{"code":...,"message":...}}</c>).</summary>
    NotFound,

    /// <summary>Let the request continue to later plugins and, if none answers, to the real service.</summary>
    PassThrough,
}

/// <summary>The <c>graphSimulator</c> section of <c>devproxyrc.json</c>.</summary>
public sealed class GraphSimulatorPluginConfiguration
{
    /// <summary>Simulation manifest (YAML), relative to the Dev Proxy config file. Supports <c>~appFolder</c> and <c>~/</c>.</summary>
    public string Manifest { get; set; } = "packs/simulator.yaml";

    /// <summary>Default <see cref="UnimplementedRouteBehavior.NotFound"/>: the graceful 404 OData error fallback.</summary>
    public UnimplementedRouteBehavior UnimplementedRoutes { get; set; } = UnimplementedRouteBehavior.NotFound;

    /// <summary>
    /// Optional JSON-lines request trace (method, URL, status, truncated bodies; <c>Authorization</c> never written),
    /// relative to the config file. <c>GRAPHSIM_TRACE</c> overrides it. Use it to see which routes a real client calls.
    /// </summary>
    public string? Trace { get; set; }

    /// <summary>Run the <c>agents:</c> of the model in the background (default true).</summary>
    public bool Agents { get; set; } = true;
}
