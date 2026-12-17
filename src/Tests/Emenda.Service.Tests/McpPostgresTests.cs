using System.Text.Json;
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
    public async Task StreamableHttpReadsConfirmedRecordsWithPersistedKeyOnPostgres()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        const string student = "synthetic-student";
        await using var db = database.CreateContext();
        var item = new MistakeItemEntity
        {
            StudentId = student, SourceUploadId = "legacy-fixture", Subject = 2, Grade = 5,
            ReviewStatus = (int)ReviewStatus.Confirmed
        };
        db.MistakeItems.Add(item);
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
                var transport = new HttpClientTransport(await RemoteMcpSetupTests.ReadOptionsAsync(http, setup, token, ct));
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                Assert.Equal(new[] { "get_mistake", "list_mistakes", "mistake_summary" }, tools.Select(t => t.Name).Order());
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
            });
            Assert.DoesNotContain(token, run.Output);
            Assert.DoesNotContain(student, run.Output);
        }
        finally { File.Delete(path); }
    }
}
