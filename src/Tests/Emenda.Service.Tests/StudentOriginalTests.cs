using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class StudentOriginalTests
{
    [Fact]
    public void EnrollmentRequiresStudentCredentialsOnlyWhenConfigured()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        using var http = new HttpClient();
        Assert.False(new StudentOriginalClient(http,StudentOriginalSettings.Read(config)).Enrolled("student"));
        config["Emenda:SharedOriginals:EnabledStudents:0"]="student";
        Assert.Throws<InvalidOperationException>(() => StudentOriginalSettings.Read(config));
    }

    [Fact]
    public void StaleDisabledEnrollmentCannotActivateRetainedList()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Emenda:SharedOriginals:EnabledStudents:0"] = "student";
        config["Emenda:SharedOriginals:Enabled"] = "false";
        var error = Assert.Throws<InvalidOperationException>(() => StudentOriginalSettings.Read(config));
        Assert.Contains("obsolete", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactJobHold_VerifiesReadbackAndNeverReturnsCorruptBytes(bool corrupt)
    {
        using var rsa = RSA.Create(2048);
        var path = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await File.WriteAllTextAsync(path, rsa.ExportPkcs8PrivateKeyPem());
            var section = "Emenda:SharedOriginals:";
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                [section+"EnabledStudents:0"]="student", [section+"StudentBaseUrl"]="https://student.invalid",
                [section+"EmendaKeyId"]="test", [section+"EmendaKeyPath"]=path }).Build();
            var settings = StudentOriginalSettings.Read(config);
            byte[] input = [1,2,3];
            var image = Guid.NewGuid(); var job = Guid.NewGuid();
            var prefix = $"/api/students/student/emenda-jobs/{job:D}/originals";
            var hash = Convert.ToHexStringLower(SHA256.HashData(input));
            var requestId = Guid.NewGuid();
            var requests = new List<HttpMethod>();
            using var http = new HttpClient(new Handler(async request => {
                var jwt = request.Headers.Authorization!;
                Assert.Equal("Bearer", jwt.Scheme);
                var parts = jwt.Parameter!.Split('.');
                Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0]+"."+parts[1]), System.Buffers.Text.Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                using var claims = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]));
                Assert.Equal("originals.hold", claims.RootElement.GetProperty("scope").GetString());
                Assert.Equal("urn:ruoyu:mistake", claims.RootElement.GetProperty("iss").GetString());
                Assert.Equal("urn:ruoyu:student-integration", claims.RootElement.GetProperty("aud").GetString());
                Assert.Equal("ruoyu.mistake", claims.RootElement.GetProperty("sub").GetString());
                requests.Add(request.Method);
                if (request.Method == HttpMethod.Post) {
                    Assert.Equal(prefix, request.RequestUri!.AbsolutePath);
                    Assert.Equal(input, await request.Content!.ReadAsByteArrayAsync());
                    Assert.Equal("image/png", request.Content.Headers.ContentType!.MediaType);
                    Assert.Equal(requestId.ToString("D"), request.Headers.GetValues("Idempotency-Key").Single());
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { success=true, data=new { imageId=image, sha256=hash, uploadSha256=hash, contentSha256=hash, revision=1, mimeType="image/png", byteLength=3 } }) };
                }
                Assert.Equal(prefix+"/"+image.ToString("D"), request.RequestUri!.AbsolutePath);
                if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.OK) { Content=JsonContent.Create(new {success=true}) };
                var content = new ByteArrayContent(corrupt ? [3,2,1] : input);
                content.Headers.ContentType = new("image/png");
                return new(HttpStatusCode.OK) {Content=content};
            }));
            var client = new StudentOriginalClient(http, settings);
            Assert.True(client.Enrolled("student"));
            Assert.False(client.Enrolled("Student"));
            var source = new ExtractionSource(requestId, "", "image/png", input.Length, hash, 2, 2, null);
            Assert.Equal(image, await client.AttachAsync("student",job,source,input,default));
            // Removing the list stops new enrollment but preserves existing holds.
            var retained = new ConfigurationBuilder().AddInMemoryCollection(
                config.AsEnumerable().Where(p => !p.Key.Contains("EnabledStudents"))).Build();
            // Stale overrides must not change the service identity on reads or releases.
            retained[section + "Issuer"] = "obsolete-issuer";
            retained[section + "Audience"] = "obsolete-audience";
            retained[section + "Subject"] = "obsolete-subject";
            client = new StudentOriginalClient(http, StudentOriginalSettings.Read(retained));
            Assert.False(client.Enrolled("student"));
            if (corrupt) {
                var err = await Assert.ThrowsAsync<ExtractionException>(() => client.ReadAsync("student",job,image,source,default));
                Assert.Equal("source_bytes_conflict", err.Code);
            } else {
                Assert.Equal(input, await client.ReadAsync("student",job,image,source,default));
                await client.ReleaseAsync("student",job,image,default);
                Assert.Equal([HttpMethod.Post,HttpMethod.Get,HttpMethod.Delete], requests);
            }
        } finally { File.Delete(path); }
    }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) => send(request);
    }
}
