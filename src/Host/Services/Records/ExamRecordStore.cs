using System.Text.Json;
using Emenda.Database;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Records;

/// <summary>
/// Persistence boundary over paper_record_revision: immutable revision reads, revision-pinned
/// slices, compare-and-save writes and scoped receipts reusing exam_operation.
/// </summary>
internal sealed partial class ExamRecordStore(MistakeDbContext db)
{
    private sealed record StoredSnapshot(int Revision, short FormatVersion, string Body);
    private sealed record LatestRevision(int Revision, short FormatVersion, string Body, bool Same);
    private sealed record RevisionRow(int Revision, short FormatVersion, string RequestDigest, string Actor,
        DateTime CreatedAt);
    private sealed record OperationRow(string Student, Guid Exam, string Scope, string? BaseVersion, int Length,
        string Digest, bool Expired, string? Receipt, DateTime ExpiresAt);
    private sealed record OperationReceiptRow(string Student, Guid Exam, string Scope, string? BaseVersion,
        string Digest, string? Receipt);

    internal async Task<ExamRecordSnapshot?> ReadAsync(ExamRecordAccess access, int? revision,
        CancellationToken ct = default)
    {
        ExamRecordValidation.ValidateAccess(access);
        if (revision is <= 0) throw new ExamRecordException("invalid_request");
        var row = await db.Database.SqlQuery<StoredSnapshot>($"""
            SELECT r.revision AS "Revision", r.format_version AS "FormatVersion", r.body::text AS "Body"
            FROM student_exam e
            JOIN paper_record_revision r ON r.student_id=e.student_id AND r.exam_id=e.id
            WHERE e.student_id={access.Student} AND e.id={access.Exam} AND e.subject={access.Subject}
              AND r.revision = COALESCE({revision}::int,
                    (SELECT MAX(p.revision) FROM paper_record_revision p
                     WHERE p.student_id=e.student_id AND p.exam_id=e.id))
            """).SingleOrDefaultAsync(ct);
        if (row is null)
        {
            if (!await AuthorizedAsync(access, ct)) throw new ExamRecordException("record_unavailable", 403);
            if (revision is not null) throw new ExamRecordException("revision_not_found", 404);
            return null;
        }
        return new ExamRecordSnapshot(row.Revision, row.FormatVersion, row.Body,
            ExamRecordValidation.Hash(row.Body));
    }

    internal async Task<ExamRecordSlice?> ReadSliceAsync(ExamRecordAccess access, ExamRecordView view,
        int? revision, string? cursor, CancellationToken ct = default)
    {
        ExamRecordValidation.ValidateAccess(access);
        if (!Enum.IsDefined(view)) throw new ExamRecordException("invalid_request");
        if (revision is <= 0) throw new ExamRecordException("invalid_request");
        if (cursor is not null && revision is null) throw new ExamRecordException("invalid_request");
        var offset = cursor is null ? 0 : ExamRecordValidation.DecodeCursor(access, view, revision!.Value, cursor);
        var snapshot = await ReadAsync(access, revision, ct);
        if (snapshot is null) return null;
        using var document = ParseBody(snapshot.Body);
        var root = document.RootElement;
        var name = view == ExamRecordView.Pages ? "pages" : "questions";
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            throw new ExamRecordException("invalid_record");
        var total = array.GetArrayLength();
        if (cursor is not null && offset >= total) throw new ExamRecordException("invalid_cursor");
        var size = view == ExamRecordView.Pages ? ExamRecordLimits.PageSliceSize : ExamRecordLimits.QuestionSliceSize;
        var items = new List<JsonElement>(Math.Min(size, Math.Max(0, total - offset)));
        for (var index = offset; index < total && items.Count < size; index++) items.Add(array[index].Clone());
        var next = offset + items.Count < total
            ? ExamRecordValidation.EncodeCursor(access, view, snapshot.Revision, offset + items.Count)
            : null;
        return new ExamRecordSlice(snapshot.Revision, view, items, next);
    }

