using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Database;
using Emenda.Host.Learning;
using Emenda.Host.Services.Records;
using Emenda.Service.Records;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ExamRecordPairPostgresTests
{
    [Theory]
    [InlineData(true, 13, 37, 59, 20, 16, 32, 12, 84, 120)]
    [InlineData(false, 11, 19, 55, 26, 7, 48, 23, 69, 100)]
    public async Task ReadPinnedPair(bool physics, int pages, int questions, int groups, int direct,
        int linked, int linkedPositions, int correct, int earned, int maximum)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        db.CallerScope = "portal";
        var call = new ExamDelegation("portal", "synthetic", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            2, "get_exam_record", Guid.NewGuid(), Guid.NewGuid(), "");
        var body = ExamRecordPair.Create(physics);
        await SeedAsync(db, call, body);
        var config = new ConfigurationManager
        {
            ["Emenda:Mcp:ExamOperations"] = "true", ["Emenda:Mcp:ExamCaller"] = "portal",
            ["Emenda:Mcp:ExamRecords"] = "true"
        };
        var handler = new ExamRecordHandler(db, config);
        async Task<JsonObject> Read(object payload) =>
            (JsonObject)await handler.ExecuteAsync(call, JsonSerializer.SerializeToElement(payload), default);
        var summary = await Read(new { });
        Assert.Equal("none", summary["sourceDrift"]!["state"]!.ToString());
        Assert.Equal(1, summary["revision"]!.GetValue<int>());
        var areas = summary["coverage"]!["answerAreas"]!;
        Assert.Equal(60, areas["total"]!.GetValue<int>());
        Assert.Equal(physics ? 57 : 58, areas["covered"]!.GetValue<int>());
        foreach (var view in new[] { "pages", "questions" })
        {
            var request = new JsonObject { ["view"] = view, ["revision"] = 1 };
            var result = new JsonArray();
            var seen = new HashSet<string>();
            while (true)
            {
                var slice = await Read(request);
                foreach (var item in slice["slice"]!.AsArray()) result.Add(item!.DeepClone());
                if (slice["nextCursor"] is not { } next) break;
                Assert.True(seen.Add(next.ToString()));
                request["cursor"] = next.ToString();
            }
            Assert.True(JsonNode.DeepEquals(body[view], result), view);
            body[view] = result;
        }
        Assert.Equal(pages, body["pages"]!.AsArray().Count);
        var rows = body["questions"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(questions, rows.Count);
        var selected = rows.Where(q => q["externalLinks"] != null).ToList();
        Assert.Equal(linked, selected.Count);
        Assert.Equal(linkedPositions, selected.Sum(q => q["responsePositions"]!.AsArray().Count));
        Assert.Equal(correct, selected.Sum(q =>
        {
            var key = q["referenceAnswer"]!["value"]!.ToString().Split(", ").Select(pair => pair.Split('='))
                .ToDictionary(parts => parts[0], parts => parts[1]);
            return q["responsePositions"]!.AsArray().Count(p =>
                key.TryGetValue(p!["ref"]!.ToString().Split('.')[1], out var expected) &&
                p["response"]!["finalAnswer"]?["value"]?.ToString() == expected);
        }));
        var positions = rows.SelectMany(q => q["responsePositions"]!.AsArray()).ToList();
        Assert.Equal(60, positions.Count);
        int Count(string state) => positions.Count(p => p!["response"]!["state"]!["value"]!.ToString() == state);
        Assert.Equal(physics ? 2 : 0, positions.Count(p => p!["response"]!["images"] != null));
        Assert.Equal(physics ? 2 : 0, positions.Count(p => p!["response"]!["state"]!["value"]!.ToString()
            == "no_final_answer" && p["response"]!["process"] == null));
        Assert.Equal(56, positions.Count(p =>
            p!["response"]!["finalAnswer"] != null || p["response"]!["process"] != null));
        Assert.Equal(physics ? 1 : 0, Count("answer_outside_box"));
        Assert.Equal(physics ? 3 : 0, Count("no_final_answer"));
        Assert.Equal(physics ? 0 : 1, Count("missing_answer_region"));
        Assert.Equal(physics ? 0 : 3, Count("blank_answer_line"));

        var scores = ExamRecordValidator.Reconcile(body);
        var all = scores.Questions.SelectMany(q => q.Groups).Where(g => g.CountsTowardQuestionTotal).ToList();
        Assert.Equal(groups, all.Count);
        Assert.Equal(60, all.SelectMany(g => g.Members).Distinct().Count());
        Assert.Equal(60, all.Sum(g => g.Members.Count));
        Assert.Equal(direct, all.Count(g => g.Basis == "direct"));
        Assert.Single(all, g => g.Members.Count > 1 && g.Basis == "reconstructed");
        Assert.Equal(groups - direct - 1, all.Count(g => g.Basis == "reconstructed" && g.Members.Count == 1));
        Assert.Equal(earned, scores.Overall.Earned);
        Assert.Equal(maximum, scores.Overall.Maximum);
        if (physics)
        {
            var a = Assert.Single(scores.Sections, s => s.Section == "A");
            var b = Assert.Single(scores.Sections, s => s.Section == "B");
            Assert.Equal(77, a.Earned);
            Assert.Equal(100, a.Maximum);
            Assert.Equal(7, b.Earned);
            Assert.Equal(20, b.Maximum);
        }
        Assert.Equal(1, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM paper_record_revision""").SingleAsync());
    }

    [Fact]
    public async Task DistinguishReviewPracticeAndRetiredCitations()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        db.CallerScope = "portal";
        var config = new ConfigurationManager
        {
            ["Emenda:Mcp:ExamOperations"] = "true", ["Emenda:Mcp:ExamCaller"] = "portal",
            ["Emenda:Mcp:ExamRecords"] = "true"
        };
        var handler = new ExamRecordHandler(db, config);
        foreach (var activity in Enum.GetValues<ExamRecordPair.Activity>())
        {
            var call = new ExamDelegation("portal", "synthetic", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                2, "get_exam_record", Guid.NewGuid(), Guid.NewGuid(), "");
            var body = ExamRecordPair.Supplement(activity);
            await SeedAsync(db, call, body);
            await FollowUpAsync(db, call, activity, body);
            async Task<JsonObject> Read(object payload) =>
                (JsonObject)await handler.ExecuteAsync(call, JsonSerializer.SerializeToElement(payload), default);
            var current = await Read(new { view = "pages" });
            var context = current["recordContext"]!.AsObject();
            var question = (await Read(new { view = "questions" }))["slice"]![0]!;
            if (activity == ExamRecordPair.Activity.Unknown)
            {
                Assert.Null(question["externalLinks"]);
                Assert.False(context.ContainsKey("attemptCount"));
                Assert.False(context.ContainsKey("independence"));
                var citations = current["evidence"]!.AsArray();
                Assert.Equal(18, citations.Count);
                Assert.All(citations, e => Assert.Equal("source_retired", e!["availabilityReason"]!.ToString()));
                Assert.Equal(9, citations.Count(e => e!["approximate"]!.GetValue<bool>()));
                Assert.Null(ExamRecordValidator.Reconcile(body).Overall.Earned);
                continue;
            }
            var assisted = activity == ExamRecordPair.Activity.AssistedCorrection;
            Assert.Equal(assisted ? 2 : 1, current["revision"]!.GetValue<int>());
            Assert.Equal("item-42", question["externalLinks"]![0]!["value"]!["targetId"]!.ToString());
            Assert.Equal(1, context["attemptCount"]!["value"]!.GetValue<int>());
            Assert.Equal(assisted ? "hint" : "none", context["help"]!["value"]!.ToString());
            Assert.Equal(assisted ? "assisted" : "independent", context["independence"]!["value"]!.ToString());
            if (assisted)
            {
                var original = (await Read(new { view = "questions", revision = 1 }))["slice"]![0]!;
                Assert.Null(original["responsePositions"]![0]!["reviewMarking"]);
                Assert.NotNull(question["responsePositions"]![0]!["reviewMarking"]);
            }
        }
    }

    internal static async Task FollowUpAsync(MistakeDbContext db, ExamDelegation call,
        ExamRecordPair.Activity activity, JsonObject body)
    {
        if (activity == ExamRecordPair.Activity.Unknown)
        {
            var replacement = PaperRecordDocuments.Digest("replacement-v3");
            var id = Guid.Parse(body["pages"]![0]!["pageId"]!.ToString());
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE worksheet_page SET sha256={replacement} WHERE student_id={call.Student} AND id={id}
                """);
        }
        if (activity != ExamRecordPair.Activity.AssistedCorrection) return;
        var reviewed = body.DeepClone().AsObject();
        var mark = ExamRecordFixtures.Mark("review", 1, 1, "estimated", valueOrigin: "review");
        reviewed["questions"]![0]!["responsePositions"]![0]!["reviewMarking"] = new JsonArray(mark);
        reviewed["source"]!["recordContext"]!["reviewOrigin"] = ExamRecordFixtures.TextFact("teacher", "review", role: "teacher");
        Assert.True(ExamRecordValidator.Validate(body, reviewed).Accepted);
        var json = PaperRecordDocuments.Serialize(reviewed);
        var writer = ExamRecordWire.Access(call) with { Operation = "emenda_save_exam_record" };
        var receipt = await new ExamRecordStore(db).SaveAsync(writer, new(1, Guid.NewGuid(), 1, json, ExamRecordValidation.Hash(json)));
        Assert.Equal(2, receipt.Revision);
    }

    internal static async Task SeedAsync(MistakeDbContext db, ExamDelegation call, JsonObject body)
    {
        var pages = body["pages"]!.AsArray();
        var ids = pages.Select(p => Guid.Parse(p!["pageId"]!.ToString())).ToArray();
        for (var index = 0; index < ids.Length; index++)
        {
            var sha = pages[index]!["digest"]!.ToString();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
                VALUES({call.Student},{ids[index]},{sha},'image/png',123,1240,1754)
                """);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,admission_hash)
            VALUES({call.Student},{call.Exam},{ids},{call.Subject},{call.Exam.ToString()})
            """);
        var baseline = await ExamRecordBaseline.ReadAsync(db, call, default);
        foreach (var page in baseline.Pages)
        {
            pages[page.Order - 1]!["sourceVersion"] = page.SourceVersion;
            foreach (var citation in body["source"]!["evidence"]!.AsArray().OfType<JsonObject>()
                .Where(e => e["pageId"]!.ToString() == page.PageId.ToString()))
                citation["sourceVersion"] = page.SourceVersion;
        }
        var result = ExamRecordValidator.Validate(null, body);
        Assert.True(result.Accepted, string.Join("\n", result.Findings.Where(f => f.Severity == "error")
            .Take(5).Select(f => $"{f.Pointer} {f.Code} {f.Repair}")));
        var store = new ExamRecordStore(db);
        var writer = ExamRecordWire.Access(call) with { Operation = "emenda_save_exam_record" };
        var json = PaperRecordDocuments.Serialize(body);
        var command = new ExamRecordWrite(0, Guid.NewGuid(), 1, json, ExamRecordValidation.Hash(json));
        var receipt = await store.SaveAsync(writer, command);
        Assert.True(receipt.Changed);
        Assert.Equal(receipt, await store.SaveAsync(writer, command));
        var repeat = await store.SaveAsync(writer, command with { RequestKey = Guid.NewGuid(), ExpectedRevision = 1 });
        Assert.False(repeat.Changed);
    }
}
