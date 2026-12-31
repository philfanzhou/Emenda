using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Emenda.Host.Security;

namespace Emenda.Host.Mcp;

// Only the portal can establish student access. Never return its credentials to either client.
internal sealed class McpPairing(HttpClient portal, string origin, string caller, TimeProvider clock)
{
    private const int Lifetime = 300;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Device> pending = [];
    private readonly Dictionary<string, Grant> active = [];

    private sealed class Device(string digest, DateTimeOffset createdAt)
    {
        internal readonly string Digest = digest;
        internal readonly DateTimeOffset Deadline = createdAt.AddSeconds(Lifetime);
        internal DateTimeOffset LastPoll = createdAt;
        internal int Attempts;
        internal string? Ticket;
        internal string? Receipt;
        internal string? Access;
        internal DateTimeOffset Expires;
        internal Student[] Students = [];
        internal string? Selected;
    }

    private sealed record Grant(McpKey Key, string Access, DateTimeOffset Expires, string Receipt)
    {
        internal bool Verified;
    }
    private sealed record Student(string Id, string Name);
    private sealed record Account(bool Success, bool StudentLookupConfirmed, Student[]? Students,
        string? AccessToken, long ExpiresIn, bool IsTeacher, bool StudentPortalEnabled);
    internal sealed record Login(string Code, string Username, string Password);
    internal sealed record Approval(string Code, string? StudentId, string? Action = null);

