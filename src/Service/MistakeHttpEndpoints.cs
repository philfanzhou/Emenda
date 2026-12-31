using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Emenda.Common.Oss;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Service.Dtos;

namespace Emenda.Service;

/// <summary>
/// Mistake lifecycle HTTP endpoints. Business logic is delegated to IMistakeDomainService;
/// this class only adapts the protocol (JSON request/response envelopes).
/// </summary>
public static partial class MistakeHttpEndpoints
{
    /// <summary>
    /// Maps the mistake lifecycle endpoints (the /api group). Product caller
    /// authentication is enforced by middleware before these handlers run.
    /// </summary>
    public static IEndpointRouteBuilder MapMistakeHttpEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api");
        group.MapGet("/mistakes/{id:guid}", GetMistakeItem);
        group.MapGet("/mistakes/by-upload/{sourceUploadId}", GetMistakeItemsByUpload);
        group.MapGet("/mistakes/material-counts", CountMaterialsAsync);
        group.MapGet("/mistakes", GetMistakeItemList);
        group.MapPut("/mistakes/{id:guid}", UpdateMistakeItem);
        group.MapDelete("/mistakes/{id:guid}", DeleteMistakeItem);
        group.MapPost("/mistakes/presigned-url", GetPresignedUrl);
        return app;
    }

    private static IResult ErrorKind(string kind, int status) =>
        Results.Json(new { success = false, errorKind = kind }, statusCode: status);

    // GET /api/mistakes/{id:guid}
    private static async Task<IResult> GetMistakeItem(
        Guid id,
        IMistakeDomainService mistakeService)
    {
        var item = await mistakeService.GetMistakeItemAsync(id);
        if (item == null)
            return MistakeHttpResponse.NotFound("错题条目不存在");

        return MistakeHttpResponse.Ok(ToDto(item, ImageVariants.Small));
    }

    // GET /api/mistakes/by-upload/{sourceUploadId}
    private static async Task<IResult> GetMistakeItemsByUpload(
        string sourceUploadId,
        IMistakeDomainService mistakeService)
    {
        var items = await mistakeService.GetMistakeItemsByUploadAsync(sourceUploadId);
        return MistakeHttpResponse.Ok(new
        {
            items = items.Select(item => ToDto(item, ImageVariants.Thumbnail)).ToList()
        });
    }

    private static bool ValidMaterial(string? kind) => kind is "exam" or "worksheet" or "homework";

    private static async Task<IResult> CountMaterialsAsync([FromQuery] string studentId,
        [FromQuery] string materialKind, [FromQuery] Guid[] ids, IMistakeDomainService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(studentId) || !ValidMaterial(materialKind)
            || ids.Length is 0 or > 20 || ids.Contains(Guid.Empty))
            return ErrorKind("invalid_material", 400);
        var counts = await service.CountMaterialsAsync(studentId, materialKind, ids, ct);
        return MistakeHttpResponse.Ok(new { materialKind, counts });
    }

    // GET /api/mistakes
    private static async Task<IResult> GetMistakeItemList(
        [FromQuery] string? studentId,
        [FromQuery] int subject,
        [FromQuery] int grade,
        [FromQuery] int reviewStatus,
        [FromQuery] int page,
        [FromQuery] int size,
        [FromQuery] Guid? examId,
        [FromQuery] string? materialKind,
        [FromQuery] Guid? materialId,
        IMistakeDomainService mistakeService)
    {
        if ((materialKind != null || materialId.HasValue) &&
            (!ValidMaterial(materialKind) || !materialId.HasValue || materialId == Guid.Empty
                || examId.HasValue || string.IsNullOrWhiteSpace(studentId) || reviewStatus is not (0 or 2 or 4)))
            return ErrorKind("invalid_material", 400);

        (page, size) = MistakeListPaging.Normalize(page, size);

        var (items, totalCount) = await mistakeService.GetMistakeItemListAsync(
            studentId ?? string.Empty,
            subject,
            grade,
            reviewStatus,
            page,
            size, examId, materialKind, materialId);

        var result = BuildPageResult(items, totalCount, page, size);
        result.MaterialKind = materialKind;
        result.MaterialId = materialId;
        result.ExamId = examId;
        return MistakeHttpResponse.Ok(result);
    }

    private static PageMetaDto PageMeta(int page, int size, int totalCount) => new()
    {
        Page = page,
        Size = size,
        TotalCount = totalCount,
        TotalPages = MistakeListPaging.TotalPages(totalCount, size)
    };

    private static MistakeItemPageResult BuildPageResult(
        List<MistakeItemModel> items, int totalCount, int page, int size)
    {
        var result = new MistakeItemPageResult
        {
            PageMeta = PageMeta(page, size, totalCount)
        };
        result.Items.AddRange(items.Select(item => ToDto(item, ImageVariants.Thumbnail)));
        return result;
    }

    // PUT /api/mistakes/{id:guid}
    private static async Task<IResult> UpdateMistakeItem(
        Guid id,
        [FromBody] UpdateMistakeItemRequest request,
        IMistakeDomainService mistakeService)
    {
        var sourceRegions = request.SourceRegions.Count > 0
            ? request.SourceRegions.Select(r => new SourceRegionModel
            {
                SourceImagePath = r.SourceImagePath,
                BoundingBox = r.BoundingBox != null
                    ? new BoundingBoxModel
                    {
                        X1 = r.BoundingBox.X1,
                        Y1 = r.BoundingBox.Y1,
                        X2 = r.BoundingBox.X2,
                        Y2 = r.BoundingBox.Y2
                    }
                    : null
            }).ToList()
            : null;

        try
        {
            var updatedItem = await mistakeService.UpdateMistakeItemPartialAsync(
                id,
                studentId: string.IsNullOrWhiteSpace(request.StudentId) ? null : request.StudentId,
                subject: request.Subject > 0 ? request.Subject : null,
                grade: request.Grade > 0 ? request.Grade : null,
                sourceRegions: sourceRegions,
                questionId: request.QuestionId);

            if (updatedItem == null)
                return MistakeHttpResponse.NotFound("错题条目不存在");

            return MistakeHttpResponse.Ok(ToDto(updatedItem, ImageVariants.Small));
        }
        catch (MistakeConflictException ex)
        {
            return ErrorKind(ex.Code, 409);
        }
        catch (MistakeValidationException ex)
        {
            return MistakeHttpResponse.BadRequest(ex.Message);
        }
    }

    // DELETE /api/mistakes/{id:guid}
    private static async Task<IResult> DeleteMistakeItem(
        Guid id,
        IMistakeDomainService mistakeService)
    {
        try
        {
            var success = await mistakeService.DeleteMistakeItemAsync(id);
            return MistakeHttpResponse.Ok(new { success = success });
        }
        catch (MistakeValidationException ex)
        {
            return MistakeHttpResponse.BadRequest(ex.Message);
        }
    }

    private static bool IsInFolder(string objectPath, string folder)
    {
        var segments = new List<string>();
        foreach (var segment in objectPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
            }
            else segments.Add(segment);
        }
        return segments.Count >= 2 && string.Equals(segments[0], "mistakes", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], folder, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWorksheetPagePath(string path) => IsInFolder(Uri.UnescapeDataString(path), "worksheets");

    /// <summary>
    /// The prefix retired conversation collection wrote to. No row references these objects since schema v31;
    /// they hold other callers' evidence until the operator removes them, so nothing reads or signs them.
    /// </summary>
    public static bool IsRetiredConversationPath(string path) =>
        path.StartsWith("mistakes/conversation/", StringComparison.OrdinalIgnoreCase)
        || IsInFolder(Uri.UnescapeDataString(path), "conversation");

    // POST /api/mistakes/presigned-url
    private static async Task<IResult> GetPresignedUrl(
        [FromBody] GetPresignedUrlRequest request,
        IOssService ossService,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("MistakeHttpEndpoints");
        if (string.IsNullOrWhiteSpace(request.ObjectPath))
            return MistakeHttpResponse.BadRequest("object_path is required");
        // One size vocabulary for every image; unknown names are refused instead of creating unmanaged objects.
        if (ImageVariants.Normalize(request.Size) is not { } size)
            return ErrorKind("invalid_size", 400);
        if (IsWorksheetPagePath(request.ObjectPath)) return ErrorKind("worksheet_read_endpoint_required", 403);
        if (IsRetiredConversationPath(request.ObjectPath))
            return MistakeHttpResponse.NotFound($"Object not found: {request.ObjectPath}");
        if (request.ObjectPath.StartsWith("mistakes/extractions/", StringComparison.Ordinal) || IsInFolder(request.ObjectPath, "extractions"))
            return ErrorKind("extraction_read_endpoint_required", 403);
        if (!request.ObjectPath.StartsWith("mistakes/", StringComparison.Ordinal))
            return MistakeHttpResponse.BadRequest("object_path must start with mistakes/");
        // Variants are derived from their parent; a variant name is never itself a parent of further variants.
        if (size != ImageVariants.Full && ThumbnailHelper.IsThumbnailPath(request.ObjectPath))
            return ErrorKind("invalid_size", 400);

        var expirySeconds = request.ExpirySeconds > 0 ? request.ExpirySeconds : 3600;

        try
        {
            var exists = await ossService.ObjectExistsAsync(request.ObjectPath).ConfigureAwait(false);
            if (!exists)
                return MistakeHttpResponse.NotFound($"Object not found: {request.ObjectPath}");

            // 原图请求：直接返回
            if (size == "full")
            {
                var url = await ossService.GetPresignedUrlAsync(request.ObjectPath, expirySeconds).ConfigureAwait(false);
                return MistakeHttpResponse.Ok(new PresignedUrlResponse { Url = url, ExpirySeconds = expirySeconds });
            }

            // 缩略图请求：使用 ThumbnailHelper
            var (thumbnailUrl, expiry) = await ThumbnailHelper.GetOrGenerateThumbnailAsync(
                request.ObjectPath, size, ossService, expirySeconds, logger).ConfigureAwait(false);
            return MistakeHttpResponse.Ok(new PresignedUrlResponse { Url = thumbnailUrl, ExpirySeconds = expiry });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "GetPresignedUrl: failed for path {Path}", request.ObjectPath);
            return MistakeHttpResponse.Internal($"Failed to generate presigned URL: {ex.Message}");
        }
    }
}
