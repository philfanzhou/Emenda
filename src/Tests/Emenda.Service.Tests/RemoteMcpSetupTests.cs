using System.Net;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace Emenda.Service.Tests;

public sealed class RemoteMcpSetupTests
{
    [Fact]
    public async Task GuideIsPublicStaticAndReadOnlyWithoutAdminConfiguration()
    {
        using var factory = new StandaloneWebApplicationFactory(null);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/setup");
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Contains("form-action 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        var html = await response.Content.ReadAsStringAsync();
        var guide = html.Split("<summary>部分客户端的配置示例</summary>")[0];
        Assert.DoesNotContain("workbuddy", guide, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mcpServers", guide);
        Assert.Contains("POST /setup/device", guide);
        Assert.Contains("POST /setup/token", guide);
        Assert.Contains("复制自检提示词", guide);
        Assert.Contains("当前客户端已加载的 Emenda MCP 调用一次 mistake_summary", guide);
        Assert.DoesNotContain("<!-- verify -->", html);
        using var generic = Template(html, "mcp-connection");
        using var example = Template(html, "workbuddy-template");
        var server = example.RootElement.GetProperty("mcpServers").GetProperty("emenda");
        Assert.Equal("streamableHttp", server.GetProperty("type").GetString());
        foreach (var field in new[] { "url", "headers" })
            Assert.True(JsonElement.DeepEquals(generic.RootElement.GetProperty(field), server.GetProperty(field)));
        Assert.DoesNotContain(StandaloneWebApplicationFactory.CallerKey, html);
        Assert.DoesNotContain("emcp_", html);
        Assert.DoesNotContain("<input", html);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/setup?token=private");
        request.Headers.Host = "untrusted.invalid";
        request.Headers.Add("X-Forwarded-Host", "gateway.invalid");
        request.Headers.Add("Authorization", "Bearer private");
        using var other = await client.SendAsync(request);
        Assert.Equal(html, await other.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsync("/setup", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/setup/extra")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/mcp", null)).StatusCode);
    }

    private static JsonDocument Template(string html, string id) =>
        JsonDocument.Parse(html.Split($"<code id=\"{id}\">")[1].Split("</code>")[0]);

    // Exercise the client-independent connection parameters against the SDK.
    internal static async Task<HttpClientTransportOptions> ReadOptionsAsync(HttpClient http, Uri setup, string key, CancellationToken ct)
    {
        var html = await http.GetStringAsync(setup, ct);
        using var template = Template(html, "mcp-connection");
        var server = template.RootElement;
        Assert.Equal("emenda", server.GetProperty("name").GetString());
        Assert.Equal("streamable-http", server.GetProperty("transport").GetString());
        var path = server.GetProperty("url").GetString();
        Assert.Equal("/mcp", path);
        var header = Assert.Single(server.GetProperty("headers").EnumerateObject());
        Assert.Equal("Authorization", header.Name);
        var value = header.Value.GetString()!;
        Assert.Equal("Bearer EMENDA_KEY", value);
        return new HttpClientTransportOptions
        {
            Endpoint = new Uri(setup, path),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [header.Name] = value.Replace("EMENDA_KEY", key) }
        };
    }
}
