using System.Text.Json;
using Emenda.Domain.Models;
using Emenda.Host.Mcp;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Images;
using Emenda.Host.Services.Reports;
using Microsoft.EntityFrameworkCore;
using static Emenda.Host.Mcp.ExamReviewHandler;

namespace Emenda.Service.Tests;

public sealed class ExamReviewPostgresTests
{
    private const string Read = "get_exam_review";
    private const string Single = "review_exam_mistake";
    private const string Batch = "confirm_exam_mistakes";

    private static async Task<List<Pair>> Seed(ExamMcpFixture f, bool unknown = false)
    {
        await f.SeedAsync();
        var q = ExamCandidatesTests.Candidate(f.Pages);
        var second = q with { QuestionId = Guid.NewGuid(), Statement = "Q2. Add 1 to 4", Regions = [new(f.Pages[1], 0, 0, 1, .5)],
            Outcome = unknown ? "unknown" : "incorrect" };
        var fingerprint = (await f.Data("get_exam", new { })).GetProperty("fingerprint").GetString()!;
        await f.Data("submit_exam_mistakes", new ExtractionService.CandidateRequest(0, fingerprint, [q, second]));
        await f.InvokeAsync(Read, new { }, denied: true);
        var key = $"Emenda:Mcp:Reviewers:{f.Call.Actor:D}:2:";
        f.Config[key + "0"] = Read;
        var list = await f.Data(Read, new { });
        Assert.Equal(2, list.GetProperty("pending").GetInt32());
        var pairs = new List<Pair>();
        foreach (var row in list.GetProperty("items").EnumerateArray())
        {
            var itemId = row.GetProperty("itemId").GetGuid();
            var questionId = row.GetProperty("questionId").GetGuid();
            var details = await f.InvokeAsync(Read, new { expectedVersion = 1, questionId, itemId });
            Assert.NotEmpty(details.Image!);
            pairs.Add(new(questionId, itemId, details.Body.GetProperty("data").GetProperty("pictureSha256").GetString()!));
        }
        await f.InvokeAsync(Batch, new Decision(1, "selected", "confirm", pairs), denied: true);
        f.Config[key + "1"] = Single;
        f.Config[key + "2"] = Batch;
        return pairs;
    }

