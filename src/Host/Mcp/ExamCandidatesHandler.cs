using System.Text.Json;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Mcp;

internal sealed class ExamCandidatesHandler(MistakeDbContext db, ExtractionService extraction) : IExamHandler
{
    public IReadOnlyCollection<string> Operations => ["submit_exam_mistakes", "list_exam_mistakes"];
    private sealed record Query(Guid? Cursor = null);

    public async Task<string?> BaseVersionAsync(ExamDelegation call, CancellationToken ct) =>
        (await new ReportSources(db).ReadAsync(new(call.Caller, call.Student, call.Subject, call.Exam), false, ct)).Fingerprint();

    public async Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct)
    {
        if (call.Operation == "submit_exam_mistakes")
        {
            var request = payload.Read<ExtractionService.CandidateRequest>();
            if (request.Fingerprint != await BaseVersionAsync(call, ct))
                throw new ExtractionException("base_version_changed", 409);
            ExamCandidateAssociation? association = null;
            if (request.RecordReference.ValueKind != JsonValueKind.Undefined)
            {
                association = await ExamCandidateAssociation.ResolveAsync(db, call, request, ct);
                if (association is null)
                    return new { version = request.ExpectedVersion, submitted = 0, pending = 0,
                        recordAssociation = new { state = "rejected", code = "record_reference_rejected" } };
            }
            var outcome = await extraction.SubmitExamCandidatesAsync(db, new(call.Caller, call.Actor.ToString()),
                call.Student, call.Exam, call.Subject, call.Request, request, ct);
            if (association is null) return outcome;
            var linked = await association.LinkAsync(db, call, outcome, ct);
            return new { outcome.Version, outcome.Submitted, outcome.Pending,
                recordAssociation = new { state = linked ? "linked" : "pending" } };
        }
        var cursor = payload.Read<Query>().Cursor;
        var query = db.MistakeItems.AsNoTracking().Where(m => m.StudentId == call.Student &&
            m.Subject == call.Subject && m.SourceExamId == call.Exam && m.ReviewStatus == (int)ReviewStatus.Confirmed);
        if (cursor is Guid last)
        {
            if (!await query.AnyAsync(i => i.Id == last, ct)) throw new ExtractionException("invalid_cursor");
            query = query.Where(i => i.Id.CompareTo(last) > 0);
        }
        var rows = await query.OrderBy(i => i.Id).Take(21).Select(i => new { i.Id, i.Content }).ToListAsync(ct);
        return new
        {
            items = rows.Take(20).Select(i =>
            {
                using var doc = JsonDocument.Parse(i.Content);
                string? Text(string field) => doc.RootElement.TryGetProperty(field, out var text) &&
                    text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                return new { itemId = i.Id, statement = Text("statement"), studentAnswer = Text("studentAnswer"),
                    referenceAnswer = Text("referenceAnswer"), explanation = Text("explanation"), evidence = Text("evidence") };
            }).ToArray(),
            nextCursor = rows.Count > 20 ? rows[19].Id : (Guid?)null
        };
    }
}