    internal async Task<ExamRecordReceipt> SaveAsync(ExamRecordAccess access, ExamRecordWrite write,
        CancellationToken ct = default)
    {
        ExamRecordValidation.ValidateAccess(access);
        ExamRecordValidation.ValidateWrite(write);
        var baseVersion = ExamRecordValidation.EncodeBaseVersion(write.ExpectedRevision, write.FormatVersion);
        var operationId = ExamRecordValidation.OperationId(access, write.RequestKey);
        var scopeHash = ExamRecordValidation.ScopeHash(access, write.RequestKey, baseVersion, write.RequestDigest);
        var length = ExamRecordValidation.Utf8.GetByteCount(write.Body);
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockExamAsync(access, ct);
        var now = await NowAsync(ct);
        var existing = await FindOperationAsync(access, operationId, ct);
        if (existing is not null)
        {
            if (existing.Student != access.Student || existing.Exam != access.Exam ||
                existing.Scope != scopeHash || existing.Digest != write.RequestDigest)
                throw new ExamRecordException("request_conflict", 409);
            if (existing.Receipt is null) throw new ExamRecordException("request_conflict", 409);
            var original = DeserializeReceipt(existing.Receipt);
            var sameBody = await db.Database.SqlQuery<bool>($"""
                SELECT (body = CAST({write.Body} AS jsonb)) AS "Value" FROM paper_record_revision
                WHERE student_id={access.Student} AND exam_id={access.Exam} AND revision={original.Revision}
                """).SingleOrDefaultAsync(ct);
            if (!sameBody) throw new ExamRecordException("request_conflict", 409);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return original;
        }
        var exists = await db.Database.SqlQuery<RevisionRow>($"""
            SELECT revision AS "Revision", format_version AS "FormatVersion", request_digest AS "RequestDigest",
                   actor AS "Actor", created_at AS "CreatedAt"
            FROM paper_record_revision
            WHERE student_id={access.Student} AND exam_id={access.Exam} AND request_key={write.RequestKey}
            """).SingleOrDefaultAsync(ct);
        if (exists is not null)
            throw new ExamRecordException("request_conflict", 409);
        var receipt = await PersistAsync(access, write.RequestKey, operationId, write.ExpectedRevision,
            write.FormatVersion, write.Body, write.RequestDigest, scopeHash, baseVersion, length, now, false, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return receipt;
    }

    internal async Task<ExamRecordReceiptLookup> ReceiptAsync(ExamRecordAccess access, Guid requestKey,
        string? requestDigest, CancellationToken ct = default)
    {
        ExamRecordValidation.ValidateAccess(access);
        if (requestKey == Guid.Empty) throw new ExamRecordException("invalid_request");
        if (requestDigest is not null) ExamRecordValidation.ValidateRequestDigest(requestDigest);
        var operationId = ExamRecordValidation.OperationId(access, requestKey);
        var row = await db.Database.SqlQuery<OperationReceiptRow>($"""
            SELECT student_id AS "Student", exam_id AS "Exam", scope_hash AS "Scope",
                   base_version AS "BaseVersion", digest AS "Digest", receipt AS "Receipt"
            FROM exam_operation WHERE caller={access.Caller} AND request_id={operationId}
            """).SingleOrDefaultAsync(ct);
        if (row is null || row.Student != access.Student || row.Exam != access.Exam)
            return new ExamRecordReceiptLookup(ExamRecordReceiptState.NotFound);
        var scope = ExamRecordValidation.ScopeHash(access, requestKey, row.BaseVersion ?? "", row.Digest);
        if (!string.Equals(scope, row.Scope, StringComparison.Ordinal))
            return new ExamRecordReceiptLookup(ExamRecordReceiptState.NotFound);
        if (requestDigest is not null && !string.Equals(requestDigest, row.Digest, StringComparison.Ordinal))
            return new ExamRecordReceiptLookup(ExamRecordReceiptState.NotFound);
        return row.Receipt is null
            ? new ExamRecordReceiptLookup(ExamRecordReceiptState.Pending)
            : new ExamRecordReceiptLookup(ExamRecordReceiptState.Committed, DeserializeReceipt(row.Receipt));
    }

    private async Task<ExamRecordReceipt> PersistAsync(ExamRecordAccess access, Guid requestKey, Guid operationId,
        int expectedRevision, int formatVersion, string body, string requestDigest, string scopeHash,
        string baseVersion, int length, DateTime now, bool staged, CancellationToken ct)
    {
        var latest = await db.Database.SqlQuery<LatestRevision>($"""
            SELECT revision AS "Revision", format_version AS "FormatVersion", body::text AS "Body",
                   (body = CAST({body} AS jsonb)) AS "Same"
            FROM paper_record_revision
            WHERE student_id={access.Student} AND exam_id={access.Exam}
            ORDER BY revision DESC LIMIT 1
            """).SingleOrDefaultAsync(ct);
        var current = latest?.Revision ?? 0;
        if (expectedRevision != current) throw new ExamRecordException("revision_conflict", 409, current);
        if (latest is { Same: true })
        {
            var receipt = new ExamRecordReceipt(requestKey, access.Operation, latest.Revision, latest.FormatVersion,
                ExamRecordValidation.Hash(latest.Body), requestDigest, false, ExamRecordValidation.ToOffset(now));
            await SaveReceiptAsync(access, operationId, scopeHash, baseVersion, requestDigest, length, now, receipt,
                staged, ct);
            return receipt;
        }
        var revision = checked(current + 1);
        var canonical = await db.Database.SqlQuery<string>($"""
            SELECT CAST({body} AS jsonb)::text AS "Value"
            """).SingleAsync(ct);
        var digest = ExamRecordValidation.Hash(canonical);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO paper_record_revision(student_id,exam_id,revision,format_version,request_key,request_digest,
                actor,created_at,body)
            VALUES({access.Student},{access.Exam},{revision},CAST({formatVersion} AS smallint),{requestKey},
                {requestDigest},{access.Actor},{ExamRecordValidation.Utc(now)},CAST({body} AS jsonb))
            """, ct);
        var committed = new ExamRecordReceipt(requestKey, access.Operation, revision, formatVersion, digest,
            requestDigest, true, ExamRecordValidation.ToOffset(now));
        await SaveReceiptAsync(access, operationId, scopeHash, baseVersion, requestDigest, length, now, committed,
            staged, ct);
        return committed;
    }

    private async Task SaveReceiptAsync(ExamRecordAccess access, Guid operationId, string scopeHash,
        string baseVersion, string digest, int length, DateTime now, ExamRecordReceipt receipt, bool staged,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(receipt, ExamRecordValidation.ReceiptJson);
        if (staged)
        {
            var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE exam_operation SET receipt={json}
                WHERE caller={access.Caller} AND request_id={operationId} AND student_id={access.Student}
                  AND exam_id={access.Exam} AND receipt IS NULL AND expires_at > clock_timestamp()
                """, ct);
            if (updated != 1) throw new ExamRecordException("session_expired", 410);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM exam_operation_part WHERE caller={access.Caller} AND request_id={operationId}
                """, ct);
            return;
        }
        var expires = ExamRecordValidation.Utc(now).AddMinutes(ExamRecordLimits.SessionMinutes);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO exam_operation(caller,request_id,student_id,exam_id,scope_hash,base_version,digest,length,
                expires_at,receipt)
            VALUES({access.Caller},{operationId},{access.Student},{access.Exam},{scopeHash},{baseVersion},{digest},
                {length},{expires},{json})
            """, ct);
    }

    private Task<bool> AuthorizedAsync(ExamRecordAccess access, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM student_exam
            WHERE student_id={access.Student} AND id={access.Exam} AND subject={access.Subject}
            """).AnyAsync(ct);

    private async Task LockExamAsync(ExamRecordAccess access, CancellationToken ct)
    {
        var locked = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM student_exam
            WHERE student_id={access.Student} AND id={access.Exam} AND subject={access.Subject} FOR UPDATE
            """).ToListAsync(ct);
        if (locked.Count != 1) throw new ExamRecordException("record_unavailable", 403);
    }

    private Task<DateTime> NowAsync(CancellationToken ct) =>
        db.Database.SqlQuery<DateTime>($"""
            SELECT clock_timestamp() AS "Value"
            """).SingleAsync(ct);

    private Task<OperationRow?> FindOperationAsync(ExamRecordAccess access, Guid operationId, CancellationToken ct) =>
        db.Database.SqlQuery<OperationRow>($"""
            SELECT student_id AS "Student", exam_id AS "Exam", scope_hash AS "Scope",
                   base_version AS "BaseVersion", length AS "Length", digest AS "Digest",
                   (expires_at <= clock_timestamp()) AS "Expired", receipt AS "Receipt",
                   expires_at AS "ExpiresAt"
            FROM exam_operation WHERE caller={access.Caller} AND request_id={operationId} FOR UPDATE
            """).SingleOrDefaultAsync(ct);

    private Task<int> LatestRevisionNumberAsync(ExamRecordAccess access, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT COALESCE(MAX(revision), 0)::int AS "Value" FROM paper_record_revision
            WHERE student_id={access.Student} AND exam_id={access.Exam}
            """).SingleAsync(ct);

    private static JsonDocument ParseBody(string body)
    {
        try
        {
            return JsonDocument.Parse(body, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = ExamRecordLimits.MaxDepth
            });
        }
        catch (JsonException) { throw new ExamRecordException("invalid_record"); }
    }

    private static ExamRecordReceipt DeserializeReceipt(string receipt)
    {
        try
        {
            return JsonSerializer.Deserialize<ExamRecordReceipt>(receipt, ExamRecordValidation.ReceiptJson)
                ?? throw new InvalidOperationException("Missing stored receipt.");
        }
        catch (JsonException) { throw new InvalidOperationException("Corrupt stored receipt."); }
    }
}
