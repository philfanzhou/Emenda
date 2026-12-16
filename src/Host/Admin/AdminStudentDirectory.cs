using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Emenda.Host.Admin;

internal sealed class AdminStudentDirectory(HttpClient client, IConfiguration config)
{
    /// <summary>The timeout of one student-directory search.</summary>
    private const int RequestTimeoutSeconds = 5;

    /// <summary>The response buffer the student-directory client may hold.</summary>
    private const int MaxResponseBufferBytes = 64 * 1024;

    /// <summary>The longest search keyword a request may carry.</summary>
    private const int MaxKeywordLength = 100;

    /// <summary>The longest student name a directory entry may carry.</summary>
    private const int MaxNameLength = 100;

    /// <summary>The lowest page number a search may request, and the page a request without one reads.</summary>
    private const int MinPage = 1;

    /// <summary>The highest page number a search may request.</summary>
    private const int MaxPage = 100000;

    /// <summary>The number of directory entries one page may carry.</summary>
    private const int MaxPageItems = 20;

    /// <summary>The shortest admin API key the directory service accepts.</summary>
    private const int MinApiKeyLength = 32;

    /// <summary>The longest admin API key the directory service accepts.</summary>
    private const int MaxApiKeyLength = 4096;

    private sealed record Candidate(Guid Id, string Name, int Grade);
    private sealed record DirectoryPage(Candidate[] Items, int? NextPage);
    private sealed record Reply(bool Success, DirectoryPage? Data);

    internal static void Register(IServiceCollection services) =>
        services.AddHttpClient<AdminStudentDirectory>(http =>
        {
            http.Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds);
            http.MaxResponseContentBufferSize = MaxResponseBufferBytes;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    private const string Section = "Emenda:Admin:StudentDirectory";

    internal static void CheckConfiguration(IConfiguration configuration)
    {
        var settings = configuration.GetSection(Section);
        if ((!string.IsNullOrEmpty(settings["ApiKey"]) || !string.IsNullOrEmpty(settings["BaseUrl"])) &&
            !TryRead(settings, out _, out _))
            throw new InvalidOperationException($"Invalid {Section} BaseUrl or ApiKey.");
    }

    private static bool TryRead(IConfiguration settings, [NotNullWhen(true)] out string? key,
        [NotNullWhen(true)] out Uri? origin)
    {
        origin = null;
        key = settings["ApiKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Length is < MinApiKeyLength or > MaxApiKeyLength || key.Any(c => c < '!' || c > '~') ||
            !Uri.TryCreate(settings["BaseUrl"], UriKind.Absolute, out origin) ||
            origin.Scheme is not ("http" or "https") || origin.Host.Length == 0 || origin.UserInfo.Length != 0 ||
            origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            return false;
        return true;
    }

    internal async Task<IResult> SearchAsync(string? q, int? page, CancellationToken ct)
    {
        var keyword = q?.Trim();
        var current = page ?? MinPage;
        if (string.IsNullOrEmpty(keyword) || keyword.Length > MaxKeywordLength || current is < MinPage or > MaxPage)
            return Results.BadRequest(new { message = "请输入 1 至 100 个字符的姓名关键字和有效页码。" });

        if (!TryRead(config.GetSection(Section), out var key, out var origin)) return Unavailable();

        var path = QueryHelpers.AddQueryString("/api/admin/integrations/student-directory/search",
            new Dictionary<string, string?> { ["q"] = keyword, ["page"] = current.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        request.Headers.Add("X-Studia-Admin-Api-Key", key);
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return Unavailable();
            var reply = await response.Content.ReadFromJsonAsync<Reply>(ct);
            if (reply is not { Success: true, Data.Items: { Length: <= MaxPageItems } items } ||
                items.Any(s => s is null || s.Id == Guid.Empty || string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > MaxNameLength) ||
                (reply.Data.NextPage is int next && (next != current + 1 || next > MaxPage)))
                return Unavailable();

            return Results.Ok(new { success = true, data = reply.Data });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Unavailable(); }
        catch (HttpRequestException) { return Unavailable(); }
        catch (JsonException) { return Unavailable(); }
    }

    private static IResult Unavailable() => Results.Json(new { message = "学生目录暂不可用，可按学生 ID 查询。" },
        statusCode: StatusCodes.Status503ServiceUnavailable);
}
