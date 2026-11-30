using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Database;
using Emenda.Database.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Emenda.Service.Tests;

public sealed partial class AdminConsoleEndpointTests
{
    [Fact]
    public async Task StandardProvider_AdmitsNewSessionAtCapacityAndKeepsRemovedTicketRevoked()
    {
        using var factory = new AdminConsoleWebApplicationFactory(true, standard: true);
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
    [InlineData("admin")]
    [InlineData("student")]
    public async Task StandardProvider_CodeFlowGatesRegistryAndProtectsDeletion(string role)
    {
        using var provider = new TestOidcProvider(role);
        using var factory = new AdminConsoleWebApplicationFactory(true, backchannel: provider, standard: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        const string api = "/admin/api/mistakes";
        const string auth = "/admin/auth/oidc";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(api)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(auth + "/start?returnUrl=https://elsewhere.example")).StatusCode);
        using var start = await client.GetAsync(auth + "/start?returnUrl=/admin/mistakes");
        var authorize = start.Headers.Location!;
        Assert.Equal(TestOidcProvider.Issuer + "/authorize", authorize.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(authorize.Query);
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal("code", query["response_type"].ToString());
        provider.Nonce = query["nonce"]!;
        provider.Challenge = query["code_challenge"]!;
        using var callback = await client.GetAsync(auth + "/callback?code=test-code&state=" + Uri.EscapeDataString(query["state"]!));
        if (role != "admin")
        {
            Assert.Equal("/admin?authError=notAdmin", callback.Headers.Location?.OriginalString);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(api)).StatusCode);
            return;
        }
        Assert.Equal("/admin/mistakes", callback.Headers.Location?.OriginalString);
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
        Assert.StartsWith(TestOidcProvider.Issuer + "/end?", result.GetProperty("logoutUrl").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(api)).StatusCode);
    }

    private sealed class TestOidcProvider(string role) : HttpMessageHandler
    {
        public const string Issuer = "https://identity.example";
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
                    reply = new { issuer = Issuer, authorization_endpoint = Issuer + "/authorize", token_endpoint = Issuer + "/token",
                        jwks_uri = Issuer + "/keys", end_session_endpoint = Issuer + "/end",
                        id_token_signing_alg_values_supported = new[] { "RS256" }, response_types_supported = new[] { "code" } };
                    break;
                case "/keys": reply = new { keys = new[] { new { kty = "RSA", kid = jwk.Kid, n = jwk.N, e = jwk.E } } }; break;
                case "/token":
                    var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                    Assert.Equal(Challenge, Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!))));
                    Assert.Equal("https://localhost/admin/auth/oidc/callback", form["redirect_uri"].ToString());
                    var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                    {
                        Issuer = Issuer, Audience = "emenda-admin-console-tests",
                        Claims = new Dictionary<string,object> { ["sub"] = "operator-1", ["name"] = "管理员", ["role"] = role, ["nonce"] = Nonce },
                        SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
                    });
                    reply = new { access_token = "opaque-access", token_type = "Bearer", id_token = token };
                    break;
                default: throw new InvalidOperationException("Unexpected OIDC endpoint.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply) };
        }
        protected override void Dispose(bool disposing) { if (disposing) rsa.Dispose(); base.Dispose(disposing); }
    }
}
