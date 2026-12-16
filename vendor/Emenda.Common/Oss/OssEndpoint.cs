namespace Emenda.Common.Oss;

public readonly record struct OssEndpoint(string Authority, int Port, bool Secure)
{
    public string Origin => $"{(Secure ? "https" : "http")}://{Authority}";

    public static OssEndpoint Parse(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Port <= 0
            || !value.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)
            || value.Any(char.IsWhiteSpace) || value.Any(char.IsControl))
            throw InvalidEndpoint();

        // Stored legacy image identities compare the original host spelling and explicit default port.
        var authority = value[(uri.Scheme.Length + 3)..];
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (authority.Length == 0 || authority.EndsWith(':') || authority.IndexOfAny(['/', '\\', '@', '?', '#']) >= 0)
            throw InvalidEndpoint();

        return new(authority, uri.Port, uri.Scheme == Uri.UriSchemeHttps);
    }

    private static ArgumentException InvalidEndpoint() =>
        new("Oss:InternalEndpoint must be an http:// or https:// origin with an optional port and no credentials, path, query or fragment.");
}
