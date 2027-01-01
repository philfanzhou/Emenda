using System.Text.Json;
using System.Text.Json.Serialization;
using Emenda.Host.Security;
using Microsoft.AspNetCore.Http.Features;

namespace Emenda.Host.Learning;

internal sealed record LearningRequest
{
    public required string Name { get; init; }
    public required Dictionary<string, JsonElement> Arguments { get; init; }
}

internal sealed record LearningResponse(object? Data, byte[]? Image = null, string? MimeType = null, bool Denied = false);

internal static class LearningOperations
{
    internal const string Route = "/api/learning/operations";
    private static readonly JsonSerializerOptions Input = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, MaxDepth = 32, PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<IResult> InvokeAsync(HttpContext http, IConfiguration config, ExamDispatcher exams,
        MistakeQueries mistakes, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.Request.Headers.ContainsKey("Origin") ||
            http.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] is not string caller)
            return Results.StatusCode(403);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = Math.Min(limit.MaxRequestBodySize ?? 65536, 65536);
        if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);
        try
        {
            var input = await http.Request.ReadFromJsonAsync<LearningRequest>(Input, ct);
            if (input is not { Name.Length: > 0, Arguments: { } args }) return Results.BadRequest();
            if (http.Request.Headers.ContainsKey(ExamDelegation.Header))
            {
                var grant = ExamDelegation.Verify(http, config, caller, input.Name);
                if (grant == null) return Results.Unauthorized();
                var result = await exams.InvokeAsync(grant, input, ct);
                return result.Denied ? Results.StatusCode(403) : Results.Json(result);
            }
            if (!PortalStudentAssertion.TryResolveMcpRead(http, config, input.Name, out var student))
                return Results.Unauthorized();
            http.Features.Set(new Learner(caller, student));
            bool Only(params string[] keys) => args.Keys.All(k => keys.Contains(k, StringComparer.Ordinal));
            int? Number(string key) => args.TryGetValue(key, out var v) ? v.GetInt32() : null;
            var response = input.Name switch
            {
                "tools/list" when args.Count == 0 => new LearningResponse(exams.Available(caller).ToArray()),
                "mistake_summary" when args.Count == 0 => new LearningResponse(await mistakes.Summary(ct)),
                "list_mistakes" when Only("page", "subject", "grade") =>
                    new LearningResponse(await mistakes.List(ct, Number("page") ?? 1, Number("subject"), Number("grade"))),
                "get_mistake" when Only("id") && args.ContainsKey("id") => new LearningResponse(await mistakes.Get(args["id"].GetGuid(), ct)),
                "get_mistake_image" when Only("id", "index") && args.ContainsKey("id") =>
                    await mistakes.Image(args["id"].GetGuid(), ct, Number("index") ?? 0),
                _ => null
            };
            return response == null ? Results.BadRequest() : Results.Json(response);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException or InvalidOperationException)
        {
            return Results.BadRequest();
        }
    }

    internal sealed record Learner(string Caller, string StudentId);
}
