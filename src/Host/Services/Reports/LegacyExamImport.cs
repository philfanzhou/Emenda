using System.Text.Json;
using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Access = Emenda.Host.Services.Reports.ExamReportStore.Access;

namespace Emenda.Host.Services.Reports;

// A maintenance operation on an exact, approved paper. Neither readers nor exporters invoke it.
internal sealed class LegacyExamImport(MistakeDbContext db, ReportSources sources, ExamReportStore drafts,
    ExtractionService images, IConfiguration config)
{
    private const string Section = "Emenda:ExamImport:";
    internal sealed record Original(Guid Id, int Position, string Sha256, Guid? EditToken, string MarksHash, int Marks, int Comments);
    internal sealed record Inventory(string Student, Guid Exam, int Subject, Guid ScoreToken, ReportEvidence.Score Score,
        Original[] Originals, Guid[] Confirmed, int Reviews, string HistoryHash, string Fingerprint, string[] Findings);
    internal sealed record Input(Guid Approval, string Fingerprint, string Body);
    internal sealed record Receipt(Guid ReportId, int Revision, string Digest, string Fingerprint);
    private sealed record State(ReportSources.Snapshot Source, Inventory Inventory);

    private ReportEvidence.Scope Scope(Access access)
    {
        ExamReportStore.RequireEditor(access);
        if (!config.GetValue<bool>(Section + "Enabled") || string.IsNullOrEmpty(db.CallerScope) ||
            db.CallerScope != config["Emenda:ExamReports:EvidenceCaller"] ||
            access.Student != config[Section + "Student"] || access.Actor != config[Section + "Actor"] ||
            !Guid.TryParse(config[Section + "Exam"], out var exam) || exam != access.Exam ||
            access.Subject != config.GetValue<int>(Section + "Subject"))
            throw new ExtractionException("import_denied", 403);
        return new(db.CallerScope, access.Student, access.Subject, access.Exam);
    }

    private async Task<State> InspectAsync(Access access, bool locked, CancellationToken ct)
    {
        var scope = Scope(access);
        var source = await sources.ReadAsync(scope, locked, ct);
        var findings = new HashSet<string>();
        var seen = new HashSet<string>();
        var pages = new List<Original>();
        foreach (var page in source.Originals)
        {
            if (!seen.Add(page.Sha256) || page.Position != pages.Count + 1) findings.Add("ambiguous_original");
            var (bytes, mime) = await images.ReadPageAsync(scope.Student, page.Id, "full", ct, scope.Exam);
            if (Payload.HashBytes(bytes) != page.Sha256 || mime != page.Mime)
                throw new ExtractionException("import_original_changed", 409);
            var marks = page.Annotations?.GetProperty("marks").EnumerateArray().ToArray() ?? [];
            pages.Add(new(page.Id, page.Position, page.Sha256, page.AnnotationVersion,
                ReportSources.Hash(page.Annotations), marks.Length, marks.Count(m => m.GetProperty("type").ValueEquals("text"))));
        }
        var history = await db.ProcessLogs.AsNoTracking().Where(log => log.MistakeItem.StudentId == scope.Student &&
            log.MistakeItem.SourceExamId == scope.Exam && log.MistakeItem.Subject == scope.Subject)
            .OrderBy(log => log.Id).Select(log => new { log.Id, log.MistakeItemId, log.Action, log.CreatedAt, log.Details })
            .ToArrayAsync(ct);
        var historyHash = ReportSources.Hash(history);
        var ids = pages.Select(p => p.Id).ToArray();
        if (await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM student_exam
            WHERE student_id={scope.Student} AND id<>{scope.Exam} AND subject={scope.Subject}
                AND pages @> {ids}::uuid[] AND pages <@ {ids}::uuid[]
            """).AnyAsync(ct)) findings.Add("ambiguous_exam");
        if (source.Pending > 0) findings.Add("unresolved_review");
        if (source.ScoreFindings.Any(f => f.Severity == "error")) findings.Add("inconsistent_score");
        if (source.Corrections.Any(c => string.IsNullOrWhiteSpace(c.Question))) findings.Add("ambiguous_item");
        var confirmed = source.Corrections.Select(c => c.Id).ToArray();
        var fingerprint = ReportSources.Hash(new { scope, source = source.Fingerprint(), pages, confirmed, historyHash });
        Scope(access);
        return new(source, new(scope.Student, scope.Exam, scope.Subject, source.ScoreToken, source.Score,
            pages.ToArray(), confirmed, history.Length, historyHash, fingerprint, findings.Order().ToArray()));
    }

    internal async Task<Inventory> InventoryAsync(Access access, CancellationToken ct) =>
        (await InspectAsync(access, false, ct)).Inventory;

    private ExamReportStore.Edit Approved(Input input)
    {
        var reference = config[Section + "SourceReference"];
        if (input.Approval == Guid.Empty || !Guid.TryParse(config[Section + "Approval"], out var approved) ||
            input.Approval != approved || config[Section + "SourceKind"] != "verified-markdown" ||
            !Guid.TryParse(reference, out var source) || source == Guid.Empty ||
            input.Fingerprint is not { Length: 64 } || input.Fingerprint != config[Section + "Fingerprint"])
            throw new ExtractionException("import_provenance_required", 403);
        var edit = new ExamReportStore.Edit(0, approved, 1, input.Body,
            $"Verified historical Markdown {source:D} approved under {approved:D} for {input.Fingerprint}");
        if (ExamReportStore.Validate(edit) != config[Section + "BodySha256"])
            throw new ExtractionException("import_digest_mismatch", 409);
        return edit;
    }

    internal async Task<Receipt> ImportAsync(Access access, Input input, CancellationToken ct)
    {
        var scope = Scope(access);
        var edit = Approved(input);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var before = await InspectAsync(access, true, ct);
        if (before.Inventory.Findings.Length != 0 || before.Inventory.Fingerprint != input.Fingerprint)
            throw new ExtractionException("import_review_required", 409);
        // Page notes remain evidence only. Existing drafts are never replaced.
        before.Source.Resolve(input.Body, scope);
        var saved = await drafts.SaveDraftAsync(access, edit, ct);
        var after = await InspectAsync(access, true, ct);
        if (after.Inventory.Findings.Length != 0 || before.Inventory.Fingerprint != after.Inventory.Fingerprint ||
            Approved(input) != edit)
            throw new ExtractionException("import_evidence_changed", 409);
        await tx.CommitAsync(ct);
        return new(saved.ReportId, saved.Number, saved.Digest, after.Inventory.Fingerprint);
    }
}
