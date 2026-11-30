using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

// A logical reference, never an OSS key. Empty ImageId is a durable, retryable attach intent.
internal sealed record StudentOriginalReference(string Student, Guid Job, bool Supplement, Guid Image)
{
    private const string Prefix = "student-originals/";
    public string Path => $"{Prefix}{Job:N}/{Student}/{(Supplement ? "supplements" : "originals")}/{Image:N}";

    public static StudentOriginalReference? From(string path)
    {
        if (!path.StartsWith(Prefix,StringComparison.Ordinal)) return null;
        var p = path.Split('/');
        if (p.Length != 5 || !Guid.TryParseExact(p[1],"N",out var job) || job == Guid.Empty || !StudentOriginalSettings.ValidStudent(p[2]) ||
            p[3] is not ("originals" or "supplements") || !Guid.TryParseExact(p[4],"N",out var image)) throw Invalid();
        var result = new StudentOriginalReference(p[2],job,p[3]=="supplements",image);
        return result.Path == path ? result : throw Invalid();
    }

    public void CheckOwner(Guid job, string student)
    {
        if (Job != job || Student != student) throw Invalid();
    }
    public static ExtractionException Invalid() => new("invalid_original_reference",503);
}
