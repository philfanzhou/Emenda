using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Emenda.Host.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;

namespace Emenda.Service.Tests;

public sealed partial class AdminConsoleEndpointTests
{
    [Fact]
    public async Task SessionStoreAdmitsNewSessionAtCapacityAndKeepsRemovedTicketRevoked()
    {
        using var factory = new AdminConsoleWebApplicationFactory(true);
        var store = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get("Emenda.Cookie").SessionStore!;
        var ticket = new AuthenticationTicket(new System.Security.Claims.ClaimsPrincipal(),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30) }, "Emenda.Cookie");
        var keys = new List<string>();
        for (var i = 0; i < 257; i++) keys.Add(await store.StoreAsync(ticket));
        Assert.NotNull(await store.RetrieveAsync(keys[^1]));
        Assert.Equal(256, (await Task.WhenAll(keys.Select(key => store.RetrieveAsync(key)))).Count(t => t != null));
        await store.RemoveAsync(keys[^1]);
        await store.RenewAsync(keys[^1], ticket);
        Assert.Null(await store.RetrieveAsync(keys[^1]));
    }

    [Theory]
    [InlineData("~/admin")]
    [InlineData("/account/profile")]
    public async Task StartRejectsReturnPathsOutsideTheAdminConsole(string returnUrl)
    {
        using var factory = new AdminConsoleWebApplicationFactory(true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync(QueryHelpers.AddQueryString("/admin/auth/oidc/start", "returnUrl", returnUrl));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task StartReturnsToConsoleWhenDiscoveryIsUnavailable()
    {
        using var factory = new AdminConsoleWebApplicationFactory(true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/admin/auth/oidc/start");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin?authError=identityUnavailable", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public void ObsoleteProviderDoesNotOverrideLanUrlsOrBypassCallbackValidation()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Emenda:Admin:Oidc:Provider"] = "Standard";
        config["Emenda:Admin:Oidc:Authority"] = "http://identity.local:5002";
        config["Emenda:Admin:Oidc:ClientId"] = "console";
        config["Emenda:Admin:Oidc:ClientSecret"] = "fixture";
        config["Emenda:Admin:Oidc:RedirectUri"] = "http://console.local:5007/admin/auth/oidc/callback";

        var settings = AdminConsoleSettings.Read(config);
        Assert.True(settings.Available);
        Assert.Equal("http://console.local:5007/admin/auth/oidc/logout/return", settings.PostLogoutRedirectUri);

        config["Emenda:Admin:Oidc:RedirectUri"] = "http://console.local:5007/other";
        Assert.Throws<InvalidOperationException>(() => AdminConsoleSettings.Read(config));
    }

    [Theory]
    [InlineData("admin", false)]
    [InlineData("student", false)]
    [InlineData("admin", true)]
    [InlineData("student", true)]
    public async Task OidcCodeFlowGatesRegistryAndProtectsDeletion(string role, bool useHttp)
    {
        using var provider = new TestOidcProvider(role, useHttp);
        using var factory = new AdminConsoleWebApplicationFactory(true, backchannel: provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(provider.CallbackOrigin), AllowAutoRedirect = false
        });
        const string api = "/admin/api/mistakes";
        const string auth = "/admin/auth/oidc";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(api)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(auth + "/start?returnUrl=https://elsewhere.example")).StatusCode);
        using var start = await client.GetAsync(auth + "/start?returnUrl=/admin/mistakes");
        var authorize = start.Headers.Location!;
        Assert.Equal(provider.Issuer + "/authorize", authorize.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(authorize.Query);
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal("code", query["response_type"].ToString());
        provider.Nonce = query["nonce"]!;
        provider.Challenge = query["code_challenge"]!;
        using var callback = await client.GetAsync(auth + "/callback?code=test-code&iss=" + Uri.EscapeDataString(provider.Issuer) + "&state=" + Uri.EscapeDataString(query["state"]!));
        if (role != "admin")
        {
            Assert.Equal("/admin?authError=notAdmin", callback.Headers.Location?.OriginalString);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(api)).StatusCode);
            return;
        }
        Assert.Equal("/admin/mistakes", callback.Headers.Location?.OriginalString);
        var session = callback.Headers.GetValues("Set-Cookie").Select(value => SetCookieHeaderValue.Parse(value))
            .Single(cookie => cookie.Name.Value == AdminConsoleConstants.SessionCookie);
        Assert.Equal(!useHttp, session.Secure);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(auth + "/session")).StatusCode);
        var item = new MistakeItemEntity { StudentId = "student-a", SourceUploadId = "upload-a", SourceRegions = [new() {SourceImagePath = "mistakes/legacy/question.jpg"}] };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MistakeDbContext>();
            db.MistakeItems.Add(item);
            db.MistakeItems.AddRange(Enumerable.Range(0, 21).Select(i => new MistakeItemEntity {StudentId = "student-b", SourceUploadId = "upload-b"}));
            await db.SaveChangesAsync();
        }
        var list = await client.GetFromJsonAsync<JsonElement>(api + "?studentId=student-a");
        Assert.Equal(item.Id, Assert.Single(list.GetProperty("data").GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var second = await client.GetFromJsonAsync<JsonElement>(api + "?page=2");
        Assert.Equal(2, second.GetProperty("data").GetProperty("items").GetArrayLength());
        var detail = await client.GetFromJsonAsync<JsonElement>($"{api}/{item.Id}");
        Assert.Equal($"{api}/{item.Id}/images/0", detail.GetProperty("data").GetProperty("content").GetProperty("images")[0].GetProperty("originalUrl").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"{api}/{item.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(auth + "/logout", null)).StatusCode);
        var csrf = await client.GetFromJsonAsync<JsonElement>(auth + "/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"{api}/{item.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{api}/{item.Id}")).StatusCode);
        using var logout = await client.PostAsync(auth + "/logout", null);
        var result = await logout.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Null(logout.Headers.Location);
        Assert.True(logout.Headers.CacheControl?.NoStore);
        var end = new Uri(result.GetProperty("logoutUrl").GetString()!);
        Assert.Equal(provider.Issuer + "/end", end.GetLeftPart(UriPartial.Path));
        var logoutParameters = QueryHelpers.ParseQuery(end.Query);
        Assert.Equal(provider.IdToken, logoutParameters["id_token_hint"].ToString());
        Assert.Equal(provider.CallbackOrigin + auth + "/logout/return", logoutParameters["post_logout_redirect_uri"].ToString());
        Assert.Equal(new[] { "id_token_hint", "post_logout_redirect_uri", "state" }, logoutParameters.Keys.Order().ToArray());
        var returnPath = auth + "/logout/return?state=" + Uri.EscapeDataString(logoutParameters["state"]!);
        using var otherBrowser = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = client.BaseAddress!, AllowAutoRedirect = false
        });
        Assert.Equal(HttpStatusCode.BadRequest, (await otherBrowser.GetAsync(returnPath)).StatusCode);
        using var returned = await client.GetAsync(returnPath);
        Assert.Equal("/admin?authResult=signedOut", returned.Headers.Location?.OriginalString);
        var originalCookie = logout.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("emendaAdminSession-logout-return="));
        using var replay = new HttpRequestMessage(HttpMethod.Get, returnPath);
        replay.Headers.Add("Cookie", originalCookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(replay)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(api)).StatusCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CallbackRequiresAdvertisedIssuerAndSignedIdToken(bool includeIssuer, bool unsigned)
    {
        using var provider = new TestOidcProvider("admin", unsigned: unsigned);
        using var factory = new AdminConsoleWebApplicationFactory(true, backchannel: provider);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(provider.CallbackOrigin), AllowAutoRedirect = false
        });
        const string auth = "/admin/auth/oidc";
        using var start = await client.GetAsync(auth + "/start");
        var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
        provider.Nonce = query["nonce"]!;
        provider.Challenge = query["code_challenge"]!;
        var callback = auth + "/callback?code=test-code&state=" + Uri.EscapeDataString(query["state"]!);
        if (includeIssuer) callback = QueryHelpers.AddQueryString(callback, "iss", provider.Issuer);

        using var response = await client.GetAsync(callback);
        Assert.Equal("/admin?authError=signInFailed", response.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(auth + "/session")).StatusCode);
    }

    private sealed class TestOidcProvider(string role, bool useHttp = false, bool hasLogout = true, bool unsigned = false) : HttpMessageHandler
    {
        public string Issuer { get; } = useHttp ? "http://identity.example" : "https://identity.example";
        public string CallbackOrigin { get; } = useHttp ? "http://localhost" : "https://localhost";
        public string? IdToken { get; private set; }
        private readonly RSA rsa = RSA.Create(2048);
        public string Nonce { get; set; } = "";
        public string Challenge { get; set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)));
            jwk.Kid = key.KeyId;
            object reply;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/.well-known/openid-configuration":
                    reply = new { issuer = Issuer, authorization_response_iss_parameter_supported = true, authorization_endpoint = Issuer + "/authorize", token_endpoint = Issuer + "/token",
                        jwks_uri = Issuer + "/keys", end_session_endpoint = hasLogout ? Issuer + "/end" : null,
                        id_token_signing_alg_values_supported = new[] { "RS256" }, response_types_supported = new[] { "code" } };
                    break;
                case "/keys": reply = new { keys = new[] { new { kty = "RSA", kid = jwk.Kid, n = jwk.N, e = jwk.E } } }; break;
                case "/token":
                    var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                    Assert.Equal(Challenge, Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!))));
                    Assert.Equal(CallbackOrigin + "/admin/auth/oidc/callback", form["redirect_uri"].ToString());
                    var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                    {
                        Issuer = Issuer, Audience = "emenda-admin-console-tests",
                        Claims = new Dictionary<string,object> { ["sub"] = "operator-1", ["name"] = "管理员", ["role"] = role, ["nonce"] = Nonce },
                        SigningCredentials = unsigned ? null : new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
                    });
                    IdToken = token;
                    reply = new { access_token = "opaque-access", token_type = "Bearer", id_token = token };
                    break;
                default: throw new InvalidOperationException("Unexpected OIDC endpoint.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply) };
        }
        protected override void Dispose(bool disposing) { if (disposing) rsa.Dispose(); base.Dispose(disposing); }
    }
}
