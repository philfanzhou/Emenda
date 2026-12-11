using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Service.Intake;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Images;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ImageLayoutPostgresTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FlatExamUpgradeRetainsOldJobReadsAndCleansNestedObjects(bool published)
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261211070000_ImageLayout");
        var raw = database.Files;
        var options = new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options;
        var store = new LayoutObjectStore(options, raw);
        var service = new ExtractionService(options, store, Moq.Mock.Of<IQuestionAnalysisClient>(),
            Moq.Mock.Of<Emenda.Host.Services.Layout.ILayoutDetectionClient>(),
            Microsoft.Extensions.Options.Options.Create(new ExtractionOptions { Enabled = true }), NullLogger<ExtractionService>.Instance);
        const string student = "v38-exam";
        var bytes = ExtractionTestImages.Png();
        var hash = Payload.HashBytes(bytes);
        var page = Payload.Identity($"worksheet:{student}:{hash}");
        var exam = Guid.NewGuid();
        var folder = $"emenda/exam-papers/{Payload.Identity(student):N}/{exam.ToString("N")[..2]}/{exam:N}";
        var flat = $"{folder}/{page:N}.png";
        var nested = $"{folder}/pages/{page:N}.png";
        var old = $"mistakes/worksheets/{Payload.Identity(student):N}/{hash}.png";
        var job = Guid.NewGuid();
        var source = new ExtractionSource(Guid.NewGuid(), nested, "image/png", bytes.Length, hash, 1, 1, null);
        var manifest = Payload.Serialize(new[] { source });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({student},{page},{hash},'image/png',{bytes.Length},1,1);
            INSERT INTO student_exam(student_id,id,pages,admission_hash,analysis_job)
            VALUES({student},{exam},{new[] {page}},'saved',{job});
            INSERT INTO extraction_job(id,caller,student_id,source_key,payload_hash,status,sources_json,created_at,updated_at)
            VALUES({job},'caller:test',{student},'layout','admitted','AwaitingStart',{manifest}::jsonb,now(),now());
            INSERT INTO image_location(handle,target,source,digest,ready,retire,next_attempt)
            VALUES({nested},{nested},{old},{hash},{published},true,now()),({old},{nested},{old},{hash},{published},true,now());
            """);
        await LayoutObjectStore.PutAsync(raw, old, bytes, "image/png");
        if (published) await LayoutObjectStore.PutAsync(raw, nested, bytes, "image/png");
        await LayoutObjectStore.PutAsync(raw, ImageVariants.PathFor(nested, "small"), ImageVariants.Render(bytes)["small"], "image/jpeg");
        await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal(bytes, (await service.ReadSourceAsync(new("test", "teacher"), job, source.Id)).Bytes);
        Assert.Equal(bytes, (await service.ReadPageAsync(student, page, null, default, exam)).Bytes);

        // A conflicting flat image must leave the readable v38 family intact across a retry.
        await LayoutObjectStore.PutAsync(raw, flat, [1, 2], "image/png");
        await DrainAsync();
        Assert.True(await raw.ObjectExistsAsync(ImageVariants.PathFor(nested, "small")));
        Assert.Equal(bytes, (await service.ReadSourceAsync(new("test", "teacher"), job, source.Id)).Bytes);
        await raw.DeleteIfExistsAsync(flat);
        for (var pass = 0; pass < 3; pass++)
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE image_location SET next_attempt=now() WHERE next_attempt IS NOT NULL");
            await DrainAsync();
        }
        Assert.False(await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\" FROM image_location WHERE next_attempt IS NOT NULL").AnyAsync());
        Assert.False(await raw.ObjectExistsAsync(old));
        foreach (var key in ThumbnailHelper.GetAllThumbnailPaths(nested).Prepend(nested)) Assert.False(await raw.ObjectExistsAsync(key));
        foreach (var key in ThumbnailHelper.GetAllThumbnailPaths(flat).Prepend(flat)) Assert.True(await raw.ObjectExistsAsync(key));
        Assert.Equal(bytes, (await service.ReadSourceAsync(new("test", "teacher"), job, source.Id)).Bytes);
        Assert.Equal(ImageVariants.Render(bytes)["small"],
            (await service.ReadSourceAsync(new("test", "teacher"), job, source.Id, "small")).Bytes);

        async Task DrainAsync()
        {
            for (var i = 0; i < 20; i++)
                if (!await ImageRelocationWorker.RunOnceAsync(db, raw, NullLogger.Instance, default)) return;
            Assert.Fail("Relocation queue did not become idle.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskRemovalWaitsForReusableReceiptOrNewArchive(bool archive)
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var options = new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options;
        var raw = database.Files;
        var store = new LayoutObjectStore(options, raw);
        var service = new ExtractionService(options, store, Moq.Mock.Of<IQuestionAnalysisClient>(),
            Moq.Mock.Of<Emenda.Host.Services.Layout.ILayoutDetectionClient>(),
            Microsoft.Extensions.Options.Options.Create(new ExtractionOptions { Enabled = true }), NullLogger<ExtractionService>.Instance);
        const string student = "new-upload";
        var bytes = ExtractionTestImages.Png();
        var receipt = await service.UploadPageAsync(student, new() { Content = bytes, ContentType = "image/png" }, default);
        var job = await service.SubmitPagesAsync(new("test", "student"), student, [receipt], true, default);
        var handle = Assert.Single(job.Sources).Path;
        var jobKey = ImageLayout.DefaultKey(handle);
        var stage = $"emenda/pending-pages/{Payload.Identity(student):N}/{Payload.HashBytes(bytes)}.png";
        Assert.True(await raw.ObjectExistsAsync(jobKey));
        async Task Drain()
        {
            for (var i = 0; i < 20; i++)
                if (!await ImageRelocationWorker.RunOnceAsync(db, raw, NullLogger.Instance, default)) return;
            Assert.Fail("Unexpected relocation backlog.");
        }
        await Drain();
        Assert.False(await raw.ObjectExistsAsync(stage));
        var exam = Guid.NewGuid();
        if (archive)
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var pages = await ExtractionService.ResolvePagesAsync(db, student, [receipt], default);
            await ExtractionService.BindArchiveFilesAsync(db, student, exam, pages, default);
            await tx.CommitAsync();
        }
        Assert.False(await store.DeleteExtractionOriginalAsync(handle));
        await Drain();
        Assert.True(await store.DeleteExtractionOriginalAsync(handle));
        Assert.False(await raw.ObjectExistsAsync(jobKey));
        var destination = archive
            ? $"emenda/exam-papers/{Payload.Identity(student):N}/{exam.ToString("N")[..2]}/{exam:N}/{receipt:N}.png"
            : stage;
        Assert.True(await raw.ObjectExistsAsync(destination));
        foreach (var path in ThumbnailHelper.GetAllThumbnailPaths(destination))
            Assert.True(await raw.ObjectExistsAsync(path));
        Assert.Equal(bytes, (await service.ReadPageAsync(student, receipt, null, default, archive ? exam : null)).Bytes);
    }

    [Fact]
    public async Task NewJobCanReuseReceiptWhileDeletedJobIsDetachingItsOriginal()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var options = new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options;
        var raw = database.Files;
        var store = new LayoutObjectStore(options, raw);
        var service = new ExtractionService(options, store, Moq.Mock.Of<IQuestionAnalysisClient>(),
            Moq.Mock.Of<Emenda.Host.Services.Layout.ILayoutDetectionClient>(),
            Microsoft.Extensions.Options.Options.Create(new ExtractionOptions { Enabled = true }), NullLogger<ExtractionService>.Instance);
        const string student = "reused-upload";
        var bytes = ExtractionTestImages.Png();
        var caller = new ExtractionAccess("test", "student");
        var receipt = await service.UploadPageAsync(student, new() { Content = bytes, ContentType = "image/png" }, default);
        var first = await service.SubmitPagesAsync(caller, student, [receipt], true, default);
        await DrainAsync();
        await service.DeleteAsync(new("admin", "admin", true), first.Id);
        await service.RunCleanupAsync();
        var second = await service.SubmitPagesAsync(caller, student, [receipt], true, default);
        Assert.NotEqual(first.Id, second.Id);
        await DrainAsync();
        Assert.False(await LayoutObjectStore.Locations(db).AnyAsync(l => l.Retire && l.Source != null));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE extraction_object SET next_attempt=now() WHERE job_id={first.Id}");
        await service.RunCleanupAsync();
        Assert.False(await raw.ObjectExistsAsync(ImageLayout.DefaultKey(Assert.Single(first.Sources).Path)));
        var key = ImageLayout.DefaultKey(Assert.Single(second.Sources).Path);
        foreach (var path in ThumbnailHelper.GetAllThumbnailPaths(key).Prepend(key))
            Assert.True(await raw.ObjectExistsAsync(path));
        Assert.Equal(bytes, (await service.ReadPageAsync(student, receipt, null, default)).Bytes);

        async Task DrainAsync()
        {
            for (var i = 0; i < 20; i++)
                if (!await ImageRelocationWorker.RunOnceAsync(db, raw, NullLogger.Instance, default)) return;
            Assert.Fail("Unexpected relocation backlog.");
        }
    }

    [Fact]
    public async Task ReuploadRestoresMissingHistoricalPageForEveryExam()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261210030000_OptionalExamDetails");
        var options = new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options;
        var store = new LayoutObjectStore(options, database.Files);
        var service = new ExtractionService(options, store, Moq.Mock.Of<IQuestionAnalysisClient>(),
            Moq.Mock.Of<Emenda.Host.Services.Layout.ILayoutDetectionClient>(),
            Microsoft.Extensions.Options.Options.Create(new ExtractionOptions { Enabled = true }), NullLogger<ExtractionService>.Instance);
        const string student = "recovered-worksheet";
        var bytes = ExtractionTestImages.Png();
        var hash = Payload.HashBytes(bytes);
        var page = Payload.Identity($"worksheet:{student}:{hash}");
        var exams = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({student},{page},{hash},'image/png',{bytes.Length},1,1)
            """);
        foreach (var exam in exams)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO student_exam(student_id,id,pages,admission_hash) VALUES({student},{exam},{new[] { page }},'saved')
                """);
        await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.Equal(page, await service.UploadPageAsync(student, new() { Content = bytes, ContentType = "image/png" }, default));
        for (var i = 0; i < 10; i++)
            if (!await ImageRelocationWorker.RunOnceAsync(db, database.Files, NullLogger.Instance, default)) break;
        Assert.False(await LayoutObjectStore.Locations(db).AnyAsync(l => !l.Ready));
        foreach (var exam in exams)
        {
            Assert.Equal(bytes, (await service.ReadPageAsync(student, page, null, default, exam)).Bytes);
            var key = ImageLayout.ExamPage(student, exam, page, "image/png");
            foreach (var path in ThumbnailHelper.GetAllThumbnailPaths(key))
                Assert.True(await database.Files.ObjectExistsAsync(path));
        }
    }

    [Fact]
    public async Task PrivateLegacyBucketMovesExistingPhotosAndPurgesOnlyAfterLastReference()
    {
        var endpoint = Environment.GetEnvironmentVariable("EMENDA_LAYOUT_TEST_S3_ENDPOINT");
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261210030000_OptionalExamDetails");
        var bucket = "private-" + Guid.NewGuid().ToString("N");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Oss:InternalEndpoint"] = endpoint ?? "127.0.0.1:1",
            ["Oss:BucketName"] = "shared-fixture",
            ["Oss:LegacyImageBucket"] = bucket,
            ["Oss:AccessKey"] = "layout-test",
            ["Oss:SecretKey"] = "layout-local-fixture-secret"
        }).Build();
        var options = config.GetSection("Oss").Get<OssOptions>()!;
        options.BucketName = bucket;
        IImageObjectStore raw = endpoint == null ? database.Files : new S3OssService(options);
        using var managed = new ManagedLegacyImageStore(config, _ => raw);
        var id = Guid.NewGuid();
        var item = Guid.NewGuid();
        const string student = "legacy-student";
        var handle = ManagedLegacyImageSchema.Prefix + id.ToString("N");
        var old = $"mistakes/owned-legacy/{id:N}/original.png";
        var key = $"emenda/mistake-images/{Payload.Identity(student):N}/{id:N}/original.png";
        var bytes = ExtractionTestImages.Png();
        await LayoutObjectStore.PutAsync(raw, old, bytes, "image/png");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO managed_legacy_image(path,store,sha256,media_type,item_count)
            VALUES({handle},{managed.Identity},{Payload.HashBytes(bytes)},'image/png',0);
            INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,review_status,created_at,source_kind,content)
            VALUES({item},{student},1,1,'previous',jsonb_build_array(jsonb_build_object('sourceImagePath',{handle}::text)),1,now(),'legacy',jsonb_build_object());
            """);
        await DatabaseInitializer.UpgradeToTargetAsync(db);
        Assert.True(await managed.RunOnceAsync(db, default));
        Assert.True(await raw.ObjectExistsAsync(old));
        Assert.True(await raw.ObjectExistsAsync(key));
        Assert.True(await managed.RunOnceAsync(db, default));
        Assert.False(await raw.ObjectExistsAsync(old));
        foreach (var variant in ThumbnailHelper.GetAllThumbnailPaths(key)) Assert.True(await raw.ObjectExistsAsync(variant));
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM mistake_item WHERE id={item}");
        Assert.True(await managed.RunOnceAsync(db, default));
        Assert.False(await raw.ObjectExistsAsync(key));
    }

    [Fact]
    public async Task UpgradeCopiesEveryExamBeforeRetiringSharedPageAndResumesAfterFailure()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(initialize: false);
        await using var db = database.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync("20261210030000_OptionalExamDetails");
        var bytes = ExtractionTestImages.Png();
        var hash = Payload.HashBytes(bytes);
        const string student = "student-layout";
        var page = Payload.Identity($"worksheet:{student}:{hash}");
        var parent = $"mistakes/worksheets/{Payload.Identity(student):N}/{hash}.png";
        var exams = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var job = Guid.NewGuid();
        var source = Guid.NewGuid();
        var legacy = "mistakes/historical/photos/old.png";
        var jobSource = $"mistakes/extractions/{job:N}/originals/{source:N}.png";
        var crop = $"mistakes/extractions/{job:N}/versions/{Guid.NewGuid():N}/{hash}-{hash}.png";
        var input = Payload.Serialize(new[] { new { id = source, path = parent, sha256 = hash, contentType = "image/png" } });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO worksheet_page(student_id,id,sha256,content_type,length,width,height)
            VALUES({student},{page},{hash},'image/png',{bytes.Length},1,1);
            INSERT INTO extraction_job(id,caller,student_id,source_key,payload_hash,status,sources_json,created_at,updated_at)
            VALUES({job},'caller:test',{student},'layout','admitted','AwaitingStart',{input}::jsonb,now(),now());
            INSERT INTO extraction_object(path,job_id,pending,legacy,attempts,next_attempt)
            VALUES({crop},{job},false,false,0,now());
            INSERT INTO mistake_item(id,student_id,subject,grade,source_upload_id,source_regions,review_status,created_at,source_kind,content)
            VALUES({Guid.NewGuid()},{student},1,1,'previous',jsonb_build_array(jsonb_build_object('sourceImagePath',{legacy}::text)),1,now(),'legacy',jsonb_build_object());
            """);
        foreach (var exam in exams)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO student_exam(student_id,id,pages,admission_hash) VALUES({student},{exam},{new[] { page, page }},'saved')
                """);
        // The same upgrade rehearsal can run against an isolated SeaweedFS/MinIO fixture.
        var endpoint = Environment.GetEnvironmentVariable("EMENDA_LAYOUT_TEST_S3_ENDPOINT");
        using var s3 = endpoint == null ? null : new S3OssService(new()
        {
            InternalEndpoint = endpoint,
            AccessKey = "layout-test",
            SecretKey = "layout-local-fixture-secret",
            BucketName = "layout-" + Guid.NewGuid().ToString("N")
        });
        IImageObjectStore raw = s3 is null ? database.Files : s3;
        await LayoutObjectStore.PutAsync(raw, parent, bytes, "image/png");
        await LayoutObjectStore.PutAsync(raw, legacy, bytes, "image/png");
        await LayoutObjectStore.PutAsync(raw, crop, bytes, "image/png");
        Assert.Equal(39, (await DatabaseInitializer.UpgradeToTargetAsync(db)).ToVersion);
        var store = new LayoutObjectStore(new DbContextOptionsBuilder<MistakeDbContext>().UseNpgsql(database.Connection).Options, raw);
        var targets = exams.Select(exam => ImageLayout.ExamPage(student, exam, page, "image/png")).ToArray();
        var log = NullLogger.Instance;

        // A conflicting destination is never silently replaced; even the other exam may read the source meanwhile.
        await LayoutObjectStore.PutAsync(raw, targets[0], [1, 2, 3], "image/png");
        async Task Drain()
        {
            for (var i = 0; i < 50; i++)
                if (!await ImageRelocationWorker.RunOnceAsync(db, raw, log, default)) return;
            Assert.Fail("Queue did not become idle.");
        }
        await Drain();
        Assert.True(await raw.ObjectExistsAsync(parent));
        await using (var read = await store.DownloadAsync(targets[0]))
        using (var copy = new MemoryStream())
        {
            await read.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        await raw.DeleteIfExistsAsync(targets[0]);
        for (var pass = 0; pass < 3; pass++)
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE image_location SET next_attempt=now() WHERE next_attempt IS NOT NULL");
            await Drain();
        }
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM image_location WHERE NOT ready OR next_attempt IS NOT NULL").SingleAsync());
        foreach (var key in targets.Append(ImageLayout.DefaultKey(jobSource)).Append(ImageLayout.Mistake(student, crop)))
        {
            Assert.True(await raw.ObjectExistsAsync(key));
            foreach (var variant in ThumbnailHelper.GetAllThumbnailPaths(key)) Assert.True(await raw.ObjectExistsAsync(variant));
        }
        Assert.False(await raw.ObjectExistsAsync(parent));
        Assert.False(await raw.ObjectExistsAsync(crop));
        Assert.True(await raw.ObjectExistsAsync(legacy)); // External legacy references keep their original key.
        Assert.True(await store.ObjectExistsAsync(parent));
        Assert.True(await store.ObjectExistsAsync(jobSource));
        Assert.True(await store.ObjectExistsAsync(crop));
        Assert.Contains(await store.ListExtractionObjectsAsync(job), file => file.ObjectPath == crop);
        var legacyTarget = await LayoutObjectStore.Locations(db).Where(l => l.Handle == legacy).Select(l => l.Target).SingleAsync();
        Assert.True(await raw.ObjectExistsAsync(legacyTarget));
        // Retiring a task must never remove an archived exam or its display images.
        Assert.True(await store.DeleteExtractionOriginalAsync(jobSource));
        Assert.False(await raw.ObjectExistsAsync(ImageLayout.DefaultKey(jobSource)));
        foreach (var target in targets) Assert.True(await store.ObjectExistsAsync(ImageVariants.PathFor(target, "thumbnail")));
        Assert.False((await DatabaseInitializer.UpgradeToTargetAsync(db)).Upgraded);
        Assert.False(await ImageRelocationWorker.RunOnceAsync(db, raw, log, default));
    }
}
