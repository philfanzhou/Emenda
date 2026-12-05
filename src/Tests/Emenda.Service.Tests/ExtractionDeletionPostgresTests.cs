using System.Security.Cryptography;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Domain.Models;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Layout;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;

namespace Emenda.Service.Tests;

public sealed class ExtractionDeletionPostgresTests
{
    private static readonly ExtractionAccess Caller = new("synthetic-school", "synthetic-teacher");
    private static readonly ExtractionAccess Admin = new("admin", "synthetic-admin", true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DeletesJobAndUnconfirmedResultsButKeepsConfirmedAnalysisAndSharedReferences(bool allConfirmed, bool rejected)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, new(2));
        var upload = new ExtractionUpload("student", 4, "worksheet", [Image(1)]);
        var staged = await service.SubmitAsync(Caller, upload);
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(Caller, staged.Id);
        Assert.Equal("Succeeded", job.Status);
        Assert.Equal(2, job.Questions.Count);
        var first = job.Questions[0];
        var second = job.Questions[1];
        var firstId = first.ItemId!.Value;
        var secondId = second.ItemId!.Value;
        var original = Assert.Single(job.Sources).Path;
        var preview = AnalysisPreview.ForWorksheet([1L]).ObjectPath(job.Id, job.Sources[0].Sha256, job.Sources[0].ContentType);
        // Simulate a legacy private preview retained by a job created before original transport.
        await database.Files.UploadAsync(Image(1).Content, preview.Split('/')[^1], "image/png", OssBucket.Mistakes,
            string.Join('/', preview.Split('/').Skip(1).SkipLast(1)));
        var supplement = await service.RequestSupplementAsync(Caller, job.Id, first.Question.Id,
            new(Guid.NewGuid(), job.Version, firstId, "Continue with a synthetic page"));
        var addition = await service.AppendSupplementAsync(Caller, job.Id, first.Question.Id, supplement.Id,
            new(Guid.NewGuid(), supplement.Version, firstId, [Image(2), Image(3)]));
        var supplementPath = addition.Sources[0].Path;
        var orphanSupplement = addition.Sources[1].Path;
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync(i => i.Id == firstId);
            item.ReviewStatus = (int)ReviewStatus.Confirmed;
            item.QuestionId = "catalog-retained";
            item.ReviewerId = "synthetic-reviewer";
            item.RootCause = "Retained explanation";
            MistakeSource.SetAnalysis(item, null); // simulate pre-backfill analysis still available in the current revision
            if (allConfirmed || rejected)
                (await db.MistakeItems.SingleAsync(i => i.Id == secondId)).ReviewStatus =
                    (int)(allConfirmed ? ReviewStatus.Confirmed : ReviewStatus.Rejected);
            await db.SaveChangesAsync();
        }
        var confirmedPath = Assert.Single(first.Images).Path;
        var otherPath = Assert.Single(second.Images).Path;
        database.Oss.Setup(o => o.DeleteExtractionOriginalAsync(original)).ReturnsAsync(false);
        Assert.Equal(404, (await Assert.ThrowsAsync<ExtractionException>(() => service.DeleteAsync(Caller, job.Id))).Status);
        var receipt = await service.DeleteAsync(Admin, job.Id);
        Assert.Equal(allConfirmed ? 0 : 1, receipt.DeletedMistakes);
        Assert.Equal(allConfirmed ? 2 : 1, receipt.RetainedConfirmed);
        Assert.Equal(allConfirmed ? 4 : 5, receipt.PendingObjects); // includes the private analysis preview
        Assert.Equal("Pending", receipt.Status);
        Assert.Equal(receipt, await service.DeleteAsync(Admin, job.Id));
        Assert.Equal(404, (await Assert.ThrowsAsync<ExtractionException>(() => service.GetAsync(Admin, job.Id))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ExtractionException>(() => service.AdoptProposalAsync(Admin, job.Id, Guid.NewGuid(),
            new(Guid.NewGuid(), job.Version)))).Status);
        Assert.Empty(await service.ListAsync(Admin, "student"));

        await service.RunCleanupAsync();
        var failed = await service.GetDeletionAsync(Admin, job.Id);
        Assert.Equal("Failed", failed.Status);
        Assert.Equal(1, failed.PendingObjects);
        Assert.True(await database.Files.ObjectExistsAsync(confirmedPath));
        Assert.False(await database.Files.ObjectExistsAsync(supplementPath));
        Assert.False(await database.Files.ObjectExistsAsync(orphanSupplement));
        Assert.False(await database.Files.ObjectExistsAsync(preview));
        Assert.Equal(allConfirmed, await database.Files.ObjectExistsAsync(otherPath));
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync(i => i.Id == firstId);
            Assert.Equal("synthetic-reviewer", item.ReviewerId);
            Assert.Equal("Retained explanation", item.RootCause);
            Assert.Equal("catalog-retained", item.QuestionId);
            Assert.Equal(confirmedPath, Assert.Single(item.SourceRegions).SourceImagePath);
            using var analysis = JsonDocument.Parse(MistakeSource.Analysis(item)!);
            Assert.Equal("Synthetic question 1", analysis.RootElement.GetProperty("statement").GetString());
            Assert.Equal("3", analysis.RootElement.GetProperty("studentAnswer").GetString());
            Assert.Equal("2", analysis.RootElement.GetProperty("referenceAnswer").GetString());
            Assert.True(await db.ProcessLogs.AnyAsync(i => i.MistakeItemId == firstId));
            Assert.Equal(allConfirmed, await db.ProcessLogs.AnyAsync(i => i.MistakeItemId == secondId));
            Assert.Empty(await db.ExtractionQuestions.ToListAsync());
            Assert.Empty(await db.ExtractionRevisions.ToListAsync());
            Assert.Empty(await db.ExtractionSupplements.ToListAsync());
        }
        database.Oss.Setup(o => o.DeleteExtractionOriginalAsync(original)).Returns(() => database.Oss.Object.DeleteIfExistsAsync(original));
        var requeued = await service.DeleteAsync(Admin, job.Id);
        Assert.Equal(receipt.DeletedAt, requeued.DeletedAt);
        Assert.Equal("Pending", requeued.Status);
        await service.RunCleanupAsync();
        Assert.False(await database.Files.ObjectExistsAsync(original));
        Assert.Equal("Completed", (await service.GetDeletionAsync(Admin, job.Id)).Status);
        var replacement = await service.SubmitAsync(Caller, upload with { SourceKey = "changed-key", Grade = 7 });
        Assert.NotEqual(job.Id, replacement.Id);
        Assert.Equal("source_conflict", (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.SubmitAsync(Caller, upload with { Grade = 7 }))).Code);
        Assert.Equal("source_conflict", (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.SubmitAsync(Caller, upload with { Images = [Image(9)] }))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedAndZeroMistakeJobsCanBePurged(bool fail)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, new(fail ? -1 : 0));
        var job = await service.SubmitImagesAsync(Caller, "student", [Image(1)]);
        await service.RunQueuedAsync(default);
        Assert.Equal(fail ? "Failed" : "Succeeded", (await service.GetAsync(Caller, job.Id)).Status);
        var receipt = await service.DeleteAsync(Admin, job.Id);
        Assert.Equal(0, receipt.DeletedMistakes);
        Assert.Equal(0, receipt.RetainedConfirmed);
        await service.RunCleanupAsync();
        Assert.False(await database.Files.ObjectExistsAsync(Assert.Single(job.Sources).Path));
        Assert.Equal("Completed", (await service.GetDeletionAsync(Admin, job.Id)).Status);
    }

    [Fact]
    public async Task StartupCleanupPurgesOnlyFinishedReviewsAndKeepsConfirmedCrops()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        async Task<ExtractionJobView> Analyze(int photo, int mistakes)
        {
            var worker = Service(database, new(mistakes));
            var upload = await worker.SubmitImagesAsync(Caller, "student", [Image(photo)]);
            await worker.RunQueuedAsync(default);
            return await worker.GetAsync(Caller, upload.Id);
        }

        var mixed = await Analyze(1, 2);
        var empty = await Analyze(2, 0);
        var removed = await Analyze(3, 1);
        var partial = await Analyze(4, 2);
        var legacy = await Analyze(5, 1);
        var failed = await Analyze(6, -1);
        var service = Service(database, new(1));
        var queued = await service.SubmitImagesAsync(Caller, "student", [Image(7)]);
        var withdrawn = Assert.Single(removed.Questions);
        await service.RemoveMistakeAsync(Caller, removed.Id, withdrawn.Question.Id,
            new(removed.Version, withdrawn.ItemId!.Value, (int)ReviewStatus.PendingReview));
        await using var db = database.CreateContext();
        var confirmed = mixed.Questions[0];
        var rejected = mixed.Questions[1];
        foreach (var question in new[] { confirmed, partial.Questions[0] })
            (await db.MistakeItems.SingleAsync(i => i.Id == question.ItemId)).ReviewStatus = (int)ReviewStatus.Confirmed;
        var returned = await db.MistakeItems.SingleAsync(i => i.Id == rejected.ItemId);
        returned.ReviewStatus = (int)ReviewStatus.Rejected;
        returned.ReviewedAt = DateTimeOffset.UtcNow;
        (await db.MistakeItems.SingleAsync(i => i.Id == legacy.Questions[0].ItemId)).ReviewStatus = (int)ReviewStatus.Rejected;
        await db.SaveChangesAsync();

        var batch = await service.FindStartupCleanupJobsAsync(default);
        var sweeps = await Task.WhenAll(service.CleanStartupJobsAsync(batch, default),
            service.CleanStartupJobsAsync(batch, default));
        Assert.All(sweeps, retries => Assert.Empty(retries));
        Assert.Equal(new[] { mixed.Id, empty.Id, removed.Id }.Order(),
            (await db.ExtractionDeletions.Select(d => d.JobId).ToListAsync()).Order());
        Assert.Equal(new[] { partial.Id, legacy.Id, failed.Id, queued.Id }.Order(),
            (await db.ExtractionJobs.Select(j => j.Id).ToListAsync()).Order());
        await service.RunCleanupAsync();
        Assert.False(await database.Files.ObjectExistsAsync(Assert.Single(mixed.Sources).Path));
        Assert.False(await database.Files.ObjectExistsAsync(Assert.Single(rejected.Images).Path));
        Assert.True(await database.Files.ObjectExistsAsync(Assert.Single(confirmed.Images).Path));
        Assert.True(await db.MistakeItems.AnyAsync(i => i.Id == confirmed.ItemId));
    }

    [Fact]
    public async Task StartupCleanupRetriesOnlyFailedJobsAndRechecksLatestReviewState()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, new(1));
        var upload = await service.SubmitImagesAsync(Caller, "student", [Image(1)]);
        await service.RunQueuedAsync(default);
        var reviewed = await service.GetAsync(Caller, upload.Id);
        await using var db = database.CreateContext();
        var item = await db.MistakeItems.SingleAsync();
        item.ReviewStatus = (int)ReviewStatus.Confirmed;
        await db.SaveChangesAsync();

        var worker = Service(database, new(0));
        var old = await worker.SubmitImagesAsync(Caller, "student", [Image(2)]);
        await worker.RunQueuedAsync(default);
        var batch = await service.FindStartupCleanupJobsAsync(default);
        Assert.Equal(2, batch.Count);
        var recent = await worker.SubmitImagesAsync(Caller, "student", [Image(3)]);
        await worker.RunQueuedAsync(default);
        item.ReviewStatus = (int)ReviewStatus.PendingReview;
        await db.SaveChangesAsync();
        database.Oss.Setup(o => o.ListExtractionObjectsAsync(old.Id)).ThrowsAsync(new IOException("temporary outage"));
        var retries = await service.CleanStartupJobsAsync(batch, default);
        Assert.Equal(old.Id, Assert.Single(retries).Id);
        Assert.Empty(await db.ExtractionDeletions.ToListAsync());

        database.Oss.Setup(o => o.ListExtractionObjectsAsync(old.Id)).Returns(() => database.Files.ListExtractionObjectsAsync(old.Id));
        Assert.Empty(await service.CleanStartupJobsAsync(retries, default));
        Assert.Equal(old.Id, (await db.ExtractionDeletions.SingleAsync()).JobId);
        Assert.Equal(new[] { reviewed.Id, recent.Id }.Order(),
            (await db.ExtractionJobs.Select(j => j.Id).ToListAsync()).Order());
    }

    [Fact]
    public async Task WorkerCleansExistingUploadsBeforeAnalyzingItsFirstQueuedUpload()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, new(0));
        var finished = await service.SubmitImagesAsync(Caller, "student", [Image(1)]);
        await service.RunQueuedAsync(default);
        var queued = await service.SubmitImagesAsync(Caller, "student", [Image(2)]);

        var firstAnalysis = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerService = Service(database, new(0, async () =>
        {
            await using var db = database.CreateContext();
            firstAnalysis.TrySetResult(await db.ExtractionDeletions.AnyAsync(d => d.JobId == finished.Id));
        }));
        using var services = new ServiceCollection().AddSingleton(workerService).BuildServiceProvider();
        using var worker = new ExtractionHostedService(services, NullLogger<ExtractionHostedService>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StartAsync(deadline.Token);
        try
        {
            Assert.True(await firstAnalysis.Task.WaitAsync(deadline.Token));
            // A second worker cycle must leave the newly analyzed zero-result upload available.
            var next = await service.SubmitImagesAsync(Caller, "student", [Image(3)]);
            while ((await service.GetAsync(Caller, next.Id, deadline.Token)).Status != "Succeeded")
                await Task.Delay(50, deadline.Token);
            Assert.Equal("Succeeded", (await service.GetAsync(Caller, queued.Id, deadline.Token)).Status);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task LostStagingPutResponseDoesNotLeaveOriginalsOutsideCleanup()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        database.FailAfterPut = true;
        var service = Service(database, new(0));
        var upload = new ExtractionUpload("student", 4, "interrupted", [Image(1)]);
        await Assert.ThrowsAsync<IOException>(() => service.SubmitAsync(Caller, upload));
        var staged = Assert.Single(await service.ListAsync(Caller, "student"));
        Assert.Equal("Staging", staged.Status);
        var path = Assert.Single(staged.Sources).Path;
        Assert.True(await database.Files.ObjectExistsAsync(path));
        var receipt = await service.DeleteAsync(Admin, staged.Id);
        Assert.Equal(1, receipt.PendingObjects);
        await service.RunCleanupAsync();
        Assert.False(await database.Files.ObjectExistsAsync(path));
        Assert.Equal("Completed", (await service.GetDeletionAsync(Admin, staged.Id)).Status);
        Assert.Equal("job_deleted", (await Assert.ThrowsAsync<ExtractionException>(() => service.SubmitAsync(Caller, upload))).Code);
    }

    [Fact]
    public async Task ExactV21LegacyDigestReplaysLiveJobAndAllowsReuploadAfterDeletion()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(WorksheetAnalysisSchema.Migration);
        var id = Guid.NewGuid();
        var image = Image(1);
        var sha = Convert.ToHexStringLower(SHA256.HashData(image.Content));
        var identity = new { image.ContentType, Hash = sha };
        var legacyHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { StudentId = "student", Grade = 6, Images = new[] { identity, identity } }, Json)));
        var sourceId = Guid.NewGuid();
        var path = $"mistakes/extractions/{id:N}/originals/{sourceId:N}.png";
        var manifest = JsonSerializer.Serialize(new[] { new ExtractionSource(sourceId, path, "image/png", image.Content.Length, sha, 20, 10, null) }, Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_job (id, caller, student_id, source_key, grade, payload_hash, status, sources_json, created_at, updated_at)
            VALUES ({id},'caller:synthetic-school','student','legacy',6,{legacyHash},'Failed',{manifest}::jsonb,now(),now())
            """);
        var upgrade = await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal(21, upgrade.FromVersion);
        Assert.Equal(33, upgrade.ToVersion);
        Assert.False(db.Database.HasPendingModelChanges());
        var service = Service(database, new(0));
        Assert.Equal(id, (await service.SubmitAsync(Caller, new("student", 6, "legacy", [image, image]))).Id);
        Assert.Equal(id, (await service.SubmitImagesAsync(Caller, "student", [image, image])).Id);
        await service.DeleteAsync(Admin, id);
        var replacement = await service.SubmitImagesAsync(Caller, "student", [image, image]);
        Assert.NotEqual(id, replacement.Id);
        Assert.Equal(replacement.Id, (await service.SubmitImagesAsync(Caller, "student", [image, image])).Id);
        Assert.NotEqual(id, (await service.SubmitImagesAsync(Caller, "student", [image])).Id);
        var other = await service.SubmitImagesAsync(Caller, "different-student", [image, image]);
        Assert.Null((await db.ExtractionJobs.SingleAsync(j => j.Id == other.Id)).Grade);
        var guard = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM extraction_job WHERE id={other.Id}"));
        Assert.Equal(PostgresErrorCodes.RaiseException, guard.SqlState);
        var truncate = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("TRUNCATE extraction_deletion"));
        Assert.Equal(PostgresErrorCodes.RaiseException, truncate.SqlState);
    }

    [Fact]
    public async Task ConcurrentReuploadsOfDeletedPhotosCreateOneNewAnalysis()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, new(1));
        var images = Enumerable.Range(1, 13).Select(Image).ToList();
        var old = await service.SubmitImagesAsync(Caller, "student", images);
        await service.DeleteAsync(Admin, old.Id);

        var uploads = await Task.WhenAll(service.SubmitImagesAsync(Caller, "student", images),
            service.SubmitImagesAsync(Caller, "student", images));
        var replacement = uploads[0];
        Assert.NotEqual(old.Id, replacement.Id);
        Assert.Equal(replacement.Id, uploads[1].Id);
        Assert.Equal(13, replacement.Sources.Count);
        await service.RunCleanupAsync();
        Assert.Equal("Completed", (await service.GetDeletionAsync(Admin, old.Id)).Status);
        await service.RunQueuedAsync(default);
        Assert.Equal("Succeeded", (await service.GetAsync(Caller, replacement.Id)).Status);
        Assert.Equal(replacement.Id, Assert.Single(await service.ListAsync(Caller, "student")).Id);
    }

    [Fact]
    public async Task OldWorkerCannotPublishAfterJobDisappears()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var service = Service(database, new(1, async () => { started.SetResult(); await release.Task.WaitAsync(stop.Token); }));
        var job = await service.SubmitImagesAsync(Caller, "student", [Image(1)], stop.Token);
        var worker = service.RunQueuedAsync(stop.Token);
        try
        {
            await started.Task.WaitAsync(stop.Token);
            await service.DeleteAsync(Admin, job.Id, stop.Token);
            await service.RunCleanupAsync(stop.Token);
        }
        finally { release.TrySetResult(); await worker.WaitAsync(stop.Token); }
        await using var db = database.CreateContext();
        Assert.False(await db.MistakeItems.AnyAsync(stop.Token));
        Assert.False(await db.ExtractionRevisions.AnyAsync(stop.Token));
        Assert.Equal("Completed", (await service.GetDeletionAsync(Admin, job.Id, stop.Token)).Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RetainedCropRemainsReadableWithOwnerAuthorization(bool legacyCrop, bool oldReceipt)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var service = Service(database, new(1));
        var staged = await service.SubmitAsync(Caller, new("student", 4, "archive-files", [Image(1)]));
        await service.RunQueuedAsync(default);
        var job = await service.GetAsync(Caller, staged.Id);
        var question = Assert.Single(job.Questions);
        var itemId = question.ItemId!.Value;
        var crop = Assert.Single(question.Images);
        var expectedCrop = (await service.ReadCropAsync(Caller, job.Id, question.Question.Id, job.Version, 0)).Bytes;
        await using (var db = database.CreateContext())
        {
            var item = await db.MistakeItems.SingleAsync(i => i.Id == itemId);
            if (legacyCrop)
            {
                var path = $"mistakes/extractions/{job.Id:N}/versions/{Guid.NewGuid():N}/{question.Question.Id:N}/0-{crop.Sha256[..16]}.png";
                await database.Files.UploadAsync(expectedCrop, path.Split('/')[^1], "image/png", OssBucket.Mistakes,
                    path["mistakes/".Length..path.LastIndexOf('/')]);
                db.ExtractionObjects.Add(new() { Path = path, JobId = job.Id, Pending = false });
                await db.SaveChangesAsync();
                var current = await db.ExtractionRevisions.SingleAsync(r => r.JobId == job.Id && r.Version == job.Version);
                db.ExtractionRevisions.Add(new() { JobId = job.Id, Version = job.Version + 1, RequestKey = Guid.NewGuid(),
                    PayloadHash = current.PayloadHash, SnapshotJson = current.SnapshotJson.Replace(crop.Path, path),
                    Actor = "legacy-fixture", Reason = "Historical crop format", Model = current.Model, CreatedAt = DateTimeOffset.UtcNow });
                (await db.ExtractionJobs.SingleAsync(j => j.Id == job.Id)).Version++;
                item.SourceRegions.Single().SourceImagePath = path;
            }
            item.ReviewStatus = (int)ReviewStatus.Confirmed;
            await db.SaveChangesAsync();
        }
        await service.DeleteAsync(Admin, job.Id);
        await service.RunCleanupAsync();
        if (oldReceipt)
        {
            await using var db = database.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE mistake_item SET source_detail=source_detail-'retainedFiles' WHERE id={itemId}");
        }
        Assert.Equal(expectedCrop, (await service.ReadRetainedCropAsync(Caller, itemId, 0, null, default)).Bytes);
        Assert.Equal(404, (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReadRetainedCropAsync(new("other", "other"), itemId, 0, null, default))).Status);
        using var root = new ExtractionHostFixture(database.Connection, callerName: Caller.Caller);
        using var factory = root.WithWebHostBuilder(builder => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder,
            services => Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IOssService>(services, database.Oss.Object)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", ExtractionHostFixture.CallerKey);
        var route = $"/api/intake/extractions/retained/{itemId}/images/0";
        using var response = await client.GetAsync(route);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedCrop, await response.Content.ReadAsByteArrayAsync());
        await using (var db = database.CreateContext())
        {
            var path = (await db.MistakeItems.SingleAsync(i => i.Id == itemId)).SourceRegions.Single().SourceImagePath;
            await database.Files.UploadAsync(Image(9).Content, path.Split('/')[^1], "image/png", OssBucket.Mistakes,
                path["mistakes/".Length..path.LastIndexOf('/')]);
        }
        Assert.Equal(503, (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReadRetainedCropAsync(Caller, itemId, 0, null, default))).Status);
    }


    [Fact]
    public async Task StudentOriginals_RetryAndSupplementUseExactJobHold_ConfirmedCropSurvivesRelease()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var student = new Mock<IStudentOriginals>(MockBehavior.Strict);
        var originals = new Dictionary<Guid, byte[]>();
        var jobId = Guid.Empty;
        var corrupted = true;
        var releaseUnavailable = true;
        student.Setup(s => s.Enrolled("student")).Returns(true);
        student.Setup(s => s.AttachAsync("student", It.IsAny<Guid>(), It.IsAny<ExtractionSource>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid job, ExtractionSource source, byte[] bytes, CancellationToken _) => {
                if (jobId == Guid.Empty) jobId = job;
                Assert.Equal(jobId, job);
                var image = new Guid(SHA256.HashData(bytes).AsSpan(0,16));
                originals[image] = bytes; return Task.FromResult(image);
            });
        student.Setup(s => s.ReadAsync("student", It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<ExtractionSource>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid job, Guid image, ExtractionSource _, CancellationToken _) => {
                Assert.Equal(jobId, job); return Task.FromResult(corrupted ? new byte[] {1} : originals[image]);
            });
        student.Setup(s => s.ReleaseAsync("student", It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid job, Guid image, CancellationToken _) => {
                Assert.Equal(jobId, job);
                if (releaseUnavailable) throw new IOException("temporary release failure");
                Assert.True(originals.Remove(image)); return Task.CompletedTask;
            });
        var service = new ExtractionService(new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options,
            database.Oss.Object, new Analyzer(1), new LayoutClient(), Options.Create(new ExtractionOptions {Enabled=true}), NullLogger<ExtractionService>.Instance, student.Object);
        var png = Image(4);
        await Assert.ThrowsAsync<ExtractionException>(() => service.SubmitImagesAsync(Caller, "student", [png]));
        Assert.Equal("Staging", (await service.GetAsync(Caller, jobId)).Status);
        var unknown = await Assert.ThrowsAsync<ExtractionException>(() => service.DeleteAsync(Admin,jobId));
        Assert.Equal("original_attach_pending",unknown.Code);
        corrupted = false;
        var job = await service.SubmitImagesAsync(Caller,"student",[png]);
        Assert.Equal(jobId,job.Id);
        var source = Assert.Single(job.Sources);
        Assert.Equal(png.Content,(await service.ReadSourceAsync(Caller,jobId,source.Id)).Bytes);
        Assert.Equal("image/jpeg",(await service.ReadSourceAsync(Caller,jobId,source.Id,"thumbnail")).ContentType);
        await Assert.ThrowsAsync<ExtractionException>(() => service.ReadSourceAsync(new("another","another"),jobId,source.Id));
        Assert.Empty(await database.Files.ListExtractionObjectsAsync(jobId));
        await service.RunQueuedAsync(default);
        job = await service.GetAsync(Caller,jobId);
        var q = Assert.Single(job.Questions); var item = q.ItemId!.Value;
        var supp = await service.RequestSupplementAsync(Caller,jobId,q.Question.Id,new(Guid.NewGuid(),job.Version,item,"more"));
        var added = await service.AppendSupplementAsync(Caller,jobId,q.Question.Id,supp.Id,new(Guid.NewGuid(),supp.Version,item,[png,Image(5)]));
        Assert.Equal(2,added.Sources.Count); Assert.Equal(2,originals.Count);
        var crop = await service.ReadCropAsync(Caller,jobId,q.Question.Id,added.Version,0);
        await using (var db=database.CreateContext()) {
            var row=await db.MistakeItems.SingleAsync(i => i.Id==item); row.ReviewStatus=(int)ReviewStatus.Confirmed;
            row.ReviewerId="reviewer"; row.RootCause="confirmed"; await db.SaveChangesAsync();
        }
        await service.DeleteAsync(Admin,jobId); await service.RunCleanupAsync();
        Assert.Equal("Failed", (await service.GetDeletionAsync(Admin,jobId)).Status);
        releaseUnavailable = false;
        await service.DeleteAsync(Admin,jobId); await service.RunCleanupAsync();
        Assert.Equal("Completed", (await service.GetDeletionAsync(Admin,jobId)).Status);
        Assert.Empty(originals);
        Assert.Equal(crop.Bytes, (await service.ReadRetainedCropAsync(Caller, item, 0, null, default)).Bytes);
        database.Oss.Verify(o => o.DeleteExtractionOriginalAsync(It.IsAny<string>()),Times.Never);

        // A malformed retained row must never read or write another service's cached variant.
        const string foreign = "uploads/originals/other/foreign.png";
        await using (var db=database.CreateContext()) {
            var retained=await db.MistakeItems.SingleAsync(i => i.Id==item);
            retained.SourceRegions.Single().SourceImagePath=foreign; await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ExtractionException>(() => service.ReadRetainedCropAsync(Caller,item,0,"small",default));
        database.Oss.Verify(o => o.ObjectExistsAsync(It.Is<string>(p => p.StartsWith("uploads/"))),Times.Never);
    }

    private static ExtractionService Service(PostgresTestDatabase db, Analyzer analyzer) => new(
        new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(db.Connection).Options, db.Oss.Object, analyzer,
        new LayoutClient(), Options.Create(new ExtractionOptions { Enabled = true }), NullLogger<ExtractionService>.Instance);

    private static ExtractionImage Image(int n)
    {
        using var image = new ImageMagick.MagickImage(ExtractionTestImages.Png());
        image.Resize(20, 10);
        image.Colorize(new ImageMagick.MagickColor((byte)(n * 23), 40, 80), new ImageMagick.Percentage(100));
        return new() { ContentType = "image/png", Content = image.ToByteArray(ImageMagick.MagickFormat.Png) };
    }

    private sealed class Analyzer(int count, Func<Task>? before = null) : IQuestionAnalysisClient
    {
        public async Task<QuestionAnalysisResult> AnalyzeAsync(QuestionAnalysisRequest request, CancellationToken ct = default)
        {
            if (before is not null) await before();
            if (count == -1) throw new ExtractionException("synthetic_failure");
            return new("synthetic", Enumerable.Range(0, count).Select(index => new ExtractionQuestionDraft
            {
                Subject = 2, Grade = 5, Statement = $"Synthetic question {index + 1}", StudentAnswer = "3", ReferenceAnswer = "2",
                Evidence = "Visible answer 3 differs from 2", Explanation = "Add one and one", Outcome = "incorrect",
                Regions = request.Images.Select(image => new ExtractionRegion(image.SourceId, index / 2.0, 0, (index + 1) / 2.0, 1)).ToList()
            }).ToList());
        }
    }

    private sealed class LayoutClient : ILayoutDetectionClient
    {
        public Task<LayoutDetectionResult> DetectLayoutAsync(LayoutDetectionImage image, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LayoutDetectionResult { RequestId = "synthetic", Width = 20, Height = 10,
                Regions = [new(0, "question", new(0, 0, 1, 1))] });
    }
}
