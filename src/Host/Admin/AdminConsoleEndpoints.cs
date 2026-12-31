using ServiceMantle.ApiKey;
using Emenda.Host.Authentication;
using Emenda.Host.Services.Extraction;
using Microsoft.Extensions.Options;
using Emenda.Host.Security;
using System.Text.Json;

namespace Emenda.Host.Admin;

/// <summary>
/// Serves the console pages, mounts the configured login provider and protects
/// the caller and mistake management routes with the admin session policy.
/// </summary>
public static class AdminConsoleEndpoints
{
    public static WebApplication MapAdminConsole(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<AdminConsoleSettings>();
        var page = CallerPage.Render(AdminConsoleRenderState.For(
            app.Services.GetService<DynamicCallerStore>() is { } store ? (store.UsesPostgres ? "PostgreSQL" : store.Path) : null));

        app.MapGet("/admin/callers", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Text(page, ConsoleLayout.MediaType);
        });
        app.MapGet("/admin", (HttpContext http, Guid? job, IOptions<ExtractionOptions> options) =>
        {
            if (job is null) return RegistryPage.Render(http, false);
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Text(ExtractionPage.Render(job.Value, options.Value.IsConfigured), ConsoleLayout.MediaType);
        });
        app.MapGet("/admin/mistakes", (HttpContext http) => RegistryPage.Render(http, true));

        if (!settings.Available)
        {
            var disabled = app.MapGroup(AdminConsoleConstants.Prefix);
            disabled.MapGet("/start", Disabled);
            disabled.MapGet("/callback", Disabled);
            disabled.MapGet("/csrf", Disabled);
            disabled.MapGet("/session", Disabled);
            disabled.MapPost("/logout", Disabled);
            disabled.MapGet("/logout/return", Disabled);
            return app;
        }

        StandardOidc.Map(app);

