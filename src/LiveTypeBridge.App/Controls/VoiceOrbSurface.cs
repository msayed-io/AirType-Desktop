using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiveTypeBridge.App.Controls;

/// <summary>Pixel-rendered 64x40 voice orb. No WPF border, shadow, glow, or legacy pill styling.</summary>
public sealed class VoiceOrbSurface : FrameworkElement
{
    public const int OrbWidth = 64;
    public const int OrbHeight = 40;
    public const double Radius = 20;
    private const double RimWidth = 13;
    private readonly double[] _heights = [6, 12, 18, 12, 6];
    private readonly byte[] _rimPixels = new byte[OrbWidth * OrbHeight * 4];
    private BitmapSource? _backdrop;
    private double[]? _levels;
    private bool _pressed;
    private bool _active;

    public VoiceOrbSurface()
    {
        Width = OrbWidth;
        Height = OrbHeight;
        SnapsToDevicePixels = true;
        Focusable = true;
    }

    public void SetActive(bool active)
    {
        _active = active;
        if (!active)
        {
            _heights[0] = 6; _heights[1] = 12; _heights[2] = 18; _heights[3] = 12; _heights[4] = 6;
        }
        InvalidateVisual();
    }

    public void SetPressed(bool pressed)
    {
        _pressed = pressed;
        InvalidateVisual();
    }

    public void SetLevels(IReadOnlyList<double> levels)
    {
        _levels = levels.ToArray();
        InvalidateVisual();
    }

