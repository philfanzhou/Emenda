using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Emenda.Host.Security;
using Microsoft.AspNetCore.Http.Features;

namespace Emenda.Host.Mcp;

internal sealed record McpAccessRequired(bool GatewayOnly);

internal sealed class McpAccessMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, CallerRegistry registry)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<McpAccessRequired>() is not { } access)
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        // Native agent clients do not need browser cross-origin access.
        if (context.Request.Headers.ContainsKey("Origin"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        McpKey? key;
        try
        {
            key = access.GatewayOnly ? GatewayKey(context) :
                await AuthenticateAsync(context.Request, registry, context.RequestAborted);
        }
        catch (Exception error) when (error is DynamicCallerStoreUnavailableException or PortalUnavailableException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (key is null)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = Math.Min(limit.MaxRequestBodySize ?? long.MaxValue, 64 * 1024);
        context.Features.Set(key);
        await next(context);
    }

    private static McpKey? GatewayKey(HttpContext context)
    {
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        if (context.Items[ProductCallerAuthenticationMiddleware.CallerNameItemKey] is not string caller)
            return null;
        if (context.Request.Headers.ContainsKey(ExamDelegation.Header))
        {
            var names = context.Request.Headers[PrivateCatalog.OperationHeader];
            if (names.Count != 1 || names[0] is not { } op ||
                ExamDelegation.Verify(context, config, caller, op) is not { } delegation) return null;
            context.Features.Set(delegation);
            return new McpKey(Guid.Empty, caller, delegation.Student, "Ruoyu", "", DateTimeOffset.UtcNow);
        }
        string? student;
        string? operation = null;
        if (context.Request.Headers.TryGetValue(PrivateCatalog.OperationHeader, out var values))
        {
            if (values.Count != 1 || values[0] is not { Length: > 0 } name ||
                !PrivateCatalog.IsOperation(name) ||
                !PortalStudentAssertion.TryResolveMcpRead(context, config, name, out student))
                return null;
            operation = name;
        }
        else if (!PortalStudentAssertion.TryResolveMcpStudent(context, config, out student))
            return null;
        context.Features.Set(new PrivateCatalog.ReadScope(caller, student, operation));
        return new McpKey(Guid.Empty, caller, student, "Ruoyu", "", DateTimeOffset.UtcNow);
    }

    private static async Task<McpKey?> AuthenticateAsync(HttpRequest request, CallerRegistry registry, CancellationToken ct)
    {
        var headers = request.Headers.Authorization;
        if (headers.Count != 1 ||
            !AuthenticationHeaderValue.TryParse(headers[0], out var auth) ||
            !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            auth.Parameter is not { Length: 69 } token)
            return null;
        if (token.StartsWith("epair", StringComparison.Ordinal) &&
            request.HttpContext.RequestServices.GetService<McpPairing>() is { } pairing)
            return await pairing.AuthenticateAsync(token, registry, ct);
        if (registry.DynamicStore is not { } store || !token.StartsWith("emcp_", StringComparison.Ordinal))
            return null;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var key = (await store.ListMcpKeysAsync(ct)).SingleOrDefault(k =>
            CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(k.Digest)));
        if (key is null) return null;
        var callers = await registry.ListAsync(ct);
        return callers.Any(c => c.IsActiveProduct && c.Name == key.Caller) ? key : null;
    }
}
