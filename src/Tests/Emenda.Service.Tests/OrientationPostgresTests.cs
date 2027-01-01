using Emenda.Common.Oss;
using Emenda.Service.Intake;
using ImageProcessing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class OrientationPostgresTests
{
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
