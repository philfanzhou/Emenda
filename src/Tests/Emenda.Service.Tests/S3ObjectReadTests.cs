using System.Net;
using System.Text;
using Emenda.Common.Oss;

namespace Emenda.Service.Tests;

public sealed class S3ObjectReadTests
{
    [Theory]
    [InlineData("NoSuchKey", false, true, 1)]
    [InlineData(null, false, true, 2)]
    [InlineData(null, true, false, 2)]
    [InlineData("NoSuchBucket", false, false, 1)]
    [InlineData("AccessDenied", false, false, 1)]
    public async Task OpenReadOnlyTreatsAGenuinelyMissingKeyAsAbsent(string? errorCode, bool bucketDisappears,
        bool absent, int expectedLocationQueries)
    {
        var port = HostProcess.GetAvailablePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var locationQueries = 0;
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var context = await listener.GetContextAsync().WaitAsync(stop.Token);
                    var request = context.Request;
                    string body;
                    var status = 200;
                    if (request.Url!.Query.Contains("location", StringComparison.Ordinal))
                    {
                        locationQueries++;
                        if (bucketDisappears && locationQueries > 1)
                        {
                            status = 404;
                            body = "<Error><Code>NoSuchBucket</Code><Message>bucket gone</Message></Error>";
                        }
                        else
                            body = "<LocationConstraint xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">us-east-1</LocationConstraint>";
                    }
                    else
                    {
                        Assert.Equal("GET", request.HttpMethod);
                        status = 404;
                        body = errorCode is null
                            ? ""
                            : $"<Error><Code>{errorCode}</Code><Message>missing</Message><Resource>/{request.Url!.AbsolutePath.Trim('/')}</Resource><RequestId>synthetic</RequestId></Error>";
                    }
                    context.Response.StatusCode = status;
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.ContentType = "application/xml";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes, stop.Token);
                    context.Response.Close();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
        try
        {
            using var service = new S3OssService(new() { InternalEndpoint = $"http://127.0.0.1:{port}", BucketName = "test-bucket",
                AccessKey = "synthetic-access", SecretKey = "synthetic-secret" });
            var pending = service.OpenReadAsync("mistakes/legacy/missing.png", stop.Token);
            if (absent) Assert.Null(await pending);
            else await Assert.ThrowsAsync<IOException>(() => pending);
        }
        finally { stop.Cancel(); await server; listener.Stop(); }
        Assert.Equal(expectedLocationQueries, locationQueries);
    }
}
