using System.Net.Http.Json;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Emenda.Host;
using Emenda.Host.Mcp;
using Emenda.HttpContracts;

namespace Emenda.Service.Tests;

public sealed class MistakeHttpContractTests
{
    [Fact]
    public void OperationalReadinessContractNamesOnlyProductDependencies()
    {
        var ops = MistakeHttpContract.Definition.GetProperty("x-ruoyu").GetProperty("ops");
        var ready = ops.GetProperty("GET /health/ready");
        ready.GetProperty("authorization").GetString().Should().Be("anonymous");
        ready.GetProperty("status").EnumerateArray().Select(value => value.GetInt32()).Should().Equal(200, 503);
        ready.GetProperty("dependencies").GetString().Should()
            .Contain("DB/OSS").And.Contain("StructaDoc").And.NotContain("Student").And.NotContain("JWKS");
        ops.GetProperty("GET /health/live").GetProperty("dependencyCalls").GetBoolean().Should().BeFalse();
        ops.GetProperty("GET /contracts/mistake-http-v15.json").GetProperty("dependencyCalls").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData("POST", "/api/mistakes/upload")]
    [InlineData("POST", "/api/mistakes")]
    [InlineData("POST", "/api/intake/uploads")]
    [InlineData("POST", "/api/mistakes/00000000-0000-0000-0000-000000000001/reanalyze")]
    [InlineData("GET", "/api/mistakes/00000000-0000-0000-0000-000000000001/analysis")]
    [InlineData("POST", "/api/mistakes/complete-review")]
    [InlineData("GET", "/api/mistakes/pending-reviews")]
    [InlineData("GET", "/api/mistakes/reconciliation")]
    [InlineData("GET", "/api/mistakes/intakes/00000000-0000-0000-0000-000000000001/00000000-0000-0000-0000-000000000002")]
    [InlineData("POST", "/api/mistakes/conversation-collections")]
    [InlineData("GET", "/api/mistakes/conversation-collections/00000000-0000-0000-0000-000000000001")]
    [InlineData("POST", "/api/mistakes/conversation-collections/stop")]
    [InlineData("POST", "/api/mistakes/00000000-0000-0000-0000-000000000001/conversation-analysis")]
    [InlineData("POST", "/api/mistakes/00000000-0000-0000-0000-000000000001/review")]
    [InlineData("POST", "/api/mistakes/00000000-0000-0000-0000-000000000001/process-logs")]
    [InlineData("GET", "/api/mistakes/00000000-0000-0000-0000-000000000001/process-logs")]
    public async Task RemovedIntakeAndAnalysisRoutesAreNotMappedAsync(string method, string path)
    {
        using var factory = new StandaloneWebApplicationFactory(null);
        using var client = factory.Client();
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        using var response = await client.SendAsync(request);
        // 404 (no route) or 405 (path shape matched only by a remaining route of another method).
        ((int)response.StatusCode).Should().BeOneOf(404, 405);
    }

