using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LiveTypeBridge.App.Controls;

/// <summary>
/// Pixel-rendered 64x40 glass orb. It has no microphone or audio input. The bars
/// animate only when the owner reports that text was actually typed.
/// </summary>
public sealed class VoiceOrbSurface : FrameworkElement
{
    public const int OrbWidth = 64;
    public const int OrbHeight = 40;
    public const double Radius = 20;

    private readonly double[] _heights = [6, 10, 14, 10, 6];
    private readonly byte[] _rimPixels = new byte[OrbWidth * OrbHeight * 4];
    private readonly DispatcherTimer _pulseTimer;
    private BitmapSource? _backdrop;
    private double _pulseEnergy;
    private bool _pressed;
    private bool _active;

    public VoiceOrbSurface()
    {
        Width = OrbWidth;
        Height = OrbHeight;
        SnapsToDevicePixels = true;
        Focusable = true;
        _pulseTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        _pulseTimer.Tick += (_, _) =>
        {
            _pulseEnergy *= 0.78;
            if (_pulseEnergy < 0.01)
            {
                _pulseEnergy = 0;
                _pulseTimer.Stop();
            }
            InvalidateVisual();
        };
    }

    public void SetActive(bool active)
    {
        _active = active;
        if (!active)
        {
            _pulseEnergy = 0;
            _pulseTimer.Stop();
            SetRestHeights();
        }
        InvalidateVisual();
    }

    /// <summary>Triggers one deterministic visual response to newly typed characters.</summary>
    public void PulseActivity(long characterCount = 1)
    {
        if (!_active || characterCount <= 0) return;
        var strength = Math.Clamp(0.28 + Math.Min(characterCount, 12) * 0.045, 0.28, 0.82);
        _pulseEnergy = Math.Max(_pulseEnergy, strength);
        _pulseTimer.Start();
        InvalidateVisual();
    }

    public void SetPressed(bool pressed)
    {
        _pressed = pressed;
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
        var scale = _pressed ? 0.95 : 1.0;
        dc.PushTransform(new ScaleTransform(scale, scale, OrbWidth / 2.0, OrbHeight / 2.0));
        dc.PushClip(new RectangleGeometry(rect, Radius, Radius));

        // A stable, clipped backdrop gives the glass material without a moving
        // refraction map or any audio-driven distortion.
        if (_backdrop is not null)
            dc.DrawImage(_backdrop, rect);
        else
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(61, 35, 42, 58)), null, rect);
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(54, 35, 42, 58)), null, rect);

        DrawBars(dc);
        dc.Pop();

        dc.DrawImage(BuildRim(), rect);
        dc.Pop();
    }

    private void SetRestHeights()
    {
        _heights[0] = 6;
        _heights[1] = 10;
        _heights[2] = 14;
        _heights[3] = 10;
        _heights[4] = 6;
    }

    private void DrawBars(DrawingContext dc)
    {
        var pulse = _pulseEnergy;
        var baseHeights = new[] { 6d, 10d, 14d, 10d, 6d };
        var pulseHeights = new[] { 5d, 9d, 12d, 9d, 5d };

        for (var i = 0; i < 5; i++)
        {
            var target = baseHeights[i] + pulseHeights[i] * pulse;
            var factor = target > _heights[i] ? 0.42 : 0.26;
            _heights[i] += (target - _heights[i]) * factor;

            var x = new[] { 0d, 5.5, 11, 16.5, 22 }[i] + 19.5;
            // Keep every bar vertically centered in the 40px capsule.
            var y = OrbHeight / 2.0 - _heights[i] / 2.0;
            var bar = new Rect(x, y, 3, _heights[i]);
            dc.DrawRoundedRectangle(
                Brushes.White,
                new Pen(new SolidColorBrush(Color.FromArgb(115, 0, 0, 0)), 1.5),
                bar,
                1.5,
                1.5);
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
            var ox = Math.Max(qx, 0);
            var oy = Math.Max(qy, 0);
            var length = Math.Sqrt(ox * ox + oy * oy);
            var distance = Math.Min(Math.Max(qx, qy), 0) + length - Radius;
            var nx = length > 0 ? Math.Sign(px) * ox / length : qx > qy ? Math.Sign(px) : 0;
            var ny = length > 0 ? Math.Sign(py) * oy / length : qx > qy ? 0 : Math.Sign(py);
            var dot = -(nx + ny) / Math.Sqrt(2);
            var intensity = .06 + .54 * Math.Pow(Math.Max(0, dot), 6) + .28 * Math.Pow(Math.Max(0, -dot), 6);
            var coverage = Math.Clamp(.5 - (Math.Abs(distance + .5) - .5), 0, 1);
            var alpha = (byte)Math.Round(255 * coverage * intensity);
            var at = (y * OrbWidth + x) * 4;
            // Pbgra32 is premultiplied; transparent pixels must not retain white RGB.
            _rimPixels[at] = _rimPixels[at + 1] = _rimPixels[at + 2] = alpha;
            _rimPixels[at + 3] = alpha;
        }

        var wb = new WriteableBitmap(OrbWidth, OrbHeight, 96, 96, PixelFormats.Pbgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, OrbWidth, OrbHeight), _rimPixels, OrbWidth * 4, 0);
        return wb;
    }

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        if (VisualParent is null) _pulseTimer.Stop();
        base.OnVisualParentChanged(oldParent);
    }
}
