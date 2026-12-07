using System.Net;
using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.Abstractions;

/// <summary>Factory for Graph-shaped OData error payloads (codes mirror the real service).</summary>
public static class GraphErrors
{
    public static GraphResult BadRequest(string message, string code = "BadRequest") =>
        GraphResult.Error(HttpStatusCode.BadRequest, code, message);

    public static GraphResult Unauthorized(string message) =>
        GraphResult.Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken", message);

    public static GraphResult Forbidden(string code, string message, JsonObject? innerError = null) =>
        GraphResult.Error(HttpStatusCode.Forbidden, code, message, innerError);

    public static GraphResult NotFound(string code, string message) =>
        GraphResult.Error(HttpStatusCode.NotFound, code, message);

    public static GraphResult Conflict(string code, string message) =>
        GraphResult.Error(HttpStatusCode.Conflict, code, message);

    public static GraphResult EmptyPayload() =>
        BadRequest("Empty Payload. JSON content expected.");

    public static GraphResult UserNotFound(string key) =>
        NotFound("Request_ResourceNotFound", $"Resource '{key}' does not exist or one of its queried reference-property objects are not present.");

    public static GraphResult MessageNotFound() =>
        NotFound("ErrorItemNotFound", "The specified object was not found in the store.");

    public static GraphResult EventNotFound() =>
        NotFound("ErrorItemNotFound", "The specified object was not found in the store.");

    public static GraphResult DriveNotFound(string driveId) =>
        NotFound("itemNotFound", $"The drive '{driveId}' could not be found.");

    public static GraphResult DriveItemNotFound() =>
        NotFound("itemNotFound", "The resource could not be found.");

    /// <summary>
    /// Graceful fallback for routes that the parser or a visitor does not implement.
    /// Always a 404 so callers get a deterministic, Graph-shaped error instead of a pass-through.
    /// </summary>
    public static GraphResult RouteNotImplemented(string route, string detail) =>
        GraphResult.RouteNotImplemented(
            "RouteNotImplemented",
            $"Resource not found for the segment '{route}'. {detail}");

    /// <summary>A URL segment the model does not have, in the simulator's own words (404 <c>RouteNotImplemented</c>).</summary>
    public static GraphResult UnknownSegment(string segment) =>
        GraphResult.RouteNotImplemented(
            "RouteNotImplemented",
            $"Resource not found for the segment '{segment}'. This route is not implemented by the simulation model.",
            segment);

    /// <summary>
    /// The same failure in the words of the service (<c>unknownSegment: { status, code, message }</c> of the service
    /// definition; <c>{segment}</c> in the message is the segment). Microsoft Graph: 400 <c>BadRequest</c>.
    /// </summary>
    public static GraphResult UnknownSegment(string segment, JsonObject answer)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentNullException.ThrowIfNull(answer);
        var status = GraphJson.AsNumber(answer["status"]) is { } number ? (HttpStatusCode)(int)number : HttpStatusCode.BadRequest;
        var message = GraphJson.AsString(answer["message"]) ?? "Resource not found for the segment '{segment}'.";
        return GraphResult.RouteNotImplemented(
            status,
            GraphJson.AsString(answer["code"]) ?? "BadRequest",
            message.Replace("{segment}", segment, StringComparison.Ordinal),
            segment);
    }
}
