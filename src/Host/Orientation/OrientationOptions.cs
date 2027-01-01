using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Net.Http.Json;

namespace ImageProcessing;

internal sealed record OrientationOptions
{
    public bool Enabled { get; init; }
    public string Endpoint { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public int Concurrency { get; init; } = 2;
    public int HttpSeconds { get; init; } = 40;
    public int WriteSeconds { get; init; } = 30;
    public int LeaseSeconds { get; init; } = 90;
    public int SignatureSeconds { get; init; } = 120;

    internal static void Register(IServiceCollection services, IConfiguration config, string connection)
    {
        var options = config.GetSection("Orientation").Get<OrientationOptions>() ?? new();
        if (!options.Enabled) return;
        if (options.Concurrency is < 1 or > 32 || options.LeaseSeconds <= options.HttpSeconds + options.WriteSeconds ||
            options.HttpSeconds < 1 || options.WriteSeconds < 1 || options.SignatureSeconds is < 1 or > 900 ||
            !Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
            || url.UserInfo.Length != 0 || url.Query.Length != 0 || string.IsNullOrWhiteSpace(options.ApiKey))
            throw new InvalidOperationException("Invalid orientation settings.");
        services.AddSingleton(options);
        services.AddSingleton(new OrientationQueue(connection, options.LeaseSeconds));
        services.AddScoped<OrientationFiles>();
        services.AddHttpClient("orientation", client =>
        {
            client.BaseAddress = url;
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("ApiKey", options.ApiKey);
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
        services.AddSingleton<OrientationMonitor>();
        services.AddHostedService(s => s.GetRequiredService<OrientationMonitor>());
        services.AddHostedService<OrientationWorker>();
        services.AddHostedService<ArchivePublisher>();
    }
}

internal sealed record ImageAttempt(Guid Id, Guid File, long Revision, string Key, string Digest, Guid Token,
    Guid Operation, int Retries, int? Degrees);
internal sealed record OutputInfo(string MediaType, int Width, int Height, int Bytes, string Sha256, string Encoding);
internal sealed record OrientationResult(string Decision, int? Degrees, int Width, int Height, bool Standardized,
    OutputInfo? Output, double? Confidence, int? Votes);
internal sealed record ImageReply(OrientationResult Result, byte[]? Body);
internal sealed class OrientationError(string code, int wait = 0) : Exception(code)
{
    public int Wait { get; } = wait;
}

internal static class OrientationProtocol
{
    internal static async Task<ImageReply> ReadAsync(HttpResponseMessage response, ImageAttempt input, CancellationToken ct)
    {
        const int max = 15 * 1024 * 1024;
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => new OrientationError("busy",
                    Math.Clamp((int)(response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 2), 1, 3600)),
                HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType => new OrientationError("invalid-image"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new OrientationError("authentication"),
                HttpStatusCode.Conflict => new OrientationError("source-changed"),
                HttpStatusCode.BadGateway or HttpStatusCode.BadRequest => new OrientationError("source-read"),
                _ => new OrientationError("service")
            };
        }
        var type = response.Content.Headers.ContentType?.MediaType;
        var binary = type is "image/jpeg" or "image/png";
        if (!binary && type != "application/json") throw new OrientationError("protocol");
        await response.Content.LoadIntoBufferAsync(binary ? max : 8192, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var metadata = binary ? Convert.FromBase64String(response.Headers.GetValues("Orientation-Result").Single()) : bytes;
        var result = JsonSerializer.Deserialize<OrientationResult>(metadata, JsonSerializerOptions.Web)
            ?? throw new OrientationError("protocol");
        if (result.Width < 1 || result.Height < 1 ||
            result.Decision switch
            {
                "uncertain" => result.Degrees != null,
                "upright" => result.Degrees != 0,
                "rotated" => result.Degrees is not (90 or 180 or 270),
                _ => true
            } || input.Degrees != null && result.Degrees != input.Degrees ||
            binary != (result.Standardized || result.Decision == "rotated") || binary != (result.Output != null))
            throw new OrientationError("protocol");
        if (result.Output is { } output)
        {
            if (output.Bytes != bytes.Length || bytes.Length is 0 or > max || output.MediaType != type ||
                output.Width is < 1 or > 8192 || output.Height is < 1 or > 8192 ||
                (long)output.Width * output.Height > 16_000_000 ||
                Convert.ToHexStringLower(SHA256.HashData(bytes)) != output.Sha256 ||
                !(type == "image/jpeg" ? bytes.AsSpan().StartsWith(new byte[] {255,216,255}) :
                    bytes.AsSpan().StartsWith(new byte[] {137,80,78,71,13,10,26,10})))
                throw new OrientationError("integrity");
        }
        return new(result, binary ? bytes : null);
    }
}
