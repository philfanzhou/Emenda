using System.Net;
using Emenda.Common.Oss;
using Emenda.Host;
using Emenda.Host.Services.Extraction;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
    public async Task ImmutableImageErrorsStayUncachedAndMatchingTagsRevalidateWithoutARead()
    {
        const string tag = "\"immutable-tag\"";
        var reads = 0;
        ExtractionService.PreparedImage Prepare(Func<CancellationToken, Task<(byte[] Bytes, string ContentType)>> read) =>
            new(tag, read);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var group = app.MapGroup("/images");
        ExtractionEndpoints.MapErrors(group);
        group.MapGet("/ok", (HttpContext http, CancellationToken ct) => ExtractionEndpoints.ImmutableImage(http,
            Prepare(token => { Interlocked.Increment(ref reads); return Task.FromResult((new byte[] { 1, 2, 3 }, "image/png")); }), ct));
        group.MapGet("/fail", (HttpContext http, CancellationToken ct) => ExtractionEndpoints.ImmutableImage(http,
            Prepare(_ => { Interlocked.Increment(ref reads); throw new IOException("storage unavailable"); }), ct));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{new Uri(app.Urls.Single()).Port}") };
            using (var conditional = new HttpRequestMessage(HttpMethod.Get, "/images/ok"))
            {
                conditional.Headers.TryAddWithoutValidation("If-None-Match", tag);
                using var notModified = await client.SendAsync(conditional);
                Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
                Assert.Equal(0, Volatile.Read(ref reads));
                Assert.True(notModified.Headers.CacheControl?.Private);
                Assert.Equal(TimeSpan.FromDays(1), notModified.Headers.CacheControl?.MaxAge);
                Assert.Equal(tag, notModified.Headers.ETag?.ToString());
            }
            using (var failed = await client.GetAsync("/images/fail"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
                Assert.Equal(1, Volatile.Read(ref reads));
                Assert.True(failed.Headers.CacheControl?.NoStore);
                Assert.Null(failed.Headers.ETag);
                Assert.Contains("storage_unavailable", await failed.Content.ReadAsStringAsync());
            }
            using (var ok = await client.GetAsync("/images/ok"))
            {
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
                Assert.Equal(2, Volatile.Read(ref reads));
                Assert.True(ok.Headers.CacheControl?.Private);
                Assert.Equal(TimeSpan.FromDays(1), ok.Headers.CacheControl?.MaxAge);
                Assert.Equal(tag, ok.Headers.ETag?.ToString());
            }
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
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
