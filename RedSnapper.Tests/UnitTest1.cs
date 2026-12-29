using System.Windows;
using System.Windows.Media.Imaging;
using RedSnapper;

namespace RedSnapper.Tests;

public class UnitTest1
{
    [Fact]
    public void Test1()
    {

    }
}

public class MovePatchAnnotationTests
{
    private static BitmapSource MakeImage(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(i % 251);
            pixels[i + 1] = (byte)(i % 199);
            pixels[i + 2] = (byte)(i % 101);
            pixels[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, width * 4);
        bmp.Freeze();
        return bmp;
    }

    [Fact]
    public void Capture_ReturnsBitmapMatchingSelectionSize()
    {
        var image = MakeImage(50, 50);
        var patch = MovePatchAnnotation.Capture(image, new Rect(10, 10, 20, 15));

        Assert.Equal(20, patch.PixelWidth);
        Assert.Equal(15, patch.PixelHeight);
    }

    [Fact]
    public void Capture_ClampsSelectionToImageBounds()
    {
        var image = MakeImage(50, 50);
        // Selection extends past the right/bottom edges of the image.
        var patch = MovePatchAnnotation.Capture(image, new Rect(40, 40, 30, 30));

        Assert.Equal(10, patch.PixelWidth);
        Assert.Equal(10, patch.PixelHeight);
    }

    [Fact]
    public void Move_TranslatesBothCorners()
    {
        var annotation = new MovePatchAnnotation { P1 = new Point(5, 5), P2 = new Point(25, 15) };

        annotation.Move(new Vector(10, -3));

        Assert.Equal(new Point(15, 2), annotation.P1);
        Assert.Equal(new Point(35, 12), annotation.P2);
        Assert.Equal(new Rect(new Point(15, 2), new Point(35, 12)), annotation.Bounds);
    }
}

public class PixelRectHelperTests
{
    [Fact]
    public void Clamp_KeepsRectThatFitsEntirelyWithinBounds()
    {
        var rect = PixelRectHelper.Clamp(new Rect(5, 5, 10, 10), 100, 100);

        Assert.Equal(new Int32Rect(5, 5, 10, 10), rect);
    }

    [Fact]
    public void Clamp_ClipsNegativeOriginAndOverflowingSize()
    {
        var rect = PixelRectHelper.Clamp(new Rect(-5, -5, 20, 20), 10, 10);

        Assert.Equal(new Int32Rect(0, 0, 10, 10), rect);
    }

    [Fact]
    public void Clamp_ReturnsEmptyWhenSelectionIsFullyOutsideBounds()
    {
        var rect = PixelRectHelper.Clamp(new Rect(200, 200, 10, 10), 100, 100);

        Assert.Equal(0, rect.Width);
        Assert.Equal(0, rect.Height);
    }
}
