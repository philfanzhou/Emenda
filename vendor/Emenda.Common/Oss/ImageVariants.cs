using ImageMagick;

namespace Emenda.Common.Oss;

// Some stores maintain stable historical handles independently of physical parent keys.
public interface IImageVariantParent
{
    Task<string> GetVariantParentAsync(string handle, CancellationToken ct);
}

/// <summary>
/// The single definition of display variants for every stored mistake image: legacy uploads and
/// extraction originals/supplements/crops all use the same sizes, rendering and object names.
/// </summary>
/// <remarks>
/// A variant is a cache, never the source of truth. It lives next to its parent as
/// <c>{dir}/{stem}_{size}.jpg</c> (<see cref="ThumbnailHelper.GetThumbnailPath"/>), so every delete
/// that removes a parent also derives and removes its variants. Writers upload a variant and then
/// re-check that the parent still exists; deleters remove the parent before its variants. Either the
/// deleter's sweep sees the variant or the writer's re-check sees the missing parent, so a variant
/// cannot outlive its parent.
/// </remarks>
public static class ImageVariants
{
    // Bounds simultaneous decodes.
    private static readonly SemaphoreSlim Decoders = new(Math.Clamp(Environment.ProcessorCount, 1, 4));
    // Bounds complete render flights (parent read, decode, encode and cache store) across distinct
    // parents. Separate from Decoders so a flight waiting on storage never holds a decode slot.
    private static readonly int FlightSlots = Math.Clamp(Environment.ProcessorCount, 1, 4);
    private static readonly SemaphoreSlim Flights = new(FlightSlots);

    internal static int MaxConcurrentFlights => FlightSlots;

    private static async Task<T> RunFlightAsync<T>(Func<Task<T>> action)
    {
        await Flights.WaitAsync();
        try { return await action(); }
        finally { Flights.Release(); }
    }

    public const string Full = "full";
    public const string Thumbnail = "thumbnail";
    public const string Small = "small";
    public const string Medium = "medium";
    public const string ContentType = "image/jpeg";
    public const int MaxVariantBytes = 4 * 1024 * 1024;

    /// <summary>Variant sizes by long edge, largest first so one decode renders all of them.</summary>
    public static readonly IReadOnlyList<(string Size, int MaxPixel)> Sizes =
        [(Medium, 800), (Small, 400), (Thumbnail, 200)];

    /// <summary>
    /// Normalizes a requested size: empty, <c>full</c> and the portal alias <c>large</c> mean the
    /// original bytes; a known variant name is returned in lower case; anything else is invalid (null).
    /// Unknown names are rejected rather than mapped so they can never create unmanaged objects.
    /// </summary>
    public static string? Normalize(string? size)
    {
        if (string.IsNullOrWhiteSpace(size)) return Full;
        var value = size.Trim().ToLowerInvariant();
        if (value is Full or "large" or "original") return Full;
        return Sizes.Any(s => s.Size == value) ? value : null;
    }

    public static string PathFor(string parentPath, string size) => ThumbnailHelper.GetThumbnailPath(parentPath, size);

    /// <summary>Bounds simultaneous decodes, including background work and private images.</summary>
    public static async Task<Dictionary<string, byte[]>> RenderAsync(byte[] parent, CancellationToken ct)
    {
        await Decoders.WaitAsync(ct);
        try { return Render(parent); }
        finally { Decoders.Release(); }
    }

    /// <summary>Renders every variant upright, on white, without metadata and never enlarged.</summary>
    public static Dictionary<string, byte[]> Render(byte[] parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ImageDecoderPolicy.EnsureInitialized();
        using var image = new MagickImage(parent, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        image.AutoOrient();
        image.BackgroundColor = MagickColors.White;
        image.Alpha(AlphaAction.Remove);
        image.Strip();
        image.FilterType = FilterType.Catrom;
        var rendered = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (size, maxPixel) in Sizes)
        {
            if (image.Width > maxPixel || image.Height > maxPixel) image.Resize((uint)maxPixel, (uint)maxPixel);
            image.Quality = 82;
            var bytes = image.ToByteArray(MagickFormat.Jpeg);
            if (bytes.Length > MaxVariantBytes) throw new InvalidDataException("Image variant exceeds its size budget.");
            rendered[size] = bytes;
        }
        return rendered;
    }

