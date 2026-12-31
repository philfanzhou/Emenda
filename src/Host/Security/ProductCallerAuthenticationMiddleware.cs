using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using ServiceMantle.ApiKey.Http;

namespace Emenda.Host.Security;

/// <summary>
/// Authenticates product callers with <c>X-Api-Key</c> or <c>X-Emenda-Api-Key</c> and rejects
/// unauthenticated access to the business <c>/api</c> surface. Health,
/// contract and root endpoints stay anonymous. The caller name is recorded on
/// the request for audit and logging; student ownership is not resolved here
/// (the caller owns that responsibility).
/// </summary>
public sealed class ProductCallerAuthenticationMiddleware
{
    public const string CallerNameItemKey = "Emenda.CallerName";

    private static readonly object ExtractionOperationsItemKey = new();
    private static readonly object OperationsGranted = true;
    private static readonly object OperationsDenied = false;

    private readonly RequestDelegate _next;
    private readonly ILogger<ProductCallerAuthenticationMiddleware> _logger;

    public ProductCallerAuthenticationMiddleware(
        RequestDelegate next,
        ILogger<ProductCallerAuthenticationMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>Requires a verified machine credential with extraction operations access.</summary>
    public static IResult? RequireExtractionOperations(HttpContext http)
    {
        if (!http.Items.TryGetValue(ExtractionOperationsItemKey, out var grant) || grant is not bool canOperateExtractions)
        {
            return Results.Json(new { success = false, message = "caller authentication required" },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return canOperateExtractions ? null : Results.Json(
            new { success = false, message = "extraction operations capability required" },
            statusCode: StatusCodes.Status403Forbidden);
    }

    public async Task InvokeAsync(
        HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var result = await context.AuthenticateAsync(ApiKeyHandler.SchemeName);
        if (!result.Succeeded || result.Principal?.Identity?.Name is not { } caller)
        {
            await context.ChallengeAsync(ApiKeyHandler.SchemeName);
            if (context.Response.StatusCode == StatusCodes.Status503ServiceUnavailable)
            {
                await context.Response.WriteAsJsonAsync(new
                {
                    success = false, message = "caller credential storage unavailable"
                }, context.RequestAborted);
                return;
            }
            _logger.LogWarning(
                "Product caller authentication failed for {Method} {Path}",
                SanitizeForLog(context.Request.Method),
                SanitizeForLog(context.Request.Path.Value));
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                success = false,
                message = "caller authentication required"
            }).ConfigureAwait(false);
            return;
        }

        context.User = result.Principal;
        var isReview = context.GetEndpoint()?.Metadata.GetMetadata<ReviewAccess>() != null;
        if (!isReview && !ReviewAccess.Granted(context, ReviewAccess.Product))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        context.Items[ExtractionOperationsItemKey] = ReviewAccess.Granted(context, ReviewAccess.Extraction)
            ? OperationsGranted : OperationsDenied;
        var owner = caller;
        if (isReview && !ReviewAccess.Granted(context, ReviewAccess.Legacy))
        {
            // Credentials identify the process. Admission IDs use the historical product owner.
            var config = context.RequestServices.GetRequiredService<IConfiguration>();
            var configuredOwner = config["MaterialReview:Owner"];
            if (caller != config["MaterialReview:AdapterAppId"] || string.IsNullOrWhiteSpace(configuredOwner) ||
                ReviewAccess.Granted(context, ReviewAccess.Product))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var registry = context.RequestServices.GetRequiredService<CallerRegistry>();
            try
            {
                var entries = await registry.ListAsync(context.RequestAborted);
                if (!entries.Any(e => e.Name == configuredOwner && e.Enabled &&
                    (e.ExpiresAt == null || e.ExpiresAt > DateTimeOffset.UtcNow) &&
                    (e.Scopes == null || e.Scopes.Contains(ReviewAccess.Product))))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            catch (DynamicCallerStoreUnavailableException)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            owner = configuredOwner;
            _logger.LogInformation("Review adapter {AppId} acting for product {Owner}", caller, owner);
        }
        context.Items[CallerNameItemKey] = owner;
        context.User.AddIdentity(new ClaimsIdentity([new Claim("emenda:caller", caller)], "ProductCaller"));

        await _next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Escapes line breaks in request-controlled values so an unauthenticated
    /// caller cannot start a forged entry in plain-text log sinks.
    /// </summary>
    private static string? SanitizeForLog(string? value) =>
        value?.Replace("\r", "\\r").Replace("\n", "\\n");
}