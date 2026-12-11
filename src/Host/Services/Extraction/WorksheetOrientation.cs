using System.Diagnostics;
using System.Globalization;
using ImageMagick;
using Emenda.Service.Intake;

namespace Emenda.Host.Services.Extraction;

internal static class WorksheetOrientation
{
    /// <summary>The OSD output line prefix that carries the detected turn.</summary>
    private const string RotatePrefix = "Rotate: ";

    /// <summary>The OSD output line prefix that carries the orientation confidence.</summary>
    private const string ConfidencePrefix = "Orientation confidence: ";

    /// <summary>The lowest OSD confidence margin that is accepted as a usable orientation.</summary>
    private const double MinimumConfidence = 8;

    /// <summary>The longest edge, in pixels, the sampled page is scaled down to before detection.</summary>
    private const int SampleEdgeLimit = 2560;

    /// <summary>The seconds one orientation detection may take before it is abandoned.</summary>
    private const int DetectionTimeoutSeconds = 20;

    /// <summary>The JPEG quality steps tried, in order, until the rotated page fits the image budget.</summary>
    private static readonly uint[] JpegQualityLadder = { 100, 98, 95, 90, 85, 80, 70 };

    // Tesseract's OSD score is a confidence margin, not a probability.
    internal static int ReadTurn(string output)
    {
        int turn = 0;
        double confidence = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith(RotatePrefix, StringComparison.Ordinal))
                int.TryParse(line.AsSpan(RotatePrefix.Length), CultureInfo.InvariantCulture, out turn);
            if (line.StartsWith(ConfidencePrefix, StringComparison.Ordinal))
                double.TryParse(line.AsSpan(ConfidencePrefix.Length), CultureInfo.InvariantCulture, out confidence);
        }
        return double.IsFinite(confidence) && confidence >= MinimumConfidence && turn is 90 or 180 or 270 ? turn : 0;
    }

    internal static async Task<int> DetectAsync(byte[] original, CancellationToken ct)
    {
        // Intake already validates dimensions and initializes the bounded Magick policy.
        using var sample = new MagickImage(original);
        sample.AutoOrient();
        sample.Resize(new MagickGeometry(SampleEdgeLimit, SampleEdgeLimit) { Greater = true });
        sample.ColorType = ColorType.Grayscale;
        var png = sample.ToByteArray(MagickFormat.Png);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(DetectionTimeoutSeconds));
        using var process = new Process { StartInfo = new("tesseract") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
            ArgumentList = { "stdin", "stdout", "--dpi", "300", "-l", "osd", "--psm", "0" }
        }};
        process.StartInfo.Environment["OMP_THREAD_LIMIT"] = "1";
        process.StartInfo.Environment["LC_ALL"] = "C";
        process.Start();
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try { await process.StandardInput.BaseStream.WriteAsync(png, deadline.Token); }
            finally { process.StandardInput.Close(); }
            await process.WaitForExitAsync(deadline.Token);
            await stderr;
            return process.ExitCode == 0 ? ReadTurn(await stdout) : 0;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    internal static ExtractionRegion Turn(ExtractionRegion r, int degrees) => degrees switch
    {
        90 => new(r.SourceId, 1 - r.Y1, r.X0, 1 - r.Y0, r.X1),
        180 => new(r.SourceId, 1 - r.X1, 1 - r.Y1, 1 - r.X0, 1 - r.Y0),
        270 => new(r.SourceId, r.Y0, 1 - r.X1, r.Y1, 1 - r.X0),
        _ => throw new ArgumentOutOfRangeException(nameof(degrees))
    };

    internal static (byte[] Bytes, string Type) Rotate(byte[] original, int turn)
    {
        using var page = new MagickImage(original);
        page.AutoOrient();
        page.Rotate(turn);
        page.ResetPage();
        var profile = page.GetColorProfile();
        page.Strip();
        if (profile is not null) page.SetProfile(profile);
        page.Settings.SetDefine("png:exclude-chunk", "date,time");
        var bytes = page.ToByteArray(MagickFormat.Png);
        if (bytes.Length <= Rules.MaxImageBytes) return (bytes, "image/png");
        // Stay within the existing wire budget for unusually noisy full-resolution pages.
        foreach (var quality in JpegQualityLadder)
        {
            page.Quality = quality;
            bytes = page.ToByteArray(MagickFormat.Jpeg);
            if (bytes.Length <= Rules.MaxImageBytes) return (bytes, "image/jpeg");
        }
        throw new Emenda.Service.Intake.ExtractionException("image_too_large", 413);
    }
}
