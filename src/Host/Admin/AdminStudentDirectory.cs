using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Emenda.Host.Admin;

internal sealed class AdminStudentDirectory(HttpClient client, IConfiguration config)
{
    private sealed record Candidate(Guid Id, string Name, int Grade);
    private sealed record DirectoryPage(Candidate[] Items, int? NextPage);
    private sealed record Reply(bool Success, DirectoryPage? Data);

    internal static void Register(IServiceCollection services) =>
        services.AddHttpClient<AdminStudentDirectory>(http =>
        {
            http.Timeout = TimeSpan.FromSeconds(5);
            http.MaxResponseContentBufferSize = 64 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    internal async Task<IResult> SearchAsync(string? q, int? page, CancellationToken ct)
    {
        var keyword = q?.Trim();
        var current = page ?? 1;
        if (string.IsNullOrEmpty(keyword) || keyword.Length > 100 || current is < 1 or > 100000)
            return Results.BadRequest(new { message = "请输入 1 至 100 个字符的姓名关键字和有效页码。" });

        var settings = config.GetSection("Emenda:Admin:StudentDirectory");
        var key = settings["ApiKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Length is < 32 or > 4096 || key.Any(c => c < '!' || c > '~') ||
            !Uri.TryCreate(settings["BaseUrl"], UriKind.Absolute, out var origin) ||
            origin.Scheme is not ("http" or "https") || origin.Host.Length == 0 || origin.UserInfo.Length != 0 ||
            origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            return Unavailable();

        var path = QueryHelpers.AddQueryString("/api/admin/integrations/student-directory/search",
            new Dictionary<string, string?> { ["q"] = keyword, ["page"] = current.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        request.Headers.Add("X-Studia-Admin-Api-Key", key);
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return Unavailable();
            var reply = await response.Content.ReadFromJsonAsync<Reply>(ct);
            if (reply is not { Success: true, Data.Items: { Length: <= 20 } items } ||
                items.Any(s => s is null || s.Id == Guid.Empty || string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 100) ||
                (reply.Data.NextPage is int next && (next != current + 1 || next > 100000)))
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
