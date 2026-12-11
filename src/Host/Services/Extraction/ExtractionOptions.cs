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

    public bool AutoOrientPages { get; set; } = true;
    public bool CleanupLegacyObjects { get; set; }
    public const string SectionName = "Emenda:Extraction";
    public bool Enabled { get; set; }
    public string TutorBaseUrl { get; set; } = "";
    public string TutorApiKey { get; set; } = "";
    public int OperationTimeoutSeconds { get; set; } = DefaultOperationTimeoutSeconds;

    public bool IsConfigured => Enabled && OperationTimeoutSeconds is >= MinOperationTimeoutSeconds and <= MaxOperationTimeoutSeconds
        && TutorApiKey.Length is >= MinTutorApiKeyLength and <= MaxTutorApiKeyLength && !TutorApiKey.Any(char.IsControl)
        && Uri.TryCreate(TutorBaseUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment) && uri.AbsolutePath == "/";
}
