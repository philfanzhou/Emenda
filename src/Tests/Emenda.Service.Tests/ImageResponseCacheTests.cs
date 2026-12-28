using Emenda.Common.Oss;
using Emenda.Host;
using Emenda.Host.Services.Extraction;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Emenda.Service.Tests;

public sealed class ImageResponseCacheTests
{
    [Fact]
    public void ImmutableImageTagChangesWithPathAndDisplay()
    {
        var tag = ExtractionService.ImageTag("mistakes/extractions/job/versions/req/image-abc.png", "small");
        Assert.StartsWith("\"", tag);
        Assert.EndsWith("\"", tag);
        Assert.Equal(tag, ExtractionService.ImageTag("mistakes/extractions/job/versions/req/image-abc.png", "small"));
        Assert.NotEqual(tag, ExtractionService.ImageTag("mistakes/extractions/job/versions/req/image-abc.png", "thumbnail"));
        Assert.NotEqual(tag, ExtractionService.ImageTag("mistakes/extractions/job/versions/req/other-abc.png", "small"));
    }

    [Fact]
    public void ConditionalGetMatchesWeakStrongAndWildcardTags()
    {
        var tag = new EntityTagHeaderValue(ExtractionService.ImageTag("path", "small"));
        var http = new DefaultHttpContext();
        http.Request.Headers.IfNoneMatch = tag.Tag.ToString();
        Assert.True(ExtractionEndpoints.NotModified(http, tag));
        http.Request.Headers.IfNoneMatch = $"\"different\", W/{tag.Tag}";
        Assert.True(ExtractionEndpoints.NotModified(http, tag));
        http.Request.Headers.IfNoneMatch = "*";
        Assert.True(ExtractionEndpoints.NotModified(http, tag));
        http.Request.Headers.IfNoneMatch = "\"different\"";
        Assert.False(ExtractionEndpoints.NotModified(http, tag));
        http.Request.Headers.IfNoneMatch = "";
        Assert.False(ExtractionEndpoints.NotModified(http, tag));
    }

    [Fact]
    public async Task BucketExistenceIsCheckedOncePerProcessAndResetAfterFailure()
    {
        var exists = 0;
        var created = 0;
        using var cache = new BucketExistenceCache(
            _ => { Interlocked.Increment(ref exists); return Task.FromResult(exists > 1); },
            _ => { Interlocked.Increment(ref created); return Task.CompletedTask; });
        await cache.EnsureAsync();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.EnsureAsync()));
        Assert.Equal(1, exists);
        Assert.Equal(1, created);
        cache.Reset();
        await cache.EnsureAsync();
        await cache.EnsureAsync();
        Assert.Equal(2, exists);
        Assert.Equal(1, created);
    }

    [Fact]
    public async Task ConcurrentBucketChecksShareOneProbe()
    {
        var exists = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new BucketExistenceCache(
            async _ => { Interlocked.Increment(ref exists); await gate.Task; return true; },
            _ => Task.CompletedTask);
        var calls = Enumerable.Range(0, 8).Select(_ => cache.EnsureAsync()).ToArray();
        await Task.Delay(25);
        gate.SetResult(true);
        await Task.WhenAll(calls);
        Assert.Equal(1, exists);
    }
}
