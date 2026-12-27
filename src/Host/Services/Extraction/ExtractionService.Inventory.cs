using System.Globalization;
using Emenda.Common.Oss;
using Emenda.Database;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService
{
    /// <summary>The path segments of an original object: mistakes/extractions/{job}/originals/{name}.</summary>
    private const int OriginalPathSegments = 5;

    /// <summary>The path segments of a current crop: mistakes/extractions/{job}/versions/{request}/{name}.</summary>
    private const int VersionPathSegments = 6;

    /// <summary>The path segments of a supplement original: mistakes/extractions/{job}/supplements/{id}/originals/{name}.</summary>
    private const int SupplementPathSegments = 7;

    /// <summary>The path segments of a crop stored before v20: mistakes/extractions/{job}/versions/{request}/{question}/{name}.</summary>
    private const int LegacyVersionPathSegments = 7;

    /// <summary>The most path segments a job object address may carry.</summary>
    private const int MaxPathSegments = 8;

    /// <summary>The characters of the .png and .jpg file extensions.</summary>
    private const int ImageExtensionLength = 4;

    /// <summary>The characters of a storage identifier in its compact 32-character form.</summary>
    private const int StorageGuidLength = 32;

    /// <summary>The characters of a storage identifier followed by its file extension.</summary>
    private const int StorageNameLength = StorageGuidLength + ImageExtensionLength;

    /// <summary>The hexadecimal characters of one half of a crop digest.</summary>
    private const int DigestHalfLength = 64;

    /// <summary>The dash between the two halves of a crop digest.</summary>
    private const char DigestSeparator = '-';

    /// <summary>The characters of a complete crop digest: two halves joined by a dash.</summary>
    private const int DigestLength = DigestHalfLength * 2 + 1;

    /// <summary>The hexadecimal characters of the digest prefix a pre-v20 crop file name carries.</summary>
    private const int LegacyDigestPrefixLength = 16;
    // The caller holds SerializeJobAsync; active deletions register the listing in their metadata transaction.
    private async Task InventoryObjectsAsync(MistakeDbContext db, Guid jobId, CancellationToken ct) =>
        await RegisterJobObjectsAsync(db, jobId, await ListJobObjectPathsAsync(jobId, ct), ct);

    private async Task<string[]> ListJobObjectPathsAsync(Guid jobId, CancellationToken ct)
    {
        // A failed or partial listing must abort before metadata disappears or a receipt reports completion.
        var objects = await oss.ListExtractionObjectsAsync(jobId).WaitAsync(ct);
        return objects.Select(o => o.ObjectPath).Where(path => IsJobObjectPath(jobId, path) || AnalysisPreview.IsObjectPath(jobId, path))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    private static Task RegisterJobObjectsAsync(MistakeDbContext db, Guid jobId, string[] paths, CancellationToken ct)
    {
        if (paths.Length == 0) return Task.CompletedTask;
        // Do not reset pending fences or retry backoff for an object already being collected.
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_object(path,job_id,pending,legacy,attempts,next_attempt)
            SELECT path,{jobId},false,false,0,clock_timestamp() FROM unnest({paths}) path
            ON CONFLICT(path) DO NOTHING
            """, ct);
    }

    internal static bool IsJobObjectPath(Guid jobId, string path)
    {
        var key = path.AsSpan();
        Span<Range> segments = stackalloc Range[MaxPathSegments];
        var count = key.Split(segments, '/');
        if (count is not (OriginalPathSegments or VersionPathSegments or SupplementPathSegments) ||
            !key[segments[0]].SequenceEqual("mistakes") ||
            !key[segments[1]].SequenceEqual("extractions") || !IsStorageGuid(key[segments[2]]) ||
            !Guid.TryParseExact(key[segments[2]], "N", out var owner) || owner != jobId)
            return false;
        if (count == OriginalPathSegments && key[segments[3]].SequenceEqual("originals"))
            return IsSourceObjectName(key[segments[4]]);
        if (count == SupplementPathSegments && key[segments[3]].SequenceEqual("supplements"))
            return IsStorageGuid(key[segments[4]]) && key[segments[5]].SequenceEqual("originals") &&
                IsSourceObjectName(key[segments[6]]);
        if (!key[segments[3]].SequenceEqual("versions") || !IsStorageGuid(key[segments[4]]))
            return false;
        var file = key[segments[count - 1]];
        if (!file.EndsWith(".png", StringComparison.Ordinal)) return false;
        var stem = file[..^ImageExtensionLength];
        if (count == VersionPathSegments)
            return stem.Length == DigestLength && stem[DigestHalfLength] == DigestSeparator &&
                IsStorageHex(stem[..DigestHalfLength]) && IsStorageHex(stem[(DigestHalfLength + 1)..]);
        // Before v20 crops were versions/{request:N}/{question:N}/{index}-{sha256[..16]}.png.
        if (count != LegacyVersionPathSegments || !IsStorageGuid(key[segments[5]])) return false;
        var separator = stem.IndexOf(DigestSeparator);
        return separator > 0 && stem.Length - separator - 1 == LegacyDigestPrefixLength &&
            int.TryParse(stem[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
            IsStorageHex(stem[(separator + 1)..]);
    }

    private static bool IsSourceObjectName(ReadOnlySpan<char> name) =>
        name.Length == StorageNameLength && (name.EndsWith(".png", StringComparison.Ordinal) || name.EndsWith(".jpg", StringComparison.Ordinal)) &&
        IsStorageGuid(name[..^ImageExtensionLength]);

    private static bool IsStorageGuid(ReadOnlySpan<char> value) =>
        value.Length == StorageGuidLength && IsStorageHex(value);

    private static bool IsStorageHex(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }
}
