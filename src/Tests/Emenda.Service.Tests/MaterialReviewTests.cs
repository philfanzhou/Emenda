using System.Text.Json;
using Emenda.Host;
using Xunit;

namespace Emenda.Service.Tests;

public sealed class MaterialReviewTests
{
    [Theory]
    [InlineData("exam")]
    [InlineData("mistake")]
    [InlineData("worksheet")]
    public void OnlyClosedInventoryBoundToTheOriginalIsAccepted(string kind)
    {
        var id = Guid.NewGuid();
        JsonElement Page(string[] gaps, string status = "complete", string skillVersion = "2.2.0") =>
            JsonSerializer.SerializeToElement(new
            {
                version = 1, marks = Array.Empty<object>(), reviewEvidence = Array.Empty<object>(),
                reviewMeta = new { skillVersion, sourceHash = new string('F', 64),
                    source = new { kind, id, position = 1 }, coverage = new { status, gaps } }
            });
        Assert.True(MaterialReview.Valid(Page([]), kind, id, 1));
        Assert.True(MaterialReview.Valid(Page([], skillVersion: "2.1.0"), kind, id, 1));
        Assert.False(MaterialReview.Valid(Page([], skillVersion: "2.3.0"), kind, id, 1));
        Assert.False(MaterialReview.Valid(Page([]), "other", id, 1));
        Assert.False(MaterialReview.Valid(Page([]), kind, Guid.NewGuid(), 1));
        Assert.False(MaterialReview.Valid(Page([]), kind, id, 2));
        Assert.False(MaterialReview.Valid(Page(["missing"]), kind, id, 1));
        Assert.False(MaterialReview.Valid(Page([], "partial"), kind, id, 1));
    }
}
