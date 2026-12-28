using System.Net;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Minio;
using Minio.DataModel.Args;

namespace Emenda.Common.Oss;

public enum OssBucket
{
    Uploads,      // uploads/
    Mistakes,     // mistakes/
    Questions,    // questions/
    Documents,    // documents/
    Emenda,       // emenda/
}

public interface IOssService
{
    Task<string> UploadAsync(byte[] data, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null);
    Task<Stream> DownloadAsync(string objectPath);
    // Streams an object without buffering it in memory, for callers that only forward its bytes.
    // Returns null when the object does not exist.
    async Task<Stream?> OpenReadAsync(string objectPath, CancellationToken ct = default) =>
        await DownloadAsync(objectPath).WaitAsync(ct);
    Task<bool> ObjectExistsAsync(string objectPath);
    // Used for lifecycle decisions. Storage errors must reach the caller for retry.
    Task<bool> ObjectExistsOrThrowAsync(string objectPath, CancellationToken ct) => ObjectExistsAsync(objectPath).WaitAsync(ct);
    Task<bool> DeleteAsync(string objectPath);
    Task<bool> DeleteAsync(string objectPath, CancellationToken ct) => DeleteAsync(objectPath).WaitAsync(ct);
    // Idempotent cleanup: missing objects are successful; storage failures remain failures.
    Task<bool> DeleteIfExistsAsync(string objectPath) => DeleteAsync(objectPath);
    Task<bool> DeleteDerivedAsync(string objectPath) => DeleteIfExistsAsync(objectPath);
    Task<bool> DeleteExtractionOriginalAsync(string objectPath) => Task.FromResult(false);
    Task<string> GetPresignedUrlAsync(string objectPath, int expirySeconds = 3600);
    Task<bool> CheckConnectivityAsync();
    // Extraction cleanup needs every historical version, including keys hidden by delete markers; failures propagate.
    Task<List<OssObjectInfo>> ListExtractionObjectsAsync(Guid jobId);
}

public class OssObjectInfo
{
    public string ObjectPath { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTimeOffset? LastModified { get; set; }
}

public interface IImageObjectStore : IOssService
{
    Task<bool> PurgeImageFamilyAsync(string path);
    Task<List<OssObjectInfo>> ListAnalysisObjectsAsync(Guid jobId);
    Task<List<OssObjectInfo>> ListMistakeImageAsync(string original);
}

public partial class S3OssService : IImageObjectStore, IStreamingObjectReader, IDisposable
{
    private readonly IMinioClient _internalClient;
    private readonly IMinioClient _presignClient;
    private AmazonS3Client? _metadataClient;
    private readonly SemaphoreSlim _metadataClientLock = new(1, 1);
    private readonly string _bucketName;
    private readonly PathPrefixValidator? _prefixValidator;
    private readonly Uri? _publicBaseUri;
    private readonly BucketExistenceCache _bucket;

    public S3OssService(OssOptions options, string[]? allowedPrefixes = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _bucketName = options.BucketName;
        _prefixValidator = allowedPrefixes != null ? new PathPrefixValidator(allowedPrefixes) : null;
        var endpoint = OssEndpoint.Parse(options.InternalEndpoint);
        _internalClient = BuildClient(endpoint.Authority, options.AccessKey, options.SecretKey, endpoint.Secure);

        _publicBaseUri = ParsePublicBaseUri(options.PublicBaseUrl);
        _presignClient = _publicBaseUri == null
            ? _internalClient
            : BuildClient(
                _publicBaseUri.Authority,
                options.AccessKey,
                options.SecretKey,
                string.Equals(_publicBaseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
        _bucket = new BucketExistenceCache(
            async ct => await _internalClient.BucketExistsAsync(new BucketExistsArgs().WithBucket(_bucketName), ct),
            async ct => await _internalClient.MakeBucketAsync(new MakeBucketArgs().WithBucket(_bucketName), ct));
    }

    public void Dispose()
    {
        _bucket.Dispose();
        _metadataClient?.Dispose();
        _metadataClientLock.Dispose();
        if (!ReferenceEquals(_presignClient, _internalClient)) _presignClient.Dispose();
        _internalClient.Dispose();
    }

    private static IMinioClient BuildClient(string endpoint, string accessKey, string secretKey, bool secure)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ArgumentException("The S3 endpoint is required.", nameof(endpoint));
        }

        return new MinioClient()
            .WithEndpoint(endpoint)
            .WithCredentials(accessKey, secretKey)
            .WithSSL(secure)
            .Build();
    }

