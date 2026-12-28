using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;
using static Emenda.Host.Mcp.ExamReviewHandler;

namespace Emenda.Service.Tests;

public sealed partial class ExamArchivePostgresTests
{
    // Prepare a synthetic older archive before inventory. Only the current body is
    // accessible to a review client, regardless of the provider's retention policy.
    private static async Task SeedArchiveAsync(ExamMcpFixture f)
    {
        await f.SeedAsync();
        await f.Data("save_exam_score", new { f.ScoreToken, provenance = "school", score = 7, maxScore = 10 });
        for (var version = 0; version < 3; version++)
        {
            var candidate = ExamCandidatesTests.Candidate(f.Pages) with
            {
                Statement = $"Q{version + 1}. Add {version + 2} and {3 - version}",
                Evidence = version == 0 ? "The last line on page 2 says 4." :
                    version == 1 ? "Disputed reading on page 1." : "The first line on page 2 says 4.",
                Regions = version switch
                {
                    0 => [new(f.Pages[1], 0, .5, 1, 1)],
                    1 => [new(f.Pages[0], 0, .5, 1, 1)],
                    _ => [new(f.Pages[1], 0, 0, 1, .5)]
                }
            };
            var fingerprint = (await f.Data("get_exam", new { })).GetProperty("fingerprint").GetString()!;
            await f.Data("submit_exam_mistakes", new ExtractionService.CandidateRequest(version, fingerprint, [candidate]));
        }
        var permission = $"Emenda:Mcp:Reviewers:{f.Call.Actor:D}:2:";
        f.Config[permission + "0"] = "get_exam_review";
        f.Config[permission + "1"] = "review_exam_mistake";
        var rows = (await f.Data("get_exam_review", new { })).GetProperty("items");
        Assert.Equal(3, rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var itemId = row.GetProperty("itemId").GetGuid();
            var questionId = row.GetProperty("questionId").GetGuid();
            var detail = (await f.InvokeAsync("get_exam_review", new { questionId, itemId, expectedVersion = 3 }))
                .Body.GetProperty("data");
            var pair = new Pair(questionId, itemId, detail.GetProperty("pictureSha256").GetString()!);
            var reject = detail.GetProperty("statement").GetString()!.StartsWith("Q2.", StringComparison.Ordinal);
            await f.Data("review_exam_mistake", new Decision(3, "selected", reject ? "reject" : "confirm", [pair],
                reject ? "Unclear reading" : null));
        }
        f.Config[permission + "1"] = "disabled";
        f.Config["Emenda:Mcp:ExamRecords"] = "true";
        f.Config["Emenda:Mcp:ExamRecordWrites"] = "true";
    }

