using Hangar.App.Services;
using Windows.Graphics;

namespace Hangar.App.Tests;

/// <summary>AppWindow works in pixels; the pages are laid out in effective pixels (96 per inch).</summary>
public sealed class WindowSizingTests
{
    private static readonly RectInt32 FourK = new(0, 0, 3840, 2080);
    private static readonly RectInt32 FullHd = new(0, 0, 1920, 1032);

    [Theory]
    [InlineData(96, 1260, 840)]
    [InlineData(144, 1890, 1260)]
    [InlineData(192, 2520, 1680)]
    public void TheWindowOpensAtTheSameEffectiveSizeAtEveryScaling(uint dpi, int width, int height) =>
        Assert.Equal(new RectInt32(100, 100, width, height), WindowSizing.InitialBounds(new PointInt32(100, 100), dpi, FourK));

    [Fact]
    public void TheWindowOpensInsideTheWorkArea()
    {
        Assert.Equal(new RectInt32(0, 0, 1920, 1032), WindowSizing.InitialBounds(new PointInt32(156, 156), 192, FullHd));
        Assert.Equal(new RectInt32(156, 156, 1260, 840), WindowSizing.InitialBounds(new PointInt32(156, 156), 96, FullHd));

        // A second monitor to the left with the taskbar on top: too far right and too high.
        var left = new RectInt32(-1920, 48, 1920, 1032);
        Assert.Equal(new RectInt32(-1260, 48, 1260, 840), WindowSizing.InitialBounds(new PointInt32(-300, 0), 96, left));
    }

    [Theory]
    [InlineData(96, 720, 520)]
    [InlineData(144, 1080, 780)]
    [InlineData(192, 1440, 1032)]
    public void TheMinimumSizeFollowsTheScalingAndFitsTheWorkArea(uint dpi, int width, int height) =>
        Assert.Equal(new SizeInt32(width, height), WindowSizing.MinimumSize(dpi, FullHd));
}
