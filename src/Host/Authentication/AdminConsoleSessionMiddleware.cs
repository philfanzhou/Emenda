using Microsoft.AspNetCore.Antiforgery;

namespace Emenda.Host.Authentication;

/// <summary>Checks the session-bound antiforgery token on admin writes and logout.</summary>
public sealed class AdminConsoleSessionMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if ((path.StartsWithSegments("/admin/api") || path.StartsWithSegments(AdminConsoleConstants.Prefix + "/logout"))
            && context.User.Identity?.IsAuthenticated == true
            && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
            && context.RequestServices.GetRequiredService<AdminConsoleSettings>().Available
            && !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { success = false, message = "A valid anti-forgery token is required." }, context.RequestAborted);
            return;
        }
        await next(context);
    }
}
