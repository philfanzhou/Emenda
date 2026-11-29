using ImageMagick;

namespace Emenda.Common.Oss;

/// <summary>Owned decoded raster frames. Native objects never leave the Common boundary.</summary>
public sealed class DecodedImage : IDisposable
{
    private readonly MagickImageCollection _frames;

    internal DecodedImage(byte[] bytes)
    {
        ImageDecoderPolicy.EnsureInitialized();
        _frames = new MagickImageCollection();
        try
        {
            // TGA has no required magic signature. Match its raster header, then supply
            // the coder explicitly; every other format retains automatic byte detection.
            var settings = new MagickReadSettings();
            // Preserve embedded PNG ICC bytes instead of replacing recognized sRGB profiles.
            settings.SetDefine("png:preserve-iCCP", "true");
            if (IsTga(bytes)) settings.Format = MagickFormat.Tga;
            _frames.Read(bytes, settings);
        }
        catch
        {
            _frames.Dispose();
            throw;
        }
    }

    private static bool IsTga(byte[] bytes) => bytes.Length >= 18
        && bytes[1] <= 1 && bytes[2] is 1 or 2 or 3 or 9 or 10 or 11
        && (bytes[12] != 0 || bytes[13] != 0) && (bytes[14] != 0 || bytes[15] != 0)
        && bytes[16] is 8 or 15 or 16 or 24 or 32;

    public int Width => checked((int)_frames[0].Width);
    public int Height => checked((int)_frames[0].Height);

    public void Dispose() => _frames.Dispose();
}
