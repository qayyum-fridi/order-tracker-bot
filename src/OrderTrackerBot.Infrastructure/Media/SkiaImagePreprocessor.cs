using OrderTrackerBot.Application.Abstractions;
using SkiaSharp;

namespace OrderTrackerBot.Infrastructure.Media;

/// <summary>
/// SkiaSharp pre-check: long side capped at <see cref="MaxSide"/> and re-encoded as JPEG (quality <see cref="JpegQuality"/>), then a Laplacian-variance sharpness
/// and mean-brightness check on a small grey copy. Only a clear failure is rejected; a picture that cannot be decoded goes on unchanged for the model to try.
/// </summary>
public sealed class SkiaImagePreprocessor : IImagePreprocessor
{
    public const int MaxSide = 1600;
    public const int JpegQuality = 80;
    /// <summary>Mean grey level (0..255) under which a page is too dark to read.</summary>
    public const double DarkMean = 35;
    /// <summary>Laplacian variance (on a <see cref="AnalysisSide"/>-pixel grey copy) under which text edges are smeared.</summary>
    public const double BlurVariance = 25;
    private const int AnalysisSide = 640;

    public PreparedImage Prepare(byte[] bytes, string mimeType)
    {
        SKBitmap? source;
        try { source = SKBitmap.Decode(bytes); }
        catch { return new PreparedImage(bytes, mimeType, ImageProblem.None); }
        if (source is null || source.Width < 2 || source.Height < 2) return new PreparedImage(bytes, mimeType, ImageProblem.None);

        using (source)
        {
            var problem = Check(source);
            if (problem != ImageProblem.None) return new PreparedImage(bytes, mimeType, problem);

            var longSide = Math.Max(source.Width, source.Height);
            var oversized = longSide > MaxSide;
            if (!oversized && bytes.Length <= 800_000) return new PreparedImage(bytes, mimeType, ImageProblem.None);

            var scale = oversized ? (double)MaxSide / longSide : 1d;
            var info = new SKImageInfo(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)), SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var resized = oversized ? source.Resize(info, SKFilterQuality.Medium) : source.Copy();
            if (resized is null) return new PreparedImage(bytes, mimeType, ImageProblem.None);
            using var image = SKImage.FromBitmap(resized);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
            return data is null || data.Size >= bytes.Length && !oversized
                ? new PreparedImage(bytes, mimeType, ImageProblem.None)
                : new PreparedImage(data.ToArray(), "image/jpeg", ImageProblem.None);
        }
    }

    private static ImageProblem Check(SKBitmap source)
    {
        var scale = Math.Min(1d, (double)AnalysisSide / Math.Max(source.Width, source.Height));
        var w = Math.Max(3, (int)Math.Round(source.Width * scale));
        var h = Math.Max(3, (int)Math.Round(source.Height * scale));
        using var small = source.Resize(new SKImageInfo(w, h, SKColorType.Gray8, SKAlphaType.Opaque), SKFilterQuality.Medium);
        if (small is null) return ImageProblem.None;
        return Analyse(small.Bytes, w, h);
    }

    /// <summary>Grey pixels, row by row. Exposed for tests.</summary>
    internal static ImageProblem Analyse(byte[] grey, int width, int height)
    {
        double sum = 0;
        foreach (var p in grey) sum += p;
        if (sum / grey.Length < DarkMean) return ImageProblem.TooDark;

        double n = 0, total = 0, totalSq = 0;
        for (var y = 1; y < height - 1; y++)
            for (var x = 1; x < width - 1; x++)
            {
                var i = y * width + x;
                double lap = 4 * grey[i] - grey[i - 1] - grey[i + 1] - grey[i - width] - grey[i + width];
                total += lap;
                totalSq += lap * lap;
                n++;
            }
        if (n == 0) return ImageProblem.None;
        var mean = total / n;
        return totalSq / n - mean * mean < BlurVariance ? ImageProblem.TooBlurry : ImageProblem.None;
    }
}
