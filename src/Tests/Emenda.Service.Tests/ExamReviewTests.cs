using System.Text.Json;
using Emenda.Host.Mcp;
using Emenda.Service.Intake;
using Microsoft.Extensions.Configuration;

namespace Emenda.Service.Tests;

public sealed class ExamReviewTests
{
    [Fact]
    public void AuthorizationBindsTheReviewerSubjectAndExactOperation()
    {
        var call = new ExamDelegation("portal", "learner", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 2,
            "get_exam_review", Guid.NewGuid(), Guid.NewGuid(), "");
        var config = new ConfigurationManager();
        var handler = new ExamReviewHandler(null!, null!, null!, config);
        Assert.False(handler.Authorized(call));
        config[$"Emenda:Mcp:Reviewers:{call.Actor:D}:2:0"] = call.Operation;
        Assert.True(handler.Authorized(call));
        Assert.False(handler.Authorized(call with { Actor = Guid.NewGuid() }));
        Assert.False(handler.Authorized(call with { Subject = 1 }));
        foreach (var op in new[] { "submit_exam_mistakes", "review_exam_mistake", "confirm_exam_mistakes",
            "save_exam_report", "publish_exam_report", "validate_exam_analysis", "export_exam_pdf" })
            Assert.False(handler.Authorized(call with { Operation = op }));
    }

    [Fact]
    public void ExplicitPairsVersionScopeAndDecisionAreMandatory()
    {
        var pair = new ExamReviewHandler.Pair(Guid.NewGuid(), Guid.NewGuid(), new string('a', 64));
        var d = new ExamReviewHandler.Decision(1, "selected", "confirm", [pair]);
        void Validate(ExamReviewHandler.Decision value, bool batch = true) =>
            ExamReviewHandler.Validate(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web), batch);
        Validate(d);
        Assert.Throws<ExtractionException>(() => Validate(d with { ExpectedVersion = 0 }));
        Assert.Throws<ExtractionException>(() => Validate(d with { Pairs = [] }));
        Assert.Throws<ExtractionException>(() => Validate(d with { Scope = "all" }));
        Assert.Throws<ExtractionException>(() => Validate(d with { Pairs = [pair, pair] }));
        Assert.Throws<ExtractionException>(() => Validate(d with { DecisionType = "reject" }, false));
        Assert.Throws<ExtractionException>(() => Validate(d with { DecisionType = "reject", Reason = "incorrect mapping" }));
        Assert.Throws<ExtractionException>(() => Validate(d with { Pairs = [pair with { PictureSha256 = "" }] }));
    }
}
