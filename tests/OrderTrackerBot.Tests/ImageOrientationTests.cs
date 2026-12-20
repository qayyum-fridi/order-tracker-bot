using OrderTrackerBot.Infrastructure.Media;
using SkiaSharp;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ImageOrientationTests
{
    // 4x2 picture: red left half, blue right half.
    private static SKBitmap RedLeftHalf()
    {
        var src = new SKBitmap(4, 2);
        using var c = new SKCanvas(src);
        c.Clear(SKColors.Blue);
        c.DrawRect(SKRect.Create(0, 0, 2, 2), new SKPaint { Color = SKColors.Red });
        return src;
    }

    [Fact]
    public void Rotate_90_clockwise_stands_a_sideways_page_upright()
    {
        using var src = RedLeftHalf();
        using var up = SkiaImagePreprocessor.Orient(src, SKEncodedOrigin.RightTop);

        Assert.Equal(2, up.Width);
        Assert.Equal(4, up.Height);
        Assert.Equal(SKColors.Red, up.GetPixel(0, 0));    // the red half is now on top
        Assert.Equal(SKColors.Blue, up.GetPixel(0, 3));
    }

    [Fact]
    public void Rotate_90_counter_clockwise_puts_the_red_half_at_the_bottom()
    {
        using var src = RedLeftHalf();
        using var up = SkiaImagePreprocessor.Orient(src, SKEncodedOrigin.LeftBottom);

        Assert.Equal(2, up.Width);
        Assert.Equal(4, up.Height);
        Assert.Equal(SKColors.Blue, up.GetPixel(0, 0));
        Assert.Equal(SKColors.Red, up.GetPixel(0, 3));
    }

    [Fact]
    public void Mirror_keeps_size_and_moves_the_red_half_to_the_right()
    {
        using var src = RedLeftHalf();
        using var flipped = SkiaImagePreprocessor.Orient(src, SKEncodedOrigin.TopRight);

        Assert.Equal(4, flipped.Width);
        Assert.Equal(SKColors.Blue, flipped.GetPixel(0, 0));
        Assert.Equal(SKColors.Red, flipped.GetPixel(3, 0));
    }
}
