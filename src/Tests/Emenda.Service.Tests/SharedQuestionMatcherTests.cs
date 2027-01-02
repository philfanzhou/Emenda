using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;

namespace Emenda.Service.Tests;

public sealed class SharedQuestionMatcherTests
{
    [Fact]
    public void OnlySameSubjectAndQuestionOnCommonPageSurviveGeometryDrift()
    {
        var page = Guid.NewGuid();
        var original = new ExtractionQuestionDraft
        {
            Subject = 2, Statement = "（1）求 3+4 的值", Regions = [new(page, .1, .1, .5, .3)]
        };
        var complete = original with
        {
            Statement = "(1) 求3 + 4的值",
            Regions = [new(page, .12, .1, .51, .3), new(Guid.NewGuid(), 0, 0, 1, .1)]
        };
        Assert.True(SharedQuestionMatcher.Matches(original, complete));
        Assert.False(SharedQuestionMatcher.Matches(original, complete with { Subject = 3 }));
        Assert.False(SharedQuestionMatcher.Matches(original, complete with { Statement = "(2)求3+4的值" }));
        Assert.False(SharedQuestionMatcher.Matches(original, complete with { Statement = "(1)求3-4的值" }));
        Assert.False(SharedQuestionMatcher.Matches(original, complete with { Regions = [new(page, .1, .25, .5, .5)] }));
        Assert.False(SharedQuestionMatcher.Matches(original, complete with { Regions = [new(Guid.NewGuid(), .1, .1, .5, .3)] }));
    }
}
