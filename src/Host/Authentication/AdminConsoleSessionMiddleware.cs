using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using SignaCore.Client.AspNetCore;

namespace Emenda.Host.Authentication;

/// <summary>
/// Enforces CSRF on standard-OIDC admin writes. For SignaCore sessions the
/// package authenticates the cookie and validates the antiforgery credential.
/// </summary>
public sealed class AdminConsoleSessionMiddleware(RequestDelegate next)
{
    internal const string ReauthenticationRequired = "Re-authentication is required.";
    internal const string CsrfRequired = "A valid anti-forgery token is required.";

    public async Task InvokeAsync(HttpContext context)
    {
        var settings = context.RequestServices.GetRequiredService<AdminConsoleSettings>();
        if (settings.StandardOidc)
        {
            // Every data mutation, including logout, shares the same session-bound CSRF boundary.
            var path = context.Request.Path;
            if ((path.StartsWithSegments("/admin/api") || path.StartsWithSegments(AdminConsoleConstants.Prefix + "/logout"))
                && context.User.Identity?.IsAuthenticated == true
                && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
                && !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
            {
                await RejectAsync(context, StatusCodes.Status403Forbidden, CsrfRequired);
                return;
            }
            await next(context);
            return;
        }
        if (settings.Available
            && context.Request.Path.StartsWithSegments("/admin/api")
            && context.Request.Cookies.TryGetValue(AdminConsoleConstants.SessionCookie, out var cookie)
            && !string.IsNullOrWhiteSpace(cookie))
        {
            var session = await context.AuthenticateAsync(
                SignaCoreHostedLoginDefaults.SessionAuthenticationScheme);
            if (session.Succeeded)
            {
                context.User = session.Principal!;
            }
            else if (session.Failure is not null)
            {
                await RejectAsync(context, StatusCodes.Status403Forbidden, CsrfRequired);
                return;
            }
            else
            {
                await RejectAsync(context, StatusCodes.Status401Unauthorized, ReauthenticationRequired);
                return;
            }
        }

        await next(context);
    }

    private static Task RejectAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { success = false, message }, context.RequestAborted);
    }
}
