using Emenda.Database;
using Emenda.Database.Entities;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Service.Tests;

internal static class ExtractionJobFixture
{
    // Historical migration tests must seed only columns present at the migration under test.
    internal static Task InsertJobAsync(MistakeDbContext db, Guid id, string caller, string sources = "[]") =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_job(id, caller, student_id, source_key, grade, payload_hash, version, status, sources_json, created_at, updated_at)
            VALUES ({id}, {caller}, 's', 'worksheet', 4, 'hash', 1, 'Succeeded', {sources}::jsonb, now(), now())
            """);

    internal static Task InsertRevisionAsync(MistakeDbContext db, ExtractionRevisionEntity row) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_revision(job_id, version, request_key, payload_hash, snapshot_json, actor, reason, model, created_at)
            VALUES ({row.JobId}, {row.Version}, {row.RequestKey}, {row.PayloadHash}, {row.SnapshotJson}::jsonb,
                {row.Actor}, {row.Reason}, {row.Model}, {row.CreatedAt})
            """);

    internal static Task InsertReceiptAsync(MistakeDbContext db, Guid job, string ownerHash) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_deletion(job_id, admission_hash, source_binding_hash, owner_hash, deleted_at, deleted_mistakes, retained_confirmed)
            VALUES ({job}, repeat('a',64), repeat('b',64), {ownerHash}, now(), 0, 1)
            """);

    internal static void AddSucceededJob(MistakeDbContext db, Guid id, string caller) => db.ExtractionJobs.Add(new()
    {
        Id = id, Caller = caller, StudentId = "s", SourceKey = "worksheet", PayloadHash = "hash", Version = 1,
        Status = "Succeeded", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    });
}
