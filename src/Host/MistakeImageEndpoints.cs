using Emenda.Host.Services.Images;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Security;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;

namespace Emenda.Host;

/// <summary>
/// One authenticated read for every picture a mistake shows, at any display size. Extraction crops are
/// read from the authorized item’s own file references (digest-verified) and legacy images directly; no storage URL is exposed.
/// </summary>
public static class MistakeImageEndpoints
{
    public static WebApplication MapMistakeImageEndpoints(this WebApplication app)
    {
        app.MapGet("/api/mistakes/{id:guid}/images/{index:int}", ReadImageAsync);
        app.MapPut("/api/mistakes/{id:guid}/images/{index:int}", ManagedLegacyImageUpload.ReplaceAsync);
        return app;
    }

    private static async Task<IResult> ReadImageAsync(HttpContext http, Guid id, int index, string? size,
        MistakeDbContext db, IOssService oss, ManagedLegacyImageStore managed, ExtractionService extraction, ILoggerFactory loggers, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        var caller = http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] as string;
        if (string.IsNullOrWhiteSpace(caller)) return Error("caller_required", 401);
        return await ReadImageCoreAsync(id, index, size, db, oss, managed, extraction, loggers, ct);
    }

    internal static async Task<IResult> ReadImageCoreAsync(Guid id, int index, string? size,
        MistakeDbContext db, IOssService oss, ManagedLegacyImageStore managed, ExtractionService extraction, ILoggerFactory loggers, CancellationToken ct)
    {
        try
        {
            var picture = await MistakeImageReader.ReadAsync(id, index, size, db, oss, managed, extraction, loggers, ct);
            return picture.ToResponse(ct);
        }
        catch (ExtractionException error) { return Error(error.Code, error.Status); }
    }

    // Same error envelope as the rest of the /api/mistakes namespace.
    private static IResult Error(string code, int status) => Results.Json(new { success = false, errorKind = code }, statusCode: status);
}
