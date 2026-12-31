using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Authentication;
using Emenda.Host.Security;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Emenda.Service.Tests;

/// <summary>
/// The admin console through the real standalone host: the unconfigured state
/// (page anonymous, protocol endpoints 503, no management API, product API
/// unaffected) and the configured state with a seeded server-side session
/// ticket (CSRF-protected caller management that immediately drives the
/// product caller authentication).
/// </summary>
public sealed partial class AdminConsoleEndpointTests
{
    private const string CallerName = "admin-console-tests";
    private const string CallerKey = "admin-console-test-api-key-0123456789";

    // ---- unconfigured console ----

    [Fact]
    public async Task UnconfiguredConsole_PageAnonymousAndProtocolStubbed()
    {
        using var factory = new AdminConsoleWebApplicationFactory(configured: false);
        using var client = factory.CreateClient();

        using var page = await client.GetAsync("/admin");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (page.Headers.CacheControl?.NoStore).Should().BeTrue();
        (await page.Content.ReadAsStringAsync()).Should().Contain("Emenda 管理控制台");

        using var session = await client.GetAsync("/admin/auth/oidc/session");
        session.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        using var start = await client.GetAsync("/admin/auth/oidc/start");
        start.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        // The management API is not mapped when the console is unconfigured.
        using var callers = await client.GetAsync("/admin/api/callers");
        callers.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The product API surface keeps its caller-credential contract.
        using var unauthenticated = await client.GetAsync("/api/mistakes");
        unauthenticated.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", CallerKey);
        using var authenticated = await client.GetAsync("/api/mistakes");
        authenticated.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---- configured console with a seeded session ----

    [Fact]
    public async Task LogoutWithoutEndSessionEndpoint_RevokesSessionAndReportsLocalOnly()
    {
        using var provider = new TestOidcProvider("admin", useHttp: true, hasLogout: false);
        using var factory = new AdminConsoleWebApplicationFactory(configured: true, backchannel: provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await AuthenticateWithCsrfAsync(factory, client);

        using var response = await client.PostAsync("/admin/auth/oidc/logout", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("local_only", body.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("logoutUrl").ValueKind);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/auth/oidc/session")).StatusCode);
    }

    [Fact]
    public async Task ConfiguredConsole_ManagesCallersEndToEnd()
    {
        using var factory = new AdminConsoleWebApplicationFactory(configured: true);
        using var client = factory.CreateClient();

        // Anonymous: the page stays reachable and the API never answers with
        // caller data (an anonymous challenge ends on the sign-in/console page
        // HTML after its redirects, never a JSON payload).
        using var anonymousList = await client.GetAsync("/admin/api/callers");
        if (anonymousList.StatusCode == HttpStatusCode.OK)
        {
            anonymousList.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        }
        else
        {
            anonymousList.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Redirect);
        }

        // Seed a server-side session ticket the way a completed hosted login does.
        var cookieKey = await AdminTestSession.SignInAsync(factory.Services, client);

        // The seeded session restores through the console session endpoint.
        using var session = await client.GetAsync("/admin/auth/oidc/session");
        session.StatusCode.Should().Be(HttpStatusCode.OK);
        using var sessionBody = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        sessionBody.RootElement.GetProperty("data").GetProperty("authenticated").GetBoolean().Should().BeTrue();

        // The static caller is listed as configuration-sourced.
        using var list = await client.GetAsync("/admin/api/callers");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        using var listBody = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var names = listBody.RootElement.GetProperty("data").EnumerateArray()
            .Select(entry => entry.GetProperty("name").GetString()).ToList();
        names.Should().Contain(CallerName);

        // Unsafe methods need the antiforgery pair; fetch it through the console endpoint
        // and carry both cookies plus the header from here on.
        using var csrf = await client.GetAsync("/admin/auth/oidc/csrf");
        csrf.StatusCode.Should().Be(HttpStatusCode.OK);
        using var csrfBody = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync());
        var token = csrfBody.RootElement.GetProperty("token").GetString();
        // The antiforgery cookie may arrive in a Set-Cookie header (preferred) or
        // already in the client's default cookie store; collect every source.
        var setCookies = csrf.Headers.NonValidated.SelectMany(header =>
                header.Key == "Set-Cookie" ? header.Value : Enumerable.Empty<string>())
            .ToList();
        var csrfCookie = setCookies
            .Select(value => value.Split(';', '='))
            .Where(parts => parts.Length > 1 && parts[0].Trim() == AdminConsoleConstants.CsrfCookie)
            .Select(parts => parts[1])
            .FirstOrDefault();
        csrfCookie.Should().NotBeNull();
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie",
            $"{AdminConsoleConstants.SessionCookie}={cookieKey}; {AdminConsoleConstants.CsrfCookie}={csrfCookie}");

        using var noCsrf = await client.PostAsJsonAsync("/admin/api/callers", new { name = "study-platform" });
        noCsrf.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Create with the CSRF header.
        using var create = new HttpRequestMessage(HttpMethod.Post, "/admin/api/callers")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { name = "study-platform", note = "test", scopes = new[] { "product.access" } }), Encoding.UTF8, "application/json")
        };
        create.Headers.Add(AdminConsoleConstants.CsrfHeader, token);
        using var createResponse = await client.SendAsync(create);
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var createBody = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        var generatedKey = createBody.RootElement.GetProperty("data").GetProperty("apiKey").GetString();
        generatedKey.Should().NotBeNullOrWhiteSpace();

        using var restricted = new HttpRequestMessage(HttpMethod.Post, "/admin/api/callers")
        {
            Content = JsonContent.Create(new { name = "limited" })
        };
        restricted.Headers.Add(AdminConsoleConstants.CsrfHeader, token);
        using var created = await client.SendAsync(restricted);
        using var issued = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var isolated = issued.RootElement.GetProperty("data").GetProperty("apiKey").GetString()!;
        async Task<HttpStatusCode> Probe(string header)
        {
            using var probe = factory.CreateClient();
            probe.DefaultRequestHeaders.Add(header, isolated);
            using var reply = await probe.GetAsync("/api/mistakes");
            return reply.StatusCode;
        }
        async Task<HttpStatusCode> Access(object update)
        {
            using var edit = new HttpRequestMessage(HttpMethod.Put, "/admin/api/callers/limited")
                { Content = JsonContent.Create(update) };
            edit.Headers.Add(AdminConsoleConstants.CsrfHeader, token);
            using var result = await client.SendAsync(edit);
            return result.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Forbidden, await Probe("X-Api-Key"));
        Assert.Equal(HttpStatusCode.Forbidden, await Probe("X-Emenda-Api-Key"));
        Assert.Equal(HttpStatusCode.BadRequest, await Access(new { scopes = new[] { "internal.legacy-pair" } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Access(new { scopes = new[] { "product.access", "mistake.collect" } }));
        Assert.Equal(HttpStatusCode.OK, await Access(new { scopes = new[] { "product.access" } }));
        Assert.Equal(HttpStatusCode.BadRequest, await Probe("X-Api-Key"));
        Assert.Equal(HttpStatusCode.OK, await Access(new { expiresAt = DateTimeOffset.UnixEpoch }));
        Assert.Equal(HttpStatusCode.Unauthorized, await Probe("X-Api-Key"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Probe("X-Emenda-Api-Key"));

        // The dynamic caller immediately authenticates the product API.
        using var withNewKey = await factory.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/mistakes")
            .WithHeader("X-Emenda-Api-Key", generatedKey!));
        withNewKey.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Reveal, rotate and delete round-trip.
        using var reveal = await client.GetAsync("/admin/api/callers/study-platform/secret");
        reveal.StatusCode.Should().Be(HttpStatusCode.OK);
        using var revealBody = JsonDocument.Parse(await reveal.Content.ReadAsStringAsync());
        revealBody.RootElement.GetProperty("data").GetProperty("apiKey").GetString().Should().Be(generatedKey);

        using var rotate = new HttpRequestMessage(HttpMethod.Post, "/admin/api/callers/study-platform/rotate");
        rotate.Headers.Add(AdminConsoleConstants.CsrfHeader, token);
        using var rotateResponse = await client.SendAsync(rotate);
        rotateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var rotateBody = JsonDocument.Parse(await rotateResponse.Content.ReadAsStringAsync());
        var rotatedKey = rotateBody.RootElement.GetProperty("data").GetProperty("apiKey").GetString();
        rotatedKey.Should().NotBe(generatedKey);

        // The old key is gone; the rotated key works.
        using var oldRejected = await factory.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/mistakes")
            .WithHeader("X-Emenda-Api-Key", generatedKey!));
        oldRejected.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var rotatedAccepted = await factory.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/mistakes")
            .WithHeader("X-Emenda-Api-Key", rotatedKey!));
        rotatedAccepted.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var remove = new HttpRequestMessage(HttpMethod.Delete, "/admin/api/callers/study-platform");
        remove.Headers.Add(AdminConsoleConstants.CsrfHeader, token);
        using var removeResponse = await client.SendAsync(remove);
        removeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var afterRemove = await factory.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/mistakes")
            .WithHeader("X-Emenda-Api-Key", rotatedKey!));
        afterRemove.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ConfiguredConsole_GrantAndRevokeExtractionOperationsRequireSessionAndCsrf()
    {
        const string callerUrl = "/admin/api/callers/ops-agent";
        using var factory = new AdminConsoleWebApplicationFactory(configured: true, callerState: """
            {"version":2,"callers":[{"name":"ops-agent","apiKey":"ops-agent-test-key"}]}
            """);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var machine = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        machine.DefaultRequestHeaders.Add(ProductCallerAuthenticationOptions.ApiKeyHeaderName, CallerKey);
        using var withoutSession = await machine.PutAsJsonAsync(callerUrl, new { canOperateExtractions = true });
        withoutSession.StatusCode.Should().BeOneOf(HttpStatusCode.Redirect, HttpStatusCode.Unauthorized);

        await AuthenticateWithCsrfAsync(factory, client);
        var token = client.DefaultRequestHeaders.GetValues(AdminConsoleConstants.CsrfHeader).Single();
        client.DefaultRequestHeaders.Remove(AdminConsoleConstants.CsrfHeader);
        using var withoutCsrf = await client.PutAsJsonAsync(callerUrl, new { canOperateExtractions = true });
        withoutCsrf.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Add(AdminConsoleConstants.CsrfHeader, token);

        async Task<bool> ListedGrantAsync()
        {
            using var list = await client.GetAsync("/admin/api/callers");
            list.StatusCode.Should().Be(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("data").EnumerateArray()
                .Single(entry => entry.GetProperty("name").GetString() == "ops-agent")
                .GetProperty("canOperateExtractions").GetBoolean();
        }

        (await ListedGrantAsync()).Should().BeFalse();
        using var staticGrant = await client.PutAsJsonAsync($"/admin/api/callers/{CallerName}", new { canOperateExtractions = true });
        staticGrant.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var invalidGrant = await client.PutAsJsonAsync(callerUrl, new { canOperateExtractions = "true" });
        invalidGrant.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var granted = await client.PutAsJsonAsync(callerUrl, new { canOperateExtractions = true });
        granted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ListedGrantAsync()).Should().BeTrue();
        using var noteOnly = await client.PutAsJsonAsync(callerUrl, new { note = "still granted" });
        noteOnly.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ListedGrantAsync()).Should().BeTrue();
        using var revoked = await client.PutAsJsonAsync(callerUrl, new { canOperateExtractions = false });
        revoked.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ListedGrantAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task ConfiguredConsole_StaticRotationDisableAndDeletionSurviveRestarts()
    {
        string state;
        string rotatedKey;
        using (var factory = new AdminConsoleWebApplicationFactory(configured: true))
        using (var client = factory.CreateClient())
        {
            await AuthenticateWithCsrfAsync(factory, client);
            // Untouched configuration credentials require deployment management,
            // not a misleading successful delete/disable that cannot be persisted.
            using var staticDisable = await client.PutAsJsonAsync($"/admin/api/callers/{CallerName}", new { enabled = false });
            staticDisable.StatusCode.Should().Be(HttpStatusCode.Conflict);
            using var staticDelete = await client.DeleteAsync($"/admin/api/callers/{CallerName}");
            staticDelete.StatusCode.Should().Be(HttpStatusCode.Conflict);
            await AssertProductStatusAsync(factory, CallerKey, HttpStatusCode.BadRequest);

            using var rotate = await client.PostAsync($"/admin/api/callers/{CallerName}/rotate", null);
            rotate.StatusCode.Should().Be(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await rotate.Content.ReadAsStringAsync());
            rotatedKey = body.RootElement.GetProperty("data").GetProperty("apiKey").GetString()!;
            await AssertProductStatusAsync(factory, rotatedKey, HttpStatusCode.BadRequest);
            await AssertProductStatusAsync(factory, CallerKey, HttpStatusCode.Unauthorized);

            using var disable = await client.PutAsJsonAsync($"/admin/api/callers/{CallerName}", new { enabled = false });
            disable.StatusCode.Should().Be(HttpStatusCode.OK);
            await AssertProductStatusAsync(factory, rotatedKey, HttpStatusCode.Unauthorized);
            await AssertProductStatusAsync(factory, CallerKey, HttpStatusCode.Unauthorized);
            state = await File.ReadAllTextAsync(factory.Services.GetRequiredService<DynamicCallerStore>().Path);
        }

        using (var factory = new AdminConsoleWebApplicationFactory(configured: true, callerState: state))
        using (var client = factory.CreateClient())
        {
            await AuthenticateWithCsrfAsync(factory, client);
            await AssertProductStatusAsync(factory, rotatedKey, HttpStatusCode.Unauthorized);
            await AssertProductStatusAsync(factory, CallerKey, HttpStatusCode.Unauthorized);
            using var delete = await client.DeleteAsync($"/admin/api/callers/{CallerName}");
            delete.StatusCode.Should().Be(HttpStatusCode.OK);
            using var reveal = await client.GetAsync($"/admin/api/callers/{CallerName}/secret");
            reveal.StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var rotateDeleted = await client.PostAsync($"/admin/api/callers/{CallerName}/rotate", null);
            rotateDeleted.StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var enableDeleted = await client.PutAsJsonAsync($"/admin/api/callers/{CallerName}", new { enabled = true });
            enableDeleted.StatusCode.Should().Be(HttpStatusCode.NotFound);
            state = await File.ReadAllTextAsync(factory.Services.GetRequiredService<DynamicCallerStore>().Path);
        }

        using (var factory = new AdminConsoleWebApplicationFactory(configured: true, callerState: state))
        using (var client = factory.CreateClient())
        {
            await AdminTestSession.SignInAsync(factory.Services, client);
            await AssertProductStatusAsync(factory, rotatedKey, HttpStatusCode.Unauthorized);
            await AssertProductStatusAsync(factory, CallerKey, HttpStatusCode.Unauthorized);
            using var list = await client.GetAsync("/admin/api/callers");
            list.StatusCode.Should().Be(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            body.RootElement.GetProperty("data").EnumerateArray()
                .Should().NotContain(entry => entry.GetProperty("name").GetString() == CallerName);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ broken")]
    public async Task ConfiguredConsole_UnavailableStateReturns503AndNeverOverwritesIt(string? state)
    {
        using var factory = new AdminConsoleWebApplicationFactory(
            configured: true, initializeStore: state is not null, callerState: state);
        using var client = factory.CreateClient();
        await AuthenticateWithCsrfAsync(factory, client);
        var operations = new[]
        {
            (HttpMethod.Get, "/admin/api/callers"),
            (HttpMethod.Post, "/admin/api/callers"),
            (HttpMethod.Get, $"/admin/api/callers/{CallerName}/secret"),
            (HttpMethod.Post, $"/admin/api/callers/{CallerName}/rotate"),
            (HttpMethod.Put, $"/admin/api/callers/{CallerName}"),
            (HttpMethod.Delete, $"/admin/api/callers/{CallerName}")
        };
        foreach (var (method, path) in operations)
        {
            using var request = new HttpRequestMessage(method, path)
            {
                Content = JsonContent.Create(new { name = "new-caller", enabled = false })
            };
            using var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("Caller credential storage is unavailable").And.NotContain(CallerKey);
        }
        await AssertProductStatusAsync(factory, CallerKey, HttpStatusCode.ServiceUnavailable);
        var storePath = factory.Services.GetRequiredService<DynamicCallerStore>().Path;
        if (state is null) File.Exists(storePath).Should().BeFalse();
        else (await File.ReadAllTextAsync(storePath)).Should().Be(state);
    }

    private static async Task AssertProductStatusAsync(
        AdminConsoleWebApplicationFactory factory, string key, HttpStatusCode expected)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/mistakes")
            .WithHeader("X-Emenda-Api-Key", key);
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(expected);
    }

    private static async Task AuthenticateWithCsrfAsync(AdminConsoleWebApplicationFactory factory, HttpClient client)
    {
        var sessionKey = await AdminTestSession.SignInAsync(factory.Services, client);
        using var csrf = await client.GetAsync("/admin/auth/oidc/csrf");
        csrf.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync());
        var token = body.RootElement.GetProperty("token").GetString();
        var csrfCookie = csrf.Headers.GetValues("Set-Cookie")
            .Select(value => value.Split(';')[0])
            .Single(value => value.StartsWith(AdminConsoleConstants.CsrfCookie + "=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", $"{AdminConsoleConstants.SessionCookie}={sessionKey}; {csrfCookie}");
        client.DefaultRequestHeaders.Add(AdminConsoleConstants.CsrfHeader, token);
    }

    private static readonly string[] OwnedEnvironmentKeys =
    [
        "Emenda__Security__Callers__0__Name",
        "Emenda__Security__Callers__0__ApiKey",
        "Emenda__Security__DynamicCallers__Path",
        "Emenda__Admin__Oidc__Authority",
        "Emenda__Admin__Oidc__ClientId",
        "Emenda__Admin__Oidc__ClientSecret",
        "Emenda__Admin__Oidc__RedirectUri",
        "ConnectionStrings__Emenda",
    ];

    private sealed class AdminConsoleWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly bool _configured;
        private readonly HttpMessageHandler? _backchannel;
        private readonly string _dataRoot =
            Path.Combine(Path.GetTempPath(), $"emenda-admin-tests-{Guid.NewGuid():N}");

        public AdminConsoleWebApplicationFactory(
            bool configured = false, bool initializeStore = true, string? callerState = null, HttpMessageHandler? backchannel = null)
        {
            _configured = configured;
            _backchannel = backchannel;
            if (configured && initializeStore)
            {
                Directory.CreateDirectory(_dataRoot);
                File.WriteAllText(Path.Combine(_dataRoot, "emenda-callers.json"), callerState ?? "{\"version\":1,\"callers\":[]}");
            }
            Environment.SetEnvironmentVariable("Emenda__Security__Callers__0__Name", CallerName);
            Environment.SetEnvironmentVariable("Emenda__Security__Callers__0__ApiKey", CallerKey);
            Environment.SetEnvironmentVariable("Emenda__Security__DynamicCallers__Path",
                configured ? Path.Combine(_dataRoot, "emenda-callers.json") : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__Authority",
                configured ? (backchannel as TestOidcProvider)?.Issuer ?? "http://127.0.0.1:5111" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__ClientId",
                configured ? "emenda-admin-console-tests" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__ClientSecret",
                configured ? "test-secret-value" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__RedirectUri",
                configured ? ((backchannel as TestOidcProvider)?.CallbackOrigin ?? "http://localhost") + "/admin/auth/oidc/callback" : null);
            Environment.SetEnvironmentVariable(
                "ConnectionStrings__Emenda",
                "Host=127.0.0.1;Port=5432;Database=emenda_admin_tests;Username=emenda;Password=admin-tests-only");
        }

        protected override void Dispose(bool disposing)
        {
            foreach (var key in OwnedEnvironmentKeys)
                Environment.SetEnvironmentVariable(key, null);
            try
            {
                if (Directory.Exists(_dataRoot)) Directory.Delete(_dataRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup only.
            }
            base.Dispose(disposing);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            var databaseName = $"emenda_admin_{Guid.NewGuid():N}";
            var dataRoot = _dataRoot;
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<MistakeDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<MistakeDbContext>>();
                services.AddDbContext<MistakeDbContext>(options => options.UseInMemoryDatabase(databaseName));
                services.RemoveAll<IOssService>();
                services.AddSingleton<IOssService>(new LocalFileOssService(
                    Path.Combine(dataRoot, "oss")));
                if (_configured)
                {
                    services.Configure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
                        "Emenda.OpenIdConnect", options => options.BackchannelHttpHandler = _backchannel ?? new SocketsHttpHandler
                        {
                            ConnectCallback = (_, _) => throw new InvalidOperationException("network disabled in tests")
                        });
                }
            });
        }
    }
}

file static class HttpRequestMessageExtensions
{
    public static HttpRequestMessage WithHeader(this HttpRequestMessage message, string name, string value)
    {
        message.Headers.Add(name, value);
        return message;
    }
}

internal static class AdminTestSession
{
    public static async Task<string> SignInAsync(IServiceProvider services, HttpClient client)
    {
        using var scope = services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = client.BaseAddress!.Scheme;
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "test-admin"), new Claim(ClaimTypes.Role, "admin")], "test-session"));
        await http.SignInAsync("Emenda.Cookie", principal);
        var cookie = http.Response.Headers.SetCookie.Select(value => value!.Split(';')[0])
            .Single(value => value.StartsWith(AdminConsoleConstants.SessionCookie + "=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return cookie[(cookie.IndexOf('=') + 1)..];
    }
}
