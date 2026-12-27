using System.Security.Cryptography;
using System.Text;
using Emenda.Database;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Reports;

/// <summary>Private draft operations. Access comes from a trusted adapter, never from a request body.</summary>
internal sealed class ExamReportStore(MistakeDbContext db, IConfiguration? config = null)
{
    internal void RequirePilot(Access access, ExamPilot.Capability capability) =>
        ExamPilot.Require(config, access.Student, capability);

    internal sealed record Access(string Student, Guid Exam, int Subject, string Actor, bool CanEdit);
    internal sealed record Edit(int ExpectedRevision, Guid RequestKey, int FormatVersion, string Body, string Reason);
    internal sealed record Revision(Guid ReportId, int Number, string Body, int FormatVersion, string Author,
        string Reason, string Digest, DateTime CreatedAt, int Subject);
    internal sealed class Conflict(string code, int current) : Exception(code)
    {
        internal int CurrentRevision { get; } = current;
    }

    private sealed record Head(Guid Id, int Latest);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void RequireEditor(Access access)
    {
        if (!access.CanEdit || access.Exam == Guid.Empty || access.Subject is < 1 or > 9 ||
            string.IsNullOrWhiteSpace(access.Student) || string.IsNullOrWhiteSpace(access.Actor) ||
            access.Actor.Length > 256 || access.Actor.Contains('\0'))
            throw new ExtractionException("report_editor_required", 403);
    }

    internal static string Validate(Edit edit)
    {
        if (edit.RequestKey == Guid.Empty || edit.ExpectedRevision < 0 || edit.FormatVersion != 1 ||
            string.IsNullOrWhiteSpace(edit.Reason) || edit.Reason.Length > 512 || edit.Reason.Contains('\0') ||
            string.IsNullOrWhiteSpace(edit.Body) || edit.Body.Contains('\0'))
            throw new ExtractionException("invalid_report");
        if (edit.Body.Length > 1_048_576) throw new ExtractionException("report_too_large", 413);
        try
        {
            var bytes = Utf8.GetBytes(edit.Body);
            if (bytes.Length > 1_048_576) throw new ExtractionException("report_too_large", 413);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        catch (EncoderFallbackException) { throw new ExtractionException("invalid_report_encoding"); }
    }

    internal async Task<Revision?> ReadDraftAsync(Access access, int? number, CancellationToken ct)
    {
        RequireEditor(access);
        return await FindAsync(access, number, null, ct);
    }

    private Task<Revision?> FindAsync(Access access, int? number, Guid? requestKey, CancellationToken ct) =>
        db.Database.SqlQuery<Revision>($"""
            SELECT r.report_id AS "ReportId", r.revision AS "Number", r.body AS "Body",
                   r.format_version AS "FormatVersion", r.author AS "Author", r.reason AS "Reason",
                   r.digest AS "Digest", r.created_at AS "CreatedAt", r.subject AS "Subject"
            FROM exam_report h JOIN student_exam e ON e.student_id=h.student_id AND e.id=h.exam_id
            JOIN exam_report_revision r ON h.id=r.report_id
            WHERE h.student_id={access.Student} AND h.exam_id={access.Exam} AND e.subject={access.Subject}
              AND r.subject=e.subject
              AND CASE WHEN {requestKey}::uuid IS NULL THEN r.revision=COALESCE({number}::int,h.latest_revision)
                       ELSE r.request_key={requestKey}::uuid END
            """).SingleOrDefaultAsync(ct);

    internal async Task<Revision> SaveDraftAsync(Access access, Edit edit, CancellationToken ct)
    {
        RequireEditor(access);
        string digest = Validate(edit);
        await using var transaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        // Serialize first saves too, even when the report row does not exist yet.
        var exam = await db.Database.SqlQuery<Guid?>($"""
            SELECT id AS "Value" FROM student_exam
            WHERE student_id={access.Student} AND id={access.Exam} AND subject={access.Subject}
            FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (exam == null) throw new ExtractionException("exam_not_found", 404);

        var head = await db.Database.SqlQuery<Head>($"""
            SELECT id AS "Id", latest_revision AS "Latest" FROM exam_report
            WHERE student_id={access.Student} AND exam_id={access.Exam}
            """).SingleOrDefaultAsync(ct);
        int current = head?.Latest ?? 0;
        if (head != null)
        {
            // A reclassified paper may still own a receipt from another subject.
            // Detect a collision without loading its private text.
            var priorSubject = await db.Database.SqlQuery<int?>($"""
                SELECT subject AS "Value" FROM exam_report_revision
                WHERE report_id={head.Id} AND request_key={edit.RequestKey}
                """).SingleOrDefaultAsync(ct);
            if (priorSubject != null && priorSubject != access.Subject)
                throw new Conflict("report_request_key_reused", current);
            var prior = priorSubject == null ? null : await FindAsync(access, null, edit.RequestKey, ct);
            if (prior != null)
            {
                if (prior.Number - 1 != edit.ExpectedRevision || prior.Author != access.Actor ||
                    prior.FormatVersion != edit.FormatVersion || prior.Reason != edit.Reason || prior.Digest != digest)
                    throw new Conflict("report_request_key_reused", current);
                if (transaction != null) await transaction.CommitAsync(ct);
                return prior;
            }
        }
        RequirePilot(access, ExamPilot.Capability.Draft);
        if (current != edit.ExpectedRevision) throw new Conflict("report_revision_changed", current);
        var id = head?.Id ?? Guid.NewGuid();
        var next = checked(current + 1);
        if (head == null)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO exam_report(id,student_id,exam_id,latest_revision,created_at,updated_at)
                VALUES({id},{access.Student},{access.Exam},{next},clock_timestamp(),clock_timestamp())
                """, ct);
        else if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE exam_report SET latest_revision={next},updated_at=clock_timestamp()
                WHERE id={id} AND latest_revision={current}
                """, ct) != 1)
            throw new Conflict("report_revision_changed", current);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO exam_report_revision(report_id,revision,body,format_version,author,reason,created_at,digest,request_key,subject)
            VALUES({id},{next},{edit.Body},{edit.FormatVersion},{access.Actor},{edit.Reason},clock_timestamp(),
                {digest},{edit.RequestKey},{access.Subject})
            """, ct);
        var saved = await FindAsync(access, next, null, ct) ?? throw new InvalidOperationException("Report save failed.");
        RequirePilot(access, ExamPilot.Capability.Draft);
        if (transaction != null) await transaction.CommitAsync(ct);
        return saved;
    }
}
