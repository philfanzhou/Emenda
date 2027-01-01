using System.Text.Json;
using Emenda.Database;
using Emenda.Host.Learning;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ExamOperationPostgresTests
{
    private sealed class Counter(MistakeDbContext db) : IExamHandler
    {
        public IReadOnlyCollection<string> Operations => ["save_exam_score"];
        public string Version { get; set; } = "1";
        public Task<string?> BaseVersionAsync(ExamDelegation call, CancellationToken ct) => Task.FromResult<string?>(Version);
        public async Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE student_exam SET score=score+1 WHERE id={call.Exam}", ct);
            if (payload.TryGetProperty("fail", out _)) throw new ExtractionException("failed");
            return new { applied = true };
        }
    }

    [Fact]
    public async Task OnlyCompleteAuthorizedSubmissionsChangeScoresAndReplayAfterLostResponses()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        db.CallerScope = "portal";
        var config = new ConfigurationManager();
        config["Emenda:Mcp:ExamOperations"] = "true";
        config["Emenda:Mcp:ExamCaller"] = "portal";
        var transport = new ExamTransport(db, config);
        var handler = new Counter(db);
        var exam = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,score,admission_hash)
            VALUES('learner',{exam},ARRAY[{Guid.NewGuid()}],2,80,'saved')
            """);
        var call = new ExamDelegation("portal", "learner", Guid.NewGuid(), Guid.NewGuid(), exam, 2,
            "save_exam_score", Guid.NewGuid(), Guid.NewGuid(), "");
        async Task<string> Send(object payload, ExamDelegation? identity = null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            var current = (identity ?? call) with { Invocation = Guid.NewGuid(), Digest = ExamDelegation.Hash(bytes) };
            return JsonSerializer.Serialize(await transport.WriteAsync(current, ExamTransport.Parse(bytes), bytes.Length,
                handler, CancellationToken.None));
        }
        async Task Reject(string code, object payload, ExamDelegation? identity = null) =>
            Assert.Equal(code, (await Assert.ThrowsAsync<ExtractionException>(() => Send(payload, identity))).Code);
        Task<int> Score() => db.Database.SqlQuery<int>($"SELECT score::int AS \"Value\" FROM student_exam WHERE id={exam}").SingleAsync();
        var body = JsonSerializer.SerializeToUtf8Bytes(new { text = new string('a', 50000) });
        var hash = ExamDelegation.Hash(body);
        var begin = new { stage = "begin", length = body.Length, baseVersion = "1", sha256 = hash };
        var commit = new { stage = "commit", sha256 = hash };
        var parts = body.Chunk(ExamTransport.PartSize).Select((chunk, part) =>
            new { stage = "part", part, data = Convert.ToBase64String(chunk), sha256 = ExamDelegation.Hash(chunk) }).ToArray();
        await Reject("invalid_length", begin with { length = 4194305 });
        await Reject("base_version_changed", begin with { baseVersion = "2" });
        Assert.Equal(await Send(begin), await Send(begin));
        await Reject("request_conflict", begin with { length = body.Length - 1 });
        await Send(parts[2]);
        await Reject("invalid_part", parts[0] with { sha256 = hash });
        Assert.Equal(await Send(parts[1]), await Send(parts[1]));
        await Reject("part_conflict", parts[1] with { data = Convert.ToBase64String(new byte[ExamTransport.PartSize]),
            sha256 = ExamDelegation.Hash(new byte[ExamTransport.PartSize]) });
        await Reject("parts_missing", commit);
        await Send(parts[0]);
        handler.Version = "2";
        await Reject("base_version_changed", commit);
        handler.Version = "1";
        config["Emenda:Mcp:ExamOperations"] = "false";
        await Reject("invalid_delegation", commit);
        config["Emenda:Mcp:ExamOperations"] = "true";
        await Reject("exam_not_found", commit, call with { Subject = 3 });
        await Reject("request_conflict", commit, call with { Grant = Guid.NewGuid() });
        Assert.Equal(80, await Score());

        var accepted = call;
        var receipt = await Send(commit);
        Assert.Equal(receipt, await Send(commit));
        Assert.Equal(receipt, await Send(commit with { stage = "receipt" }));
        await Reject("request_conflict", commit, call with { Actor = Guid.NewGuid() });
        call = call with { Request = Guid.NewGuid() };
        await Reject("failed", new { fail = true });
        Assert.Equal(81, await Score());
        Assert.Equal(await Send(new { }), await Send(new { }));
        await Reject("request_conflict", new { changed = true });
        Assert.Equal(82, await Score());

        call = call with { Request = Guid.NewGuid() };
        var wrong = new string('0', 64);
        await Send(begin with { sha256 = wrong });
        foreach (var part in parts) await Send(part);
        await Reject("digest_mismatch", commit with { sha256 = wrong });
        await db.Database.ExecuteSqlRawAsync("UPDATE exam_operation SET expires_at=now()-interval '1 minute'");
        await Reject("upload_expired", parts[0]);
        Assert.Equal(1, await ExamTransport.CleanupAsync(db, CancellationToken.None));
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM exam_operation_part").SingleAsync());
        Assert.Equal(2, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM exam_operation").SingleAsync());

        config["Emenda:ExamPilot:Prepare"] = "false";
        call = call with { Request = Guid.NewGuid() };
        await Reject("exam_pilot_denied", begin with { baseVersion = "stale" });
        Assert.Equal(receipt, await Send(commit with { stage = "receipt" }, accepted));
        Assert.Equal(82, await Score());
    }
}
