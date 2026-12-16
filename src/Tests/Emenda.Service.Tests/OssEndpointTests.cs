using Emenda.Common.Oss;
using Emenda.Host.Services.Images;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class OssEndpointTests
{
    [Theory]
    [InlineData("http://s3:8333", "s3:8333", 8333, false)]
    [InlineData("https://s3.example.org", "s3.example.org", 443, true)]
    [InlineData("HTTPS://S3.example.org:443/", "S3.example.org:443", 443, true)]
    [InlineData("http://S3.example.org:80", "S3.example.org:80", 80, false)]
    [InlineData("https://s3:9443", "s3:9443", 9443, true)]
    public void InternalUrlSelectsTlsAndPreservesStoredLegacyIdentity(string url, string authority, int port, bool secure)
    {
        var endpoint = OssEndpoint.Parse(url);
        Assert.Equal(authority, endpoint.Authority);
        Assert.Equal(port, endpoint.Port);
        Assert.Equal(secure, endpoint.Secure);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Oss:InternalEndpoint"] = url,
            ["Oss:LegacyImageBucket"] = "legacy-images"
        }).Build();
        using var store = new ManagedLegacyImageStore(config);
        Assert.Equal($"{(secure ? "https" : "http")}://{authority}/legacy-images", store.Identity);
    }

    [Theory]
    [InlineData("")]
    [InlineData("s3:8333")]
    [InlineData("ftp://s3:8333")]
    [InlineData("http://s3:")]
    [InlineData("https://s3:0")]
    [InlineData("https://s3:65536")]
    [InlineData("https://user:secret@s3")]
    [InlineData("https://s3/bucket/..")]
    [InlineData("http://s3?key=secret")]
    [InlineData("http://s3#fragment")]
    [InlineData("http://s3 ")]
    public void InvalidOriginsFailBeforeCreatingAClient(string url)
    {
        var error = Assert.Throws<ArgumentException>(() => new S3OssService(new() { InternalEndpoint = url }));
        Assert.Contains("Oss:InternalEndpoint", error.Message);
        Assert.DoesNotContain("secret", error.Message);
    }

    [Theory]
    [InlineData("s3:8333")]
    [InlineData("https://user:secret-marker@s3:8333")]
    public async Task PreflightRejectsInvalidOriginsWithoutLoggingInput(string url)
    {
        var result = await HostProcess.RunHostAsync(["--check-config"], new Dictionary<string, string?>()
        {
            ["ConnectionStrings__Emenda"] = "Host=127.0.0.1;Port=1;Database=unavailable;Username=none",
            ["Oss__InternalEndpoint"] = url
        });
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Oss:InternalEndpoint", result.Output);
        Assert.DoesNotContain(url, result.Output);
        Assert.DoesNotContain("secret-marker", result.Output);
    }
}
