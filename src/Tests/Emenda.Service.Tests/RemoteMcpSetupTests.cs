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
        Assert.Contains("~/.workbuddy/mcp.json", html);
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

    // Exercise the exact public template against the SDK, without touching a user's WorkBuddy files.
    internal static async Task<HttpClientTransportOptions> ReadOptionsAsync(HttpClient http, Uri setup, string key, CancellationToken ct)
    {
        var html = await http.GetStringAsync(setup, ct);
        var json = html.Split("<code id=\"workbuddy-template\">")[1].Split("</code>")[0];
        using var template = JsonDocument.Parse(json);
        var entry = Assert.Single(template.RootElement.GetProperty("mcpServers").EnumerateObject());
        Assert.Equal("emenda", entry.Name);
        var server = entry.Value;
        Assert.Equal("streamableHttp", server.GetProperty("type").GetString());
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
