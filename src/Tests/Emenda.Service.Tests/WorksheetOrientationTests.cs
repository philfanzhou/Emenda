using Emenda.Common.Oss;
using Emenda.Host.Services.Extraction;
using Emenda.Service.Intake;
using Emenda.TestFixtures;
using ImageMagick;

namespace Emenda.Service.Tests;

public sealed class WorksheetOrientationTests
{
    [Theory]
    [InlineData("Rotate: 270\nOrientation confidence: 8.00", 270)]
    [InlineData("Rotate: 90\r\nOrientation confidence: 12.40\r\n", 90)]
    [InlineData("Rotate: 180\nOrientation confidence: 7.99", 0)]
    [InlineData("Rotate: 270\nOrientation confidence: NaN", 0)]
    [InlineData("Rotate: 45\nOrientation confidence: 17", 0)]
    [InlineData("Too few characters", 0)]
    public void UsesOnlyConfidentCorrectionAngles(string osd, int expected) =>
        Assert.Equal(expected, WorksheetOrientation.ReadTurn(osd));

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void AWorkingCropContainsTheSamePixelsAsRotatingTheOriginalCrop(int degrees)
    {
        using var image = RasterFixture.Solid(MagickColors.White, 32, 16);
        using var patch = RasterFixture.Solid(MagickColors.Red, 5, 7);
        image.Composite(patch, 3, 4, CompositeOperator.Over);
        var bytes = image.ToByteArray(MagickFormat.Png);
        var original = new ExtractionRegion(Guid.NewGuid(), 0, .125, .5, .875);
        var working = WorksheetOrientation.Turn(original, degrees);
        Assert.Equal(original, WorksheetOrientation.Turn(working, 360 - degrees));
        using var expected = new MagickImage(QuestionImage.Crop(bytes, original.X0, original.Y0, original.X1, original.Y1).Bytes);
        expected.Rotate(degrees);
        var page = WorksheetOrientation.Rotate(bytes, degrees);
        Assert.Equal("image/png", page.Type);
        using var actual = new MagickImage(QuestionImage.Crop(page.Bytes, working.X0, working.Y0, working.X1, working.Y1).Bytes);
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        Assert.Equal(0d, expected.Compare(actual, ErrorMetric.Absolute));
    }

    [Fact]
    public void ReplayingAPersistedRotationProducesIdenticalBytes()
    {
        using var image = RasterFixture.Solid(MagickColors.Gold, 27, 19);
        var original = image.ToByteArray(MagickFormat.Jpeg);
        var first = WorksheetOrientation.Rotate(original, 270);
        var retry = WorksheetOrientation.Rotate(original, 270);
        Assert.Equal(first.Bytes, retry.Bytes);
        var metadata = QuestionImage.Inspect(retry.Bytes, retry.Type);
        Assert.Equal((19, 27), (metadata.DisplayWidth, metadata.DisplayHeight));
    }

}

public sealed class WorksheetOrientationPostgresTests
{
    [Fact]
    public async Task OrientationSlotsRespectOtherPostgresSessionsAndReleaseOnFailure()
    {
        await using var database = await PostgresTestDatabase.CreateAsync(false);
        await using var remote = new Npgsql.NpgsqlConnection(database.Connection);
        await remote.OpenAsync();
        await using var hold = new Npgsql.NpgsqlCommand($"select pg_advisory_lock({OrientationSlots.LockNamespace}, 0)", remote);
        await hold.ExecuteNonQueryAsync();
        async Task<int> MeasureAsync()
        {
            int active = 0, peak = 0;
            var sync = new object();
            await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
            {
                await using var db = database.CreateContext();
                await OrientationSlots.RunAsync(db, async ct =>
                {
                    lock (sync) peak = Math.Max(peak, ++active);
                    try { await Task.Delay(150, ct); }
                    finally { lock (sync) active--; }
                    return 0;
                }, CancellationToken.None);
            }));
            return peak;
        }
        Assert.Equal(1, await MeasureAsync());
        await using var release = new Npgsql.NpgsqlCommand("select pg_advisory_unlock_all()", remote);
        await release.ExecuteNonQueryAsync();
        await using var failing = database.CreateContext();
        await Assert.ThrowsAsync<IOException>(() => OrientationSlots.RunAsync<int>(failing,
            _ => throw new IOException(), CancellationToken.None));
        Assert.Equal(2, await MeasureAsync());
    }
}
