using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Abstractions;

/// <summary>
/// Transport-neutral outcome of a simulated call: status, JSON or text body, headers.
/// </summary>
public sealed class GraphResult
{
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    private GraphResult(HttpStatusCode statusCode, JsonNode? body, string? text = null)
    {
        StatusCode = statusCode;
        Body = body;
        Text = text;
    }

    public HttpStatusCode StatusCode { get; }

    /// <summary>JSON body (null for empty or text responses).</summary>
    public JsonNode? Body { get; }

    /// <summary>Raw text body (media content, HTML), mutually exclusive with <see cref="Body"/>.</summary>
    public string? Text { get; }

    /// <summary>Binary body (photos, file attachments), mutually exclusive with <see cref="Body"/> and <see cref="Text"/>.</summary>
    public ReadOnlyMemory<byte>? Bytes { get; private init; }

    public IReadOnlyDictionary<string, string> Headers => _headers;

    /// <summary>True when no handler/visitor implements the route. Hosts may pass such requests through.</summary>
    public bool IsRouteNotImplemented { get; private init; }

    /// <summary>The URL segment the model does not have, when that is why the route is not implemented.</summary>
    public string? UnknownSegment { get; private init; }

    /// <summary>Unexpected exception captured while handling the request (status 500).</summary>
    public Exception? Fault { get; private init; }

    public bool IsSuccess => (int)StatusCode is >= 200 and < 300;

    public bool HasBody => Body is not null || Text is not null || Bytes is not null;

    public GraphResult WithHeader(string name, string value)
    {
        _headers[name] = value;
        return this;
    }

    /// <summary>Body as text; a binary body is base64 (the JSON batching representation of non-JSON bodies).</summary>
    public string SerializeBody() =>
        Bytes is { } bytes ? Convert.ToBase64String(bytes.Span) : Text ?? GraphJson.Serialize(Body);

    public static GraphResult Json(HttpStatusCode statusCode, JsonNode? body) => new(statusCode, body);

    public static GraphResult Ok(JsonNode body) => new(HttpStatusCode.OK, body);

    public static GraphResult Created(JsonNode body, string? location = null)
    {
        var result = new GraphResult(HttpStatusCode.Created, body);
        return location is null ? result : result.WithHeader("Location", location);
    }

    public static GraphResult Accepted() => new(HttpStatusCode.Accepted, body: null);

    public static GraphResult NoContent() => new(HttpStatusCode.NoContent, body: null);

    public static GraphResult Content(HttpStatusCode statusCode, string text, string contentType) =>
        new GraphResult(statusCode, body: null, text).WithHeader("Content-Type", contentType);

    public static GraphResult Binary(HttpStatusCode statusCode, ReadOnlyMemory<byte> bytes, string contentType) =>
        new GraphResult(statusCode, body: null) { Bytes = bytes }.WithHeader("Content-Type", contentType);

    /// <summary>
    /// 405: the resource is modelled but the method is not allowed on it (e.g. PATCH on a collection, or a method the
    /// model denies). Unlike <see cref="RouteNotImplemented"/> this is the real service's answer, not a simulation gap.
    /// </summary>
    public static GraphResult MethodNotAllowed() =>
        Error(HttpStatusCode.MethodNotAllowed, "BadRequest", "Specified HTTP method is not allowed for the request target.");

    public static GraphResult Redirect(string location) =>
        new GraphResult(HttpStatusCode.Found, body: null).WithHeader("Location", location);

    public static GraphResult Error(HttpStatusCode statusCode, string code, string message, JsonObject? innerError = null)
    {
        var error = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        };
        if (innerError is not null)
        {
            error["innerError"] = innerError;
        }

        return new GraphResult(statusCode, new JsonObject { ["error"] = error });
    }

    internal static GraphResult RouteNotImplemented(string code, string message, string? unknownSegment = null) =>
        RouteNotImplemented(HttpStatusCode.NotFound, code, message, unknownSegment);

    /// <summary>
    /// A route the model does not implement, answered with the status and error the real service gives for a URL segment
    /// it does not have. The marker stays: hosts may pass the request through and the trace flags it as not simulated.
    /// </summary>
    internal static GraphResult RouteNotImplemented(HttpStatusCode statusCode, string code, string message, string? unknownSegment) =>
        new(statusCode, Error(statusCode, code, message).Body)
        {
            IsRouteNotImplemented = true,
            UnknownSegment = unknownSegment,
        };

    internal static GraphResult ServerError(Exception exception) =>
        new(HttpStatusCode.InternalServerError,
            Error(HttpStatusCode.InternalServerError, "generalException", $"Simulator error: {exception.Message}").Body)
        {
            Fault = exception,
        };
}
