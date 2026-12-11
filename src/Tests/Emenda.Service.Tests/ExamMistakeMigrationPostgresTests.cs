using Emenda.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Service.Tests;

public sealed class ExamMistakeMigrationPostgresTests
{
    [Fact]
    public async Task OnlyUnambiguousSameStudentHistoryGetsAnExam()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261211080000_FlatExamImages");
        var unique = Guid.NewGuid();
        var shared = Guid.NewGuid();
        var soleExam = Guid.NewGuid();
        foreach (var (exam, job) in new[] { (soleExam, unique), (Guid.NewGuid(), shared), (Guid.NewGuid(), shared) })
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO student_exam(student_id,id,pages,admission_hash,analysis_job)
                VALUES('learner',{exam},ARRAY[]::uuid[],'saved',{job})
                """);
        foreach (var (student, job) in new[] { ("learner", unique), ("learner", shared), ("another", unique) })
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,review_status,
                    created_at,source_kind,content,source_detail)
                VALUES({Guid.NewGuid()},{student},2,1,{$"extract:{job:N}"},'[]',2,now(),'extraction',jsonb_build_object(),jsonb_build_object('jobId',{job}))
                """);
        Assert.Equal(40, (await DatabaseInitializer.UpgradeToTargetAsync(db)).ToVersion);
        var rows = await db.MistakeItems.ToListAsync();
        Assert.Equal(3, rows.Count);
        var linked = Assert.Single(rows.Where(i => i.SourceExamId.HasValue));
        Assert.Equal(("learner", soleExam, $"extract:{unique:N}"), (linked.StudentId, linked.SourceExamId, linked.SourceUploadId));
    }
}
