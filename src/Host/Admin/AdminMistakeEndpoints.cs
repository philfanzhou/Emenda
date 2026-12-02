using Emenda.Host.Services.Images;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Host.Services.Extraction;
using Emenda.Service;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Admin;

internal static class AdminMistakeEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("", ListAsync);
        group.MapGet("/{id:guid}", async (Guid id, IMistakeDomainService service) =>
        {
            var item = await service.GetMistakeItemAsync(id);
            return item is null ? Results.NotFound() :
                Results.Ok(new { success = true, data = MistakeHttpEndpoints.ToDto(item, ImageVariants.Small, "/admin/api/mistakes") });
        });
        group.MapGet("/{id:guid}/images/{index:int}", (HttpContext http, Guid id, int index, string? size,
            MistakeDbContext db, IOssService oss, ManagedLegacyImageStore managed, ExtractionService extraction, ILoggerFactory logs, CancellationToken ct) =>
        {
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return MistakeImageEndpoints.ReadImageCoreAsync(new ExtractionAccess("admin", http.User.Identity?.Name ?? "admin", true),
                id, index, size, db, oss, managed, extraction, logs, ct);
        });
        group.MapDelete("/{id:guid}", async (Guid id, IMistakeDomainService service) =>
        {
            try
            {
                return await service.DeleteMistakeItemAsync(id) ? Results.Ok(new { success = true }) : Results.NotFound();
            }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "记录已变化，请重新查询。" }); }
        });
    }

    private static async Task<IResult> ListAsync(string? studentId, int? page, MistakeDbContext db, CancellationToken ct)
    {
        const int size = 20;
        var current = page ?? 1;
        if (current is < 1 or > 100000 || studentId?.Length > 36)
            return Results.BadRequest(new { message = "学生 ID 或页码无效。" });
        var query = db.MistakeItems.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(studentId)) query = query.Where(i => i.StudentId == studentId);
        var rows = await query.OrderByDescending(i => i.CreatedAt).ThenBy(i => i.Id)
            .Skip((current - 1) * size).Take(size + 1)
            .Select(i => new { i.Id, i.StudentId, i.Subject, i.ReviewStatus, i.CreatedAt, i.SourceKind, i.Content })
            .ToListAsync(ct);
        var items = rows.Take(size).Select(i => new { i.Id, i.StudentId, i.Subject, i.ReviewStatus, i.CreatedAt, i.SourceKind,
            statement = i.SourceKind == MistakeSourceKinds.Extraction && i.ReviewStatus is not (1 or 2) ? null : Preview(i.Content) });
        return Results.Ok(new { success = true, data = new { items, nextPage = rows.Count > size && current < 100000 ? current + 1 : (int?)null } });
    }

    private static string? Preview(string content)
    {
        using var json = JsonDocument.Parse(content);
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("statement", out var value)
            || value.ValueKind != JsonValueKind.String || value.GetString() is not { } statement) return null;
        return statement.Length <= 100 ? statement : statement[..100] + "…";
    }
}
