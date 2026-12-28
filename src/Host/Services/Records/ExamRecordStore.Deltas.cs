using System.Text.Json.Nodes;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Records;

internal sealed partial class ExamRecordStore
{
    internal sealed record DeltaState(string BaseVersion, string Digest, JsonObject? Completed, byte[]? Delta);

    internal async Task DiscardStagingAsync(ExamRecordAccess access, Guid key, CancellationToken ct)
    {
        var id = ExamRecordValidation.OperationId(access, key);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await FindOperationAsync(access, id, ct);
        if (row is { Receipt: null, BaseVersion: not null } && row.Scope ==
            ExamRecordValidation.ScopeHash(access, key, row.BaseVersion, row.Digest))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM exam_operation WHERE caller={access.Caller} AND request_id={id}
                    AND receipt IS NULL AND scope_hash={row.Scope}
                """, ct);
        }
        await tx.CommitAsync(ct);
    }

    // The caller owns one transaction from material capture through final receipt enrichment.
    internal async Task<DeltaState?> OpenDeltaAsync(ExamRecordAccess access, Guid key, bool assemble,
        bool lookup, string? digest, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Transaction required.");
        ExamRecordValidation.ValidateAccess(access);
        await LockExamAsync(access, ct);
        var id = ExamRecordValidation.OperationId(access, key);
        var row = await FindOperationAsync(access, id, ct);
        if (row == null) return null;
        if (row.Student != access.Student || row.Exam != access.Exam || row.BaseVersion == null ||
            row.Scope != ExamRecordValidation.ScopeHash(access, key, row.BaseVersion, row.Digest))
            throw new ExamRecordException(lookup ? "receipt_not_found" : "request_conflict", 409);
        if (digest != null && digest != row.Digest)
            throw new ExamRecordException(lookup ? "receipt_not_found" :
                assemble && row.Receipt == null ? "digest_mismatch" : "request_conflict", 409);
        if (row.Receipt != null)
            return new(row.BaseVersion, row.Digest, JsonNode.Parse(row.Receipt)!.AsObject(), null);
        if (row.Expired) throw new ExamRecordException("session_expired", 410);
        return new(row.BaseVersion, row.Digest, null, assemble ? await AssembleAsync(access, id, row, ct) : null);
    }

    internal async Task<ExamRecordReceipt> PersistDeltaAsync(ExamRecordAccess access, ExamRecordWrite write,
        DeltaState? state, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Transaction required.");
        if (state == null) return await SaveAsync(access, write, ct);
        ExamRecordValidation.ValidateWrite(write);
        var id = ExamRecordValidation.OperationId(access, write.RequestKey);
        if (state.Delta == null || await RequestKeyCommittedAsync(access, write.RequestKey, id, ct))
            throw new ExamRecordException("request_conflict", 409);
        return await PersistAsync(access, write.RequestKey, id, write.ExpectedRevision, write.FormatVersion,
            write.Body, state.Digest, ExamRecordValidation.ScopeHash(access, write.RequestKey, state.BaseVersion,
                state.Digest), state.BaseVersion, state.Delta.Length, await NowAsync(ct), true, ct);
    }

    internal async Task SaveDetailsAsync(ExamRecordAccess access, Guid key, JsonObject details, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Transaction required.");
        var id = ExamRecordValidation.OperationId(access, key);
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE exam_operation SET receipt={details.ToJsonString()}
            WHERE caller={access.Caller} AND request_id={id} AND student_id={access.Student}
                AND exam_id={access.Exam} AND receipt IS NOT NULL
            """, ct);
        if (affected != 1) throw new ExamRecordException("request_conflict", 409);
    }
}
