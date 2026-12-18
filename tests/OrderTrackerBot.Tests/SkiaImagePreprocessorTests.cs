using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Infrastructure.Media;
using SkiaSharp;
using Xunit;

namespace OrderTrackerBot.Tests;

public class SkiaImagePreprocessorTests
{
    private readonly SkiaImagePreprocessor _sut = new();

    // Ruled page with dark "handwriting" strokes: lots of sharp edges.
    private static SKBitmap Page(int w, int h, byte paper = 235)
    {
        var bmp = new SKBitmap(w, h);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(paper, paper, paper));
        using var pen = new SKPaint { Color = new SKColor(20, 20, 20), StrokeWidth = 3, IsAntialias = true, Style = SKPaintStyle.Stroke };
        var rnd = new Random(7);
        for (var y = 20; y < h - 20; y += 28)
            for (var x = 20; x < w - 40; x += 22)
                canvas.DrawLine(x, y + rnd.Next(-6, 6), x + 14, y + rnd.Next(-8, 8), pen);
        return bmp;
    }

    private static byte[] Encode(SKBitmap bmp, SKEncodedImageFormat f = SKEncodedImageFormat.Png, int q = 95)
    {
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(f, q).ToArray();
    }

    private static SKBitmap Blur(SKBitmap src, float sigma)
    {
        var dst = new SKBitmap(src.Width, src.Height);
        using var canvas = new SKCanvas(dst);
        using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(sigma, sigma) };
        canvas.DrawBitmap(src, 0, 0, paint);
        return dst;
    }

    [Fact]
    public void A_sharp_page_passes()
    {
        using var page = Page(1200, 900);
        Assert.Equal(ImageProblem.None, _sut.Prepare(Encode(page), "image/png").Problem);
    }

    [Fact]
    public void A_heavily_blurred_page_is_rejected_as_blurry()
    {
        using var page = Page(1200, 900);
        using var blurred = Blur(page, 14f);
        Assert.Equal(ImageProblem.TooBlurry, _sut.Prepare(Encode(blurred), "image/png").Problem);
    }

    [Fact]
    public void A_dark_page_is_rejected_as_dark()
    {
        using var page = Page(1200, 900, paper: 18);
        Assert.Equal(ImageProblem.TooDark, _sut.Prepare(Encode(page), "image/png").Problem);
    }

    [Fact]
    public void An_oversized_picture_is_capped_at_1600_and_sent_as_jpeg()
    {
        using var page = Page(4000, 3000);
        var original = Encode(page);

        var result = _sut.Prepare(original, "image/png");

        Assert.Equal(ImageProblem.None, result.Problem);
        Assert.Equal("image/jpeg", result.MimeType);
        Assert.True(result.Bytes.Length < original.Length);
        using var decoded = SKBitmap.Decode(result.Bytes);
        Assert.Equal(1600, Math.Max(decoded.Width, decoded.Height));
        Assert.Equal(4000d / 3000d, (double)decoded.Width / decoded.Height, 2);
    }

    [Fact]
    public void A_small_sharp_picture_is_left_untouched()
    {
        using var page = Page(800, 600);
        var original = Encode(page, SKEncodedImageFormat.Jpeg, 80);
        var result = _sut.Prepare(original, "image/jpeg");
        Assert.Equal(ImageProblem.None, result.Problem);
        Assert.Same(original, result.Bytes);
    }

    [Fact]
    public void Bytes_that_are_not_an_image_go_on_unchanged_for_the_model_to_try()
    {
        var junk = new byte[] { 1, 2, 3, 4, 5 };
        var result = _sut.Prepare(junk, "image/jpeg");
        Assert.Equal(ImageProblem.None, result.Problem);
        Assert.Same(junk, result.Bytes);
    }
}