    private static async Task<string> ResolveReadKeyAsync(IOssService oss, string parentPath, CancellationToken ct)
    {
        if (oss is IOssPathResolver resolver) return await resolver.ResolveReadKeyAsync(parentPath, ct);
        if (oss is IImageVariantParent locations) return await locations.GetVariantParentAsync(parentPath, ct);
        return parentPath;
    }

    /// <summary>Reads a stored variant; a missing, oversized or non-JPEG object is treated as absent.</summary>
    public static async Task<byte[]?> TryReadAsync(IOssService oss, string parentPath, string size, CancellationToken ct = default)
    {
        var parentKey = await ResolveReadKeyAsync(oss, parentPath, ct);
        return await TryReadKeyAsync(oss, parentKey, size, ct);
    }

    private static async Task<byte[]?> TryReadKeyAsync(IOssService oss, string parentKey, string size, CancellationToken ct)
    {
        var path = PathFor(parentKey, size);
        Stream? stream;
        try
        {
            // One read answers both questions: OpenReadAsync returns null for a missing object,
            // so there is no separate existence request before it.
            stream = oss is IOssPathResolver resolver
                ? await resolver.OpenReadResolvedAsync(path, ct)
                : await oss.OpenReadAsync(path, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
        if (stream is null) return null;
        await using (stream)
        {
            try
            {
                var bytes = await ImageBytes.ReadAsync(stream, MaxVariantBytes, ct);
                return bytes is { Length: > 3 } && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF ? bytes : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }
        }
    }

    /// <summary>True when every variant of the parent is already stored.</summary>
    public static async Task<bool> AllExistAsync(IOssService oss, string parentPath, CancellationToken ct = default)
    {
        var parentKey = await ResolveReadKeyAsync(oss, parentPath, ct);
        foreach (var (size, _) in Sizes)
        {
            var path = PathFor(parentKey, size);
            var exists = oss is IOssPathResolver resolver
                ? await resolver.ObjectExistsResolvedAsync(path, ct)
                : await oss.ObjectExistsOrThrowAsync(path, ct);
            if (!exists) return false;
        }
        return true;
    }

    /// <summary>
    /// Renders and stores all variants of a parent whose bytes the caller has already verified.
    /// Returns false (and removes what it wrote) when the parent disappeared meanwhile.
    /// </summary>
    public static async Task<(bool Stored, Dictionary<string, byte[]> Variants)> StoreAsync(
        IOssService oss, string parentPath, byte[] parentBytes, CancellationToken ct = default)
    {
        if (oss is IImageVariantParent locations) parentPath = await locations.GetVariantParentAsync(parentPath, ct);
        var variants = await RenderAsync(parentBytes, ct);
        return (await StoreRenderedAsync(oss, parentPath, variants, ct), variants);
    }

    private static async Task<bool> StoreRenderedAsync(IOssService oss, string parentPath,
        Dictionary<string, byte[]> variants, CancellationToken ct, string? resolvedParentKey = null)
    {
        var emenda = parentPath.StartsWith("emenda/", StringComparison.Ordinal);
        if ((!emenda && !parentPath.StartsWith("mistakes/", StringComparison.Ordinal)) || ThumbnailHelper.IsThumbnailPath(parentPath))
            throw new ArgumentException("Only stored mistake originals have variants.", nameof(parentPath));
        if (oss is IOssPathResolver resolver)
        {
            var writeParent = await resolver.ResolveWriteKeyAsync(parentPath, ct);
            foreach (var (size, bytes) in variants)
            {
                ct.ThrowIfCancellationRequested();
                var key = PathFor(writeParent, size);
                var actual = await resolver.UploadResolvedAsync(bytes, key, ContentType, ct);
                if (actual != key) throw new InvalidOperationException("Image variant was stored under an unexpected path.");
            }
        }
        else
        {
            foreach (var (size, bytes) in variants)
            {
                ct.ThrowIfCancellationRequested();
                var path = PathFor(parentPath, size);
                var split = path.LastIndexOf('/');
                var actual = await oss.UploadAsync(bytes, path[(split + 1)..], ContentType, emenda ? OssBucket.Emenda : OssBucket.Mistakes,
                    path[(path.IndexOf('/') + 1)..split]);
                if (actual != path) throw new InvalidOperationException("Image variant was stored under an unexpected path.");
            }
        }
        // Re-check after the writes: a concurrent delete removes the parent before its variants.
        var stored = resolvedParentKey != null && oss is IOssPathResolver resolved
            ? await resolved.ObjectExistsResolvedAsync(resolvedParentKey, ct)
            : await oss.ObjectExistsOrThrowAsync(parentPath, ct);
        if (stored) return true;
        await DiscardAsync(oss, parentPath, ct);
        return false;
    }

    /// <summary>
    /// Returns the requested variant, rendering and storing all variants from the verified parent
    /// when the cache is missing. Storage failures do not fail the read: the rendered bytes are returned.
    /// </summary>
    public static async Task<byte[]> ReadOrCreateAsync(IOssService oss, string parentPath, string size,
        Func<CancellationToken, Task<byte[]>> verifiedParent, CancellationToken ct = default)
    {
        if (Normalize(size) is not { } normalized || normalized == Full)
            throw new ArgumentException("A variant size is required.", nameof(size));
        var readKey = await ResolveReadKeyAsync(oss, parentPath, ct);
        if (await TryReadKeyAsync(oss, readKey, normalized, ct) is { } cached) return cached;
        var variants = await SingleFlight.RunAsync(oss, "variant:" + readKey, () => RunFlightAsync(async () =>
        {
            var parentBytes = await verifiedParent(CancellationToken.None);
            var rendered = await RenderAsync(parentBytes, CancellationToken.None);
            try { await StoreRenderedAsync(oss, parentPath, rendered, CancellationToken.None, readKey); }
            catch (Exception) { /* The cache stays empty. A later read or the backlog retries. */ }
            return rendered;
        }), ct);
        return variants[normalized];
    }

    /// <summary>
    /// Renders every variant once per parent without storing them, for parents that have no
    /// writable variant address (shared student originals).
    /// </summary>
    public static Task<Dictionary<string, byte[]>> RenderOnceAsync(IOssService oss, string parentPath,
        Func<CancellationToken, Task<byte[]>> verifiedParent, CancellationToken ct = default) =>
        SingleFlight.RunAsync(oss, "render:" + parentPath, () => RunFlightAsync(async () =>
            await RenderAsync(await verifiedParent(CancellationToken.None), CancellationToken.None)), ct);

    /// <summary>Removes every variant of a parent (all content versions for extraction objects).</summary>
    public static async Task DiscardAsync(IOssService oss, string parentPath, CancellationToken ct = default)
    {
        foreach (var (size, _) in Sizes)
        {
            var path = PathFor(parentPath, size);
            try
            {
                // Derived extraction objects purge every content version; other variants are plain objects.
                if (parentPath.StartsWith("mistakes/extractions/", StringComparison.Ordinal)
                    && (parentPath.Contains("/versions/", StringComparison.Ordinal) || parentPath.Contains("/supplements/", StringComparison.Ordinal)))
                    await oss.DeleteDerivedAsync(path);
                else await oss.DeleteAsync(path, ct);
            }
            catch (Exception) { /* A later parent delete still derives and removes the variant. */ }
        }
    }
}
