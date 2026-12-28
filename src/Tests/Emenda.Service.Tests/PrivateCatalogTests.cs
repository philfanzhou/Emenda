using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Host.Mcp;
using Emenda.Host.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Emenda.Service.Tests;

public sealed class PrivateCatalogTests : IDisposable
{
    private const string Setting = "Emenda__Mcp__GatewayOnly";
    private readonly string? previous = Environment.GetEnvironmentVariable(Setting);
    private readonly RSA signer = RSA.Create(2048);
    private readonly StandaloneWebApplicationFactory factory;

    public PrivateCatalogTests()
    {
        Environment.SetEnvironmentVariable(Setting, "true");
        factory = new StandaloneWebApplicationFactory(null);
        var trust = factory.Services.GetRequiredService<IConfiguration>()
            .GetSection(PortalStudentAssertion.ConfigurationSection + ":0");
        var claims = PortalStudentAssertionTests.Claims();
        trust["CallerName"] = StandaloneWebApplicationFactory.CallerName;
        trust["Issuer"] = (string)claims["iss"];
        trust["Audience"] = (string)claims["aud"];
        trust["PublicKeyPem"] = signer.ExportSubjectPublicKeyInfoPem();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Setting, previous);
        factory.Dispose();
        signer.Dispose();
    }

    private HttpClient Agent(string? operation, Action<Dictionary<string, object>>? change = null)
    {
        var claims = PortalStudentAssertionTests.Claims();
        claims["purpose"] = operation == null ? "mcp-read" : "mcp-read:" + operation;
        claims["route"] = "/api/mcp";
        claims["caller"] = StandaloneWebApplicationFactory.CallerName;
        change?.Invoke(claims);
        var http = factory.Client();
        if (operation != null) http.DefaultRequestHeaders.Add(PrivateCatalog.OperationHeader, operation);
        http.DefaultRequestHeaders.Add(PortalStudentAssertion.HeaderName, PortalStudentAssertionTests.Sign(signer, claims));
        return http;
    }

    private static Task<McpClient> ConnectAsync(HttpClient http, CancellationToken ct) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/api/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, http), cancellationToken: ct);

    private sealed class Example : IExamHandler
    {
        public IReadOnlyCollection<string> Operations => ["list_exams"];
        public Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct) =>
            Task.FromResult<object>(new { count = 0 });
    }

    [Fact]
    public async Task OnlyExactSignedCallsReachRegisteredOperationsAsync()
    {
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<IExamHandler>(services);
            services.AddScoped<IExamHandler, Example>();
        }));
        var settings = host.Services.GetRequiredService<IConfiguration>();
        foreach (var pair in factory.Services.GetRequiredService<IConfiguration>()
            .GetSection(PortalStudentAssertion.ConfigurationSection + ":0").GetChildren()) settings[pair.Path] = pair.Value;
        settings["Emenda:Mcp:ExamOperations"] = "true";
        settings["Emenda:Mcp:ExamCaller"] = StandaloneWebApplicationFactory.CallerName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var http = host.CreateClient();
        using var discovery = Agent("tools/list");
        foreach (var h in discovery.DefaultRequestHeaders) http.DefaultRequestHeaders.Add(h.Key, h.Value);
        await using var catalog = await ConnectAsync(http, ct);
        var tools = await catalog.ListToolsAsync(cancellationToken: ct);
        Assert.Equal(5, tools.Count);
        Assert.Contains(tools, t => t.Name == "list_exams");
        var id = Guid.NewGuid();
        var hash = ExamDelegation.Hash("{}"u8);
        var delegation = $"v1.{Guid.NewGuid():D}.{Guid.NewGuid():D}.{Guid.Empty:D}.2.{id:D}.{Guid.NewGuid():D}.{hash}";
        using var signed = Agent("list_exams", c =>
        {
            c["purpose"] = "mcp-exam:list_exams:" + delegation;
            c["sub"] = Guid.NewGuid().ToString();
        });
        using var agent = host.CreateClient();
        foreach (var h in signed.DefaultRequestHeaders) agent.DefaultRequestHeaders.Add(h.Key, h.Value);
        agent.DefaultRequestHeaders.Add(ExamDelegation.Header, delegation);
        await using var client = await ConnectAsync(agent, ct);
        var args = new Dictionary<string, object?> { ["requestId"] = id, ["subject"] = 2, ["payload"] = "{}" };
        Assert.False((await client.CallToolAsync("list_exams", args, cancellationToken: ct)).IsError is true);
        Assert.True((await client.CallToolAsync("get_exam", args, cancellationToken: ct)).IsError);
        args["payload"] = "{ }";
        Assert.True((await client.CallToolAsync("list_exams", args, cancellationToken: ct)).IsError);
        agent.DefaultRequestHeaders.Remove(ExamDelegation.Header);
        agent.DefaultRequestHeaders.Add(ExamDelegation.Header, delegation.Replace(".2.", ".3."));
        using var rejected = await agent.PostAsJsonAsync("/api/mcp", new { }, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public void UrlSafePartFitsEvenWhenEveryStandardCharacterWouldBeEscaped()
    {
        var bytes = Convert.FromBase64String(new string('+', ExamTransport.PartSize * 4 / 3));
        var encoded = Convert.ToBase64String(bytes).Replace('+', '-');
        var payload = JsonSerializer.Serialize(new { stage = "part", part = 0, data = encoded, sha256 = ExamDelegation.Hash(bytes) });
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(new { payload }).Length < 40000);
        Assert.Equal(bytes, ExamTransport.DecodePart(encoded));
        Assert.Equal(new byte[] { 255 }, ExamTransport.DecodePart("_w"));
    }

    [Fact]
    public void ReassembledDataCannotInjectIdentityOrAmbiguousKeys()
    {
        Assert.Throws<Emenda.Service.Intake.ExtractionException>(() =>
            ExamTransport.Parse("""{"entries":[{"ActorId":"me"}]}"""u8.ToArray()));
        Assert.ThrowsAny<JsonException>(() => ExamTransport.Parse("""{"x":1,"x":2}"""u8.ToArray()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PackagedFilesMatchScopedResourcesByteForByteAsync(bool exams, bool records)
    {
        var config = factory.Services.GetRequiredService<IConfiguration>();
        config["Emenda:Mcp:ExamOperations"] = exams.ToString();
        config["Emenda:Mcp:ExamRecords"] = records.ToString();
        config["Emenda:Mcp:ExamCaller"] = StandaloneWebApplicationFactory.CallerName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var http = Agent("resources/list");
        await using var catalog = await ConnectAsync(http, ct);
        var list = await catalog.ListResourcesAsync(new ListResourcesRequestParams(), ct);
        var root = Path.Combine(AppContext.BaseDirectory, "Mcp", "Skills");
        var local = Directory.EnumerateFiles(exams ? root : Path.Combine(root, TeachingBundle.Name), "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(path => records || !path.StartsWith(ExamTeaching.RecordGuide.Name + "/", StringComparison.Ordinal))
            .ToDictionary(path => path, path => File.ReadAllBytes(Path.Combine(root, path)));
        Assert.Equal(records ? 26 : exams ? 21 : 3, local.Count);
        var expected = local.ToDictionary(item => $"skill://emenda/{item.Key}?sha256={ExamDelegation.Hash(item.Value)}",
            item => item.Value);
        if (exams)
        {
            foreach (var release in ExamTeaching.Retained)
            {
                if (!records && release.Name == ExamTeaching.RecordGuide.Name) continue;
                var bundle = TeachingBundle.LoadEmbedded(release, retained: true);
                Assert.True(bundle.Available);
                foreach (var resource in bundle.List().Resources)
                {
                    var content = Assert.IsType<TextResourceContents>(Assert.Single(bundle.Read(resource.Uri).Contents));
                    expected.TryAdd(resource.Uri, Encoding.UTF8.GetBytes(content.Text));
                }
            }
        }
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), list.Resources.Select(r => r.Uri).Order(StringComparer.Ordinal));
        using var reader = Agent("resources/read");
        await using var client = await ConnectAsync(reader, ct);
        foreach (var entry in list.Resources)
        {
            var resource = await client.ReadResourceAsync(entry.Uri, cancellationToken: ct);
            var file = Assert.IsType<TextResourceContents>(Assert.Single(resource.Contents));
            var data = expected[entry.Uri];
            Assert.StartsWith("skill://emenda/" + entry.Name + "?sha256=", entry.Uri);
            Assert.Equal(data, Encoding.UTF8.GetBytes(file.Text));
            Assert.EndsWith("?sha256=" + Convert.ToHexStringLower(SHA256.HashData(data)), file.Uri);
        }
        var uri = list.Resources[0].Uri;
        await Assert.ThrowsAnyAsync<McpException>(() => catalog.ReadResourceAsync(uri, cancellationToken: ct).AsTask());
        using var legacy = Agent(null);
        await using var old = await ConnectAsync(legacy, ct);
        await Assert.ThrowsAnyAsync<McpException>(() => old.ReadResourceAsync(uri, cancellationToken: ct).AsTask());
    }

    [Fact]
    public async Task DamagedTeachingPackageDoesNotDisableExistingReadsAsync()
    {
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var trust = config.GetSection(PortalStudentAssertion.ConfigurationSection + ":0");
        using var broken = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services => services.AddSingleton(TeachingBundle.Load(_ => "{"u8.ToArray())));
        });
        var settings = broken.Services.GetRequiredService<IConfiguration>();
        foreach (var pair in trust.GetChildren()) settings[pair.Path] = pair.Value;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var http = broken.CreateClient();
        using var headers = Agent("resources/list");
        foreach (var h in headers.DefaultRequestHeaders) http.DefaultRequestHeaders.Add(h.Key, h.Value);
        await using var catalog = await ConnectAsync(http, ct);
        Assert.Empty((await catalog.ListResourcesAsync(new ListResourcesRequestParams(), ct)).Resources);
        using var read = broken.CreateClient();
        using var legacy = Agent(null);
        foreach (var h in legacy.DefaultRequestHeaders) read.DefaultRequestHeaders.Add(h.Key, h.Value);
        await using var client = await ConnectAsync(read, ct);
        Assert.False((await client.CallToolAsync("mistake_summary", cancellationToken: ct)).IsError is true);
    }

    [Fact]
    public async Task CatalogMatchesApprovedV1AndCannotInvokeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var http = Agent("tools/list");
        await using var client = await ConnectAsync(http, ct);
        var result = await client.ListToolsAsync(new ListToolsRequestParams(), ct);
        var json = result.Meta![PrivateCatalog.MetadataKey]!.ToJsonString();
        Assert.DoesNotContain(StandaloneWebApplicationFactory.CallerKey, json);
        Assert.DoesNotContain("Student-42_ABC", json);
        var descriptor = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal("emenda", descriptor.GetProperty("provider").GetString());
        Assert.Equal(1, descriptor.GetProperty("version").GetInt32());
        Assert.Equal(4, result.Tools.Count);
        var ops = descriptor.GetProperty("operations").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        Assert.Equal(4, ops.Count);
        foreach (var tool in result.Tools)
        {
            var op = ops[tool.Name];
            Assert.Equal("read", op.GetProperty("effect").GetString());
            Assert.Equal(tool.Name, op.GetProperty("permission").GetString());
            Assert.True(JsonElement.DeepEquals(tool.InputSchema, op.GetProperty("inputSchema")));
        }
        Assert.True((await client.CallToolAsync("mistake_summary", cancellationToken: ct)).IsError);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mistake_summary")]
    public async Task LegacyAndScopedReadsRejectWritesAndLearnerOverridesAsync(string? operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var http = Agent(operation);
        await using var client = await ConnectAsync(http, ct);
        Assert.False((await client.CallToolAsync("mistake_summary", cancellationToken: ct)).IsError is true);
        var injected = new Dictionary<string, object?> { ["studentId"] = "other" };
        Assert.True((await client.CallToolAsync("mistake_summary", injected, cancellationToken: ct)).IsError);
        Assert.True((await client.CallToolAsync("save_exam_score", cancellationToken: ct)).IsError);
        if (operation != null)
            Assert.True((await client.CallToolAsync("list_mistakes", cancellationToken: ct)).IsError);
    }

    [Fact]
    public async Task SignedReadCannotSelectAnotherLearnersItemAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MistakeDbContext>();
        var item = new MistakeItemEntity
        {
            StudentId = "another-student", SourceCaller = StandaloneWebApplicationFactory.CallerName,
            SourceUploadId = "test", Subject = 2, Grade = 5, ReviewStatus = (int)ReviewStatus.Confirmed,
            Content = """{"statement":"fixture-only"}"""
        };
        db.MistakeItems.Add(item);
        await db.SaveChangesAsync(ct);
        var args = new Dictionary<string, object?> { ["id"] = item.Id };
        using var http = Agent("get_mistake");
        await using var client = await ConnectAsync(http, ct);
        Assert.True((await client.CallToolAsync("get_mistake", args, cancellationToken: ct)).IsError);
        using var owner = Agent("get_mistake", c => c["sub"] = item.StudentId);
        await using var authorized = await ConnectAsync(owner, ct);
        Assert.False((await authorized.CallToolAsync("get_mistake", args, cancellationToken: ct)).IsError is true);
    }

    [Fact]
    public async Task InvalidDelegationsAreRejectedBeforeDispatchAsync()
    {
        foreach (var (field, value) in new (string, object)[]
        {
            ("caller", "other"), ("sub", ""), ("aud", "another"), ("exp", 1L),
            ("purpose", "mcp-read"), ("purpose", "mcp-read:list_mistakes"), ("route", "/mcp")
        })
        {
            using var http = Agent("mistake_summary", claims => claims[field] = value);
            using var response = await http.PostAsJsonAsync("/api/mcp", new { });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }
}
