using System.Text.Json;
using Emenda.Database;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Learning;

internal sealed class ExamTransport(MistakeDbContext db, IConfiguration config)
{
    internal const int PartSize = 24576;
    private sealed record Session(string Scope, string? Version, int Length, string Digest, bool Expired, string? Receipt);
    private sealed record Part(int Number, byte[] Content);

    private static bool HasIdentity(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().Any(HasIdentity),
        JsonValueKind.Object => value.EnumerateObject().Any(p => p.Name.ToLowerInvariant() is
            "actor" or "actorid" or "teacherid" or "reviewerid" or "accountid" or "student" or "studentid" or
            "learner" or "learnerid" or "grantid" or "caller" or "examid" or "subject" or "subjectid" or
            "operation" || HasIdentity(p.Value)),
        _ => false
    };

    internal static JsonElement Parse(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes, ExamDelegation.Strict);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || HasIdentity(root)) throw new ExtractionException("invalid_payload");
        return root.Clone();
    }

    private static string Text(JsonElement input, string key) =>
        input.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String &&
        item.GetString() is { Length: > 0 } text ? text : throw new ExtractionException("invalid_stage");

    private static int Number(JsonElement input, string key) =>
        input.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number &&
        item.TryGetInt32(out var n) ? n : throw new ExtractionException("invalid_stage");

    private static string Digest(JsonElement input) =>
        Text(input, "sha256") is { Length: 64 } digest && digest.All(char.IsAsciiHexDigitLower)
            ? digest : throw new ExtractionException("invalid_digest");

    private void Authorize(ExamDelegation call)
    {
        if (db.CallerScope != call.Caller || !ExamDispatcher.Enabled(config, call.Caller) || call.Exam == Guid.Empty)
            throw new ExtractionException("invalid_delegation", 403);
    }

    internal async Task<object> WriteAsync(ExamDelegation call, JsonElement input, int size,
        IExamHandler handler, CancellationToken ct)
    {
        Authorize(call);
        if (!handler.Authorized(call)) throw new ExtractionException("invalid_delegation", 403);
        var stage = input.TryGetProperty("stage", out _) ? Text(input, "stage") : null;
        var referenced = call.Operation == "submit_exam_mistakes" && input.TryGetProperty("recordReference", out _);
        if (referenced) ExamCandidateAssociation.Authorize(config, call);
        if (stage != null && input.EnumerateObject().Count() != (stage switch
            { "part" or "begin" => 4, "receipt" or "commit" => 2, _ => -1 }))
            throw new ExtractionException("invalid_stage");
        var digest = stage == null ? call.Digest : Digest(input);
        var length = stage == "begin" ? Number(input, "length") : size;
        if (length is < 1 or > 4194304) throw new ExtractionException("invalid_length", 413);
        var version = stage == "begin" ? Text(input, "baseVersion") : null;
        var scope = call.ScopeHash();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var exam = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM student_exam
            WHERE student_id={call.Student} AND id={call.Exam} AND subject={call.Subject} FOR UPDATE
            """).ToListAsync(ct);
        if (exam.Count != 1) throw new ExtractionException("exam_not_found", 404);
        var row = (await db.Database.SqlQuery<Session>($"""
            SELECT scope_hash AS "Scope", base_version AS "Version", length AS "Length", digest AS "Digest",
                expires_at <= clock_timestamp() AS "Expired", receipt AS "Receipt"
            FROM exam_operation WHERE caller={call.Caller} AND request_id={call.Request} FOR UPDATE
            """).ToListAsync(ct)).SingleOrDefault();
        if (row == null)
        {
            // Reject a new upload before returning any base-version information or allocating a slot.
            ExamPilot.RequireWrite(config, call.Student, call.Operation);
            if (stage is not (null or "begin")) throw new ExtractionException("operation_missing", 404);
            if (stage == "begin")
            {
                if (version!.Length > 256 || await handler.BaseVersionAsync(call, ct) != version)
                    throw new ExtractionException("base_version_changed", 409);
                var pending = await db.Database.SqlQuery<int>($"""
                    SELECT COUNT(*)::int AS "Value" FROM exam_operation WHERE student_id={call.Student}
                    AND exam_id={call.Exam} AND receipt IS NULL AND expires_at > clock_timestamp()
                    """).SingleAsync(ct);
                if (pending >= 8) throw new ExtractionException("upload_limit", 429);
            }
            if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO exam_operation(caller,request_id,student_id,exam_id,scope_hash,base_version,digest,length,expires_at)
                VALUES({call.Caller},{call.Request},{call.Student},{call.Exam},{scope},{version},{digest},{length},
                    clock_timestamp()+interval '30 minutes') ON CONFLICT DO NOTHING
                """, ct) != 1) throw new ExtractionException("request_conflict", 409);
        }
        else
        {
            if (row.Scope != scope || stage != "part" && row.Digest != digest ||
                stage == "begin" && (length != row.Length || row.Version != version) ||
                stage == null && (size != row.Length || row.Version != null))
                throw new ExtractionException("request_conflict", 409);
            if (row.Receipt != null)
            {
                Authorize(call);
                if (referenced) ExamCandidateAssociation.Authorize(config, call);
                if (!handler.Authorized(call)) throw new ExtractionException("invalid_delegation", 403);
                if (stage == "part") throw new ExtractionException("already_committed", 409);
                var receipt = JsonSerializer.Deserialize<JsonElement>(row.Receipt);
                // A staged receipt request proves only candidate authority. Reissue the exact
                // direct request so the gateway can recheck both capabilities before replay.
                if (stage != null && call.Operation == "submit_exam_mistakes" &&
                    receipt.GetProperty("data").TryGetProperty("recordAssociation", out _))
                    throw new ExtractionException("record_unavailable", 403);
                return receipt;
            }
            if (row.Expired) throw new ExtractionException("upload_expired", 410);
        }

        // Keep authorized receipt lookup available while new submissions and uploads are fenced.
        void CheckPilot()
        {
            if (stage != "receipt") ExamPilot.RequireWrite(config, call.Student, call.Operation);
            if (referenced) ExamCandidateAssociation.Authorize(config, call);
        }
        CheckPilot();
        object data;
        if (stage == "begin") data = new { state = "pending", partSize = PartSize, length, digest, version };
        else if (stage == "receipt") data = new { state = "pending", digest };
        else if (stage == "part") data = await PutPartAsync(call, row!, input, digest, ct);
        else
        {
            if (stage == "commit")
            {
                input = await AssembleAsync(db, call, row!, ct);
                if (call.Operation == "submit_exam_mistakes" && input.TryGetProperty("recordReference", out _))
                    throw new ExtractionException("record_unavailable", 403);
                if (await handler.BaseVersionAsync(call, ct) != row!.Version)
                    throw new ExtractionException("base_version_changed", 409);
            }
            Authorize(call);
            data = await handler.ExecuteAsync(call, input, ct);
            var result = JsonSerializer.Serialize(new { success = true, requestId = call.Request, digest, data },
                JsonSerializerOptions.Web);
            if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE exam_operation SET receipt={result} WHERE caller={call.Caller} AND request_id={call.Request}
                    AND receipt IS NULL AND expires_at > clock_timestamp()
                """, ct) != 1) throw new ExtractionException("upload_expired", 410);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM exam_operation_part WHERE caller={call.Caller} AND request_id={call.Request}
                """, ct);
            Authorize(call);
            if (!handler.Authorized(call)) throw new ExtractionException("invalid_delegation", 403);
            CheckPilot();
            await tx.CommitAsync(ct);
            return JsonSerializer.Deserialize<JsonElement>(result);
        }
        CheckPilot();
        await tx.CommitAsync(ct);
        return new { success = true, requestId = call.Request, data };
    }

    private async Task<object> PutPartAsync(ExamDelegation call, Session row, JsonElement input, string digest,
        CancellationToken ct)
    {
        var n = Number(input, "part");
        if (n < 0 || n > (row.Length - 1) / PartSize) throw new ExtractionException("invalid_part");
        var bytes = DecodePart(Text(input, "data"));
        if (bytes.Length != Math.Min(PartSize, row.Length - n * PartSize) || ExamDelegation.Hash(bytes) != digest)
            throw new ExtractionException("invalid_part");
        if (await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO exam_operation_part(caller,request_id,part_no,content)
            VALUES({call.Caller},{call.Request},{n},{bytes}) ON CONFLICT(caller,request_id,part_no)
            DO UPDATE SET content=excluded.content WHERE exam_operation_part.content=excluded.content
            """, ct) != 1) throw new ExtractionException("part_conflict", 409);
        return new { state = "pending", part = n, digest };
    }

    internal static byte[] DecodePart(string data)
    {
        try
        {
            var base64 = data.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException) { throw new ExtractionException("invalid_part"); }
    }

    // Preview may inspect a complete upload without committing, extending or consuming it.
    internal static async Task<JsonElement> PendingAsync(MistakeDbContext db, ExamDelegation upload,
        string version, string digest, CancellationToken ct)
    {
        var session = await db.Database.SqlQuery<Session>($"""
            SELECT scope_hash AS "Scope", base_version AS "Version", length AS "Length", digest AS "Digest",
                expires_at <= clock_timestamp() AS "Expired", receipt AS "Receipt"
            FROM exam_operation WHERE caller={upload.Caller} AND request_id={upload.Request} AND receipt IS NULL
                AND scope_hash={upload.ScopeHash()} AND digest={digest} AND student_id={upload.Student}
                AND exam_id={upload.Exam}
            """).SingleOrDefaultAsync(ct) ?? throw new ExtractionException("operation_missing", 404);
        if (session.Expired) throw new ExtractionException("upload_expired", 410);
        if (session.Version != version) throw new ExtractionException("base_version_changed", 409);
        return await AssembleAsync(db, upload, session, ct);
    }

    private static async Task<JsonElement> AssembleAsync(MistakeDbContext db, ExamDelegation call, Session row, CancellationToken ct)
    {
        var parts = await db.Database.SqlQuery<Part>($"""
            SELECT part_no AS "Number", content AS "Content" FROM exam_operation_part
            WHERE caller={call.Caller} AND request_id={call.Request} ORDER BY part_no
            """).ToListAsync(ct);
        if (parts.Count != (row.Length + PartSize - 1) / PartSize || parts.Where((p, i) => p.Number != i).Any())
            throw new ExtractionException("parts_missing", 409);
        var bytes = parts.SelectMany(p => p.Content).ToArray();
        if (bytes.Length != row.Length || ExamDelegation.Hash(bytes) != row.Digest)
            throw new ExtractionException("digest_mismatch", 409);
        var root = Parse(bytes);
        if (root.TryGetProperty("stage", out _)) throw new ExtractionException("invalid_payload");
        return root;
    }

    internal static Task<int> CleanupAsync(MistakeDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("""
            DELETE FROM exam_operation WHERE receipt IS NULL AND expires_at <= clock_timestamp()
            """, ct);
}

internal sealed class ExamUploadCleanup(IServiceScopeFactory services,
    ILogger<ExamUploadCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                await ExamTransport.CleanupAsync(scope.ServiceProvider.GetRequiredService<MistakeDbContext>(), stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Exam upload cleanup failed. Retrying on the next interval.");
            }
        }
    }
}
