using Emenda.Common.Oss;
using Emenda.Host.Services.Extraction;
using Emenda.Host.Services.Images;
using Microsoft.Extensions.Logging.Abstractions;
using Emenda.Service.Intake;
using ImageProcessing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class OrientationPostgresTests
{
    [Fact]
    public async Task ConcurrentEnqueueReusesOneImageAndOneFile()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var input = new ExtractionImage { Content = ExtractionTestImages.Png(), ContentType = "image/png" };
        var config = new ConfigurationBuilder().Build();
        // Object storage permits concurrent PUTs of identical bytes. Avoid file-system sharing locks.
        var objects = new Moq.Mock<IImageObjectStore>(Moq.MockBehavior.Strict);
        objects.Setup(o => o.UploadAsync(Moq.It.IsAny<byte[]>(), Moq.It.IsAny<string>(), "image/png",
                OssBucket.Emenda, "orientation"))
            .Returns((byte[] bytes, string name, string mime, OssBucket bucket, string folder) =>
                Task.FromResult("emenda/orientation/" + name));

        async Task<Guid> Enqueue(string scope)
        {
            await using var writer = database.CreateContext();
            var files = new OrientationFiles(writer, objects.Object, new OssOptions(), config);
            return (await files.EnqueueAsync(scope, input, ct)).Id;
        }

        const int groups = 8;
        for (var i = 0; i < groups; i++)
        {
            var scope = $"page:{i}";
            var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Enqueue(scope)));
            Assert.Single(ids.Distinct());
        }
        Assert.Equal(groups, await db.Database.SqlQueryRaw<int>("""
            SELECT 1 AS "Value" FROM image WHERE orientation_status='pending'
            """).CountAsync(ct));
        Assert.Equal(groups, await db.Database.SqlQueryRaw<int>("""
            SELECT 1 AS "Value" FROM image_file
            """).CountAsync(ct));
    }

    [Fact]
    public async Task InvalidReceiptIsRejectedOrReplaceableAtItsOriginalPosition()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var queue = new OrientationQueue(database.Connection,90);
        var files = new OrientationFiles(db,database.Files,new OssOptions(),new ConfigurationBuilder().Build());
        var options = new ExamMcpFixture(database).Options;
        var service = new ExtractionService(options,new LayoutObjectStore(options,database.Files),
            Moq.Mock.Of<IQuestionAnalysisClient>(),Moq.Mock.Of<Emenda.Host.Services.Layout.ILayoutDetectionClient>(),
            Microsoft.Extensions.Options.Options.Create(TestExtraction.Configured()),
            NullLogger<ExtractionService>.Instance,orientation:files);
        var student = Guid.NewGuid().ToString();
        var worksheet = Guid.NewGuid();
        const string owner = "caller:study-platform";
        var bad = await service.UploadPageAsync(student, ExtractionTestImages.Page(1), default);
        var attempt = Assert.IsType<ImageAttempt>(await queue.ClaimAsync(default));
        var good = await service.UploadPageAsync(student, ExtractionTestImages.Page(2), default);
        await ExtractionService.SaveWorksheetAsync(db, student, owner, worksheet, [good, bad], null, default);
        await queue.FailAsync(attempt, new OrientationError("invalid-image"), default);
        var rejected = await Assert.ThrowsAsync<InvalidPagesException>(() =>
            ExtractionService.SaveWorksheetAsync(db, student, owner, Guid.NewGuid(), [good, bad], null, default));
        Assert.Equal([2], rejected.Positions);
        Assert.Equal(422, (await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReadPageAsync(student, bad, null, default))).Status);
        var replacement = await service.UploadPageAsync(student, ExtractionTestImages.Page(3), default);
        await Assert.ThrowsAsync<ExtractionException>(() =>
            ExtractionService.ReplaceFailedAsync(db, student, owner, worksheet, false, good, [replacement], default));
        await ExtractionService.ReplaceFailedAsync(db, student, owner, worksheet, false, bad, [replacement], default);
        await Assert.ThrowsAsync<ExtractionException>(() =>
            ExtractionService.ReplaceFailedAsync(db, student, owner, worksheet, false, bad, [good], default));
        Assert.True(await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM student_worksheet WHERE id={worksheet} AND pages=ARRAY[{good},{replacement}]
            """).AnyAsync());
        for (int n = 0; n < 2; n++)
        {
            Assert.Equal(0, await Tasks());
            var next = Assert.IsType<ImageAttempt>(await queue.ClaimAsync(default));
            Assert.True(await queue.CompleteAsync(next, new OrientationResult("upright",0,1,1,false,null,null,null),null,default));
            Assert.True(await service.PublishPageAsync(default));
        }
        Assert.Equal(1, await Tasks());
        Task<int> Tasks() => db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\" FROM review_task").CountAsync();
    }

    [Fact]
    public async Task WorksheetWaitsForAllPagesAndReleasesOneTaskAfterPublication()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var queue = new OrientationQueue(database.Connection,90);
        var files = new OrientationFiles(db,database.Files,new OssOptions(),new ConfigurationBuilder().Build());
        var options = new ExamMcpFixture(database).Options;
        var service = new ExtractionService(options,new LayoutObjectStore(options,database.Files),
            Moq.Mock.Of<IQuestionAnalysisClient>(),Moq.Mock.Of<Emenda.Host.Services.Layout.ILayoutDetectionClient>(),
            Microsoft.Extensions.Options.Options.Create(TestExtraction.Configured()),
            NullLogger<ExtractionService>.Instance,orientation:files);
        var student = Guid.NewGuid().ToString();
        var worksheet = Guid.NewGuid();
        var input = new ExtractionImage { Content=ExtractionTestImages.Png(), ContentType="image/png" };
        var page = await service.UploadPageAsync(student,input,default);
        Assert.Equal(page,await service.UploadPageAsync(student,input,default));
        await ExtractionService.SaveWorksheetAsync(db,student,"caller:study-platform",worksheet,[page],null,default);
        var exam = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO student_exam(student_id,id,subject,pages,admission_hash,score_token)
                VALUES({student},{exam},2,{new[]{page}},'e2e',{Guid.NewGuid()})
            """);
        Assert.Equal(0,await Tasks());
        var blocked = await Assert.ThrowsAsync<ExtractionException>(() =>
            service.ReadPageAsync(student,page,null,default));
        Assert.Equal("orientation_pending",blocked.Code);
        var preview = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        Assert.Equal(input.Content,(await service.ReadPageAsync(student,page,null,default,preview:preview.Response)).Bytes);
        var attempt = Assert.IsType<ImageAttempt>(await queue.ClaimAsync(default));
        Assert.True(await queue.CompleteAsync(attempt,new OrientationResult("uncertain",null,1,1,false,null,null,null),null,default));
        Assert.Equal(0,await Tasks());
        Assert.True(await service.PublishPageAsync(default));
        Assert.False(await service.PublishPageAsync(default));
        Assert.Equal(2,await Tasks());
        Assert.Equal(2,await db.Database.SqlQueryRaw<string>("SELECT DISTINCT kind AS \"Value\" FROM review_task").CountAsync());
        Assert.Equal(input.Content,(await service.ReadPageAsync(student,page,null,default)).Bytes);

        Task<int> Tasks() => db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\" FROM review_task").CountAsync();
    }

    [Fact]
    public async Task OnlyLatestLeaseCanPublishAndReplayKeepsOriginalInputIdentity()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await using var writer = database.CreateContext();
        var queue = new OrientationQueue(database.Connection,90);
        var config = new ConfigurationBuilder().Build();
        var files = new OrientationFiles(db,database.Files,new OssOptions(),config);
        var stage = new OrientationFiles(writer,database.Files,new OssOptions(),config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var input = new ExtractionImage { Content = ExtractionTestImages.Png(), ContentType = "image/png" };
        var pending = files.PrepareAsync("a",input,ct);
        ImageAttempt? first;
        while ((first=await queue.ClaimAsync(ct)) == null)
        {
            if (pending.IsCompleted) await pending;
            await Task.Delay(20,ct);
        }
        await writer.Database.ExecuteSqlAsync($"UPDATE image SET processing_until=now() WHERE image_id={first.Id}",ct);
        var second = Assert.IsType<ImageAttempt>(await queue.ClaimAsync(ct));
        Assert.NotEqual(first.Token,second.Token);
        var result = new OrientationResult("upright",0,1,1,false,null,null,null);
        Assert.False(await queue.CompleteAsync(first,result,null,ct));
        Assert.True(await queue.CompleteAsync(second,result,null,ct));
        Assert.Equal(input.Content,(await pending).Content);
        Assert.Equal(input.Content,(await files.PrepareAsync("a",input,ct)).Content);
        Assert.Null(await queue.ClaimAsync(ct));
        await db.Database.ExecuteSqlRawAsync("UPDATE image SET orientation_started=now()-interval '2 hours'",ct);
        await stage.CollectAsync(ct);
        Assert.False(await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\" FROM image").AnyAsync(ct));
    }
}
