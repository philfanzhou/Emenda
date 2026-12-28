namespace Emenda.Common.Oss;

/// <summary>
/// Optional support for stores that translate stable logical handles into physical object keys.
/// Variant readers resolve a parent once per request and then address variants by physical key.
/// </summary>
public interface IOssPathResolver
{
    /// <summary>Resolves a handle to the physical key used by reads.</summary>
    Task<string> ResolveReadKeyAsync(string handle, CancellationToken ct = default);

    /// <summary>Resolves a handle to the physical key used by writes.</summary>
    Task<string> ResolveWriteKeyAsync(string handle, CancellationToken ct = default);

    /// <summary>Opens a physical key without resolving its handle again; null when it is missing.</summary>
    Task<Stream?> OpenReadResolvedAsync(string key, CancellationToken ct = default);

    /// <summary>Checks a physical key without resolving its handle again.</summary>
    Task<bool> ObjectExistsResolvedAsync(string key, CancellationToken ct = default);

    /// <summary>Signs a physical key without resolving its handle again.</summary>
    Task<string> GetPresignedUrlResolvedAsync(string key, int expirySeconds = 3600);

    /// <summary>Uploads bytes directly under a resolved physical key.</summary>
    Task<string> UploadResolvedAsync(byte[] data, string key, string contentType, CancellationToken ct = default);
}
