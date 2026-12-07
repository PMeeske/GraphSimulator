using DevProxy.Abstractions.Plugins;
using DevProxy.Abstractions.Proxy;
using DevProxy.Abstractions.Proxy.Http;
using DevProxy.Abstractions.Utils;
using GraphSimulator.Core;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace GraphSimulator.DevProxyPlugin;

/// <summary>
/// Dev Proxy plugin that answers Microsoft Graph / M365, Entra ID, Copilot, Work IQ (MCP, A2A, REST) and Azure
/// (ARM, Key Vault) requests from a stateful simulation declared in YAML. All behaviour (resources, permissions,
/// business rules, seed data) lives in the manifest; this class only adapts Dev Proxy's request model to the
/// transport-neutral <see cref="SimulationEngine"/>.
/// <para>
/// Fully asynchronous: every intercepted request awaits <see cref="SimulationEngine.HandleAsync"/> with Dev Proxy's
/// cancellation token (LLM-backed Copilot answers release the store while the model runs), and nothing blocks on a
/// task. Requests that no simulated route implements get a 404 OData error, or pass through when configured.
/// </para>
/// </summary>
public sealed class GraphSimulatorPlugin(
    HttpClient httpClient,
    ILogger<GraphSimulatorPlugin> logger,
    ISet<UrlToWatch> urlsToWatch,
    IProxyConfiguration proxyConfiguration,
    IConfigurationSection pluginConfigurationSection) :
    BasePlugin<GraphSimulatorPluginConfiguration>(httpClient, logger, urlsToWatch, proxyConfiguration, pluginConfigurationSection)
{
    private const string DefaultContentType = "application/json; charset=utf-8";

    // Set by the plugin's response; never forwarded from the simulator's headers.
    private static readonly HashSet<string> TransportHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive",
    };

    private ISimulationModule[] _modules = [];
    private SimulationEngine? _engine;
    private RequestTrace? _trace;
    private GraphSimulator.Core.Modules.Http.OutboundHttpModule? _tunnel;
    private CancellationTokenSource? _agentsStop;

    public override string Name => nameof(GraphSimulatorPlugin);

    /// <summary>The loaded simulation (null until initialized, or when Dev Proxy runs a CLI subcommand).</summary>
    public SimulationEngine? Engine => _engine;

    /// <summary>
    /// Loads, validates, compiles and seeds the simulation. An invalid model fails Dev Proxy's startup with every
    /// DSL error and its YAML path, instead of a half-working proxy that answers 500s.
    /// </summary>
    public override async Task InitializeAsync(InitArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);
        await base.InitializeAsync(e, cancellationToken).ConfigureAwait(false);
        if (!e.IsProxyCommand)
        {
            return; // `devproxy cert export`, `devproxy config ...`: no proxy, no simulation.
        }

        var manifest = ProxyUtils.GetFullPath(Configuration.Manifest, ProxyConfiguration.ConfigFile);
        _modules = StandardModules.Create();
        SimulationEngine engine;
        try
        {
            engine = new SimulationEngine(SimulationModel.Load(manifest))
            {
                Log = message => Logger.LogInformation("{SimulatorMessage}", message),
            };
            foreach (var module in _modules)
            {
                engine.Use(module);
            }

            engine = await engine.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GraphSimulator.Core.Functional.DslValidationException or GraphSimulator.Core.Dsl.DslException
                                       or IOException or InvalidOperationException)
        {
            Logger.LogError("GraphSimulator could not load {Manifest}:\n{Errors}", manifest, ex.Message);
            throw;
        }

        _engine = engine;
        _tunnel = _modules.OfType<GraphSimulator.Core.Modules.Http.OutboundHttpModule>().FirstOrDefault();
        if ((Environment.GetEnvironmentVariable("GRAPHSIM_TRACE") is { Length: > 0 } tracePath ? tracePath : Configuration.Trace) is { Length: > 0 } trace)
        {
            _trace = new RequestTrace(ProxyUtils.GetFullPath(trace, ProxyConfiguration.ConfigFile));
            Logger.LogInformation("GraphSimulator request trace: {Trace}", _trace.Path);
        }

        if (Configuration.Agents && engine.GetFeature<GraphSimulator.Core.Modules.Agents.AgentRuntime>() is { Agents.Count: > 0 } agents)
        {
            _agentsStop = new CancellationTokenSource();
            _ = RunAgentsAsync(agents, _agentsStop.Token);
            Logger.LogInformation("GraphSimulator agents running: {Agents}", string.Join(", ", agents.Agents.Select(a => a.Name)));
        }

        var unwatched = engine.Hosts.Where(host => !IsWatched(host)).ToList();
        Logger.LogInformation(
            "GraphSimulator loaded {Manifest}: {Services} services, {Types} types; unimplemented routes: {Fallback}",
            manifest, engine.Model.Services.Count, engine.Model.Types.Count, Configuration.UnimplementedRoutes);
        if (unwatched.Count > 0)
        {
            Logger.LogInformation("Simulated hosts not in this plugin's urlsToWatch (requests to them reach the real service): {Hosts}",
                string.Join(", ", unwatched));
        }
    }

    public override async Task BeforeRequestAsync(ProxyRequestArgs e, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(e);
        var context = new LoggingContext(e.ProxySession);

        // A tunnel's public name (settings.outbound.tunnels) is answered by its local origin, whether or not the name is
        // in urlsToWatch: the simulated services call it, and so does the application that owns the origin.
        if (_tunnel is { } tunnel && !e.ProxySession.Request.IsWebSocketRequest && tunnel.IsTunnelHost(e.ProxySession.Request.RequestUri.Host))
        {
            var inbound = ToSimRequest(e.ProxySession.Request);
            if (await tunnel.ForwardInboundAsync(inbound, cancellationToken).ConfigureAwait(false) is { } forwarded)
            {
                if (_trace is { } tunnelTrace)
                {
                    await tunnelTrace.WriteAsync(inbound, forwarded, cancellationToken).ConfigureAwait(false);
                }

                Respond(e, forwarded);
                Logger.LogRequest($"{(int)forwarded.StatusCode} {forwarded.StatusCode} (tunnel origin)", MessageType.Mocked, context);
                return;
            }
        }

        if (!e.ShouldExecute(UrlsToWatch))
        {
            Logger.LogRequest("URL not matched", MessageType.Skipped, context);
            return;
        }

        if (_engine is not { } engine)
        {
            Logger.LogRequest("Simulator not loaded", MessageType.Skipped, context);
            return;
        }

        var source = e.ProxySession.Request;
        if (source.IsWebSocketRequest)
        {
            Logger.LogRequest("WebSocket upgrades are not simulated", MessageType.Skipped, context);
            return;
        }

        var request = ToSimRequest(source);
        var passThrough = Configuration.UnimplementedRoutes == UnimplementedRouteBehavior.PassThrough;
        if (passThrough && !engine.CanHandle(request))
        {
            Logger.LogRequest("No simulated service for this host", MessageType.Skipped, context);
            return;
        }

        var result = await engine.HandleAsync(request, cancellationToken).ConfigureAwait(false);
        if (_trace is { } trace)
        {
            await trace.WriteAsync(request, result, cancellationToken).ConfigureAwait(false);
        }

        if (result.IsRouteNotImplemented && passThrough)
        {
            Logger.LogRequest("Route not simulated; passing through", MessageType.PassedThrough, context);
            return;
        }

        Respond(e, result);
        Logger.LogRequest(
            $"{(int)result.StatusCode} {result.StatusCode}{(result.IsRouteNotImplemented ? " (route not simulated)" : string.Empty)}",
            MessageType.Mocked,
            context);
        if (result.Fault is { } fault)
        {
            Logger.LogError(fault, "GraphSimulator failed on {Method} {Url}", source.Method, source.Url);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Signals the agent loop to stop; it ends at its next await (nothing here waits on it).
            _agentsStop?.Cancel();
            _agentsStop?.Dispose();
            _agentsStop = null;
            _trace?.Dispose();
            _trace = null;
            foreach (var module in _modules.OfType<IDisposable>())
            {
                module.Dispose();
            }

            _modules = [];
            _tunnel = null;
            _engine = null;
        }

        base.Dispose(disposing);
    }

    /// <summary>Background agent dispatch for the proxy's lifetime; failures are logged, never thrown into Dev Proxy.</summary>
    private async Task RunAgentsAsync(GraphSimulator.Core.Modules.Agents.AgentRuntime agents, CancellationToken cancellationToken)
    {
        try
        {
            await agents.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Proxy shutting down.
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            Logger.LogError(ex, "GraphSimulator agent loop stopped");
        }
    }

    private bool IsWatched(string host)
    {
        var probe = host.StartsWith("*.", StringComparison.Ordinal) ? $"sim{host[1..]}" : host;
        return UrlsToWatch.Any(watch => !watch.Exclude && (watch.Url.IsMatch($"https://{probe}/") || watch.Url.IsMatch($"http://{probe}/")));
    }

    /// <summary>Maps Dev Proxy's request onto the engine's transport-neutral request (repeated headers are comma-joined).</summary>
    internal static SimRequest ToSimRequest(IHttpRequest source)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in source.Headers)
        {
            headers[header.Name] = headers.TryGetValue(header.Name, out var existing) ? $"{existing}, {header.Value}" : header.Value;
        }

        var hasBody = source.HasBody && source.Body.Length > 0;
        return new SimRequest(source.Method.ToUpperInvariant(), source.RequestUri)
        {
            Headers = headers,
            Body = hasBody ? source.BodyString : null,
            BodyBytes = hasBody ? source.Body.ToArray() : null,
        };
    }

    private static void Respond(ProxyRequestArgs e, GraphResult result)
    {
        var headers = result.Headers
            .Where(header => !TransportHeaders.Contains(header.Key))
            .Select(header => (IHttpHeader)new HttpHeader(header.Key, header.Value))
            .ToList();
        if (result.HasBody && !result.Headers.ContainsKey("Content-Type"))
        {
            headers.Add(new HttpHeader("Content-Type", DefaultContentType));
        }

        if (result.Bytes is { } bytes)
        {
            e.ProxySession.Respond(bytes, result.StatusCode, headers);
        }
        else
        {
            e.ProxySession.Respond(result.HasBody ? result.SerializeBody() : string.Empty, result.StatusCode, headers);
        }

        e.ResponseState.HasBeenSet = true;
    }
}
