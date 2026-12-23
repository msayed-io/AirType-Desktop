using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Velopack;
using LiveTypeBridge.App.Interop;
using LiveTypeBridge.App.Localization;
using LiveTypeBridge.App.Services;
using LiveTypeBridge.App.ViewModels;
using LiveTypeBridge.App.Views;

namespace LiveTypeBridge.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppServices _services;
    private readonly FloatingIndicatorWindow _indicator;
    private QrWindow? _qrWindow;
    private UpdateInfo? _availableUpdate;
    private UpdateService? _updateService;
    private bool _shutdownRequested;
    private readonly DispatcherTimer _toastTimer;
    private long _lastOrbCharsTyped;

    public MainWindow(AppServices services)
    {
        InitializeComponent();
        _services = services;
        _vm = new MainViewModel(services);
        DataContext = _vm;

        // The error toast reuses the existing error state; it never introduces a second
        // error pipeline, it only shows LastErrorText for four seconds.
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ErrorToast.Visibility = Visibility.Collapsed; };

        _indicator = new FloatingIndicatorWindow();
        _indicator.Clicked += RestoreFromIndicator;
        _vm.QrRequested += ShowQr;
        _vm.QrDismissed += CloseQr;
        _vm.ShowMainWindowRequested += RestoreFromIndicator;
        _vm.PropertyChanged += VmPropertyChanged;
        Loc.LanguageChanged += RefreshUpdateBanner;

        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            var source = HwndSource.FromHwnd(handle);
            _vm.AttachSource(source!);

            // Rounded outer frame: the window manager rounds the real window corners, not
            // an inner element, so drag, resize, maximise and the caption buttons keep
            // their native behaviour.
            WindowCorners.ApplyRounded(this);
        };

        Closing += (_, args) =>
        {
            if (_shutdownRequested) return;

            // Alt+F4 and any native close request follow the exact same explicit
            // shutdown path as the title-bar close button.
            args.Cancel = true;
            Dispatcher.BeginInvoke(RequestShutdown);
        };
        Closed += (_, _) =>
        {
            CloseQr();
            try { _indicator.Close(); } catch { }
            Loc.LanguageChanged -= RefreshUpdateBanner;
            _vm.ShowMainWindowRequested -= RestoreFromIndicator;
            _vm.PropertyChanged -= VmPropertyChanged;
            try { _vm.Dispose(); } catch { }
        };
    }

    private void VmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.LastErrorText) or null or "")
        {
            var message = _vm.LastErrorText;
            if (!string.IsNullOrWhiteSpace(message))
                Dispatcher.BeginInvoke(() =>
                {
                    ErrorToastText.Text = message;
                    ErrorToast.Visibility = Visibility.Visible;
                    _toastTimer.Stop();
                    _toastTimer.Start();
                });
        }

        if (e.PropertyName == nameof(MainViewModel.CharsTypedTotal))
        {
            var total = _vm.CharsTypedTotal;
            var delta = total - _lastOrbCharsTyped;
            _lastOrbCharsTyped = total;
            if (delta > 0) _indicator.PulseActivity(delta);
        }

        if (e.PropertyName != nameof(MainViewModel.State)) return;
        Dispatcher.BeginInvoke(() =>
        {
            _indicator.SetState(_vm.State);
            if (_vm.State is UiState.Streaming or UiState.Resync)
                HideToIndicator();
            else if (!_vm.State.Equals(UiState.Streaming) && !IsVisible && _indicator.IsVisible)
                RestoreFromIndicator();
        });
    }

    private void HideToIndicator()
    {
        _indicator.SetState(_vm.State);
        _indicator.Show();
        Hide();
    }

    private void FloatingToggle_Click(object sender, RoutedEventArgs e) => HideToIndicator();

    private void RestoreFromIndicator()
    {
        _indicator.Hide();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Focus();
    }

    public void ShowUpdateNotification(UpdateInfo update, UpdateService service)
    {
        _availableUpdate = update;
        _updateService = service;
        RefreshUpdateBanner();
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void RefreshUpdateBanner()
    {
        if (_availableUpdate is null) return;
        UpdateMessage.Text = Loc.Format("UpdateAvailable", _availableUpdate.TargetFullRelease.Version);
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null || _updateService is null) return;
        UpdateInstallButton.IsEnabled = false;
        UpdateMessage.Text = Loc.Get("UpdateDownloading");
        try { await _updateService.DownloadAndRestartAsync(_availableUpdate); }
        catch (Exception ex)
        {
            _services.Log.Error($"Update installation failed: {ex}");
            UpdateMessage.Text = Loc.Get("UpdateFailed");
            UpdateInstallButton.IsEnabled = true;
        }
    }

    private void ShowQr(QrViewModel qrVm)
    {
        CloseQr();
        // The home page now carries the pairing QR itself, so while the window is on
        // screen there is nothing to duplicate: the same view model feeds that card.
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            // Bring the home tab forward (the QR card lives there) instead of opening a
            // second window that shows the same view model.
            _vm.NavCommand.Execute("home");
            RestoreFromIndicator();
            return;
        }

        var window = new QrWindow(qrVm) { Owner = this };
        window.Closed += (_, _) => _vm.PairingWindowClosed(qrVm.SessionIdText);
        _qrWindow = window;
        window.Show();
    }

    private void CloseQr()
    {
        if (_qrWindow is null) return;
        var window = _qrWindow;
        _qrWindow = null;
        try { window.Close(); } catch { }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void RequestShutdown()
    {
        if (_shutdownRequested) return;
        _shutdownRequested = true;
        _indicator.Hide();
        Application.Current.Shutdown();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => RequestShutdown();
}