    private static JsonObject Range(JsonElement summary, int ordinal, string? answer, string citation)
    {
        var baseline = summary.GetProperty("evidenceBaseline");
        var page = baseline.GetProperty("pages")[2 - ordinal];
        var id = $"evidence-{ordinal}";
        object Fact(string value) => new { value, origin = "transcription", evidence = new[] { id } };
        object response = answer == null
            ? new { state = Fact("pending"), uncertainty = Fact("competing_readings") }
            : new { state = Fact("answered"), finalAnswer = Fact(answer) };
        return JsonSerializer.SerializeToNode(new
        {
            expectedRevision = summary.TryGetProperty("revision", out var r) ? r.GetInt32() : 0,
            formatVersion = 1, baselineDigest = baseline.GetProperty("digest"),
            compatibility = new { guidanceBundle = summary.GetProperty("versions").GetProperty("guidanceBundle") },
            delta = new
            {
                evidence = new[]
                {
                    new
                    {
                        id, pageId = page.GetProperty("pageId"), sourceVersion = page.GetProperty("sourceVersion"),
                        sourceDigest = page.GetProperty("digest"), note = citation,
                        locator = new { kind = "coarse_region", region = new { x = 0, y = .5, width = 1, height = .5 } }
                    }
                },
                questions = new[] { new
                {
                    @ref = $"q{ordinal}", printedNumber = Fact(ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    paperSection = Fact("A"),
                    responsePositions = new[] { new { @ref = $"p{ordinal}", printedLabel = Fact($"({ordinal})"), response } }
                } }
            }
        })!.AsObject();
    }

    [Fact]
    public async Task HistoricalCaptureResumesFromEvidenceAndNeverReplaysAnotherActorsReceipt()
    {
        foreach (var name in new[] { "emenda-exam-records", "emenda-exam-analysis", "emenda-mistake-analysis" })
        {
            var release = Assert.Single(ExamTeaching.Releases.Where(r => r.Name == name));
            Assert.Equal(name == "emenda-mistake-analysis" ? "1.3.0" : name == "emenda-exam-records" ? "1.2.0" : "1.1.0", release.PackageVersion);
            Assert.True(TeachingBundle.LoadEmbedded(release).Available);
        }
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database, configured: false);
        await SeedArchiveAsync(f);
        var missing = Guid.NewGuid();
        var unselected = Guid.NewGuid();
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var bodies = await db.ExtractionRevisions.OrderBy(r => r.Version).Select(r => r.SnapshotJson).ToListAsync();
        Assert.Equal(new[] { 0, 0, 3 }, bodies.Select(json =>
            JsonSerializer.Deserialize<JsonElement>(json).GetProperty("questions").GetArrayLength()));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,subject,pages,admission_hash)
            VALUES({f.Call.Student},{missing},2,ARRAY[]::uuid[],'missing'),
                  ({f.Call.Student},{unselected},2,{f.Pages},'unselected')
            """);
        async Task<int> Operations() => await db.Database
            .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM exam_operation").SingleAsync();
        async Task<JsonElement> Summary(ExamDelegation call) =>
            (await f.InvokeAsync("get_exam_record", new { }, call)).Body;
        var ops = await Operations();
        var decisions = await db.ProcessLogs.CountAsync();
        var context = await f.Data("get_exam_analysis_context", new { });
        Assert.Equal(3, context.GetProperty("state").GetProperty("analysisVersion").GetInt32());
        Assert.Equal(7, context.GetProperty("exam").GetProperty("score").GetProperty("earned").GetInt32());
        foreach (var page in context.GetProperty("exam").GetProperty("pages").EnumerateArray())
            Assert.Equal(0, page.GetProperty("markCount").GetInt32());
        var choices = await f.Data("get_exam_review", new { });
        Assert.True(choices.GetProperty("archived").GetBoolean());
        Assert.Single(choices.GetProperty("items").EnumerateArray().Where(
            i => i.GetProperty("status").GetString() == "Rejected"));
        var confirmed = await f.Data("list_exam_mistakes", new { });
        Assert.Equal(2, confirmed.GetProperty("items").GetArrayLength());
        var none = await Summary(f.Call with { Exam = missing });
        Assert.Empty(none.GetProperty("evidenceBaseline").GetProperty("pages").EnumerateArray());
        var empty = await Summary(f.Call);
        Assert.Equal("empty", empty.GetProperty("recordState").GetString());
        Assert.Equal(ExamTeaching.RecordGuide.Digest,
            empty.GetProperty("versions").GetProperty("guidanceBundle").GetProperty("digest").GetString());
        var retired = await f.InvokeAsync("get_exam_review", new { expectedVersion = 1 });
        Assert.Equal("version_conflict", retired.Body.GetProperty("errorCode").GetString());

        // Archived decisions have no pending-review crop. Match the current confirmed item to
        // the revision 3 inventory, then check its page separately without inventing a crop ID.
        var actual = Assert.Single(confirmed.GetProperty("items").EnumerateArray()
            .Where(c => c.GetProperty("statement").GetString()!.StartsWith("Q1.", StringComparison.Ordinal)));
        var candidate = Assert.Single(choices.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("itemId").GetGuid() == actual.GetProperty("itemId").GetGuid()));
        Assert.Equal("Confirmed", candidate.GetProperty("status").GetString());
        Assert.Equal(3, choices.GetProperty("version").GetInt32());
        Assert.NotEmpty((await f.InvokeAsync("get_exam_page", new { pageId = f.Pages[1], position = 2 })).Image!);
        const string citation = "Original citation to extraction revision 1 (body unavailable). Current confirmed evidence at extraction revision 3.";
        var first = Range(empty, 1, actual.GetProperty("studentAnswer").GetString(), citation);
        var preview = (await f.InvokeAsync("validate_exam_record", first)).Body;
        Assert.True(preview.TryGetProperty("normalizedChanges", out _), preview.GetRawText());
        Assert.Equal(ops, await Operations());
        Assert.Equal("empty", (await Summary(f.Call)).GetProperty("recordState").GetString());

        // Interrupt immediately after the first write. The replacement client does not see the receipt.
        first["requestKey"] = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow.AddSeconds(-1);
        _ = await f.InvokeAsync("save_exam_record", first);
        var fresh = f.Call with { Actor = Guid.NewGuid(), Grant = Guid.NewGuid() };
        await f.InvokeAsync("get_exam_review", new { }, fresh, denied: true);
        var snapshot = await Summary(fresh);
        Assert.Equal(1, snapshot.GetProperty("revision").GetInt32());
        var original = (await f.InvokeAsync("get_exam_record", new { view = "questions", revision = 1 }, fresh)).Body;
        var answer = original.GetProperty("slice")[0].GetProperty("responsePositions")[0]
            .GetProperty("response").GetProperty("finalAnswer");
        Assert.Equal("4", answer.GetProperty("value").GetString());
        Assert.InRange(answer.GetProperty("recordedAt").GetDateTimeOffset(), started, DateTimeOffset.UtcNow);

        // Use the authorized original for an unrelated gap. Leave a disputed reading pending.
        var pageId = f.Pages[0];
        Assert.NotEmpty((await f.InvokeAsync("get_exam_page", new { pageId, position = 1 }, fresh)).Image!);
        var next = Range(snapshot, 2, null, "Unresolved reading. No binding to the rejected item.");
        var dryRun = (await f.InvokeAsync("validate_exam_record", next, fresh)).Body;
        Assert.True(dryRun.TryGetProperty("normalizedChanges", out _), dryRun.GetRawText());
        next["requestKey"] = Guid.NewGuid();
        var saved = (await f.InvokeAsync("save_exam_record", next, fresh)).Body;
        Assert.True(saved.TryGetProperty("receipt", out var receipt), saved.GetRawText());
        Assert.Equal(2, receipt.GetProperty("revision").GetInt32());

        // Unchanged ranges are skipped, including unresolved items with no new evidence.
        var after = await Operations();
        var repeat = await Summary(fresh);
        Assert.Equal(2, repeat.GetProperty("revision").GetInt32());
        Assert.True(JsonElement.DeepEquals(snapshot.GetProperty("evidenceBaseline"), repeat.GetProperty("evidenceBaseline")));
        var pages = (await f.InvokeAsync("get_exam_record", new { view = "pages", revision = 2 }, fresh)).Body;
        Assert.Empty(pages.GetProperty("recordContext").EnumerateObject());
        var source = Assert.Single(pages.GetProperty("evidence").EnumerateArray()
            .Where(e => e.GetProperty("id").GetString() == "evidence-1"));
        Assert.Equal(citation, source.GetProperty("note").GetString());
        Assert.Equal(snapshot.GetProperty("evidenceBaseline").GetProperty("pages")[1].GetProperty("sourceVersion").GetString(),
            source.GetProperty("sourceVersion").GetString());
        Assert.True(source.GetProperty("approximate").GetBoolean());
        Assert.False(source.GetProperty("locator").TryGetProperty("regionId", out _));
        Assert.False(source.GetProperty("locator").TryGetProperty("cropDigest", out _));
        var results = (await f.InvokeAsync("get_exam_record", new { view = "questions", revision = 2 }, fresh)).Body;
        Assert.Equal(2, results.GetProperty("slice").GetArrayLength());
        Assert.DoesNotContain("externalLinks", results.GetProperty("slice").GetRawText(), StringComparison.Ordinal);
        Assert.Contains(results.GetProperty("slice").EnumerateArray(), q => JsonElement.DeepEquals(q, original.GetProperty("slice")[0]));
        Assert.Contains(results.GetProperty("slice").EnumerateArray(), q =>
            q.GetProperty("responsePositions")[0].GetProperty("response").GetProperty("state").GetProperty("value").GetString() == "pending");
        Assert.True(JsonElement.DeepEquals(context, await f.Data("get_exam_analysis_context", new { })));
        // A new review permission warrants rechecking the pending links only. Prior decisions stand.
        f.Config[$"Emenda:Mcp:Reviewers:{fresh.Actor:D}:2:0"] = "get_exam_review";
        var available = (await f.InvokeAsync("get_exam_review", new { }, fresh with { Grant = Guid.NewGuid() })).Body;
        Assert.True(JsonElement.DeepEquals(choices, available.GetProperty("data")));
        Assert.True(JsonElement.DeepEquals(confirmed, await f.Data("list_exam_mistakes", new { })));
        Assert.Equal(after, await Operations());
        Assert.Equal(decisions, await db.ProcessLogs.CountAsync());
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM paper_record_revision WHERE exam_id IN ({missing},{unselected})
            """).SingleAsync());
    }
}