    internal static void Register(IServiceCollection services, IConfiguration config)
    {
        var settings = config.GetSection("Emenda:Mcp:Portal");
        if (!settings.Exists()) return;
        if (!Uri.TryCreate(settings["BaseUrl"], UriKind.Absolute, out var backend)
            || backend.Scheme is not ("http" or "https") || backend.UserInfo != ""
            || backend.PathAndQuery != "/" || backend.Fragment != ""
            || !Uri.TryCreate(settings["PublicOrigin"], UriKind.Absolute, out var web)
            || web.Scheme != "https" || web.UserInfo != "" || web.GetLeftPart(UriPartial.Authority) != settings["PublicOrigin"]
            || string.IsNullOrWhiteSpace(settings["Caller"])
            || !config.GetSection("Emenda:Security:Callers").GetChildren().Any(c => c["Name"] == settings["Caller"]))
            throw new InvalidOperationException("Invalid Emenda:Mcp:Portal BaseUrl, PublicOrigin or Caller.");
        services.AddHttpClient(nameof(McpPairing), client =>
        {
            client.BaseAddress = backend;
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 128 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false, UseProxy = false });
        var callerName = settings["Caller"]!;
        services.AddSingleton(sp => new McpPairing(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(McpPairing)),
            web.GetLeftPart(UriPartial.Authority), callerName, TimeProvider.System));
    }

    internal void Map(WebApplication app)
    {
        app.MapGet("/setup/authorize", McpSetupPage.Authorize);
        var group = app.MapGroup("/setup").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var browser = http.Request.Path.StartsWithSegments("/setup/login") || http.Request.Path.StartsWithSegments("/setup/approve");
            if (browser ? http.Request.Headers.Origin.ToString() != origin : http.Request.Headers.ContainsKey("Origin"))
                return Results.StatusCode(403);
            if (http.Request.QueryString.HasValue) return Results.BadRequest();
            return await next(context);
        });
        group.MapPost("/device", Begin);
        group.MapPost("/login", LoginAsync);
        group.MapPost("/approve", ApproveAsync);
        group.MapPost("/token", Redeem);
        group.MapPost("/revoke", (HttpRequest request) =>
        {
            lock (gate) return active.Remove(Hash(Bearer(request))) ? Results.NoContent() : Results.Unauthorized();
        });
    }

    private static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Bearer(HttpRequest request) =>
        AuthenticationHeaderValue.TryParse(request.Headers.Authorization.ToString(), out var header)
        && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? header.Parameter ?? "" : "";

    private IResult Begin()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var id in pending.Where(p => p.Value.Deadline <= now).Select(p => p.Key).ToArray()) pending.Remove(id);
            foreach (var id in active.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray()) active.Remove(id);
            if (pending.Count >= 1024 || active.Count >= 4096) return Results.StatusCode(429);
            var code = RandomHex(6);
            var device = code + RandomHex(32);
            if (!pending.TryAdd(code, new Device(Hash(device), now))) return Results.StatusCode(429);
            return Results.Ok(new { user_code = code, device_code = device, expires_in = Lifetime, interval = 5 });
        }
    }

    private async Task<IResult> LoginAsync(Login login, CancellationToken ct)
    {
        if (login.Code is not { Length: 12 } || string.IsNullOrWhiteSpace(login.Username)
            || login.Username.Length > 200 || login.Password is not { Length: > 0 and <= 512 }) return Results.BadRequest();
        Device? device;
        lock (gate)
        {
            if (!pending.TryGetValue(login.Code, out device) || device.Deadline <= clock.GetUtcNow()
                || device.Access != null) return Results.StatusCode(410);
            if (++device.Attempts > 5) return Results.StatusCode(429);
        }
        var start = clock.GetUtcNow();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password-login")
            { Content = JsonContent.Create(new { login.Username, login.Password }) };
        Account? account;
        try { account = await SendAsync(message, ct); }
        catch (PortalUnavailableException) { return Results.StatusCode(503); }
        if (account == null || !account.Success) return Results.Unauthorized();
        if (account.AccessToken is not { Length: > 0 and <= 16384 } || account.AccessToken.Any(c => c < '!' || c > '~')
            || account.ExpiresIn <= 0)
            return Results.StatusCode(503);
        if (!Allowed(account)) return Results.StatusCode(403);
        var ticket = RandomHex(32);
        lock (gate)
        {
            if (device.Access != null || device.Deadline <= clock.GetUtcNow()) return Results.StatusCode(410);
            device.Access = account.AccessToken;
            device.Expires = start.AddSeconds(Math.Min(account.ExpiresIn, 7200));
            device.Students = account.Students!;
            device.Ticket = Hash(login.Code + ":" + ticket);
            return Results.Ok(new { ticket, students = device.Students, expiresAt = device.Expires });
        }
    }

    private async Task<IResult> ApproveAsync(Approval approval, HttpRequest request, CancellationToken ct)
    {
        if (approval.Code is not { Length: 12 }) return Results.BadRequest();
        var bearer = Bearer(request);
        if (bearer.Length != 64) return Results.Unauthorized();
        var ticket = Hash(approval.Code + ":" + bearer);
        Device? device;
        lock (gate)
        {
            if (approval.Action == "status" && approval.StudentId == null)
                return Status(approval.Code, ticket);
            if (approval.Action != null) return Results.BadRequest();
            if (!pending.TryGetValue(approval.Code, out device) ||
                device.Ticket != ticket || device.Access == null || device.Deadline <= clock.GetUtcNow())
                return Results.Unauthorized();
            if (approval.StudentId == null)
            {
                pending.Remove(approval.Code);
                return Results.NoContent();
            }
            if (!device.Students.Any(s => s.Id == approval.StudentId)) return Results.StatusCode(403);
        }
        try
        {
            if (!await OwnsAsync(device.Access, approval.StudentId, ct)) return Results.StatusCode(403);
        }
        catch (PortalUnavailableException) { return Results.StatusCode(503); }
        lock (gate)
        {
            if (device.Ticket != ticket || device.Deadline <= clock.GetUtcNow() || device.Expires <= clock.GetUtcNow()
                || !pending.ContainsKey(approval.Code)) return Results.StatusCode(410);
            // The browser can now only read progress, never approve twice or claim the key.
            device.Receipt = ticket;
            device.Ticket = null;
            device.Selected = approval.StudentId;
            return Results.NoContent();
        }
    }

    private IResult Status(string code, string receipt)
    {
        var now = clock.GetUtcNow();
        if (pending.TryGetValue(code, out var device) && device.Receipt == receipt)
        {
            var until = device.Deadline < device.Expires ? device.Deadline : device.Expires;
            if (until <= now) return Results.StatusCode(410);
            return Results.Ok(new
            {
                state = "waiting", secondsLeft = (int)Math.Ceiling((until - now).TotalSeconds),
                stalled = now - device.LastPoll > TimeSpan.FromSeconds(20)
            });
        }
        var grant = active.Values.FirstOrDefault(g => g.Receipt == receipt);
        if (grant == null || grant.Expires <= now || grant.Key.CreatedAt.AddSeconds(Lifetime) <= now)
            return Results.StatusCode(410);
        return Results.Ok(new { state = grant.Verified ? "verified" : "issued" });
    }

    internal void MarkVerified(McpKey key)
    {
        lock (gate)
            if (active.TryGetValue(key.Digest, out var grant)) grant.Verified = true;
    }

    private IResult Redeem(HttpRequest request)
    {
        var secret = Bearer(request);
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (secret.Length != 76 || !pending.TryGetValue(secret[..12], out var device)
                || device.Digest != Hash(secret) || device.Deadline <= now) return Results.Unauthorized();
            if (device.Selected == null)
            {
                device.LastPoll = now;
                return Results.StatusCode(202);
            }
            pending.Remove(secret[..12]);
            if (device.Expires <= now) return Results.Unauthorized();
            var token = "epair" + RandomHex(32);
            var key = new McpKey(Guid.NewGuid(), caller, device.Selected, "Portal", Hash(token), now);
            active.Add(key.Digest, new Grant(key, device.Access!, device.Expires, device.Receipt!));
            return Results.Ok(new { token, expiresAt = device.Expires });
        }
    }

    internal async Task<McpKey?> AuthenticateAsync(string token, CallerRegistry registry, CancellationToken ct)
    {
        var digest = Hash(token);
        Grant? grant;
        lock (gate)
            if (!active.TryGetValue(digest, out grant) || grant.Expires <= clock.GetUtcNow()) return null;
        if (!(await registry.ListAsync(ct)).Any(c => c.Name == caller && c.IsActiveProduct)) return null;
        if (!await OwnsAsync(grant.Access, grant.Key.StudentId, ct))
        {
            lock (gate) active.Remove(digest);
            return null;
        }
        lock (gate) return active.ContainsKey(digest) && grant.Expires > clock.GetUtcNow() ? grant.Key : null;
    }

    private static bool Allowed(Account account) => account.Success && account.StudentLookupConfirmed
        && (!account.IsTeacher || account.StudentPortalEnabled) && account.Students is { Length: > 0 }
        && account.Students.All(s => s != null && !string.IsNullOrWhiteSpace(s.Id) && s.Id.Length <= 36
            && !s.Id.Any(char.IsControl) && !string.IsNullOrWhiteSpace(s.Name));

    private async Task<bool> OwnsAsync(string access, string student, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var account = await SendAsync(message, ct);
        return account != null && Allowed(account) && account.Students!.Any(s => s.Id == student);
    }

    private async Task<Account?> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        try
        {
            using var response = await portal.SendAsync(message, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return null;
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<Account>(ct) ?? throw new PortalUnavailableException();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            throw new PortalUnavailableException();
        }
    }
}

internal sealed class PortalUnavailableException : Exception;
