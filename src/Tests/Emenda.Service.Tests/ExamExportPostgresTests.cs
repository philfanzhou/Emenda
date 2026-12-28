using System.Text.Json;
using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using Owner = Emenda.Host.Services.Reports.ExamExportService.Owner;
using Request = Emenda.Host.Services.Reports.ExamExportService.Request;

namespace Emenda.Service.Tests;

public sealed class ExamExportPostgresTests
{
    private static async Task<(ExamExportService Jobs, Owner Owner, ExamMcpFixture F)> Setup(
        PostgresTestDatabase database, MistakeDbContext db)
    {
        var f = new ExamMcpFixture(database);
        await f.SeedAsync();
        db.CallerScope = f.Call.Caller;
        f.Config["Emenda:ExamReports:EvidenceCaller"] = f.Call.Caller;
        f.Config["Emenda:ExamExports:Enabled"] = "true";
        var owner = new Owner(new(f.Call.Student, f.Call.Exam, 2, "family", false), f.Call.Caller, "portal", Guid.NewGuid());
        var service = new ExamExportService(db, new(db, new(db), new(db)), new(db), new(db), f.Service(), f.Config);
        return (service, owner, f);
    }

    private static async Task Draft(MistakeDbContext db, ExamMcpFixture f, bool publish)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE student_exam SET result_total=8,result_incorrect=0,result_uncertain=0,score=40,max_score=40 WHERE id={f.Call.Exam}
            """);
        await f.Data("save_exam_report", new { expectedRevision = 0, formatVersion = 1, body = "# 已复核\n\n::exam-score", reason = "example" });
        if (!publish) return;
        var check = await f.Data("validate_exam_analysis", new { expectedRevision = 1 });
        await f.Data("publish_exam_report", new { expectedRevision = 1, expectedPublished = (int?)null, fingerprint = check.GetProperty("fingerprint") });
    }

    [Fact]
    public async Task StopFailedRendererAndFenceQueuedWorkWithoutLosingPublishedEvidence()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (jobs, owner, f) = await Setup(database, db);
        const string pilot = "Emenda:ExamPilot:";
        f.Config[pilot + "Students:0"] = f.Call.Student;
        f.Config[pilot + "Draft"] = "true";
        f.Config[pilot + "Publish"] = "true";
        await Draft(db, f, true);
        f.Config[pilot + "Draft"] = "false";
        f.Config[pilot + "Publish"] = "false";
        var input = new Request("published", 1, Guid.NewGuid());
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.StartAsync(owner, input, default));
        f.Config[pilot + "Export"] = "true";
        var bad = await jobs.StartAsync(owner, input, default);
        Assert.True(await jobs.RunOneAsync(default, (_, _) => throw new InvalidOperationException()));
        var failed = await jobs.GetAsync(owner, bad.JobId, default);
        Assert.Equal("renderer_unavailable", failed.Failure);
        Assert.Null(failed.Length);
        var pending = await jobs.StartAsync(owner, input with { RequestKey = Guid.NewGuid() }, default);
        f.Config[pilot + "Export"] = "false";
        Assert.False(await jobs.RunOneAsync(default));
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.StartAsync(owner, input with { RequestKey = Guid.NewGuid() }, default));
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM exam_export WHERE state='queued' AND artifact IS NULL").SingleAsync());
        var report = await f.Data("get_exam_report", new { revision = 1 });
        Assert.Equal(1, report.GetProperty("publication").GetProperty("revision").GetInt32());
        f.Config[pilot + "Export"] = "true";
        Assert.True(await jobs.RunOneAsync(default));
        Assert.Equal("ready", (await jobs.GetAsync(owner, pending.JobId, default)).State);
        f.Config[pilot + "Students:0"] = Guid.NewGuid().ToString();
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.DownloadAsync(owner, pending.JobId, null, default));
    }

    [Fact]
    public async Task ZeroMistakesReplayBindingExpiryAndDelegatedChunks()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (jobs, owner, f) = await Setup(database, db);
        var options = await jobs.ChoicesAsync(owner, default);
        Assert.False(options.Compilation);
        Assert.Null(options.Published);
        await Draft(db, f, true);
        Assert.Equal(1, (await jobs.ChoicesAsync(owner, default)).Published);
        var input = new Request("published", 1, Guid.NewGuid());
        var receipt = await jobs.StartAsync(owner, input, default);
        // A separately authorized capture between queueing and rendering must neither
        // invalidate the published report nor introduce its private answers into the PDF.
        const string secret = "privateOnlyResponse";
        var published = await f.Data("get_exam_report", new { revision = 1 });
        var archive = await f.Data("get_exam", new { });
        var stableId = await ExamCandidatesPostgresTests.Capture(database, f, secret);
        Assert.True(JsonElement.DeepEquals(published, await f.Data("get_exam_report", new { revision = 1 })));
        Assert.True(JsonElement.DeepEquals(archive, await f.Data("get_exam", new { })));
        Assert.False((await jobs.ChoicesAsync(owner, default)).Compilation);
        Assert.Equal(receipt, await jobs.StartAsync(owner, input, default));
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.StartAsync(owner, input with { Revision = 2 }, default));
        var id = receipt.JobId;
        Assert.True(await jobs.RunOneAsync(default));
        var status = await jobs.GetAsync(owner, id, default);
        Assert.True(status.State == "ready", status.Failure);
        Assert.Equal(2, status.Progress);
        var pdf = await jobs.DownloadAsync(owner, id, null, default);
        Assert.Equal(status.Sha256, Payload.HashBytes(pdf));
        using var rendered = PdfDocument.Open(pdf);
        Assert.Contains("40/40", rendered.GetPage(1).Text);
        Assert.All(rendered.GetPages(), page =>
        {
            Assert.DoesNotContain(secret, page.Text);
            Assert.DoesNotContain(stableId, page.Text);
        });
        foreach (var other in new[] { owner with { Binding = Guid.NewGuid() }, owner with { Channel = "mcp" },
            owner with { Access = owner.Access with { Student = Guid.NewGuid().ToString() } },
            owner with { Access = owner.Access with { Subject = 3 } },
            owner with { Access = owner.Access with { Actor = "other" } } })
            await Assert.ThrowsAsync<ExtractionException>(() => jobs.DownloadAsync(other, id, null, default));
        var command = new { mode = "published", revision = 1 };
        var request = Guid.NewGuid();
        var recorded = await f.Data("export_exam_pdf", command, request);
        Assert.True(JsonElement.DeepEquals(recorded, await f.Data("export_exam_pdf", command, request)));
        var jobId = recorded.GetProperty("jobId").GetGuid();
        var changed = f.Call with { Grant = Guid.NewGuid() };
        Assert.Equal(404, (await f.InvokeAsync("get_exam_export", new { jobId }, changed)).Body.GetProperty("status").GetInt32());
        Assert.Equal("queued", (await f.Data("get_exam_export", new { jobId })).GetProperty("state").GetString());
        Assert.True(await jobs.RunOneAsync(default));
        var chunk = await f.Data("get_exam_export", new { jobId, offset = 0 });
        Assert.True(chunk.GetProperty("content").GetBytesFromBase64().AsSpan().StartsWith("%PDF"u8));
        Assert.Equal("cancelled", (await f.Data("cancel_exam_export", new { jobId })).GetProperty("state").GetString());
        f.Config["Emenda:ExamExports:Enabled"] = "false";
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.DownloadAsync(owner, id, null, default));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE exam_export SET expires_at=now() WHERE id={id}");
        await jobs.SweepAsync(default);
        f.Config["Emenda:ExamExports:Enabled"] = "true";
        Assert.Equal("expired", (await jobs.GetAsync(owner, id, default)).State);
        Assert.Equal(410, (await Assert.ThrowsAsync<ExtractionException>(() => jobs.DownloadAsync(owner, id, null, default))).Status);
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM exam_export WHERE artifact IS NOT NULL").SingleAsync());
    }

    [Fact]
    public async Task DraftNeverReachesLearnersAndCompilationChecksEvidenceAgain()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (jobs, owner, f) = await Setup(database, db);
        await Draft(db, f, false);
        var draft = new Request("draft", 1, Guid.NewGuid());
        var teacher = owner with { Access = owner.Access with { Actor = f.Call.Actor.ToString(), CanEdit = true } };
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.StartAsync(teacher, draft, default));
        f.Config["Emenda:ExamExports:DraftPreview"] = "true";
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.StartAsync(owner, draft, default));
        var preview = await jobs.StartAsync(teacher, draft, default);
        f.Config["Emenda:ExamExports:DraftPreview"] = "false";
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.StartAsync(teacher, draft, default));
        f.Config["Emenda:ExamExports:DraftPreview"] = "true";
        Assert.True(await jobs.RunOneAsync(default));
        using var doc = PdfDocument.Open(await jobs.DownloadAsync(teacher, preview.JobId, null, default));
        Assert.All(doc.GetPages(), p => Assert.Contains("未发布草稿", p.Text));
        Assert.Null((await jobs.ChoicesAsync(owner, default)).Published);
        Assert.False((await jobs.ChoicesAsync(owner, default)).Compilation);
        var item = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,created_at,source_kind,content)
            VALUES({item},{f.Call.Student},2,7,{f.Call.Exam},'source','[]'::jsonb,2,now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Q1','referenceAnswer','A'));
            UPDATE student_exam SET score=35,result_incorrect=1 WHERE id={f.Call.Exam}
            """);
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.DownloadAsync(teacher, preview.JobId, null, default));
        Assert.True((await jobs.ChoicesAsync(owner, default)).Compilation);
        var partial = await jobs.StartAsync(owner, new("compilation", null, Guid.NewGuid()), default);
        Assert.True(await jobs.RunOneAsync(default));
        using var compiled = PdfDocument.Open(await jobs.DownloadAsync(owner, partial.JobId, null, default));
        Assert.Contains("已有资料汇编", compiled.GetPage(1).Text);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE mistake_item SET review_status=3 WHERE id={item}");
        await Assert.ThrowsAsync<ExtractionException>(() => jobs.DownloadAsync(owner, partial.JobId, null, default));
    }

    [Fact]
    public async Task CancellationMissingFinalOriginalAndOutageNeverExposePartialFiles()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var (jobs, owner, f) = await Setup(database, db);
        await Draft(db, f, true);
        async Task<Guid> Start() => (await jobs.StartAsync(owner, new("published", 1, Guid.NewGuid()), default)).JobId;
        var id = await Start();
        await jobs.RunOneAsync(default, async (page, ct) =>
        {
            await jobs.CancelAsync(owner, id, ct);
            return await f.Service().ReadPageAsync(f.Call.Student, page, "full", ct, f.Call.Exam);
        });
        Assert.Equal("cancelled", (await jobs.GetAsync(owner, id, default)).State);
        var missing = await Start();
        await jobs.RunOneAsync(default, (page, ct) => page == f.Pages[1] ? throw new ExtractionException("original_unavailable")
            : f.Service().ReadPageAsync(f.Call.Student, page, "full", ct, f.Call.Exam));
        Assert.Equal(1, (await jobs.GetAsync(owner, missing, default)).Progress);
        var failed = await Start();
        await jobs.RunOneAsync(default, (_, _) => throw new ExtractionException("renderer_unavailable"));
        Assert.Equal("renderer_unavailable", (await jobs.GetAsync(owner, failed, default)).Failure);
        foreach (var job in new[] { missing, failed })
        {
            var status = await jobs.GetAsync(owner, job, default);
            Assert.True(status.Retryable);
            Assert.Null(status.Length);
            await Assert.ThrowsAsync<ExtractionException>(() => jobs.DownloadAsync(owner, job, null, default));
        }
    }
}
