using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database.Repositories;
using Emenda.Domain.Models;
using Emenda.Domain.Services;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Records;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed partial class ExamCandidatesPostgresTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedCandidateHasOneReviewAndOneReplayableLifecycle(bool confirm)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database, configured: false);
        await f.SeedAsync();
        f.Config["Emenda:Mcp:ExamRecords"] = f.Config["Emenda:Mcp:ExamRecordWrites"] = "true";
        var candidate = ExamCandidatesTests.Candidate(f.Pages) with
        {
            Regions = [new(f.Pages[1], 0, .5, 1, 1)]
        };
        var questions = new[] { candidate };
        await f.Data(Submit, new { expectedVersion = 0, fingerprint = await Fingerprint(f), questions });
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var baseline = await ExamRecordBaseline.ReadAsync(db, f.Call, default);
        var page = baseline.Pages[1];
        object Area(string id, decimal y) => new
        {
            id, page.PageId, page.SourceVersion, sourceDigest = page.Digest,
            locator = new { kind = "coarse_region", region = new { x = .1m, y, width = .4m, height = .05m } }
        };
        static object Fact(string value, string id) => new { origin = "transcription", value, evidence = new[] { id } };
        static object Part(string label, string answer) => new
        {
            @ref = "pos-" + label, printedLabel = Fact(label, label),
            response = new { state = Fact("answered", label), finalAnswer = Fact(answer, label) }
        };
        var delta = new
        {
            evidence = new[] { Area("head", .51m), Area("a", .61m), Area("b", .71m), Area("c", .81m) },
            questions = new[] { new
            {
                @ref = "q", paperSection = Fact("A", "head"), printedNumber = Fact("1", "head"),
                responsePositions = new[] { Part("a", "4"), Part("b", "5"), Part("c", "4") }
            } }
        };
        var capture = (await f.InvokeAsync("save_exam_record", new
        {
            requestKey = Guid.NewGuid(), expectedRevision = 0, formatVersion = 1, baselineDigest = baseline.Digest, delta
        })).Body;
        Assert.True(capture.TryGetProperty("outcome", out var outcome) && outcome.ValueEquals("committed"), capture.GetRawText());
        var store = new ExamRecordStore(db);
        var scope = ExamRecordWire.Access(f.Call);
        var before = (await store.ReadAsync(scope, null))!;
        var question = JsonNode.Parse(before.Body)!["questions"]![0]!;
        var questionStableId = question["stableId"]!.ToString();
        string Id(string label) => question["responsePositions"]!.AsArray()
            .Single(p => p!["printedLabel"]!["value"]!.ToString() == label)!["stableId"]!.ToString();
        var fingerprint = await Fingerprint(f);
        var positions = new[]
        {
            new { stableId = Id("a"), role = "error" }, new { stableId = Id("b"), role = "context" },
            new { stableId = Id("c"), role = "pending" }
        };
        object Input(int revision) => new
        {
            expectedVersion = 1, fingerprint, questions,
            recordReference = new { revision, questionStableId, positions }
        };
        var request = Guid.NewGuid();
        var receipt = await f.Data(Submit, Input(1), request);
        Assert.Equal("partial", receipt.GetProperty("recordAssociation").GetProperty("state").GetString());
        Assert.True(JsonElement.DeepEquals(receipt, await f.Data(Submit, Input(1), request)));
        Assert.Equal("partial", (await f.Data(Submit, Input(2))).GetProperty("recordAssociation").GetProperty("state").GetString());
        Assert.Equal(2, (await store.ReadAsync(scope, null))!.Revision);
        var item = await db.MistakeItems.SingleAsync();
        var read = (await f.InvokeAsync("get_exam_record", new { view = "questions" })).Body;
        var members = read.GetProperty("candidateScopes").GetProperty(item.Id.ToString("D")).GetProperty("positions");
        Assert.Equal(3, members.GetArrayLength());
        Assert.Contains(members.EnumerateArray(), member => member.GetProperty("role").ValueEquals("context") &&
            member.GetProperty("transcription").ValueEquals("unknown"));
        Assert.Equal(2, read.GetProperty("slice")[0].GetProperty("responsePositions").EnumerateArray()
            .Count(p => p.TryGetProperty("externalLinks", out _)));
        Assert.Equal((int)ReviewStatus.PendingReview, item.ReviewStatus);

        var access = new ExtractionAccess(f.Call.Caller, f.Call.Actor.ToString());
        var job = await db.ExtractionJobs.SingleAsync();
        if (confirm)
        {
            var reviewer = new MistakeDomainService(new MistakeItemRepository(db), new ProcessLogRepository(db), new UnitOfWork(db));
            await f.Service().ReviewAsync(access, job.Id, candidate.QuestionId,
                new(1, item.Id, (int)ReviewStatus.Confirmed, access.Actor, null), access.Actor, db, reviewer, default);
        }
        else
            await f.Service().RemoveMistakeAsync(access, job.Id, candidate.QuestionId,
                new(1, item.Id, (int)ReviewStatus.PendingReview));
        var drift = (await f.InvokeAsync("get_exam_record", new { view = "questions" })).Body;
        Assert.Equal(3, drift.GetProperty("linkDrift").GetArrayLength());
        Assert.Equal(2, (await store.ReadAsync(scope, null))!.Revision);

        var refresh = new
        {
            requestKey = Guid.NewGuid(), expectedRevision = 2, formatVersion = 1,
            baselineDigest = (await ExamRecordBaseline.ReadAsync(db, f.Call, default)).Digest,
            delta = new { questions = new[] { new { @ref = "q", stableId = questionStableId } } }
        };
        var refreshId = Guid.NewGuid();
        var saved = (await f.InvokeAsync("save_exam_record", refresh, request: refreshId)).Body;
        Assert.True(saved.TryGetProperty("outcome", out outcome) && outcome.ValueEquals("committed"), saved.GetRawText());
        Assert.True(JsonElement.DeepEquals(saved, (await f.InvokeAsync("save_exam_record", refresh, request: refreshId)).Body));
        var updated = (await store.ReadAsync(scope, null))!;
        Assert.Equal(3, updated.Revision);
        var after = JsonNode.Parse(updated.Body)!["questions"]![0]!;
        var links = after["responsePositions"]!.AsArray().Prepend(after)
            .Where(n => n!["externalLinks"] != null).Select(n => n!["externalLinks"]![0]!).ToArray();
        Assert.Equal(3, links.Length);
        Assert.All(links, link =>
        {
            Assert.Equal("candidate", link["supersedes"]!["previousValue"]!["kind"]!.ToString());
            Assert.Equal(confirm ? "verified" : "superseded", link["status"]!.ToString());
            Assert.Equal(confirm ? "mistake" : "candidate", link["value"]!["kind"]!.ToString());
        });
        Assert.Equal(before.Body, (await store.ReadAsync(scope, 1))!.Body);
    }
}
