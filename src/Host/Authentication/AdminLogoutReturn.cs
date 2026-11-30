using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace Emenda.Host.Authentication;

/// <summary>Binds a pending OIDC logout to its initiating browser until the first return.</summary>
internal sealed class AdminLogoutReturn : IDisposable
{
    private const string CookieName = AdminConsoleConstants.SessionCookie + "-logout-return";
    private const int Capacity = 256;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly MemoryCache pending = new(new MemoryCacheOptions { SizeLimit = Capacity });
    private readonly Lock gate = new();

    public string Issue(HttpContext http, bool secure)
    {
        var handle = RandomNumberGenerator.GetHexString(32);
        lock (gate)
        {
            if (pending.Count >= Capacity) pending.Compact(1d / Capacity);
            pending.Set(handle, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });
        }
        var cookie = Cookie(secure);
        cookie.MaxAge = Lifetime;
        http.Response.Cookies.Append(CookieName, handle, cookie);
        return handle;
    }

    public bool Consume(HttpContext http, string? handle, bool secure)
    {
        if (handle is null || http.Request.Cookies[CookieName] != handle) return false;
        lock (gate)
        {
            if (!pending.TryGetValue(handle, out _)) return false;
            pending.Remove(handle);
        }
        http.Response.Cookies.Delete(CookieName, Cookie(secure));
        return true;
    }

    private static CookieOptions Cookie(bool secure) => new()
    {
        Path = AdminConsoleConstants.LogoutReturnPath,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = secure,
        IsEssential = true
    };

    public void Dispose() => pending.Dispose();
}
