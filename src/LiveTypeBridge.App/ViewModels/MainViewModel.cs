using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LiveTypeBridge.App.Localization;
using LiveTypeBridge.App.Mvvm;
using LiveTypeBridge.App.Services;
using LiveTypeBridge.Core.Input;
using LiveTypeBridge.Core.Networking;
using LiveTypeBridge.Core.Pairing;
using LiveTypeBridge.Core.Protocol;

namespace LiveTypeBridge.App.ViewModels;

public enum UiState
{
    NotConnected,
    ReadyToScan,
    Streaming,
    PausedManual,
    PausedProtect,
    Resync,
    EmergencyStopped,
    Error,
}

/// <summary>
/// Drives the main window: connection state, pairing flow, stream control, hotkeys,
/// and honest measured latency. Never stores any focus handle — injection always
/// lands in whatever field is focused when the op is applied.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _s;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _clock;
    private readonly SemaphoreSlim _trustedDiscoveryGate = new(1, 1);
    private GlobalHotkeyManager? _hotkeys;

    private UiState _state = UiState.NotConnected;
    private string _phoneName = "";
    private string _statsText = "";
    private string _lastErrorText = "";
    private string _hotkeyWarning = "";
    private bool _elevatedWarning;
    private bool _busy;
    private bool _suppressTrustedReconnect;
    private bool _disposed;
    private object _currentPage;
    private double _lastLagMs;
    private int? _lastRttMs;
    private PumpStats? _lastStats;
    private PumpCore? _activePump;
    private PairingSession? _pendingSession;

    public event Action<QrViewModel>? QrRequested;
    public event Action? QrDismissed;
    public event Action? ShowMainWindowRequested;

    public MainViewModel(AppServices services)
    {
        _s = services;
        _ui = Dispatcher.CurrentDispatcher;
        _currentPage = this;
        _statsText = Loc.Get("StatsEmpty");
        SettingsVm = new SettingsViewModel(services, this);

        PairPhoneCommand = new RelayCommand(_ => _ = PairPhoneAsync(), _ => !_busy);
        ToggleStreamCommand = new RelayCommand(_ => ToggleStream(), _ => _activePump is not null);
        DisconnectCommand = new RelayCommand(_ => _ = DisconnectAsync(), _ => _activePump is not null || _state == UiState.ReadyToScan);
        ResumeStreamCommand = new RelayCommand(_ => ResumeStream(), _ => _activePump is not null);
        EmergencyStopCommand = new RelayCommand(_ => EmergencyStop(), _ => _activePump is not null);
        ToggleLanguageCommand = new RelayCommand(_ => Loc.Set(Loc.IsRtl ? Loc.English : Loc.Arabic));
        NavCommand = new RelayCommand(param => Navigate(param as string ?? "home"));

        _s.Connections.PhonePaired += (name, sid) => RunOnUi(() =>
        {
            PhoneName = name;
            _activePump = _s.Connections.TryGetPump(sid);
            _pendingSession = null;
            _suppressTrustedReconnect = false;
            _ = StopDiscoveryAsync();
            _elevatedWarning = false;
            SettingsVm.NotifyTrustedDevicesChanged();
            Raise(nameof(ShowElevatedCard));
            QrDismissed?.Invoke();
            ClearQr();
            SetState(UiState.Streaming);
            _s.Log.Info($"Phone paired: {name}");
        });

        _s.Connections.PhoneDisconnected += reason => RunOnUi(() =>
        {
            _activePump = null;
            PhoneName = "";
            SetState(UiState.NotConnected);
            _s.Log.Info($"Phone disconnected ({reason}) — trusted discovery will resume when allowed");
            if (!_suppressTrustedReconnect)
                _ = StartTrustedDiscoveryAsync();
        });

        _s.Connections.LatencySample += (lag, rtt) => RunOnUi(() =>
        {
            _lastLagMs = lag;
            if (rtt is int r) _lastRttMs = r;
            Raise(nameof(LatencyText));
            Raise(nameof(LastReceiveText));
            RaiseStaticCells();
        });

        _s.Connections.ProtocolError += (code, detail) => RunOnUi(() =>
        {
            LastErrorText = DescribeError(code);
            _s.Log.Warn($"protocol error {code}: {detail}");
        });

        _s.Hub.ModeChanged += mode => RunOnUi(() => MapPumpMode(mode));
        _s.Hub.StatsUpdated += stats => RunOnUi(() =>
        {
            _lastStats = stats;
            StatsText = Loc.Format("StatsFmt", stats.OpsApplied, stats.CharsTyped, stats.Backspaces, stats.LastInjectMs);
            RaiseStaticCells();
        });
        _s.Hub.InjectorWarning += code => RunOnUi(() =>
        {
            if (code != "target-may-be-elevated") return;
            _elevatedWarning = true;
            Raise(nameof(ShowElevatedCard));
            _s.Log.Warn("Injection refused: foreground app likely elevated (UIPI)");
        });
        _s.Hub.ResetNeeded += (applied, next) => RunOnUi(() =>
            _s.Log.Info($"Resync requested (applied={applied}, expectedNext={next})"));

        Loc.LanguageChanged += OnLanguageChanged;

        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) =>
        {
            Raise(nameof(LastReceiveText));
            RaiseStaticCells();
            if (_pendingSession is { } ps && ps.IsExpired && _state == UiState.ReadyToScan)
            {
                _pendingSession = null;
                _suppressTrustedReconnect = false;
                QrDismissed?.Invoke();
                ClearQr();
                SetState(UiState.NotConnected);
                _ = RestartTrustedDiscoveryAsync();
            }
        };
        _clock.Start();
        _ = StartTrustedDiscoveryAsync();
    }

    // ---- Bound properties --------------------------------------------------

    public SettingsViewModel SettingsVm { get; }

    public ICommand PairPhoneCommand { get; }
    public ICommand ToggleStreamCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand ResumeStreamCommand { get; }
    public ICommand EmergencyStopCommand { get; }
    public ICommand ToggleLanguageCommand { get; }
    public ICommand NavCommand { get; }

    public object CurrentPage
    {
        get => _currentPage;
        private set { if (Set(ref _currentPage, value)) { Raise(nameof(IsHome)); Raise(nameof(IsSettings)); Raise(nameof(HeaderTitle)); } }
    }

    public bool IsHome => ReferenceEquals(_currentPage, this);
    public bool IsSettings => ReferenceEquals(_currentPage, SettingsVm);

    public UiState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(StatusText));
            Raise(nameof(StatusSub));
            Raise(nameof(StateBrush));
            Raise(nameof(PulseOn));
            Raise(nameof(ShowElevatedCard));
            Raise(nameof(StreamButtonLabel));
            Raise(nameof(StreamButtonEnabled));
            Raise(nameof(DisconnectEnabled));
            Raise(nameof(PhoneDisplay));
            Raise(nameof(ShowSessionCard));
            Raise(nameof(IsStreamingNow));
            Raise(nameof(PulseDot));
            Raise(nameof(HomeTitle));
            Raise(nameof(HomeSub));
            Raise(nameof(CapsuleText));
            Raise(nameof(ShowPairActions));
            Raise(nameof(ShowRefreshCode));
            Raise(nameof(ShowPairPhone));
            Raise(nameof(StreamsPaused));
            Raise(nameof(StreamButtonLabelShort));
        }
    }

    public string StatusText => Loc.Get(State switch
    {
        UiState.ReadyToScan => "StatusReadyToScan",
        UiState.Streaming => "StatusStreaming",
        UiState.PausedManual => "StatusPausedManual",
        UiState.PausedProtect => "StatusPausedProtect",
        UiState.Resync => "StatusResync",
        UiState.EmergencyStopped => "StatusEmergency",
        UiState.Error => "StatusError",
        _ => "StatusNotConnected",
    });

    public string StatusSub => Loc.Get(State switch
    {
        UiState.ReadyToScan => "SubReadyToScan",
        UiState.Streaming => "SubStreaming",
        UiState.PausedManual => "SubPausedManual",
        UiState.PausedProtect => "SubPausedProtect",
        UiState.Resync => "SubResync",
        UiState.EmergencyStopped => "SubEmergency",
        UiState.Error => "SubError",
        _ => "SubNotConnected",
    });

    public Brush StateBrush
    {
        get
        {
            var key = State switch
            {
                // Design contract: green only while streaming, amber while waiting to pair,
                // grey while the stream is paused, red for the two fault states.
                UiState.Streaming => "SuccessBrush",
                UiState.ReadyToScan or UiState.NotConnected => "WarnBrush",
                UiState.EmergencyStopped or UiState.Error => "DangerBrush",
                _ => "IdleBrush",
            };
            return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
        }
    }

    public bool PulseOn => State == UiState.Streaming;

    public string PhoneName
    {
        get => _phoneName;
        private set { if (Set(ref _phoneName, value)) Raise(nameof(PhoneDisplay)); }
    }

    public string PhoneDisplay => string.IsNullOrEmpty(PhoneName) ? Loc.Get("PhoneEmpty") : PhoneName;

    public string LastReceiveText
    {
        get
        {
            var utc = _s.Connections.LastReceiveUtc;
            if (utc is not { } received) return Loc.Get("LastReceiveNever");
            var ago = DateTime.UtcNow - received;
            if (ago.TotalSeconds < 5) return Loc.Format("AgoFmt", 0);
            if (ago.TotalMinutes < 60) return Loc.Format("AgoFmt", (int)ago.TotalSeconds);
            return received.ToLocalTime().ToString("HH:mm:ss");
        }
    }

    public string LatencyText
    {
        get
        {
            if (_lastLagMs <= 0 && _lastRttMs is null) return Loc.Get("LatencyNone");
            var text = Loc.Format("LatencyLastMs", _lastLagMs.ToString("0"));
            if (_lastRttMs is int rtt) text += Loc.Format("LatencyRttMs", rtt);
            return text;
        }
    }

    public string StatsText
    {
        get => _statsText;
        private set => Set(ref _statsText, value);
    }

    public string LastErrorText
    {
        get => _lastErrorText;
        private set => Set(ref _lastErrorText, value);
    }

    public string HotkeyWarning
    {
        get => _hotkeyWarning;
        private set { if (Set(ref _hotkeyWarning, value)) Raise(nameof(HasHotkeyWarning)); }
    }

    public bool HasHotkeyWarning => !string.IsNullOrEmpty(HotkeyWarning);

    public bool ShowElevatedCard => _elevatedWarning;
    public bool IsBusy => _busy;

    public bool StreamButtonEnabled => _activePump is not null;
    public bool DisconnectEnabled => _activePump is not null || State == UiState.ReadyToScan;

    public string StreamButtonLabel => Loc.Get(IsStreamActive ? "BtnStopStream" : "BtnResumeStream");

    public bool IsStreamActive => State is UiState.Streaming or UiState.Resync;

    // ---- Pairing ------------------------------------------------------------

    private async Task StopDiscoveryAsync()
    {
        await _trustedDiscoveryGate.WaitAsync();
        try { await _s.Discovery.StopAsync(); }
        finally { _trustedDiscoveryGate.Release(); }
    }

    private async Task RestartTrustedDiscoveryAsync()
    {
        await _trustedDiscoveryGate.WaitAsync();
        try
        {
            await _s.Discovery.StopAsync();
            await StartTrustedDiscoveryCoreAsync();
        }
        finally
        {
            _trustedDiscoveryGate.Release();
        }
    }

    private async Task StartTrustedDiscoveryAsync()
    {
        await _trustedDiscoveryGate.WaitAsync();
        try { await StartTrustedDiscoveryCoreAsync(); }
        finally { _trustedDiscoveryGate.Release(); }
    }

    private async Task StartTrustedDiscoveryCoreAsync()
    {
        try
        {
            if (_disposed
                || _suppressTrustedReconnect
                || _s.TrustedDevices.Count == 0
                || _s.Connections.HasPairedPhone)
                return;

            if (!_s.Server.IsRunning)
            {
                var started = await _s.Server.StartAsync(_s.Settings.Port, _s.Connections);
                if (!started)
                {
                    _s.Log.Warn("Trusted auto-reconnect could not start the WebSocket server");
                    return;
                }
            }

            var ip = LocalIpFinder.GetPrimary();
            if (ip is null)
            {
                _s.Log.Warn("Trusted auto-reconnect is waiting for a LAN IPv4 address");
                return;
            }

            var session = _s.Sessions.ActiveUserSession
                          ?? _s.Sessions.Create(TimeSpan.FromDays(3650));
            var startedDiscovery = await _s.Discovery.StartAsync(new LiveTypeAdvertisement(
                Name: Environment.MachineName,
                Host: ip.Address,
                Port: _s.Server.ActualPort,
                SessionId: session.SessionId,
                ExpiresUtc: session.ExpiresUtc));
            if (startedDiscovery)
                _s.Log.Info($"Trusted auto-reconnect ready on {ip.Address}:{_s.Server.ActualPort}");
            else
                _s.Log.Warn("Trusted auto-reconnect could not bind UDP discovery port 53018");
        }
        catch (Exception ex)
        {
            _s.Log.Warn($"Trusted auto-reconnect unavailable: {ex.Message}");
        }
    }

    private async Task PairPhoneAsync()
    {
        if (_busy) return;
        _busy = true;
        _suppressTrustedReconnect = true;
        Raise(nameof(IsBusy));
        try
        {
            await StopDiscoveryAsync();
            if (!_s.Server.IsRunning)
            {
                var started = await _s.Server.StartAsync(_s.Settings.Port, _s.Connections);
                if (!started)
                {
                    SetError(Loc.Get("ErrPortRange"));
                    return;
                }
                if (_s.Server.ActualPort != _s.Settings.Port)
                    _s.Log.Info($"Port {_s.Settings.Port} busy — using {_s.Server.ActualPort}");
            }

            // Any old phone/session is cut off the moment a new pairing starts.
            await _s.Connections.DisconnectAllAsync();

            var ip = LocalIpFinder.GetPrimary();
            if (ip is null)
            {
                SetError(Loc.Get("ErrNoNetwork"));
                return;
            }

            var session = _s.Sessions.Create(TimeSpan.FromHours(12));
            var address = $"ws://{ip.Address}:{_s.Server.ActualPort}/livetype";
            var payload = QrPayload.Build(session, ip.Address, _s.Server.ActualPort);
            var png = QrPayload.RenderPng(payload);

            _pendingSession = session;
            PhoneName = "";
            _lastStats = null;
            StatsText = Loc.Get("StatsEmpty");

            var discoveryStarted = await _s.Discovery.StartAsync(new LiveTypeAdvertisement(
                Name: Environment.MachineName,
                Host: ip.Address,
                Port: _s.Server.ActualPort,
                SessionId: session.SessionId,
                ExpiresUtc: session.ExpiresUtc));
            if (!discoveryStarted)
                _s.Log.Warn("LAN auto-discovery unavailable; QR/manual pairing remains active");

            var qrVm = new QrViewModel(ImageHelpers.BitmapFromPng(png), session.Pin, address, session.SessionId, session.ExpiresUtc);
            qrVm.Expired += () => RunOnUi(() =>
            {
                if (State != UiState.ReadyToScan) return;
                _pendingSession = null;
                _suppressTrustedReconnect = false;
                QrDismissed?.Invoke();
                ClearQr();
                SetState(UiState.NotConnected);
                _ = RestartTrustedDiscoveryAsync();
            });
            QrVm = qrVm;
            Raise(nameof(QrVm));
            Raise(nameof(HasQrCode));
            Raise(nameof(NoQrCode));
            Raise(nameof(ShowRefreshCode));
            Raise(nameof(ShowPairPhone));
            QrRequested?.Invoke(qrVm);
            SetState(UiState.ReadyToScan);
            _s.Log.Info($"Pairing session created for {ip.Address}:{_s.Server.ActualPort}");
        }
        catch (Exception ex)
        {
            await StopDiscoveryAsync();
            _suppressTrustedReconnect = false;
            _s.Log.Error($"PairPhone failed: {ex.Message}");
            SetError(ex.Message);
        }
        finally
        {
            _busy = false;
            Raise(nameof(IsBusy));
            if (_pendingSession is null && _activePump is null && State == UiState.Error)
            {
                _suppressTrustedReconnect = false;
                _ = StartTrustedDiscoveryAsync();
            }
        }
    }

    private async Task DisconnectAsync()
    {
        _suppressTrustedReconnect = true;
        QrDismissed?.Invoke();
        ClearQr();
        _pendingSession = null;
        await StopDiscoveryAsync();
        await _s.Connections.DisconnectAllAsync();
        SetState(UiState.NotConnected);
    }

    // ---- Stream control -------------------------------------------------------

    private void ToggleStream()
    {
        if (_activePump is null) return;
        if (IsStreamActive)
        {
            _activePump.PauseManual();
            SetState(UiState.PausedManual);
        }
        else
        {
            ResumeStream();
        }
    }

    private void ResumeStream()
    {
        if (_activePump is null) return;
        _activePump.Resume();
        _elevatedWarning = false;
        Raise(nameof(ShowElevatedCard));
        SetState(UiState.Streaming);
    }

    private void EmergencyStop()
    {
        if (_activePump is null) return;
        _activePump.EmergencyStop();
        SetState(UiState.EmergencyStopped);
        _s.Log.Info("EMERGENCY STOP — all input suspended");
    }

    // ---- Hotkeys ---------------------------------------------------------------

    public void AttachSource(HwndSource source)
    {
        _hotkeys = new GlobalHotkeyManager(source.Handle);
        source.AddHook(WndProc);
        RegisterAllHotkeys();
    }

    /// <summary>Called by settings after hotkeys change.</summary>
    public void ReRegisterHotkeys() => RegisterAllHotkeys();

    private void RegisterAllHotkeys()
    {
        if (_hotkeys is null) return;
        var failed = new List<string>();

        var showApp = HotkeyGesture.Parse(_s.Settings.HotkeyShowApp) ?? HotkeyGesture.DefaultShowApp;
        var toggle = HotkeyGesture.Parse(_s.Settings.HotkeyToggleStream) ?? HotkeyGesture.DefaultToggleStream;
        var qr = HotkeyGesture.Parse(_s.Settings.HotkeyShowQr) ?? HotkeyGesture.DefaultShowQr;
        var emergency = HotkeyGesture.Parse(_s.Settings.HotkeyEmergencyStop) ?? HotkeyGesture.DefaultEmergencyStop;

        // Remove the whole old set before registering the new set. Registering one-by-one
        // while old IDs remain active makes a valid swap (for example T ↔ Q) fail because
        // Windows still sees the other old combination as occupied.
        _hotkeys.UnregisterAll();

        Register(GlobalHotkeyManager.IdShowApp, showApp,
            () => RunOnUi(() => ShowMainWindowRequested?.Invoke()), Loc.Get("SetHkShowApp"));
        Register(GlobalHotkeyManager.IdToggleStream, toggle,
            () => RunOnUi(ToggleStream), Loc.Get("SetHkToggle"));
        Register(GlobalHotkeyManager.IdShowQr, qr,
            () => RunOnUi(() => _ = PairPhoneAsync()), Loc.Get("SetHkQr"));
        Register(GlobalHotkeyManager.IdEmergencyStop, emergency,
            () => RunOnUi(EmergencyStop), Loc.Get("SetHkEmergency"));

        HotkeyWarning = failed.Count == 0 ? "" : Loc.Format("HotkeyRegFail", string.Join(", ", failed));
        return;

        void Register(int id, HotkeyGesture gesture, Action action, string displayName)
        {
            if (_hotkeys.TryRegister(id, gesture, action))
            {
                _s.Log.Info($"Global hotkey registered: id={id}, gesture={gesture}");
                return;
            }

            failed.Add(displayName);
            _s.Log.Warn($"Global hotkey registration failed: id={id}, gesture={gesture}, win32={_hotkeys.LastRegistrationError}");
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_HOTKEY = 0x0312;
        if (msg == WM_HOTKEY && _hotkeys is not null)
        {
            handled = _hotkeys.TryHandleHotkey(wParam);
        }
        return IntPtr.Zero;
    }

    // ---- Internal helpers --------------------------------------------------------

    private void SetState(UiState state) => State = state;

    private void SetError(string message)
    {
        LastErrorText = message;
        SetState(UiState.Error);
        _s.Log.Error($"UI error state: {message}");
    }

    private void MapPumpMode(PumpMode mode)
    {
        switch (mode)
        {
            case PumpMode.Active:
                if (_activePump is not null) SetState(UiState.Streaming);
                break;
            case PumpMode.PausedManual:
                SetState(UiState.PausedManual);
                break;
            case PumpMode.PausedProtect:
                SetState(UiState.PausedProtect);
                break;
            case PumpMode.EmergencyStopped:
                SetState(UiState.EmergencyStopped);
                break;
            case PumpMode.Resync:
                SetState(UiState.Resync);
                break;
        }
    }

    private static string DescribeError(string code) => code switch
    {
        Envelope.Errors.BadPin => Loc.Get("ErrBadPin"),
        Envelope.Errors.BadToken => Loc.Get("ErrBadToken"),
        Envelope.Errors.UnknownSession or Envelope.Errors.SessionExpired => Loc.Get("ErrSessionGone"),
        Envelope.Errors.AlreadyPaired => Loc.Get("ErrAlreadyPaired"),
        Envelope.Errors.TooLarge or Envelope.Errors.Malformed => Loc.Get("ErrMalformedMsg"),
        Envelope.Errors.UnexpectedMessage => Loc.Get("ErrUnexpectedMsg"),
        _ => code,
    };

    private void OnLanguageChanged()
    {
        StatsText = _lastStats is null
            ? Loc.Get("StatsEmpty")
            : Loc.Format("StatsFmt", _lastStats.OpsApplied, _lastStats.CharsTyped, _lastStats.Backspaces, _lastStats.LastInjectMs);
        Raise(string.Empty); // refresh every computed string
    }

    private void RunOnUi(Action action) => _ui.BeginInvoke(action);

    public void PairingWindowClosed(string sessionId)
    {
        if (_pendingSession?.SessionId != sessionId) return;
        _pendingSession = null;
        _suppressTrustedReconnect = false;
        SetState(UiState.NotConnected);
        _ = RestartTrustedDiscoveryAsync();
        _s.Log.Info("Pairing window closed; trusted auto-reconnect resumed when available");
    }

    private void Navigate(string page)
    {
        CurrentPage = page switch
        {
            "settings" => SettingsVm,
            _ => this,
        };
    }

    // ---- Display-only members for the redesigned surface -------------------------
    // Pure getters over state that already exists (no new logic, no new data source).
    // They exist because the reference shows three short metric values and one status
    // capsule, while the old screen showed one long concatenated sentence.

    /// <summary>The live pairing code shown inside the home card (same object as the QR window).</summary>
    public QrViewModel? QrVm { get; private set; }

    public bool HasQrCode => QrVm is not null;

    /// <summary>Inverse of <see cref="HasQrCode"/> so the pairing action can stay on screen
    /// when no session exists yet (for example right after a disconnect).</summary>
    public bool NoQrCode => QrVm is null;

    /// <summary>Drops the display reference only; the session lifetime is owned elsewhere.</summary>
    private void ClearQr()
    {
        if (QrVm is null) return;
        QrVm = null;
        Raise(nameof(QrVm));
        Raise(nameof(HasQrCode));
        Raise(nameof(NoQrCode));
        Raise(nameof(ShowRefreshCode));
        Raise(nameof(ShowPairPhone));
    }

    /// <summary>True while a paired phone owns a live pump.</summary>
    public bool ShowSessionCard => _activePump is not null;

    public bool IsStreamingNow => State == UiState.Streaming;

    /// <summary>Pulse only while streaming, and never when the user asked for less motion.</summary>
    public bool PulseDot => State == UiState.Streaming && SystemParameters.ClientAreaAnimation;

    /// <summary>Home headline for the current state (display text only).</summary>
    public string HomeTitle => Loc.Get(State switch
    {
        UiState.Streaming => "HeroStreaming",
        UiState.PausedManual or UiState.PausedProtect or UiState.Resync or UiState.EmergencyStopped => "HeroPaused",
        _ => "HeroReady",
    });

    /// <summary>Home subtitle for the current state (display text only).</summary>
    public string HomeSub => Loc.Get(ShowSessionCard ? "SubConnected" : "SubScanPrompt");

    /// <summary>Status capsule label: "connected" while a pump exists, otherwise the pairing hint.</summary>
    public string CapsuleText => Loc.Get(ShowSessionCard ? "StatusCapsuleConnected" : "StatusCapsuleReady");

    /// <summary>Window-bar title: the app name on the home tab, the page title on settings.</summary>
    public string HeaderTitle => IsSettings ? Loc.Get("SetTitle") : "AirType";

    /// <summary>The pairing capsule only exists while no phone owns a live pump.</summary>
    public bool ShowPairActions => !ShowSessionCard;

    /// <summary>"Refresh code" once a pairing session exists.</summary>
    public bool ShowRefreshCode => ShowPairActions && HasQrCode;

    /// <summary>"Pair phone" only when there is no session yet, and never while connected.</summary>
    public bool ShowPairPhone => ShowPairActions && !HasQrCode;

    public bool StreamsPaused => State is UiState.PausedManual or UiState.PausedProtect
        or UiState.EmergencyStopped or UiState.Resync;

    /// <summary>Compact label for the action capsule (stop / resume).</summary>
    public string StreamButtonLabelShort => Loc.Get(IsStreamActive ? "BtnStopStream" : "BtnResumeStream");

    public string LatencyCellText =>
        _lastLagMs > 0 ? _lastLagMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "—";

    public string RttCellText =>
        _lastRttMs is int rtt ? rtt.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "—";

    public string CharsCellText =>
        _lastStats is null ? "—" : _lastStats.CharsTyped.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Cumulative inserted-character count used by the floating orb pulse.</summary>
    public long CharsTypedTotal => _lastStats?.CharsTyped ?? 0;

    public string OpsCellText =>
        _lastStats is null ? "—" : _lastStats.OpsApplied.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    public string BackspacesCellText =>
        _lastStats is null ? "—" : _lastStats.Backspaces.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    public string InjectCellText =>
        _lastStats is null ? "—" : _lastStats.LastInjectMs.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    public string LastMessageCellText =>
        _lastLagMs > 0 ? _lastLagMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "—";

    /// <summary>"الآن" while the last message is fresher than five seconds, otherwise the same relative text as before.</summary>
    public string LastReceiveCellText
    {
        get
        {
            var utc = _s.Connections.LastReceiveUtc;
            if (utc is not { } received) return Loc.Get("LastReceiveNever");
            return (DateTime.UtcNow - received).TotalSeconds < 5 ? Loc.Get("Now") : LastReceiveText;
        }
    }

    private void RaiseStaticCells()
    {
        Raise(nameof(LatencyCellText));
        Raise(nameof(RttCellText));
        Raise(nameof(CharsCellText));
        Raise(nameof(CharsTypedTotal));
        Raise(nameof(OpsCellText));
        Raise(nameof(BackspacesCellText));
        Raise(nameof(InjectCellText));
        Raise(nameof(LastMessageCellText));
        Raise(nameof(LastReceiveCellText));
    }

    public void Dispose()
    {
        _disposed = true;
        _clock.Stop();
        Loc.LanguageChanged -= OnLanguageChanged;
        _hotkeys?.Dispose();
    }
}

public static class ImageHelpers
{
    public static System.Windows.Media.Imaging.BitmapImage BitmapFromPng(byte[] png)
    {
        var image = new System.Windows.Media.Imaging.BitmapImage();
        using var stream = new MemoryStream(png);
        image.BeginInit();
        image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
