using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LiveTypeBridge.App.Audio;
using LiveTypeBridge.App.ViewModels;
using WpfPoint = System.Windows.Point;

namespace LiveTypeBridge.App.Views;

public partial class FloatingIndicatorWindow : Window
{
    public event Action? Clicked;

    private readonly VoiceOrbAudio _audio = new();
    private readonly DispatcherTimer _captureTimer;
    private WpfPoint _pointerDown;
    private bool _dragging;
    private bool _active;
    private bool _capturing;

    public FloatingIndicatorWindow()
    {
        InitializeComponent();
        _audio.LevelsChanged += levels => Dispatcher.BeginInvoke(() => Orb.SetLevels(levels));
        _audio.CaptureFailed += error => Dispatcher.BeginInvoke(() => Orb.SetActive(false));
        _captureTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _captureTimer.Tick += (_, _) => CaptureBackdrop();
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
            _audio.Start();
            _captureTimer.Start();
            CaptureBackdrop();
        }
        else
        {
            _captureTimer.Stop();
            _audio.Stop();
            Orb.SetLevels([0, 0, 0, 0, 0]);
            CaptureBackdrop();
        }
    }

    private void CaptureBackdrop()
    {
        if (!IsVisible || _capturing) return;
        _capturing = true;
        try
        {
            Hide();
            using var bitmap = new Bitmap(64, 40, PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen((int)Left, (int)Top, 0, 0, bitmap.Size, CopyPixelOperation.SourceCopy);
            }
            Orb.SetBackdrop(BitmapToSource(bitmap));
            Show();
        }
        catch { if (!IsVisible) Show(); }
        finally { _capturing = false; }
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
        _captureTimer.Stop();
        _audio.Dispose();
        base.OnClosed(e);
    }
}