        var api = app.MapGroup("/admin/api")
            .RequireAuthorization(AdminConsoleConstants.Policy)
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    context.HttpContext.Response.Headers.CacheControl = "no-store";
                    return await next(context).ConfigureAwait(false);
                }
                catch (DynamicCallerStoreUnavailableException ex)
                {
                    return Results.Json(new { success = false, message = ex.Message },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });
        api.MapGet("/students/search", (string? q, int? page, AdminStudentDirectory directory, CancellationToken ct) =>
            directory.SearchAsync(q, page, ct));
        var gatewayOnly = app.Configuration.GetValue<bool>("Emenda:Mcp:GatewayOnly");
        api.MapGet("/callers", (CallerRegistry registry, CancellationToken ct) => ListCallers(registry, gatewayOnly, ct));
        if (!gatewayOnly) api.MapPost("/mcp-keys", IssueMcpKey);
        if (!gatewayOnly) api.MapPost("/mcp-keys/{id:guid}/rotate", async (Guid id, CallerRegistry registry, HttpContext http, CancellationToken ct) =>
        {
            if (registry.DynamicStore is not { } dynamicStore) return StoreUnavailable();
            var token = await dynamicStore.RotateMcpKeyAsync(id, Actor(http), ct);
            return token == null ? Results.NotFound() : Results.Json(new { success = true, data = new { id, token } });
        });
        api.MapDelete("/mcp-keys/{id:guid}", async (Guid id, CallerRegistry registry, HttpContext http, CancellationToken ct) =>
        {
            if (registry.DynamicStore is not { } store) return StoreUnavailable();
            return await store.RevokeMcpKeyAsync(id, Actor(http), ct)
                ? Results.NoContent() : Results.NotFound(new { message = "MCP 密钥不存在。" });
        });
        api.MapPost("/callers", CreateCaller);
        api.MapGet("/callers/{name}/secret", RevealSecret);
        api.MapPost("/callers/{name}/rotate", RotateCaller);
        api.MapPut("/callers/{name}", UpdateCaller);
        api.MapDelete("/callers/{name}", DeleteCaller);
        AdminMistakeEndpoints.Map(api.MapGroup("/mistakes"));
        return app;
    }

    private static IResult Disabled() => Results.Json(
        new { success = false, message = AdminConsoleConstants.NotConfiguredMessage },
        statusCode: StatusCodes.Status503ServiceUnavailable);

    // ---- callers management ----

    private static async Task<IResult> IssueMcpKey(CallerRegistry registry, HttpContext http, CancellationToken ct)
    {
        if (registry.DynamicStore is not { } store) return StoreUnavailable();
        using var body = await ReadJsonBody(http, ct);
        if (body?.RootElement.ValueKind != JsonValueKind.Object || BodyString(body, "caller") is not { } name)
            return Results.BadRequest(new { message = "请选择调用方。" });
        var caller = await FindCallerAsync(registry, name, ct);
        if (caller is not { Enabled: true }) return CallerNotFound();
        try
        {
            var (key, token) = await store.IssueMcpKeyAsync(caller.Name, BodyString(body, "studentId")?.Trim() ?? "",
                BodyString(body, "label")?.Trim() ?? "", Actor(http), ct);
            return Results.Ok(new { success = true, data = new { key.Id, token } });
        }
        catch (ArgumentException error) { return Results.BadRequest(new { message = error.Message }); }
    }

    private static async Task<IResult> ListCallers(CallerRegistry registry, bool gatewayOnly, CancellationToken ct)
    {
        var entries = await registry.ListAsync(ct).ConfigureAwait(false);
        var keys = !gatewayOnly && registry.DynamicStore is { } store ? await store.ListMcpKeysAsync(ct) : [];
        return Results.Json(new
        {
            success = true,
            data = entries.Select(entry => new
            {
                name = entry.Name,
                mcpKeys = gatewayOnly || registry.DynamicStore is null ? null : keys.Where(k => k.Caller == entry.Name).Select(k => new { k.Id, k.Label, k.StudentId, k.CreatedAt }),
                maskedKey = Mask(entry.ApiKey),
                source = entry.Source == CallerEntrySource.Configuration ? "configuration" : "dynamic",
                enabled = entry.Enabled,
                scopes = entry.Scopes,
                expiresAt = entry.ExpiresAt,
                canOperateExtractions = entry.CanOperateExtractions,
                note = entry.Note,
                createdAtUtc = entry.CreatedAtUtc,
                updatedAtUtc = entry.UpdatedAtUtc
            })
        });
    }

    private static async Task<IResult> CreateCaller(
        CallerRegistry registry,
        HttpContext http,
        CancellationToken ct)
    {
        using var body = await ReadJsonBody(http, ct).ConfigureAwait(false);
        var name = BodyString(body, "name");
        var note = BodyString(body, "note") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return Results.Json(new { success = false, message = "name 是必填项。" }, statusCode: 400);
        var store = registry.DynamicStore;
        if (store is null)
            return StoreUnavailable();
        try
        {
            if (!TryAccess(body!, out var scopes, out var expiry, out _))
                return Results.BadRequest(new { message = "Invalid scopes or expiration." });
            if (await FindCallerAsync(registry, name, ct) != null)
                return Results.Conflict(new { message = "Caller already exists. Rotate its credential instead." });
            var entry = await store.CreateAsync(name, GenerateKey(), Actor(http), note, scopes ?? [], expiry, ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { success = true, data = new { name = entry.Name, apiKey = entry.ApiKey } });
        }
        catch (ArgumentException ex)
        {
            return Results.Json(new { success = false, message = ex.Message }, statusCode: 400);
        }
    }

    private static async Task<IResult> RevealSecret(
        string name, CallerRegistry registry, CancellationToken ct)
    {
        var entry = await FindCallerAsync(registry, name, ct).ConfigureAwait(false);
        if (entry is null)
            return CallerNotFound();
        if (entry.ApiKeyDigest != null)
            return Results.Json(new { success = false, message = "仅保存密钥摘要，请轮换密钥。" }, statusCode: 409);
        if (entry.Source != CallerEntrySource.Dynamic)
            return Results.Json(
                new { success = false, message = "静态配置条目的密钥由部署配置持有，不在控制台显示；可用轮换生成动态覆盖。" },
                statusCode: 409);
        return Results.Json(new { success = true, data = new { name = entry.Name, apiKey = entry.ApiKey } });
    }

    private static async Task<IResult> RotateCaller(
        string name, CallerRegistry registry, HttpContext http, CancellationToken ct)
    {
        var store = registry.DynamicStore;
        if (store is null)
            return StoreUnavailable();
        var existing = await FindCallerAsync(registry, name, ct).ConfigureAwait(false);
        if (existing is null)
            return CallerNotFound();
        http.Response.Headers.CacheControl = "no-store";
        var rotated = await store.RotateAsync(existing, GenerateKey(), Actor(http), ct).ConfigureAwait(false);
        if (rotated is null) return CallerNotFound();
        return Results.Json(new { success = true, data = new { name = rotated.Name, apiKey = rotated.ApiKey } });
    }

    private static async Task<IResult> UpdateCaller(
        string name, CallerRegistry registry, HttpContext http, CancellationToken ct)
    {
        var store = registry.DynamicStore;
        if (store is null)
            return StoreUnavailable();
        if (await IsConfigurationManagedAsync(registry, name, ct).ConfigureAwait(false))
            return ConfigurationManaged();
        using var body = await ReadJsonBody(http, ct).ConfigureAwait(false);
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
            return Results.Json(new { success = false, message = "请求体必须是 JSON 对象。" }, statusCode: 400);
        const string capability = "canOperateExtractions";
        var canOperateExtractions = BodyBool(body, capability);
        if (canOperateExtractions is null && body.RootElement.TryGetProperty(capability, out _))
            return Results.Json(new { success = false, message = "canOperateExtractions 必须是布尔值。" }, statusCode: 400);
        if (canOperateExtractions == true &&
            (await FindCallerAsync(registry, name, ct))?.Scopes is { } current &&
            !current.Contains(ReviewAccess.Product))
            return Results.BadRequest(new { message = "Operations require product access." });
        if (!TryAccess(body, out var scopes, out var expiry, out var replaceExpiry) ||
            scopes != null && canOperateExtractions != null)
            return Results.BadRequest(new { message = "Invalid scopes or expiration." });
        var enabled = BodyBool(body, "enabled");
        var note = BodyString(body, "note");
        var updated = await store.UpdateAsync(name, enabled, note, canOperateExtractions, ct, scopes, expiry, replaceExpiry).ConfigureAwait(false);
        if (updated != null) Audit(http, "updated", updated.Name);
        return updated is null
            ? CallerNotFound()
            : Results.Json(new
            {
                success = true,
                data = new { name = updated.Name, enabled = updated.Enabled, canOperateExtractions = updated.CanOperateExtractions, updated.Scopes, updated.ExpiresAt }
            });
    }

    private static async Task<IResult> DeleteCaller(
        string name, CallerRegistry registry, HttpContext http, CancellationToken ct)
    {
        var store = registry.DynamicStore;
        if (store is null)
            return StoreUnavailable();
        if (await IsConfigurationManagedAsync(registry, name, ct).ConfigureAwait(false))
            return ConfigurationManaged();
        var removed = await store.RemoveAsync(name, ct).ConfigureAwait(false);
        if (removed != null) Audit(http, "deleted", removed.Name);
        return removed is null
            ? CallerNotFound()
            : Results.Json(new { success = true, data = new { name = removed.Name } });
    }

    /// <summary>The effective caller entry carrying this name, matched case-insensitively.</summary>
    private static async Task<EffectiveCallerEntry?> FindCallerAsync(CallerRegistry registry, string name, CancellationToken ct) =>
        (await registry.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when a static configuration entry holds this name, so the console must not manage it.</summary>
    private static async Task<bool> IsConfigurationManagedAsync(CallerRegistry registry, string name, CancellationToken ct) =>
        (await registry.ListAsync(ct).ConfigureAwait(false)).Any(entry =>
            string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase) && entry.Source == CallerEntrySource.Configuration);

    private static IResult StoreUnavailable() => Results.Json(
        new { success = false, message = "未配置动态凭据文件（Emenda:Security:DynamicCallers:Path）。" },
        statusCode: 503);

    private static IResult CallerNotFound() =>
        Results.Json(new { success = false, message = "调用方不存在。" }, statusCode: 404);

    private static IResult ConfigurationManaged() => Results.Json(
        new { success = false, message = "静态配置调用方由部署配置管理；请修改部署配置，或先轮换为动态凭据再进行管理。" },
        statusCode: StatusCodes.Status409Conflict);

    private static async Task<JsonDocument?> ReadJsonBody(HttpContext http, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(http.Request.Body);
            var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            return JsonDocument.Parse(json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or BadHttpRequestException)
        {
            return null;
        }
    }

    private static string? BodyString(JsonDocument? body, string property)
    {
        if (body is null) return null;
        return body.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool? BodyBool(JsonDocument? body, string property)
    {
        if (body is null) return null;
        return body.RootElement.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
    }

    private static string Actor(HttpContext http) =>
        http.User.Identity?.Name is { Length: > 0 } name ? name : http.User.FindFirst("sub")?.Value ?? "admin";

    private static void Audit(HttpContext http, string operation, string caller) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Emenda.CallerAudit")
            .LogInformation("Administrator {Actor} {Operation} caller {Caller}", Actor(http), operation, caller);

    private static string GenerateKey() => ApiCredential.GenerateKey();

    private static bool TryAccess(JsonDocument body, out string[]? scopes, out DateTimeOffset? expiry, out bool replaceExpiry)
    {
        scopes = null;
        expiry = null;
        replaceExpiry = body.RootElement.TryGetProperty("expiresAt", out var date);
        if (replaceExpiry && date.ValueKind != JsonValueKind.Null)
        {
            if (date.ValueKind != JsonValueKind.String || !date.TryGetDateTimeOffset(out var value)) return false;
            expiry = value;
        }
        if (!body.RootElement.TryGetProperty("scopes", out var grants)) return true;
        if (grants.ValueKind != JsonValueKind.Array ||
            grants.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String ||
                !ReviewAccess.Assignable.Names.Contains(x.GetString()!))) return false;
        scopes = grants.EnumerateArray().Select(x => x.GetString()!).Distinct().ToArray();
        return scopes.Contains(ReviewAccess.Product)
            ? scopes.All(scope => scope is ReviewAccess.Product or ReviewAccess.Extraction)
            : !scopes.Contains(ReviewAccess.Extraction);
    }

    private static string Mask(string key) =>
        key.Length <= 8 ? "****" : key[..4] + "****" + key[^4..];
}
