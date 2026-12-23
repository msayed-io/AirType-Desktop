using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiveTypeBridge.App.ViewModels;
using WpfPoint = System.Windows.Point;

namespace LiveTypeBridge.App.Views;

public partial class FloatingIndicatorWindow : Window
{
    public event Action? Clicked;

    private readonly DispatcherTimer _backdropTimer;
    private WpfPoint _screenPointerDown;
    private double _windowLeftDown;
    private double _windowTopDown;
    private bool _dragging;
    private bool _active;
    private bool _capturing;

    public FloatingIndicatorWindow()
    {
        InitializeComponent();
        _backdropTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            // The capture is only 64x40 pixels; 30 FPS keeps the glass live without
            // competing with WPF input or creating a visible window-state flicker.
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _backdropTimer.Tick += (_, _) => CaptureBackdrop();
        PositionBottomRight();
        Loaded += (_, _) =>
        {
            CaptureBackdrop();
            if (IsVisible) _backdropTimer.Start();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                CaptureBackdrop();
                _backdropTimer.Start();
            }
            else
            {
                _backdropTimer.Stop();
            }
        };
    }

    public void PositionBottomRight()
    {
        Left = SystemParameters.WorkArea.Right - Width - 18;
        Top = SystemParameters.WorkArea.Bottom - Height - 6;
    }

    public void SetState(UiState state)
    {
        var active = state is UiState.Streaming or UiState.Resync;
        if (_active == active) return;
        _active = active;
        Orb.SetActive(active);
        if (active)
        {
            CaptureBackdrop();
        }
        else
        {
            CaptureBackdrop();
        }
    }

    public void PulseActivity(long characterCount = 1) => Orb.PulseActivity(characterCount);

    private void CaptureBackdrop()
    {
        if (!IsVisible || _capturing) return;
        _capturing = true;
        var previousOpacity = Opacity;
        try
        {
            // Hide/Show on every render tick makes the topmost transparent HWND
            // visibly blink and exposes it as a solid rectangle. Make only its
            // pixels transparent while capturing, without changing HWND state.
            Opacity = 0;
            UpdateLayout();
            using var bitmap = new Bitmap(64, 40, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen((int)Left, (int)Top, 0, 0, bitmap.Size, CopyPixelOperation.SourceCopy);
            }
            Orb.SetBackdrop(BitmapToSource(bitmap));
        }
        catch { }
        finally
        {
            _capturing = false;
            Opacity = previousOpacity;
        }
    }

    private static BitmapSource BitmapToSource(Bitmap bitmap)
    {
        var handle = bitmap.GetHbitmap();
        try
        {
            return System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                handle, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        finally { DeleteObject(handle); }
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private WpfPoint GetScreenDipPoint(MouseEventArgs e)
    {
        var screenPoint = PointToScreen(e.GetPosition(this));
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        return transform?.Transform(screenPoint) ?? screenPoint;
    }

    private void Orb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Store screen coordinates and the original window position. Reading the
        // pointer relative to a window that is already moving makes the delta collapse
        // back toward zero and was the reason dragging stopped in the new orb.
        _screenPointerDown = GetScreenDipPoint(e);
        _windowLeftDown = Left;
        _windowTopDown = Top;
        _dragging = false;
        Orb.CaptureMouse();
        Orb.SetPressed(true);
        e.Handled = true;
    }

    private void Orb_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !Orb.IsMouseCaptured) return;
        var screenPoint = GetScreenDipPoint(e);
        var delta = screenPoint - _screenPointerDown;
        if (!_dragging && (Math.Abs(delta.X) > 3 || Math.Abs(delta.Y) > 3)) _dragging = true;
        if (_dragging)
        {
            Left = _windowLeftDown + delta.X;
            Top = _windowTopDown + delta.Y;
            CaptureBackdrop();
        }
    }

    private void Orb_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        Orb.ReleaseMouseCapture();
        Orb.SetPressed(false);
        if (!_dragging) Clicked?.Invoke();
        _dragging = false;
        e.Handled = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _backdropTimer.Stop();
        if (Orb.IsMouseCaptured) Orb.ReleaseMouseCapture();
        base.OnClosed(e);
    }
}
