using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Emenda.Host.Mcp;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Emenda.Service.Tests;

public sealed class RemoteMcpPairingTests
{
    private const string Origin = "https://example.test";
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Portal : HttpMessageHandler
    {
        public string Student = "student-a";
        public bool Offline;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            if (Offline) return new(HttpStatusCode.ServiceUnavailable);
            if (message.Method == HttpMethod.Post)
            {
                Assert.Equal("/api/auth/password-login", message.RequestUri!.AbsolutePath);
                var login = await message.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal(2, login.EnumerateObject().Count());
                if (login.GetProperty("password").GetString() != "fixture") return new(HttpStatusCode.Unauthorized);
            }
            else
            {
                Assert.Equal("/api/auth/me", message.RequestUri!.AbsolutePath);
                Assert.Equal("Bearer portal-only", message.Headers.Authorization?.ToString());
            }
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    success = true, accessToken = "portal-only", refreshToken = "never-return",
                    expiresIn = 600, studentLookupConfirmed = true,
                    students = new[] { new { id = Student, name = "Synthetic" } }
                })
            };
        }
    }

    [Fact]
    public async Task GatewayOnlyRemovesStandaloneRoutesAndRejectsUnsignedCalls()
    {
        const string setting = "Emenda__Mcp__GatewayOnly";
        var previous = Environment.GetEnvironmentVariable(setting);
        try
        {
            Environment.SetEnvironmentVariable(setting, "true");
            using var host = new StandaloneWebApplicationFactory(null);
            using var http = host.CreateClient();
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/setup")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/mcp", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/mcp", new { })).StatusCode);
            http.DefaultRequestHeaders.Add("X-Emenda-Api-Key", StandaloneWebApplicationFactory.CallerKey);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/mcp", new { })).StatusCode);
        }
        finally { Environment.SetEnvironmentVariable(setting, previous); }
    }

    [Fact]
    public async Task DeviceRequiresSeparateConsentAndRechecksOwnershipOnEveryRequest()
    {
        var clock = new Clock();
        using var portal = new Portal();
        using var backend = new HttpClient(portal) { BaseAddress = new Uri("https://portal.example.test") };
        using var standalone = new StandaloneWebApplicationFactory(null);
        using var host = standalone.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new McpPairing(backend, Origin, StandaloneWebApplicationFactory.CallerName, clock))));
        using var agent = host.CreateClient();
        using var human = host.CreateClient();
        human.DefaultRequestHeaders.Add("Origin", Origin);
        using var page = await human.GetAsync("/setup/authorize");
        page.EnsureSuccessStatusCode();
        Assert.Contains("connect-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        var consent = await page.Content.ReadAsStringAsync();
        Assert.Contains("复制自检提示词", consent);
        Assert.Contains("不要重新配对、修改配置或展示凭据和学生数据", consent);
        Assert.Equal(HttpStatusCode.Forbidden, (await human.PostAsync("/setup/device", null)).StatusCode);
        async Task<(string Code, string Device)> Begin()
        {
            agent.DefaultRequestHeaders.Authorization = null;
            using var result = await agent.PostAsync("/setup/device", null);
            result.EnsureSuccessStatusCode();
            Assert.True(result.Headers.CacheControl!.NoStore);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            return (json.GetProperty("user_code").GetString()!, json.GetProperty("device_code").GetString()!);
        }
        async Task<HttpResponseMessage> Poll(string device)
        {
            agent.DefaultRequestHeaders.Authorization = new("Bearer", device);
            return await agent.PostAsync("/setup/token", null);
        }
        async Task Login(string code)
        {
            var input = new { code, username = "synthetic", password = "fixture" };
            human.DefaultRequestHeaders.Authorization = null;
            Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync("/setup/login", input)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await human.PostAsJsonAsync("/setup/login",
                new { code, username = "synthetic", password = "wrong" })).StatusCode);
            using var result = await human.PostAsJsonAsync("/setup/login", input);
            result.EnsureSuccessStatusCode();
            var text = await result.Content.ReadAsStringAsync();
            Assert.DoesNotContain("portal-only", text);
            Assert.DoesNotContain("never-return", text);
            var ticket = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("ticket").GetString();
            human.DefaultRequestHeaders.Authorization = new("Bearer", ticket);
        }
        async Task<HttpStatusCode> Approve(string code, string? studentId) =>
            (await human.PostAsJsonAsync("/setup/approve", new { code, studentId, caller = "forged" })).StatusCode;
        async Task Progress(string code, string? state, bool stalled = false)
        {
            using var response = await human.PostAsJsonAsync("/setup/approve", new { code, action = "status" });
            Assert.True(response.Headers.CacheControl!.NoStore);
            if (state == null)
            {
                Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
                return;
            }
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(state, json.GetProperty("state").GetString());
            Assert.Equal(state == "waiting" ? 3 : 1, json.EnumerateObject().Count());
            if (state == "waiting")
            {
                Assert.Equal(stalled, json.GetProperty("stalled").GetBoolean());
                Assert.InRange(json.GetProperty("secondsLeft").GetInt32(), 1, 300);
            }
        }

        var (stale, expired) = await Begin();
        await Login(stale);
        await Progress(stale, null);
        Assert.Equal(HttpStatusCode.BadRequest, (await human.PostAsJsonAsync("/setup/approve",
            new { code = stale, action = "unknown" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await Approve(stale, "student-a"));
        clock.Now = clock.Now.AddMinutes(5);
        await Progress(stale, null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Poll(expired)).StatusCode);
        var (other, cancelled) = await Begin();
        var (code, device) = await Begin();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Poll(code + new string('0', 64))).StatusCode);
        await Login(other);
        var wrongTicket = human.DefaultRequestHeaders.Authorization;
        Assert.Equal(HttpStatusCode.Unauthorized, await Approve(code, "student-a"));
        Assert.Equal(HttpStatusCode.NoContent, await Approve(other, null));
        await Progress(other, null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Poll(cancelled)).StatusCode);
        await Login(code);
        Assert.Equal(HttpStatusCode.Forbidden, await Approve(code, "student-b"));
        portal.Student = "student-b";
        Assert.Equal(HttpStatusCode.Forbidden, await Approve(code, "student-a"));
        Assert.Equal(HttpStatusCode.Accepted, (await Poll(device)).StatusCode);
        portal.Student = "student-a";
        Assert.Equal(HttpStatusCode.NoContent, await Approve(code, "student-a"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Approve(code, "student-a"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Approve(code, null));
        var receipt = human.DefaultRequestHeaders.Authorization;
        var status = new { code, action = "status" };
        human.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await human.PostAsJsonAsync("/setup/approve", status)).StatusCode);
        agent.DefaultRequestHeaders.Authorization = receipt;
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync("/setup/approve", status)).StatusCode);
        human.DefaultRequestHeaders.Authorization = wrongTicket;
        await Progress(code, null);
        human.DefaultRequestHeaders.Authorization = receipt;
        await Progress(code, "waiting");
        var (second, differentDevice) = await Begin();
        clock.Now = clock.Now.AddSeconds(21);
        Assert.Equal(HttpStatusCode.Accepted, (await Poll(differentDevice)).StatusCode);
        await Progress(second, null);
        await Progress(code, "waiting", stalled: true);
        var replies = await Task.WhenAll(Poll(device), Poll(device));
        Assert.Single(replies, x => x.StatusCode == HttpStatusCode.Unauthorized);
        var success = Assert.Single(replies, x => x.IsSuccessStatusCode);
        var key = (await success.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        await Progress(code, "issued");
        await Progress(second, null);
        agent.DefaultRequestHeaders.Authorization = null;
        var options = await RemoteMcpSetupTests.ReadOptionsAsync(agent, new Uri(agent.BaseAddress!, "/setup"), key, default);
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(options, agent));
        Assert.Equal(4, (await client.ListToolsAsync()).Count);
        await Progress(code, "issued");
        Assert.False((await client.CallToolAsync("mistake_summary")).IsError is true);
        await Progress(code, "verified");
        clock.Now = clock.Now.AddMinutes(5);
        await Progress(code, null);
        Assert.Equal(4, (await client.ListToolsAsync()).Count);
        agent.DefaultRequestHeaders.Authorization = new("Bearer", key);
        portal.Offline = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await agent.PostAsync("/mcp", null)).StatusCode);
        portal.Offline = false;
        portal.Student = "student-b";
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsync("/mcp", null)).StatusCode);
        await Progress(code, null);
        portal.Student = "student-a";
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsync("/mcp", null)).StatusCode);

        foreach (var revoke in new[] { true, false })
        {
            (code, device) = await Begin();
            await Login(code);
            Assert.Equal(HttpStatusCode.NoContent, await Approve(code, "student-a"));
            using var response = await Poll(device);
            var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (revoke) Assert.Equal(HttpStatusCode.NoContent, (await agent.PostAsync("/setup/revoke", null)).StatusCode);
            else clock.Now = clock.Now.AddMinutes(10);
            await Progress(code, null);
            Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsync("/mcp", null)).StatusCode);
        }
    }
}
