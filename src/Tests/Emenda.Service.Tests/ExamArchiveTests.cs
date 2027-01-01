using System.Text.Json;
using Emenda.Host.Learning;
using Emenda.Service.Intake;
using ImageMagick;

namespace Emenda.Service.Tests;

public sealed class ExamArchiveTests
{
    internal static JsonElement Empty => JsonSerializer.SerializeToElement(new { version = 1, marks = Array.Empty<object>() });
    internal static JsonElement Mark(double x = .5) => JsonSerializer.SerializeToElement(new
    {
        version = 1,
        marks = new[] { new { type = "pen", batchId = "a", id = "p", width = .04,
            points = new[] { new { x, y = .2 }, new { x, y = .8 } } } }
    });

    internal static byte[] Original(int orientation)
    {
        using var image = Emenda.TestFixtures.RasterFixture.Create(140, 240);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)orientation);
        image.SetProfile(exif);
        image.Orientation = (Orientation)orientation;
        return image.ToByteArray(MagickFormat.Png);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(8)]
    public void PreviewUsesDisplayCoordinatesWithoutChangingOriginal(int orientation)
    {
        var bytes = Original(orientation);
        var hash = ExamDelegation.Hash(bytes);
        var document = ExamOverlay.Validate(Empty, Mark());
        var preview = ExamOverlay.Paint(bytes, "image/png", document);
        using var image = SkiaSharp.SKBitmap.Decode(preview);
        Assert.Equal(orientation >= 5 ? 240 : 140, image.Width);
        Assert.Equal(orientation >= 5 ? 140 : 240, image.Height);
        Assert.Equal(SkiaSharp.SKColors.Red, image.GetPixel(image.Width / 2, image.Height / 2));
        using var plain = SkiaSharp.SKBitmap.Decode(ExamOverlay.Paint(bytes, "image/png", Empty));
        Assert.Equal(plain.GetPixel(1, 1), image.GetPixel(1, 1));
        Assert.Equal(hash, ExamDelegation.Hash(bytes));
    }

    [Fact]
    public void HandwritingAndEmptyDocumentsSurviveButInvalidChangesAreRejected()
    {
        var pen = ExamOverlay.Validate(Empty, Mark());
        Assert.True(JsonElement.DeepEquals(Empty, ExamOverlay.Validate(Empty, Empty)));
        Assert.True(JsonElement.DeepEquals(pen, ExamOverlay.Validate(pen, pen)));
        Assert.Throws<ExtractionException>(() => ExamOverlay.Validate(pen, Empty));
        Assert.Throws<ExtractionException>(() => ExamOverlay.Validate(pen, Mark(.4)));
        Assert.Throws<ExtractionException>(() => ExamOverlay.Validate(Empty, Mark(-.01)));
        var oversized = JsonSerializer.SerializeToElement(new { version = 1, marks = Enumerable.Repeat(new { }, 2001) });
        Assert.Throws<ExtractionException>(() => ExamOverlay.Validate(Empty, oversized));
        var next = JsonSerializer.SerializeToElement(new { version = 1, marks = new object[] {
            pen.GetProperty("marks")[0],
            new { id = "b", batchId = "b", type = "check", x = .2, y = .5, width = .01, size = .1 },
            new { id = "c", batchId = "b", type = "text", x = .1, y = .2, width = .01, fontSize = .04, text = "A + B\n核对单位" }
        } });
        var saved = ExamOverlay.Validate(pen, next);
        Assert.Equal(3, saved.GetProperty("marks").GetArrayLength());
        Assert.NotEmpty(ExamOverlay.Paint(Original(1), "image/png", saved));
    }

    [Fact]
    public void ScoreChecksEachSideAndProtectsRecordedScores()
    {
        var input = new ExamArchiveHandler.Grade(Guid.NewGuid(), "provisional", ScoreA: 0, MaxScoreA: 50, MaxScoreB: 50);
        var partial = ExamArchiveHandler.Reconcile(input, new(null, null));
        Assert.Null(partial.Earned);
        Assert.Equal(100, partial.Possible);
        var earned = ExamArchiveHandler.Reconcile(input with { ScoreB = 0, MaxScoreA = null }, new(null, null));
        Assert.Equal(0, earned.Earned);
        Assert.Null(earned.Possible);
        Assert.Throws<ExtractionException>(() => ExamArchiveHandler.Reconcile(input with { ScoreB = 51 }, new(null, null)));
        Assert.Throws<ExtractionException>(() => ExamArchiveHandler.Reconcile(input with { Score = 1, ScoreB = 2 }, new(null, null)));
        Assert.Throws<ExtractionException>(() => ExamArchiveHandler.Reconcile(input with { ScoreB = 0 }, new(1, 100)));
    }
}