    public async Task<string> UploadAsync(Stream stream, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null)
    {
        var objectPath = GenerateObjectPath(fileName, bucket, folder);
        _prefixValidator?.ValidateWritePath(objectPath);

        await EnsureBucketExistsAsync();

        var putObjectArgs = new PutObjectArgs()
            .WithBucket(_bucketName)
            .WithObject(objectPath)
            .WithStreamData(stream)
            .WithObjectSize(stream.Length)
            .WithContentType(contentType);

        try { await _internalClient.PutObjectAsync(putObjectArgs); }
        catch
        {
            // A vanished bucket is recreated on the next write instead of failing every future put.
            _bucket.Reset();
            throw;
        }

        return objectPath;
    }

    public async Task<string> UploadAsync(byte[] data, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null)
    {
        using var stream = new MemoryStream(data);
        return await UploadAsync(stream, fileName, contentType, bucket, folder);
    }

    public async Task<Stream> DownloadAsync(string objectPath)
    {
        var memoryStream = new MemoryStream();

        var getObjectArgs = new GetObjectArgs()
            .WithBucket(_bucketName)
            .WithObject(objectPath)
            .WithCallbackStream(async (stream, ct) =>
            {
                await stream.CopyToAsync(memoryStream, ct).ConfigureAwait(false);
                memoryStream.Position = 0;
            });

        await _internalClient.GetObjectAsync(getObjectArgs);

        return memoryStream;
    }

