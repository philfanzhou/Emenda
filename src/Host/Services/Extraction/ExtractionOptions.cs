namespace Emenda.Host.Services.Extraction;

public sealed class ExtractionOptions
{
    /// <summary>The default per-operation timeout in seconds.</summary>
    private const int DefaultOperationTimeoutSeconds = 600;

    /// <summary>The lowest accepted per-operation timeout in seconds.</summary>
    private const int MinOperationTimeoutSeconds = 1;

    /// <summary>The highest accepted per-operation timeout in seconds.</summary>
    private const int MaxOperationTimeoutSeconds = 1800;

    /// <summary>The shortest accepted tutor API key.</summary>
    private const int MinTutorApiKeyLength = 32;

    /// <summary>The longest accepted tutor API key.</summary>
    private const int MaxTutorApiKeyLength = 256;

    public bool CleanupLegacyObjects { get; set; }
    public const string SectionName = "Emenda:Extraction";
    public string TutorBaseUrl { get; set; } = "";
    public string TutorApiKey { get; set; } = "";
    public int OperationTimeoutSeconds { get; set; } = DefaultOperationTimeoutSeconds;

    public bool IsConfigured => OperationTimeoutSeconds is >= MinOperationTimeoutSeconds and <= MaxOperationTimeoutSeconds
        && !string.IsNullOrWhiteSpace(TutorApiKey) && TutorApiKey.Length is >= MinTutorApiKeyLength and <= MaxTutorApiKeyLength && !TutorApiKey.Any(char.IsControl)
        && !string.IsNullOrWhiteSpace(TutorBaseUrl) && !TutorBaseUrl.Any(char.IsWhiteSpace)
        && Uri.TryCreate(TutorBaseUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment) && uri.AbsolutePath == "/";

    internal static ExtractionOptions Read(IConfiguration configuration, Layout.StructaDocLayoutOptions layout)
    {
        var settings = configuration.GetSection(SectionName).Get<ExtractionOptions>() ?? new();
        if (string.IsNullOrEmpty(settings.TutorBaseUrl) && string.IsNullOrEmpty(settings.TutorApiKey)
            && string.IsNullOrEmpty(layout.BaseUrl) && string.IsNullOrEmpty(layout.ApiKey))
            return settings;

        // Do not silently activate a previously disabled deployment with retained credentials.
        foreach (var key in new[] { "Mistake:Layout:Enabled", "Emenda:Extraction:Enabled" })
            if (configuration[key] is { } old && !bool.TrueString.Equals(old, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Remove obsolete {key} and clear both upstreams to keep extraction unavailable.");

        if (string.IsNullOrWhiteSpace(layout.BaseUrl))
            throw new InvalidOperationException("Mistake:Layout:BaseUrl is required for extraction.");
        if (string.IsNullOrWhiteSpace(layout.ApiKey))
            throw new InvalidOperationException("Mistake:Layout:ApiKey is required for extraction.");
        if (!Uri.TryCreate(layout.BaseUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            layout.BaseUrl.Any(char.IsWhiteSpace))
            throw new InvalidOperationException(
                "Mistake:Layout:BaseUrl must be an absolute HTTP(S) base URL without credentials, path, query or fragment.");
        var errors = layout.Validate();
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
        if (!settings.IsConfigured)
            throw new InvalidOperationException("Extraction requires valid Emenda:Extraction:TutorBaseUrl, TutorApiKey and OperationTimeoutSeconds.");
        return settings;
    }
}
