using System.Data;
using System.Text.Json;
using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Access = Emenda.Host.Services.Reports.ExamReportStore.Access;
using Conflict = Emenda.Host.Services.Reports.ExamReportStore.Conflict;

namespace Emenda.Host.Services.Reports;

internal sealed class ExamPublicationService(MistakeDbContext db, ExamReportStore drafts, ReportSources sources)
{
    internal sealed record Publish(int ExpectedRevision, int? ExpectedPublished, string Fingerprint, Guid RequestKey);
    internal sealed record Preview(int Revision, int? Published, string Fingerprint, ReportDocument Document,
        ReportSources.Snapshot Sources, string Profile, bool Ready, ReportChecks.Finding[] Issues);
    internal sealed record Receipt(int Revision, DateTime PublishedAt, string Fingerprint);
    internal sealed record Entry(int Revision, DateTime PublishedAt, bool Stale);
    internal sealed record Published(Entry Publication, ReportDocument Document, ReportSources.Snapshot Sources,
        string Profile, string Digest)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal string? Markdown { get; init; }

        internal object Visible() => new { Publication, Document, Sources = Sources.Visible(), Profile, Digest };
    }

    private const string Profile = "exam-analysis-v1";
    private sealed record Frozen(ReportSources.Snapshot Sources, ReportDocument Document, string Profile, string Digest);
    private sealed record Saved(int Revision, DateTime PublishedAt, string Fingerprint, string Snapshot,
        int? Previous, string Actor, string Caller, int Subject);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 128 };

    private ReportEvidence.Scope Scope(Access access) =>
        new(db.CallerScope ?? "", access.Student, access.Subject, access.Exam);

    private Task<int?> PointerAsync(Guid id, CancellationToken ct) =>
        db.Database.SqlQuery<int?>($"SELECT published_revision AS \"Value\" FROM exam_report WHERE id={id}").SingleAsync(ct);

    internal async Task<Preview> PreviewAsync(Access access, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var draft = await drafts.ReadDraftAsync(access, null, ct) ?? throw new ExtractionException("report_not_found", 404);
        var scope = Scope(access);
        var source = await sources.ReadAsync(scope, false, ct);
        var check = ReportChecks.Assess(source);
        var result = new Preview(draft.Number, await PointerAsync(draft.ReportId, ct), source.Fingerprint(),
            source.Resolve(draft.Body, scope), source, Profile, check.Ready, check.Issues);
        if (tx != null) await tx.CommitAsync(ct);
        return result;
    }

    internal async Task<Receipt> PublishAsync(Access access, Publish input, CancellationToken ct)
    {
        ExamReportStore.RequireEditor(access);
        if (input.RequestKey == Guid.Empty || input.ExpectedRevision < 1 || input.ExpectedPublished is < 1 ||
            input.Fingerprint is not { Length: 64 }) throw new ExtractionException("invalid_publication");
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        var scope = Scope(access);
        var source = await sources.ReadAsync(scope, true, ct);
        var draft = await drafts.ReadDraftAsync(access, null, ct) ?? throw new ExtractionException("report_not_found", 404);
        var prior = await db.Database.SqlQuery<Saved>($"""
            SELECT p.revision AS "Revision",p.published_at AS "PublishedAt",p.fingerprint AS "Fingerprint",
                p.snapshot_json AS "Snapshot",p.previous_revision AS "Previous",p.actor AS "Actor",p.caller AS "Caller",
                r.subject AS "Subject"
            FROM exam_publication p JOIN exam_report_revision r USING(report_id,revision)
            WHERE p.report_id={draft.ReportId} AND p.request_key={input.RequestKey}
            """).SingleOrDefaultAsync(ct);
        if (prior != null)
        {
            if (prior.Revision != input.ExpectedRevision || prior.Previous != input.ExpectedPublished ||
                prior.Fingerprint != input.Fingerprint || prior.Actor != access.Actor || prior.Caller != scope.Caller ||
                prior.Subject != scope.Subject) throw new Conflict("report_request_key_reused", draft.Number);
            if (!source.Retains(Decode(prior).Sources)) throw new ExtractionException("report_evidence_removed", 409);
            if (tx != null) await tx.CommitAsync(ct);
            return new(prior.Revision, prior.PublishedAt, prior.Fingerprint);
        }
        drafts.RequirePilot(access, ExamPilot.Capability.Publish);
        if (draft.Number != input.ExpectedRevision) throw new Conflict("report_revision_changed", draft.Number);
        var previous = await PointerAsync(draft.ReportId, ct);
        if (previous != input.ExpectedPublished || previous == draft.Number)
            throw new Conflict("report_publication_changed", draft.Number);
        if (source.Fingerprint() != input.Fingerprint) throw new Conflict("report_sources_changed", draft.Number);
        ReportChecks.RequirePublishable(source);

        var snapshot = new Frozen(source, source.Resolve(draft.Body, scope), Profile, draft.Digest);
        var json = JsonSerializer.Serialize(snapshot, Json);
        if (json.Length > 32 * 1024 * 1024) throw new ExtractionException("report_snapshot_too_large", 413);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO exam_publication(report_id,revision,previous_revision,fingerprint,snapshot_json,published_at,
                request_key,actor,caller)
            VALUES({draft.ReportId},{draft.Number},{previous},{input.Fingerprint},{json},clock_timestamp(),
                {input.RequestKey},{access.Actor},{scope.Caller})
            """, ct);
        if (await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE exam_report SET published_revision={draft.Number},updated_at=clock_timestamp()
            WHERE id={draft.ReportId} AND latest_revision={draft.Number}
                AND published_revision IS NOT DISTINCT FROM {previous}::int
            """, ct) != 1) throw new Conflict("report_publication_changed", draft.Number);
        var time = await db.Database.SqlQuery<DateTime>($"""
            SELECT published_at AS "Value" FROM exam_publication WHERE report_id={draft.ReportId} AND revision={draft.Number}
            """).SingleAsync(ct);
        drafts.RequirePilot(access, ExamPilot.Capability.Publish);
        if (tx != null) await tx.CommitAsync(ct);
        return new(draft.Number, time, input.Fingerprint);
    }

    private static Frozen Decode(Saved row) =>
        JsonSerializer.Deserialize<Frozen>(row.Snapshot, Json) ?? throw new ExtractionException("report_unavailable", 503);

    private IQueryable<Saved> Publications(Access access, int? revision, bool history) =>
        db.Database.SqlQuery<Saved>($"""
            SELECT p.revision AS "Revision",p.published_at AS "PublishedAt",p.fingerprint AS "Fingerprint",
                p.snapshot_json AS "Snapshot",p.previous_revision AS "Previous",p.actor AS "Actor",p.caller AS "Caller",
                r.subject AS "Subject"
            FROM exam_report h JOIN exam_publication p ON p.report_id=h.id
            JOIN exam_report_revision r ON r.report_id=p.report_id AND r.revision=p.revision
            WHERE h.student_id={access.Student} AND h.exam_id={access.Exam} AND r.subject={access.Subject}
                AND p.caller={db.CallerScope} AND ({history} OR p.revision=COALESCE({revision}::int,h.published_revision))
            ORDER BY p.revision DESC
            """);

    internal async Task<Published> ReadAsync(Access access, int? revision, CancellationToken ct, bool includeMarkdown = false)
    {
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var source = await sources.ReadAsync(Scope(access), false, ct);
        var row = await Publications(access, revision, false).SingleOrDefaultAsync(ct)
            ?? throw new ExtractionException("report_not_found", 404);
        var frozen = Decode(row);
        if (!source.Retains(frozen.Sources)) throw new ExtractionException("report_evidence_removed", 409);
        string? body = null;
        if (includeMarkdown)
        {
            body = await db.Database.SqlQuery<string>($"""
                SELECT r.body AS "Value" FROM exam_report h JOIN exam_report_revision r ON h.id=r.report_id
                WHERE h.student_id={access.Student} AND h.exam_id={access.Exam} AND r.subject={access.Subject}
                  AND r.revision={row.Revision} AND r.digest={frozen.Digest}
                """).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("report_unavailable", 409);
        }
        if (tx != null) await tx.CommitAsync(ct);
        return new(new(row.Revision, row.PublishedAt, row.Fingerprint != source.Fingerprint()),
            frozen.Document, frozen.Sources, frozen.Profile, frozen.Digest) { Markdown = body };
    }

    internal async Task<List<Entry>> HistoryAsync(Access access, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var source = await sources.ReadAsync(Scope(access), false, ct);
        string fingerprint = source.Fingerprint();
        List<Entry> result = [];
        await foreach (var row in Publications(access, null, true).AsAsyncEnumerable().WithCancellation(ct))
            if (source.Retains(Decode(row).Sources))
                result.Add(new(row.Revision, row.PublishedAt, row.Fingerprint != fingerprint));
        if (tx != null) await tx.CommitAsync(ct);
        return result;
    }
}
