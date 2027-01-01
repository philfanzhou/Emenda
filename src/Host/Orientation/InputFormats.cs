namespace ImageProcessing;

internal static class InputFormats
{
    public static bool Supports(string? mime) => mime is "image/jpeg" or "image/png" or "image/webp" or "image/bmp"
        or "image/heic" or "image/heif" or "image/avif";

    public static bool Matches(ReadOnlySpan<byte> b, string? mime) => b.Length >= 12 && mime switch
    {
        "image/jpeg" => b.StartsWith(new byte[] {255,216,255}),
        "image/png" => b.StartsWith(new byte[] {137,80,78,71,13,10,26,10}),
        "image/webp" => b.StartsWith("RIFF"u8) && b[8..].StartsWith("WEBP"u8),
        "image/bmp" => b.StartsWith("BM"u8),
        "image/heic" or "image/heif" or "image/avif" => b[4..].StartsWith("ftyp"u8),
        _ => false
    };
}
