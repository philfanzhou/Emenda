using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Host.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Emenda.Service.Tests;

public sealed partial class AdminConsoleEndpointTests
{
    [Fact]
    public async Task RemoteMcpKeysWithIdenticalLabelsCanBeRevokedIndependently()
    {
        using var factory = new AdminConsoleWebApplicationFactory(true);
        using var admin = factory.CreateClient();
        await AuthenticateWithCsrfAsync(factory, admin);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        const string keys = "/admin/api/mcp-keys";
        async Task<(Guid Id, string Token)> IssueAsync()
        {
            using var issued = await admin.PostAsJsonAsync(keys, new { caller = CallerName, studentId = "student-a", label = "WorkBuddy" }, ct);
            issued.EnsureSuccessStatusCode();
            var data = (await issued.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("data");
            return (data.GetProperty("id").GetGuid(), data.GetProperty("token").GetString()!);
        }

        var oldKey = await IssueAsync();
        var newKey = await IssueAsync();
        Assert.NotEqual(oldKey.Id, newKey.Id);
        var before = await admin.GetStringAsync("/admin/api/callers", ct);
        Assert.Contains(oldKey.Id.ToString(), before);
        Assert.Contains(newKey.Id.ToString(), before);
        using var agent = factory.CreateClient();
        var options = await RemoteMcpSetupTests.ReadOptionsAsync(agent, new Uri(agent.BaseAddress!, "/setup"), newKey.Token, ct);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(options, agent), cancellationToken: ct);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{keys}/{oldKey.Id}", ct)).StatusCode);
        var after = await admin.GetStringAsync("/admin/api/callers", ct);
        Assert.DoesNotContain(oldKey.Id.ToString(), after);
        Assert.Contains(newKey.Id.ToString(), after);
        using var revoked = factory.CreateClient();
        revoked.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldKey.Token);
        using var rejected = await revoked.PostAsJsonAsync("/mcp", new { }, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        var result = await client.CallToolAsync("mistake_summary", cancellationToken: ct);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.False(result.IsError is true, text);
        Assert.Equal(0, JsonSerializer.Deserialize<JsonElement>(text).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task RemoteMcpRequiresItsOwnCredentialAndRestrictsEveryToolToTheGrant()
    {
        using var factory = new AdminConsoleWebApplicationFactory(true);
        using var admin = factory.CreateClient();
        using var agent = factory.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        const string keys = "/admin/api/mcp-keys";
        var grant = new { caller = CallerName, studentId = "student-a", label = "WorkBuddy" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsJsonAsync(keys, grant, ct)).StatusCode);
        await AuthenticateWithCsrfAsync(factory, admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(keys, new { caller = CallerName }, ct)).StatusCode);
        var csrf = admin.DefaultRequestHeaders.GetValues("X-CSRF-TOKEN").Single();
        admin.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync(keys, grant, ct)).StatusCode);
        admin.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf);
        using var issued = await admin.PostAsJsonAsync(keys, grant, ct);
        issued.EnsureSuccessStatusCode();
        var data = (await issued.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("data");
        var token = data.GetProperty("token").GetString()!;
        var keyId = data.GetProperty("id").GetGuid();
        var store = factory.Services.GetRequiredService<DynamicCallerStore>();
        Assert.DoesNotContain(token, await File.ReadAllTextAsync(store.Path, ct));
        var listing = await admin.GetStringAsync("/admin/api/callers", ct);
        Assert.Contains(keyId.ToString(), listing);
        Assert.DoesNotContain(token, listing);
        Assert.DoesNotContain("digest", listing);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsJsonAsync("/mcp", new { }, ct)).StatusCode);
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CallerKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsJsonAsync("/mcp", new { }, ct)).StatusCode);
        await AssertProductStatusAsync(factory, token, HttpStatusCode.Unauthorized);
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        agent.DefaultRequestHeaders.Add("Origin", "https://untrusted.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync("/mcp", new { }, ct)).StatusCode);
        agent.DefaultRequestHeaders.Remove("Origin");

        static MistakeItemEntity Item(string student, string caller, bool withdrawn = false) => new()
        {
            StudentId = student, Subject = 2, Grade = 5, WithdrawnAt = withdrawn ? DateTimeOffset.UtcNow : null, SourceCaller = caller,
            SourceUploadId = $"extract:{Guid.NewGuid():N}",
            Content = """{"statement":"synthetic","referenceAnswer":"42","evidence":"private-evidence"}"""
        };
        var allowed = Item("student-a", CallerName);
        var pictures = new[] { ExtractionTestImages.Page(1).Content, ExtractionTestImages.Page(2).Content };
        var excluded = new[] { Item("student-b", CallerName), Item("student-a", "foreign"),
            Item("student-a", CallerName, withdrawn: true) };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MistakeDbContext>();
            var storage = scope.ServiceProvider.GetRequiredService<IOssService>();
            var job = Guid.Parse(allowed.SourceUploadId["extract:".Length..]);
            foreach (var png in pictures)
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(png));
                var path = await storage.UploadAsync(png, $"{hash}-{hash}.png", "image/png",
                    OssBucket.Mistakes, $"extractions/{job:N}/versions/{Guid.NewGuid():N}");
                allowed.SourceRegions.Add(new() { SourceImagePath = path });
            }
            // The hidden items must also have readable bytes so a missing scope check would return an image.
            foreach (var hidden in excluded)
            {
                hidden.SourceUploadId = allowed.SourceUploadId;
                hidden.SourceRegions = allowed.SourceRegions;
            }
            db.MistakeItems.Add(allowed);
            db.MistakeItems.AddRange(excluded);
            await db.SaveChangesAsync(ct);
        }
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(agent.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp
        }, agent);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        var standalone = await client.ListToolsAsync(new ListToolsRequestParams(), ct);
        Assert.Null(standalone.Meta?["ruoyu.study/provider"]);
        Assert.Equal(new[] { "get_mistake", "get_mistake_image", "list_mistakes", "mistake_summary" }, tools.Select(t => t.Name).Order());
        foreach (var tool in tools) Assert.DoesNotContain("studentId", tool.JsonSchema.ToString());

        async Task<JsonElement> Call(string name, Dictionary<string, object?>? args = null)
        {
            var result = await client.CallToolAsync(name, args, cancellationToken: ct);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            Assert.False(result.IsError is true, text);
            Assert.DoesNotContain("private-", text);
            Assert.DoesNotContain("student-a", text);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        Assert.Equal(1, (await Call("mistake_summary")).GetProperty("total").GetInt32());
        var items = (await Call("list_mistakes", new() { ["subject"] = 2 })).GetProperty("items");
        Assert.Equal(allowed.Id, Assert.Single(items.EnumerateArray()).GetProperty("id").GetGuid());
        var detail = await Call("get_mistake", new() { ["id"] = allowed.Id });
        Assert.Equal("42", detail.GetProperty("referenceAnswer").GetString());
        Assert.Equal(pictures.Length, detail.GetProperty("imageCount").GetInt32());
        async Task<CallToolResult> Image(Guid id, int index) =>
            await client.CallToolAsync("get_mistake_image", new Dictionary<string, object?> { ["id"] = id, ["index"] = index }, cancellationToken: ct);
        for (var i = 0; i < pictures.Length; i++)
        {
            var response = await Image(allowed.Id, i);
            Assert.False(response.IsError is true);
            var image = Assert.IsType<ImageContentBlock>(Assert.Single(response.Content));
            Assert.Equal("image/png", image.MimeType);
            Assert.Equal(pictures[i], image.DecodedData.ToArray());
        }
        async Task<string> Denied(Guid id, int index)
        {
            var response = await Image(id, index);
            Assert.True(response.IsError);
            return Assert.IsType<TextContentBlock>(Assert.Single(response.Content)).Text;
        }
        var missing = await Denied(Guid.NewGuid(), 0);
        Assert.Equal(missing, await Denied(allowed.Id, -1));
        Assert.Equal(missing, await Denied(allowed.Id, pictures.Length));
        foreach (var hidden in excluded) Assert.Equal(missing, await Denied(hidden.Id, 0));
        foreach (var hidden in excluded)
            Assert.True((await client.CallToolAsync("get_mistake", new Dictionary<string, object?> { ["id"] = hidden.Id }, cancellationToken: ct)).IsError);
        Assert.True((await client.CallToolAsync("list_mistakes", new Dictionary<string, object?> { ["page"] = 0 }, cancellationToken: ct)).IsError);
        await store.UpsertAsync(CallerName, "rotated", "admin", "");
        await store.UpdateAsync(CallerName, false, null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsJsonAsync("/mcp", new { }, ct)).StatusCode);
        await store.UpdateAsync(CallerName, true, null);
        Assert.Equal(1, (await Call("mistake_summary")).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{keys}/{keyId}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsJsonAsync("/mcp", new { }, ct)).StatusCode);
        Assert.Empty(await new DynamicCallerStore(store.Path, NullLogger<DynamicCallerStore>.Instance).ListMcpKeysAsync(ct));
    }
}
