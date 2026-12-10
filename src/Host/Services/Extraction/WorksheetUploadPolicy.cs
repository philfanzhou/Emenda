using Emenda.Common.Oss;
using Emenda.Service.Intake;
using ImageMagick;

namespace Emenda.Host.Services.Extraction;

internal sealed class WorksheetUploadPolicy
{
    /// <summary>Emenda: the largest edge in pixels an uploaded worksheet page may have.</summary>
    private const int MaxInputEdgeLimit = 16384;

    /// <summary>Emenda: the largest pixel count an uploaded worksheet page may have.</summary>
    private const int MaxInputPixelsLimit = 48_000_000;

    public int MaxUploadBytes { get; init; } = Rules.MaxImageBytes;
    public int MaxInputEdge { get; init; } = MaxInputEdgeLimit;
    public int MaxInputPixels { get; init; } = MaxInputPixelsLimit;
    public int TargetEdge { get; init; } = QuestionImage.MaxSide;
    public int TargetPixels { get; init; } = (int)QuestionImage.MaxPixels;

    public void Validate()
    {
        if (MaxUploadBytes is <= 0 or > Rules.MaxImageBytes ||
            MaxInputEdge is <= 0 or > MaxInputEdgeLimit || MaxInputPixels is <= 0 or > MaxInputPixelsLimit ||
            TargetEdge is <= 0 or > QuestionImage.MaxSide || TargetEdge > MaxInputEdge ||
            TargetPixels is <= 0 or > (int)QuestionImage.MaxPixels || TargetPixels > MaxInputPixels)
            throw new InvalidOperationException("Invalid Emenda:WorksheetUpload limits.");
    }

    internal ExtractionImage Prepare(ExtractionImage input)
    {
        if (input.Content.Length > MaxUploadBytes) throw new ExtractionException("image_too_large", 413);
        try
        {
            var info = QuestionImage.Inspect(input.Content, input.ContentType, MaxUploadBytes, MaxInputEdge, MaxInputPixels);
            // Even a one-pixel-wide page must fit the total pixel budget.
            var maxEdge = Math.Min(TargetEdge, TargetPixels);
            var scale = Math.Min(maxEdge / (double)Math.Max(info.Width, info.Height),
                Math.Sqrt(TargetPixels / ((double)info.Width * info.Height)));
            if (scale >= 1) return input;

            using var image = new MagickImage(input.Content, new MagickReadSettings { FrameCount = 1 });
            image.AutoOrient();
            image.Resize(new MagickGeometry((uint)Math.Max(1, Math.Floor(image.Width * scale)),
                (uint)Math.Max(1, Math.Floor(image.Height * scale))) { IgnoreAspectRatio = true });
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
            image.Strip();
            image.Quality = 90;
            var bytes = image.ToByteArray(MagickFormat.Jpeg);
            while (bytes.Length > Rules.MaxImageBytes)
            {
                image.Resize(Math.Max(1, image.Width * 3 / 4), Math.Max(1, image.Height * 3 / 4));
                bytes = image.ToByteArray(MagickFormat.Jpeg);
            }
            return new ExtractionImage { Content = bytes, ContentType = "image/jpeg" };
        }
        catch (QuestionImage.PixelBoundsException) { throw new ExtractionException("image_dimensions_exceeded", 422); }
        catch (Exception error) when (error is ArgumentException or MagickException or InvalidDataException)
        { throw new ExtractionException("invalid_image", 400); }
    }
}
