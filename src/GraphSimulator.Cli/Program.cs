using System.Net;
using System.Text;
using GraphSimulator.Core;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Dsl;
using GraphSimulator.Core.Modules;

namespace GraphSimulator.Cli;

internal static class Program
{
    private const string DefaultManifest = "packs/simulator.yaml";

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("""
                graphsim validate [manifest]
                graphsim call <METHOD> <url> [json-body] [--token <jwt>] [--manifest <path>]
                graphsim token <user-oid-or-upn> [scope ...] [--resource <uri>] [--manifest <path>]
                graphsim script <file> [--max <chars>] [--manifest <path>]
                graphsim serve [--port 5480] [--manifest <path>]     → http://localhost:5480/{host}/{path}
                """);
            return 0;
        }

        // Ctrl+C cancels in-flight work (including LLM calls) instead of killing the process mid-write.
        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdown.Cancel();
        };

        try
        {
            return args[0] switch
            {
                "validate" => await ValidateAsync(args.ElementAtOrDefault(1) ?? DefaultManifest, shutdown.Token),
                "call" => await CallAsync(args, shutdown.Token),
                "token" => await TokenAsync(args, shutdown.Token),
                "serve" => await ServeAsync(args, shutdown.Token),
                "script" => await ScriptAsync(args, shutdown.Token),
                _ => Fail($"Unknown command '{args[0]}'."),
            };
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return Fail("Cancelled.");
        }
        catch (DslException ex)
        {
            return Fail(ex.Message);
        }
        catch (GraphSimulator.Core.Functional.DslValidationException ex)
        {
            return Fail(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Fail(Environment.GetEnvironmentVariable("GRAPHSIM_DEBUG") is { Length: > 0 } ? ex.ToString() : ex.Message);
        }
    }

    private static async Task<SimulationEngine> LoadAsync(string manifest, CancellationToken cancellationToken)
    {
        var engine = await StandardModules.LoadAsync(manifest, cancellationToken: cancellationToken);
        engine.Log = message => Console.Error.WriteLine($"[graphsim] {message}");
        return engine;
    }

    private static async Task<int> ValidateAsync(string manifest, CancellationToken cancellationToken)
    {
        var engine = await LoadAsync(manifest, cancellationToken);
        Console.WriteLine($"OK: {engine.Model.Sources.Count} file(s), {engine.Model.Services.Count} service(s), {engine.Model.Types.Count} type(s), " +
                          $"{engine.Store.CollectionPaths.Count()} seeded collection(s); hosts: {string.Join(", ", engine.Hosts)}");
        return 0;
    }

    private static async Task<int> CallAsync(string[] args, CancellationToken cancellationToken)
    {
        var options = Options(args, out var positional);
        if (positional.Count < 3)
        {
            return Fail("usage: graphsim call <METHOD> <url> [json-body]");
        }

        var engine = await LoadAsync(options.GetValueOrDefault("manifest") ?? DefaultManifest, cancellationToken);
        var request = SimRequest.Create(positional[1], positional[2], positional.ElementAtOrDefault(3), options.GetValueOrDefault("token"));
        var response = await engine.HandleAsync(request, cancellationToken);
        await DrainAgentsAsync(engine, cancellationToken);
        Console.WriteLine($"HTTP {(int)response.StatusCode} {response.StatusCode}");
        foreach (var (name, value) in response.Headers)
        {
            Console.WriteLine($"{name}: {value}");
        }

        if (response.HasBody)
        {
            Console.WriteLine();
            Console.WriteLine(response.Text ?? response.Body!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        return response.IsSuccess ? 0 : 2;
    }

    /// <summary>
    /// Runs a stateful request script against one engine. Each line: <c>[expect=NNN] METHOD URL [body]</c>; lines starting
    /// with <c>#</c> are comments; <c>@as &lt;user&gt; [scopes...]</c> switches to a signed token for that user
    /// (<c>@as anonymous</c> drops the token). Prints status and a body excerpt per request.
    /// </summary>
    private static async Task<int> ScriptAsync(string[] args, CancellationToken cancellationToken)
    {
        var options = Options(args, out var positional);
        var engine = await LoadAsync(options.GetValueOrDefault("manifest") ?? DefaultManifest, cancellationToken);
        var max = int.Parse(options.GetValueOrDefault("max") ?? "600", System.Globalization.CultureInfo.InvariantCulture);
        var file = positional.ElementAtOrDefault(1) ?? throw new InvalidOperationException("usage: graphsim script <file>");
        string? token = null;
        var failures = 0;
        foreach (var raw in await File.ReadAllLinesAsync(file, cancellationToken))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("@as ", StringComparison.Ordinal))
            {
                var parts = line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts[0] == "anonymous")
                {
                    token = null;
                }
                else
                {
                    var (minted, error) = await MintTokenAsync(engine, parts[0], [.. parts.Skip(1)], cancellationToken);
                    token = minted ?? throw new InvalidOperationException(error);
                }

                Console.WriteLine($"--- as {parts[0]} {string.Join(' ', parts.Skip(1))}");
                continue;
            }

            var expect = 0;
            if (line.StartsWith("expect=", StringComparison.Ordinal))
            {
                expect = int.Parse(line[7..10], System.Globalization.CultureInfo.InvariantCulture);
                line = line[10..].Trim();
            }

            var pieces = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            var request = SimRequest.Create(pieces[0], pieces[1], pieces.ElementAtOrDefault(2), token);
            if (pieces.ElementAtOrDefault(2) is { } text && !text.StartsWith('{') && !text.StartsWith('['))
            {
                request = request with
                {
                    Headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "text/plain" },
                };
            }

            var response = await engine.HandleAsync(request, cancellationToken);
            await DrainAgentsAsync(engine, cancellationToken);
            var body = response.HasBody ? response.SerializeBody() : string.Empty;
            var ok = expect == 0 ? (int)response.StatusCode < 500 : (int)response.StatusCode == expect;
            failures += ok ? 0 : 1;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {(int)response.StatusCode} {pieces[0]} {pieces[1]}");
            if (body.Length > 0)
            {
                Console.WriteLine("     " + (body.Length > max ? body[..max] + "…" : body));
            }
        }

        Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILURE(S)");
        return failures == 0 ? 0 : 3;
    }

    /// <summary>Signs in through the simulated Entra ROPC flow with the built-in Azure CLI public client.</summary>
    private static async Task<(string? Token, string? Error)> MintTokenAsync(SimulationEngine engine, string user, List<string> scopes, CancellationToken cancellationToken)
    {
        var principal = engine.FindPrincipal(user);
        if (principal is null)
        {
            return (null, $"User '{user}' not found.");
        }

        var resource = scopes.FirstOrDefault(s => s.Contains("://", StringComparison.Ordinal)) is { } first ? first[..first.LastIndexOf('/')] : "https://graph.microsoft.com";
        var scope = scopes.Count == 0 ? $"{resource}/.default" : string.Join(' ', scopes.Select(s => s.Contains("://", StringComparison.Ordinal) ? s : $"{resource}/{s}"));
        var response = await RopcAsync(engine, principal, scope, cancellationToken);
        return response.IsSuccess ? (response.Body!["access_token"]!.ToString(), null) : (null, response.SerializeBody());
    }

    private static async Task<int> TokenAsync(string[] args, CancellationToken cancellationToken)
    {
        var options = Options(args, out var positional);
        if (positional.Count < 2)
        {
            return Fail("usage: graphsim token <user-oid-or-upn> [scope ...] [--resource <uri>]");
        }

        var engine = await LoadAsync(options.GetValueOrDefault("manifest") ?? DefaultManifest, cancellationToken);
        var user = engine.FindPrincipal(positional[1]) ?? throw new InvalidOperationException($"User '{positional[1]}' not found.");
        var resource = options.GetValueOrDefault("resource") ?? "https://graph.microsoft.com";
        var scopes = positional.Count > 2 ? string.Join(' ', positional.Skip(2).Select(s => s.Contains("://", StringComparison.Ordinal) ? s : $"{resource}/{s}")) : $"{resource}/.default";
        var response = await RopcAsync(engine, user, scopes + " offline_access", cancellationToken);
        if (!response.IsSuccess)
        {
            return Fail(response.SerializeBody());
        }

        Console.WriteLine(response.Body!["access_token"]!.ToString());
        return 0;
    }

    private static ValueTask<GraphResult> RopcAsync(SimulationEngine engine, System.Text.Json.Nodes.JsonObject user, string scope, CancellationToken cancellationToken)
    {
        var form = $"client_id=04b07795-8ddb-461a-bbee-02f9e1bf7b46&grant_type=password&username={Uri.EscapeDataString(user["userPrincipalName"]!.ToString())}" +
                   $"&password={Uri.EscapeDataString(user["_password"]?.ToString() ?? string.Empty)}&scope={Uri.EscapeDataString(scope)}";
        return engine.HandleAsync(new SimRequest("POST", new Uri($"https://login.microsoftonline.com/{engine.Model.Tenant.Id}/oauth2/v2.0/token"))
        {
            Body = form,
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "application/x-www-form-urlencoded" },
        }, cancellationToken);
    }

    /// <summary>Runs the agent reactions a request caused before the next command (deterministic CLI/script output).</summary>
    private static async ValueTask DrainAgentsAsync(SimulationEngine engine, CancellationToken cancellationToken)
    {
        if (engine.GetFeature<GraphSimulator.Core.Modules.Agents.AgentRuntime>() is { } agents)
        {
            await agents.DrainAsync(cancellationToken);
        }
    }

    private static async Task<int> ServeAsync(string[] args, CancellationToken cancellationToken)
    {
        var options = Options(args, out _);
        var port = int.Parse(options.GetValueOrDefault("port") ?? "5480", System.Globalization.CultureInfo.InvariantCulture);
        var engine = await LoadAsync(options.GetValueOrDefault("manifest") ?? DefaultManifest, cancellationToken);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        Console.WriteLine($"GraphSimulator listening on http://localhost:{port}/{{host}}/{{path}}  e.g. http://localhost:{port}/graph.microsoft.com/v1.0/me");

        // Agents react in the background, each after the request that caused it has completed.
        var agentLoop = engine.GetFeature<GraphSimulator.Core.Modules.Agents.AgentRuntime>()?.RunAsync(cancellationToken) ?? Task.CompletedTask;

        var inFlight = new HashSet<Task>();
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }

            // Each request is served concurrently and awaited end to end; the engine's async gate serializes state access.
            var task = ServeOneAsync(engine, context, port, cancellationToken);
            lock (inFlight)
            {
                inFlight.Add(task);
            }

            _ = task.ContinueWith(t =>
            {
                lock (inFlight)
                {
                    inFlight.Remove(t);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        Task[] pending;
        lock (inFlight)
        {
            pending = [.. inFlight];
        }

        await Task.WhenAll(pending);
        listener.Stop();
        try
        {
            await agentLoop;
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C: the agent loop ends with the server.
        }

        return 0;
    }

    /// <summary>Serves one listener request; never throws (a failure becomes a 500 or a closed connection).</summary>
    private static async Task ServeOneAsync(SimulationEngine engine, HttpListenerContext context, int port, CancellationToken cancellationToken)
    {
        try
        {
            var raw = context.Request.RawUrl ?? "/";
            var trimmed = raw.TrimStart('/');
            var slash = trimmed.IndexOf('/', StringComparison.Ordinal);
            var host = slash < 0 ? trimmed : trimmed[..slash];
            var rest = slash < 0 ? "/" : trimmed[slash..];
            string? body = null;
            byte[]? bodyBytes = null;
            if (context.Request.HasEntityBody)
            {
                using var buffer = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(buffer, cancellationToken);
                bodyBytes = buffer.ToArray();
                body = context.Request.ContentEncoding.GetString(bodyBytes);
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in context.Request.Headers.AllKeys.OfType<string>())
            {
                headers[name] = context.Request.Headers[name] ?? string.Empty;
            }

            GraphResult result;
            try
            {
                var request = new SimRequest(context.Request.HttpMethod.ToUpperInvariant(), new Uri($"https://{host}{rest}")) { Headers = headers, Body = body, BodyBytes = bodyBytes };
                result = await engine.HandleAsync(request, cancellationToken);
            }
            catch (UriFormatException)
            {
                result = GraphResult.Error(HttpStatusCode.BadRequest, "BadRequest", $"Use http://localhost:{port}/{{host}}/{{path}}.");
            }

            Console.WriteLine($"{context.Request.HttpMethod} https://{host}{rest} -> {(int)result.StatusCode}");
            context.Response.StatusCode = (int)result.StatusCode;
            foreach (var (name, value) in result.Headers)
            {
                if (!name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.Headers[name] = value;
                }
            }

            if (result.HasBody)
            {
                var bytes = result.Bytes ?? Encoding.UTF8.GetBytes(result.SerializeBody());
                context.Response.ContentType ??= "application/json; charset=utf-8";
                await context.Response.OutputStream.WriteAsync(bytes, cancellationToken);
            }

            context.Response.Close();
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            Console.Error.WriteLine($"[graphsim] request aborted: {ex.GetType().Name}: {ex.Message}");
            context.Response.Abort();
        }
    }

    private static Dictionary<string, string> Options(string[] args, out List<string> positional)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        positional = [];
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                options[args[i][2..]] = args[++i];
            }
            else
            {
                positional.Add(args[i]);
            }
        }

        return options;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
