namespace Emenda.Host.Mcp;

internal static class McpSetupPage
{
    // The public origin belongs to the client. Never interpolate proxy headers or credentials.
    private static readonly string Verification = ReadPage("Verify");
    private static readonly string Html = ReadPage("Setup").Replace("<!-- verify -->", Verification);
    private static readonly string Consent = ReadPage("Authorize").Replace("<!-- verify -->", Verification);

    private static string ReadPage(string name)
    {
        using var stream = typeof(McpSetupPage).Assembly.GetManifestResourceStream($"Emenda.Host.Mcp.{name}.html")
            ?? throw new InvalidOperationException("Missing MCP setup page.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static IResult Get(HttpContext context) => Page(context, Html, false);
    internal static IResult Authorize(HttpContext context) => Page(context, Consent, true);

    private static IResult Page(HttpContext context, string html, bool consent)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        if (consent) headers.ContentSecurityPolicy += "; connect-src 'self'";
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = consent ? "same-origin" : "no-referrer";
        return Results.Content(html, "text/html; charset=utf-8");
    }
}
