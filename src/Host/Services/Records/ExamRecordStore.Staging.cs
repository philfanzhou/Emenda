using System.Text;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordStore
{
    private sealed record PartRow(int Number, byte[] Content);

    private Task<bool> RequestKeyCommittedAsync(ExamRecordAccess access, Guid requestKey, Guid operationId,
        CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"""
            SELECT (
                EXISTS (SELECT 1 FROM paper_record_revision
                        WHERE student_id={access.Student} AND exam_id={access.Exam}
                          AND request_key={requestKey})
                OR EXISTS (SELECT 1 FROM exam_operation
                           WHERE student_id={access.Student} AND exam_id={access.Exam}
                             AND request_id={operationId} AND receipt IS NOT NULL)
            ) AS "Value"
            """).SingleAsync(ct);

    internal async Task<ExamRecordStagingSession> BeginAsync(ExamRecordAccess access, ExamRecordStagingBegin begin,
        CancellationToken ct = default, string? binding = null)
    {
        ExamRecordValidation.ValidateAccess(access);
        ExamRecordValidation.ValidateBegin(begin);
        var baseVersion = ExamRecordValidation.EncodeBaseVersion(begin.ExpectedRevision, begin.FormatVersion);
        if (binding != null) baseVersion += ":" + binding;
        var operationId = ExamRecordValidation.OperationId(access, begin.RequestKey);
        var scopeHash = ExamRecordValidation.ScopeHash(access, begin.RequestKey, baseVersion, begin.RequestDigest);
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockExamAsync(access, ct);
        var now = await NowAsync(ct);
        var existing = await FindOperationAsync(access, operationId, ct);
        if (existing is not null)
        {
            if (existing.Student != access.Student || existing.Exam != access.Exam ||
                existing.Scope != scopeHash || existing.BaseVersion != baseVersion ||
                existing.Digest != begin.RequestDigest || existing.Length != begin.Length)
                throw new ExamRecordException("request_conflict", 409);
            if (existing.Receipt is not null)
            {
                var original = DeserializeReceipt(existing.Receipt);
                if (transaction is not null) await transaction.CommitAsync(ct);
                return new ExamRecordStagingSession("committed", begin.RequestKey,
                    ExamRecordValidation.ToOffset(existing.ExpiresAt), ExamRecordLimits.MaxBodyBytes,
                    ExamRecordLimits.PartSize, original);
            }
            if (existing.Expired) throw new ExamRecordException("session_expired", 410);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return new ExamRecordStagingSession("pending", begin.RequestKey,
                ExamRecordValidation.ToOffset(existing.ExpiresAt), ExamRecordLimits.MaxBodyBytes,
                ExamRecordLimits.PartSize);
        }
        if (await RequestKeyCommittedAsync(access, begin.RequestKey, operationId, ct))
            throw new ExamRecordException("request_conflict", 409);
        var latest = await LatestRevisionNumberAsync(access, ct);
        if (begin.ExpectedRevision != latest) throw new ExamRecordException("revision_conflict", 409, latest);
        var pending = await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*)::int AS "Value" FROM exam_operation
            WHERE student_id={access.Student} AND exam_id={access.Exam}
              AND receipt IS NULL AND expires_at > clock_timestamp()
            """).SingleAsync(ct);
        if (pending >= ExamRecordLimits.MaxActiveSessions)
            throw new ExamRecordException("session_limit_reached", 429);
        var expiresAt = ExamRecordValidation.Utc(now).AddMinutes(ExamRecordLimits.SessionMinutes);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO exam_operation(caller,request_id,student_id,exam_id,scope_hash,base_version,digest,length,
                expires_at,receipt)
            VALUES({access.Caller},{operationId},{access.Student},{access.Exam},{scopeHash},{baseVersion},
                {begin.RequestDigest},{begin.Length},{expiresAt},NULL)
            """, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new ExamRecordStagingSession("pending", begin.RequestKey, ExamRecordValidation.ToOffset(expiresAt),
            ExamRecordLimits.MaxBodyBytes, ExamRecordLimits.PartSize);
    }

    internal async Task<ExamRecordPartReceived> PutPartAsync(ExamRecordAccess access, ExamRecordPart part,
        CancellationToken ct = default)
    {
        ExamRecordValidation.ValidateAccess(access);
        ExamRecordValidation.ValidatePart(part);
        var bytes = ExamRecordValidation.DecodePart(part.Data);
        var operationId = ExamRecordValidation.OperationId(access, part.RequestKey);
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockExamAsync(access, ct);
        var row = await FindOperationAsync(access, operationId, ct)
            ?? throw new ExamRecordException("operation_missing", 404);
        if (row.Student != access.Student || row.Exam != access.Exam ||
            row.Scope != ExamRecordValidation.ScopeHash(access, part.RequestKey, row.BaseVersion ?? "", row.Digest))
            throw new ExamRecordException("request_conflict", 409);
        if (row.Receipt is not null) throw new ExamRecordException("already_committed", 409);
        if (row.Expired) throw new ExamRecordException("session_expired", 410);
        if (part.Part > (row.Length - 1) / ExamRecordLimits.PartSize)
            throw new ExamRecordException("invalid_part");
        var expected = Math.Min(ExamRecordLimits.PartSize, row.Length - part.Part * ExamRecordLimits.PartSize);
        if (bytes.Length != expected ||
            !string.Equals(ExamRecordValidation.Hash(bytes), part.PartDigest, StringComparison.Ordinal))
            throw new ExamRecordException("invalid_part");
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO exam_operation_part(caller,request_id,part_no,content)
            VALUES({access.Caller},{operationId},{part.Part},{bytes})
            ON CONFLICT(caller,request_id,part_no) DO UPDATE SET content=excluded.content
            WHERE exam_operation_part.content=excluded.content
            """, ct);
        if (affected != 1) throw new ExamRecordException("part_conflict", 409);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new ExamRecordPartReceived(part.RequestKey, part.Part, true);
    }

    internal async Task<ExamRecordReceipt> CommitAsync(ExamRecordAccess access, Guid requestKey, string requestDigest,
        CancellationToken ct = default)
    {
        ExamRecordValidation.ValidateAccess(access);
        if (requestKey == Guid.Empty) throw new ExamRecordException("invalid_request");
        ExamRecordValidation.ValidateRequestDigest(requestDigest);
        var operationId = ExamRecordValidation.OperationId(access, requestKey);
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        await LockExamAsync(access, ct);
        var now = await NowAsync(ct);
        var row = await FindOperationAsync(access, operationId, ct)
            ?? throw new ExamRecordException("operation_missing", 404);
        if (row.Student != access.Student || row.Exam != access.Exam ||
            row.Scope != ExamRecordValidation.ScopeHash(access, requestKey, row.BaseVersion ?? "", row.Digest))
            throw new ExamRecordException("request_conflict", 409);
        if (row.Receipt is not null)
        {
            if (!string.Equals(row.Digest, requestDigest, StringComparison.Ordinal))
                throw new ExamRecordException("request_conflict", 409);
            var original = DeserializeReceipt(row.Receipt);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return original;
        }
        if (await RequestKeyCommittedAsync(access, requestKey, operationId, ct))
            throw new ExamRecordException("request_conflict", 409);
        if (row.Expired) throw new ExamRecordException("session_expired", 410);
        if (!string.Equals(row.Digest, requestDigest, StringComparison.Ordinal))
            throw new ExamRecordException("digest_mismatch", 409);
        var (expectedRevision, formatVersion) = ExamRecordValidation.DecodeBaseVersion(row.BaseVersion);
        var bytes = await AssembleAsync(access, operationId, row, ct);
        string body;
        try { body = ExamRecordValidation.Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new ExamRecordException("invalid_record"); }
        ExamRecordValidation.ValidateBody(body, formatVersion);
        var receipt = await PersistAsync(access, requestKey, operationId, expectedRevision, formatVersion, body,
            row.Digest, row.Scope, row.BaseVersion!, row.Length, now, true, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return receipt;
    }

    private async Task<byte[]> AssembleAsync(ExamRecordAccess access, Guid operationId, OperationRow row, CancellationToken ct)
    {
        var parts = await db.Database.SqlQuery<PartRow>($"""
            SELECT part_no AS "Number", content AS "Content" FROM exam_operation_part
            WHERE caller={access.Caller} AND request_id={operationId} ORDER BY part_no
            """).ToListAsync(ct);
        if (parts.Count != (row.Length + ExamRecordLimits.PartSize - 1) / ExamRecordLimits.PartSize ||
            parts.Where((part, index) => part.Number != index).Any())
            throw new ExamRecordException("parts_missing", 409);
        var bytes = new byte[row.Length];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part.Content, 0, bytes, offset, part.Content.Length);
            offset += part.Content.Length;
        }
        if (offset != row.Length ||
            !string.Equals(ExamRecordValidation.Hash(bytes), row.Digest, StringComparison.Ordinal))
            throw new ExamRecordException("digest_mismatch", 409);
        return bytes;
    }
}
