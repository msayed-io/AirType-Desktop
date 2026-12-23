using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using LiveTypeBridge.App.ViewModels;
using WpfPoint = System.Windows.Point;

namespace LiveTypeBridge.App.Views;

public partial class FloatingIndicatorWindow : Window
{
    public event Action? Clicked;

    private WpfPoint _pointerDown;
    private bool _dragging;
    private bool _active;
    private bool _capturing;

    public FloatingIndicatorWindow()
    {
        InitializeComponent();
        PositionBottomRight();
        Loaded += (_, _) => CaptureBackdrop();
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
            using var bitmap = new Bitmap(64, 40, PixelFormat.Format32bppPArgb);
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

    private void Orb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pointerDown = e.GetPosition(this);
        _dragging = false;
        Orb.CaptureMouse();
        Orb.SetPressed(true);
        e.Handled = true;
    }

    private void Orb_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !Orb.IsMouseCaptured) return;
        var point = e.GetPosition(this);
        var delta = point - _pointerDown;
        if (!_dragging && (Math.Abs(delta.X) > 3 || Math.Abs(delta.Y) > 3)) _dragging = true;
        if (_dragging)
        {
            Left += delta.X;
            Top += delta.Y;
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
        base.OnClosed(e);
    }
}
