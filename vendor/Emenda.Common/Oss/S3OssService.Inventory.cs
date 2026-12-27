using Amazon.S3;
using Amazon.S3.Model;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Emenda.Common.Oss;

public sealed record ExtractionFile(string Key, string ETag, long Length, DateTimeOffset Modified);
public sealed record RecoveryImage(byte[] Bytes, string ContentType);

// Physical keys only. Logical handles can be redirected by a migration, and a normal family
// delete can remove more objects than the versions actually observed by the inventory.
public interface IExtractionInventory
{
    string Scope { get; }
    Task<List<ExtractionFile>> ListAsync(CancellationToken ct);
    Task<RecoveryImage> ReadAsync(ExtractionFile file, CancellationToken ct);
    Task DeleteExactAsync(ExtractionFile file, CancellationToken ct);
}

public partial class S3OssService : IExtractionInventory
{
    private static readonly string[] InventoryPrefixes = ["mistakes/extractions/", "emenda/analysis-jobs/"];
    private const int MaxInventoryKeys = 100_000;
    private const int PageSize = 500;

    string IExtractionInventory.Scope => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{_internalClient.Config.Endpoint}/{_bucketName}")));

    async Task<List<ExtractionFile>> IExtractionInventory.ListAsync(CancellationToken ct)
    {
        var client = await MetadataClientAsync(ct);
        var files = new List<ExtractionFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prefix in InventoryPrefixes)
        {
            _prefixValidator?.ValidateWritePath(prefix);
            string? token = null;
            var tokens = new HashSet<string>();
            do
            {
                var page = await client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = _bucketName, Prefix = prefix, MaxKeys = PageSize, ContinuationToken = token
                }, ct);
                foreach (var item in page.S3Objects ?? [])
                {
                    if (!item.Key.StartsWith(prefix, StringComparison.Ordinal) || !seen.Add(item.Key) ||
                        seen.Count > MaxInventoryKeys || item.LastModified is not { } modified ||
                        item.Size is not { } size || string.IsNullOrWhiteSpace(item.ETag))
                        throw new InvalidDataException("Incomplete extraction inventory.");
                    files.Add(new(item.Key, item.ETag, size, new DateTimeOffset(modified).ToUniversalTime()));
                }
                if (page.IsTruncated == false) break;
                token = page.NextContinuationToken;
                if (string.IsNullOrWhiteSpace(token) || !tokens.Add(token))
                    throw new InvalidDataException("Invalid inventory cursor.");
            } while (true);
        }
        return files;
    }

    private void RequireExtractionFile(ExtractionFile file)
    {
        _prefixValidator?.ValidateWritePath(file.Key);
        if (!InventoryPrefixes.Any(p => file.Key.StartsWith(p, StringComparison.Ordinal)) ||
            file.Key.Contains("..", StringComparison.Ordinal) || file.Key.Contains('\\') ||
            file.ETag.Length < 3 || file.ETag[0] != '"' || file.ETag[^1] != '"' ||
            file.ETag[1..^1].Any(c => !char.IsAsciiHexDigit(c) && c != '-'))
            throw new InvalidDataException("Invalid conditional image request.");
    }

    async Task<RecoveryImage> IExtractionInventory.ReadAsync(ExtractionFile file, CancellationToken ct)
    {
        RequireExtractionFile(file);
        var client = await MetadataClientAsync(ct);
        using var item = await client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _bucketName, Key = file.Key, EtagToMatch = file.ETag
        }, ct);
        if (item.ETag != file.ETag || item.ContentLength != file.Length ||
            item.LastModified is not { } modified || new DateTimeOffset(modified) != file.Modified ||
            string.IsNullOrWhiteSpace(item.Headers.ContentType))
            throw new InvalidDataException("Image changed during recovery read.");
        var bytes = await ImageBytes.ReadAsync(item.ResponseStream, checked((int)file.Length), ct);
        if (bytes?.LongLength != file.Length) throw new InvalidDataException("Incomplete recovery read.");
        return new(bytes, item.Headers.ContentType);
    }

    async Task IExtractionInventory.DeleteExactAsync(ExtractionFile file, CancellationToken ct)
    {
        RequireExtractionFile(file);
        var client = await MetadataClientAsync(ct);
        var result = await client.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = _bucketName, Key = file.Key, IfMatch = file.ETag
        }, ct);
        if (result.HttpStatusCode != HttpStatusCode.NoContent)
            throw new IOException("Unconfirmed conditional image deletion.");
        try
        {
            await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                { BucketName = _bucketName, Key = file.Key }, ct);
            throw new IOException("Image still present after conditional deletion.");
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
    }
}
