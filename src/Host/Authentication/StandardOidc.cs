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
    private const string SignedOutPage = AdminConsoleConstants.ConsolePath + "?authResult=signedOut";
    private const string LogoutHandle = "Emenda.LogoutReturn";

    /// <summary>The lifetime of an admin console session cookie.</summary>
    private const int SessionLifetimeMinutes = 30;

    /// <summary>The clock skew tolerated when an identity token is validated.</summary>
    private const int TokenClockSkewSeconds = 30;

    public static IServiceCollection Add(IServiceCollection services, AdminConsoleSettings settings)
    {
        var httpCallback = new Uri(settings.RedirectUri).Scheme == Uri.UriSchemeHttp;
        var cookieSecurity = httpCallback ? CookieSecurePolicy.None : CookieSecurePolicy.Always;
        var authority = new Uri(settings.Authority);
        services.AddSingleton<AdminTicketStore>();
        services.AddSingleton<AdminLogoutReturn>();
        services.AddAuthentication(Session)
            .AddCookie(Session, options =>
            {
                options.Cookie.Name = AdminConsoleConstants.SessionCookie;
                options.Cookie.Path = "/admin";
                options.Cookie.SecurePolicy = cookieSecurity;
                options.ExpireTimeSpan = TimeSpan.FromMinutes(SessionLifetimeMinutes);
                options.SlidingExpiration = false;
                options.Events.OnRedirectToLogin = context => Status(context.Response, StatusCodes.Status401Unauthorized);
                options.Events.OnRedirectToAccessDenied = context => Status(context.Response, StatusCodes.Status403Forbidden);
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
                options.DisableTelemetry = true;
                options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(TokenClockSkewSeconds);
                options.RequireHttpsMetadata = authority.Scheme == Uri.UriSchemeHttps;
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                options.CorrelationCookie.SecurePolicy = cookieSecurity;
                options.NonceCookie.SameSite = SameSiteMode.Lax;
                options.NonceCookie.SecurePolicy = cookieSecurity;
                options.MapInboundClaims = false;
                options.CallbackPath = AdminConsoleConstants.CallbackPath;
                options.SignedOutCallbackPath = AdminConsoleConstants.LogoutReturnPath;
                options.SignedOutRedirectUri = SignedOutPage;
                options.RemoteSignOutPath = PathString.Empty;
                options.TokenValidationParameters.NameClaimType = "name";
                options.TokenValidationParameters.RoleClaimType = settings.RoleClaim;
                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    context.ProtocolMessage.RedirectUri = settings.RedirectUri;
                    return Task.CompletedTask;
                };
                options.Events.OnMessageReceived = async context =>
                {
                    var query = context.Request.Query;
                    var metadata = await context.Options.ConfigurationManager!.GetConfigurationAsync(context.HttpContext.RequestAborted);
                    if ((metadata.AuthorizationResponseIssParameterSupported || query.ContainsKey("iss"))
                        && (query["iss"].Count != 1 || query["iss"][0] != metadata.Issuer))
                        context.Fail("Unexpected authorization response issuer.");
                };
                options.Events.OnTokenValidated = context =>
                {
                    if (context.SecurityToken?.SignatureAlgorithm is null or "" or "none")
                    {
                        context.Fail("A signed ID token is required.");
                        return Task.CompletedTask;
                    }
                    context.Properties!.StoreTokens([new AuthenticationToken
                    {
                        Name = OpenIdConnectParameterNames.IdToken,
                        Value = context.TokenEndpointResponse!.IdToken
                    }]);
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
                    if (!Uri.TryCreate(context.ProtocolMessage.IssuerAddress, UriKind.Absolute, out var destination)
                        || (destination.Scheme != Uri.UriSchemeHttps
                            && destination.GetLeftPart(UriPartial.Authority) != authority.GetLeftPart(UriPartial.Authority)))
                    {
                        context.HandleResponse();
                        return Task.CompletedTask;
                    }
                    var returns = context.HttpContext.RequestServices.GetRequiredService<AdminLogoutReturn>();
                    context.Properties.Items[LogoutHandle] = returns.Issue(context.HttpContext, !httpCallback);
                    context.ProtocolMessage.PostLogoutRedirectUri = settings.PostLogoutRedirectUri;
                    return Task.CompletedTask;
                };
                options.Events.OnSignedOutCallbackRedirect = context =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    var returns = context.HttpContext.RequestServices.GetRequiredService<AdminLogoutReturn>();
                    if (context.Request.Query["state"].Count != 1 || context.Properties?.RedirectUri != SignedOutPage
                        || !returns.Consume(context.HttpContext, context.Properties.GetString(LogoutHandle), !httpCallback))
                    {
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    }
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
            options.Cookie.SecurePolicy = cookieSecurity;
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
        auth.MapGet("/start", async (HttpContext http, AdminConsoleSettings settings, string? returnUrl, ILoggerFactory logs) =>
        {
            returnUrl ??= AdminConsoleConstants.ConsolePath;
            if (!returnUrl.StartsWith('/') || !RedirectHttpResult.IsLocalUrl(returnUrl)
                || !Uri.TryCreate(new Uri(settings.RedirectUri), returnUrl, out var destination)
                || !new PathString(destination.AbsolutePath).StartsWithSegments(AdminConsoleConstants.ConsolePath))
                return Results.BadRequest(new { success = false, message = "无效的登录返回地址。" });
            try
            {
                await http.ChallengeAsync(Protocol, new AuthenticationProperties { RedirectUri = returnUrl });
                return Results.Empty;
            }
            catch (Exception error) when (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested
                && error is InvalidOperationException or HttpRequestException or OperationCanceledException or IOException)
            {
                logs.CreateLogger("AdminOidc").LogWarning("Could not start sign-in with the configured identity provider.");
                return Results.Redirect("/admin?authError=identityUnavailable");
            }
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
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                await http.SignOutAsync(Protocol, new AuthenticationProperties { RedirectUri = SignedOutPage });
                var url = http.Response.Headers.Location.ToString();
                http.Response.Headers.Remove("Location");
                if (url.Length > 0)
                    return Results.Ok(new { logoutUrl = url });
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or OperationCanceledException)
            {
                logs.CreateLogger("AdminOidc").LogInformation("Provider logout unavailable. Ending the local session.");
            }
            finally
            {
                await http.SignOutAsync(Session);
            }
            return Results.Ok(new { outcome = "local_only", logoutUrl = (string?)null });
        });
    }

    private static Task Status(HttpResponse response, int status)
    {
        response.StatusCode = status;
        return response.WriteAsJsonAsync(new { success = false, message = status == StatusCodes.Status401Unauthorized
            ? "请先登录。" : "需要管理员权限。" });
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
