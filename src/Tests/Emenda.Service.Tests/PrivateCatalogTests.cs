using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Domain.Models;
using Emenda.Host.Learning;
using Emenda.Host.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
        claims["route"] = LearningOperations.Route;
        claims["caller"] = StandaloneWebApplicationFactory.CallerName;
        change?.Invoke(claims);
        var http = factory.Client();
        http.DefaultRequestHeaders.Add(PortalStudentAssertion.HeaderName, PortalStudentAssertionTests.Sign(signer, claims));
        return http;
    }

    [Theory]
    [InlineData("/setup")]
    [InlineData("/mcp")]
    [InlineData("/api/mcp")]
    public async Task NoAgentTransportIsHostedByTheDomain(string path)
    {
        using var client = factory.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task CatalogRequiresAValidAssertionForItsOperation()
    {
        var request = new { name = "tools/list", arguments = new { } };
        using var denied = Agent("mistake_summary");
        Assert.Equal(HttpStatusCode.Unauthorized, (await denied.PostAsJsonAsync(LearningOperations.Route, request)).StatusCode);
        using var unsigned = factory.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await unsigned.PostAsJsonAsync(LearningOperations.Route, request)).StatusCode);
        using var valid = Agent("tools/list");
        using var ok = await valid.PostAsJsonAsync(LearningOperations.Route, request);
        ok.EnsureSuccessStatusCode();
        Assert.Empty((await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").EnumerateArray());
        valid.DefaultRequestHeaders.Add("Origin", "https://untrusted.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await valid.PostAsJsonAsync(LearningOperations.Route, request)).StatusCode);
    }
}
