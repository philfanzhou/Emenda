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
