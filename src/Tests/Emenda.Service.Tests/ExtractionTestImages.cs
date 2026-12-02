using Emenda.Service.Intake;
using ImageMagick;

namespace Emenda.Service.Tests;

internal static class ExtractionTestImages
{
    internal static byte[] Png()
    {
        // A real raster fixture, encoded from the decoder's permitted PNM input.
        using var image = new MagickImage(System.Text.Encoding.ASCII.GetBytes("P6\n2 1\n255\n\u00ff\0\0\0\0\u00ff"));
        return image.ToByteArray(MagickFormat.Png);
    }

    internal static ExtractionImage Page(int pageNumber)
    {
        using var image = new MagickImage(Png());
        image.Resize(20, 10);
        image.Colorize(new MagickColor((byte)(pageNumber * 40), 20, 40), new Percentage(100));
        return new() { ContentType = "image/png", Content = image.ToByteArray(MagickFormat.Png) };
    }
}
