using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace Emenda.Service.Tests;

public sealed class ExamRecordCommitPostgresTests
{
    [Fact]
    public async Task DispatchBindsAllOperationsAndReportsNoStateWhenDisabled()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, config, baseline, delta) = await ExamRecordPreflightPostgresTests.PrepareAsync(db);
        var dispatcher = new ExamDispatcher(db, config, [handler]);
        config["Emenda:Mcp:ExamRecordWrites"] = "true";
        var tools = new List<Tool>();
        dispatcher.Describe("portal", tools, new JsonObject { ["operations"] = new JsonArray() });
        Assert.Equal(3, tools.Count);
        async Task<JsonObject> Invoke(string operation, object input)
        {
            var payload = JsonSerializer.Serialize(input);
            var request = call with { Operation = operation, Digest = ExamDelegation.Hash(Encoding.UTF8.GetBytes(payload)) };
            var response = await dispatcher.InvokeAsync(request, new CallToolRequestParams
            {
                Name = operation,
                Arguments = new Dictionary<string, JsonElement>
                {
                    ["requestId"] = JsonSerializer.SerializeToElement(request.Request),
                    ["examId"] = JsonSerializer.SerializeToElement(request.Exam),
                    ["payload"] = JsonSerializer.SerializeToElement(payload)
                }
            }, default);
            var data = JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text)!.AsObject();
            Assert.Equal(ExamRecordWire.Contract, data["contractId"]!.ToString());
            return data;
        }
        Assert.Equal("empty", (await Invoke("get_exam_record", new { }))["recordState"]!.ToString());
        var malformed = await Invoke("get_exam_record", new { studentId = "forged" });
        Assert.Equal("invalid_request", malformed["error"]!["code"]!.ToString());
        var revision = 0;
        var preview = await Invoke("validate_exam_record", new { expectedRevision = revision, formatVersion = 1,
            baselineDigest = baseline.Digest, delta });
        var saved = await Invoke("save_exam_record", new { expectedRevision = revision, formatVersion = 1,
            requestKey = Guid.NewGuid(), baselineDigest = baseline.Digest, delta });
        Assert.Equal("committed", saved["outcome"]!.ToString());
        Assert.Equal(preview["findings"]!.AsArray().Select(f => f!["ruleId"]!.ToString()).ToArray(),
            saved["findings"]!.AsArray().Select(f => f!["ruleId"]!.ToString()).ToArray());
        Assert.Equal(1, (await Invoke("get_exam_record", new { }))["revision"]!.GetValue<int>());
        config["Emenda:Mcp:ExamRecords"] = "false";
        var denied = await Invoke("get_exam_record", new { });
        Assert.Equal("record_unavailable", denied["error"]!["code"]!.ToString());
        Assert.False(denied.ContainsKey("versions"));
    }

    private static async Task<JsonObject> SendAsync(ExamRecordHandler handler, ExamDelegation call, object args)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(args);
        var request = call with
        {
            Operation = "save_exam_record", Digest = ExamRecordValidation.Hash(bytes), Invocation = Guid.NewGuid()
        };
        return (JsonObject)await handler.ExecuteAsync(request, ExamTransport.Parse(bytes), default);
    }

    [Fact]
    public async Task WorkPlanMarkExamplePreviewsAndPersistsOneAwardAfterPositionCapture()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, config, baseline, delta) = await ExamRecordPreflightPostgresTests.PrepareAsync(db);
        config["Emenda:Mcp:ExamRecordWrites"] = "true";
        async Task<JsonObject> Read(object input) => (JsonObject)await handler.ExecuteAsync(
            call with { Operation = "get_exam_record" }, JsonSerializer.SerializeToElement(input), default);
        var empty = await Read(new { });
        var saved = await SendAsync(handler, call, new { requestKey = Guid.NewGuid(), expectedRevision = 0,
            formatVersion = 1, baselineDigest = baseline.Digest, delta });
        Assert.Equal("committed", saved["outcome"]!.ToString());
        var current = await Read(new { });
        Assert.True(JsonNode.DeepEquals(empty["workPlan"], current["workPlan"]));
        var plan = current["workPlan"]!["steps"]![1]!["purpose"]!.ToString();
        var fragment = JsonNode.Parse(plan[plan.IndexOf('{')..])!.AsObject();
        var question = delta["questions"]![0]!;
        question["scoreGroups"] = fragment["scoreGroups"]!.DeepClone();
        question["responsePositions"]![0]!["originalMarking"] =
            fragment["responsePositions"]![0]!["originalMarking"]!.DeepClone();
        var preview = (JsonObject)await handler.ExecuteAsync(call, JsonSerializer.SerializeToElement(new
        {
            expectedRevision = 1, formatVersion = 1, baselineDigest = baseline.Digest, delta
        }), default);
        Assert.True(preview.ContainsKey("coverage"), preview.ToJsonString());
        Assert.DoesNotContain("score_mismatch", preview.ToJsonString());
        var result = await SendAsync(handler, call with { Request = Guid.NewGuid() },
            new { requestKey = Guid.NewGuid(), expectedRevision = 1, formatVersion = 1, baselineDigest = baseline.Digest, delta });
        Assert.True(result["outcome"]!.ToString() == "committed", result.ToJsonString());
        var slice = (await Read(new { view = "questions", revision = 2 }))["slice"]!;
        var stored = Assert.Single(slice.AsArray())!;
        Assert.Single(stored["responsePositions"]![0]!["originalMarking"]!.AsArray());
        Assert.Single(stored["scoreGroups"]!.AsArray());
        var score = ExamRecordValidator.Reconcile(new JsonObject { ["questions"] = slice.DeepClone() });
        Assert.Equal(0m, score.Overall.Earned);
        Assert.Equal(1m, score.Overall.Maximum);
    }

    [Fact]
    public async Task DirectCommitRechecksRulesAndReplaysOnlyWithinGrant()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, config, baseline, delta) = await ExamRecordPreflightPostgresTests.PrepareAsync(db);
        var key = Guid.NewGuid();
        object Request(int revision, Guid id) => new { requestKey = id, formatVersion = 1, expectedRevision = revision,
            baselineDigest = baseline.Digest, delta };
        Task<JsonObject> Send(object input) => SendAsync(handler, call, input);
        var input = Request(0, key);
        Assert.Equal("record_unavailable", (await Assert.ThrowsAsync<ExamRecordException>(() => Send(input))).Code);
        config["Emenda:Mcp:ExamRecordWrites"] = "true";
        delta["recordedBy"] = "fake";
        var rejection = await Send(input);
        Assert.Equal("rejected", rejection["outcome"]!.ToString());
        Assert.False(rejection.ContainsKey("receipt"));
        delta.Remove("recordedBy");
        var saved = await Send(input);
        Assert.True(saved["receipt"]?["changed"]?.GetValue<bool>() == true, saved.ToJsonString());
        Assert.DoesNotContain("private-answer", saved.ToJsonString());
        Assert.True(JsonNode.DeepEquals(saved, await Send(input)));
        var lookup = new { stage = "receipt", requestKey = key };
        Assert.True(JsonNode.DeepEquals(saved["receipt"], (await Send(lookup))["receipt"]));
        Assert.Equal("receipt_not_found", (await Assert.ThrowsAsync<ExamRecordException>(() =>
            SendAsync(handler, call with { Grant = Guid.NewGuid() }, lookup))).Code);
        Assert.Equal("request_conflict", (await Assert.ThrowsAsync<ExamRecordException>(() =>
            Send(Request(1, key)))).Code);
        Assert.Equal("revision_conflict", (await Assert.ThrowsAsync<ExamRecordException>(() =>
            Send(Request(0, Guid.NewGuid())))).Code);
        var unchanged = await SendAsync(handler, call with { Request = Guid.NewGuid() }, Request(1, Guid.NewGuid()));
        Assert.False(unchanged["receipt"]!["changed"]!.GetValue<bool>());
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM paper_record_revision""").SingleAsync());
        config["Emenda:Mcp:ExamRecordWrites"] = "false";
        Assert.Equal("committed", (await Send(lookup))["state"]!.ToString());
    }

    [Fact]
    public async Task StagingIsAtomicResumableAndRejectsMaterialDrift()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (handler, call, config, baseline, delta) = await ExamRecordPreflightPostgresTests.PrepareAsync(db);
        config["Emenda:Mcp:ExamRecordWrites"] = "true";
        var key = Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes(delta.ToJsonString() + new string(' ', 26000));
        var sha = ExamRecordValidation.Hash(bytes);
        object Begin(int revision) => new { stage = "begin", expectedRevision = revision, formatVersion = 1,
            requestKey = key, baselineDigest = baseline.Digest, length = bytes.Length, sha256 = sha };
        Task<JsonObject> Send(object data) => SendAsync(handler, call, data);
        var chunks = bytes.Chunk(ExamRecordLimits.PartSize).ToArray();
        object Part(int i) => new { stage = "part", requestKey = key, part = i,
            data = Convert.ToBase64String(chunks[i]).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            sha256 = ExamRecordValidation.Hash(chunks[i]) };
        object End(string stage) => new { stage, requestKey = key, sha256 = sha };
        var session = await Send(Begin(0));
        Assert.Equal("session", session["stage"]!.ToString());
        await Send(Part(1));
        await Send(Part(1));
        Assert.Equal("parts_missing", (await Assert.ThrowsAsync<ExamRecordException>(() => Send(End("commit")))).Code);
        Assert.Equal("pending", (await Send(End("receipt")))["state"]!.ToString());
        await Send(Part(0));
        config["Emenda:Mcp:ExamRecordWrites"] = "false";
        Assert.Equal("record_unavailable", (await Assert.ThrowsAsync<ExamRecordException>(() => Send(End("commit")))).Code);
        config["Emenda:Mcp:ExamRecordWrites"] = "true";
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM paper_record_revision""").SingleAsync());
        Assert.Equal("receipt_not_found", (await Assert.ThrowsAsync<ExamRecordException>(() => Send(End("receipt")))).Code);
        key = Guid.NewGuid();
        call = call with { Request = Guid.NewGuid() };
        await Send(Begin(0));
        await Send(Part(1));
        await Send(Part(0));
        var committed = await Send(End("commit"));
        Assert.Equal("committed", committed["outcome"]!.ToString());
        Assert.True(JsonNode.DeepEquals(committed, await Send(End("commit"))));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM exam_operation_part""").SingleAsync());
        key = Guid.NewGuid();
        call = call with { Request = Guid.NewGuid() };
        await Send(Begin(1));
        await Send(Part(0));
        await Send(Part(1));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE student_exam SET score_token={Guid.NewGuid()} WHERE id={call.Exam}");
        var rejected = await Send(End("commit"));
        Assert.Equal("rejected", rejected["outcome"]!.ToString());
        Assert.Contains("stale_evidence", rejected.ToJsonString());
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM paper_record_revision""").SingleAsync());
    }
}
