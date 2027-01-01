using System.Net.Http.Json;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Host.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace Emenda.Service.Tests;

public sealed class McpPostgresTests
{
    [Fact]
    public async Task GatewayReadsOnlyTheSignedStudentThroughTheProductRoute()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        foreach (var student in new[] { "fixture-a", "fixture-b" })
            db.MistakeItems.Add(new MistakeItemEntity
            {
                StudentId = student, SourceUploadId = "legacy-fixture", Subject = 2, Grade = 5,
            });
        await db.SaveChangesAsync();
        using var signer = RSA.Create(2048);
        var port = HostProcess.GetAvailablePort();
        const string trust = "Emenda__Security__PortalStudentAssertions__0__";
        var claims = PortalStudentAssertionTests.Claims();
        claims["caller"] = HostProcess.HostCallerName;
        claims["route"] = "/api/learning/operations";
        claims["purpose"] = "mcp-read:mistake_summary";
        claims["sub"] = "fixture-a";
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings__Emenda"] = database.Connection,
            ["Mistake__Http__Port"] = port.ToString(),
            ["Emenda__Mcp__GatewayOnly"] = "true",
            [trust + "CallerName"] = HostProcess.HostCallerName,
            [trust + "Issuer"] = (string)claims["iss"],
            [trust + "Audience"] = (string)claims["aud"],
            [trust + "PublicKeyPem"] = signer.ExportSubjectPublicKeyInfoPem()
        };
        await HostProcess.RunHostAsync([], settings, waitForStartup: true, duringStartup: async ct =>
        {
            using var http = new HttpClient();
            await HostProcess.WaitForRootAsync(http, port, ct);
            http.DefaultRequestHeaders.Add("X-Emenda-Api-Key", HostProcess.HostCallerKey);
            http.DefaultRequestHeaders.Add("X-Emenda-Student-Assertion", PortalStudentAssertionTests.Sign(signer, claims));
            var url = $"http://127.0.0.1:{port}/api/learning/operations";
            using var ok = await http.PostAsJsonAsync(url, new { name = "mistake_summary", arguments = new { } }, ct);
            ok.EnsureSuccessStatusCode();
            var json = await ok.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(1, json.GetProperty("data").GetProperty("total").GetInt32());
            using var wrong = await http.PostAsJsonAsync(url, new { name = "list_mistakes", arguments = new { } }, ct);
            Assert.Equal(401, (int)wrong.StatusCode);
        });
    }
}
