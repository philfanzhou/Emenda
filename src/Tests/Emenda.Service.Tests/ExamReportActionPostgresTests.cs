using System.Text.Json;
using Emenda.Host.Learning;
using Emenda.Host.Services.Reports;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

public sealed class ExamReportActionPostgresTests
{
    private const string Save = "save_exam_report";
    private const string Update = "update_exam_report";
    private const string Read = "get_exam_report";
    private const string Draft = "get_exam_report_draft";
    private const string Validate = "validate_exam_analysis";
    private const string Publish = "publish_exam_report";

    [Fact]
    public async Task AVerifiedTotalMismatchBlocksPublicationEvenWithoutAPreview()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        f.Config["Emenda:ExamReports:EvidenceCaller"] = f.Call.Caller;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET score=88,max_score=100,score_a=40,score_b=45,max_score_a=50,max_score_b=50,
                result_total=10,result_incorrect=0,result_uncertain=0 WHERE id={f.Call.Exam}
            """);
        var saved = await f.Data(Save, new ExamReportHandler.Edit(0, 1, "draft", "# Think again\n\n::exam-score"));
        Assert.Equal("verified_total_conflict", saved.GetProperty("issues")[0].GetProperty("code").GetString());
        var draft = await f.Data(Draft, new { });
        var rejected = await f.InvokeAsync(Publish, new { expectedRevision = 1, expectedPublished = (int?)null,
            fingerprint = draft.GetProperty("fingerprint") });
        Assert.Equal("verified_total_conflict", rejected.Body.GetProperty("errorCode").GetString());
        var portal = new ExamPublicationService(db, new(db), new(db));
        var teacher = new ExamReportStore.Access(f.Call.Student, f.Call.Exam, 2, "teacher", true);
        var preview = await portal.PreviewAsync(teacher, default);
        Assert.False(preview.Ready);
        Assert.Equal("verified_total_conflict", preview.Issues[0].Code);
        Assert.Empty(await portal.HistoryAsync(teacher, default));
    }

    [Fact]
    public async Task StagedDraftRoundTripsThroughThePortalAndOnlyExplicitPublicationIsVisible()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        await using var db = database.CreateContext();
        db.CallerScope = f.Call.Caller;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET result_total=12, result_incorrect=0, result_uncertain=0, score=100, max_score=100
            WHERE id={f.Call.Exam}
            """);
        var service = new ExamPublicationService(db, new(db), new(db));
        var family = new ExamReportStore.Access(f.Call.Student, f.Call.Exam, 2, "family", false);
        var body = "# Feedback\n\n::exam-score\n\n::exam-page{page=1}\n\n改进建议\n\n" + new string('x', 80000);
        var input = new ExamReportHandler.Edit(0, 1, "first version", body);
        await f.InvokeAsync(Save, input, denied: true);
        f.Config["Emenda:ExamReports:EvidenceCaller"] = f.Call.Caller;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(input, JsonSerializerOptions.Web);
        var sha256 = ExamDelegation.Hash(bytes);
        var request = Guid.NewGuid();
        await f.Data(Save, new { stage = "begin", length = bytes.Length, baseVersion = "0", sha256 }, request);
        var n = 0;
        foreach (var data in bytes.Chunk(ExamTransport.PartSize))
            await f.Data(Save, new { stage = "part", part = n++, sha256 = ExamDelegation.Hash(data),
                data = Convert.ToBase64String(data) }, request);
        var saved = await f.Data(Save, new { stage = "commit", sha256 }, request);
        Assert.True(JsonElement.DeepEquals(saved, await f.Data(Save, new { stage = "receipt", sha256 }, request)));
        Assert.Equal(body, (await f.Data(Draft, new { })).GetProperty("body").GetString());
        Assert.Equal(404, (await f.InvokeAsync(Read, new { })).Body.GetProperty("status").GetInt32());
        var validation = await f.Data(Validate, new { expectedRevision = 1 });
        Assert.True(validation.GetProperty("ready").GetBoolean());
        Assert.Empty(await service.HistoryAsync(family, default));
        Assert.Equal("invalid_report_action", (await f.InvokeAsync(Save, input with { ExpectedRevision = 1, Body = "wrong" }))
            .Body.GetProperty("errorCode").GetString());
        Assert.Equal("invalid_report_action", (await f.InvokeAsync(Update, input with { Body = "wrong" }))
            .Body.GetProperty("errorCode").GetString());

        var edit = new ExamReportHandler.Edit(1, 1, "review", Replace: new("Feedback", "Plan"));
        var race = await Task.WhenAll(f.InvokeAsync(Update, edit), f.InvokeAsync(Update, edit));
        var stale = Assert.Single(race.Where(r => !r.Body.GetProperty("success").GetBoolean())).Body;
        Assert.Equal("report_revision_changed", stale.GetProperty("errorCode").GetString());
        Assert.Equal(2, stale.GetProperty("issues")[0].GetProperty("currentRevision").GetInt32());
        var revised = body.Replace("Feedback", "Plan");
        var teacher = family with { Actor = f.Call.Actor.ToString(), CanEdit = true };
        var portal = await new ExamReportStore(db).ReadDraftAsync(teacher, null, default);
        Assert.Equal(revised, portal!.Body);
        var publish = new { expectedRevision = 2, expectedPublished = (int?)null, fingerprint = validation.GetProperty("fingerprint") };
        await f.Data(Publish, publish);
        var visible = await f.Data(Read, new { revision = 2 });
        Assert.Equal(revised, visible.GetProperty("body").GetString());
        Assert.Equal(f.Pages[0], visible.GetProperty("resources").GetProperty("pages")[0].GetProperty("pageId").GetGuid());
        var projection = (await service.ReadAsync(family, null, default)).Visible();
        var projected = JsonSerializer.SerializeToElement(projection, JsonSerializerOptions.Web);
        Assert.Equal(2, projected.GetProperty("publication").GetProperty("revision").GetInt32());
        Assert.Equal(portal.Digest, projected.GetProperty("digest").GetString());
        Assert.False(projected.TryGetProperty("markdown", out _));

        var broken = await f.Data(Update, new ExamReportHandler.Edit(2, 1, "missing page", "# Draft\n\n::exam-page{page=3}"));
        var finding = Assert.Single(broken.GetProperty("issues").EnumerateArray());
        Assert.Equal("missing_exam_page", finding.GetProperty("code").GetString());
        Assert.Equal(3, finding.GetProperty("location").GetProperty("line").GetInt32());
        var skipped = await f.InvokeAsync(Publish, new { expectedRevision = 3, expectedPublished = 2, publish.fingerprint });
        Assert.Equal(422, skipped.Body.GetProperty("status").GetInt32());
        Assert.Equal("missing_exam_page", skipped.Body.GetProperty("errorCode").GetString());
        Assert.Equal(revised, (await f.Data(Read, new { })).GetProperty("body").GetString());
        Assert.Single(await service.HistoryAsync(family, default));
        Assert.Empty(await db.MistakeItems.ToListAsync());
    }
}
