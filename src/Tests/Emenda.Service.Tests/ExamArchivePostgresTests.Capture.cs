using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Learning;
using Emenda.Host.Services.Records;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

// Exercise the provider calls made by the full-review checklist on synthetic evidence.
// No training material, student archive, model worker or client-owned authority is needed.
public sealed partial class ExamArchivePostgresTests
{
    [Fact]
    public async Task NewActorResumesIncompleteLongReviewWithEvidenceOfAssistanceAndOneMissingPage()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        f.Config["Emenda:Mcp:ExamRecords"] = "true";
        var paper = PaperRecordDocuments.Long with { Partial = true };
        var document = PaperRecordDocuments.Document(paper);
        var source = document["source"]!["recordContext"]!;
        // Trusted historical input only. A capture client cannot assert its own human confirmation.
        foreach (var (field, value) in new[] { ("independence", "assisted"), ("help", "hint") })
        {
            var fact = source["confirmationScope"]!.DeepClone();
            fact["value"] = value;
            source[field] = fact;
        }
        source["confirmationScope"]!["value"] = "selected_facts";
        var body = document.ToJsonString();
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var access = ExamRecordWire.Access(f.Call with { Operation = "save_exam_record" });
        var store = new ExamRecordStore(db);
        await store.SaveAsync(access, new(0, Guid.NewGuid(), 1, body, ExamRecordValidation.Hash(body)));
        // Only the last 59 original pages have survived. Retain the first page's original citation.
        var survivors = PaperRecordDocuments.PageIds(paper).Skip(1).ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            SELECT {f.Call.Student},(p->>'pageId')::uuid,p->>'digest','image/png',123,1240,1754
            FROM jsonb_array_elements({body}::jsonb->'pages') p WHERE (p->>'order')::int > 1;
            UPDATE student_exam SET pages={survivors} WHERE student_id={f.Call.Student} AND id={f.Call.Exam}
            """);
        var fresh = f.Call with { Actor = Guid.NewGuid(), Grant = Guid.NewGuid() };
        var summary = (await f.InvokeAsync("get_exam_record", new { }, fresh)).Body;
        var changed = summary.GetProperty("sourceDrift").GetProperty("changes").EnumerateArray();
        Assert.Single(changed.Where(c => c.GetProperty("kind").GetString() == "source_missing"));
        var covered = summary.GetProperty("coverage").GetProperty("pages");
        Assert.Equal(60, covered.GetProperty("total").GetInt32());
        Assert.InRange(covered.GetProperty("covered").GetInt32(), 1, 59);
        var first = (await f.InvokeAsync("get_exam_record", new { view = "pages", revision = 1 })).Body;
        Assert.True(first.TryGetProperty("nextCursor", out _));
        // Interrupt after the first slice. A new grant starts from the pinned revision and its own cursor.
        var ids = new HashSet<Guid>();
        JsonElement slice = (await f.InvokeAsync("get_exam_record", new { view = "pages", revision = 1 }, fresh)).Body;
        var context = slice.GetProperty("recordContext");
        Assert.Equal("hint", context.GetProperty("help").GetProperty("value").GetString());
        Assert.Equal("assisted", context.GetProperty("independence").GetProperty("value").GetString());
        Assert.False(context.TryGetProperty("attemptCount", out _));
        Assert.False(context.TryGetProperty("performanceTime", out _));
        Assert.Contains(slice.GetProperty("evidence").EnumerateArray(),
            e => e.TryGetProperty("availabilityReason", out var reason) && reason.GetString() == "source_missing");
        while (true)
        {
            foreach (var page in slice.GetProperty("slice").EnumerateArray())
                Assert.True(ids.Add(page.GetProperty("pageId").GetGuid()));
            if (!slice.TryGetProperty("nextCursor", out var cursor)) break;
            slice = (await f.InvokeAsync("get_exam_record", new { view = "pages", revision = 1, cursor }, fresh)).Body;
        }
        Assert.Equal(60, ids.Count);
        Assert.Equal(1, (await store.ReadAsync(access, null))!.Revision);
    }

    [Fact]
    public async Task AuthorizedRecordWorkSurvivesScoreConflictAndResumesFromTheVerifiedRevision()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        var context = await f.Data("get_exam_analysis_context", new { });
        Assert.Contains("analysis_missing", context.GetProperty("checks").EnumerateArray().Select(c => c.GetString()));
        foreach (var (original, index) in f.Pages.Select((page, index) => (page, index)))
            Assert.NotNull((await f.InvokeAsync("get_exam_page", new { pageId = original, position = index + 1 })).Image);

        f.Config["Emenda:Mcp:ExamRecords"] = "true";
        f.Config["Emenda:Mcp:ExamRecordWrites"] = "true";
        var fresh = f.Call with { Actor = Guid.NewGuid(), Grant = Guid.NewGuid() };
        async Task<JsonElement> Summary() => (await f.InvokeAsync("get_exam_record", new { })).Body;
        var empty = await Summary();
        Assert.Equal("empty", empty.GetProperty("recordState").GetString());
        var pageList = empty.GetProperty("evidenceBaseline").GetProperty("pages");
        var evidence = pageList.EnumerateArray().Select((p, i) => new
        {
            id = i == 0 ? "prompt" : "card", pageId = p.GetProperty("pageId"),
            sourceVersion = p.GetProperty("sourceVersion"), sourceDigest = p.GetProperty("digest"),
            locator = new { kind = "page" }
        }).ToArray();
        object Fact(string value, string source) => new { value, origin = "transcription", evidence = new[] { source } };
        var position = new
        {
            @ref = "p1", printedLabel = Fact("1(a)", "card"),
            response = new { state = Fact("answered", "card"), finalAnswer = Fact("3 m", "card") }
        };
        var q = new
        {
            @ref = "q1", printedNumber = Fact("1", "prompt"), paperSection = Fact("A", "prompt"),
            referenceAnswer = Fact("3 m", "prompt"), responsePositions = new[] { position }
        };
        var proposal = JsonSerializer.SerializeToNode(new
        {
            expectedRevision = 0, formatVersion = 1, baselineDigest = empty.GetProperty("evidenceBaseline").GetProperty("digest"),
            delta = new { evidence, questions = new[] { q } },
            compatibility = new { guidanceBundle = empty.GetProperty("versions").GetProperty("guidanceBundle") }
        })!.AsObject();
        var preview = (await f.InvokeAsync("validate_exam_record", proposal)).Body;
        Assert.True(preview.TryGetProperty("normalizedChanges", out _), preview.GetRawText());
        Assert.Equal("empty", (await Summary()).GetProperty("recordState").GetString());
        var key = Guid.NewGuid();
        proposal["requestKey"] = key;
        var write = (await f.InvokeAsync("save_exam_record", proposal)).Body;
        Assert.True(write.TryGetProperty("receipt", out var receipt), write.GetRawText());
        Assert.Equal(key, receipt.GetProperty("requestKey").GetGuid());
        Assert.Equal(1, receipt.GetProperty("revision").GetInt32());
        Assert.Equal("q1", Assert.Single(receipt.GetProperty("savedScope").GetProperty("questionRefs").EnumerateArray()).GetString());
        Assert.True(receipt.GetProperty("changed").GetBoolean());
        Assert.True(JsonElement.DeepEquals(context, await f.Data("get_exam_analysis_context", new { })));
        var conflict = await f.InvokeAsync("save_exam_score", new
        {
            scoreToken = Guid.NewGuid(), provenance = "school", score = 1, maxScore = 1
        });
        Assert.Equal("score_conflict", conflict.Body.GetProperty("errorCode").GetString());
        var recovered = (await f.InvokeAsync("get_exam_record", new { view = "questions", revision = 1 }, fresh)).Body;
        var answer = Assert.Single(recovered.GetProperty("slice").EnumerateArray()).GetProperty("responsePositions")[0];
        Assert.Equal("3 m", answer.GetProperty("response").GetProperty("finalAnswer").GetProperty("value").GetString());
        var details = (await f.InvokeAsync("get_exam_record", new { view = "pages", revision = 1 }, fresh)).Body;
        Assert.Empty(details.GetProperty("recordContext").EnumerateObject());
        var saved = await Summary();
        Assert.Equal(1, saved.GetProperty("revision").GetInt32());
        Assert.Equal("emenda-exam-records", saved.GetProperty("recordedGuidance").GetProperty("name").GetString());
        Assert.Equal(2, saved.GetProperty("coverage").GetProperty("pages").GetProperty("covered").GetInt32());
        Assert.Empty((await f.Data("list_exam_mistakes", new { })).GetProperty("items").EnumerateArray());

        // A related, separately authorized write moves the material baseline. Read it again
        // before the next complete range. An earlier citation still belongs to its old version.
        await f.Data("save_exam_score", new { f.ScoreToken, provenance = "school", score = 1, maxScore = 2 });
        var refreshed = (await f.InvokeAsync("get_exam_record", new { }, fresh)).Body;
        var latest = refreshed.GetProperty("evidenceBaseline");
        Assert.NotEqual(empty.GetProperty("evidenceBaseline").GetProperty("digest").GetString(),
            latest.GetProperty("digest").GetString());
        var page = latest.GetProperty("pages")[1];
        var pending = new
        {
            @ref = "q2", printedNumber = Fact("2", "later"), paperSection = Fact("A", "later"),
            responsePositions = new[] { new { @ref = "p2", printedLabel = Fact("2(a)", "later"),
                response = new { state = Fact("pending", "later"), uncertainty = Fact("competing_readings", "later") } } }
        };
        var later = new
        {
            expectedRevision = 1, formatVersion = 1, baselineDigest = latest.GetProperty("digest"), requestKey = Guid.NewGuid(),
            delta = new
            {
                evidence = new[] { new { id = "later", pageId = page.GetProperty("pageId"),
                    sourceVersion = page.GetProperty("sourceVersion"), sourceDigest = page.GetProperty("digest"),
                    locator = new { kind = "page" } } },
                questions = new[] { pending }
            }
        };
        var resumed = (await f.InvokeAsync("save_exam_record", later, fresh)).Body;
        Assert.True(resumed.TryGetProperty("receipt", out var next), resumed.GetRawText());
        Assert.Equal(2, next.GetProperty("revision").GetInt32());
        var handoff = await Summary();
        var coverage = handoff.GetProperty("coverage");
        Assert.Equal(2, coverage.GetProperty("questions").GetProperty("total").GetInt32());
        Assert.Equal(2, coverage.GetProperty("answerAreas").GetProperty("total").GetInt32());
        Assert.Equal(1, coverage.GetProperty("answerAreas").GetProperty("covered").GetInt32());
        Assert.Contains(handoff.GetProperty("outstanding").EnumerateArray(),
            gap => gap.GetProperty("pointer").GetString() == "/coverage/answerAreas" &&
                   gap.GetProperty("kind").GetString() == "pending_review" && gap.GetProperty("count").GetInt32() == 1);
        Assert.Equal(1, (await f.Data("get_exam", new { })).GetProperty("score").GetProperty("earned").GetInt32());
    }
}
