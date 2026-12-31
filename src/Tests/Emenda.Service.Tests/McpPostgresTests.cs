using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Host.Security;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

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
                ReviewStatus = (int)ReviewStatus.Confirmed
            });
        await db.SaveChangesAsync();
        using var signer = RSA.Create(2048);
        var port = HostProcess.GetAvailablePort();
        const string trust = "Emenda__Security__PortalStudentAssertions__0__";
        var claims = PortalStudentAssertionTests.Claims();
        claims["caller"] = HostProcess.HostCallerName;
        claims["route"] = "/api/mcp";
        claims["purpose"] = "mcp-read";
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
            var options = new HttpClientTransportOptions
            {
                Endpoint = new Uri($"http://127.0.0.1:{port}/api/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["X-Emenda-Api-Key"] = HostProcess.HostCallerKey,
                    ["X-Emenda-Student-Assertion"] = PortalStudentAssertionTests.Sign(signer, claims)
                }
            };
            await using var client = await McpClient.CreateAsync(new HttpClientTransport(options), cancellationToken: ct);
            var result = await client.CallToolAsync("mistake_summary", cancellationToken: ct);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            Assert.Equal(1, JsonSerializer.Deserialize<JsonElement>(text).GetProperty("total").GetInt32());
        });
    }

    [Fact]
    public async Task StreamableHttpReadsConfirmedRecordsWithPersistedKeyOnPostgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        const string student = "synthetic-student";
        await using var db = database.CreateContext();
        static MistakeItemEntity Item(string studentId, ReviewStatus status) => new()
        {
            StudentId = studentId, SourceUploadId = "legacy-fixture", Subject = 2, Grade = 5,
            ReviewStatus = (int)status
        };
        var item = Item(student, ReviewStatus.Confirmed);
        var excluded = new[]
        {
            Item("another-student", ReviewStatus.Confirmed),
            Item(student, ReviewStatus.PendingReview),
            Item(student, ReviewStatus.Rejected)
        };
        db.MistakeItems.Add(item);
        db.MistakeItems.AddRange(excluded);
        await db.SaveChangesAsync();

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """{"version":1,"callers":[]}""");
            var store = new DynamicCallerStore(path, NullLogger<DynamicCallerStore>.Instance);
            var (_, token) = await store.IssueMcpKeyAsync(HostProcess.HostCallerName, student, "smoke", "admin", default);
            var port = HostProcess.GetAvailablePort();
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings__Emenda"] = database.Connection,
                ["Mistake__Http__Port"] = port.ToString(),
                ["Emenda__Security__DynamicCallers__Path"] = path
            };
            var run = await HostProcess.RunHostAsync([], settings, waitForStartup: true, duringStartup: async ct =>
            {
                using var http = new HttpClient();
                await HostProcess.WaitForRootAsync(http, port, ct);
                var setup = new Uri($"http://127.0.0.1:{port}/setup");
                foreach (var credential in new[] { null, HostProcess.HostCallerKey })
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(setup, "/mcp"));
                    if (credential is not null)
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
                    using var response = await http.SendAsync(request, ct);
                    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                    Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
                    Assert.True(response.Headers.CacheControl?.NoStore);
                }
                using (var request = new HttpRequestMessage(HttpMethod.Post, new Uri(setup, "/mcp")))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Headers.Add("Origin", "https://untrusted.invalid");
                    using var response = await http.SendAsync(request, ct);
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                }
                var transport = new HttpClientTransport(await RemoteMcpSetupTests.ReadOptionsAsync(http, setup, token, ct));
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                Assert.Equal(new[] { "get_mistake", "get_mistake_image", "list_mistakes", "mistake_summary" }, tools.Select(t => t.Name).Order());
                async Task<JsonElement> Call(string tool, Dictionary<string, object?>? args = null)
                {
                    var response = await client.CallToolAsync(tool, args, cancellationToken: ct);
                    var text = Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text;
                    Assert.False(response.IsError is true, text);
                    return JsonSerializer.Deserialize<JsonElement>(text);
                }
                Assert.Equal(1, (await Call("mistake_summary")).GetProperty("total").GetInt32());
                var list = await Call("list_mistakes", new() { ["grade"] = 5 });
                Assert.Equal(item.Id, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
                var detail = await Call("get_mistake", new() { ["id"] = item.Id });
                Assert.Equal(item.Id, detail.GetProperty("id").GetGuid());
                Assert.Equal(0, detail.GetProperty("imageCount").GetInt32());

                // Legacy rows have no analysis text; preview cases use the extraction writer.
                var job = Guid.NewGuid();
                ExtractionJobFixture.AddSucceededJob(db, job, "caller:" + HostProcess.HostCallerName);
                item.SourceUploadId = $"extract:{job:N}";
                foreach (var (prefixLength, suffix, previewLength, truncated) in new[]
                {
                    (159, "\U0001D465 tail", 159, true),
                    (159, "\U00020000 tail", 159, true),
                    (158, "\U0001D465 tail", 160, true),
                    (159, "a", 160, false),
                    (160, "tail", 160, true)
                })
                {
                    var statement = new string('a', prefixLength) + suffix;
                    MistakeSource.SetAnalysis(item, JsonSerializer.Serialize(new { statement, sourceVersion = 1 }));
                    await db.SaveChangesAsync(ct);
                    var preview = Assert.Single((await Call("list_mistakes")).GetProperty("items").EnumerateArray());
                    Assert.Equal(statement[..previewLength] + (truncated ? "…" : ""), preview.GetProperty("statement").GetString());
                    var full = await Call("get_mistake", new() { ["id"] = item.Id });
                    Assert.Equal(statement, full.GetProperty("statement").GetString());
                }

                async Task<string> Denied(Guid id)
                {
                    var response = await client.CallToolAsync("get_mistake", new Dictionary<string, object?> { ["id"] = id }, cancellationToken: ct);
                    Assert.True(response.IsError);
                    return Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text;
                }
                var missing = await Denied(Guid.NewGuid());
                foreach (var hidden in excluded) Assert.Equal(missing, await Denied(hidden.Id));

                db.MistakeItems.Remove(item);
                await db.SaveChangesAsync(ct);
                var emptySummary = await Call("mistake_summary");
                Assert.Equal(0, emptySummary.GetProperty("total").GetInt32());
                Assert.Empty(emptySummary.GetProperty("groups").EnumerateArray());
                var emptyList = await Call("list_mistakes");
                Assert.Empty(emptyList.GetProperty("items").EnumerateArray());
                Assert.True(!emptyList.TryGetProperty("nextPage", out var nextPage) || nextPage.ValueKind == JsonValueKind.Null);

                // Re-use an issued token against the running server after changing the product grant.
                await DynamicCallerStore.InitializeAsync(store, database.Connection, [HostProcess.HostCallerName], false, ct);
                await store.UpsertAsync(HostProcess.HostCallerName, "replacement", "admin", "", ct);
                async Task CheckRevoked(string[] scopes, DateTimeOffset? expiry)
                {
                    await store.UpdateAsync(HostProcess.HostCallerName, null, null, ct: ct, scopes: scopes,
                        expiresAt: expiry, replaceExpiry: true);
                    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(setup, "/mcp"));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var response = await http.SendAsync(request, ct);
                    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                }
                await CheckRevoked(["review.read"], null);
                await CheckRevoked(["product.access"], DateTimeOffset.UnixEpoch);
            });
            Assert.DoesNotContain(token, run.Output);
            Assert.DoesNotContain(student, run.Output);
        }
        finally { File.Delete(path); }
    }
}