    public async Task<Stream?> OpenReadAsync(string objectPath, CancellationToken ct = default)
    {
        AmazonS3Client client;
        try { client = await MetadataClientAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (AmazonS3Exception error) { throw new IOException("S3 object download failed.", error); }
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = _bucketName, Key = objectPath }, ct);
            return new S3ResponseStream(response);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            if (string.Equals(error.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase)) return null;
            if (!string.IsNullOrEmpty(error.ErrorCode) &&
                !string.Equals(error.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase))
                throw new IOException("S3 object download failed.", error);
            // A generic 404 can also mean the bucket disappeared. Confirm the bucket still exists
            // before treating the key as genuinely missing.
            try
            {
                await client.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = _bucketName }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception probe) { throw new IOException("S3 object download failed.", probe); }
            return null;
        }
        catch (AmazonS3Exception error) { throw new IOException("S3 object download failed.", error); }
    }

    private sealed class S3ResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override int ReadByte() => _inner.ReadByte();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    public async Task<long?> GetObjectSizeAsync(string objectPath, CancellationToken ct)
    {
        try
        {
            var stat = await _internalClient.StatObjectAsync(new StatObjectArgs()
                .WithBucket(_bucketName).WithObject(objectPath), ct);
            return stat.Size;
        }
        catch (Exception) { return null; }
    }

    public async Task ReadAsync(string objectPath, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        var completed = false;
        var args = new GetObjectArgs().WithBucket(_bucketName).WithObject(objectPath)
            .WithCallbackStream(async (source, sdkToken) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sdkToken);
                await consume(source, linked.Token);
                completed = true;
            });
        await _internalClient.GetObjectAsync(args, ct);
        ct.ThrowIfCancellationRequested();
        if (!completed) throw new IOException("Object transfer did not complete.");
    }

    public async Task<bool> ObjectExistsAsync(string objectPath)
    {
        try
        {
            var statArgs = new StatObjectArgs()
                .WithBucket(_bucketName)
                .WithObject(objectPath);

            var stat = await _internalClient.StatObjectAsync(statArgs);
            return stat != null && stat.Size > 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ObjectExistsOrThrowAsync(string objectPath, CancellationToken ct)
    {
        var client = await MetadataClientAsync(ct);
        try
        {
            var metadata = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                { BucketName = _bucketName, Key = objectPath }, ct);
            return metadata.ContentLength > 0;
        }
        catch (AmazonS3Exception error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // A bodyless HEAD 404 can also mean the bucket disappeared. Only retire work for a missing key.
            await client.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = _bucketName }, ct);
            return false;
        }
    }

    public Task<bool> DeleteAsync(string objectPath) => DeleteAsync(objectPath, CancellationToken.None);

    public async Task<bool> DeleteAsync(string objectPath, CancellationToken ct)
    {
        try
        {
            _prefixValidator?.ValidateWritePath(objectPath);

            // Delete the parent before its display variants: a concurrent variant writer uploads a
            // variant and then re-checks the parent, so removing the parent first means either this
            // sweep sees the variant or the writer sees the missing parent. S3 gives no ordering
            // within one DeleteObjects request, so the parent is deleted on its own first.
            var client = await MetadataClientAsync(ct);
            await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucketName, Key = objectPath }, ct);
            if (ThumbnailHelper.IsThumbnailPath(objectPath)) return true;
            var variants = ThumbnailHelper.GetAllThumbnailPaths(objectPath);
            if (variants.Count == 0) return true;
            var response = await client.DeleteObjectsAsync(new DeleteObjectsRequest
            {
                BucketName = _bucketName,
                Objects = variants.Select(key => new KeyVersion { Key = key }).ToList(),
                Quiet = true
            }, ct);
            return response.DeleteErrors is not { Count: > 0 };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return false;
        }
    }

    public async Task<bool> DeleteDerivedAsync(string objectPath)
    {
        if (!objectPath.StartsWith("mistakes/extractions/", StringComparison.Ordinal)
            || !(objectPath.Contains("/versions/", StringComparison.Ordinal) || objectPath.Contains("/supplements/", StringComparison.Ordinal)
                || AnalysisPreview.IsObjectPath(objectPath)))
            return false;
        return await PurgeVersionsAsync(objectPath);
    }

    // Called on the private legacy-image bucket. Construct the key from the recorded ID only.
    public Task<bool> DeleteManagedLegacyImageAsync(Guid id, bool png) =>
        PurgeVersionsAsync($"mistakes/owned-legacy/{id:N}/original.{(png ? "png" : "jpg")}");

    public Task<bool> DeleteExtractionOriginalAsync(string objectPath)
    {
        var segments = objectPath.Split('/');
        if (segments.Length != 5 || segments[0] != "mistakes" || segments[1] != "extractions" ||
            segments[2].Length != 32 || !Guid.TryParseExact(segments[2], "N", out _) || segments[3] != "originals" ||
            segments[4].Length != 36 ||
            !(segments[4].EndsWith(".png", StringComparison.Ordinal) || segments[4].EndsWith(".jpg", StringComparison.Ordinal)) ||
            !Guid.TryParseExact(segments[4][..^4], "N", out _))
            return Task.FromResult(false);
        return PurgeVersionsAsync(objectPath);
    }

    public Task<bool> PurgeImageFamilyAsync(string path) => PurgeVersionsAsync(path);

    private async Task<bool> PurgeVersionsAsync(string objectPath)
    {
        try
        {
            _prefixValidator?.ValidateWritePath(objectPath);
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            var paths = AnalysisPreview.IsObjectPath(objectPath) || ThumbnailHelper.IsThumbnailPath(objectPath) ? [objectPath] : ThumbnailHelper.GetAllThumbnailPaths(objectPath).Prepend(objectPath);
            foreach (var path in paths)
            {
                var versions = new List<string?>();
                await foreach (var item in ListObjectVersionsAsync(path, timeout.Token))
                {
                    if (item.Key != path) continue;
                    if (versions.Count >= 10000) break; // Purge this batch before retrying the remaining versions.
                    versions.Add(item.VersionId);
                }
                foreach (var version in versions)
                {
                    var remove = new RemoveObjectArgs().WithBucket(_bucketName).WithObject(path);
                    if (version is not null) remove.WithVersionId(version);
                    await _internalClient.RemoveObjectAsync(remove, timeout.Token);
                }
                // Hiding bytes behind a delete marker is insufficient: every data version must be absent.
                await foreach (var item in ListObjectVersionsAsync(path, timeout.Token))
                    if (item.Key == path) return false;
            }
            return true;
        }
        catch { return false; }
    }

    public async Task<string> GetPresignedUrlAsync(string objectPath, int expirySeconds = 3600)
    {
        var presignedGetObjectArgs = new PresignedGetObjectArgs()
            .WithBucket(_bucketName)
            .WithObject(objectPath)
            .WithExpiry(expirySeconds);

        var url = await _presignClient.PresignedGetObjectAsync(presignedGetObjectArgs);

        if (_publicBaseUri != null && !string.IsNullOrEmpty(url))
        {
            url = PresignedUrlPathPrefixer.AddPrefix(url, _publicBaseUri);
        }

        return url;
    }

    public async Task<bool> CheckConnectivityAsync()
    {
        try
        {
            var beArgs = new BucketExistsArgs().WithBucket(_bucketName);
            return await _internalClient.BucketExistsAsync(beArgs);
        }
        catch
        {
            return false;
        }
    }

    public Task<List<OssObjectInfo>> ListExtractionObjectsAsync(Guid jobId) => ListPrefixAsync($"mistakes/extractions/{jobId:N}/");

    public Task<List<OssObjectInfo>> ListAnalysisObjectsAsync(Guid jobId) => ListPrefixAsync($"emenda/analysis-jobs/{jobId:N}/");

    public Task<List<OssObjectInfo>> ListMistakeImageAsync(string original)
    {
        if (!original.StartsWith("emenda/mistake-images/", StringComparison.Ordinal) ||
            !original.EndsWith("/original.png", StringComparison.Ordinal))
            throw new ArgumentException("Invalid mistake image address.", nameof(original));
        return ListPrefixAsync(original[..(original.LastIndexOf('/') + 1)]);
    }

    private async Task<List<OssObjectInfo>> ListPrefixAsync(string prefix)
    {
        var objects = new List<OssObjectInfo>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (var item in ListObjectVersionsAsync(prefix, timeout.Token))
        {
            if (!item.Key.StartsWith(prefix, StringComparison.Ordinal) || !keys.Add(item.Key)) continue;
            objects.Add(new OssObjectInfo
            {
                ObjectPath = item.Key,
                Size = item.Size ?? 0,
                LastModified = item.LastModified is { } modified ? new DateTimeOffset(modified) : null
            });
        }
        return objects;
    }

    private AmazonS3Client CreateMetadataClient(string region) =>
        new(new BasicAWSCredentials(_internalClient.Config.AccessKey, _internalClient.Config.SecretKey), new AmazonS3Config
        {
            ServiceURL = _internalClient.Config.Endpoint,
            AuthenticationRegion = region,
            ForcePathStyle = true
        });

    private async Task<AmazonS3Client> MetadataClientAsync(CancellationToken ct)
    {
        var client = Volatile.Read(ref _metadataClient);
        if (client is not null) return client;
        await _metadataClientLock.WaitAsync(ct);
        try
        {
            if (_metadataClient is not null) return _metadataClient;
            // Preserve Minio's bucket-location discovery, including its empty/EU location defaults.
            using var lookup = CreateMetadataClient("us-east-1");
            var location = await lookup.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = _bucketName }, ct);
            var region = location.Location?.Value;
            region = string.IsNullOrEmpty(region) ? "us-east-1" : region == "EU" ? "eu-west-1" : region;
            client = CreateMetadataClient(region);
            Volatile.Write(ref _metadataClient, client);
            return client;
        }
        finally { _metadataClientLock.Release(); }
    }

    private async IAsyncEnumerable<S3ObjectVersion> ListObjectVersionsAsync(string prefix,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Minio 7's iterator skips S3 version markers and delete markers, so use the maintained page API here.
        var client = await MetadataClientAsync(ct);
        var request = new ListVersionsRequest { BucketName = _bucketName, Prefix = prefix, MaxKeys = 1000 };
        HashSet<(string Key, string? Version)>? markers = null;
        while (true)
        {
            var page = await client.ListVersionsAsync(request, ct);
            if (page.Versions is not null)
                foreach (var version in page.Versions) yield return version;
            if (page.IsTruncated == false) yield break;
            if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextKeyMarker))
                throw new IOException("Incomplete S3 version listing.");
            var versionMarker = string.IsNullOrEmpty(page.NextVersionIdMarker) ? null : page.NextVersionIdMarker;
            markers ??= [];
            if (!markers.Add((page.NextKeyMarker, versionMarker)))
                throw new IOException("S3 version listing did not advance.");
            request.KeyMarker = page.NextKeyMarker;
            request.VersionIdMarker = versionMarker;
        }
    }

    private Task EnsureBucketExistsAsync() => _bucket.EnsureAsync();

    private static Uri? ParsePublicBaseUri(string? publicBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(publicBaseUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(publicBaseUrl.TrimEnd('/'), UriKind.Absolute, out var publicBaseUri) ||
            (publicBaseUri.Scheme != Uri.UriSchemeHttp && publicBaseUri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(publicBaseUri.Query) ||
            !string.IsNullOrEmpty(publicBaseUri.Fragment) ||
            !string.IsNullOrEmpty(publicBaseUri.UserInfo))
        {
            throw new ArgumentException(
                "Oss:PublicBaseUrl must be an absolute HTTP or HTTPS URL without query, fragment, or user information.",
                nameof(publicBaseUrl));
        }

        return publicBaseUri;
    }

    private static string BucketPrefix(OssBucket bucket) => bucket switch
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
        var prefix = BucketPrefix(bucket);

        if (!string.IsNullOrWhiteSpace(folder))
        {
            return $"{prefix}/{folder}/{fileName}";
        }

        var now = DateTime.UtcNow;
        return $"{prefix}/{now.Year}/{now.Month:D2}/{now.Day:D2}/{Guid.NewGuid():N}/{fileName}";
    }
}

public class OssOptions
{
    public string InternalEndpoint { get; set; } = "http://localhost:8333";
    public string AccessKey { get; set; } = "seaweedfs_admin";
    public string SecretKey { get; set; } = "seaweedfs_admin";
    public string BucketName { get; set; } = "ruoyu-study";
    public string? PublicBaseUrl { get; set; }
}
