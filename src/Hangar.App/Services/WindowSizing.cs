using Windows.Graphics;

namespace Hangar.App.Services;

/// <summary>Window sizes in pixels, as AppWindow and its presenter want them, from sizes in effective pixels.</summary>
internal static class WindowSizing
{
    private const double UnscaledDpi = 96;

    /// <summary>The start size, moved and reduced as far as needed to lie within the work area.</summary>
    public static RectInt32 InitialBounds(PointInt32 position, uint dpi, RectInt32 workArea)
    {
        SizeInt32 size = Scale(1260, 840, dpi, workArea);
        return new RectInt32(
            Math.Clamp(position.X, workArea.X, workArea.X + workArea.Width - size.Width),
            Math.Clamp(position.Y, workArea.Y, workArea.Y + workArea.Height - size.Height),
            size.Width,
            size.Height);
    }

    public static SizeInt32 MinimumSize(uint dpi, RectInt32 workArea) => Scale(720, 520, dpi, workArea);

    private static SizeInt32 Scale(int width, int height, uint dpi, RectInt32 workArea) => new(
        Math.Min((int)Math.Round(width * dpi / UnscaledDpi), workArea.Width),
        Math.Min((int)Math.Round(height * dpi / UnscaledDpi), workArea.Height));
}
