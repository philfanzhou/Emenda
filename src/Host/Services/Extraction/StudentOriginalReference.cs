using System.Text.Json;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

// The storage adapter and the release queue exchange a serialized reference. Empty ImageId is a durable, retryable attach intent.
internal sealed record StudentOriginalReference(string Student, Guid Job, bool Supplement, Guid Image)
{
    // Keep the compact wire form in sync with the database adapter for cleanup locks.
    public string Receipt => JsonSerializer.Serialize(new
    {
        provider = "Studia", jobId = Job, studentId = Student,
        role = Supplement ? "supplements" : "originals", imageId = Image
    });

    public static StudentOriginalReference? From(string value)
    {
        if (!value.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(value);
            var data = doc.RootElement;
            var student = data.GetProperty("studentId").GetString();
            var job = data.GetProperty("jobId").GetGuid();
            if (student is null || !StudentOriginalSettings.ValidStudent(student) || job == Guid.Empty) throw Invalid();
            var reference = new StudentOriginalReference(student, job,
                data.GetProperty("role").GetString() == "supplements", data.GetProperty("imageId").GetGuid());
            return reference.Receipt == value ? reference : throw Invalid();
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            throw Invalid();
        }
    }

    public void CheckOwner(Guid job, string student)
    {
        if (Job != job || Student != student) throw Invalid();
    }
    public static ExtractionException Invalid() => new("invalid_original_reference",503);
}
