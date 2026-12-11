namespace Emenda.Host.Authentication;

/// <summary>Browser routes, cookie names and authorization policy for the admin console.</summary>
public static class AdminConsoleConstants
{
    /// <summary>The route prefix for the console login and session endpoints.</summary>
    public const string Prefix = "/admin/auth/oidc";

    public const string CallbackPath = "/admin/auth/oidc/callback";

    public const string LogoutReturnPath = "/admin/auth/oidc/logout/return";

    public const string SessionCookie = "emendaAdminSession";

    public const string CsrfCookie = "emendaAdminCsrf";

    public const string CsrfHeader = "X-CSRF-TOKEN";

    /// <summary>The admin console page a completed logout returns to.</summary>
    public const string ConsolePath = "/admin";

    /// <summary>The authorization policy protecting every admin console endpoint.</summary>
    public const string Policy = "EmendaAdminConsole";

    internal const string NotConfiguredMessage = "The admin console is not configured.";
}

/// <summary>
/// Bound and validated configuration of the admin console slice
/// (<c>Emenda:Admin</c>). Missing keys disable admin login while the public API keeps running.
/// </summary>
public sealed record AdminConsoleSettings(
    bool Available,
    string Authority,
    string ClientId,
    string ClientSecret,
    string RedirectUri,
    string PostLogoutRedirectUri,
    string RequiredRole = "admin")
{
    /// <summary>The longest a configured redirect URI may be.</summary>
    private const int MaxRedirectUriLength = 500;

    /// <summary>The highest character code a configured redirect URI may carry.</summary>
    private const int MaxUriCharCode = 127;

    public IReadOnlyList<string> MissingKeys { get; init; } = [];
    public string RoleClaim { get; init; } = "role";

    internal static AdminConsoleSettings Read(IConfiguration configuration)
    {
        var required = new[]
        {
            "Emenda:Admin:Oidc:Authority",
            "Emenda:Admin:Oidc:ClientId",
            "Emenda:Admin:Oidc:ClientSecret",
            "Emenda:Admin:Oidc:RedirectUri",
            "Emenda:Admin:Oidc:PostLogoutRedirectUri"
        };
        var missing = required.Where(key => string.IsNullOrWhiteSpace(configuration[key])).ToArray();
        var requiredRole = string.IsNullOrWhiteSpace(configuration["Emenda:Admin:RequiredRole"])
            ? "admin"
            : configuration["Emenda:Admin:RequiredRole"]!;
        if (missing.Length > 0)
            return new AdminConsoleSettings(false, "", "", "", "", "", requiredRole) { MissingKeys = missing };

        var authority = (configuration["Emenda:Admin:Oidc:Authority"] ?? "").TrimEnd('/');
        var redirect = configuration["Emenda:Admin:Oidc:RedirectUri"] ?? "";
        var postLogout = configuration["Emenda:Admin:Oidc:PostLogoutRedirectUri"] ?? "";
        if (!IsSafeUri(authority, out _)) throw new InvalidOperationException("Emenda:Admin:Oidc:Authority");
        if (!IsSafeUri(redirect, out var redirectUri)
            || redirectUri!.AbsolutePath != AdminConsoleConstants.CallbackPath
            || redirectUri.AbsoluteUri != redirect || redirect.Length > MaxRedirectUriLength
            || redirect.Any(c => c > MaxUriCharCode))
            throw new InvalidOperationException("Emenda:Admin:Oidc:RedirectUri");
        if (!IsSafeUri(postLogout, out var postLogoutUri)
            || postLogoutUri!.AbsolutePath != AdminConsoleConstants.LogoutReturnPath
            || postLogoutUri.AbsoluteUri != postLogout || postLogout.Length > MaxRedirectUriLength
            || postLogout.Any(c => c > MaxUriCharCode)
            || postLogoutUri.GetLeftPart(UriPartial.Authority) != redirectUri.GetLeftPart(UriPartial.Authority))
            throw new InvalidOperationException("Emenda:Admin:Oidc:PostLogoutRedirectUri");
        var requireHttps = configuration["Emenda:Admin:Oidc:Provider"]?.ToLowerInvariant() switch
        {
            null or "" or "signacore" => false,
            "standard" => true,
            _ => throw new InvalidOperationException("Emenda:Admin:Oidc:Provider must be Standard or SignaCore.")
        };
        if (requireHttps && (!authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || redirectUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("Standard OIDC requires HTTPS authority and callback URLs.");
        return new AdminConsoleSettings(
            true,
            authority,
            configuration["Emenda:Admin:Oidc:ClientId"]!,
            configuration["Emenda:Admin:Oidc:ClientSecret"]!,
            redirect,
            postLogout,
            requiredRole) { RoleClaim = configuration["Emenda:Admin:Oidc:RoleClaim"] ?? "role" };
    }

    internal static bool IsSafeUri(string value, out Uri? uri)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out uri)
            && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            && !value.Any(char.IsControl) && !value.Contains('*')
            && uri.Scheme is "http" or "https";
    }

    public override string ToString() => "AdminConsoleSettings";
}