    public void SetBackdrop(BitmapSource? backdrop)
    {
        _backdrop = backdrop;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var rect = new Rect(0, 0, OrbWidth, OrbHeight);
        var radius = Radius;
        var scale = _pressed ? 0.95 : 1.0;
        dc.PushTransform(new ScaleTransform(scale, scale, OrbWidth / 2, OrbHeight / 2));
        dc.PushClip(new RectangleGeometry(rect, radius, radius));

        var refracted = BuildRefractedBackdrop();
        if (refracted is not null) dc.DrawImage(refracted, rect);
        else dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(61, 35, 42, 58)), null, rect);
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(20, 35, 42, 58)), null, rect);

        DrawBars(dc);
        dc.Pop();

        var rim = BuildRim();
        dc.DrawImage(rim, rect);
        dc.Pop();
    }

    private BitmapSource? BuildRefractedBackdrop()
    {
        if (_backdrop is null || _backdrop.PixelWidth < 1 || _backdrop.PixelHeight < 1) return null;
        var source = new byte[_backdrop.PixelWidth * _backdrop.PixelHeight * 4];
        _backdrop.CopyPixels(source, _backdrop.PixelWidth * 4, 0);
        var output = new byte[OrbWidth * OrbHeight * 4];
        for (var y = 0; y < OrbHeight; y++)
        for (var x = 0; x < OrbWidth; x++)
        {
            var nx = x + 0.5 - OrbWidth / 2.0;
            var ny = y + 0.5 - OrbHeight / 2.0;
            var qx = Math.Sign(nx) * Math.Max(Math.Abs(nx) - (OrbWidth / 2 - Radius), 0);
            var d = Math.Sqrt(qx * qx + ny * ny);
            var depth = Radius - d;
            var m = depth > 0 && depth < RimWidth ? Math.Min(Bend(depth / RimWidth) / _maxBend, 1) : 0;
            var dx = d > 0 ? -(qx / d) * m * 13 : 0;
            var dy = d > 0 ? -(ny / d) * m * 13 : 0;
            var sx = Math.Clamp((int)Math.Round(x + dx + _backdrop.PixelWidth / 2.0), 0, _backdrop.PixelWidth - 1);
            var sy = Math.Clamp((int)Math.Round(y + dy + _backdrop.PixelHeight / 2.0), 0, _backdrop.PixelHeight - 1);
            var idx = (sy * _backdrop.PixelWidth + sx) * 4;
            var at = (y * OrbWidth + x) * 4;
            var blue = (double)source[idx];
            var green = (double)source[idx + 1];
            var red = (double)source[idx + 2];
            var luma = .2126 * red + .7152 * green + .0722 * blue;
            red = luma + (red - luma) * 1.5;
            green = luma + (green - luma) * 1.5;
            blue = luma + (blue - luma) * 1.5;
            output[at] = (byte)Math.Clamp(blue * .76 + 58 * .24, 0, 255);
            output[at + 1] = (byte)Math.Clamp(green * .76 + 42 * .24, 0, 255);
            output[at + 2] = (byte)Math.Clamp(red * .76 + 35 * .24, 0, 255);
            output[at + 3] = 255;
        }
        var wb = new WriteableBitmap(OrbWidth, OrbHeight, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, OrbWidth, OrbHeight), output, OrbWidth * 4, 0);
        return wb;
    }

    private static double _maxBend = ComputeMaxBend();
    private static double ComputeMaxBend()
    {
        var max = 0.0;
        for (var t = .005; t < 1; t += .005) max = Math.Max(max, Bend(t));
        return max;
    }

    private static double Bend(double t)
    {
        var h = Math.Pow(1 - Math.Pow(1 - t, 4), .25);
        var a = Math.Atan(Math.Pow(1 - t, 3) / Math.Pow(h, 3) * (18 / RimWidth));
        return h * Math.Tan(a - Math.Asin(Math.Sin(a) / 1.5));
    }

    private void DrawBars(DrawingContext dc)
    {
        var targets = _levels is { Length: >= 5 } && _active
            ? _levels.Select((v, i) => 3 + 19 * Math.Clamp(v, 0, 1) * new[] { .75, .9, 1.0, .9, .75 }[i]).ToArray()
            : new[] { 6d, 12d, 18d, 12d, 6d };
        for (var i = 0; i < 5; i++)
        {
            var current = _heights[i];
            var to = targets[i];
            var factor = to > current ? 1 - Math.Exp(-1.0 / (.025 / 0.025)) : 1 - Math.Exp(-1.0 / (.160 / 0.025));
            _heights[i] = current + (to - current) * factor;
            var x = new[] { 0d, 5.5, 11, 16.5, 22 }[i];
            var y = 12 - _heights[i] / 2;
            var bar = new Rect(x + 19.5, y, 3, _heights[i]);
            dc.DrawRoundedRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)), 1.5), bar, 1.5, 1.5);
        }
    }

    private BitmapSource BuildRim()
    {
        Array.Clear(_rimPixels);
        for (var y = 0; y < OrbHeight; y++)
        for (var x = 0; x < OrbWidth; x++)
        {
            var px = x + .5 - OrbWidth / 2.0;
            var py = y + .5 - OrbHeight / 2.0;
            var qx = Math.Abs(px) - (OrbWidth / 2 - Radius);
            var qy = Math.Abs(py) - (OrbHeight / 2 - Radius);
            var ox = Math.Max(qx, 0); var oy = Math.Max(qy, 0); var length = Math.Sqrt(ox * ox + oy * oy);
            var distance = Math.Min(Math.Max(qx, qy), 0) + length - Radius;
            var nx = length > 0 ? Math.Sign(px) * ox / length : qx > qy ? Math.Sign(px) : 0;
            var ny = length > 0 ? Math.Sign(py) * oy / length : qx > qy ? 0 : Math.Sign(py);
            var dot = -(nx + ny) / Math.Sqrt(2);
            var intensity = .06 + .54 * Math.Pow(Math.Max(0, dot), 6) + .28 * Math.Pow(Math.Max(0, -dot), 6);
            var coverage = Math.Clamp(.5 - (Math.Abs(distance + .5) - .5), 0, 1);
            var alpha = (byte)Math.Round(255 * coverage * intensity);
            var at = (y * OrbWidth + x) * 4;
            // Pbgra32 is premultiplied: transparent pixels must not retain
            // unassociated white RGB values that can composite as a white matte.
            _rimPixels[at] = _rimPixels[at + 1] = _rimPixels[at + 2] = alpha;
            _rimPixels[at + 3] = alpha;
        }
        var wb = new WriteableBitmap(OrbWidth, OrbHeight, 96, 96, PixelFormats.Pbgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, OrbWidth, OrbHeight), _rimPixels, OrbWidth * 4, 0);
        return wb;
    }
}
