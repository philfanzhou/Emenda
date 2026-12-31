using Emenda.HttpContracts;
using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;

namespace Emenda.Host;

/// <summary>Immutable release metadata, independent of every business dependency.</summary>
public static class MistakeContractEndpoints
{
    public const string Version = "mistake-http-v16";
    public const string ExtractionVersion = "emenda-extraction-v28";
    private static readonly byte[] Document = ReadDocument(Version);
    private static readonly IReadOnlyDictionary<string, byte[]> CurrentDocuments = new Dictionary<string, byte[]>
    {
        [Version] = Document,
        [ExtractionVersion] = ReadDocument(ExtractionVersion)
    };
    // Published bytes stay available; each names the contract that replaces it.
    private static readonly IReadOnlyDictionary<string, (byte[] Document, string Successor)> HistoricalDocuments =
        new Dictionary<string, (byte[], string)>
        {
            ["emenda-extraction-v27"] = (ReadDocument("emenda-extraction-v27"), ExtractionVersion),
            ["mistake-http-v15"] = (ReadDocument("mistake-http-v15"), Version),
            ["mistake-http-v1"] = (ReadDocument("mistake-http-v1"), Version),
            ["mistake-http-v2"] = (ReadDocument("mistake-http-v2"), Version),
            ["mistake-http-v3"] = (ReadDocument("mistake-http-v3"), Version),
            ["mistake-http-v4"] = (ReadDocument("mistake-http-v4"), Version),
            ["mistake-http-v5"] = (ReadDocument("mistake-http-v5"), Version),
            ["mistake-http-v6"] = (ReadDocument("mistake-http-v6"), Version),
            ["mistake-http-v7"] = (ReadDocument("mistake-http-v7"), Version),
            ["mistake-http-v8"] = (ReadDocument("mistake-http-v8"), Version),
            ["mistake-http-v9"] = (ReadDocument("mistake-http-v9"), Version),
            ["mistake-http-v10"] = (ReadDocument("mistake-http-v10"), Version),
            ["mistake-http-v14"] = (ReadDocument("mistake-http-v14"), Version),
            ["mistake-http-v13"] = (ReadDocument("mistake-http-v13"), Version),
            ["mistake-http-v12"] = (ReadDocument("mistake-http-v12"), Version),
            ["mistake-http-v11"] = (ReadDocument("mistake-http-v11"), Version),
            ["emenda-extraction-v16"] = (ReadDocument("emenda-extraction-v16"), ExtractionVersion),
            ["emenda-extraction-v22"] = (ReadDocument("emenda-extraction-v22"), ExtractionVersion),
            ["emenda-extraction-v26"] = (ReadDocument("emenda-extraction-v26"), ExtractionVersion),
            ["emenda-extraction-v25"] = (ReadDocument("emenda-extraction-v25"), ExtractionVersion),
            ["emenda-extraction-v24"] = (ReadDocument("emenda-extraction-v24"), ExtractionVersion),
            ["emenda-extraction-v23"] = (ReadDocument("emenda-extraction-v23"), ExtractionVersion),
            ["emenda-extraction-v21"] = (ReadDocument("emenda-extraction-v21"), ExtractionVersion),
            ["emenda-extraction-v20"] = (ReadDocument("emenda-extraction-v20"), ExtractionVersion),
            ["emenda-extraction-v19"] = (ReadDocument("emenda-extraction-v19"), ExtractionVersion),
            ["emenda-extraction-v18"] = (ReadDocument("emenda-extraction-v18"), ExtractionVersion),
            ["emenda-extraction-v17"] = (ReadDocument("emenda-extraction-v17"), ExtractionVersion),
            ["emenda-extraction-v15"] = (ReadDocument("emenda-extraction-v15"), ExtractionVersion),
            ["emenda-extraction-v14"] = (ReadDocument("emenda-extraction-v14"), ExtractionVersion),
            ["emenda-extraction-v13"] = (ReadDocument("emenda-extraction-v13"), ExtractionVersion),
            ["emenda-extraction-v12"] = (ReadDocument("emenda-extraction-v12"), ExtractionVersion),
            ["emenda-extraction-v11"] = (ReadDocument("emenda-extraction-v11"), ExtractionVersion),
            ["emenda-extraction-v10"] = (ReadDocument("emenda-extraction-v10"), ExtractionVersion),
            ["emenda-extraction-v9"] = (ReadDocument("emenda-extraction-v9"), ExtractionVersion),
            ["emenda-extraction-v8"] = (ReadDocument("emenda-extraction-v8"), ExtractionVersion),
            ["emenda-extraction-v7"] = (ReadDocument("emenda-extraction-v7"), ExtractionVersion),
            ["emenda-extraction-v6"] = (ReadDocument("emenda-extraction-v6"), ExtractionVersion),
            ["emenda-extraction-v5"] = (ReadDocument("emenda-extraction-v5"), ExtractionVersion),
            ["emenda-extraction-v4"] = (ReadDocument("emenda-extraction-v4"), ExtractionVersion),
            ["emenda-extraction-v3"] = (ReadDocument("emenda-extraction-v3"), ExtractionVersion),
            ["emenda-extraction-v2"] = (ReadDocument("emenda-extraction-v2"), ExtractionVersion),
            ["emenda-intake-v1"] = (ReadDocument("emenda-intake-v1"), ExtractionVersion),
            ["emenda-extraction-v1"] = (ReadDocument("emenda-extraction-v1"), ExtractionVersion)
        };
    public static string Sha256 { get; } = Convert.ToHexString(SHA256.HashData(Document)).ToLowerInvariant();
    private static readonly EntityTagHeaderValue Tag = new('"' + Sha256 + '"');

    public static IEndpointRouteBuilder MapMistakeContractEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/contracts/{version}.json", async (string version, HttpContext http) =>
        {
            http.RequestAborted.ThrowIfCancellationRequested();
            byte[] document;
            if (CurrentDocuments.TryGetValue(version, out var current))
                document = current;
            else if (HistoricalDocuments.TryGetValue(version, out var historical))
            {
                document = historical.Document;
                http.Response.Headers["Link"] = "</contracts/" + historical.Successor + ".json>; rel=\"latest-version\"";
                http.Response.Headers["X-Emenda-Contract-Status"] = "historical";
            }
            else
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var tag = version == Version ? Tag : new EntityTagHeaderValue('"' + Convert.ToHexString(SHA256.HashData(document)).ToLowerInvariant() + '"');
            http.Response.GetTypedHeaders().ETag = tag;
            http.Response.Headers.CacheControl = "public, no-cache";
            // Weak comparison is correct for conditional GET. A malformed condition is ignored.
            if (EntityTagHeaderValue.TryParseList(http.Request.Headers.IfNoneMatch.Select(value => value ?? string.Empty).ToArray(), out var conditions)
                && conditions.Any(value => value == EntityTagHeaderValue.Any || value.Compare(tag, useStrongComparison: false)))
            {
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            http.Response.ContentType = "application/json";
            http.Response.ContentLength = document.Length;
            await http.Response.Body.WriteAsync(document, http.RequestAborted);
        }).AllowAnonymous();
        return endpoints;
    }

    private static byte[] ReadDocument(string version)
    {
        using var stream = typeof(MistakeHttpContract).Assembly.GetManifestResourceStream(version + ".json")
            ?? throw new InvalidOperationException("The release must embed every published Mistake contract.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