    [Fact]
    public async Task PauseReviewAndReconcileTheExistingReceiptWithoutRepeatingConfirmation()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        var pairs = await Seed(f);
        var input = new Decision(1, "selected", "confirm", pairs, Limit: 1);
        var request = Guid.NewGuid();
        f.Config["Emenda:ExamPilot:Students:0"] = f.Call.Student;
        f.Config["Emenda:ExamPilot:Draft"] = "true";
        await f.InvokeAsync(Batch, input, request: request, denied: true);
        f.Config["Emenda:ExamPilot:Review"] = "true";
        var result = await f.Data(Batch, input, request);
        f.Config["Emenda:ExamPilot:Review"] = "false";
        await f.InvokeAsync(Single, input with { Pairs = [pairs[1]] }, denied: true);
        Assert.True(JsonElement.DeepEquals(result, await f.Data(Batch, input, request)));
        Assert.Single((await f.Data("list_exam_mistakes", new { })).GetProperty("items").EnumerateArray());
        await using var db = database.CreateContext();
        Assert.Equal(1, await db.ProcessLogs.CountAsync(l => l.Action == (int)ProcessAction.ReviewConfirmed));
    }

    [Fact]
    public async Task LostResponseReplaysTheCompletedSubsetAndLastDecisionArchives()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        var pairs = await Seed(f);
        var all = new Decision(1, "selected", "confirm", pairs, Limit: 1);
        var request = Guid.NewGuid();
        await f.InvokeAsync(Batch, all, f.Call with { Actor = Guid.NewGuid() }, denied: true);
        var swapped = all with { Pairs = [pairs[0] with { ItemId = pairs[1].ItemId }] };
        Assert.Equal("item_binding_conflict", (await f.InvokeAsync(Batch, swapped)).Body.GetProperty("errorCode").GetString());
        Assert.Equal("version_conflict", (await f.InvokeAsync(Batch, all with { ExpectedVersion = 2 })).Body.GetProperty("errorCode").GetString());
        var result = await f.Data(Batch, all, request);
        Assert.Equal(pairs[0].ItemId, Assert.Single(result.GetProperty("completed").EnumerateArray()).GetGuid());
        Assert.Equal(1, result.GetProperty("pending").GetInt32());
        Assert.False(result.GetProperty("archived").GetBoolean());
        Assert.True(JsonElement.DeepEquals(result, await f.Data(Batch, all, request)));
        Assert.Equal("review_conflict", (await f.InvokeAsync(Batch, all)).Body.GetProperty("errorCode").GetString());
        var last = await f.Data(Single, all with { Pairs = [pairs[1]] });
        Assert.True(last.GetProperty("archived").GetBoolean());
        Assert.True((await f.Data(Read, new { })).GetProperty("archived").GetBoolean());
        Assert.Equal(2, (await f.Data("list_exam_mistakes", new { })).GetProperty("items").GetArrayLength());
        await using var db = database.CreateContext();
        Assert.Equal(2, await db.ProcessLogs.CountAsync(l => l.Action == (int)ProcessAction.ReviewConfirmed));
        Assert.Equal(2, await db.Database.SqlQuery<int>($"SELECT result_total AS \"Value\" FROM student_exam WHERE id={f.Call.Exam}").SingleAsync());
        f.Config[$"Emenda:Mcp:Reviewers:{f.Call.Actor:D}:2:2"] = "disabled";
        await f.InvokeAsync(Batch, all, request: request, denied: true);
    }

    [Fact]
    public async Task AnEditedAnswerCannotInheritApprovalForTheOldEvidence()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        var pairs = await Seed(f);
        await using var db = database.CreateContext();
        const string replacement = "replacement answer";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE mistake_item SET content=content || jsonb_build_object('studentAnswer',{replacement}::text)
            WHERE id={pairs[1].ItemId}
            """);
        var result = await f.InvokeAsync(Batch, new Decision(1, "selected", "confirm", pairs));
        Assert.Equal("evidence_changed", result.Body.GetProperty("errorCode").GetString());
        Assert.Equal(2, await db.MistakeItems.CountAsync(i => i.ReviewStatus == (int)ReviewStatus.PendingReview));
    }

    [Fact]
    public async Task MissingLastPictureBlocksTheWholeBatchAndAnUnclearAnswerStaysPending()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        var pairs = await Seed(f, unknown: true);
        var all = new Decision(1, "selected", "confirm", pairs);
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        var access = new ExamReportStore.Access(f.Call.Student, f.Call.Exam, 2, "editor", true);
        await new ExamReportStore(db).SaveDraftAsync(access, new(0, Guid.NewGuid(), 1, "Review later", "Preview"), default);
        var preview = await new ExamPublicationService(db, new(db), new(db)).PreviewAsync(access, default);
        Assert.False(preview.Ready);
        Assert.Contains(preview.Issues, i => i.Code == "ambiguous_answer" && i.Location.ItemId == pairs[1].ItemId);
        f.Config["Emenda:ExamReports:EvidenceCaller"] = f.Call.Caller;
        var reportOnly = await f.Data("validate_exam_analysis", new { expectedRevision = 1 });
        Assert.DoesNotContain(pairs[1].ItemId.ToString(), reportOnly.GetRawText());
        var warning = reportOnly.GetProperty("issues").EnumerateArray()
            .Single(i => i.GetProperty("code").GetString() == "ambiguous_answer");
        Assert.Equal(2, warning.GetProperty("location").GetProperty("page").GetInt32());
        Assert.Equal(2, await db.MistakeItems.CountAsync(i => i.ReviewStatus == (int)ReviewStatus.PendingReview));
        var unclear = await f.Data(Single, all with { Pairs = [pairs[1]] });
        Assert.Equal("ambiguous", unclear.GetProperty("decisions")[0].GetProperty("outcome").GetString());
        var item = await db.MistakeItems.AsNoTracking().SingleAsync(i => i.Id == pairs[1].ItemId);
        var path = ImageLayout.Mistake(f.Call.Student, Assert.Single(item.SourceRegions).SourceImagePath);
        Assert.True(await database.Files.PurgeImageFamilyAsync(path));
        var failure = (await f.InvokeAsync(Batch, all)).Body;
        Assert.Equal("picture_not_ready", failure.GetProperty("errorCode").GetString());
        Assert.Equal(2, await db.MistakeItems.CountAsync(i => i.ReviewStatus == (int)ReviewStatus.PendingReview));
    }
}
