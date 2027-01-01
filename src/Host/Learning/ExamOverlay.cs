using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Common.Oss;
using Emenda.Service.Intake;
using ImageMagick;
using SkiaSharp;

namespace Emenda.Host.Learning;

internal static class ExamOverlay
{
    internal static JsonElement Validate(JsonElement current, JsonElement candidate)
    {
        static ExtractionException Invalid() => new("invalid_annotation");
        if (candidate.ValueKind != JsonValueKind.Object || candidate.EnumerateObject().Count() != 2 ||
            !candidate.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array ||
            marks.GetArrayLength() > 2000 || candidate.GetRawText().Length > 1_000_000) throw Invalid();
        var original = current.GetProperty("marks");
        if (marks.GetArrayLength() < original.GetArrayLength()) throw new ExtractionException("preserve_marks", 409);
        var root = JsonNode.Parse(candidate.GetRawText())!;
        for (var i = 0; i < marks.GetArrayLength(); i++)
        {
            if (i < original.GetArrayLength())
            {
                if (!JsonElement.DeepEquals(original[i], marks[i])) throw new ExtractionException("preserve_marks", 409);
                continue;
            }
            if (root["marks"]![i] is not JsonObject mark) throw Invalid();
            mark["color"] ??= "#ff0000";
        }
        var output = JsonSerializer.SerializeToElement(root);
        if (!ExtractionEndpoints.ValidAnnotation(output)) throw Invalid();
        static bool Outside(JsonElement point) => point.GetProperty("x").GetDouble() is < 0 or > 1 ||
            point.GetProperty("y").GetDouble() is < 0 or > 1;
        foreach (var mark in output.GetProperty("marks").EnumerateArray().Skip(original.GetArrayLength()))
        {
            var type = mark.GetProperty("type").GetString();
            if (mark.EnumerateObject().Any(p => p.Name is not ("type" or "id" or "batchId" or "width" or "color") &&
                !(type == "pen" && p.Name == "points" || type == "check" && p.Name is "x" or "y" or "size" ||
                  type == "text" && p.Name is "x" or "y" or "fontSize" or "text"))) throw Invalid();
            if (mark.GetProperty("width").GetDouble() is <= 0 or > .1) throw Invalid();
            if (type == "pen")
            {
                if (mark.GetProperty("points").EnumerateArray().Any(p => p.EnumerateObject().Count() != 2 || Outside(p)))
                    throw Invalid();
            }
            else if (Outside(mark) || mark.GetProperty(type == "check" ? "size" : "fontSize").GetDouble() is <= 0 or > .25)
                throw Invalid();
        }
        return output;
    }

    internal static byte[] Paint(byte[] original, string mime, JsonElement document)
    {
        if (!ExtractionEndpoints.ValidAnnotation(document)) throw new ExtractionException("invalid_annotation");
        var info = QuestionImage.Inspect(original, mime);
        using var image = new MagickImage(original, new MagickReadSettings { FrameCount = 1 });
        image.AutoOrient();
        image.Strip();
        using var background = SKBitmap.Decode(image.ToByteArray(MagickFormat.Png));
        if (background == null || background.Width != info.DisplayWidth || background.Height != info.DisplayHeight)
            throw new ExtractionException("orientation_mismatch", 409);
        using var surface = SKSurface.Create(new SKImageInfo(background.Width, background.Height));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(background, 0, 0, new SKSamplingOptions());
        Draw(canvas, background.Width, background.Height, document);
        using var result = surface.Snapshot();
        using var png = result.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    internal delegate void PrintText(string value, float x, float y, float size, SKColor color);
    internal static void Draw(SKCanvas canvas, float width, float height, JsonElement document, PrintText? print = null)
    {
        SKPoint Point(JsonElement m) => new(m.GetProperty("x").GetSingle() * width, m.GetProperty("y").GetSingle() * height);
        using var paint = new SKPaint { IsAntialias = true, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        using var face = SKTypeface.FromFamilyName(OperatingSystem.IsWindows() ? "Microsoft YaHei" : "Noto Sans CJK SC");
        foreach (var mark in document.GetProperty("marks").EnumerateArray())
        {
            paint.Color = SKColor.Parse(mark.GetProperty("color").GetString()!);
            paint.StrokeWidth = mark.GetProperty("width").GetSingle() * width;
            paint.Style = SKPaintStyle.Stroke;
            var type = mark.GetProperty("type").GetString();
            if (type == "pen")
            {
                using var path = new SKPathBuilder();
                var points = mark.GetProperty("points");
                path.MoveTo(Point(points[0]));
                foreach (var point in points.EnumerateArray().Skip(1)) path.LineTo(Point(point));
                using var stroke = path.Detach();
                canvas.DrawPath(stroke, paint);
                continue;
            }
            var anchor = Point(mark);
            if (type == "check")
            {
                var size = mark.GetProperty("size").GetSingle() * width;
                var elbow = new SKPoint(anchor.X - size * .1f, anchor.Y + size * .38f);
                canvas.DrawLine(new SKPoint(anchor.X - size * .45f, anchor.Y), elbow, paint);
                canvas.DrawLine(elbow, new SKPoint(anchor.X + size * .55f, anchor.Y - size * .45f), paint);
                continue;
            }
            paint.Style = SKPaintStyle.Fill;
            var fontSize = mark.GetProperty("fontSize").GetSingle() * width;
            using var font = new SKFont(face, fontSize);
            var y = anchor.Y + fontSize * .88f;
            foreach (var line in mark.GetProperty("text").GetString()!.ReplaceLineEndings("\n").Split('\n'))
            {
                if (print != null) print(line, anchor.X, y, fontSize, paint.Color);
                else canvas.DrawText(line, anchor.X, y, SKTextAlign.Left, font, paint);
                y += fontSize * 1.25f;
            }
        }
    }
}
