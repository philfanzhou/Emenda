using Microsoft.Extensions.Logging;

namespace Emenda.Common.Oss;

/// <summary>
/// 缩略图路径推导 + 生成 + 删除的共享逻辑。
/// 路径规则：与原图同目录，文件名格式为 {stem}_{size}.jpg
/// 此规则一旦上线不可变更，否则会产生孤儿文件。
/// </summary>
public static class ThumbnailHelper
{
    private const int MaxParentBytes = 64 * 1024 * 1024;

    /// <summary>支持的缩略图尺寸及最大像素（唯一定义见 <see cref="ImageVariants.Sizes"/>）</summary>
    public static readonly IReadOnlyDictionary<string, int> SizeMap =
        ImageVariants.Sizes.ToDictionary(s => s.Size, s => s.MaxPixel);

    /// <summary>
    /// 推导缩略图路径。规则：同目录 + _{size} 后缀 + .jpg 扩展名
    /// 示例：uploads/2025/06/14/abc/image.jpg + small → uploads/2025/06/14/abc/image_small.jpg
    /// </summary>
    public static string GetThumbnailPath(string objectPath, string size)
    {
        var dir = Path.GetDirectoryName(objectPath)?.Replace("\\", "/") ?? "";
        var stem = Path.GetFileNameWithoutExtension(objectPath);
        var fileName = $"{stem}_{size}.jpg";
        return string.IsNullOrEmpty(dir) ? fileName : $"{dir}/{fileName}";
    }

    /// <summary>
    /// 返回原图对应的所有尺寸缩略图路径
    /// </summary>
    public static List<string> GetAllThumbnailPaths(string objectPath)
    {
        return SizeMap.Keys.Select(size => GetThumbnailPath(objectPath, size)).ToList();
    }

    /// <summary>
    /// 判断路径是否是缩略图路径（匹配 _{size}.jpg 模式）
    /// </summary>
    public static bool IsThumbnailPath(string objectPath)
    {
        if (!objectPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            return false;

        var fileName = Path.GetFileNameWithoutExtension(objectPath);
        foreach (var size in SizeMap.Keys)
        {
            if (fileName.EndsWith($"_{size}", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 检查缓存→生成（一次解码生成全部尺寸）→返回预签名 URL。size 必须是 <see cref="ImageVariants.Sizes"/> 之一。
    /// One render runs per parent; concurrent misses share it and cache hits never wait on it.
    /// </summary>
    public static async Task<(string url, int expirySeconds)> GetOrGenerateThumbnailAsync(
        string objectPath,
        string size,
        IOssService ossService,
        int expirySeconds = 3600,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (ImageVariants.Normalize(size) is not { } normalized || normalized == ImageVariants.Full)
            throw new ArgumentException("Unsupported thumbnail size.", nameof(size));
        ct.ThrowIfCancellationRequested();
        var resolver = ossService as IOssPathResolver;
        string parentKey;
        if (resolver is not null) parentKey = await resolver.ResolveReadKeyAsync(objectPath, ct);
        else if (ossService is IImageVariantParent locations) parentKey = await locations.GetVariantParentAsync(objectPath, ct);
        else parentKey = objectPath;
        var thumbnailPath = GetThumbnailPath(parentKey, normalized);

        // 检查缓存
        if (await VariantExistsAsync(ossService, resolver, thumbnailPath, ct))
            return (await SignAsync(ossService, resolver, thumbnailPath, expirySeconds), expirySeconds);

        // 生成缩略图：同一父图的并发缺失只执行一次。
        await SingleFlight.RunAsync(ossService, "thumbnail:" + parentKey, async () =>
        {
            logger?.LogDebug("Generating missing {Size} image variant", normalized);
            await using var originalStream = await ossService.OpenReadAsync(objectPath, CancellationToken.None)
                ?? throw new FileNotFoundException("Original image was removed while generating its thumbnail.", objectPath);
            var original = await ImageBytes.ReadAsync(originalStream, MaxParentBytes, CancellationToken.None)
                ?? throw new InvalidDataException("Thumbnail parent exceeds its size budget.");
            var (stored, _) = await ImageVariants.StoreAsync(ossService, objectPath, original, CancellationToken.None);
            if (!stored) throw new FileNotFoundException("Original image was removed while generating its thumbnail.");
            return true;
        }, ct);
        return (await SignAsync(ossService, resolver, thumbnailPath, expirySeconds), expirySeconds);
    }

    private static async Task<bool> VariantExistsAsync(IOssService ossService, IOssPathResolver? resolver, string path, CancellationToken ct) =>
        resolver is not null ? await resolver.ObjectExistsResolvedAsync(path, ct) : await ossService.ObjectExistsAsync(path).WaitAsync(ct);

    private static async Task<string> SignAsync(IOssService ossService, IOssPathResolver? resolver, string path, int expirySeconds) =>
        resolver is not null ? await resolver.GetPresignedUrlResolvedAsync(path, expirySeconds) : await ossService.GetPresignedUrlAsync(path, expirySeconds);
}
