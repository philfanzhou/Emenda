namespace Emenda.Common.Oss;

/// <summary>File-system IOssService for tests (moved from the removed Local runtime mode).</summary>
public class LocalFileOssService : IImageObjectStore, IStreamingObjectReader
{
    private readonly string _rootPath;

    public LocalFileOssService(string rootPath)
    {
        _rootPath = Path.GetFullPath(rootPath);
        Directory.CreateDirectory(_rootPath);
        foreach (OssBucket bucket in Enum.GetValues(typeof(OssBucket)))
        {
            var prefix = BucketToPrefix(bucket);
            Directory.CreateDirectory(Path.Combine(_rootPath, prefix));
        }
    }

    public Task<string> UploadAsync(Stream stream, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null)
    {
        var objectPath = GenerateObjectPath(fileName, bucket, folder);
        var fullPath = GetFullPath(objectPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write);
        stream.CopyTo(fs);
        return Task.FromResult(objectPath);
    }

    public async Task<string> UploadAsync(byte[] data, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null)
    {
        using var stream = new MemoryStream(data);
        return await UploadAsync(stream, fileName, contentType, bucket, folder);
    }

    public Task<Stream> DownloadAsync(string objectPath)
    {
        var fullPath = GetFullPath(objectPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Object not found: {objectPath}", fullPath);
        var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        return Task.FromResult<Stream>(stream);
    }

    public Task<Stream?> OpenReadAsync(string objectPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = GetFullPath(objectPath);
        if (!File.Exists(fullPath)) return Task.FromResult<Stream?>(null);
        return Task.FromResult<Stream?>(new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous));
    }

    public Task<long?> GetObjectSizeAsync(string objectPath, CancellationToken ct)
    {
        var file = new FileInfo(GetFullPath(objectPath));
        return Task.FromResult(file.Exists ? file.Length : (long?)null);
    }

    public async Task ReadAsync(string objectPath, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        await using var source = new FileStream(GetFullPath(objectPath), FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        await consume(source, ct);
    }

    /// <summary>Test arrangement only; <see cref="IOssService"/> has no copy operation.</summary>
    public async Task CopyObjectAsync(string sourcePath, string destPath)
    {
        var sourceFullPath = GetFullPath(sourcePath);
        var destFullPath = GetFullPath(destPath);
        if (!File.Exists(sourceFullPath))
            throw new FileNotFoundException($"Source object not found: {sourcePath}", sourceFullPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destFullPath)!);
        using var sourceStream = new FileStream(sourceFullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        using var destStream = new FileStream(destFullPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await sourceStream.CopyToAsync(destStream);
    }

    public Task<bool> ObjectExistsAsync(string objectPath)
    {
        var fullPath = GetFullPath(objectPath);
        return Task.FromResult(File.Exists(fullPath));
    }

    public Task<bool> DeleteAsync(string objectPath) => DeleteAsync(objectPath, CancellationToken.None);

    public Task<bool> DeleteAsync(string objectPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = GetFullPath(objectPath);
        if (!File.Exists(fullPath))
            return Task.FromResult(false);
        File.Delete(fullPath);
        return Task.FromResult(true);
    }

    public Task<bool> DeleteIfExistsAsync(string objectPath)
    {
        try { File.Delete(GetFullPath(objectPath)); }
        catch (DirectoryNotFoundException) { }
        return Task.FromResult(true);
    }

    // Like S3: the object goes first, then every derived display variant.
    public async Task<bool> DeleteDerivedAsync(string objectPath)
    {
        foreach (var path in ThumbnailHelper.GetAllThumbnailPaths(objectPath).Prepend(objectPath))
            await DeleteIfExistsAsync(path);
        return true;
    }

    public async Task<bool> DeleteExtractionOriginalAsync(string objectPath)
    {
        foreach (var path in ThumbnailHelper.GetAllThumbnailPaths(objectPath).Prepend(objectPath))
            await DeleteIfExistsAsync(path);
        return true;
    }

    public Task<string> GetPresignedUrlAsync(string objectPath, int expirySeconds = 3600)
    {
        var fullPath = GetFullPath(objectPath);
        return Task.FromResult(fullPath);
    }

    public Task<bool> CheckConnectivityAsync()
    {
        return Task.FromResult(Directory.Exists(_rootPath));
    }

    private Task<List<OssObjectInfo>> ListObjectsAsync(string? prefix = null)
    {
        var searchDir = _rootPath;

        if (!string.IsNullOrEmpty(prefix))
        {
            var currentDir = _rootPath;
            foreach (var part in prefix.Split('/'))
            {
                var nextDir = Path.Combine(currentDir, part);
                if (Directory.Exists(nextDir))
                    currentDir = nextDir;
                else
                    return Task.FromResult(new List<OssObjectInfo>());
            }
            searchDir = currentDir;
        }

        var objects = new List<OssObjectInfo>();
        if (!Directory.Exists(searchDir))
            return Task.FromResult(objects);

        foreach (var file in Directory.EnumerateFiles(searchDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(_rootPath, file).Replace('\\', '/');
            if (!string.IsNullOrEmpty(prefix) && !relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var fi = new FileInfo(file);
            objects.Add(new OssObjectInfo
            {
                ObjectPath = relativePath,
                Size = fi.Length,
                LastModified = fi.LastWriteTimeUtc
            });
        }

        return Task.FromResult(objects);
    }

    public Task<List<OssObjectInfo>> ListExtractionObjectsAsync(Guid jobId) =>
        ListObjectsAsync($"mistakes/extractions/{jobId:N}/");

    public Task<List<OssObjectInfo>> ListAnalysisObjectsAsync(Guid id) => ListObjectsAsync($"emenda/analysis-jobs/{id:N}/");
    public Task<List<OssObjectInfo>> ListMistakeImageAsync(string original) => ListObjectsAsync(original[..(original.LastIndexOf('/') + 1)]);
    public Task<bool> PurgeImageFamilyAsync(string path) => DeleteDerivedAsync(path);

    private string GetFullPath(string objectPath)
    {
        var normalized = objectPath.Replace('\\', '/').TrimStart('/');
        return Path.GetFullPath(Path.Combine(_rootPath, normalized));
    }

    private static string BucketToPrefix(OssBucket bucket) => bucket switch
    {
        OssBucket.Uploads => "uploads",
        OssBucket.Mistakes => "mistakes",
        OssBucket.Questions => "questions",
        OssBucket.Documents => "documents",
        OssBucket.Emenda => "emenda",
        _ => "others"
    };

    private static string GenerateObjectPath(string fileName, OssBucket bucket, string? folder = null)
    {
        var prefix = BucketToPrefix(bucket);
        if (!string.IsNullOrWhiteSpace(folder))
            return $"{prefix}/{folder}/{fileName}";
        var now = DateTime.UtcNow;
        return $"{prefix}/{now.Year}/{now.Month:D2}/{now.Day:D2}/{Guid.NewGuid():N}/{fileName}";
    }
}
