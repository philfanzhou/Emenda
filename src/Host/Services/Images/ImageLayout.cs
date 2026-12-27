using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Services.Extraction;
using Microsoft.EntityFrameworkCore;

namespace Emenda.Host.Services.Images;

internal static class ImageLayout
{
    internal const string Root = "emenda/";
    internal const string Worksheets = "mistakes/worksheets/";
    internal const string Jobs = "mistakes/extractions/";
    internal const string Pending = Root + "pending-pages/";

    internal static string ExamPage(string student, Guid exam, Guid page, string type) =>
        $"{Root}exam-papers/{Payload.Identity(student):N}/{exam.ToString("N")[..2]}/{exam:N}/{page:N}.{(type == "image/png" ? "png" : "jpg")}";

    // V38 job manifests retain their original handles. Accept only a generated exam page address.
    internal static string FlatExamPage(string path)
    {
        if (!path.StartsWith("emenda/exam-papers/", StringComparison.Ordinal)) return path;
        if (path.Split('/') is not ["emenda", "exam-papers", var student, var shard, var exam, "pages", var file] ||
            !Guid.TryParseExact(student, "N", out _) || !Guid.TryParseExact(exam, "N", out _) ||
            shard != exam[..2] || Path.GetExtension(file) is not (".jpg" or ".png") ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) return path;
        return path.Replace("/pages/", "/", StringComparison.Ordinal);
    }

    internal static string Mistake(string student, string handle) =>
        $"{Root}mistake-images/{Payload.Identity(student):N}/{Payload.Identity(handle):N}/original.png";

    internal static string DefaultKey(string handle)
    {
        if (handle.StartsWith(Worksheets, StringComparison.Ordinal)) return Pending + handle[Worksheets.Length..];
        if (!handle.StartsWith(Jobs, StringComparison.Ordinal)) return handle;
        var suffix = handle[Jobs.Length..];
        // An inventory can discover a retired crop without any surviving metadata. Only its old address is known.
        if (suffix.Contains("/versions/", StringComparison.Ordinal)) return handle;
        if (suffix.Contains("/supplements/", StringComparison.Ordinal))
            suffix = suffix.Replace("/originals/", "/", StringComparison.Ordinal);
        return Root + "analysis-jobs/" + suffix;
    }

    internal static async Task RegisterCropAsync(MistakeDbContext db, Guid job, string handle, CancellationToken ct)
    {
        var student = await db.ExtractionJobs.Where(j => j.Id == job).Select(j => j.StudentId).SingleAsync(ct);
        await RegisterCropForStudentAsync(db, student, handle, ct);
    }

    internal static async Task RegisterCropForStudentAsync(MistakeDbContext db, string student, string handle, CancellationToken ct)
    {
        var target = Mistake(student, handle);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO image_location(handle,target,source,digest,ready,retire,next_attempt)
            VALUES({handle},{target},NULL,NULL,true,false,NULL) ON CONFLICT(handle) DO NOTHING
            """, ct);
    }

    internal static bool Variant(string handle, out string[] parents, out string? size)
    {
        foreach (var (name, _) in ImageVariants.Sizes)
        {
            var suffix = "_" + name + ".jpg";
            if (!handle.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var stem = handle[..^suffix.Length];
            parents = [stem + ".jpg", stem + ".png", stem + ".jpeg", stem + ".webp", stem + ".JPG", stem + ".PNG", stem + ".JPEG", stem + ".WEBP", stem];
            size = name;
            return true;
        }
        size = null;
        parents = [handle];
        return false;
    }
}

internal sealed record ImageLocation(string Handle, string Target, string? Source, string? Digest, bool Ready, bool Retire);
