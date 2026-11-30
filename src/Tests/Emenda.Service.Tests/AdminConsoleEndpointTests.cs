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
using SignaCore.Client.AspNetCore;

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
    public async Task PreparedLogoutReturn_ConsumesStateAndLandsOnSignedOutConsole()
    {
        using var provider = new LogoutBackchannel();
        using var factory = new AdminConsoleWebApplicationFactory(configured: true, backchannel: provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await AuthenticateWithCsrfAsync(factory, client);
        using var prepared = await client.PostAsync("/admin/auth/oidc/logout", null);
        prepared.StatusCode.Should().Be(HttpStatusCode.OK);
        using var preparedBody = JsonDocument.Parse(await prepared.Content.ReadAsStringAsync());
        provider.State.Should().NotBeNullOrEmpty("the controlled provider must receive logout preparation after " + string.Join(", ", provider.Paths));
        preparedBody.RootElement.GetProperty("logoutUrl").GetString().Should().StartWith("http://127.0.0.1:5111/oauth2/logout?");
        var correlationCookie = prepared.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0])
            .Single(value => value.StartsWith(AdminConsoleConstants.SessionCookie + "-logout-return=", StringComparison.Ordinal));
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", correlationCookie);
        provider.State.Should().NotBeNullOrEmpty();
        var callback = "/admin/auth/oidc/logout/return?state=" + Uri.EscapeDataString(provider.State!);

        using var response = await client.GetAsync(callback);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().Be("/admin?authResult=signedOut");
        using var replay = await client.GetAsync(callback);
        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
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
        var cookieKey = await SeedSessionAsync(factory, client);

        // The seeded session restores through the package's session endpoint.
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

        // Unsafe methods need the antiforgery pair; fetch it through the package endpoint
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
            Content = new StringContent(JsonSerializer.Serialize(new { name = "study-platform", note = "test" }), Encoding.UTF8, "application/json")
        };
        create.Headers.Add(AdminConsoleConstants.CsrfHeader, token);
        using var createResponse = await client.SendAsync(create);
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var createBody = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        var generatedKey = createBody.RootElement.GetProperty("data").GetProperty("apiKey").GetString();
        generatedKey.Should().NotBeNullOrWhiteSpace();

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
            await SeedSessionAsync(factory, client);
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

    private static async Task<string> SeedSessionAsync(AdminConsoleWebApplicationFactory factory, HttpClient client)
    {
        using var scope = factory.Services.CreateScope();
        var store = (InMemoryTicketStore)scope.ServiceProvider.GetRequiredService<ITicketStore>();
        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "seed-admin") },
            authenticationType: SignaCoreHostedLoginDefaults.SessionAuthenticationScheme));
        var ticket = new SignaCoreSessionTicket(
            principal, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(20),
            "seed-access-token", "seed-id-token");
        var key = await store.StoreAsync(ticket, CancellationToken.None)
            ?? throw new InvalidOperationException("The test session ticket could not be stored.");
        client.DefaultRequestHeaders.Add("Cookie", $"{AdminConsoleConstants.SessionCookie}={key}");
        return key;
    }

    private static async Task AuthenticateWithCsrfAsync(AdminConsoleWebApplicationFactory factory, HttpClient client)
    {
        var sessionKey = await SeedSessionAsync(factory, client);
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
        "Emenda__Admin__Oidc__Provider",
        "Emenda__Admin__Oidc__ClientId",
        "Emenda__Admin__Oidc__ClientSecret",
        "Emenda__Admin__Oidc__RedirectUri",
        "Emenda__Admin__Oidc__PostLogoutRedirectUri",
        "ConnectionStrings__Emenda",
    ];

    private sealed class LogoutBackchannel : HttpMessageHandler
    {
        public string? State { get; private set; }
        public List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string authority = "http://127.0.0.1:5111";
            Paths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri!.AbsolutePath == "/.well-known/openid-configuration")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    issuer = authority, authorization_endpoint = authority + "/oauth2/authorize",
                    token_endpoint = authority + "/oauth2/token", userinfo_endpoint = authority + "/oauth2/userinfo",
                    jwks_uri = authority + "/.well-known/jwks.json", revocation_endpoint = authority + "/oauth2/revoke",
                    end_session_endpoint = authority + "/oauth2/session/end",
                    response_types_supported = new[] { "code" }, code_challenge_methods_supported = new[] { "S256" },
                    scopes_supported = new[] { "openid", "profile" },
                    id_token_signing_alg_values_supported = new[] { "RS256" },
                    token_endpoint_auth_methods_supported = new[] { "client_secret_basic", "client_secret_post" },
                    grant_types_supported = new[] { "authorization_code" }
                }) };
            if (request.RequestUri.AbsolutePath == "/.well-known/jwks.json")
            {
                using var rsa = System.Security.Cryptography.RSA.Create(2048);
                var key = rsa.ExportParameters(false);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    keys = new[] { new { kty = "RSA", kid = "logout-test", use = "sig", alg = "RS256",
                        n = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(key.Modulus!),
                        e = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(key.Exponent!) } }
                }) };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/oauth2/logout/requests")
            {
                var form = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&')
                    .Select(value => value.Split('=', 2)).ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
                State = form["state"];
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    logout_uri = authority + "/oauth2/logout?logout_handle=" + new string('a', 43)
                }) };
            }
            throw new InvalidOperationException("Unexpected logout backchannel request");
        }
    }

    private sealed class AdminConsoleWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly bool _configured;
        private readonly HttpMessageHandler? _backchannel;
        private readonly string _dataRoot =
            Path.Combine(Path.GetTempPath(), $"emenda-admin-tests-{Guid.NewGuid():N}");

        public AdminConsoleWebApplicationFactory(
            bool configured = false, bool initializeStore = true, string? callerState = null, HttpMessageHandler? backchannel = null,
            bool standard = false)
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
                standard ? TestOidcProvider.Issuer : configured ? "http://127.0.0.1:5111" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__Provider", standard ? "Standard" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__ClientId",
                configured ? "emenda-admin-console-tests" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__ClientSecret",
                configured ? "test-secret-value" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__RedirectUri",
                standard ? "https://localhost/admin/auth/oidc/callback" : configured ? "http://127.0.0.1:5010/admin/auth/oidc/callback" : null);
            Environment.SetEnvironmentVariable("Emenda__Admin__Oidc__PostLogoutRedirectUri",
                standard ? "https://localhost/admin/auth/oidc/logout/return" : configured ? "http://127.0.0.1:5010/admin/auth/oidc/logout/return" : null);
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
                    if (_backchannel is TestOidcProvider provider)
                        services.Configure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
                            "Emenda.OpenIdConnect", options => options.BackchannelHttpHandler = provider);
                    // Keep the hosted-login backchannel away from any real network: the
                    // seeded ticket path never performs discovery, but a stray call must
                    // not hang the test host.
                    services.AddHttpClient(SignaCoreHostedLoginDefaults.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => _backchannel ?? new SocketsHttpHandler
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

/// <summary>Adapts an HttpClientHandler (with its cookie container) to a DelegatingHandler.</summary>
