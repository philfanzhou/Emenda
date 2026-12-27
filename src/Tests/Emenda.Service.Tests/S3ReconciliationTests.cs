using System.Net;
using System.Text;
using Amazon.S3;
using Emenda.Common.Oss;

namespace Emenda.Service.Tests;

public sealed class S3ReconciliationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PagedPhysicalInventoryRequiresConditionalReadAndSingleKeyDelete(bool changed)
    {
        var port = HostProcess.GetAvailablePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var key = $"emenda/analysis-jobs/{Guid.NewGuid():N}/originals/{Guid.NewGuid():N}.jpg";
        const string etag = "\"900150983cd24fb0d6963f7d28e17f72\"";
        var server = Task.Run(async () =>
        {
            var pages = 0;
            var methods = new List<string>();
            while (true)
            {
                var context = await listener.GetContextAsync().WaitAsync(ct);
                var request = context.Request;
                using var response = context.Response;
                var xml = "";
                if (request.Url!.Query.Contains("location"))
                    xml = "<LocationConstraint>us-east-1</LocationConstraint>";
                else if (request.QueryString["list-type"] == "2")
                {
                    pages++;
                    Assert.Equal(pages <= 2 ? "mistakes/extractions/" : "emenda/analysis-jobs/", request.QueryString["prefix"]);
                    if (pages == 2) Assert.Equal("next", request.QueryString["continuation-token"]);
                    var part = pages == 1 ? "<NextContinuationToken>next</NextContinuationToken>" : "";
                    if (pages == 3)
                        part = $"<Contents><Key>{key}</Key><LastModified>2025-01-01T00:00:00Z</LastModified><ETag>{etag}</ETag><Size>3</Size></Contents>";
                    xml = $"<ListBucketResult><IsTruncated>{(pages == 1 ? "true" : "false")}</IsTruncated>{part}</ListBucketResult>";
                }
                else
                {
                    Assert.Equal(3, pages);
                    Assert.Equal("/fixture/" + key, request.Url.AbsolutePath);
                    methods.Add(request.HttpMethod);
                    if (request.HttpMethod == "HEAD")
                    {
                        response.StatusCode = 404;
                        return methods;
                    }
                    Assert.Equal(etag, request.Headers["If-Match"]);
                    if (request.HttpMethod == "DELETE")
                    {
                        response.StatusCode = changed ? 412 : 204;
                        if (changed) return methods;
                        continue;
                    }
                    Assert.Equal("GET", request.HttpMethod);
                    response.Headers["ETag"] = etag;
                    response.Headers["Last-Modified"] = "Wed, 01 Jan 2025 00:00:00 GMT";
                    response.ContentType = "image/jpeg";
                    response.ContentLength64 = 3;
                    await response.OutputStream.WriteAsync("abc"u8.ToArray(), ct);
                    continue;
                }
                var bytes = Encoding.UTF8.GetBytes(xml);
                response.ContentType = "application/xml";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, ct);
            }
        }, ct);
        using var store = new S3OssService(new OssOptions
        {
            InternalEndpoint = $"http://127.0.0.1:{port}", BucketName = "fixture",
            AccessKey = "example", SecretKey = "example-secret"
        }, ["mistakes/", "emenda/"]);
        IExtractionInventory inventory = store;
        var item = Assert.Single(await inventory.ListAsync(ct));
        Assert.Equal(key, item.Key);
        Assert.Equal("abc"u8.ToArray(), (await inventory.ReadAsync(item, ct)).Bytes);
        if (changed)
        {
            var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => inventory.DeleteExactAsync(item, ct));
            Assert.Equal(HttpStatusCode.PreconditionFailed, error.StatusCode);
            Assert.Equal(["GET", "DELETE"], await server);
        }
        else
        {
            await inventory.DeleteExactAsync(item, ct);
            Assert.Equal(["GET", "DELETE", "HEAD"], await server);
        }
    }
}
