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
        Assert.Equal(45, (await DatabaseInitializer.UpgradeToTargetAsync(db)).ToVersion);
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
