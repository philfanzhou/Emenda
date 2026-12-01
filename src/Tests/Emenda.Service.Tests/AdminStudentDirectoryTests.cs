using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Emenda.Host.Admin;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Emenda.Service.Tests;

public sealed partial class AdminConsoleEndpointTests
{
    [Fact]
    public async Task OnlyAnAdminCanSearchAndOnlyDirectoryFieldsReachTheBrowser()
    {
        var key = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid();
        var upstream = new DirectoryHandler(key, id);
        using var baseFactory = new AdminConsoleWebApplicationFactory(true);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddHttpClient<AdminStudentDirectory>()
                .ConfigurePrimaryHttpMessageHandler(() => upstream)));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var config = factory.Services.GetRequiredService<IConfiguration>();
        config["Emenda:Admin:StudentDirectory:BaseUrl"] = "http://studia.internal:5005";
        config["Emenda:Admin:StudentDirectory:ApiKey"] = key;
        const string path = "/admin/api/students/search?q=%20A%26B%20&page=2";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        await AdminTestSession.SignInAsync(factory.Services, client);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/admin/api/students/search?q=%20")).StatusCode);
        Assert.Equal(0, upstream.Calls);
        using var result = await client.GetAsync(path);
        Assert.True(result.Headers.CacheControl?.NoStore);
        var body = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        var row = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal(id, row.GetProperty("id").GetGuid());
        Assert.Equal(new[] { "grade", "id", "name" }, row.EnumerateObject().Select(p => p.Name).Order().ToArray());
        upstream.Available = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(path)).StatusCode);
        config["Emenda:Admin:StudentDirectory:ApiKey"] = "";
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(2, upstream.Calls);
    }

    private sealed class DirectoryHandler(string key, Guid id) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool Available { get; set; } = true;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("http://studia.internal:5005/api/admin/integrations/student-directory/search?q=A%26B&page=2",
                request.RequestUri!.AbsoluteUri);
            Assert.Equal(key, Assert.Single(request.Headers.GetValues("X-Studia-Admin-Api-Key")));
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(Available ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { success = true, data = new
                {
                    items = new[] { new { id, name = "A&B", grade = 3, identityAccountIds = new[] { "private" } } },
                    nextPage = (int?)null
                } })
            } : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }
}
