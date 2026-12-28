using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database.Repositories;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Records;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed partial class ExamCandidatesPostgresTests
{
    private const string Submit = "submit_exam_mistakes";

    internal static async Task<string> Capture(PostgresTestDatabase database, ExamMcpFixture f, string answer = "4")
    {
        f.Config["Emenda:Mcp:ExamRecords"] = f.Config["Emenda:Mcp:ExamRecordWrites"] = "true";
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var baseline = await ExamRecordBaseline.ReadAsync(db, f.Call, default);
        var page = baseline.Pages[1];
        static object Read(string value) => new { origin = "transcription", value, evidence = new[] { "page" } };
        object Part(string reference, string value) => new
        {
            @ref = reference, printedPath = Read(reference),
            responsePositions = new[] { new
            {
                @ref = "pos-" + reference, printedLabel = Read(reference),
                response = new { state = Read("answered"), finalAnswer = Read(value) }
            } }
        };
        var change = JsonSerializer.SerializeToNode(new
        {
            evidence = new[] { new { id = "page", page.PageId, page.SourceVersion, sourceDigest = page.Digest,
                locator = new { kind = "page" } } },
            questions = new[] { new { @ref = "q", paperSection = Read("A"), printedNumber = Read("1"),
                subparts = new[] { Part("a", answer), Part("b", "correct") } } }
        }, JsonSerializerOptions.Web)!.AsObject();
        var result = (await f.InvokeAsync("save_exam_record", new { requestKey = Guid.NewGuid(),
            expectedRevision = 0, formatVersion = 1, baselineDigest = baseline.Digest, delta = change })).Body;
        Assert.True(result.TryGetProperty("outcome", out var outcome) && outcome.ValueEquals("committed"), result.GetRawText());
        var saved = await new ExamRecordStore(db).ReadAsync(ExamRecordWire.Access(f.Call), null);
        return Selected(JsonNode.Parse(saved!.Body)!)["stableId"]!.GetValue<string>();
    }

    private static JsonObject Selected(JsonNode document) =>
        document["questions"]![0]!["subparts"]!.AsArray()
            .Single(part => part!["printedPath"]!["value"]!.GetValue<string>() == "a")!["responsePositions"]![0]!.AsObject();

    private static async Task<string> Fingerprint(ExamMcpFixture f) =>
        (await f.Data("get_exam", new { })).GetProperty("fingerprint").GetString()!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EitherOrderLinksOneSelectedPositionWithoutChangingItsSiblingsOrReview(bool candidateFirst)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database, configured: false);
        await f.SeedAsync();
        var candidate = ExamCandidatesTests.Candidate(f.Pages);
        var questions = new[] { candidate };
        if (candidateFirst)
        {
            var legacy = await f.Data(Submit, new { expectedVersion = 0, fingerprint = await Fingerprint(f), questions });
            Assert.Equal(1, legacy.GetProperty("pending").GetInt32());
            Assert.False(legacy.TryGetProperty("recordAssociation", out _));
        }
        var stableId = await Capture(database, f);
        var input = new { expectedVersion = candidateFirst ? 1 : 0, fingerprint = await Fingerprint(f), questions,
            recordReference = new { stableId, revision = 1 } };
        var request = Guid.NewGuid();
        // Simulate an interruption after both writes and before the enclosing receipt commits.
        await using (var interrupted = database.CreateContext())
        {
            interrupted.CallerScope = f.Call.Caller;
            await using var tx = await interrupted.Database.BeginTransactionAsync();
            await new ExamCandidatesHandler(interrupted, f.Service()).ExecuteAsync(
                f.Call with { Operation = Submit, Request = request, Digest = Payload.HashJson(input) },
                JsonSerializer.SerializeToElement(input, JsonSerializerOptions.Web), default);
            Assert.Equal(2, (await new ExamRecordStore(interrupted).ReadAsync(ExamRecordWire.Access(f.Call), null))!.Revision);
            await tx.RollbackAsync();
        }
        var receipt = await f.Data(Submit, input, request);
        Assert.Equal("linked", receipt.GetProperty("recordAssociation").GetProperty("state").GetString());
        Assert.Single(receipt.GetProperty("recordAssociation").EnumerateObject());
        Assert.Equal(candidateFirst ? 0 : 1, receipt.GetProperty("submitted").GetInt32());
        Assert.True(JsonElement.DeepEquals(receipt, await f.Data(Submit, input, request)));
        if (candidateFirst)
        {
            Assert.Equal(input.fingerprint, await Fingerprint(f));
            var archive = await f.Data("get_exam", new { });
            Assert.DoesNotContain(stableId, archive.GetRawText());
            Assert.DoesNotContain("externalLinks", archive.GetRawText());
            var repeated = await f.Data(Submit, new { expectedVersion = 1, fingerprint = await Fingerprint(f), questions,
                recordReference = new { stableId, revision = 2 } });
            Assert.Equal("linked", repeated.GetProperty("recordAssociation").GetProperty("state").GetString());
            Assert.Equal(0, repeated.GetProperty("submitted").GetInt32());
        }
        var digest = Payload.HashJson(input);
        await f.InvokeAsync(Submit, new { stage = "receipt", sha256 = digest }, request: request, denied: true);
        f.Config["Emenda:Mcp:ExamRecordWrites"] = "false";
        await f.InvokeAsync(Submit, input, request: request, denied: true);
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var item = await db.MistakeItems.SingleAsync();
        Assert.Equal((int)ReviewStatus.PendingReview, item.ReviewStatus);
        Assert.Equal(1, await db.ExtractionRevisions.CountAsync());
        var records = new ExamRecordStore(db);
        var access = ExamRecordWire.Access(f.Call with { Operation = "get_exam_record" });
        var current = await records.ReadAsync(access, null);
        Assert.Equal(2, current!.Revision);
        var before = JsonNode.Parse((await records.ReadAsync(access, 1))!.Body);
        var after = JsonNode.Parse(current.Body);
        var selected = Selected(after!);
        var link = Assert.Single(selected["externalLinks"]!.AsArray());
        Assert.NotEqual(candidate.QuestionId, item.Id);
        Assert.Equal(item.Id, link!["value"]!["targetId"]!.GetValue<Guid>());
        Assert.Equal("verified", link["status"]!.GetValue<string>());
        Assert.Equal("service", link["recordedBy"]!["role"]!.GetValue<string>());
        selected.Remove("externalLinks");
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Fact]
    public async Task InvalidReferencesAreIndistinguishableAndContradictoryReadingsStayPending()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        var questions = new[] { ExamCandidatesTests.Candidate(f.Pages) };
        var stableId = await Capture(database, f, "different");
        var fingerprint = await Fingerprint(f);
        object Input(object? recordReference) => new { expectedVersion = 0, fingerprint, questions, recordReference };
        f.Config["Emenda:ExamPilot:Students:0"] = f.Call.Student;
        f.Config["Emenda:ExamPilot:Prepare"] = "true";
        f.Config["Emenda:ExamPilot:Records"] = "false";
        await f.InvokeAsync(Submit, Input(new { stableId, revision = 1 }), denied: true);
        f.Config["Emenda:ExamPilot:Records"] = "true";
        var rejected = await f.Data(Submit, Input(new { stableId = "foreign", revision = 1 }));
        Assert.Equal("record_reference_rejected", rejected.GetProperty("recordAssociation").GetProperty("code").GetString());
        foreach (var invalid in new object?[] { null, "wrong", new { stableId, revision = 2 },
            new { stableId, revision = 1, extra = true }, new { stableId, revision = "1" } })
            Assert.True(JsonElement.DeepEquals(rejected, await f.Data(Submit, Input(invalid))));
        var receipt = await f.Data(Submit, Input(new { stableId, revision = 1 }));
        Assert.Equal("pending", receipt.GetProperty("recordAssociation").GetProperty("state").GetString());
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        Assert.Single(await db.MistakeItems.ToListAsync());
        Assert.Equal(1, (await new ExamRecordStore(db).ReadAsync(ExamRecordWire.Access(f.Call), null))!.Revision);
    }

    [Fact]
    public async Task StagedPayloadCannotHideAReferenceAndRetiredEvidenceCannotBind()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        var stableId = await Capture(database, f);
        var questions = new[] { ExamCandidatesTests.Candidate(f.Pages) };
        object Input(string fingerprint) => new { expectedVersion = 0, fingerprint, questions,
            recordReference = new { stableId, revision = 1 } };
        var baseVersion = await Fingerprint(f);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Input(baseVersion), JsonSerializerOptions.Web);
        var sha256 = ExamDelegation.Hash(bytes);
        var request = Guid.NewGuid();
        await f.Data(Submit, new { stage = "begin", length = bytes.Length, baseVersion, sha256 }, request);
        await f.Data(Submit, new { stage = "part", part = 0, data = Convert.ToBase64String(bytes), sha256 }, request);
        await f.InvokeAsync(Submit, new { stage = "commit", sha256 }, request: request, denied: true);
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET score_token={Guid.NewGuid()} WHERE student_id={f.Call.Student} AND id={f.Call.Exam}
            """);
        var stale = await f.Data(Submit, Input(await Fingerprint(f)));
        Assert.Equal("rejected", stale.GetProperty("recordAssociation").GetProperty("state").GetString());
        Assert.Empty(await db.MistakeItems.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentAgentsCannotRepublishPendingOrWithdrawnCandidatesUnderFreshIds()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        var fingerprint = await Fingerprint(f);
        var q = ExamCandidatesTests.Candidate(f.Pages);
        var neighbor = q with { QuestionId = Guid.NewGuid(), Statement = "Other",
            Regions = [new(f.Pages[0], 0, .5, 1, 1)] };
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => f.InvokeAsync(Submit,
            new { expectedVersion = 0, fingerprint, questions = new[] { q with { QuestionId = Guid.NewGuid() }, neighbor } },
            f.Call with { Actor = Guid.NewGuid(), Grant = Guid.NewGuid() })));
        Assert.Single(both, r => r.Body.GetProperty("success").GetBoolean());
        async Task Conflict(int expectedVersion)
        {
            var attempt = await f.InvokeAsync(Submit, new { expectedVersion, fingerprint = await Fingerprint(f),
                questions = new[] { q with { QuestionId = Guid.NewGuid(), Statement = "rephrased" } } });
            Assert.Equal("duplicate_question", attempt.Body.GetProperty("errorCode").GetString());
            Assert.DoesNotContain("record", attempt.Body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
        await Conflict(1);
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var selected = await db.ExtractionQuestions.SingleAsync(row => row.Id != neighbor.QuestionId);
        var access = new ExtractionAccess(f.Call.Caller, f.Call.Actor.ToString());
        var stableId = await Capture(database, f);
        var associated = await f.Data(Submit, new { expectedVersion = 1, fingerprint = await Fingerprint(f),
            questions = new[] { q with { QuestionId = selected.Id } }, recordReference = new { stableId, revision = 1 } });
        Assert.Equal("linked", associated.GetProperty("recordAssociation").GetProperty("state").GetString());
        await f.Service().RemoveMistakeAsync(access, selected.JobId, selected.Id,
            new(1, selected.ItemId!.Value, (int)ReviewStatus.PendingReview));
        await Conflict(2);
        Assert.Single(await db.MistakeItems.ToListAsync());
        var record = (await f.InvokeAsync("get_exam_record", new { view = "questions" })).Body;
        Assert.Equal("superseded", Assert.Single(record.GetProperty("linkDrift").EnumerateArray()).GetProperty("state").GetString());
        Assert.Equal(2, record.GetProperty("revision").GetInt32());
        var question = Assert.Single(record.GetProperty("slice").EnumerateArray());
        Assert.Equal("4", question.GetProperty("subparts").EnumerateArray()
            .Single(p => p.GetProperty("printedPath").GetProperty("value").ValueEquals("a"))
            .GetProperty("responsePositions")[0].GetProperty("response").GetProperty("finalAnswer")
            .GetProperty("value").GetString());
    }

    [Theory]
    [InlineData(ReviewStatus.Confirmed)]
    [InlineData(ReviewStatus.Rejected)]
    public async Task ReviewedAndArchivedCandidateCannotBeRecreated(ReviewStatus status)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database, configured: false);
        await f.SeedAsync();
        var q = ExamCandidatesTests.Candidate(f.Pages);
        var stableId = await Capture(database, f);
        var receipt = await f.Data(Submit, new { expectedVersion = 0, fingerprint = await Fingerprint(f),
            questions = new[] { q }, recordReference = new { stableId, revision = 1 } });
        Assert.Equal("linked", receipt.GetProperty("recordAssociation").GetProperty("state").GetString());
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var item = await db.MistakeItems.SingleAsync();
        var access = new ExtractionAccess(f.Call.Caller, f.Call.Actor.ToString());
        var reviewer = new MistakeDomainService(new MistakeItemRepository(db), new ProcessLogRepository(db), new UnitOfWork(db));
        var review = await f.Service().ReviewAsync(access, (await db.ExtractionJobs.SingleAsync()).Id, q.QuestionId,
            new(1, item.Id, (int)status, access.Actor, status == ReviewStatus.Rejected ? "Not a mistake" : null),
            access.Actor, db, reviewer, default);
        Assert.Equal(status == ReviewStatus.Confirmed, review.JobArchived);
        var resubmit = await f.InvokeAsync(Submit, new { expectedVersion = 1, fingerprint = await Fingerprint(f),
            questions = new[] { q with { QuestionId = Guid.NewGuid() } } });
        Assert.False(resubmit.Body.GetProperty("success").GetBoolean());
        Assert.Equal((int)status, (await db.MistakeItems.AsNoTracking().SingleAsync()).ReviewStatus);
        var store = new ExamRecordStore(db);
        var accessScope = ExamRecordWire.Access(f.Call);
        var snapshot = await store.ReadAsync(accessScope, null);
        Assert.Equal(2, snapshot!.Revision);
        var read = (await f.InvokeAsync("get_exam_record", new { view = "questions" })).Body;
        Assert.Equal("superseded", Assert.Single(read.GetProperty("linkDrift").EnumerateArray()).GetProperty("state").GetString());
        Assert.Equal(2, (await store.ReadAsync(accessScope, null))!.Revision);
        var question = JsonNode.Parse(snapshot.Body)!["questions"]![0]!;
        var part = question["subparts"]!.AsArray().Single(p => p!["printedPath"]!["value"]!.ToString() == "a")!;
        var delta = new { questions = new[] { new
        {
            @ref = "q", stableId = question["stableId"]!.ToString(), subparts = new[] { new
            {
                @ref = "a", stableId = part["stableId"]!.ToString(),
                responsePositions = new[] { new { @ref = "pos-a", stableId } }
            } }
        } } };
        var update = new { requestKey = Guid.NewGuid(), expectedRevision = 2, formatVersion = 1,
            baselineDigest = (await ExamRecordBaseline.ReadAsync(db, f.Call, default)).Digest, delta };
        var request = Guid.NewGuid();
        var saved = (await f.InvokeAsync("save_exam_record", update, request: request)).Body;
        Assert.True(saved.TryGetProperty("outcome", out var outcome) && outcome.ValueEquals("committed"), saved.GetRawText());
        Assert.True(JsonElement.DeepEquals(saved, (await f.InvokeAsync("save_exam_record", update, request: request)).Body));
        var latest = await store.ReadAsync(accessScope, null);
        Assert.Equal(3, latest!.Revision);
        var link = Selected(JsonNode.Parse(latest.Body)!)["externalLinks"]![0]!;
        Assert.Equal("candidate", link["supersedes"]!["previousValue"]!["kind"]!.ToString());
        Assert.Equal("correction", link["origin"]!.ToString());
        Assert.Equal(status == ReviewStatus.Confirmed ? "verified" : "superseded", link["status"]!.ToString());
        Assert.Equal(status == ReviewStatus.Confirmed ? "mistake" : "candidate", link["value"]!["kind"]!.ToString());
        Assert.Equal(snapshot.Body, (await store.ReadAsync(accessScope, 2))!.Body);
    }
}
