using System.Net;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Emenda.Database;
using Emenda.Host.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Emenda.Service.Tests;

/// <summary>
/// Callers must present a per-caller credential on the business /api surface,
/// while health, contract and root endpoints stay anonymous.
/// </summary>
public sealed class ProductCallerAuthenticationTests
{
    private const string CallerName = "standalone-tests";
    private const string CallerKey = "standalone-test-api-key-0123456789";
    private const string ListPath = "/api/mistakes?page=1&size=10&subject=0&grade=0&reviewStatus=0";

    [Fact]
    public async Task StandaloneMode_RejectsAnonymousBusinessRequestAsync()
    {
        using var factory = new StandaloneWebApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(ListPath);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("caller authentication required");
    }

    [Fact]
    public async Task StandaloneMode_RejectsWrongCallerKeyAsync()
    {
        using var factory = new StandaloneWebApplicationFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, ListPath);
        request.Headers.Add(ProductCallerAuthenticationOptions.ApiKeyHeaderName, "not-the-key");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task StandaloneMode_AcceptsConfiguredCallerKeyAsync()
    {
        using var factory = new StandaloneWebApplicationFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, ListPath);
        request.Headers.Add(ProductCallerAuthenticationOptions.ApiKeyHeaderName, CallerKey);

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("\"success\":true");
    }

    [Fact]
    public async Task StandaloneMode_KeepsHealthAndContractEndpointsAnonymousAsync()
    {
        using var factory = new StandaloneWebApplicationFactory();
        using var client = factory.CreateClient();

        using var live = await client.GetAsync("/health/live");
        using var contract = await client.GetAsync("/contracts/mistake-http-v3.json");

        live.StatusCode.Should().Be(HttpStatusCode.OK);
        contract.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StandaloneMode_ProtectsExtractionIntakeEndpointAsync()
    {
        using var factory = new StandaloneWebApplicationFactory();
        using var client = factory.CreateClient();

        using var anonymous = await client.PostAsync(
            "/api/intake/extractions",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/intake/extractions");
        request.Headers.Add(ProductCallerAuthenticationOptions.ApiKeyHeaderName, CallerKey);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);

        // Authenticated but not multipart: the intake API rejects the request
        // shape, proving the endpoint is wired behind the caller credential.
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ broken")]
    [InlineData("{\"version\":1,\"callers\":null}")]
    public async Task StandaloneMode_UnavailableDynamicStateReturns503WithoutStaticFallback(string? state)
    {
        using var factory = new StandaloneWebApplicationFactory(configureDynamicStore: true, callerState: state);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, ListPath);
        request.Headers.Add(ProductCallerAuthenticationOptions.ApiKeyHeaderName, CallerKey);
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("caller credential storage unavailable").And.NotContain(CallerKey);
        using var live = await client.GetAsync("/health/live");
        live.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StandaloneMode_ExplicitEmptyBootstrapAllowsConfiguredCaller()
    {
        using var factory = new StandaloneWebApplicationFactory(
            configureDynamicStore: true, callerState: "{\"version\":1,\"callers\":[]}");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(ProductCallerAuthenticationOptions.ApiKeyHeaderName, CallerKey);
        using var response = await client.GetAsync(ListPath);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(true, StatusCodes.Status401Unauthorized)]
    [InlineData(false, StatusCodes.Status403Forbidden)]
    public async Task ExtractionOperationsGateDoesNotTrustCallerNameOrRequestHeaders(
        bool missingKey, int expectedStatus)
    {
        using var services = new ServiceCollection().Configure<ProductCallerAuthenticationOptions>(options =>
        {
            options.Callers = [new ProductCallerCredential { Name = "administrator", ApiKey = CallerKey }];
        }).AddLogging().AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).AddSingleton<CallerRegistry>()
            .AddSingleton<ServiceMantle.ApiKey.ICallerSource, ProductCallerSource>()
            .AddServiceMantleApiKey(ReviewAccess.Catalog, ProductCallerAuthenticationOptions.ApiKeyHeaderName)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Path = "/api/probe";
        if (!missingKey) http.Request.Headers[ProductCallerAuthenticationOptions.ApiKeyHeaderName] = CallerKey;
        http.Request.Headers["X-Emenda-Caller"] = "administrator";
        http.Request.Headers["X-Emenda-Can-Operate-Extractions"] = "true";
        http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] = "administrator";
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("emenda:caller", "administrator")], "ProductCaller"));
        var middleware = new ProductCallerAuthenticationMiddleware(
            _ => Task.CompletedTask, NullLogger<ProductCallerAuthenticationMiddleware>.Instance);

        await middleware.InvokeAsync(http);

        var rejection = ProductCallerAuthenticationMiddleware.RequireExtractionOperations(http);
        rejection.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task RejectedRequestLogEscapesLineBreaksInPath()
    {
        using var services = new ServiceCollection().Configure<ProductCallerAuthenticationOptions>(options =>
        {
            options.Callers = [new ProductCallerCredential { Name = CallerName, ApiKey = CallerKey }];
        }).AddLogging().AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).AddSingleton<CallerRegistry>()
            .AddSingleton<ServiceMantle.ApiKey.ICallerSource, ProductCallerSource>()
            .AddServiceMantleApiKey(ReviewAccess.Catalog, ProductCallerAuthenticationOptions.ApiKeyHeaderName)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = HttpMethods.Get;
        http.Request.Path = "/api/probe\r\nForged entry";
        var logger = new CapturingLogger();
        var middleware = new ProductCallerAuthenticationMiddleware(_ => Task.CompletedTask, logger);

        await middleware.InvokeAsync(http);

        http.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        logger.Messages.Should().ContainSingle()
            .Which.Should().Be("Product caller authentication failed for GET /api/probe\\r\\nForged entry")
            .And.NotContainAny("\r", "\n");
    }

    private sealed class CapturingLogger : ILogger<ProductCallerAuthenticationMiddleware>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class StandaloneWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"emenda-auth-tests-{Guid.NewGuid():N}");

        private static readonly string[] OwnedEnvironmentKeys =
        [
            "Emenda__Security__Callers__0__Name",
            "Emenda__Security__Callers__0__ApiKey",
            "Emenda__Security__DynamicCallers__Path",
            "ConnectionStrings__Emenda",
            "Oss__InternalEndpoint",
            "Oss__AccessKey",
            "Oss__SecretKey",
            "Oss__BucketName",
            "Oss__PublicBaseUrl",
        ];

        public StandaloneWebApplicationFactory(bool configureDynamicStore = false, string? callerState = null)
        {
            var path = Path.Combine(_dataRoot, "emenda-callers.json");
            if (configureDynamicStore && callerState is not null)
            {
                Directory.CreateDirectory(_dataRoot);
                File.WriteAllText(path, callerState);
            }
            Environment.SetEnvironmentVariable("Emenda__Security__DynamicCallers__Path", configureDynamicStore ? path : null);
            Environment.SetEnvironmentVariable("Emenda__Security__Callers__0__Name", CallerName);
            Environment.SetEnvironmentVariable("Emenda__Security__Callers__0__ApiKey", CallerKey);
            Environment.SetEnvironmentVariable(
                "ConnectionStrings__Emenda",
                "Host=127.0.0.1;Port=5432;Database=emenda_standalone_tests;Username=emenda;Password=standalone-tests-only");
            Environment.SetEnvironmentVariable("Oss__InternalEndpoint", "http://127.0.0.1:19031");
            Environment.SetEnvironmentVariable("Oss__AccessKey", "standalone-test-access");
            Environment.SetEnvironmentVariable("Oss__SecretKey", "standalone-test-secret");
            Environment.SetEnvironmentVariable("Oss__BucketName", "emenda-standalone-tests");
            Environment.SetEnvironmentVariable("Oss__PublicBaseUrl", "http://127.0.0.1/oss");
        }

        protected override void Dispose(bool disposing)
        {
            foreach (var key in OwnedEnvironmentKeys)
                Environment.SetEnvironmentVariable(key, null);
            base.Dispose(disposing);
            if (Directory.Exists(_dataRoot)) Directory.Delete(_dataRoot, recursive: true);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            var databaseName = $"emenda_standalone_{Guid.NewGuid():N}";

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<MistakeDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<MistakeDbContext>>();
                services.AddDbContext<MistakeDbContext>(options => options.UseInMemoryDatabase(databaseName));
            });
        }
    }
}