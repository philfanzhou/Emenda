using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Security;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host;

internal static class RepracticeSources
{
    internal sealed record Query(string StudentId, int[] Subjects, Guid? After = null,
        string[]? QuestionIds = null, Guid? ExamId = null);

    internal static async Task<IResult> ReadAsync(HttpContext http, Query input, MistakeDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] is not string caller ||
            string.IsNullOrWhiteSpace(caller) || db.CallerScope != caller)
            return Results.Unauthorized();
        if (!Guid.TryParse(input.StudentId, out var student) || student == Guid.Empty ||
            input.Subjects is not { Length: > 0 and <= 50 } || input.Subjects.Any(s => s <= 0) ||
            input.QuestionIds is { Length: 0 or > 100 } ||
            input.QuestionIds?.Any(id => !Guid.TryParse(id, out var q) || q == Guid.Empty) == true)
            return Results.BadRequest();
        var rows = await PageAsync(db, input with { StudentId = student.ToString("D") }, ct);
        return Results.Ok(new { items = rows.Take(200), after = rows.Count > 200 ? rows[199].Id : (Guid?)null });
    }

    internal sealed record Source(Guid Id, string StudentId, int Subject, int Grade,
        string? QuestionId, DateTimeOffset CollectedAt, DateTimeOffset Revision, string? RootCause,
        Guid? ExamId, string? Statement);

    private static string? Preview(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(content);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("statement", out var text) ||
                text.ValueKind != System.Text.Json.JsonValueKind.String) return null;
            var value = text.GetString();
            return value is { Length: > 240 } ? value[..240] + "…" : value;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    internal static async Task<List<Source>> PageAsync(MistakeDbContext db, Query input, CancellationToken ct)
    {
        // Suspend only disputed sources, retaining other originals for the same question.
        var disputed = !db.Database.IsRelational() ? Array.Empty<Guid>() : await db.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT source_id AS "Value" FROM review_task
            WHERE owner={db.CallerScope} AND student_id={input.StudentId} AND kind='mistake'
              AND state IN ('pending','processing','retrying','waiting_evidence')
              AND payload->>'category' IN ('misjudged','other','answer','wrongCrop','merged')
            """).ToArrayAsync(ct);
        var rows = db.LearningItems(input.StudentId).Where(m => !disputed.Contains(m.Id) && m.StudentId == input.StudentId &&
            input.Subjects.Contains(m.Subject) && m.ReviewStatus == (int)ReviewStatus.Confirmed);
        if (input.ExamId is Guid exam) rows = rows.Where(m => m.SourceExamId == exam);
        if (input.After is Guid after) rows = rows.Where(m => m.Id.CompareTo(after) > 0);
        var history = input.QuestionIds != null;
        if (input.QuestionIds is { } ids)
        {
            var keys = ids.SelectMany(x => new[] { Guid.Parse(x).ToString("D"), Guid.Parse(x).ToString("N") }).ToArray();
            rows = rows.Where(m => m.QuestionId != null && keys.Contains(m.QuestionId.ToLower()));
        }
        return await rows.OrderBy(m => m.Id).Take(201)
            .Select(m => new Source(m.Id, m.StudentId, m.Subject, m.Grade, m.QuestionId,
                m.ReviewedAt ?? m.CreatedAt, m.UpdatedAt ?? m.CreatedAt, history ? m.RootCause : null,
                m.SourceExamId, history ? null : Preview(m.Content)))
            .ToListAsync(ct);
    }
}
