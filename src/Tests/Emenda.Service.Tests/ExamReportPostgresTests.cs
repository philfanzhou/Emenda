using System.Security.Cryptography;
using System.Text;
using Emenda.Database;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Service.Tests;

public sealed class ExamReportPostgresTests
{
    private static ExamPublicationService Service(MistakeDbContext db)
    {
        db.CallerScope = "portal";
        return new(db, new(db), new(db));
    }

    [Fact]
    public async Task PublicationIsAtomicAndReplaySafeEvenWithZeroMistakes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var exam = Guid.NewGuid();
        var page = Guid.NewGuid();
        var other = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES('learner',{page},'one','image/jpeg',10,200,300),('learner',{other},'two','image/png',10,300,200);
            INSERT INTO student_exam(student_id,id,pages,subject,score,admission_hash,result_total,result_incorrect,result_uncertain)
            VALUES('learner',{exam},ARRAY[{page},{other}],2,80,'saved',10,0,0)
            """);
        var ct = CancellationToken.None;
        var teacher = new ExamReportStore.Access("learner", exam, 2, "teacher", true);
        var family = teacher with { CanEdit = false, Actor = "family" };
        var service = Service(db);
        var store = new ExamReportStore(db);
        await store.SaveDraftAsync(teacher, new(0, Guid.NewGuid(), 1, "::exam-score", "Private reason"), ct);
        Assert.Empty(await service.HistoryAsync(family, ct));
        Assert.Equal(404, (await Assert.ThrowsAsync<ExtractionException>(() => service.ReadAsync(family, 1, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ExtractionException>(() => service.PreviewAsync(family, ct))).Status);
        async Task<ExamPublicationService.Publish> Request()
        {
            var preview = await service.PreviewAsync(teacher, ct);
            return new(preview.Revision, preview.Published, preview.Fingerprint, Guid.NewGuid());
        }
        async Task RejectChange(FormattableString sql)
        {
            var pending = await Request();
            await db.Database.ExecuteSqlInterpolatedAsync(sql);
            Assert.Equal("report_sources_changed", (await Assert.ThrowsAsync<ExamReportStore.Conflict>(() =>
                service.PublishAsync(teacher, pending, ct))).Message);
        }
        await RejectChange($"UPDATE student_exam SET score=90 WHERE id={exam}");
        await RejectChange($"UPDATE student_exam SET pages=ARRAY[{other},{page}] WHERE id={exam}");
        const string marks = """{"version":1,"marks":[],"private":"secret"}""";
        await RejectChange($"""
            INSERT INTO student_exam_annotation(student_id,exam_id,position,page_id,document_json,edit_token,updated_by,updated_at)
            VALUES('learner',{exam},1,{other},{marks}::jsonb,{Guid.NewGuid()},{Guid.NewGuid()},now())
            """);
        var request = await Request();
        Assert.Equal(403, (await Assert.ThrowsAsync<ExtractionException>(() => service.PublishAsync(family, request, ct))).Status);
        async Task<ExamPublicationService.Receipt?> Publish(ExamPublicationService.Publish input)
        {
            await using var writer = database.CreateContext();
            try { return await Service(writer).PublishAsync(teacher, input, ct); }
            catch (ExamReportStore.Conflict conflict)
            {
                Assert.Equal("report_publication_changed", conflict.Message);
                return null;
            }
        }
        var rival = request with { RequestKey = Guid.NewGuid() };
        var receipts = await Task.WhenAll(Publish(request), Publish(rival));
        var receipt = Assert.Single(receipts.OfType<ExamPublicationService.Receipt>());
        var winner = receipts[0] == null ? rival : request;
        Assert.Equal(receipt, await service.PublishAsync(teacher, winner, ct));
        await Assert.ThrowsAsync<ExamReportStore.Conflict>(() =>
            service.PublishAsync(teacher, winner with { ExpectedPublished = 1 }, ct));
        var current = await service.ReadAsync(family, null, ct);
        Assert.False(current.Publication.Stale);
        Assert.Empty(current.Sources.Corrections);
        var output = System.Text.Json.JsonSerializer.Serialize(current.Visible());
        Assert.DoesNotContain("ScoreToken", output);
        Assert.DoesNotContain("AnnotationVersion", output);
        Assert.DoesNotContain("ReviewVersion", output);
        Assert.DoesNotContain("secret", output);
        Assert.DoesNotContain("Private reason", output);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE student_exam SET score=95 WHERE id={exam}");
        await store.SaveDraftAsync(teacher, new(1, Guid.NewGuid(), 1, "Replacement", "Review"), ct);
        var next = await Request();
        Assert.Equal(1, next.ExpectedPublished);
        await Assert.ThrowsAsync<ExamReportStore.Conflict>(() =>
            service.PublishAsync(teacher, next with { ExpectedPublished = null }, ct));
        await service.PublishAsync(teacher, next, ct);
        Assert.Equal(new[] { 2, 1 }, (await service.HistoryAsync(family, ct)).Select(r => r.Revision));
        var old = await service.ReadAsync(family, 1, ct);
        Assert.True(old.Publication.Stale);
        Assert.Equal(90, old.Sources.Score.Earned);
        Assert.Equal(other, old.Sources.Originals[0].Id);
        Assert.Equal(95, (await service.ReadAsync(family, null, ct)).Sources.Score.Earned);
        await Assert.ThrowsAsync<ExtractionException>(() => service.ReadAsync(family with { Subject = 3 }, 1, ct));
        await Assert.ThrowsAsync<ExtractionException>(() => service.ReadAsync(family with { Student = "other" }, 1, ct));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE student_exam SET pages=ARRAY[{other}] WHERE id={exam}");
        Assert.Empty(await service.HistoryAsync(family, ct));
        Assert.Equal("report_evidence_removed", (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReadAsync(family, 1, ct))).Code);
    }

    [Fact]
    public async Task OnlyConfirmedAnswersAreFrozenAndTheirRemovalRevokesHistory()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var exam = Guid.NewGuid();
        var page = Guid.NewGuid();
        var item = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES('learner',{page},'one','image/jpeg',10,200,300);
            INSERT INTO student_exam(student_id,id,pages,subject,admission_hash)
            VALUES('learner',{exam},ARRAY[{page}],2,'saved');
            INSERT INTO mistake_item(id,student_id,subject,grade,source_exam_id,source_upload_id,source_regions,
                review_status,created_at,source_kind,content)
            VALUES({item},'learner',2,7,{exam},'source','[]'::jsonb,1,now(),'legacy',
                jsonb_build_object('version',1,'images','[]'::jsonb,'statement','Question','referenceAnswer','A'))
            """);
        var ct = CancellationToken.None;
        var teacher = new ExamReportStore.Access("learner", exam, 2, "teacher", true);
        var service = Service(db);
        await new ExamReportStore(db).SaveDraftAsync(teacher, new(0, Guid.NewGuid(), 1, "# Review", "Review"), ct);
        var first = await service.PreviewAsync(teacher, ct);
        Assert.Empty(first.Sources.Corrections);
        var input = new ExamPublicationService.Publish(1, null, first.Fingerprint, Guid.NewGuid());
        Assert.Equal("report_review_incomplete", (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.PublishAsync(teacher, input, ct))).Code);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE mistake_item SET review_status=2 WHERE id={item}");
        await Assert.ThrowsAsync<ExamReportStore.Conflict>(() => service.PublishAsync(teacher, input, ct));
        var second = await service.PreviewAsync(teacher, ct);
        await service.PublishAsync(teacher, input with { Fingerprint = second.Fingerprint }, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE mistake_item SET content=content || jsonb_build_object('referenceAnswer','B') WHERE id={item}
            """);
        var published = await service.ReadAsync(teacher, 1, ct);
        Assert.True(published.Publication.Stale);
        Assert.Equal("A", Assert.Single(published.Sources.Corrections).Answer);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM mistake_item WHERE id={item}");
        await Assert.ThrowsAsync<ExtractionException>(() => service.ReadAsync(teacher, 1, ct));
    }

    [Fact]
    public async Task UpgradePreservesPaperAndDraftHistoryAsync()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261220110000_ExamSectionScores");
        var exam = Guid.NewGuid();
        var page = Guid.NewGuid();
        var token = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,score,score_token,admission_hash)
            VALUES('learner',{exam},ARRAY[{page}],2,58,{token},'saved')
            """);
        Assert.Equal(52, (await DatabaseInitializer.UpgradeToTargetAsync(db)).ToVersion);
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(SELECT FROM student_exam WHERE student_id='learner' AND id={exam}
                AND pages[1]={page} AND score=58 AND score_token={token}) AS "Value"
            """).SingleAsync());

        var store = new ExamReportStore(db);
        var scope = new ExamReportStore.Access("learner", exam, 2, "teacher-a", true);
        var edit = new ExamReportStore.Edit(0, Guid.NewGuid(), 1,
            "# 观察 🧪\r\n\r\n| 题号 | 计算 |\n|---|---|\n| 3 | ₂ + ² |\n", "Initial analysis");
        var ct = CancellationToken.None;
        var first = await store.SaveDraftAsync(scope, edit, ct);
        Assert.Equal(1, first.Number);
        Assert.Equal(edit.Body, first.Body);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(edit.Body))), first.Digest);
        var second = await store.SaveDraftAsync(scope,
            edit with { ExpectedRevision = 1, RequestKey = Guid.NewGuid(), Body = "## New section" }, ct);
        Assert.Equal(2, second.Number);
        Assert.Equal(first.ReportId, second.ReportId);
        Assert.Equal(first, await store.ReadDraftAsync(scope, 1, ct));
        Assert.Equal(second, await store.ReadDraftAsync(scope, null, ct));
        Assert.Equal(first, await store.SaveDraftAsync(scope, edit, ct));
        var conflict = await Assert.ThrowsAsync<ExamReportStore.Conflict>(() =>
            store.SaveDraftAsync(scope, edit with { Reason = "Changed" }, ct));
        Assert.Equal("report_request_key_reused", conflict.Message);
        Assert.Equal(2, conflict.CurrentRevision);
        Assert.Null(await store.ReadDraftAsync(scope with { Student = "other" }, null, ct));
        Assert.Null(await store.ReadDraftAsync(scope with { Subject = 1 }, null, ct));
        Assert.Equal(404, (await Assert.ThrowsAsync<ExtractionException>(() =>
            store.SaveDraftAsync(scope with { Subject = 1 }, edit, ct))).Status);
        var learner = scope with { CanEdit = false };
        Assert.Equal(403, (await Assert.ThrowsAsync<ExtractionException>(() => store.ReadDraftAsync(learner, 1, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ExtractionException>(() => store.SaveDraftAsync(learner, edit, ct))).Status);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE student_exam SET subject=3 WHERE id={exam}");
        var changed = scope with { Subject = 3 };
        Assert.Null(await store.ReadDraftAsync(scope, null, ct));
        Assert.Null(await store.ReadDraftAsync(changed, 1, ct));
        var reuse = await Assert.ThrowsAsync<ExamReportStore.Conflict>(() =>
            store.SaveDraftAsync(changed, edit with { ExpectedRevision = 2 }, ct));
        Assert.Equal("report_request_key_reused", reuse.Message);
    }

    [Fact]
    public async Task IndependentWritersCannotOverwriteTheSameBaseAsync()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO student_exam(student_id,id,pages,subject,admission_hash)
            VALUES('learner',{id},ARRAY[]::uuid[],2,'saved')
            """);
        async Task<int> SaveAsync(int expected, string actor)
        {
            await using var writer = database.CreateContext();
            try
            {
                var saved = await new ExamReportStore(writer).SaveDraftAsync(new("learner", id, 2, actor, true),
                    new(expected, Guid.NewGuid(), 1, "Draft " + actor, "Edit"), CancellationToken.None);
                return saved.Number;
            }
            catch (ExamReportStore.Conflict conflict)
            {
                Assert.Equal(expected + 1, conflict.CurrentRevision);
                return -1;
            }
        }
        foreach (int current in new[] { 0, 1 })
        {
            var attempts = await Task.WhenAll(SaveAsync(current, "first"), SaveAsync(current, "second"));
            Assert.Equal(new[] { -1, current + 1 }, attempts.Order());
        }
        Assert.Equal(2, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM exam_report_revision").SingleAsync());
    }
}
