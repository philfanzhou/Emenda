using System.Net;
using Microsoft.AspNetCore.Http;

namespace Emenda.Service;

/// <summary>
/// Unified HTTP response envelope helper for all Mistake HTTP endpoints.
/// Response format:
///   Success: { "success": true, "data": ... } / { "success": true }
///   Failure: { "success": false, "message": "..." }
/// </summary>
public static class MistakeHttpResponse
{
    /// <summary>
    /// Success response: { "success": true, "data": ... }
    /// </summary>
    public static IResult Ok<T>(T data) => Results.Ok(new { success = true, data });

    /// <summary>
    /// 400 Bad Request: { "success": false, "message": "..." }
    /// </summary>
    public static IResult BadRequest(string message)
        => Results.BadRequest(new { success = false, message });

    /// <summary>
    /// 404 Not Found: { "success": false, "message": "..." }
    /// </summary>
    public static IResult NotFound(string message)
        => Results.NotFound(new { success = false, message });

    /// <summary>
    /// 500 Internal Server Error: { "success": false, "message": "..." }
    /// </summary>
    public static IResult Internal(string message)
        => Results.Json(new { success = false, message }, statusCode: (int)HttpStatusCode.InternalServerError);

}
