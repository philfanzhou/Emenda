using System.Diagnostics.Metrics;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Reports;

// An additional rollout restriction. Existing caller, subject, reviewer and grant checks still apply.
internal static class ExamPilot
{
    internal enum Capability { Draft, Review, Publish, Export, Prepare, Records }
    internal enum Outcome { Denied, Conflict, RenderFailed, Incomplete, Ready }
    private static readonly Meter Meter = new("Emenda.Exams");
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("emenda.exam.events");

    internal static void Count(Outcome result) => Events.Add(1, new KeyValuePair<string, object?>("outcome", result.ToString()));

    internal static void Require(IConfiguration? config, string student, Capability capability)
    {
        var pilot = config?.GetSection("Emenda:ExamPilot");
        if (pilot == null || !pilot.Exists()) return;
        if (!bool.TryParse(pilot[capability.ToString()], out bool enabled) || !enabled ||
            !Guid.TryParseExact(student, "D", out var id) || id == Guid.Empty ||
            !pilot.GetSection("Students").GetChildren().Any(s => s.Value == id.ToString("D")))
            throw new ExtractionException("exam_pilot_denied", 403);
    }

    internal static void RequireWrite(IConfiguration config, string student, string operation)
    {
        if (operation == "cancel_exam_export") return;
        var capability = operation switch
        {
            "save_exam_report" or "update_exam_report" => Capability.Draft,
            "publish_exam_report" => Capability.Publish,
            "save_exam_record" => Capability.Records,
            "review_exam_mistake" or "confirm_exam_mistakes" => Capability.Review,
            "export_exam_pdf" => Capability.Export,
            "save_exam_score" or "save_exam_annotations" or "submit_exam_mistakes" => Capability.Prepare,
            _ => (Capability?)null
        };
        if (capability.HasValue) Require(config, student, capability.Value);
        else if (config.GetSection("Emenda:ExamPilot").Exists()) throw new ExtractionException("exam_pilot_denied", 403);
    }
}
