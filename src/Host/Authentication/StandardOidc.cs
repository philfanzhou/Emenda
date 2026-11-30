using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Emenda.Host.Authentication;

internal static class StandardOidc
{
    internal const string Session = "Emenda.Cookie";
    internal const string Protocol = "Emenda.OpenIdConnect";

    public static IServiceCollection Add(IServiceCollection services, AdminConsoleSettings settings)
    {
        services.AddSingleton<AdminTicketStore>();
        services.AddAuthentication(Session)
            .AddCookie(Session, options =>
            {
                options.Cookie.Name = AdminConsoleConstants.SessionCookie;
                options.Cookie.Path = "/admin";
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
                options.SlidingExpiration = false;
                options.Events.OnRedirectToLogin = context => Status(context.Response, 401);
                options.Events.OnRedirectToAccessDenied = context => Status(context.Response, 403);
            })
            .AddOpenIdConnect(Protocol, options =>
            {
                options.Authority = settings.Authority;
                options.ClientId = settings.ClientId;
                options.ClientSecret = settings.ClientSecret;
                options.SignInScheme = Session;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.ResponseMode = OpenIdConnectResponseMode.Query;
                options.UsePkce = true;
                options.MapInboundClaims = false;
                options.CallbackPath = AdminConsoleConstants.CallbackPath;
                options.SignedOutCallbackPath = AdminConsoleConstants.LogoutReturnPath;
                options.SignedOutRedirectUri = "/admin?authResult=signedOut";
                options.RemoteSignOutPath = PathString.Empty;
                options.TokenValidationParameters.NameClaimType = "name";
                options.TokenValidationParameters.RoleClaimType = settings.RoleClaim;
                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    context.ProtocolMessage.RedirectUri = settings.RedirectUri;
                    return Task.CompletedTask;
                };
                options.Events.OnTicketReceived = context =>
                {
                    if (context.Principal?.IsInRole(settings.RequiredRole) != true)
                    {
                        context.HandleResponse();
                        context.Response.Redirect("/admin?authError=notAdmin");
                    }
                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    context.HandleResponse();
                    context.Response.Redirect("/admin?authError=signInFailed");
                    return Task.CompletedTask;
                };
                options.Events.OnAccessDenied = context =>
                {
                    context.HandleResponse();
                    context.Response.Redirect("/admin?authError=signInFailed");
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToIdentityProviderForSignOut = context =>
                {
                    context.ProtocolMessage.ClientId = settings.ClientId;
                    context.ProtocolMessage.PostLogoutRedirectUri = settings.PostLogoutRedirectUri;
                    return Task.CompletedTask;
                };
            });
        services.AddOptions<CookieAuthenticationOptions>(Session)
            .Configure<AdminTicketStore>((options, tickets) => options.SessionStore = tickets);
        services.AddAntiforgery(options =>
        {
            options.HeaderName = AdminConsoleConstants.CsrfHeader;
            options.Cookie.Name = AdminConsoleConstants.CsrfCookie;
            options.Cookie.Path = "/admin";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });
        services.AddAuthorizationBuilder().AddPolicy(AdminConsoleConstants.Policy, policy =>
        {
            policy.AddAuthenticationSchemes(Session);
            policy.RequireAuthenticatedUser().RequireRole(settings.RequiredRole);
        });
        return services;
    }

    public static void Map(WebApplication app)
    {
        var auth = app.MapGroup(AdminConsoleConstants.Prefix);
        auth.MapGet("/start", (string? returnUrl) =>
        {
            returnUrl ??= "/admin";
            if (!RedirectHttpResult.IsLocalUrl(returnUrl) ||
                !new PathString(returnUrl.Split('?', '#')[0]).StartsWithSegments("/admin"))
                return Results.BadRequest(new { success = false, message = "无效的登录返回地址。" });
            return Results.Challenge(new AuthenticationProperties { RedirectUri = returnUrl }, [Protocol]);
        });
        var session = auth.MapGroup("").RequireAuthorization(AdminConsoleConstants.Policy);
        session.MapGet("/session", async (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var ticket = await http.AuthenticateAsync(Session);
            return Results.Ok(new { success = true, data = new { authenticated = true,
                username = http.User.Identity?.Name ?? http.User.FindFirst("sub")?.Value,
                expiresAt = ticket.Properties?.ExpiresUtc } });
        });
        session.MapGet("/csrf", (HttpContext http, IAntiforgery csrf) =>
            Results.Ok(new { token = csrf.GetAndStoreTokens(http).RequestToken }));
        session.MapPost("/logout", async (HttpContext http, ILoggerFactory logs) =>
        {
            await http.SignOutAsync(Session);
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                await http.SignOutAsync(Protocol, new AuthenticationProperties { RedirectUri = "/admin?authResult=signedOut" });
                var url = http.Response.Headers.Location.ToString();
                http.Response.Headers.Remove("Location");
                if (Uri.TryCreate(url, UriKind.Absolute, out var destination) && destination.Scheme == "https")
                    return Results.Ok(new { logoutUrl = url });
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or OperationCanceledException)
            {
                logs.CreateLogger("AdminOidc").LogInformation("Provider logout unavailable after local sign-out.");
            }
            return Results.Ok(new { outcome = "local_only", logoutUrl = (string?)null });
        });
    }

    private static Task Status(HttpResponse response, int status)
    {
        response.StatusCode = status;
        return response.WriteAsJsonAsync(new { success = false, message = status == 401 ? "请先登录。" : "需要管理员权限。" });
    }
}

internal sealed class AdminTicketStore : ITicketStore, IDisposable
{
    private readonly MemoryCache tickets = new(new MemoryCacheOptions { SizeLimit = AdminConsoleRegistration.TicketCapacity });
    private readonly Lock mutations = new();

    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        lock (mutations)
        {
            // A full MemoryCache silently declines new entries. Make room before issuing the cookie.
            if (tickets.Count >= AdminConsoleRegistration.TicketCapacity)
                tickets.Compact(1d / AdminConsoleRegistration.TicketCapacity);
            var key = Guid.NewGuid().ToString("N");
            Save(key, ticket);
            return Task.FromResult(key);
        }
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        lock (mutations)
        {
            if (tickets.TryGetValue(key, out _)) Save(key, ticket);
        }
        return Task.CompletedTask;
    }

    private void Save(string key, AuthenticationTicket ticket) =>
        tickets.Set(key, ticket, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = ticket.Properties.ExpiresUtc });

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => Task.FromResult(tickets.Get<AuthenticationTicket>(key));
    public Task RemoveAsync(string key)
    {
        lock (mutations) tickets.Remove(key);
        return Task.CompletedTask;
    }
    public void Dispose() => tickets.Dispose();
}
