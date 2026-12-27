using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ExamPilotTests
{
    [Theory]
    [InlineData("Draft", "save_exam_report")]
    [InlineData("Draft", "update_exam_report")]
    [InlineData("Publish", "publish_exam_report")]
    [InlineData("Review", "review_exam_mistake")]
    [InlineData("Review", "confirm_exam_mistakes")]
    [InlineData("Export", "export_exam_pdf")]
    [InlineData("Prepare", "submit_exam_mistakes")]
    [InlineData("Prepare", "save_exam_score")]
    [InlineData("Prepare", "save_exam_annotations")]
    public void ExplicitCohortAndIndependentSwitches(string feature, string operation)
    {
        const string pilot = "Emenda:ExamPilot:";
        var config = new ConfigurationManager();
        var student = Guid.NewGuid().ToString();
        void Write() => ExamPilot.RequireWrite(config, student, operation);
        Write();
        config[pilot + feature] = "true";
        Assert.Throws<ExtractionException>(Write);
        config[pilot + "Students:0"] = Guid.NewGuid().ToString();
        Assert.Throws<ExtractionException>(Write);
        config[pilot + "Students:1"] = student;
        Write();
        Assert.Throws<ExtractionException>(() => ExamPilot.RequireWrite(config, student, "future_action"));
        foreach (var value in Enum.GetValues<ExamPilot.Capability>())
            if (value.ToString() != feature) Assert.Throws<ExtractionException>(() => ExamPilot.Require(config, student, value));
        config[pilot + feature] = "false";
        Assert.Equal(403, Assert.Throws<ExtractionException>(Write).Status);
    }

    [Fact]
    public void EventsHaveOneBoundedTagWithoutRequestOrLearnerLabels()
    {
        using var listener = new MeterListener();
        var observed = new ConcurrentBag<string>();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "Emenda.Exams") current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
        {
            if (count == 1 && instrument.Name == "emenda.exam.events" && tags.Length == 1 && tags[0].Key == "outcome")
                observed.Add((string)tags[0].Value!);
        });
        listener.Start();
        foreach (var result in Enum.GetValues<ExamPilot.Outcome>()) ExamPilot.Count(result);
        Assert.Equal(Enum.GetNames<ExamPilot.Outcome>().Order(), observed.Distinct().Order());
    }
}