    [Fact]
    public async Task ActualHostInventoryAndAnonymousPublishedBytesMatchPinnedConsumerAsync()
    {
        using var factory = new StandaloneWebApplicationFactory(null);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/contracts/mistake-http-v15.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant().Should().Be(MistakeHttpContract.Sha256);
        response.Headers.ETag!.Tag.Should().Be('"' + MistakeHttpContract.Sha256 + '"');

        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        bool IsBusiness(string path) => path == "/api/mistakes" || path.StartsWith("/api/mistakes/", StringComparison.Ordinal);
        var actual = endpoints
            .Where(endpoint => IsBusiness(endpoint.RoutePattern.RawText!))
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                .Select(method => method.ToLowerInvariant() + " " + Regex.Replace(endpoint.RoutePattern.RawText!, @":\w+", ""))).ToHashSet();
        var specified = MistakeHttpContract.Definition.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(method => method.Name + " " + path.Name)).ToHashSet();
        actual.Should().HaveCount(8).And.BeEquivalentTo(specified);
        foreach (var operation in MistakeHttpContract.Definition.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject()))
        {
            var security = operation.Value.GetProperty("security").EnumerateArray().ToList();
            security.Should().ContainSingle();
            security[0].EnumerateObject().Select(value => value.Name).Should().Contain("EmendaApiKey").And.NotContain("Bearer");
        }
        const string reports = "/api/exam-reports/{student:guid}/{exam:guid}/{subject:int}/";
        var reportRoutes = new HashSet<string> { "GET draft", "PUT draft", "GET preview", "POST publish", "GET published", "GET history",
            "GET legacy/inventory", "POST legacy/import",
            "GET exports/{binding:guid}/options", "POST exports/{binding:guid}", "GET exports/{binding:guid}/{id:guid}",
            "DELETE exports/{binding:guid}/{id:guid}", "GET exports/{binding:guid}/{id:guid}/file" };
        foreach (var other in endpoints.Where(endpoint => !IsBusiness(endpoint.RoutePattern.RawText!)))
        {
            var path = other.RoutePattern.RawText!;
            // Private report API v1 has its own signed scope and does not change the pinned mistake contract.
            if (path.StartsWith(reports, StringComparison.Ordinal))
            {
                var method = Assert.Single(other.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods);
                var suffix = path[reports.Length..];
                Assert.True(reportRoutes.Remove(method + " " + suffix));
                suffix = Regex.Replace(suffix, @"\{\w+:guid\}", _ => Guid.NewGuid().ToString());
                using var request = new HttpRequestMessage(new HttpMethod(method),
                    $"/api/exam-reports/{Guid.NewGuid():D}/{Guid.NewGuid():D}/2/{suffix}");
                using var denied = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
                continue;
            }
            // The Homework projection has its own product-caller contract, independent of v15.
            if (path == "/api/repractice/review/{operation}")
            {
                other.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Should().Equal("POST");
                using var denied = await client.PostAsJsonAsync("/api/repractice/review/context", new { });
                denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
                continue;
            }
            if (path == "/api/repractice/sources")
            {
                other.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName.Should().Be("HomeworkRepracticeSourcesV1");
                other.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Should().Equal("POST");
                using var denied = await client.PostAsync(path, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
                denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
                continue;
            }
            // The published v15 REST artifact predates the MCP guide and transport.
            if (path == "/setup")
            {
                other.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Should().Equal("GET");
                continue;
            }
            if (path is "/mcp" or "/mcp/")
            {
                other.Metadata.GetMetadata<McpAccessRequired>().Should().NotBeNull();
                continue;
            }
            var namespaces = MistakeHttpContract.Definition.GetProperty("x-ruoyu")
                .GetProperty("otherNamespaces").EnumerateObject().Select(entry => entry.Name);
            namespaces.Should().Contain(owner => BelongsToNamespace(path, owner),
                "every other public route must have an explicit namespace owner: {0}", path);
        }
        Assert.Empty(reportRoutes);
        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/contracts/mistake-http-v15.json");
        conditional.Headers.TryAddWithoutValidation("If-None-Match", "\"different\", W/" + response.Headers.ETag.Tag);
        using var unchanged = await client.SendAsync(conditional);
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await unchanged.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        (await client.GetAsync("/contracts/mistake-http-v999.json")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("mistake-http-v1", "mistake-http-v15")][InlineData("mistake-http-v2", "mistake-http-v15")]
    [InlineData("mistake-http-v3", "mistake-http-v15")][InlineData("mistake-http-v4", "mistake-http-v15")]
    [InlineData("mistake-http-v5", "mistake-http-v15")][InlineData("mistake-http-v6", "mistake-http-v15")]
    [InlineData("emenda-extraction-v26", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v25", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v24", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v22", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v23", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v16", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v20", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v21", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v19", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v18", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v17", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v15", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v14", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v13", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v12", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v11", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v10", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v9", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v8", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v7", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v6", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v5", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v4", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v3", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v2", "emenda-extraction-v27")]
    [InlineData("mistake-http-v8", "mistake-http-v15")]
    [InlineData("mistake-http-v9", "mistake-http-v15")]
    [InlineData("mistake-http-v10", "mistake-http-v15")]
    [InlineData("mistake-http-v13", "mistake-http-v15")]
    [InlineData("mistake-http-v14", "mistake-http-v15")]
    [InlineData("mistake-http-v12", "mistake-http-v15")]
    [InlineData("mistake-http-v11", "mistake-http-v15")]
    [InlineData("mistake-http-v7", "mistake-http-v15")]
    [InlineData("emenda-intake-v1", "emenda-extraction-v27")]
    [InlineData("emenda-extraction-v1", "emenda-extraction-v27")]
    public async Task PreviousPublishedBytesStayAvailableWithTheirOwnHashAndHistoricalMarkerAsync(string version, string successor)
    {
        using var factory = new StandaloneWebApplicationFactory(null);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/contracts/" + version + ".json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var original = typeof(MistakeHttpContract).Assembly.GetManifestResourceStream(version + ".json")!;
        using var bytes = new MemoryStream(); await original.CopyToAsync(bytes);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(bytes.ToArray());
        response.Headers.ETag!.Tag.Should().Be('"' + Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant() + '"');
        response.Headers.GetValues("X-Emenda-Contract-Status").Should().Equal("historical");
        response.Headers.GetValues("Link").Single().Should().Contain(successor + ".json");
        response.Headers.ETag.Tag.Should().NotBe('"' + MistakeHttpContract.Sha256 + '"');
        using var conditional = new HttpRequestMessage(HttpMethod.Get, "/contracts/" + version + ".json");
        conditional.Headers.TryAddWithoutValidation("If-None-Match", "W/" + response.Headers.ETag.Tag);
        using var cached = await client.SendAsync(conditional);
        cached.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await cached.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/api/integrations/storage-audit/references/snapshots", false)]
    [InlineData("/api/integrations/storage-audit/references", false)]
    [InlineData("/api/integrations/storage-audit/references-extra", false)]
    [InlineData("/api/integrations/unowned", false)]
    [InlineData("/api/other", false)]
    public void IntegrationNamespaceOwnershipDoesNotHideOtherPublicRoutes(string path, bool expected)
    {
        var namespaces = MistakeHttpContract.Definition.GetProperty("x-ruoyu")
            .GetProperty("otherNamespaces").EnumerateObject().Select(entry => entry.Name);
        namespaces.Any(owner => BelongsToNamespace(path, owner)).Should().Be(expected);
    }

    private static bool BelongsToNamespace(string path, string owner) =>
        path == owner || (owner != "/" && path.StartsWith(owner + "/", StringComparison.Ordinal));

    [Fact]
    public async Task PublisherWorksWithoutAnyBusinessRegistrationAndCancellationCannotCallInfrastructureAsync()
    {
        var builder = WebApplication.CreateBuilder();
        // The appsettings copy in the test output no longer carries a Logging section.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.MapMistakeContractEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        (await client.GetAsync("/contracts/mistake-http-v15.json")).StatusCode.Should().Be(HttpStatusCode.OK);
        using var extraction = await client.GetAsync("/contracts/emenda-extraction-v27.json");
        extraction.EnsureSuccessStatusCode();
        extraction.Headers.Contains("X-Emenda-Contract-Status").Should().BeFalse();
        using var contract = System.Text.Json.JsonDocument.Parse(await extraction.Content.ReadAsStringAsync());
        var requestBodies = contract.RootElement.GetProperty("components").GetProperty("requestBodies");
        requestBodies.TryGetProperty("QuestionRevision", out _).Should().BeFalse();
        requestBodies.TryGetProperty("ExtractionRevision", out _).Should().BeFalse();
        var paths = contract.RootElement.GetProperty("paths");
        var annotation = paths.GetProperty("/api/intake/extractions/collection/{student}/exams/{id}/pages/{position}/annotation");
        Assert.True(annotation.TryGetProperty("get", out _));
        Assert.True(annotation.GetProperty("put").GetProperty("responses").TryGetProperty("409", out _));
        var pageManifest = paths.GetProperty("/api/intake/extractions/images").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.Equal(60, pageManifest.GetProperty("properties").GetProperty("pages").GetProperty("maxItems").GetInt32());
        foreach (var prefix in new[] { "/api/intake/extractions/{id}", "/admin/api/extractions/{id}" })
        {
            foreach (var suffix in new[] { "/questions", "/questions/{questionId}" })
                paths.TryGetProperty(prefix + suffix, out _).Should().BeFalse();
            foreach (var suffix in new[] { "/reanalyze", "/reanalysis-requests", "/questions/{questionId}/adjust", "/questions/{questionId}/adjustment-requests" })
                paths.GetProperty(prefix + suffix).TryGetProperty("post", out _).Should().BeTrue();
            var adoption = paths.GetProperty(prefix + "/proposals/{proposalId}/adopt").GetProperty("post");
            var schema = adoption.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
            schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["requestKey", "expectedVersion"]);
            schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        }
        var review = contract.RootElement.GetProperty("paths").GetProperty("/api/intake/extractions/{id}/questions/{questionId}/review")
            .GetProperty("post").GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        review.GetProperty("properties").TryGetProperty("rootCause", out _).Should().BeFalse();
        using var star = new HttpRequestMessage(HttpMethod.Get, "/contracts/mistake-http-v15.json");
        star.Headers.TryAddWithoutValidation("If-None-Match", "*");
        (await client.SendAsync(star)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Single();
        var http = new DefaultHttpContext { RequestServices = app.Services, RequestAborted = new CancellationToken(true) };
        http.Request.RouteValues["version"] = MistakeContractEndpoints.Version;
        Func<Task> canceled = () => endpoint.RequestDelegate!(http);
        await canceled.Should().ThrowAsync<OperationCanceledException>();
        // No DB or OSS services exist in this host: a dependency access would fail the request.
    }
}
