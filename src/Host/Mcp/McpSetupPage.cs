namespace Emenda.Host.Mcp;

internal static class McpSetupPage
{
    // The public origin belongs to the client. Never interpolate proxy headers or credentials.
    private static readonly string Html = ReadPage();

    private static string ReadPage()
    {
        using var stream = typeof(McpSetupPage).Assembly.GetManifestResourceStream("Emenda.Host.Mcp.Setup.html")
            ?? throw new InvalidOperationException("Missing MCP setup page.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static IResult Get(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        return Results.Content(Html, "text/html; charset=utf-8");
    }
}
