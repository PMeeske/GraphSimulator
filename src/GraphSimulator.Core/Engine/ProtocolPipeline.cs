using System.Text.Json;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Abstractions;
using GraphSimulator.Core.Auth;
using GraphSimulator.Core.Functional;
using GraphSimulator.Core.Model;
using GraphSimulator.Core.Parsing;

namespace GraphSimulator.Core;

/// <summary>Request body as JSON (when it parses) plus the raw text (media uploads, form posts).</summary>
public sealed record RequestBody(JsonNode? Json, string? Raw)
{
    /// <summary>Raw bytes of the body when the transport supplied them (media uploads).</summary>
    public byte[]? Bytes { get; init; }
}

/// <summary>
/// Reusable Kleisli stages for protocol handlers. Each stage is <c>input → Result&lt;output&gt;</c>, so a
/// handler is a LINQ comprehension that halts at the first failing stage with a service-shaped error.
/// </summary>
public static class ProtocolPipeline
{
    /// <summary>OData system query options (also accepts dollar-less and percent-encoded keys).</summary>
    public static Result<ODataQueryOptions> Query(string? queryString) =>
        ODataQueryOptions.TryParse(queryString, out var options, out var error)
            ? Result.Ok(options)
            : Result.Halt<ODataQueryOptions>(GraphErrors.BadRequest(error));

    /// <summary>JSON body; invalid JSON halts unless the content type is non-JSON (raw upload).</summary>
    public static Result<RequestBody> Body(SimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Body))
        {
            return Result.Ok(new RequestBody(null, request.Body) { Bytes = request.BodyBytes });
        }

        try
        {
            return Result.Ok(new RequestBody(JsonNode.Parse(request.Body), request.Body) { Bytes = request.BodyBytes });
        }
        catch (JsonException) when (!IsJsonContent(request))
        {
            return Result.Ok(new RequestBody(null, request.Body) { Bytes = request.BodyBytes });
        }
        catch (JsonException)
        {
            return Result.Halt<RequestBody>(GraphErrors.BadRequest(
                "Unable to read JSON request payload. Please ensure Content-Type header is set and payload is of valid JSON format."));
        }
    }

    /// <summary>Bearer token (or pre-authenticated override / anonymous fallback) → caller.</summary>
    public static Result<CallerContext> Authenticate(SimulationEngine engine, SimRequest request, ServiceDefinition service)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return engine.TryAuthenticate(request, service, out var caller, out var error)
            ? Result.Ok(caller)
            : Result.Halt<CallerContext>(error);
    }

    // A body without Content-Type that is not JSON is raw content: Graph's documented upload-session fragment PUT sends
    // only Content-Length and Content-Range. Only a body that claims to be JSON must parse as JSON.
    private static bool IsJsonContent(SimRequest request) =>
        request.Header("Content-Type")?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? false;
}
