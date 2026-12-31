using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace OpenLEAudio;

/// <summary>One row in the device lists.</summary>
/// <remarks>
/// A record, so two rows describing the same device in the same state compare
/// equal. That is what lets the list be refreshed without replacing items that
/// have not changed, and replacing an item is what makes a list view rebuild
/// the row - visibly, if it happens on every status message.
/// </remarks>
public sealed record DeviceRow : System.ComponentModel.INotifyPropertyChanged
{
    public string Address { get; set; } = "";

    /// <summary>What the row is called, never empty.</summary>
    /// <remarks>
    /// A row carrying an empty name renders as an icon, a gap and two buttons,
    /// which reads as a broken list rather than as a device whose advertisement
    /// happened to be nameless. The address is always known - it is how the row
    /// exists at all - so it is the honest fallback, and it is applied here so
    /// no caller can forget it.
    /// </remarks>
    public string Name
    {
        get => string.IsNullOrWhiteSpace(_name) ? Address : _name;
        set => _name = value;
    }

    private string _name = "";
    public bool Paired { get; set; }
    public bool LeAudio { get; set; }
    public bool Connected { get; set; }
    public bool Streaming { get; set; }
    public bool Connecting { get; set; }
    private int _rssi;
    public int Rssi { get => _rssi; set => _rssi = value; }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public void UpdateSignal(int rssi)
    {
        if (_rssi == rssi) return;
        _rssi = rssi;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Signal)));
    }

    public void ApplyFrom(DeviceRow other)
    {
        if (_name == other._name && Paired == other.Paired && LeAudio == other.LeAudio &&
            Connected == other.Connected && Streaming == other.Streaming &&
            Connecting == other.Connecting && _rssi == other._rssi)
        {
            return;
        }
        _name = other._name;
        Paired = other.Paired;
        LeAudio = other.LeAudio;
        Connected = other.Connected;
        Streaming = other.Streaming;
        Connecting = other.Connecting;
        _rssi = other._rssi;
        NotifyAll();
    }

    public void NotifyAll() =>
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));

    /// <summary>Segoe Fluent Icons: a speaker for audio, the Bluetooth mark otherwise.</summary>
    public string Glyph => LeAudio ? "\uE767" : "\uE702";

    public string Detail => Connecting
        ? Loc.T("device.connecting")
        : Connected
            ? (Streaming ? Loc.T("device.connected_playing") : Loc.T("device.connected"))
            : Paired ? Loc.T("device.paired") : LeAudio ? "LE Audio" : "Bluetooth LE";

    public string Badge => Streaming ? Loc.T("device.playing") : Loc.T("device.connected");

    public Visibility BadgeVisibility => Connected ? Visibility.Visible : Visibility.Collapsed;

    public string Signal => Rssi == 0 ? "" : $"{Rssi} dBm";

    /// <summary>
    /// A known device is connected; an unknown one is paired. Saying "Connect"
    /// for something that will run a full key exchange loses the user's trust.
    /// </summary>
    public string ActionLabel => Connected ? Loc.T("device.disconnect") : Connecting ? Loc.T("device.cancel") : Paired ? Loc.T("device.connect") : Loc.T("device.pair");
    public bool CanUnpair => !Connected && !Connecting;
    public string UnpairLabel => Loc.T("devices.unpair");
    public string StarGlyph => FavoriteDevices.Contains(Address) ? "★" : "☆";
    public string StarHint => Loc.T("device.star_hint");
    public void RefreshStar() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(StarGlyph)));


    public DeviceRow With(
        string? name = null,
        bool? leAudio = null,
        bool? connected = null,
        bool? streaming = null,
        bool? connecting = null,
        bool? paired = null,
        int? rssi = null) => new()
    {
        Address = Address,
        Name = name ?? Name,
        LeAudio = leAudio ?? LeAudio,
        Paired = paired ?? Paired,
        Rssi = rssi ?? Rssi,
        Connected = connected ?? Connected,
        Streaming = streaming ?? Streaming,
        Connecting = connecting ?? Connecting,
    };
}

public sealed record AdapterChoice(string Name, string InstanceId, string HardwareId,
    string Service, string Driver, bool Supported)
{
    /// <summary>
    /// The label in the adapter menu, saying outright when the driver package
    /// has never heard of this one.
    /// </summary>
    public override string ToString() => Supported
        ? $"{Name}  ·  {HardwareId}"
        : $"{Name}  ·  {HardwareId}  ·  {Loc.T("setup.not_listed")}";
}

public sealed partial class MainWindow : Window
{
    private readonly DispatcherQueue _ui;
    private readonly ObservableCollection<DeviceRow> _paired = new();
    private readonly ObservableCollection<DeviceRow> _found = new();
    private readonly Dictionary<string, string> _discoveredNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingReconnectMarkers = new();
    private readonly object _logGate = new();
    private readonly StringBuilder _pendingLog = new();
    private readonly Queue<string> _logLines = new();
    private int _logCharCount;
    private bool _logDirty;
    private readonly Queue<LinkHealthSample> _healthSamples = new();
    private readonly DispatcherQueueTimer _logFlushTimer;
    private DispatcherQueueTimer? _setupRefreshTimer;
    private bool _detectingAdapters;
    private bool _environmentCheckPending;
    private Dictionary<string, string>? _setupBindings;
    private AgentClient? _agent;
    private bool _followLog = true;

    /// Whether the bass / mid / treble breakdown is written inside the playing line.
    ///
    /// Only that part. The line itself - frame count, channel levels, delivered
    /// counts, signal, loss - stays either way: it is how anyone sees that the
    /// stream is still alive, and hiding the whole thing made a working stream
    /// look like a stopped one. The three band numbers are the part that is only
    /// interesting while judging how a stream sounds.
    private bool _levelLogEnabled = true;
    private string _debugMode = "off";
    private bool _fillingDebugModes;
    private readonly Dictionary<int, (long Lost, long Unacked, long Flushed, long Retries)> _prevRadioCounters = new();
    private long _lastStreamingFrames;
    private bool _radioHealthSeeded;

    /// How often the playing line is allowed to reach the log.
    ///
    /// The measurement behind it keeps running at full rate; this throttles the
    /// writing alone, so the log stays readable during a long listen without
    /// costing any of the numbers at the bottom of the window.
    private TimeSpan _playingEvery = TimeSpan.Zero;
    private DateTimeOffset _lastPlayingLine = DateTimeOffset.MinValue;
    private bool _programmaticLogScroll;

    /// Whether the settings banner currently belongs to a reconnect in progress,
    /// so closing it again does not wipe a message somebody else put there.
    private bool _reconnectNoticeOwned;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _runInBackground;
    private bool _exitRequested;
    private bool _quitting;
    private bool _startupReconnectEnabled = true;

    /// The last set of environment problems, so identical ones are not re-logged.
    private string _lastEnvironment = "";

    /// The headphones to reach for first, by address, or empty for "whichever".
    ///
    /// This setting existed with a text box in front of it and nothing at all
    /// behind it: it saved, it survived restarts, and no code ever read it. With
    /// two paired headsets, startup reconnect took whichever the scan happened
    /// to report first - so the answer changed from one boot to the next and
    /// looked like the setting being ignored, which it was.
    private string _preferredDevice = "";
    private DispatcherQueueTimer? _startupReconnectTimer;
    private DateTimeOffset _startupReconnectUntil;
    private bool _startupReconnectActive;
    private bool _pairedStatusReady;

    // TextBlock stores UTF-16. Half a million characters plus its string is
    // approximately one MiB of retained console history, regardless of how
    // long the app stays open.
    private const int MaxLogCharacters = 512 * 1024;
    private const int MaxNormalLogLines = 500;
    private const int MaxDiagLogLines = 2500;
    private const int MaxFullHciLogLines = 2500;
    private sealed record LinkHealthSample(DateTimeOffset Time, long Sent, long Failed);

    /// The union of a device's PAC records: everything it will accept.
    private sealed record DeviceEnvelope(
        IReadOnlyList<int> Rates,
        IReadOnlyList<double> FrameMs,
        int? OctetsMin,
        int? OctetsMax);

    /// How a chosen value stands against what the device published.
    private enum Fit
    {
        /// The device listed it. It will work.
        Supported,
        /// Within LC3, but this device never offered it. It may be refused.
        Doubtful,
        /// The device published a range and this is outside it, or LC3 does not
        /// define it at all. It will be refused.
        Refused,
    }

    // UI state lives here, not read back out of controls. Reading a control from
    // the agent's reader thread throws, and an exception there kills the reader
    // loop - which looks exactly like a stack that stopped talking: an empty
    // list, a spinner that never stops, and a toggle that does nothing.
    private MediaBridge? _mediaBridge;
    private TextBlock? _activeConfiguration;
    private string _activeConfigurationText = "—";
    private bool _adapterOn;
    private string? _connectedAddress;
    private bool _disconnecting;
    private bool _suppressToggle;

    /// Battery percentages as the device last published them, in its own order.
    private List<int> _batteryLevels = new();

    /// What the connected headphones said they can decode.
    ///
    /// Null when nothing is connected, which is a real state and not a missing
    /// value: with no device to ask, no codec setting can be called wrong.
    private DeviceEnvelope? _capabilities;
    private JsonElement? _deviceInfo;
    private bool _confirmationOpen;
    private string _qosLimits = "";
    private int? _qosMinDelayUs;
    private int? _qosMaxDelayUs;
    private int? _qosMaxTransportMs;
    private string _radioPowerText = "";
    private string _preflightText = "";
    private TextBlock? _radioPowerStatus;
    private TextBlock? _preflightStatus;

    private sealed record ActiveCisSnapshot(
        int Handle, int AseId, string Side, string? PhyTx, string? PhyRx,
        double? TransportLatencyMs, int? Ft, int? Nse, int? Bn, int? MaxPdu, double? IsoIntervalMs);

    private sealed record ActiveAclSnapshot(
        string RequestedPhy, string? TxPhy, string? RxPhy, bool PhyMatched,
        double? IntervalMs, int? Latency, int? TimeoutMs,
        int ConfiguredLinkTimeoutS, int ConfiguredIdleLinkLatency, bool MultipointYieldEnabled);

    private sealed record ActiveStreamSnapshot(
        string Preset, string AudioContext, string AudioMode, string PlaybackSource,
        string MicrophoneMode, string MicrophoneQuality, string MicrophoneTarget, string IdleTimeoutMin,
        int RateHz, double FrameMs, int Octets, string RequestedPhy, string? ActualPhy, bool PhyMatched,
        int Retransmissions, int MaxLatencyMs, double? ActualTransportLatencyMs, double PresentationDelayMs,
        int? Ft, int? Nse, int? Bn, int? MaxPdu, double? IsoIntervalMs, string Packing, int CisCount,
        IReadOnlyList<ActiveCisSnapshot> Cis);

    private sealed record ActiveStateSnapshot(
        bool AdapterOn, string? CommandStyle, bool Connected, string? Address,
        ActiveAclSnapshot? Acl, ActiveStreamSnapshot? Stream);

    private sealed record SettingRowVisual(
        Border RowBorder, FrameworkElement Control, TextBlock Marker, TextBlock StateNote, bool IsPresetCard = false);

    private ActiveStateSnapshot? _activeState;
    private readonly Dictionary<string, SettingRowVisual> _settingRows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unappliedKeys = new(StringComparer.Ordinal);
    private bool _unappliedBannerOwned;

    private static readonly SolidColorBrush UnappliedBorderBrush = new(Windows.UI.Color.FromArgb(255, 232, 72, 85));
    private static readonly SolidColorBrush UnappliedBackgroundBrush = new(Windows.UI.Color.FromArgb(22, 232, 72, 85));
    private static readonly SolidColorBrush DisabledRowBackgroundBrush = new(Windows.UI.Color.FromArgb(14, 148, 163, 184));
    private static readonly SolidColorBrush PresetGovernedBackgroundBrush = new(Windows.UI.Color.FromArgb(14, 148, 163, 184));
    private static readonly SolidColorBrush PresetGovernedBorderBrush = new(Windows.UI.Color.FromArgb(72, 148, 163, 184));
    private static readonly SolidColorBrush TransparentBrush = new(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    /// When the current connection was established, for the uptime display.
    private DateTimeOffset? _connectedSince;

    /// Ticks the uptime label. Nothing else needs a clock, so it runs only
    /// while something is connected.
    private DispatcherQueueTimer? _uptimeTimer;

    /// Set while a reconnect is in flight, so the disconnect that starts it
    /// knows to connect again rather than simply stopping.
    private string? _reconnectTo;

    /// True while controls are being filled in from stored values.
    ///
    /// Setting a control's value raises the same event as a person changing it,
    /// so without this every refresh saves everything back - and a value edited
    /// a moment earlier gets overwritten by the one the page was built with.
    /// That is the "it reverts by itself" behaviour.
    private bool _populating;

    /// The keys currently on the page, so it is rebuilt only when they change.
    private string _settingsShape = "";
    private readonly List<FrameworkElement> _advancedSettingElements = new();
    private ScrollViewer? _settingsStatistics;
    private static bool IsAdvancedSetting(string key) => key is
        "idle_link_latency" or "audio_context" or "gain";

    private void AdvancedSettingsChanged(object sender, RoutedEventArgs e)
    {
        var visibility = AdvancedSettingsButton?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        foreach (var element in _advancedSettingElements) element.Visibility = visibility;
    }

    private void SettingsStatisticsChanged(object sender, RoutedEventArgs e)
    {
        if (_settingsStatistics is not null)
            _settingsStatistics.Visibility = SettingsStatisticsButton?.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
    private bool _customPreset;
    private ComboBox? _presetBox;
    private readonly List<FrameworkElement> _settingCards = new();
    private readonly Dictionary<FrameworkElement, int> _settingCardPanels = new();
    private int _settingsPanelColumns = -1;

    private static readonly HashSet<string> PresetControlledKeys = new(StringComparer.Ordinal)
    {
        "rate_hz", "frame_ms", "octets", "phy", "retransmissions",
        "max_latency_ms", "presentation_delay_ms",
    };

    /// Marks a control that cannot share a row with its own label.
    private const string NeedsFullWidth = "wide";

    /// The "saved" label beside each control, by setting key.
    private readonly Dictionary<string, TextBlock> _savedMarkers = new();

    /// The capability warning under each codec control, by setting key.
    private readonly Dictionary<string, TextBlock> _codecNotes = new();

    /// The values a headset is entitled to refuse, and therefore the only ones
    /// worth judging against what it published.
    private static readonly HashSet<string> CodecJudgedKeys = new(StringComparer.Ordinal)
    {
        "rate_hz", "frame_ms", "octets",
    };

    /// The last value seen for each judged key, so a warning can be refreshed
    /// when capabilities arrive after the page was built.
    private readonly Dictionary<string, string> _codecValues = new();

    /// Every setting's current value, for the estimates that need more than one.
    ///
    /// Airtime is a property of the whole configuration - the bitrate matters
    /// less at 10 ms frames than at 7.5, and not at all if the stream is mono -
    /// so a per-setting estimate cannot be made from that setting alone.
    private readonly Dictionary<string, string> _settingValues = new(StringComparer.Ordinal);

    public MainWindow(Task<AgentClient>? startingAgent = null)
    {
        InitializeComponent();
        var appIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(appIconPath))
        {
            AppWindow.SetIcon(appIconPath);
        }
        _ui = DispatcherQueue.GetForCurrentThread();
        // Set runtime defaults only after every named XAML element exists.
        // Setting IsOn in XAML raises Toggled while later elements such as the
        // log ScrollViewer are still null and used to crash the whole startup.
        FollowLogSwitch.IsOn = true;
        LevelLogSwitch.IsOn = true;
        FillPlayingRates();
        FillDebugModes();
        _logFlushTimer = _ui.CreateTimer();
        _logFlushTimer.Interval = TimeSpan.FromMilliseconds(250);
        _logFlushTimer.IsRepeating = true;
        _logFlushTimer.Tick += (_, _) => FlushQueuedLog();
        _logFlushTimer.Start();
        _setupRefreshTimer = _ui.CreateTimer();
        _setupRefreshTimer.Interval = TimeSpan.FromSeconds(3);
        _setupRefreshTimer.IsRepeating = true;
        _setupRefreshTimer.Tick += async (_, _) =>
        {
            if (AppWindow.IsVisible && SetupPage.Visibility == Visibility.Visible)
                await RefreshSetupAsync();
        };
        Activated += async (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated &&
                SetupPage.Visibility == Visibility.Visible) await RefreshSetupAsync();
        };
        PairedList.ItemsSource = _paired;
        DeviceList.ItemsSource = _found;
        Nav.Loaded += (_, _) => Loc.Apply(Nav);
        SettingsHost.SizeChanged += SettingsHostSizeChanged;
        AboutDetailsGrid.SizeChanged += AboutDetailsGridSizeChanged;
        AboutMappingGrid.SizeChanged += AboutMappingGridSizeChanged;
        AboutTimingGrid.SizeChanged += AboutTimingGridSizeChanged;

        StartControllerBridge();
        ConfigureTray();
        InstallSessionEndHook();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _agent?.Dispose();
        AppWindow.Closing += OnAppWindowClosing;

        Closed += (_, _) =>
        {
            _logFlushTimer.Stop();
            _setupRefreshTimer?.Stop();
            _mediaBridge?.Dispose();
            _agent?.Dispose();
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
        };

        try
        {
            // App starts the process before XAML construction. Waiting here is
            // normally free because WinUI resource loading and tray setup have
            // overlapped the process/CLR startup; the fallback keeps direct
            // construction usable in designers and tests.
            _agent = startingAgent?.GetAwaiter().GetResult() ?? AgentClient.Start();
            _agent.EventReceived += OnAgentEventOffThread;
            _agent.Trouble += Log;
            _agent.BeginReading();
        }
        catch (Exception e)
        {
            Log(e.Message);
            _ui.TryEnqueue(() =>
            {
                AdapterDetail.Text = Loc.T("status.core_failed");
                ScanStatus.Text = Loc.T("status.unavailable");
            });
        }
    }

    // ------------------------------------------------------------ dispatching

    /// <summary>
    /// The single crossing point between the reader thread and the UI.
    /// </summary>
    /// <remarks>
    /// Everything downstream of here runs on the dispatcher, so no handler has
    /// to remember which thread it is on. The try/catch is not defensive
    /// decoration: without it, one malformed field silently stops every future
    /// event from arriving.
    /// </remarks>
    private void OnAgentEventOffThread(JsonElement message) =>
        _ui.TryEnqueue(() =>
        {
            try
            {
                OnAgentEvent(message);
            }
            catch (Exception e)
            {
                Append($"UI ERROR: {e.Message}");
            }
        });

    private void Log(string text)
    {
        lock (_logGate)
        {
            _pendingLog.AppendLine(text);
        }
    }

    public void StartHidden()
    {
        if (_trayIcon is not null) _trayIcon.Visible = true;
        AppWindow.Hide();
    }

    /// <summary>On launch, connects an authorized saved headset. The timer retries
    /// while initialization is pending; user actions cancel it.</summary>
    public void BeginStartupReconnect()
    {
        _startupReconnectTimer?.Stop();
        _startupReconnectActive = true;
        _startupReconnectUntil = DateTimeOffset.UtcNow.AddMinutes(3);
        _startupReconnectTimer = _ui.CreateTimer();
        _startupReconnectTimer.Interval = TimeSpan.FromSeconds(5);
        _startupReconnectTimer.IsRepeating = true;
        _startupReconnectTimer.Tick += (_, _) => StartupReconnectTick();
        _startupReconnectTimer.Start();
        StartupReconnectTick();
    }

    private void StartupReconnectTick()
    {
        if (!_startupReconnectEnabled || _connectedAddress is not null ||
            DateTimeOffset.UtcNow >= _startupReconnectUntil)
        {
            _startupReconnectTimer?.Stop();
            _startupReconnectActive = false;
            return;
        }
        if (!_adapterOn || !_pairedStatusReady || Busy.IsActive) return;

        // Prefer the selected saved headset. Automatic connections only use
        // devices explicitly authorized with a star.
        var candidate = SelectStartupCandidate(_paired, _preferredDevice, FavoriteDevices.Contains);

        if (candidate is not null)
        {
            Busy.IsActive = true;
            Update(candidate.Address, row => row.With(connecting: true));
            Send("connect", new() { ["address"] = candidate.Address });
            return;
        }

        StopStartupReconnect();
        StartScan();
    }

    private void ConfigureTray()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("tray.open"), null, (_, _) => ShowFromTray());
        menu.Items.Add(Loc.T("tray.exit"), null, (_, _) => ExitFromTray());
        var trayIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        var trayIcon = File.Exists(trayIconPath)
            ? new System.Drawing.Icon(trayIconPath)
            : System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)
              ?? System.Drawing.SystemIcons.Application;
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "OpenLEAudio 7 (v7.2.0)",
            Icon = trayIcon,
            ContextMenuStrip = menu,
            Visible = false,
        };
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowFromTray();
        };
    }

    private void RefreshTrayLanguage()
    {
        if (_trayIcon?.ContextMenuStrip is not { Items.Count: >= 2 } menu) return;
        menu.Items[0].Text = Loc.T("tray.open");
        menu.Items[1].Text = Loc.T("tray.exit");
    }

    private void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (!_exitRequested && _runInBackground)
        {
            args.Cancel = true;
            StartHidden();
        }
    }

    private void ShowFromTray() => _ui.TryEnqueue(() =>
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        AppWindow.Show();
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter &&
            presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        Activate();
        if (_trayIcon is not null) _trayIcon.Visible = false;
        FlushQueuedLog(forceRender: true);
    });

    /// <summary>Shows the existing window when the executable is launched again.</summary>
    internal void ShowFromExternalLaunch() => ShowFromTray();

    private void ExitFromTray() => _ui.TryEnqueue(() =>
    {
        _exitRequested = true;
        if (_trayIcon is not null) _trayIcon.Visible = false;
        Close();
    });

    private async void QuitAppClicked(object sender, RoutedEventArgs e)
    {
        if (_quitting || _confirmationOpen) return;
        _confirmationOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = Loc.T("app.disconnect_quit_confirm_title"),
                Content = Loc.T("app.disconnect_quit_confirm_body"),
                PrimaryButtonText = Loc.T("app.disconnect_quit_confirm_yes"),
                CloseButtonText = Loc.T("app.disconnect_quit_confirm_cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }
        finally
        {
            _confirmationOpen = false;
        }

        await DisconnectAndQuitAsync();
    }

    /// <summary>
    /// Disconnects any active headphones, shuts down the Bluetooth/audio core,
    /// removes the tray icon, and exits completely even when background mode is enabled.
    /// </summary>
    private async Task DisconnectAndQuitAsync()
    {
        if (_quitting) return;
        _quitting = true;

        _exitRequested = true;
        _startupReconnectTimer?.Stop();
        QuitAppButton.IsEnabled = false;
        ScanStatus.Text = Loc.T("status.turning_off");

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
        }

        var agent = _agent;
        _agent = null;
        if (agent is not null)
        {
            await Task.Run(() => agent.Dispose());
        }

        Close();
    }

    private static void SetStartupEnabled(bool enabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string valueName = "OpenLEAudio";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(path);
        foreach (var legacy in new[] { "OpenLEAudio2", "OpenLEAudio3", "OpenLEAudio4", "OpenLEAudio5", "OpenLEAudio6" })
            key.DeleteValue(legacy, throwOnMissingValue: false);
        if (enabled)
        {
            key.SetValue(valueName, $"\"{Environment.ProcessPath}\" --background");
        }
        else
        {
            key.DeleteValue(valueName, throwOnMissingValue: false);
        }
    }

    private int CurrentMaxLogLines() => _debugMode switch
    {
        "off" => MaxNormalLogLines,
        "diagnostics" => MaxDiagLogLines,
        _ => MaxFullHciLogLines,
    };

    private void TrimLogBuffer()
    {
        var maxLines = CurrentMaxLogLines();
        while (_logLines.Count > maxLines || (_logCharCount > MaxLogCharacters && _logLines.Count > 1))
        {
            var removed = _logLines.Dequeue();
            _logCharCount -= removed.Length + Environment.NewLine.Length;
        }
        if (_logCharCount < 0) _logCharCount = 0;
    }

    private void EnqueueLogLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var start = 0;
        while (start <= text.Length)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl;
            if (end > start && text[end - 1] == '\r') end--;
            var line = text[start..end];
            _logLines.Enqueue(line);
            _logCharCount += line.Length + Environment.NewLine.Length;
            if (nl < 0) break;
            start = nl + 1;
        }
        TrimLogBuffer();
        _logDirty = true;
    }

    private void DrainPendingLog()
    {
        string text;
        lock (_logGate)
        {
            if (_pendingLog.Length == 0)
            {
                return;
            }
            text = _pendingLog.ToString();
            _pendingLog.Clear();
        }

        EnqueueLogLines(text.TrimEnd('\r', '\n'));
    }

    private void FlushQueuedLog(bool forceRender = false)
    {
        DrainPendingLog();
        if (!_logDirty) return;

        // Skip expensive DirectWrite text layout whenever the log is not on screen
        // (window minimized to tray, user on another tab, or Activity collapsed).
        if (!forceRender && (!AppWindow.IsVisible || DevicesPage.Visibility != Visibility.Visible || (LogExpander is not null && !LogExpander.IsExpanded)))
        {
            return;
        }

        _logDirty = false;
        LogText.Text = string.Join(Environment.NewLine, _logLines);

        if (_followLog)
        {
            ScrollLogToBottom();
        }
    }

    /// <summary>Appends to the log ring buffer. UI thread only; rendered in 250 ms batches.</summary>
    /// <remarks>
    /// Follows the newest line only while the view is already at the bottom.
    /// Scrolling up is how someone reads what just went wrong, and yanking them
    /// back down every time a frame counter ticks makes the log unreadable
    /// exactly when it matters.
    /// </remarks>
    private void Append(string text)
    {
        EnqueueLogLines(text);
    }

    private void LogExpanderExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        FlushQueuedLog(forceRender: true);
    }

    private void ScrollLogToBottom()
    {
        _programmaticLogScroll = true;
        LogScroller.ChangeView(null, LogScroller.ExtentHeight, null, true);
        _programmaticLogScroll = false;
    }

    private void LogViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_programmaticLogScroll || e.IsIntermediate)
        {
            return;
        }

        const double Slack = 24.0;
        var atBottom = LogScroller.VerticalOffset >= LogScroller.ScrollableHeight - Slack;
        if (!atBottom && _followLog)
        {
            _followLog = false;
            FollowLogSwitch.IsOn = false;
        }
    }

    private void LevelLogToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle)
        {
            return;
        }

        _levelLogEnabled = toggle.IsOn;

        // A log that suddenly stops producing lines looks like the stream
        // stopping. Say which it is.
        Append(Loc.T(_levelLogEnabled ? "log.levels_on" : "log.levels_off"));
    }

    /// <summary>The choices for how often the playing line is written.</summary>
    /// <remarks>
    /// Seconds, with zero meaning "every one". Kept as a tag rather than parsed
    /// back out of the label so translating the labels cannot change behaviour.
    /// </remarks>
    private static readonly (string Key, int Seconds)[] PlayingRates =
    {
        ("console.rate_every", 0),
        ("console.rate_1s", 1),
        ("console.rate_2s", 2),
        ("console.rate_5s", 5),
        ("console.rate_15s", 15),
    };

    private void FillPlayingRates()
    {
        PlayingRateBox.Items.Clear();
        foreach (var (key, seconds) in PlayingRates)
        {
            PlayingRateBox.Items.Add(new ComboBoxItem { Content = Loc.T(key), Tag = seconds });
        }
        PlayingRateBox.SelectedIndex = 0;
    }

    private void PlayingRateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlayingRateBox?.SelectedItem is ComboBoxItem { Tag: int seconds })
        {
            _playingEvery = TimeSpan.FromSeconds(seconds);
        }
    }

    private void FollowLogToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || LogScroller is null) return;
        _followLog = toggle.IsOn;
        if (_followLog)
        {
            ScrollLogToBottom();
        }
    }

    private void ScrollLogBottomClicked(object sender, RoutedEventArgs e)
    {
        // Only what the button says. It used to switch the band levels back on
        // as well, which quietly undid a choice the user had just made.
        FollowLogSwitch.IsOn = true;
        _followLog = true;
        ScrollLogToBottom();
    }

    private static readonly (string Key, string Tag)[] DebugModes =
    {
        ("log.debug_mode_off", "off"),
        ("log.debug_mode_diag", "diagnostics"),
        ("log.debug_mode_full", "full"),
    };

    private void FillDebugModes()
    {
        if (DebugModeBox is null) return;
        _fillingDebugModes = true;
        try
        {
            DebugModeBox.Items.Clear();
            var selectIdx = 0;
            for (var i = 0; i < DebugModes.Length; i++)
            {
                var (key, tag) = DebugModes[i];
                DebugModeBox.Items.Add(new ComboBoxItem { Content = Loc.T(key), Tag = tag });
                if (tag == _debugMode) selectIdx = i;
            }
            DebugModeBox.SelectedIndex = selectIdx;
        }
        finally
        {
            _fillingDebugModes = false;
        }
    }

    private void DebugModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingDebugModes || LogText is null) return;
        if (DebugModeBox?.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        if (mode == _debugMode) return;
        _debugMode = mode;
        _prevRadioCounters.Clear();
        if (CopyLast500Button is not null)
            CopyLast500Button.Visibility = mode == "off" ? Visibility.Collapsed : Visibility.Visible;
        TrimLogBuffer();
        _logDirty = true;
        Send("debug", new() { ["level"] = mode });

        var msgKey = mode switch
        {
            "diagnostics" => "log.debug_diag_enabled",
            "full" => "log.debug_enabled",
            _ => "log.debug_disabled",
        };
        Append(Loc.T(msgKey));
        FlushQueuedLog();
    }

    private void PageChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;

        SetupPage.Visibility = tag == "setup" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPage.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        LanguagePage.Visibility = tag == "language" ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "setup")
        {
            _setupRefreshTimer?.Start();
            _ = RefreshSetupAsync();
        }
        else _setupRefreshTimer?.Stop();

        if (tag == "devices")
        {
            FlushQueuedLog(forceRender: true);
        }

        if (tag is "settings" or "language")
        {
            Send("settings");
        }
    }

    private async void Send(string command, Dictionary<string, object?>? arguments = null) =>
        await TrySend(command, arguments);

    private async Task<bool> TrySend(string command, Dictionary<string, object?>? arguments = null)
    {
        if (_agent is null)
        {
            return false;
        }

        try
        {
            await _agent.SendAsync(command, arguments);
            return true;
        }
        catch (Exception e) when (e is System.IO.IOException or ObjectDisposedException or InvalidOperationException)
        {
            // A dead agent must never leave the UI looking busy forever. This is
            // also the one place every fire-and-forget command is observed, so a
            // broken pipe becomes a visible error rather than an unobserved Task.
            Busy.IsActive = false;
            ScanStatus.Text = Loc.T("status.core_unavailable");
            Append($"Command '{command}' could not be sent: {e.Message}");
            return false;
        }
    }

    private async void DetectAdaptersClicked(object sender, RoutedEventArgs e) => await RefreshSetupAsync();

    private void CheckDependenciesClicked(object sender, RoutedEventArgs e) => ShowDependencies();

    /// <summary>One runtime OpenLEAudio needs, and whether it is there.</summary>
    private sealed record Dependency(string Name, bool Present, string Detail);

    /// <summary>
    /// What the application needs from Windows before it can do anything.
    /// </summary>
    /// <remarks>
    /// Checked by looking for the files and packages themselves rather than
    /// through an installer's registry keys. A repair or a partial uninstall can
    /// leave the keys behind after the payload has gone, and a check that
    /// believes them reports everything as fine while the application refuses to
    /// start.
    ///
    /// The Visual C++ runtime is the one worth naming: nothing else in the chain
    /// installs it, and without it the process exits before the first window
    /// exists - no crash dialog, no log, nothing to go on.
    /// </remarks>
    private static List<Dependency> CheckDependencies()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);

        var vcFiles = new[] { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll" };
        var missingVc = vcFiles.Where(name => !File.Exists(Path.Combine(system, name))).ToList();

        // This code is running, so the two runtimes that host it are present by
        // definition. Saying so is still worth a line: someone reading this
        // panel wants to know the whole list is accounted for, not to be left
        // wondering which entries were skipped.
        return new List<Dependency>
        {
            new(".NET 8 Desktop Runtime", true,
                System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription),
            new("Windows App Runtime 1.8", true, "loaded"),
            new("Visual C++ 2015-2022 Redistributable", missingVc.Count == 0,
                missingVc.Count == 0 ? "installed" : $"missing: {string.Join(", ", missingVc)}"),
        };
    }

    private void ShowDependencies()
    {
        var dependencies = CheckDependencies();
        DependencyList.Children.Clear();

        foreach (var dependency in dependencies)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
            };
            row.Children.Add(new FontIcon
            {
                Glyph = dependency.Present ? "\uE73E" : "\uEA39",
                FontSize = 13,
                Foreground = Brush(dependency.Present
                    ? "SystemFillColorSuccessBrush"
                    : "SystemFillColorCriticalBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock
            {
                Text = $"{dependency.Name} - {dependency.Detail}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            DependencyList.Children.Add(row);
        }

        InstallDependenciesButton.IsEnabled = dependencies.Any(item => !item.Present);
        MarkSetupAction(InstallDependenciesButton, InstallDependenciesButton.IsEnabled);
    }

    private async Task RefreshSetupAsync()
    {
        if (_detectingAdapters || _exitRequested) return;
        ShowDependencies();
        await DetectAdaptersAsync();
        if (!_environmentCheckPending && _agent is not null && !_exitRequested)
        {
            _environmentCheckPending = true;
            if (!await TrySend("check")) _environmentCheckPending = false;
        }
    }

    private static void MarkSetupAction(Button button, bool pending)
    {
        if (pending)
        {
            button.BorderBrush = Brush("SystemFillColorCriticalBrush");
            button.Foreground = Brush("SystemFillColorCriticalBrush");
            button.BorderThickness = new Thickness(2);
        }
        else
        {
            button.ClearValue(Control.BorderBrushProperty);
            button.ClearValue(Control.ForegroundProperty);
            button.ClearValue(Control.BorderThicknessProperty);
        }
    }

    private void RequireSetupRestart()
    {
        SetupRestartNotice.IsOpen = true;
        SetupRestartNotice.Message = Loc.T("setup.restart_needed");
        SetupRestartButton.Content = SetupRestartStepButton.Content = Loc.T("setup.restart_now");
        MarkSetupAction(SetupRestartButton, true);
        MarkSetupAction(SetupRestartStepButton, true);
    }

    private void SetupRestartClicked(object sender, RoutedEventArgs e) => RestartApplication();

    private async Task DetectAdaptersAsync()
    {
        if (_detectingAdapters) return;
        _detectingAdapters = true;
        var selectedId = (SetupAdapterBox.SelectedItem as AdapterChoice)?.InstanceId;
        try
        {
            var root = FindProjectRoot() ?? throw new DirectoryNotFoundException(Loc.T("setup.files_missing"));
            var infPath = Path.Combine(root, "driver", "olea_winusb.inf");
            var supportedIds = Regex.Matches(File.ReadAllText(infPath),
                    @"USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}", RegexOptions.IgnoreCase)
                .Select(match => match.Value.ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (supportedIds.Length == 0) throw new InvalidDataException("The INF contains no supported adapter hardware IDs.");

            // SetupAPI enumerates the actual present PnP nodes. It deliberately
            // does not filter by class: our INF changes Bluetooth -> USBDevice.
            // This also avoids different Get-PnpDevice results between Windows
            // PowerShell 5.1 and PowerShell 7.
            var adapters = await Task.Run(() => EnumerateSupportedAdapters(supportedIds));

            // Supported ones first, so the menu opens on something usable even
            // when a second radio is present.
            adapters = adapters
                .OrderByDescending(adapter => adapter.Supported)
                .ThenBy(adapter => adapter.Name)
                .ToList();

            if (_exitRequested) return;
            var bindings = adapters.ToDictionary(item => item.InstanceId, item => item.Service,
                StringComparer.OrdinalIgnoreCase);
            if (_setupBindings is not null && bindings.Any(pair =>
                    _setupBindings.TryGetValue(pair.Key, out var previous) &&
                    !string.Equals(previous, pair.Value, StringComparison.OrdinalIgnoreCase)))
                RequireSetupRestart();
            // Retain known bindings across the brief disappearance during a driver switch.
            _setupBindings ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in bindings) _setupBindings[pair.Key] = pair.Value;
            if (SetupAdapterBox.ItemsSource is not List<AdapterChoice> previousAdapters ||
                !previousAdapters.SequenceEqual(adapters))
            {
                SetupAdapterBox.ItemsSource = adapters;
                SetupAdapterBox.SelectedItem = adapters.FirstOrDefault(item =>
                    string.Equals(item.InstanceId, selectedId, StringComparison.OrdinalIgnoreCase))
                    ?? adapters.FirstOrDefault();
            }

            // A supported adapter that is simply not there is the one failure
            // on this page with no error message of its own: the menu just
            // stays empty, which reads as the page still loading. Say it, and
            // mark the control that has nothing in it.
            var none = adapters.Count == 0;
            SetupAdapterBox.BorderBrush = none
                ? Brush("SystemFillColorCriticalBrush")
                : Brush("ControlStrokeColorDefaultBrush");
            SetupAdapterBox.BorderThickness = new Thickness(none ? 2 : 1);
            SetupAdapterDetails.Foreground = none
                ? Brush("SystemFillColorCriticalBrush")
                : Brush("TextFillColorSecondaryBrush");
            if (!none) SetupAdapterChanged(SetupAdapterBox, null!);
            if (none)
            {
                SetupAdapterDetails.Text = Loc.T("setup.none");
                SetupBindButton.IsEnabled = false;
                MarkSetupAction(SetupBindButton, false);
                SetupAdapterStatus.Text = Loc.T("setup.none");
                SetupAdapterStatus.Visibility = Visibility.Visible;
            }
        }
        catch (Exception error)
        {
            SetupAdapterDetails.Text = Loc.T("setup.detect_error", error.Message);
        }
        finally
        {
            _detectingAdapters = false;
        }
    }

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfAllClasses = 0x00000004;
    private const uint SpdrpDeviceDesc = 0x00000000;
    private const uint SpdrpCompatibleIds = 0x00000002;
    private const uint SpdrpService = 0x00000004;
    private const uint SpdrpFriendlyName = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public nint Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevs(nint classGuid, string? enumerator,
        nint parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(nint set, uint index, ref SpDevinfoData data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInstanceId(nint set, ref SpDevinfoData data,
        StringBuilder instanceId, int size, out int required);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryProperty(nint set, ref SpDevinfoData data,
        uint property, out uint type, byte[] buffer, uint size, out uint required);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint set);

    private static List<AdapterChoice> EnumerateSupportedAdapters(string[] supportedIds)
    {
        var result = new List<AdapterChoice>();
        var set = SetupDiGetClassDevs(0, null, 0, DigcfPresent | DigcfAllClasses);
        if (set == -1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new SpDevinfoData { Size = (uint)Marshal.SizeOf<SpDevinfoData>() };
                if (!SetupDiEnumDeviceInfo(set, index, ref data))
                {
                    if (Marshal.GetLastWin32Error() == 259) break; // ERROR_NO_MORE_ITEMS
                    continue;
                }
                var instanceBuffer = new StringBuilder(512);
                if (!SetupDiGetDeviceInstanceId(set, ref data, instanceBuffer,
                        instanceBuffer.Capacity, out _)) continue;
                var instance = instanceBuffer.ToString();
                var hardwareId = supportedIds.FirstOrDefault(id =>
                    instance.StartsWith(id, StringComparison.OrdinalIgnoreCase));

                // Not in the INF, but still worth listing if it is a Bluetooth
                // controller. Leaving those out meant somebody with a different
                // dongle saw an empty menu and no way to tell "the adapter is
                // not plugged in" from "the adapter is here and this program
                // has never heard of it" - which are opposite problems with
                // opposite fixes.
                var supported = hardwareId is not null;
                if (!supported)
                {
                    var compatible = SetupDeviceProperty(set, ref data, SpdrpCompatibleIds);
                    if (!compatible.Contains("Class_E0&SubClass_01&Prot_01",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    hardwareId = BareHardwareId(instance);
                    if (hardwareId is null) continue;
                }

                if (hardwareId is null) continue;

                var name = SetupDeviceProperty(set, ref data, SpdrpFriendlyName);
                var description = SetupDeviceProperty(set, ref data, SpdrpDeviceDesc);
                var service = SetupDeviceProperty(set, ref data, SpdrpService);
                result.Add(new AdapterChoice(
                    string.IsNullOrWhiteSpace(name) ? description : name,
                    instance, hardwareId, service, description, supported));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return result;
    }

    /// <summary>The plain USB\VID_xxxx&amp;PID_xxxx part of a device instance id.</summary>
    /// <remarks>
    /// The form an INF matches on. The rest of the instance id names one
    /// physical port and one firmware revision, neither of which belongs in a
    /// driver package.
    /// </remarks>
    private static string? BareHardwareId(string instance)
    {
        var match = Regex.Match(instance, @"^USB\\VID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4}",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    private static string SetupDeviceProperty(nint set, ref SpDevinfoData data, uint property)
    {
        var buffer = new byte[2048];
        if (!SetupDiGetDeviceRegistryProperty(set, ref data, property, out _, buffer,
                (uint)buffer.Length, out _)) return "";
        return Encoding.Unicode.GetString(buffer).TrimEnd('\0');
    }

    private void SetupAdapterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SetupAdapterBox.SelectedItem is not AdapterChoice adapter) return;
        var binding = string.Equals(adapter.Service, "WinUSB", StringComparison.OrdinalIgnoreCase)
            ? Loc.T("setup.stack_ours") : Loc.T("setup.stack_windows");
        var support = adapter.Supported ? Loc.T("setup.supported") : Loc.T("setup.unsupported");
        SetupBindButton.IsEnabled = adapter.Supported ||
            string.Equals(adapter.Service, "WinUSB", StringComparison.OrdinalIgnoreCase);
        SetupAdapterDetails.Text = Loc.T("setup.adapter_detail", adapter.Name, adapter.HardwareId,
            string.IsNullOrWhiteSpace(adapter.Driver) ? "-" : adapter.Driver, binding, support);

        // Bound to Windows rather than to us: the adapter exists and nothing
        // here will work until it is switched over.
        var ours = string.Equals(adapter.Service, "WinUSB", StringComparison.OrdinalIgnoreCase);
        SetupAdapterBox.BorderBrush = ours
            ? Brush("SystemFillColorSuccessBrush")
            : Brush("SystemFillColorCautionBrush");
        MarkSetupAction(SetupBindButton, adapter.Supported && !ours);
        SetupAdapterStatus.Text = binding;
        SetupAdapterStatus.Foreground = Brush(ours ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        SetupAdapterStatus.Visibility = Visibility.Visible;
        SetupAdapterBox.BorderThickness = new Thickness(ours ? 1 : 2);
        SetupAdapterDetails.Foreground = ours
            ? Brush("TextFillColorSecondaryBrush")
            : Brush("SystemFillColorCautionBrush");
    }

    private void SetupActionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action }) return;
        var root = FindProjectRoot();
        if (root is null)
        {
            ShowSetupError(Loc.T("setup.files_missing"));
            return;
        }

        var adapter = SetupAdapterBox.SelectedItem as AdapterChoice;
        if (action.StartsWith("adapter-", StringComparison.Ordinal) && adapter is null)
        {
            ShowSetupError(Loc.T("setup.choose_adapter"));
            return;
        }

        string script;
        string operation;
        var elevated = true;
        switch (action)
        {
            case "sign": script = Path.Combine(root, "scripts", "sign-driver.ps1"); operation = "-Sign"; break;
            case "adapter-bind": script = Path.Combine(root, "scripts", "adapter-driver.ps1"); operation = "-Bind"; break;
            case "adapter-restore": script = Path.Combine(root, "scripts", "adapter-driver.ps1"); operation = "-Restore"; break;
            case "adapter-status": script = Path.Combine(root, "scripts", "adapter-driver.ps1"); operation = "-Status"; elevated = false; break;
            case "vbcable-install": script = Path.Combine(root, "scripts", "setup-vbcable.ps1"); operation = "-Install"; break;
            case "vbcable-setup": script = Path.Combine(root, "scripts", "setup-vbcable.ps1"); operation = "-Apply"; break;
            case "vbcable-restore": script = Path.Combine(root, "scripts", "setup-vbcable.ps1"); operation = "-Restore"; break;
            case "vbcable-status": script = Path.Combine(root, "scripts", "setup-vbcable.ps1"); operation = ""; elevated = false; break;
            case "dependencies": RunDependencyInstaller(root); return;
            default: return;
        }

        try
        {
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = true };
            if (elevated) start.Verb = "runas";
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-NoExit");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(script);
            if (!string.IsNullOrEmpty(operation)) start.ArgumentList.Add(operation);
            if (adapter is not null && action.StartsWith("adapter-", StringComparison.Ordinal))
            {
                start.ArgumentList.Add("-HardwareId");
                start.ArgumentList.Add(adapter.HardwareId);
            }
            Process.Start(start);

            // Launching the script is not evidence that the operation succeeded.
            // Refresh actual PnP state while its interactive console remains open.
            SetupNotice.Severity = InfoBarSeverity.Informational;
            SetupNotice.Message = Loc.T("setup.started");
            SetupNotice.IsOpen = true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowSetupError(error.Message);
        }
    }

    /// <summary>
    /// Runs the dependency installer, which lives beside the release rather
    /// than in the scripts directory because it must work before anything else
    /// is set up.
    /// </summary>
    private void RunDependencyInstaller(string root)
    {
        var installer = Path.Combine(root, "INSTALL dependencies.bat");
        if (!File.Exists(installer))
        {
            ShowSetupError(Loc.T("setup.files_missing"));
            return;
        }

        try
        {
            // Elevated: installing a Microsoft runtime writes to system
            // directories, and a silent failure here is the hardest kind to
            // diagnose because everything downstream simply does not start.
            Process.Start(new ProcessStartInfo(installer)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = root,
            });
            SetupNotice.Severity = InfoBarSeverity.Informational;
            SetupNotice.Message = Loc.T("setup.started");
            SetupNotice.IsOpen = true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowSetupError(error.Message);
        }
    }

    /// <summary>Starts a fresh copy and closes this one.</summary>
    /// <remarks>
    /// The audio core is a child process holding the adapter, so it has to go
    /// with us: a new instance would find the device still owned and report it
    /// as bound to another driver, which is the confusion this button exists to
    /// avoid.
    /// </remarks>
    private void RestartApplication()
    {
        var executable = Environment.ProcessPath;
        if (executable is null)
        {
            ShowSetupError(Loc.T("setup.files_missing"));
            return;
        }

        _exitRequested = true;
        _agent?.Dispose();

        try
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = true };
            start.ArgumentList.Add("--restart-after");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            Process.Start(start);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowSetupError(error.Message);
            return;
        }

        Close();
    }

    private void ShowSetupError(string message)
    {
        SetupNotice.Severity = InfoBarSeverity.Error;
        SetupNotice.Message = message;
        SetupNotice.IsOpen = true;
    }

    private static string? FindProjectRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "README.md")) &&
                Directory.Exists(Path.Combine(directory.FullName, "scripts"))) return directory.FullName;
            var packaged = Path.Combine(directory.FullName, "release");
            if (File.Exists(Path.Combine(packaged, "README.md")) &&
                Directory.Exists(Path.Combine(packaged, "scripts"))) return packaged;
            directory = directory.Parent;
        }
        return null;
    }

    // --------------------------------------------------------------- commands

    private void AdapterToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle)
        {
            return;
        }

        StopStartupReconnect();
        Busy.IsActive = true;
        ScanStatus.Text = AdapterSwitch.IsOn ? Loc.T("status.turning_on") : Loc.T("status.turning_off");

        // Asked again before turning it on. The environment report is made once
        // at startup, and a dongle plugged in afterwards leaves it saying the
        // adapter is on the Microsoft stack - which by then is simply out of
        // date, and reads as the app refusing to see hardware that is plainly
        // there.
        if (AdapterSwitch.IsOn)
        {
            Send("check");
        }
        Send("adapter", new() { ["on"] = AdapterSwitch.IsOn });
    }

    private void ScanClicked(object sender, RoutedEventArgs e)
    {
        StopStartupReconnect();
        StartScan();
    }

    private void StartScan()
    {
        if (!_adapterOn)
        {
            Append(Loc.T("log.bluetooth_first"));
            return;
        }

        _found.Clear();
        Busy.IsActive = true;
        ScanStatus.Text = Loc.T("status.scanning");
        Send("scan", new() { ["seconds"] = 6 });
    }

    private void StopStartupReconnect()
    {
        _startupReconnectTimer?.Stop();
        _startupReconnectActive = false;
    }

    private async void ConnectClicked(object sender, RoutedEventArgs e)
    {
        StopStartupReconnect();
        if (sender is not Button { Tag: string address })
        {
            return;
        }

        if (_paired.Concat(_found).Any(r => AddressesMatch(r.Address, address) && r.Connecting))
        {
            _reconnectTo = null;
            Busy.IsActive = false;
            ShowReconnecting(false);
            Update(address, row => row.With(connecting: false));
            // Always send "disconnect" rather than "stop" so if the ACL just
            // established during the Cancel click, it is torn down cleanly
            // instead of leaving an orphaned live handle on the adapter.
            _disconnecting = true;
            if (!await TrySend("disconnect"))
            {
                _disconnecting = false;
            }
            return;
        }
        if (string.Equals(address, _connectedAddress, StringComparison.OrdinalIgnoreCase)
            || _paired.Concat(_found).Any(r => AddressesMatch(r.Address, address) && r.Connected))
        {
            if (_disconnecting) return;
            _reconnectTo = null;
            _disconnecting = true;
            Busy.IsActive = true;
            Update(address, row => row.With(streaming: false));
            if (!await TrySend("disconnect"))
            {
                _disconnecting = false;
                Busy.IsActive = false;
            }
            return;
        }
        if (_disconnecting) return;

        _reconnectTo = null;
        Busy.IsActive = true;
        foreach (var row in _paired) if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
        foreach (var row in _found) if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
        Update(address, row => row.With(connecting: true));
        if (!await TrySend("connect", new() { ["address"] = address }))
        {
            Update(address, row => row.With(connecting: false));
            Busy.IsActive = false;
        }
    }

    private async Task ConfirmConnectionAsync(string address)
    {
        if (_confirmationOpen) return;
        _confirmationOpen = true;
        try
        {
            ShowFromTray();
            var name = _paired.Concat(_found).FirstOrDefault(row => AddressesMatch(row.Address, address))?.Name ?? address;
            var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = Loc.T("device.confirm_title"),
                Content = name + "\n" + address + "\n\n" + Loc.T("device.confirm_body"),
                PrimaryButtonText = Loc.T("device.connect"), CloseButtonText = Loc.T("device.cancel"),
                DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                Busy.IsActive = true;
                foreach (var row in _paired) if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
                foreach (var row in _found) if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
                Update(address, row => row.With(connecting: true));
                Send("connect", new() { ["address"] = address, ["confirmed"] = true });
            }
        }
        catch (Exception error) { Append(error.Message); }
        finally { _confirmationOpen = false; }
    }

    private void FavoriteClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string address }) return;
        try { FavoriteDevices.Toggle(address); foreach (var row in _paired.Concat(_found)) row.RefreshStar(); }
        catch (Exception error) { Append(error.Message); }
    }

    private async void DeviceInfoClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string address } || !AddressesMatch(address, _connectedAddress ?? "")) return;
        var text = new StringBuilder();
        text.AppendLine(Loc.T("device.info_current"));
        text.AppendLine(_activeConfigurationText).AppendLine(_qosLimits).AppendLine(_radioPowerText);
        if (_activeState?.Acl is { } activeAcl)
        {
            var aclPhyStr = activeAcl.TxPhy is not null && activeAcl.RxPhy is not null
                ? $"TX {activeAcl.TxPhy} / RX {activeAcl.RxPhy}" : "?";
            var aclTimingStr = activeAcl.IntervalMs is not null && activeAcl.TimeoutMs is not null
                ? $"interval {activeAcl.IntervalMs:0.##} ms, latency {activeAcl.Latency ?? 0}, timeout {activeAcl.TimeoutMs / 1000.0:0.#} s" : "";
            text.AppendLine($"ACL PHY: {aclPhyStr} (requested: {activeAcl.RequestedPhy}) {(aclTimingStr.Length > 0 ? "· " + aclTimingStr : "")}");
        }
        if (_activeState?.Stream is { } activeStream && activeStream.Cis.Count > 0)
        {
            foreach (var c in activeStream.Cis)
            {
                text.AppendLine($"CIS 0x{c.Handle:X4} (ASE {c.AseId}, {c.Side}): PHY {c.PhyTx ?? "?"}/{c.PhyRx ?? "?"} · transport {c.TransportLatencyMs?.ToString("0.##") ?? "?"} ms · ISO {c.IsoIntervalMs?.ToString("0.##") ?? "?"} ms · FT={c.Ft} NSE={c.Nse} BN={c.Bn} MaxPDU={c.MaxPdu} B");
            }
        }
        text.AppendLine();
        if (_deviceInfo is { } info && AddressesMatch(Text(info, "address"), address)
            && info.TryGetProperty("sink", out var sink) && sink.TryGetProperty("records", out var records))
        {
            text.AppendLine(Loc.T("device.info_custom"));
            string Requested(string key) => _settingValues.GetValueOrDefault(key) ?? "?";
            text.AppendLine($"{Loc.T("knob.rate_hz")}: {Requested("rate_hz")} Hz | 16000 / 24000 / 32000 / 48000 Hz");
            text.AppendLine($"{Loc.T("knob.frame_ms")}: {Requested("frame_ms")} ms | 7.5 / 10 ms");
            text.AppendLine($"{Loc.T("knob.octets")}: {Requested("octets")} B | 20–155 B");
            text.AppendLine($"{Loc.T("knob.phy")}: {Requested("phy")} | 1M / 2M");
            text.AppendLine($"{Loc.T("knob.retransmissions")}: {Requested("retransmissions")} | 0–15");
            text.AppendLine($"{Loc.T("knob.max_latency_ms")}: {Requested("max_latency_ms")} ms | 5–200 ms");
            text.AppendLine($"{Loc.T("knob.presentation_delay_ms")}: {Requested("presentation_delay_ms")} ms | 10–200 ms");
            text.AppendLine().AppendLine(_preflightText).AppendLine();
            text.AppendLine(Loc.T("device.info_supported"));
            foreach (var record in records.EnumerateArray())
            {
                string Join(string key) => string.Join(" / ", record.GetProperty(key).EnumerateArray().Select(v => v.ToString()));
                text.AppendLine($"• {Join("rates")} Hz · {Join("frameMs")} ms · {record.GetProperty("octetsMin")}–{record.GetProperty("octetsMax")} B · {Join("channels")} ch");
            }
        }
        text.AppendLine().AppendLine(Loc.T("device.info_qos_note"));
        text.AppendLine().AppendLine(Loc.T("radio.explanation"));
        text.AppendLine().AppendLine(Loc.T("device.info_help"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = Loc.T("device.info_title"),
            Content = new ScrollViewer { MaxHeight = 440, Content = new TextBlock { Text = text.ToString(), TextWrapping = TextWrapping.Wrap } },
            CloseButtonText = "OK" };
        try { await dialog.ShowAsync(); } catch (Exception error) { Append(error.Message); }
    }

    private void ForgetClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string address })
        {
            Send("forget", new() { ["address"] = address });
        }
    }

    private void ResetSettingsClicked(object sender, RoutedEventArgs e)
    {
        // Force a rebuild: the keys are the same, but every value changed.
        _settingsShape = "";
        Send("reset-settings");
    }

    /// <summary>
    /// Puts the whole log on the clipboard.
    ///
    /// Selecting a scrolling log by hand loses the top of it every time, and the
    /// log is the first thing anyone is asked for when something goes wrong.
    /// </summary>
    private void CopyLogClicked(object sender, RoutedEventArgs e)
    {
        DrainPendingLog();
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(string.Join(Environment.NewLine, _logLines));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);

        CopyLogButton.Content = Loc.T("log.copied");

        var reset = _ui.CreateTimer();
        reset.Interval = TimeSpan.FromSeconds(2);
        reset.IsRepeating = false;
        reset.Tick += (t, _) =>
        {
            CopyLogButton.Content = Loc.T("log.copy");
            t.Stop();
        };
        reset.Start();
    }

    private void CopyLast500Clicked(object sender, RoutedEventArgs e)
    {
        DrainPendingLog();
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(string.Join(Environment.NewLine, _logLines.TakeLast(MaxNormalLogLines)));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);

        CopyLast500Button.Content = Loc.T("log.copied");

        var reset = _ui.CreateTimer();
        reset.Interval = TimeSpan.FromSeconds(2);
        reset.IsRepeating = false;
        reset.Tick += (t, _) =>
        {
            CopyLast500Button.Content = Loc.T("log.copy_last_500");
            t.Stop();
        };
        reset.Start();
    }

    private void ClearLogClicked(object sender, RoutedEventArgs e)
    {
        lock (_logGate) { _pendingLog.Clear(); }
        _logLines.Clear();
        _logCharCount = 0;
        _logDirty = false;
        LogText.Text = "";
    }

    private void RefreshAudioClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_connectedAddress)) return;
        Append(Loc.T("log.refresh_audio"));
        Send("rebuild-stream");
    }

    // ----------------------------------------------------------------- events

    private void OnAgentEvent(JsonElement message)
    {
        var name = Text(message, "event");

        switch (name)
        {
            case "ready":
                _mediaBridge?.Dispose();
                _mediaBridge = new MediaBridge(DispatcherQueue, (cmd, args) => TrySend(cmd, args), text => Append(text));
                Append($"OpenLEAudio 7 (v7.2.0) [{Environment.ProcessPath}] — {Loc.T("log.core_ready")}");
                // Fetched now, not when the page is first opened: the values are
                // then already there the moment someone looks.
                Send("settings");
                // Nobody opens a Bluetooth app to press "on". The toggle is
                // there to turn the radio off, not to make it work.
                _suppressToggle = true;
                AdapterSwitch.IsOn = true;
                _suppressToggle = false;
                Busy.IsActive = true;
                ScanStatus.Text = Loc.T("status.turning_on");
                Send("adapter", new() { ["on"] = true });
                break;

            case "media-command":
                if (_mediaBridge is not null) _ = _mediaBridge.ExecuteAsync(message.Clone());
                break;
            case "status":
                ShowPaired(message);
                break;

            case "adapter":
                OnAdapter(message);
                break;

            case "device":
                AddDevice(message);
                break;

            case "connection-confirmation-required":
                Busy.IsActive = false;
                Update(Text(message, "address"), row => row.With(connecting: false));
                _startupReconnectTimer?.Stop();
                _startupReconnectActive = false;
                _ = ConfirmConnectionAsync(Text(message, "address"));
                break;

            case "paired":
            {
                var pairedAddress = Text(message, "address");
                PromoteToPaired(
                    pairedAddress,
                    Text(message, "name"),
                    message.TryGetProperty("leAudio", out var pairedLeAudio) && pairedLeAudio.GetBoolean(),
                    AddressesMatch(pairedAddress, _connectedAddress ?? ""));
                break;
            }

            case "capabilities":
                Append(Text(message, "summary"));
                RememberCapabilities(message);
                break;

            case "connected":
                _connectedAddress = Text(message, "address");
                if (RefreshAudioButton is not null) RefreshAudioButton.IsEnabled = true;
                _healthSamples.Clear();
                _radioHealthSeeded = false;
                ShowReconnecting(false);
                ShowConnectedHint();
                PromoteToPaired(_connectedAddress, Text(message, "name"), true, true);
                foreach (var pendingKey in _pendingReconnectMarkers)
                {
                    if (_savedMarkers.TryGetValue(pendingKey, out var pendingMarker))
                        pendingMarker.Opacity = 0;
                }
                _pendingReconnectMarkers.Clear();
                _startupReconnectTimer?.Stop();
                _startupReconnectActive = false;
                StartUptimeClock();
                Append(Loc.T("log.connected"));
                Send("status");
                break;

            case "disconnected":
                _disconnecting = false;
                Busy.IsActive = false;
                Update(_connectedAddress, row => row.With(connected: false, streaming: false, connecting: false));
                Update(Text(message, "address"), row => row.With(connected: false, streaming: false, connecting: false));
                foreach (var row in _paired) if (row.Connected || row.Connecting || row.Streaming) row.ApplyFrom(row.With(connected: false, streaming: false, connecting: false));
                foreach (var row in _found) if (row.Connected || row.Connecting || row.Streaming) row.ApplyFrom(row.With(connected: false, streaming: false, connecting: false));
                _connectedAddress = null;
                if (RefreshAudioButton is not null) RefreshAudioButton.IsEnabled = false;
                ShowReconnecting(false);
                _healthSamples.Clear();
                _radioHealthSeeded = false;
                StopUptimeClock();
                var mutedMetricBrush = Brush("TextFillColorSecondaryBrush");
                SignalMetric.Text = Loc.T("metrics.signal", "-");
                SignalMetric.Foreground = mutedMetricBrush;
                LossMetric.Text = Loc.T("metrics.radio_unknown");
                LossMetric.Foreground = mutedMetricBrush;
                StabilityMetric.Text = Loc.T("metrics.waiting");
                StabilityMetric.Foreground = mutedMetricBrush;
                _activeConfigurationText = "—";
                _radioPowerText = "";
                _qosLimits = "";
                _qosMinDelayUs = null;
                _qosMaxDelayUs = null;
                _qosMaxTransportMs = null;
                if (_activeState is not null)
                    _activeState = _activeState with { Connected = false, Address = null, Acl = null, Stream = null };
                if (_activeConfiguration is not null) _activeConfiguration.Text = _activeConfigurationText;
                if (_radioPowerStatus is not null) _radioPowerStatus.Text = _radioPowerText;
                _pendingReconnectMarkers.Clear();
                RefreshAllSettingStates();
                Append(Loc.T("log.disconnected"));

                var wasAutomaticDrop = message.TryGetProperty("automatic", out var autoEl) && autoEl.ValueKind == JsonValueKind.True;
                if (_reconnectTo is { } address && !wasAutomaticDrop)
                {
                    _reconnectTo = null;
                    _ = ReconnectAfterDelay(address);
                }
                break;

            case "reconnect-started":
                // The point where a failed connection stops being an error the
                // user has to act on and becomes something the stack is
                // handling. Without this the row sat on the last error message
                // while attempts carried on invisibly underneath it.
                Update(Text(message, "address"), row => row.With(connecting: true));
                ShowReconnecting(true);
                Append(Loc.T("log.reconnect_started"));
                break;

            case "reconnecting":
                Update(Text(message, "address"), row => row.With(connecting: true));
                ShowReconnecting(true);
                Append(Loc.T("log.reconnecting"));
                break;

            case "availability":
                // Only worth a line when it is not the ordinary case. "The
                // headphones are free" is what everyone expects and saying it
                // every time buries the one occasion it is not true.
                if (Text(message, "state") != "ready")
                {
                    Append(Text(message, "detail"));
                }
                break;

            case "yielded":
                Update(_connectedAddress, row => row.With(streaming: false));
                Append(Loc.T("log.yielded"));
                break;

            case "reclaiming":
                Append(Loc.T("log.reclaiming"));
                break;

            case "reconnect-stopped":
                Busy.IsActive = false;
                Update(Text(message, "address"), row => row.With(connecting: false));
                ShowReconnecting(false);
                Append(Loc.T("log.reconnect_stopped"));
                break;

            case "preflight":
                _preflightText = Text(message, "text");
                if (_preflightStatus is not null) _preflightStatus.Text = _preflightText;
                if (!message.GetProperty("valid").GetBoolean())
                {
                    _reconnectTo = null;
                    _disconnecting = false;
                    Busy.IsActive = false;
                    Update(Text(message, "address"), row => row.With(connecting: false));
                    SettingsNotice.Title = Loc.T("preflight.invalid");
                    SettingsNotice.Message = _preflightText;
                    SettingsNotice.Severity = InfoBarSeverity.Error;
                    SettingsNotice.IsOpen = true;
                    Append(Loc.T("preflight.invalid") + ": " + _preflightText);
                }
                break;
            case "radio-power":
                string PowerValue(string key) => message.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.ToString() + " dBm" : Loc.T("radio.unknown");
                var phyNum = message.TryGetProperty("phy", out var phyProp) && phyProp.ValueKind == JsonValueKind.Number ? phyProp.GetInt32() : 0;
                var phyText = phyNum switch { 1 => "1M", 2 => "2M", 3 => "Coded", _ => phyNum.ToString() };
                var remotePart = message.TryGetProperty("remoteCurrentDbm", out var rem) && rem.ValueKind == JsonValueKind.Number
                    ? $" · Peer TX: {rem} dBm"
                    : "";
                _radioPowerText = $"{Loc.T("radio.tx")} (ACL {phyText}): {PowerValue("currentDbm")} · {Loc.T("radio.link_max")}: {PowerValue("connectionMaxDbm")} · {Loc.T("radio.range")}: {PowerValue("minDbm")} … {PowerValue("adapterMaxDbm")}{remotePart}";
                if (_radioPowerStatus is not null) _radioPowerStatus.Text = _radioPowerText;
                break;
            case "active-state":
                OnActiveState(message);
                break;

            case "acl-updated":
                OnAclUpdated(message);
                break;

            case "acl-phy-updated":
                OnAclPhyUpdated(message);
                break;

            case "qos-limits":
                _qosMinDelayUs = TryInt(message, "minDelayUs");
                _qosMaxDelayUs = TryInt(message, "maxDelayUs");
                _qosMaxTransportMs = TryInt(message, "maxTransportMs");
                _qosLimits = $"{Text(message, "codec")}: presentation: {message.GetProperty("minDelayUs")}–{message.GetProperty("maxDelayUs")} µs; transport ≤ {message.GetProperty("maxTransportMs")} ms";
                RefreshAllSettingStates();
                break;
            case "streaming-started":
                Update(_connectedAddress, row => row.With(connected: true, streaming: true, connecting: false));
                _activeConfigurationText = Text(message, "configuration");
                if (_activeConfiguration is not null) _activeConfiguration.Text = _activeConfigurationText;
                Append($"All configured ASEs confirmed Streaming: {_activeConfigurationText}. This is configuration, not measured acoustic latency.");
                RefreshAllSettingStates();
                break;

            case "audio-recovery":
                Update(_connectedAddress, row => row.With(streaming: false));
                Append(Loc.T(Text(message, "state") == "waiting" ? "log.audio_recovery" : "log.audio_recovery_stopped"));
                break;

            case "streaming-stopped":
                _activeConfigurationText = "—";
                if (_activeConfiguration is not null) _activeConfiguration.Text = _activeConfigurationText;
                if (_activeState is not null)
                    _activeState = _activeState with { Stream = null };
                Update(_connectedAddress, row => row.With(streaming: false));
                RefreshAllSettingStates();
                break;

            case "streaming":
                ShowStreaming(message);
                break;

            case "settings":
                ShowSettings(message);
                break;

            case "applied":
                OnApplied(message);
                break;

            case "environment":
                ShowEnvironment(message);
                break;

            case "battery":
                OnBattery(message);
                break;

            case "log":
                Append(Text(message, "text"));
                break;

            case "error":
                _disconnecting = false;
                Append(Text(message, "text"));
                OnCommandFailed(Text(message, "cmd"));
                break;

            case "done":
                var doneCmd = Text(message, "cmd");
                if (doneCmd == "check") _environmentCheckPending = false;
                if (doneCmd is "disconnect" or "stop") _disconnecting = false;
                OnCommandFinished(doneCmd);
                break;
        }
    }

    /// <summary>
    /// One progress line, including what the capture side is actually carrying.
    ///
    /// The two channel levels are there to answer a question nothing else can:
    /// if they are identical over real music, the audio reaching this stack is
    /// mono and no amount of work on the radio will separate it.
    /// </summary>
    private void ShowStreaming(JsonElement message)
    {
        var failed = message.GetProperty("failed").GetInt64();
        var frames = message.GetProperty("frames").GetInt64();
        if (frames < _lastStreamingFrames)
        {
            // Fresh stream after a CIS rebuild or reconnect: reset baselines
            // so leftover Realtek hardware counters never show as new errors.
            _prevRadioCounters.Clear();
            _healthSamples.Clear();
            _radioHealthSeeded = false;
        }
        _lastStreamingFrames = frames;

        var line = $"playing: {frames} frames, L {Level(message, "leftDb")} / R {Level(message, "rightDb")}";

        // The band breakdown is the only optional part. Everything else on this
        // line answers "is it still playing, and is the radio keeping up", which
        // is worth keeping visible for as long as the stream runs.
        if (_levelLogEnabled)
        {
            line += $", bass {Level(message, "bassDb")} / mid {Level(message, "midDb")}"
                  + $" / treble {Level(message, "trebleDb")}";
        }

        // Per channel, from the controller: the number that separates "both
        // streams are transmitting" from "one of them silently is not".
        if (message.TryGetProperty("completed", out var delivered))
        {
            var counts = delivered.EnumerateArray().Select(v => v.GetInt64().ToString());
            line += $", controller completed [{string.Join(", ", counts)}]";
        }
        if (message.TryGetProperty("fifo", out var fifoProp) && fifoProp.ValueKind == JsonValueKind.Array)
        {
            var fifoCounts = fifoProp.EnumerateArray().Select(v => v.GetInt64().ToString());
            line += $", fifo [{string.Join(", ", fifoCounts)}]";
        }
        if (message.TryGetProperty("backlog", out var backlogProp) && backlogProp.ValueKind == JsonValueKind.Number)
        {
            var rateHz = _activeState?.Stream?.RateHz is > 0 ? _activeState.Stream.RateHz : 48000;
            var bufMs = backlogProp.GetInt64() * 1000.0 / (rateHz * 2.0);
            line += $", buf {bufMs:0}ms";
        }
        if (message.TryGetProperty("draining", out var drainingProp) && drainingProp.ValueKind == JsonValueKind.True)
        {
            line += " [BACKPRESSURE]";
        }
        int? rssi = null;
        if (message.TryGetProperty("rssi", out var rssiValue) && rssiValue.ValueKind == JsonValueKind.Number)
        {
            rssi = rssiValue.GetInt32();
            _controllerSignal = rssi;
            line += $", signal {rssi} dBm";
        }
        if (failed > 0)
        {
            line += $", SELHALO {failed}";
        }

        // What the radio itself reports, when the controller supports being
        // asked. This is the number that means "the headphones did not hear
        // it"; the USB submit failures counted below only mean "it never left
        // this PC", which is almost never what goes wrong and is why this
        // display used to sit at zero through audible dropouts.
        long radioLost = 0;
        var haveRadio = false;
        var radioDetails = new List<string>();
        long dLostTotal = 0, dUnackTotal = 0, dFlushTotal = 0, dRetryTotal = 0;
        var haveRadioDelta = false;
        if (message.TryGetProperty("radio", out var radio) && radio.ValueKind == JsonValueKind.Array)
        {
            foreach (var channel in radio.EnumerateArray())
            {
                if (channel.TryGetProperty("lost", out var lost)
                    && lost.ValueKind == JsonValueKind.Number)
                {
                    var h = channel.GetProperty("handle").GetInt32();
                    var lostV = lost.GetInt64();
                    var unackV = channel.GetProperty("unacked").GetInt64();
                    var flushV = channel.GetProperty("flushed").GetInt64();
                    var retryV = channel.GetProperty("retransmitted").GetInt64();
                    radioLost += lostV;
                    haveRadio = true;
                    radioDetails.Add($"CIS {h:X4}: unacked={unackV}, flushed={flushV}, retries={retryV}");

                    if (_prevRadioCounters.TryGetValue(h, out var prev))
                    {
                        dLostTotal += Math.Max(0, lostV - prev.Lost);
                        dUnackTotal += Math.Max(0, unackV - prev.Unacked);
                        dFlushTotal += Math.Max(0, flushV - prev.Flushed);
                        dRetryTotal += Math.Max(0, retryV - prev.Retries);
                        haveRadioDelta = true;
                    }
                    _prevRadioCounters[h] = (lostV, unackV, flushV, retryV);
                }
            }
        }

        if (_debugMode != "off")
        {
            if (message.TryGetProperty("skewZeroPct", out var szp) && szp.ValueKind == JsonValueKind.Number)
            {
                var streak = message.TryGetProperty("skewStreak", out var sk) && sk.ValueKind == JsonValueKind.Number
                    ? sk.GetInt64()
                    : 0;
                line += $", sync {szp.GetInt32()}% (skew2 {streak}/3s)";
            }
            if (message.TryGetProperty("dtMinMs", out var dtMin) && dtMin.ValueKind == JsonValueKind.Number
                && message.TryGetProperty("dtMaxMs", out var dtMax) && dtMax.ValueKind == JsonValueKind.Number)
            {
                line += $", dt {dtMin.GetDouble():0.0}-{dtMax.GetDouble():0.0}ms";
            }
            if (message.TryGetProperty("paceUs", out var pace) && pace.ValueKind == JsonValueKind.Number)
            {
                var p = pace.GetInt64();
                line += $", pace {(p >= 0 ? "+" : "")}{p}us";
            }
            if (message.TryGetProperty("cisGapMs", out var gap) && gap.ValueKind == JsonValueKind.Number)
            {
                line += $", cisΔ {gap.GetDouble():0.0}ms";
            }
            if (haveRadioDelta)
            {
                line += $", air Δlost +{dLostTotal} (unack +{dUnackTotal}, flush +{dFlushTotal}, retry +{dRetryTotal}, totLost {radioLost})";
            }
            else if (haveRadio)
            {
                line += ", radio [" + string.Join("; ", radioDetails) + "]";
            }
        }
        else if (haveRadio)
        {
            line += ", radio counters [" + string.Join("; ", radioDetails) + "]";
        }

        if (message.TryGetProperty("underruns", out var underrunValue)
            && underrunValue.ValueKind == JsonValueKind.Number
            && underrunValue.GetInt64() > 0)
        {
            // Counted apart from radio loss on purpose: this is Windows failing
            // to hand over audio in time, and it sounds identical to a link
            // problem. Blaming the radio for it sends the search the wrong way.
            line += $", PC underruns {underrunValue.GetInt64()}";
        }

        if (message.TryGetProperty("backpressureFrames", out var pressure) && pressure.GetInt64() > 0)
            line += $", stereo frames dropped (controller full): {pressure.GetInt64()}";


        // Printed last, so everything appended above is on the same line. The
        // metrics strip below is updated either way: throttling the display must
        // not stop the measurement, or the numbers at the bottom would freeze
        // along with the log.
        var now = DateTimeOffset.UtcNow;
        if (_playingEvery == TimeSpan.Zero || now - _lastPlayingLine >= _playingEvery)
        {
            _lastPlayingLine = now;
            Append(line);
        }


        var sent = message.TryGetProperty("sent", out var sentValue) ? sentValue.GetInt64() : frames;
        if (haveRadio && !_radioHealthSeeded)
        {
            // First hardware counter reading on this stream: Realtek dongles
            // keep cumulative counters across sessions/rebuilds until unplugged,
            // so seed the 60s window from this baseline instead of counting
            // leftover hardware history as brand-new errors.
            _healthSamples.Clear();
            _radioHealthSeeded = true;
        }
        var lostTotal = haveRadio ? radioLost : failed;
        _healthSamples.Enqueue(new LinkHealthSample(now, sent, lostTotal));
        while (_healthSamples.Count > 1 && now - _healthSamples.Peek().Time > TimeSpan.FromSeconds(60))
            _healthSamples.Dequeue();

        var oldest = _healthSamples.Peek();
        var lost60 = Math.Max(0, lostTotal - oldest.Failed);
        var sent60 = Math.Max(0, sent - oldest.Sent);
        SignalMetric.Text = Loc.T("metrics.signal", rssi is null ? "-" : $"{rssi} dBm");
        // HCI PDU error counters are not an audio-SDU loss percentage.
        LossMetric.Text = haveRadio ? Loc.T("metrics.radio_events", lost60) : Loc.T("metrics.radio_unknown");

        var goodSignal = rssi is null || rssi >= -70;
        var poorSignal = rssi is not null && rssi < -80;
        var radioBrush = !haveRadio
            ? Brush("TextFillColorSecondaryBrush")
            : lost60 > 0
                ? Brush("SystemFillColorCriticalBrush")
                : Brush("SystemFillColorSuccessBrush");
        if (lost60 > 0 || poorSignal)
        {
            SignalMetric.Foreground = poorSignal
                ? Brush("SystemFillColorCriticalBrush") : Brush("TextFillColorPrimaryBrush");
            LossMetric.Foreground = radioBrush;
            StabilityMetric.Foreground = Brush("SystemFillColorCriticalBrush");
            StabilityMetric.Text = Loc.T("metrics.unstable");
        }
        else if (!goodSignal)
        {
            SignalMetric.Foreground = Brush("SystemFillColorCautionBrush");
            LossMetric.Foreground = radioBrush;
            StabilityMetric.Foreground = Brush("SystemFillColorCautionBrush");
            StabilityMetric.Text = Loc.T("metrics.fair");
        }
        else if (rssi is null && !haveRadio)
        {
            SignalMetric.Foreground = Brush("TextFillColorSecondaryBrush");
            LossMetric.Foreground = Brush("TextFillColorSecondaryBrush");
            StabilityMetric.Foreground = Brush("TextFillColorSecondaryBrush");
            StabilityMetric.Text = Loc.T("metrics.waiting");
        }
        else
        {
            SignalMetric.Foreground = rssi is not null
                ? Brush("SystemFillColorSuccessBrush") : Brush("TextFillColorSecondaryBrush");
            LossMetric.Foreground = radioBrush;
            StabilityMetric.Foreground = Brush("SystemFillColorSuccessBrush");
            StabilityMetric.Text = Loc.T("metrics.stable");
        }
    }

    private static string Level(JsonElement message, string property)
    {
        if (!message.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return "ticho";
        }

        return $"{value.GetDouble():0.0} dB";
    }

    private static string Text(JsonElement message, string property) =>
        message.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    /// <summary>
    /// Shows what is standing between the machine and working audio.
    /// </summary>
    /// <remarks>
    /// One bar, showing the most serious problem, with a button that goes
    /// straight to the step that fixes it. A list of five simultaneous
    /// complaints is read as noise; the first one is usually the cause of the
    /// rest anyway, and the others reappear once it is dealt with.
    ///
    /// The full set still goes to the log, so nothing is hidden - it is only
    /// not all shouted at once.
    /// </remarks>
    private void ShowEnvironment(JsonElement message)
    {
        if (!message.TryGetProperty("issues", out var issues)
            || issues.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        // The check runs on startup and again whenever the radio is asked for,
        // so the same three complaints were written to the log every time. A
        // log that repeats itself is one people stop reading, which defeats the
        // point of warning them at all. The bar is still refreshed either way.
        var fingerprint = issues.GetRawText();
        var repeated = fingerprint == _lastEnvironment;
        _lastEnvironment = fingerprint;
        if (!repeated && issues.GetArrayLength() > 0)
        {
            // Laid out as a list, with the problems before the warnings and the
            // remedy indented under each one. Run together as sentences these
            // were four unbroken lines of prose that wrapped into each other,
            // and the thing a person actually needs - which button to press -
            // was buried in the middle of it.
            Append("");
            Append(Loc.T("environment.heading"));

            var ordered = issues.EnumerateArray()
                .OrderBy(issue => Text(issue, "severity") == "error" ? 0 : 1)
                .ToList();

            foreach (var issue in ordered)
            {
                var label = Text(issue, "severity") == "error"
                    ? Loc.T("environment.problem")
                    : Loc.T("environment.warning");
                Append($"  [{label}] {Text(issue, "summary")}");
                Append($"      {Text(issue, "remedy")}");
            }
            Append("");
        }

        ShowSetupStatus(issues);

        var first = issues.EnumerateArray().FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object)
        {
            EnvironmentNotice.IsOpen = false;
            EnvironmentNotice.ActionButton = null;
            return;
        }

        var count = issues.GetArrayLength();
        var blocking = Text(first, "severity") == "error";

        EnvironmentNotice.Severity = blocking
            ? InfoBarSeverity.Error
            : InfoBarSeverity.Warning;
        EnvironmentNotice.Title = Text(first, "summary");
        EnvironmentNotice.Message = count > 1
            ? $"{Text(first, "remedy")} ({count - 1} more to check in the log.)"
            : Text(first, "remedy");

        // Only when there is somewhere useful to send them. A button that opens
        // a page with nothing to press on it is worse than no button.
        var action = Text(first, "setupAction");
        if (action.Length > 0)
        {
            var button = new Button { Content = Loc.T("environment.open_setup") };
            button.Click += (_, _) =>
            {
                // Selecting the item is what switches the page: PageChanged
                // does the visibility, and reaching past it would leave the
                // navigation highlight pointing somewhere else.
                var setup = Nav.MenuItems.OfType<NavigationViewItem>()
                    .FirstOrDefault(item => (item.Tag as string) == "setup");
                if (setup is not null)
                {
                    Nav.SelectedItem = setup;
                }
            };
            EnvironmentNotice.ActionButton = button;
        }
        else
        {
            EnvironmentNotice.ActionButton = null;
        }

        EnvironmentNotice.IsOpen = true;
    }

    /// <summary>
    /// Battery levels, as the device publishes them.
    /// </summary>
    /// <remarks>
    /// One entry per Battery Service instance. Earbuds conventionally list left,
    /// right and then the case, but nothing in the specification says so - which
    /// is why the display shows them in order rather than labelling them.
    /// </remarks>
    private void OnBattery(JsonElement message)
    {
        if (!message.TryGetProperty("levels", out var levels)
            || levels.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        _batteryLevels = levels.EnumerateArray()
            .Where(level => level.ValueKind == JsonValueKind.Number)
            .Select(level => level.GetInt32())
            .ToList();

        RefreshConnectionStatus();
    }

    /// <summary>
    /// Redraws the battery cells and the uptime label.
    /// </summary>
    /// <remarks>
    /// The battery is drawn rather than written, because a percentage in a row
    /// of percentages is read only when someone goes looking for it. A shape
    /// that is visibly nearly empty is noticed on the way past, which is the
    /// entire point of showing it.
    /// </remarks>
    private void RefreshConnectionStatus()
    {
        BatteryStrip.Children.Clear();

        if (_connectedAddress is null || _batteryLevels.Count == 0)
        {
            BatteryStrip.Visibility = Visibility.Collapsed;
        }
        else
        {
            BatteryStrip.Visibility = Visibility.Visible;
            for (var index = 0; index < _batteryLevels.Count; index++)
            {
                BatteryStrip.Children.Add(BuildBatteryCell(_batteryLevels[index], index));
            }
        }

        UptimeMetric.Text = _connectedSince is { } since
            ? Loc.T("metrics.uptime", FormatDuration(DateTimeOffset.UtcNow - since))
            : Loc.T("metrics.uptime", "-");
    }

    /// <summary>One battery, as an outline with a fill proportional to charge.</summary>
    private FrameworkElement BuildBatteryCell(int percent, int index)
    {
        percent = Math.Clamp(percent, 0, 100);

        // Red below a tenth, amber below a fifth. The thresholds are the ones
        // Windows itself uses, so the colour means the same thing here as it
        // does everywhere else on the machine.
        var fill = percent <= 10
            ? Brush("SystemFillColorCriticalBrush")
            : percent <= 20
                ? Brush("SystemFillColorCautionBrush")
                : Brush("SystemFillColorSuccessBrush");

        const double BodyWidth = 26;
        const double BodyHeight = 13;

        var level = new Border
        {
            Width = Math.Max(2, (BodyWidth - 4) * percent / 100.0),
            Height = BodyHeight - 4,
            CornerRadius = new CornerRadius(1),
            Background = fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1.5, 0, 0, 0),
        };

        var body = new Border
        {
            Width = BodyWidth,
            Height = BodyHeight,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = level,
        };

        // The terminal on the positive end. Small, but without it the outline
        // reads as a progress bar rather than a battery.
        var cap = new Border
        {
            Width = 2,
            Height = 5,
            CornerRadius = new CornerRadius(0, 1, 1, 0),
            Background = Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var shape = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
        shape.Children.Add(body);
        shape.Children.Add(cap);

        var cell = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        cell.Children.Add(shape);
        cell.Children.Add(new TextBlock
        {
            Text = $"{percent} %",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        // Nothing in the specification says which instance is which ear, so the
        // tooltip numbers them rather than inventing labels that may be wrong.
        var name = _batteryLevels.Count > 1
            ? Loc.T("metrics.battery_part", index + 1, _batteryLevels.Count)
            : Loc.T("metrics.battery");
        ToolTipService.SetToolTip(cell, name + Environment.NewLine + Loc.T("battery.refresh_tip"));

        // Clickable, because a battery indicator that only moves when the
        // headphones feel like saying so is one nobody trusts. The request goes
        // to the audio loop, which owns the link while music plays and is the
        // only thing that can put a question on it.
        var button = new Button
        {
            Content = cell,
            Padding = new Thickness(4, 2, 4, 2),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) =>
        {
            Append(Loc.T("log.battery_requested"));
            Send("battery");
        };

        return button;
    }

    private static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours} h {elapsed.Minutes} min"
            : elapsed.TotalMinutes >= 1
                ? $"{elapsed.Minutes} min {elapsed.Seconds} s"
                : $"{elapsed.Seconds} s";
    }

    private void StartUptimeClock()
    {
        _connectedSince = DateTimeOffset.UtcNow;

        // A second is the shortest unit the label ever shows, so anything faster
        // would be redrawing to display the same string.
        _uptimeTimer ??= _ui.CreateTimer();
        _uptimeTimer.Interval = TimeSpan.FromSeconds(1);
        _uptimeTimer.IsRepeating = true;
        _uptimeTimer.Tick -= UptimeTick;
        _uptimeTimer.Tick += UptimeTick;
        _uptimeTimer.Start();

        RefreshConnectionStatus();
    }

    private void UptimeTick(DispatcherQueueTimer sender, object args) => RefreshConnectionStatus();

    private void StopUptimeClock()
    {
        _uptimeTimer?.Stop();
        _connectedSince = null;
        _batteryLevels = new List<int>();
        RefreshConnectionStatus();
    }

    /// <summary>
    /// Marks the Setup steps that have something wrong with them.
    /// </summary>
    /// <remarks>
    /// The Devices page shows one bar naming the most serious problem. Setup is
    /// where the problems are actually fixed, so each step says whether it is
    /// the one at fault - otherwise someone arriving here from the bar has four
    /// numbered cards and no indication which of them to press.
    /// </remarks>
    private void ShowSetupStatus(JsonElement issues)
    {
        _environmentCheckPending = false;
        string? cable = null;
        var actions = new HashSet<string>();
        var cableBlocking = false;

        foreach (var issue in issues.EnumerateArray())
        {
            var id = Text(issue, "id");
            var blocking = Text(issue, "severity") == "error";

            actions.Add(Text(issue, "setupAction"));
            if (id.StartsWith("vbcable", StringComparison.Ordinal) && cable is null)
            {
                cable = Text(issue, "summary");
                cableBlocking = blocking;
            }
        }

        MarkSetupAction(SetupCableInstallButton, actions.Contains("vbcable-install"));
        MarkSetupAction(SetupCableConfigureButton, actions.Contains("vbcable-setup"));
        Mark(SetupCableStatus, cable, cableBlocking);

        void Mark(TextBlock target, string? text, bool blocking)
        {
            if (text is null)
            {
                target.Visibility = Visibility.Collapsed;
                return;
            }

            target.Text = text;
            target.Foreground = Brush(blocking
                ? "SystemFillColorCriticalBrush"
                : "SystemFillColorCautionBrush");
            target.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Keeps what the device published, so codec settings can be judged against it.</summary>
    private void RememberCapabilities(JsonElement message)
    {
        _deviceInfo = message.Clone();
        _qosLimits = "";
        if (!message.TryGetProperty("sink", out var sink) || sink.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        static IReadOnlyList<T> Numbers<T>(JsonElement parent, string name, Func<JsonElement, T> read)
        {
            if (!parent.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<T>();
            }
            return array.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Number)
                .Select(read)
                .ToList();
        }

        static int? Optional(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                ? value.GetInt32()
                : null;

        _capabilities = new DeviceEnvelope(
            Numbers(sink, "rates", item => item.GetInt32()),
            Numbers(sink, "frameMs", item => item.GetDouble()),
            Optional(sink, "octetsMin"),
            Optional(sink, "octetsMax"));

        RefreshCodecWarnings();
    }

    /// <summary>
    /// Judges one codec value against what the connected headphones published.
    /// </summary>
    /// <remarks>
    /// Three answers rather than two, because "the device did not list it" and
    /// "the device published a range that excludes it" are genuinely different.
    /// The first is a value worth trying on a device whose PAC records are
    /// incomplete - plenty are. The second will be refused, and saying so before
    /// the next connection saves the user a reconnect that ends in an error.
    /// </remarks>
    private Fit JudgeCodecValue(string key, string value)
    {
        if (key is "rate_hz" or "frame_ms" or "octets" && _deviceInfo is { } evidence
            && evidence.TryGetProperty("sink", out var pac) && pac.TryGetProperty("records", out var records))
        {
            string Choice(string k) => k == key ? value : _settingValues.GetValueOrDefault(k) ?? "";
            if (int.TryParse(Choice("rate_hz"), out var rate) &&
                double.TryParse(Choice("frame_ms"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var frame) &&
                int.TryParse(Choice("octets"), out var bytes))
            {
                var accepted = records.EnumerateArray().Any(r =>
                    r.GetProperty("rates").EnumerateArray().Any(x => x.GetInt32() == rate) &&
                    r.GetProperty("frameMs").EnumerateArray().Any(x => x.GetDouble() == frame) &&
                    (r.GetProperty("octetsMin").ValueKind != JsonValueKind.Number || bytes >= r.GetProperty("octetsMin").GetInt32()) &&
                    (r.GetProperty("octetsMax").ValueKind != JsonValueKind.Number || bytes <= r.GetProperty("octetsMax").GetInt32()));
                return accepted ? Fit.Supported : Fit.Refused;
            }
        }
        // Nothing connected means nothing to contradict. Colouring settings
        // against a device that is not there would tell the user their
        // configuration is wrong for headphones they are not using.
        if (_capabilities is not { } device)
        {
            return Fit.Supported;
        }

        switch (key)
        {
            case "rate_hz":
                if (!int.TryParse(value, out var rate)) return Fit.Supported;
                if (device.Rates.Contains(rate)) return Fit.Supported;
                // LC3 itself is defined only to 48 kHz. Anything above that has
                // no encoder behind it, whatever a device might claim.
                return rate > 48_000 ? Fit.Refused : Fit.Doubtful;

            case "frame_ms":
                if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var frame))
                    return Fit.Supported;
                return device.FrameMs.Any(supported => Math.Abs(supported - frame) < 0.01)
                    ? Fit.Supported
                    : Fit.Refused;

            case "octets":
                if (!int.TryParse(value, out var octets)) return Fit.Supported;
                if (device.OctetsMin is not { } min || device.OctetsMax is not { } max)
                    return Fit.Doubtful;
                return octets >= min && octets <= max ? Fit.Supported : Fit.Refused;

            default:
                return Fit.Supported;
        }
    }

    /// <summary>Colours one codec control according to what the device will accept.</summary>
    private void ApplyCodecWarning(string key, string value, TextBlock note)
    {
        _codecValues[key] = value;

        switch (JudgeCodecValue(key, value))
        {
            case Fit.Refused:
                note.Text = Loc.T("codec.refused");
                note.Foreground = Brush("SystemFillColorCriticalBrush");
                note.Visibility = Visibility.Visible;
                break;

            case Fit.Doubtful:
                note.Text = Loc.T("codec.doubtful");
                note.Foreground = Brush("SystemFillColorCautionBrush");
                note.Visibility = Visibility.Visible;
                break;

            default:
                // Nothing to say. An always-present "this is fine" line trains
                // people to stop reading the place the warnings appear.
                note.Visibility = Visibility.Collapsed;
                break;
        }
    }

    /// <summary>Re-judges every codec control, after connecting or after an edit.</summary>
    private void RefreshCodecWarnings()
    {
        foreach (var (key, note) in _codecNotes)
        {
            if (_codecValues.TryGetValue(key, out var value))
            {
                ApplyCodecWarning(key, value, note);
            }
        }
    }

    private void OnAdapter(JsonElement message)
    {
        _adapterOn = message.GetProperty("on").GetBoolean();
        _pairedStatusReady = false;

        _controllerAdapter = Text(message, "version") + " · " + Text(message, "address");
        var version = Text(message, "version");
        var address = Text(message, "address");
        var detail = _adapterOn
            ? string.Join(" · ", new[] { version, address }.Where(s => s.Length > 0))
            : Loc.T("status.adapter_off");

        AdapterDetail.Text = detail;

        // The switch has to follow what actually happened, not what was asked
        // for. Refusing to open an adapter that is still on the Microsoft stack
        // used to leave the toggle sitting at On above the words "the adapter is
        // off" - which reads as the app being confused rather than as a
        // refusal, and invites the user to keep pressing it.
        if (AdapterSwitch.IsOn != _adapterOn)
        {
            _suppressToggle = true;
            AdapterSwitch.IsOn = _adapterOn;
            _suppressToggle = false;
        }

        Append(_adapterOn ? $"Bluetooth on - {detail}" : "Bluetooth off.");

        if (_adapterOn)
        {
            Send("status");
            return;
        }

        // Off means off: nothing is being searched for, and nothing found
        // earlier is still there to click on.
        _disconnecting = false;
        _reconnectTo = null;
        Busy.IsActive = false;
        ScanStatus.Text = Loc.T("status.off");
        _found.Clear();
        _connectedAddress = null;
        _activeState = new ActiveStateSnapshot(false, null, false, null, null, null);
        _pendingReconnectMarkers.Clear();
        ShowReconnecting(false);
        _healthSamples.Clear();
        StopUptimeClock();
        var offMetricBrush = Brush("TextFillColorSecondaryBrush");
        SignalMetric.Text = Loc.T("metrics.signal", "-");
        SignalMetric.Foreground = offMetricBrush;
        LossMetric.Text = Loc.T("metrics.radio_unknown");
        LossMetric.Foreground = offMetricBrush;
        StabilityMetric.Text = Loc.T("metrics.waiting");
        StabilityMetric.Foreground = offMetricBrush;
        RefreshAllSettingStates();

        foreach (var row in _paired)
        {
            row.ApplyFrom(row.With(connected: false, streaming: false, connecting: false));
        }
    }

    private void OnCommandFinished(string command)
    {
        switch (command)
        {
            case "adapter":
                Busy.IsActive = false;
                if (_adapterOn)
                {
                    if (_startupReconnectActive)
                    {
                        // The status response supplies paired devices with
                        // enough information for a direct connection. Waiting
                        // for a general discovery scan added 6-11 seconds to a
                        // background launch even though the bond already holds
                        // the address and address type.
                        StartupReconnectTick();
                        if (_startupReconnectActive || Busy.IsActive || _connectedAddress is not null) break;
                    }
                    // Scanning is what the user came for; it follows the radio
                    // coming up without anyone having to ask for it.
                    StartScan();
                }
                break;

            case "scan":
                Busy.IsActive = false;
                ScanStatus.Text = _found.Count == 0
                    ? Loc.T("status.none_found")
                    : Loc.T("status.found", _found.Count);
                break;

            case "connect":
                Busy.IsActive = false;
                ShowReconnecting(false);
                foreach (var row in _paired)
                {
                    if (row.Connecting && !row.Connected) row.ApplyFrom(row.With(connecting: false));
                }
                foreach (var row in _found)
                {
                    if (row.Connecting && !row.Connected) row.ApplyFrom(row.With(connecting: false));
                }
                break;

            case "disconnect":
                _disconnecting = false;
                Busy.IsActive = false;
                ShowReconnecting(false);
                foreach (var row in _paired)
                {
                    if (row.Connecting || (_connectedAddress is null && (row.Connected || row.Streaming)))
                        row.ApplyFrom(row.With(connected: false, streaming: false, connecting: false));
                }
                foreach (var row in _found)
                {
                    if (row.Connecting || (_connectedAddress is null && (row.Connected || row.Streaming)))
                        row.ApplyFrom(row.With(connected: false, streaming: false, connecting: false));
                }
                break;

            case "forget":
                Busy.IsActive = false;
                break;
        }
    }

    private void OnCommandFailed(string command)
    {
        Busy.IsActive = false;

        if (command == "connect")
        {
            foreach (var row in _paired)
            {
                if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
            }
            foreach (var row in _found)
            {
                if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
            }
        }
        else if (command == "scan")
        {
            ScanStatus.Text = Loc.T("status.scan_failed");
        }
    }

    // ---------------------------------------------------------------- devices

    private void ShowPaired(JsonElement message)
    {
        if (!message.TryGetProperty("paired", out var paired))
        {
            return;
        }

        if (message.TryGetProperty("connectedAddress", out var connEl) && connEl.ValueKind == JsonValueKind.String)
        {
            var connAddr = connEl.GetString();
            if (!string.IsNullOrWhiteSpace(connAddr))
            {
                _connectedAddress = connAddr;
            }
        }
        else if (message.TryGetProperty("connected", out var isConnEl) &&
                 isConnEl.ValueKind == JsonValueKind.False &&
                 !Busy.IsActive)
        {
            _connectedAddress = null;
        }
        var backendStreaming = message.TryGetProperty("streaming", out var strEl) &&
                               strEl.ValueKind == JsonValueKind.True;

        var rows = paired.EnumerateArray().Select(device =>
        {
            var address = Text(device, "address");
            var previous = _paired.FirstOrDefault(row => AddressesMatch(row.Address, address));
            var reported = Text(device, "name");
            var isConnected = AddressesMatch(address, _connectedAddress ?? "");
            return new DeviceRow
            {
                Address = address,
                Name = UsefulDeviceName(reported, address) ? reported : previous?.Name ?? address,
                LeAudio = device.GetProperty("leAudio").GetBoolean() || previous?.LeAudio == true,
                Paired = true,
                Connected = isConnected,
                Streaming = isConnected && (backendStreaming || previous?.Streaming == true),
                Connecting = !isConnected && previous?.Connecting == true,
                Rssi = previous?.Rssi ?? 0,
            };
        }).ToList();

        // Updated in place rather than cleared and refilled. Clearing tears down
        // every container the list view has built and rebuilds them in the same
        // frame, and a row that arrives mid-teardown draws with nothing in it -
        // an icon, a gap and two buttons, which is what a "bugged" device row
        // actually is.
        for (var index = _paired.Count - 1; index >= 0; index--)
        {
            if (!rows.Any(row => AddressesMatch(row.Address, _paired[index].Address)))
            {
                _paired.RemoveAt(index);
            }
        }
        for (var index = 0; index < rows.Count; index++)
        {
            var existing = _paired
                .Select((row, at) => (row, at))
                .FirstOrDefault(pair => AddressesMatch(pair.row.Address, rows[index].Address),
                                (null!, -1));
            if (existing.at < 0)
            {
                _paired.Insert(Math.Min(index, _paired.Count), rows[index]);
            }
            else if (existing.at != index)
            {
                _paired.Move(existing.at, index);
                existing.row.ApplyFrom(rows[index]);
            }
            else
            {
                existing.row.ApplyFrom(rows[index]);
            }
        }

        var pairedAddresses = rows.Select(row => row.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = _found.Count - 1; index >= 0; index--)
        {
            if (pairedAddresses.Contains(_found[index].Address))
                _found.RemoveAt(index);
        }

        PairedSection.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        _pairedStatusReady = true;
        // On launch, connect directly from the bond as soon as the
        // adapter's status arrives. The normal timer remains a fallback for a
        // headset that is switched on later.
        if (_startupReconnectActive)
        {
            StartupReconnectTick();
        }
    }

    private void PromoteToPaired(string address, string reportedName, bool leAudio, bool connected)
    {
        if (string.IsNullOrWhiteSpace(address)) return;

        var found = _found.FirstOrDefault(row => AddressesMatch(row.Address, address));
        if (found is not null) _found.Remove(found);

        var existing = _paired.FirstOrDefault(row => AddressesMatch(row.Address, address));
        var source = existing ?? found ?? new DeviceRow { Address = address, Name = address };
        var name = UsefulDeviceName(reportedName, address) ? reportedName : source.Name;
        var promoted = source.With(
            name: name,
            leAudio: leAudio || source.LeAudio,
            paired: true,
            connected: connected,
            connecting: !connected && source.Connecting,
            streaming: connected && source.Streaming);

        if (existing is null)
            _paired.Add(promoted);
        else
            existing.ApplyFrom(promoted);

        PairedSection.Visibility = Visibility.Visible;
    }

    private void AddDevice(JsonElement message)
    {
        var address = Text(message, "address");
        var alreadyKnown = _paired.Any(p => AddressesMatch(p.Address, address));

        // A paired device is already listed above; showing it twice is noise.
        // Its signal strength is still worth having, so it is folded in.
        if (alreadyKnown)
        {
            var reported = Text(message, "name");
            Update(address, row => row.With(
                name: UsefulDeviceName(reported, address) ? reported : row.Name,
                leAudio: message.GetProperty("leAudio").GetBoolean() || row.LeAudio,
                rssi: message.GetProperty("rssi").GetInt32()));
            return;
        }

        var existing = _found.FirstOrDefault(d => AddressesMatch(d.Address, address));
        var reportedName = Text(message, "name");
        if (UsefulDeviceName(reportedName, address)) _discoveredNames[address] = reportedName.Trim();
        var name = _discoveredNames.GetValueOrDefault(address) ?? existing?.Name ?? address;
        var newRow = (existing ?? new DeviceRow { Address = address }).With(
            name: name,
            rssi: message.GetProperty("rssi").GetInt32(),
            leAudio: message.GetProperty("leAudio").GetBoolean() || existing?.LeAudio == true,
            paired: message.GetProperty("paired").GetBoolean() || existing?.Paired == true,
            connected: AddressesMatch(address, _connectedAddress ?? "") || existing?.Connected == true);

        if (existing is not null)
        {
            var oldIndex = _found.IndexOf(existing);
            // Most advertisements only change RSSI. Update that text in place,
            // preserving the row, hover/focus and the button under the pointer.
            if (existing.Name == newRow.Name && existing.LeAudio == newRow.LeAudio &&
                existing.Paired == newRow.Paired && existing.Connected == newRow.Connected)
            {
                existing.UpdateSignal(newRow.Rssi);
                return;
            }
            var oldRank = Rank(existing);
            existing.ApplyFrom(newRow);
            if (oldRank == Rank(existing)) return;
            var target = _found.Take(oldIndex).Count(row => Rank(row) <= Rank(existing));
            if (target != oldIndex) _found.Move(oldIndex, target);
            return;
        }

        // Named devices first; discovery order stays stable within each group.
        // Signal strength and subsequent advertisements never reorder the list.
        var insertAt = 0;
        while (insertAt < _found.Count && Rank(_found[insertAt]) <= Rank(newRow)) insertAt++;
        _found.Insert(insertAt, newRow);
    }

    private static int Rank(DeviceRow row) => UsefulDeviceName(row.Name, row.Address) ? 0 : 1;

    private static bool AddressesMatch(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Applies a change to whichever list holds this device.</summary>
    private void Update(string? address, Func<DeviceRow, DeviceRow> change)
    {
        if (string.IsNullOrEmpty(address))
        {
            return;
        }

        foreach (var list in new[] { _paired, _found })
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (AddressesMatch(list[i].Address, address))
                {
                    var current = list[i];
                    var updated = change(current);
                    if (current.Name == updated.Name && current.LeAudio == updated.LeAudio &&
                        current.Paired == updated.Paired && current.Connected == updated.Connected &&
                        current.Connecting == updated.Connecting && current.Streaming == updated.Streaming)
                        current.UpdateSignal(updated.Rssi);
                    else
                        current.ApplyFrom(updated);
                }
            }
        }
    }

    // --------------------------------------------------------------- settings

    /// <summary>Shows, on every page, that a connection is being worked on.</summary>
    /// <remarks>
    /// Three places said this and none of them said it everywhere: the device
    /// row went to "Connecting…", the log printed a line that scrolls away, and
    /// the settings page - the page somebody is looking at when a change causes
    /// the reconnect - said nothing at all. So a reconnect after a settings
    /// change looked like the app having stopped responding.
    /// </remarks>
    private void ShowReconnecting(bool active, string? detail = null)
    {
        Busy.IsActive = active;

        if (active)
        {
            StabilityMetric.Foreground = Brush("SystemFillColorCautionBrush");
            StabilityMetric.Text = detail ?? Loc.T("metrics.reconnecting");

            SettingsNotice.Severity = InfoBarSeverity.Informational;
            SettingsNotice.Message = detail ?? Loc.T("settings.reconnecting");
            SettingsNotice.ActionButton = null;
            SettingsNotice.IsOpen = true;
            _reconnectNoticeOwned = true;
            return;
        }

        if (_reconnectNoticeOwned)
        {
            _reconnectNoticeOwned = false;
            SettingsNotice.IsOpen = false;
        }
    }

    /// <summary>
    /// Says, while something is connected, that stream settings need a reconnect
    /// - and offers one.
    /// </summary>
    private void ShowConnectedHint()
    {
        // Truthful Settings UI: only raise the top banner when settings genuinely
        // differ from the active connected stream/ACL/adapter. Never nag on a clean connect.
        RefreshAllSettingStates();
    }

    /// <summary>
    /// One extensible source of truth for category identity, grouping, visuals
    /// and contents. Adding a category is one entry here; layout and filters
    /// consume the metadata rather than maintaining their own parallel lists.
    /// </summary>
    private sealed record SectionDefinition(
        string Id, string Group, int Panel, string TitleKey, string SubtitleKey,
        string Glyph, SolidColorBrush Accent, string[] Keys);

    private static readonly SectionDefinition[] Sections =
    {
        // In the application panel rather than beside the codec, and first in
        // it. These are the controls somebody reaches for while listening -
        // source, channels, balance, volume - and they were sitting under two
        // panels of radio parameters nobody touches twice. Kept first in this
        // array because that is what puts it at the top of its panel.
        new("playback", "application", 2, "section.playback", "section.playback.sub", "\uE767", Accent(45, 140, 255),
            new[] { "audio_context", "playback_source", "audio_mode", "swap_channels", "balance", "gain", "eq_bands", "eq_enabled", "eq_smooth", "media_controls_enabled" }),
        new("codec", "audio", 0, "section.codec", "section.codec.sub", "\uE8D6", Accent(145, 102, 224),
            new[] { "rate_hz", "frame_ms", "octets" }),
        new("radio", "audio", 0, "section.radio", "section.radio.sub", "\uE701", Accent(0, 168, 120),
            new[] { "phy", "acl_phy", "retransmissions", "max_latency_ms", "presentation_delay_ms",
                    "idle_link_latency" }),
        new("connection", "connection", 1, "section.connection", "section.connection.sub", "\uE702", Accent(245, 158, 11),
            new[] { "device", "reconnect_enabled", "reconnect_interval_s", "reconnect_window_min",
                    "startup_reconnect_enabled", "link_timeout_s" }),
        new("recovery", "connection", 1, "section.recovery", "section.recovery.sub", "\uE777", Accent(0, 168, 120),
            new[] { "audio_recovery_enabled", "audio_recovery_interval_s", "audio_recovery_window_min",
                    "weak_signal_pause_enabled", "weak_signal_pause_dbm" }),
        new("sharing", "connection", 1, "section.sharing", "section.sharing.sub", "", Accent(99, 102, 241),
            new[] { "multipoint_yield_enabled", "idle_timeout_min" }),
        new("microphone", "connection", 1, "section.microphone", "section.microphone.sub", "\uE720", Accent(224, 82, 141),
            new[] { "microphone_mode", "microphone_quality", "microphone_target",
                    "microphone_gain", "monitor_enabled", "monitor_source", "monitor_mode", "monitor_gain" }),
        new("application", "application", 2, "section.application", "section.application.sub", "\uE8A7", Accent(20, 184, 166),
            new[] { "run_in_background", "start_with_windows" }),
        new("diagnostics", "application", 2, "section.tuning", "section.tuning.sub", "\uE713", Accent(100, 116, 139),
            new[] { "link_metrics", "battery_poll_min", "diagnostics", "command_style" }),
    };

    private static readonly SectionDefinition OtherSection = new(
        "other", "application", 2, "section.other", "section.other", "\uE946", Accent(90, 140, 200), Array.Empty<string>());

    private static readonly SectionDefinition LanguageSection = new(
        "language", "language", 0, "section.language", "section.language.sub", "\uE774",
        Accent(99, 102, 241), new[] { "language" });

    private void ShowSettings(JsonElement message)
    {
        var shape = string.Join(",", message.GetProperty("knobs")
            .EnumerateArray()
            .Select(k => Text(k, "key") + (k.TryGetProperty("options", out var options)
                ? options.GetRawText()
                : "")));

        // Rebuilding on every reply throws away whatever is being edited right
        // now. The page only needs rebuilding when the set of settings changes;
        // still refresh active-state highlights so reopening Settings is never stale.
        if (shape == _settingsShape && _settingCards.Count > 0)
        {
            foreach (var k in message.GetProperty("knobs").EnumerateArray())
            {
                _settingValues[Text(k, "key")] = Text(k, "value");
            }
            if (_settingValues.TryGetValue("preset", out var currentPreset))
            {
                _customPreset = currentPreset == "custom";
            }
            RefreshAllSettingStates();
            return;
        }
        _settingsShape = shape;

        _populating = true;
        SettingsHost.Children.Clear();
        SettingsHost.ColumnDefinitions.Clear();
        SettingsHost.RowDefinitions.Clear();
        _settingCards.Clear();
        _advancedSettingElements.Clear();
        _settingCardPanels.Clear();
        _savedMarkers.Clear();
        _codecNotes.Clear();
        _settingRows.Clear();
        PresetHost.Children.Clear();
        var statistics = new StackPanel();
        _settingsStatistics = new ScrollViewer
        {
            Content = statistics,
            MaxHeight = 160,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Visibility = SettingsStatisticsButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed,
        };
        _activeConfiguration = new TextBlock { Text = _activeConfigurationText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), FontSize = 12 };
        ToolTipService.SetToolTip(_activeConfiguration, "Aktivní potvrzená konfigurace / Active confirmed configuration");
        statistics.Children.Add(_activeConfiguration);
        _preflightStatus = new TextBlock { Text = _preflightText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), FontSize = 12 };
        statistics.Children.Add(_preflightStatus);
        _radioPowerStatus = new TextBlock { Text = _radioPowerText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), FontSize = 12 };
        ToolTipService.SetToolTip(_radioPowerStatus, Loc.T("radio.explanation"));
        statistics.Children.Add(_radioPowerStatus);
        PresetHost.Children.Add(_settingsStatistics);
        _presetBox = null;
        LanguageHost.Children.Clear();
        ShowConnectedHint();

        var knobs = message.GetProperty("knobs")
            .EnumerateArray()
            .ToDictionary(k => Text(k, "key"));

        _settingValues.Clear();
        foreach (var (key, knob) in knobs)
        {
            _settingValues[key] = Text(knob, "value");
        }
        if (knobs.TryGetValue("language", out var languageKnob))
        {
            Loc.SetLanguage(Text(languageKnob, "value"));
            Loc.Apply(Nav);
        }
        _customPreset = knobs.TryGetValue("preset", out var presetKnob)
            && Text(presetKnob, "value") == "custom";
        _runInBackground = knobs.TryGetValue("run_in_background", out var backgroundKnob) && Text(backgroundKnob, "value") is "true" or "1";

        if (knobs.TryGetValue("start_with_windows", out var startWithWindowsKnob)
            && Text(startWithWindowsKnob, "value") is "true" or "1")
        {
            try { SetStartupEnabled(true); } catch { }
        }

        _startupReconnectEnabled = !knobs.TryGetValue("startup_reconnect_enabled", out var startupReconnectKnob)
            || Text(startupReconnectKnob, "value") is "true" or "1";
        _preferredDevice = knobs.TryGetValue("device", out var deviceKnob)
            ? Text(deviceKnob, "value")
            : "";

        var placed = new HashSet<string>();

        if (knobs.TryGetValue("preset", out presetKnob))
        {
            PresetHost.Children.Add(BuildMainPreset(Text(presetKnob, "value"),
                Text(presetKnob, "description"), Text(presetKnob, "scope")));
            placed.Add("preset");
        }

        // Language is a first-class page in the main navigation. It still uses
        // the same setting renderer and protocol as every other knob, but it no
        // longer appears as an unrelated card among audio settings.
        if (knobs.TryGetValue("language", out languageKnob))
        {
            LanguageHost.Children.Add(BuildSection(LanguageSection, new[] { languageKnob }));
            placed.Add("language");
        }

        foreach (var section in Sections)
        {
            var present = section.Keys.Where(knobs.ContainsKey).ToList();
            if (present.Count == 0)
            {
                continue;
            }

            var card = BuildSection(section, present.Select(key => knobs[key]));
            if (section.Id == "diagnostics")
            {
                _advancedSettingElements.Add(card);
                card.Visibility = AdvancedSettingsButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            }
            _settingCards.Add(card);
            _settingCardPanels[card] = section.Panel;
            foreach (var key in present) placed.Add(key);
        }

        // Anything the core knows about but this list has not been taught yet.
        // Better shown in a leftover section than silently missing.
        var leftovers = knobs.Where(pair => !placed.Contains(pair.Key)).ToList();
        if (leftovers.Count > 0)
        {
            var card = BuildSection(OtherSection, leftovers.Select(x => x.Value));
            _settingCards.Add(card);
            _settingCardPanels[card] = OtherSection.Panel;
        }

        _populating = false;
        LayoutSettingsCards();
        RefreshAllSettingStates();
    }

    private static DeviceRow? SelectStartupCandidate(IEnumerable<DeviceRow> paired,
        string preferred, Func<string, bool> allowed)
    {
        var candidates = paired.Where(row => allowed(row.Address)).ToList();
        return candidates.FirstOrDefault(row => string.Equals(row.Address, preferred, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(row => row.LeAudio);
    }

    private static bool UsefulDeviceName(string name, string address) =>
        !string.IsNullOrWhiteSpace(name) &&
        !System.Text.RegularExpressions.Regex.IsMatch(name.Trim(), @"\A(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2}\z|\A[0-9a-fA-F]{12}\z") &&
        !string.Equals(name, address, StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("unnamed", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("bez jmena", StringComparison.OrdinalIgnoreCase) &&
        !name.Contains("bez jména", StringComparison.OrdinalIgnoreCase);

    private FrameworkElement BuildSection(SectionDefinition section, IEnumerable<JsonElement> knobs)
    {
        var content = new StackPanel { Spacing = 0 };
        var subtitle = Loc.T(section.SubtitleKey);
        var localizedTitle = Loc.T(section.TitleKey);
        var accent = section.Accent;
        var heading = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, 0, 8) };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = accent,
            Child = new FontIcon
            {
                Glyph = section.Glyph,
                FontSize = 16,
                Foreground = Brush("TextOnAccentFillColorPrimaryBrush"),
            },
        };
        heading.Children.Add(icon);

        var headingText = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        headingText.Children.Add(new TextBlock
        {
            Text = localizedTitle,
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        headingText.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 11,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        Grid.SetColumn(headingText, 1);
        heading.Children.Add(headingText);
        content.Children.Add(heading);
        content.Children.Add(new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Background = accent,
            Opacity = 0.72,
            Margin = new Thickness(0, 2, 0, 4),
        });

        foreach (var knob in knobs)
        {
            var key = Text(knob, "key");
            if (key is "eq_enabled" or "eq_smooth")
            {
                continue;
            }
            var row = Build(knob);
            if (IsAdvancedSetting(key))
            {
                _advancedSettingElements.Add(row);
                row.Visibility = AdvancedSettingsButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            }
            content.Children.Add(row);
        }

        return new Border
        {
            Background = Brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(18, 16, 18, 8),
            VerticalAlignment = VerticalAlignment.Top,
            Child = content,
        };
    }

    private static SolidColorBrush Accent(byte r, byte g, byte b) =>
        new(Windows.UI.Color.FromArgb(255, r, g, b));

    private FrameworkElement BuildMainPreset(string value, string description, string scope)
    {
        var accent = Accent(45, 140, 255);
        var grid = new Grid { ColumnSpacing = 10 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star),
            MaxWidth = 380,
        });

        grid.Children.Add(new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(7), Background = accent,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = "\uE9D9", FontSize = 14,
                Foreground = Brush("TextOnAccentFillColorPrimaryBrush"),
            },
        });

        // The same shape as every other setting: a name and a question mark.
        // The description used to sit underneath, trimmed to one line with an
        // ellipsis - which meant the sentence explaining the most important
        // control on the page was the one sentence nobody could finish reading.
        var labels = NameWithHelp(Loc.T("settings.main_preset"),
            BuildKnobHelp("preset", description, scope), 14,
            Microsoft.UI.Text.FontWeights.SemiBold);
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);

        var control = new Grid { VerticalAlignment = VerticalAlignment.Stretch, ColumnSpacing = 8 };
        control.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        control.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _presetBox = Choice("preset", value, new[]
        {
            // One automatic choice, and it is Android's priority list rather
            // than a preset of ours. The four that used to be here described
            // what the Windows driver asks for; keeping them alongside the
            // Android path meant a stream could come from either with nothing
            // saying which. Custom stays: choosing inside what the headphones
            // published is the reason this program exists.
            ("range", Loc.T("choice.range")),
                ("google", Loc.T("choice.google")),
            ("custom", Loc.T("choice.custom")),
        });
        _presetBox.VerticalAlignment = VerticalAlignment.Center;
        _presetBox.HorizontalAlignment = HorizontalAlignment.Stretch;
        _presetBox.MinWidth = 190;
        control.Children.Add(_presetBox);
        var presetMarker = new TextBlock
        {
            Text = "●",
            FontSize = 11,
            Opacity = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush("SystemFillColorSuccessBrush"),
        };
        Grid.SetColumn(presetMarker, 1);
        control.Children.Add(presetMarker);
        _savedMarkers["preset"] = presetMarker;
        RestorePendingMarker("preset", presetMarker);
        Grid.SetColumn(control, 2);
        grid.Children.Add(control);

        // Keep the preset readable in narrow windows without imposing a fixed
        // width on the description. The selector moves below the labels rather
        // than squeezing or clipping translated text.
        void ArrangePreset(double width)
        {
            var compact = width > 0 && width < 720;
            Grid.SetRow(control, compact ? 1 : 0);
            Grid.SetColumn(control, compact ? 0 : 2);
            Grid.SetColumnSpan(control, compact ? 3 : 1);
            control.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(0);
            _presetBox.MinWidth = compact ? 0 : 190;
        }
        grid.SizeChanged += (_, e) => ArrangePreset(e.NewSize.Width);
        ArrangePreset(grid.ActualWidth);

        var presetStateNote = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 4, 0, 0),
        };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(presetStateNote, grid.RowDefinitions.Count - 1);
        Grid.SetColumnSpan(presetStateNote, 3);
        grid.Children.Add(presetStateNote);

        var presetBorder = new Border
        {
            Background = Brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = accent, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6),
            Child = grid,
        };
        _settingRows["preset"] = new SettingRowVisual(presetBorder, _presetBox, presetMarker, presetStateNote, IsPresetCard: true);
        return presetBorder;
    }


    private void LayoutSettingsCards()
    {
        if (_settingCards.Count == 0) return;

        // Detach cards before their former parents are discarded. A visual can
        // only have one parent; rebuilding after a language change reuses the
        // same card instances until the fresh model arrives.
        DetachSettingsCards(SettingsHost);
        SettingsHost.Children.Clear();
        SettingsHost.ColumnDefinitions.Clear();
        SettingsHost.RowDefinitions.Clear();
        SettingsHost.MaxWidth = double.PositiveInfinity;
        SettingsHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        var panelColumns = SettingsColumnCount(SettingsHost.ActualWidth);
        _settingsPanelColumns = panelColumns;
        var panelRows = (int)Math.Ceiling(3d / panelColumns);
        for (var row = 0; row < panelRows; row++)
            SettingsHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        for (var column = 0; column < panelColumns; column++)
            SettingsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var panelTitles = new[]
        {
            ("settings.panel.quality", "settings.panel.quality.sub", Accent(145, 102, 224)),
            ("settings.panel.connection", "settings.panel.connection.sub", Accent(245, 158, 11)),
            ("settings.panel.application", "settings.panel.application.sub", Accent(20, 184, 166)),
        };
        var stacks = new List<StackPanel>();
        for (var panelIndex = 0; panelIndex < 3; panelIndex++)
        {
            var stack = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Top };
            var panel = SettingsPanel(panelTitles[panelIndex].Item1, panelTitles[panelIndex].Item2,
                panelTitles[panelIndex].Item3, stack);
            Grid.SetColumn(panel, panelIndex % panelColumns);
            Grid.SetRow(panel, panelIndex / panelColumns);
            if (panelColumns == 2 && panelIndex == 2) Grid.SetColumnSpan(panel, 2);
            SettingsHost.Children.Add(panel);
            stacks.Add(stack);
        }
        foreach (var card in _settingCards)
            stacks[Math.Clamp(_settingCardPanels.GetValueOrDefault(card), 0, 2)].Children.Add(card);
    }

    private static int SettingsColumnCount(double width) => width switch
    {
        >= 1050 => 3,
        >= 700 => 2,
        _ => 1,
    };

    private void SettingsHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var columns = SettingsColumnCount(e.NewSize.Width);
        if (_settingCards.Count > 0 && columns != _settingsPanelColumns)
            LayoutSettingsCards();
    }

    private void AboutDetailsGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width > 0 && e.NewSize.Width < 800;
        Grid.SetRow(AboutAseCard, 0);
        Grid.SetColumn(AboutAseCard, 0);
        Grid.SetColumnSpan(AboutAseCard, compact ? 2 : 1);
        Grid.SetRow(AboutWindowsCard, compact ? 1 : 0);
        Grid.SetColumn(AboutWindowsCard, compact ? 0 : 1);
        Grid.SetColumnSpan(AboutWindowsCard, compact ? 2 : 1);
    }

    private void AboutMappingGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width > 0 && e.NewSize.Width < 800;
        Grid.SetRow(AboutMappingCard, 0);
        Grid.SetColumn(AboutMappingCard, 0);
        Grid.SetColumnSpan(AboutMappingCard, compact ? 2 : 1);
        Grid.SetRow(AboutStackCard, compact ? 1 : 0);
        Grid.SetColumn(AboutStackCard, compact ? 0 : 1);
        Grid.SetColumnSpan(AboutStackCard, compact ? 2 : 1);
    }

    private void AboutTimingGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width > 0 && e.NewSize.Width < 800;
        Grid.SetRow(AboutTimingCard, 0);
        Grid.SetColumn(AboutTimingCard, 0);
        Grid.SetColumnSpan(AboutTimingCard, compact ? 2 : 1);
        Grid.SetRow(AboutSharingCard, compact ? 1 : 0);
        Grid.SetColumn(AboutSharingCard, compact ? 0 : 1);
        Grid.SetColumnSpan(AboutSharingCard, compact ? 2 : 1);
    }

    private FrameworkElement SettingsPanel(string titleKey, string subtitleKey,
        SolidColorBrush accent, StackPanel content)
    {
        var panel = new Grid { RowSpacing = 10 };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var title = new Grid { ColumnSpacing = 10 };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        title.Children.Add(new Border { Background = accent, CornerRadius = new CornerRadius(2) });
        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock
        {
            Text = Loc.T(titleKey), FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        text.Children.Add(new TextBlock
        {
            Text = Loc.T(subtitleKey), FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("TextFillColorSecondaryBrush"),
        });
        Grid.SetColumn(text, 1);
        title.Children.Add(text);
        var header = new Border
        {
            Background = Brush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
            Padding = new Thickness(14, 10, 14, 10), Child = title,
        };
        panel.Children.Add(header);

        var scroller = SettingsScroller(content, new Thickness(0, 0, 8, 0));
        Grid.SetRow(scroller, 1);
        panel.Children.Add(scroller);
        return panel;
    }

    private static ScrollViewer SettingsScroller(UIElement content, Thickness padding) => new()
    {
        Content = content,
        Padding = padding,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollMode = ScrollMode.Enabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollMode = ScrollMode.Disabled,
        ZoomMode = ZoomMode.Disabled,
    };

    private void DetachSettingsCards(DependencyObject root)
    {
        foreach (var stack in Descendants(root).OfType<StackPanel>())
        {
            // Remove only top-level cards. Section contents also contain Border
            // separators and setting rows and must remain untouched.
            foreach (var card in _settingCards.Where(stack.Children.Contains).ToList())
                stack.Children.Remove(card);
        }

        static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }
    }

    private FrameworkElement Build(JsonElement knob)
    {
        var options = knob.TryGetProperty("options", out var values)
            ? values.EnumerateArray()
                .Select(option => (Text(option, "value"), Text(option, "label")))
                .ToArray()
            : Array.Empty<(string, string)>();
        return BuildKnob(Text(knob, "key"), Text(knob, "value"),
            Text(knob, "description"), Text(knob, "scope"), options);
    }

    private static Microsoft.UI.Xaml.Media.Brush Brush(string key) =>
        (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[key];

    private FrameworkElement BuildKnob(string key, string value, string description, string scope,
        (string Value, string Label)[] dynamicOptions)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // The name, and a question mark that holds everything else.
        //
        // Three stacked paragraphs under every single setting made the page
        // roughly four times taller than the controls needed and turned it into
        // something to be scrolled past rather than read. The explanation still
        // matters - especially "this only takes effect after reconnecting",
        // which is the whole reason the backend reports a scope at all - so it
        // moves one click away rather than being deleted.
        var labels = NameWithHelp(Label(key), BuildKnobHelp(key, description, scope), 14,
            Microsoft.UI.Text.FontWeights.Normal, BuildPowerHint(key));
        Grid.SetColumn(labels, 0);
        grid.Children.Add(labels);

        FrameworkElement control = key switch
        {
            "language" => LanguageControl(value),
            "preset" => Choice(key, value, new[]
            {
                ("range", Loc.T("choice.range")),
                ("google", Loc.T("choice.google")),
                ("custom", Loc.T("choice.custom")),
            }),
            "audio_context" => Choice(key, value, new[]
            {
                ("media", Loc.T("choice.context_media")),
                ("game", Loc.T("choice.context_game")),
            }),
            // Every rate LC3 defines, so a better headset than the author's is
            // not limited by a list written against one device. 48 kHz is the
            // codec's ceiling - Bluetooth LE Audio does not define LC3 above it,
            // whatever a driver specification sheet says about the speakers - so
            // there is nothing honest to put beyond it. Anything the connected
            // device did not publish is marked rather than hidden: PAC records
            // are frequently incomplete, and a value worth trying should be
            // reachable.
            "rate_hz" => Choice(key, value, new[]
                { "48000", "32000", "24000", "16000", "8000" }),
            "frame_ms" => Choice(key, value, new[] { "10", "7.5" }),
            "phy" => Choice(key, value, new[] { "2M", "1M" }),
            "acl_phy" => Choice(key, value, new[] { ("auto", Loc.T("choice.acl_auto")), ("1M", "1M"), ("2M", "2M") }),
            "octets" => SliderNumber(key, value, 20, 155, 1, Loc.T("slider.economical"), Loc.T("slider.detail")),
            "retransmissions" => SliderNumber(key, value, 0, 15, 1, Loc.T("slider.faster"), Loc.T("slider.resilient")),
            "max_latency_ms" => SliderNumber(key, value, 5, 200, 5, Loc.T("slider.lower_latency"), Loc.T("slider.more_headroom")),
            "presentation_delay_ms" => SliderNumber(key, value, 10, 200, 5, Loc.T("slider.faster"), Loc.T("slider.stable")),
            "gain" => SliderNumber(key, value, 0, 2, 0.05, Loc.T("slider.silent"), Loc.T("slider.boost")),
            "eq_bands" => BuildEqualizerControl(value),
            "balance" => SliderNumber(key, value, -50, 50, 1, Loc.T("slider.left"), Loc.T("slider.right")),
            "link_timeout_s" => SliderNumber(key, value, 2, 32, 1, Loc.T("slider.drop_sooner"), Loc.T("slider.survive_range")),
            "battery_poll_min" => SliderNumber(key, value, 0, 60, 1, Loc.T("slider.never_ask"), Loc.T("slider.rarely")),
            "idle_link_latency" => SliderNumber(key, value, 0, 30, 1, Loc.T("slider.untouched"), Loc.T("slider.save_battery")),
            "idle_timeout_min" => SliderNumber(key, value, 0, 120, 1, Loc.T("slider.never"), Loc.T("slider.longer")),
            "reconnect_interval_s" or "audio_recovery_interval_s" => SliderNumber(key, value, 1, 60, 1, Loc.T("slider.often"), Loc.T("slider.gentle")),
            "reconnect_window_min" or "audio_recovery_window_min" => SliderNumber(key, value, 0, 1440, 1, Loc.T("slider.unlimited"), Loc.T("slider.limited")),
            "link_metrics" => Choice(key, value, new[]
            {
                ("off", Loc.T("choice.metrics_off")),
                ("signal", Loc.T("choice.metrics_signal")),
                ("full", Loc.T("choice.metrics_full")),
            }),
            "audio_mode" => Choice(key, value, new[]
            {
                ("stereo", Loc.T("choice.stereo")),
                ("mono", Loc.T("choice.mono")),
            }),
            "playback_source" or "monitor_source" when dynamicOptions.Length > 0 =>
                Choice(key, value, dynamicOptions),
            // Built from the paired list rather than typed. An address entered by
            // hand is one transposed character away from silently matching
            // nothing, and a setting that fails that quietly is worse than none.
            "device" => Choice(key, value, PreferredDeviceOptions(value)),
            "microphone_mode" => Choice(key, value, new[]
            {
                ("off", Loc.T("choice.mic_off")),
                ("on", Loc.T("choice.mic_on")),
            }),
            "microphone_quality" => Choice(key, value, new[]
            {
                ("voice", Loc.T("choice.mic_voice")),
                ("balanced", Loc.T("choice.mic_balanced")),
                ("high", Loc.T("choice.mic_high")),
            }),
            "microphone_target" => Choice(key, value, new[]
            {
                ("none", Loc.T("choice.mic_no_target")),
                ("vb-cable", Loc.T("choice.mic_vb_cable")),
                ("vb-cable-a", Loc.T("choice.mic_vb_cable_a")),
                ("vb-cable-b", Loc.T("choice.mic_vb_cable_b")),
            }),
            "monitor_mode" => Choice(key, value, new[]
            {
                ("mix", Loc.T("choice.monitor_mix")),
                ("replace", Loc.T("choice.monitor_replace")),
            }),
            "microphone_gain" => SliderNumber(key, value, 0, 2, 0.05, Loc.T("slider.silent"), Loc.T("slider.boost")),
            "monitor_gain" => SliderNumber(key, value, 0, 2, 0.05, Loc.T("slider.silent"), Loc.T("slider.boost")),
            "command_style" => Choice(key, value, new[]
            {
                ("class-device", Loc.T("choice.class_device")),
                ("windows-standard", Loc.T("choice.windows_command")),
                ("class-interface", Loc.T("choice.class_interface")),
            }),
            "audio_recovery_enabled" or "reconnect_enabled" or "startup_reconnect_enabled" or "diagnostics" or "swap_channels" or
                "multipoint_yield_enabled" or "media_controls_enabled" or
                "monitor_enabled" or "weak_signal_pause_enabled" or
                "run_in_background" or "start_with_windows" => Switch(key, value),
            "weak_signal_pause_dbm" => SliderNumber(key, value, -95, -65, 1, "-95 dBm", "-65 dBm"),
            _ => TextField(key, value),
        };

        // Preset-controlled values stay fully sharp and clickable. Editing one
        // transparently switches to Custom before saving the value; a control
        // that looks enabled must always actually be usable.
        if (PresetControlledKeys.Contains(key) && !_customPreset)
            ToolTipService.SetToolTip(control, Loc.T("settings.custom_on_edit"));

        control.VerticalAlignment = VerticalAlignment.Center;

        // A ToggleSwitch asks for 32 pixels of height and a width wide enough
        // for a header it does not have. Left alone it decides how tall every
        // row containing one is, and how far from its own label it sits.
        if (control is ToggleSwitch toggleControl)
        {
            toggleControl.MinWidth = 0;
            toggleControl.MinHeight = 0;
            toggleControl.VerticalContentAlignment = VerticalAlignment.Center;
        }

        // A tick beside the control that just saved. A page-wide banner cannot
        // say which of ten settings it meant, which is most of why saving felt
        // unreliable: it did save, and nothing said so next to the thing edited.
        var saved = new TextBlock
        {
            Text = Loc.T("common.saved"),
            FontSize = 11,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = Brush("SystemFillColorSuccessBrush"),
        };
        _savedMarkers[key] = saved;
        RestorePendingMarker(key, saved);

        // Codec values are the only ones a device can refuse outright, so they
        // are the only ones that carry this. It updates when capabilities
        // arrive and when the value changes, so it can never describe a value
        // that is no longer selected.
        TextBlock? fitNote = null;
        if (CodecJudgedKeys.Contains(key))
        {
            fitNote = new TextBlock
            {
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            _codecNotes[key] = fitNote;
        }

        // Only controls that genuinely need the width take a row of their own.
        //
        // Everything used to, because a ComboBox beside a three-line paragraph
        // re-wrapped the paragraph and made opening a menu look as if the card
        // had rearranged itself. The paragraph now lives behind the question
        // mark, so a name and a menu sit on one line and the page reads as a
        // list of settings rather than a wall of prose.
        //
        // Asked of the control rather than looked up in a list of keys kept
        // somewhere else: that list had to be edited every time a slider was
        // added, and forgetting produced a control too narrow to use with
        // nothing to explain why.
        var wide = (control as FrameworkElement)?.Tag as string == NeedsFullWidth;
        // The saved marker goes beside a control that shares its row, and below
        // one that does not.
        //
        // It was always below, and it keeps its space when invisible so the
        // layout does not jump the moment it appears. On a one-line row that
        // reserved space sat under the control and pushed it above the middle
        // of the row - every switch and menu ended up a few pixels higher than
        // the label it belonged to, which reads as sloppiness rather than as
        // the side effect of an invisible element it is.
        // The marker sits on the name row, at the far right, and shares nothing
        // with the control.
        //
        // It keeps its width while invisible, so the layout does not jump when
        // it appears - which means wherever it is put, it takes that space from
        // something. In front of the control it indented every menu; behind it,
        // it cropped every slider short of the card edge. On the name row there
        // is space going spare, and the control below can run the full width.
        var column = new Grid { VerticalAlignment = VerticalAlignment.Center };
        column.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        column.Children.Add(control);

        saved.HorizontalAlignment = HorizontalAlignment.Right;
        saved.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(saved, 1);
        labels.Children.Add(saved);

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(column);

        // Beside the label when there is room for both, underneath when there
        // is not.
        //
        // Three panels side by side leave each card about four hundred pixels
        // wide, and a name plus a menu does not fit in that: the name wrapped to
        // three lines and broke mid-word. Rather than pick one layout and make
        // the other window size look bad, the row measures itself - the same
        // thing the preset card and the About page already do.
        void Arrange(double width)
        {
            // Room for the longest name in this card plus a usable menu beside
            // it. Three panels inside a page capped at 1500 leave each card a
            // little over four hundred, which is enough - the previous figure of
            // 500 was above that, so every row stacked at the one window size
            // the layout was designed for and the page became a column of
            // full-width boxes.
            const double Together = 380;
            var stacked = wide || width < Together;

            Grid.SetColumnSpan(labels, stacked ? 2 : 1);
            Grid.SetRow(column, stacked ? 1 : 0);
            Grid.SetColumn(column, stacked ? 0 : 1);
            Grid.SetColumnSpan(column, stacked ? 2 : 1);
            column.Margin = stacked ? new Thickness(0, 6, 0, 0) : new Thickness(0);
            column.HorizontalAlignment = stacked
                ? HorizontalAlignment.Stretch
                : HorizontalAlignment.Right;

            if (control is ComboBox or TextBox)
            {
                control.HorizontalAlignment = stacked
                    ? HorizontalAlignment.Stretch
                    : HorizontalAlignment.Right;
                control.MinWidth = stacked ? 0 : 150;
                control.MaxWidth = stacked ? double.PositiveInfinity : 280;
            }
        }

        grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        Arrange(wide ? 0 : 420);

        // The capability warning gets its own full-width row underneath.
        //
        // It reads as a sentence, not a label, and a sentence wrapped into the
        // narrow right-hand column beside a dropdown comes out four words at a
        // time. It also has to be visible without opening anything: this is the
        // one thing on the page that says a value will be refused, and a
        // warning behind a question mark is a warning nobody sees in time.
        if (fitNote is not null)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(fitNote, grid.RowDefinitions.Count - 1);
            Grid.SetColumnSpan(fitNote, 2);
            fitNote.Margin = new Thickness(0, 4, 0, 0);
            grid.Children.Add(fitNote);
            ApplyCodecWarning(key, value, fitNote);
        }

        var stateNote = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 4, 0, 0),
        };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(stateNote, grid.RowDefinitions.Count - 1);
        Grid.SetColumnSpan(stateNote, 2);
        grid.Children.Add(stateNote);

        var rowBorder = new Border
        {
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 10, 0, 10),
            Child = grid,
        };
        _settingRows[key] = new SettingRowVisual(rowBorder, control, saved, stateNote);
        return rowBorder;
    }

    /// <summary>The paired headphones, plus "whichever is nearest".</summary>
    private (string Value, string Label)[] PreferredDeviceOptions(string current)
    {
        var options = new List<(string, string)> { ("", Loc.T("choice.device_any")) };
        options.AddRange(_paired.Select(row => (row.Address, $"{row.Name}  ·  {row.Address}")));

        // A device paired on this machine but not currently in the list would
        // otherwise be dropped from the menu, and selecting anything else would
        // silently discard the saved choice.
        if (current.Length > 0 && !options.Any(option =>
                string.Equals(option.Item1, current, StringComparison.OrdinalIgnoreCase)))
        {
            options.Add((current, current));
        }

        return options.ToArray();
    }

    /// <summary>
    /// How one value of a setting is written on its own control.
    /// </summary>
    /// <remarks>
    /// So advice about a setting can name the option the way the menu does. A
    /// note saying to choose "mono" when the menu offers "Mono - one channel"
    /// leaves the reader matching strings by eye.
    /// </remarks>
    private static string ValueLabel(string key, string value) => (key, value) switch
    {
        ("audio_mode", "mono") => Loc.T("choice.mono"),
        ("audio_mode", "stereo") => Loc.T("choice.stereo"),
        ("microphone_mode", "off") => Loc.T("choice.mic_off"),
        ("microphone_mode", "on") => Loc.T("choice.mic_on"),
        ("frame_ms", _) => $"{value} ms",
        ("phy", _) => value,
        // Numbers speak for themselves; the unit is already in the label.
        _ => value,
    };

    private static string Label(string key) => Loc.T("setting." + key);

    private static string Description(string key, string fallback)
    {
        var translated = Loc.T("desc." + key);
        return translated == "desc." + key ? fallback : translated;
    }

    private static string Scope(string scope) => scope switch
    {
        "applies immediately" => Loc.T("scope.immediately"),
        "applies after reconnecting the headphones" => Loc.T("scope.reconnect"),
        "applies after restarting the adapter" => Loc.T("scope.adapter"),
        _ => scope,
    };

    /// <summary>A setting name with its help button, laid out so neither crowds the other.</summary>
    /// <remarks>
    /// A grid rather than a horizontal stack. A stack gives every child its
    /// natural width and lets the row overflow, so a name longer than the column
    /// pushed the question mark off the edge and it was silently clipped - the
    /// explanation was there and simply unreachable. Here the name takes the
    /// slack and wraps; the button always keeps its place.
    /// </remarks>
    private static Grid NameWithHelp(string name, FrameworkElement help, double fontSize,
        Windows.UI.Text.FontWeight weight, FrameworkElement? power = null)
    {
        // Auto for the name, star for the space after it, so the buttons sit
        // immediately beside the text rather than at the far right of the
        // column - out there they stop reading as "help about this setting" and
        // start reading as stray controls.
        //
        // The catch is that an Auto column asks for the width the text wants on
        // one line, so a long name in a narrow card overflowed and was clipped:
        // "Playback capture sc", with the question mark sliced in half. The
        // measured width below is what stops that. It cannot be expressed
        // declaratively, because the answer depends on how wide the card turned
        // out to be.
        var row = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var text = new TextBlock
        {
            Text = name,
            FontSize = fontSize,
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(text);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        buttons.Children.Add(help);
        if (power is not null)
        {
            buttons.Children.Add(power);
        }

        Grid.SetColumn(buttons, 1);
        row.Children.Add(buttons);

        // Give the name everything except the room the buttons need. Without a
        // ceiling the Auto column reports the width of the whole name on one
        // line and the row is clipped instead of wrapping.
        row.SizeChanged += (_, e) =>
        {
            var reserved = (power is null ? 1 : 2) * 22 + 12;
            var available = e.NewSize.Width - reserved;
            text.MaxWidth = available > 40 ? available : 40;
        };

        return row;
    }

    /// <summary>
    /// The battery icon beside a setting, and what it costs the radio.
    /// </summary>
    /// <remarks>
    /// Shown only where there is something true to say. Most settings do not
    /// touch the radio at all, and a battery icon on all of them would make the
    /// few that matter invisible among the ones that do not.
    ///
    /// The figure is reserved airtime, computed from the configuration on the
    /// page - not a battery measurement, which this program has no way to take.
    /// The flyout says so, because a number that looks measured and is not is
    /// worse than no number.
    /// </remarks>
    private FrameworkElement? BuildPowerHint(string key)
    {
        if (!PowerEstimate.Affects(key, _settingValues))
        {
            return null;
        }

        var content = new StackPanel { Spacing = 8, MaxWidth = 320 };
        content.Children.Add(new TextBlock
        {
            Text = Loc.T("power.title"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        var saving = PowerEstimate.SavingIfCheapest(_settingValues, key);
        if (saving is { } share)
        {
            var cheapest = PowerEstimate.Cheapest(key);
            content.Children.Add(new TextBlock
            {
                Text = share < 0.005
                    ? Loc.T("power.already_cheapest")
                    : cheapest is null
                        ? Loc.T("power.saving", $"{share * 100:0}")
                        : Loc.T("power.saving_named", ValueLabel(key, cheapest), $"{share * 100:0}"),
                TextWrapping = TextWrapping.Wrap,
            });

            var duty = PowerEstimate.Airtime(_settingValues).DutyCycle;
            content.Children.Add(new TextBlock
            {
                Text = Loc.T("power.duty", $"{Math.Min(duty, 1.0) * 100:0.0}"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brush("TextFillColorSecondaryBrush"),
            });
        }

        if (PowerEstimate.Note(key, _settingValues) is { } noteKey)
        {
            content.Children.Add(new TextBlock
            {
                Text = Loc.T(noteKey),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        content.Children.Add(new Border
        {
            Height = 1,
            Background = Brush("CardStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 2, 0, 2),
        });
        content.Children.Add(new TextBlock
        {
            Text = Loc.T("power.caveat"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("TextFillColorTertiaryBrush"),
        });

        var button = new Button
        {
            // Battery10: the only one of the battery glyphs with enough fill to
            // still look like a battery rather than an empty rounded rectangle
            // at this size.
            Content = new FontIcon { Glyph = "\uE85A", FontSize = 13 },
            Padding = new Thickness(0),
            Width = 20,
            Height = 20,
            MinWidth = 20,
            CornerRadius = new CornerRadius(10),
            Background = Brush("SubtleFillColorTransparentBrush"),
            BorderThickness = new Thickness(0),
            Foreground = Brush("TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = new Flyout { Content = content },
        };

        AutomationProperties.SetName(button, Loc.T("power.title"));
        ToolTipService.SetToolTip(button, Loc.T("power.title"));
        return button;
    }

    /// <summary>
    /// The question mark beside a setting name, and the explanation behind it.
    /// </summary>
    /// <remarks>
    /// A flyout rather than a tooltip: a tooltip cannot be opened deliberately,
    /// disappears while it is being read, and never appears at all by keyboard
    /// or touch. This one opens on click, stays until dismissed, and is
    /// reachable by tab - so the explanation is genuinely available rather than
    /// technically present.
    ///
    /// The scope line is last and separated, because it answers a different
    /// question from the rest: not "what does this do" but "why has nothing
    /// changed yet".
    /// </remarks>
    private FrameworkElement BuildKnobHelp(string key, string description, string scope)
    {
        var content = new StackPanel { Spacing = 8, MaxWidth = 320 };
        content.Children.Add(new TextBlock
        {
            Text = Description(key, description),
            TextWrapping = TextWrapping.Wrap,
        });

        var tradeoff = Tradeoff(key);
        if (!string.IsNullOrEmpty(tradeoff))
        {
            content.Children.Add(new TextBlock
            {
                Text = tradeoff,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = Brush("TextFillColorSecondaryBrush"),
            });
        }

        content.Children.Add(new Border
        {
            Height = 1,
            Background = Brush("CardStrokeColorDefaultBrush"),
            Margin = new Thickness(0, 2, 0, 2),
        });
        content.Children.Add(new TextBlock
        {
            Text = Scope(scope),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = Brush("TextFillColorTertiaryBrush"),
        });

        var button = new Button
        {
            Content = new FontIcon { Glyph = "\uE9CE", FontSize = 12 },
            Padding = new Thickness(0),
            Width = 20,
            Height = 20,
            MinWidth = 20,
            CornerRadius = new CornerRadius(10),
            Background = Brush("SubtleFillColorTransparentBrush"),
            BorderThickness = new Thickness(0),
            Foreground = Brush("TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = new Flyout { Content = content },
        };

        // Named for screen readers and for the hover tooltip, so the button is
        // not an unlabelled circle to anyone who cannot see the glyph.
        AutomationProperties.SetName(button, Loc.T("settings.explain", Label(key)));
        ToolTipService.SetToolTip(button, Loc.T("settings.explain", Label(key)));

        return button;
    }

    private static string Tradeoff(string key)
    {
        var translated = Loc.T("trade." + key);
        return translated == "trade." + key ? "" : translated;
    }

    private ComboBox Choice(string key, string value, string[] options)
    {
        var box = StableComboBox();

        foreach (var option in options)
        {
            box.Items.Add(option);
        }

        // Keep an unsupported saved value visible until the user repairs it.
        // Showing the first option would claim a value the backend never saved.
        if (!options.Contains(value) && !string.IsNullOrWhiteSpace(value)) box.Items.Add(value);
        box.SelectedItem = string.IsNullOrWhiteSpace(value) ? options[0] : value;
        box.SelectionChanged += (_, _) => ApplyFromControl(key, box.SelectedItem as string ?? options[0]);
        return box;
    }

    private ComboBox Choice(string key, string value, (string Value, string Label)[] options)
    {
        var box = StableComboBox();
        foreach (var option in options)
        {
            box.Items.Add(TranslatedComboItem(option.Label, option.Value));
        }
        var selectedIndex = Array.FindIndex(options, option =>
            string.Equals(option.Value, value, StringComparison.OrdinalIgnoreCase));
        if (selectedIndex < 0 && !string.IsNullOrEmpty(value))
        {
            selectedIndex = Array.FindIndex(options, option =>
                option.Label.Equals(value, StringComparison.OrdinalIgnoreCase));
        }
        if (selectedIndex < 0 && !string.IsNullOrEmpty(value))
        {
            selectedIndex = Array.FindIndex(options, option =>
                option.Label.Contains(value, StringComparison.OrdinalIgnoreCase));
        }
        box.SelectedIndex = Math.Max(0, selectedIndex);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem item && item.Tag is string selected)
                ApplyFromControl(key, selected);
        };
        return box;
    }

    private FrameworkElement LanguageControl(string value)
    {
        var panel = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Tag = NeedsFullWidth,
        };
        var choices = Loc.Languages.ToArray();
        var box = StableComboBox();
        foreach (var language in choices)
            box.Items.Add(TranslatedComboItem(language.Name, language.Code));
        box.SelectedIndex = Math.Max(0, Array.FindIndex(choices, x => x.Code == value));
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem { Tag: string code }) Apply("language", code);
        };
        panel.Children.Add(box);

        var actions = new StackPanel { Spacing = 8 };
        var import = new Button { Content = Loc.T("language.import"), HorizontalAlignment = HorizontalAlignment.Stretch };
        import.Click += ImportLanguageClicked;
        var export = new Button { Content = Loc.T("language.export"), HorizontalAlignment = HorizontalAlignment.Stretch };
        export.Click += ExportLanguageClicked;
        actions.Children.Add(import);
        actions.Children.Add(export);
        panel.Children.Add(actions);
        return panel;
    }

    private async void ImportLanguageClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            var code = Loc.Import(file.Path);
            Loc.SetLanguage(code);
            Apply("language", code);
            Relocalize();
            LanguageNotice.Severity = InfoBarSeverity.Success;
            LanguageNotice.Title = Loc.T("common.success");
            LanguageNotice.Message = Loc.T("language.imported", code);
            LanguageNotice.IsOpen = true;
        }
        catch (Exception error)
        {
            LanguageNotice.Severity = InfoBarSeverity.Error;
            LanguageNotice.Title = Loc.T("common.error");
            LanguageNotice.Message = Loc.T("language.import_error", error.Message);
            LanguageNotice.IsOpen = true;
        }
    }

    private async void ExportLanguageClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = "OpenLEAudio-language-template",
        };
        picker.FileTypeChoices.Add(Loc.T("language.json"), new List<string> { ".json" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file is null) return;
        Loc.ExportTemplate(file.Path);
        LanguageNotice.Severity = InfoBarSeverity.Success;
        LanguageNotice.Title = Loc.T("common.success");
        LanguageNotice.Message = Loc.T("language.exported");
        LanguageNotice.IsOpen = true;
    }

    private void Relocalize()
    {
        Loc.Apply(Nav);
        RefreshTrayLanguage();
        foreach (var row in _paired) row.NotifyAll();
        foreach (var row in _found) row.NotifyAll();
        _settingsShape = "";
        Send("settings");
    }

    private static ComboBoxItem TranslatedComboItem(string label, string value) => new()
    {
        Tag = value,
        Content = new TextBlock
        {
            Text = label,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 380,
        },
    };

    /// <summary>
    /// A full-width selector with an opaque popup. WinUI's default acrylic
    /// dropdown blurs the text under it, which is attractive in a simple page
    /// but unreadable over this information-dense settings grid.
    /// </summary>
    private ComboBox StableComboBox()
    {
        var box = new ComboBox
        {
            MinWidth = 190,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxDropDownHeight = 360,
        };
        box.Resources["ComboBoxDropDownBackground"] = Brush("SolidBackgroundFillColorBaseBrush");
        box.Resources["ComboBoxDropDownBorderBrush"] = Brush("CardStrokeColorDefaultBrush");
        SuppressWheelEdit(box);
        return box;
    }

    private ToggleSwitch Switch(string key, string value)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = value is "true" or "1",
            OnContent = Loc.T("common.on"),
            OffContent = Loc.T("common.off"),
        };

        toggle.Toggled += (_, _) => ApplyFromControl(key, toggle.IsOn ? "true" : "false");
        return toggle;
    }

    /// <summary>A number the user can type or step, kept inside real limits.</summary>
    private FrameworkElement SliderNumber(string key, string value, double min, double max,
        double step, string lowLabel, string highLabel)
    {
        var parsed = double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            out var current) ? Math.Clamp(current, min, max) : min;
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            StepFrequency = step,
            Value = parsed,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var number = new NumberBox
        {
            Minimum = min,
            Maximum = max,
            SmallChange = step,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
            Value = parsed,
            Width = 88,
        };
        SuppressWheelEdit(slider);
        SuppressWheelEdit(number);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(slider);
        Grid.SetColumn(number, 1);
        row.Children.Add(number);

        var endpoints = new Grid();
        endpoints.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        endpoints.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        endpoints.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        endpoints.Children.Add(new TextBlock
        {
            Text = lowLabel,
            FontSize = 10,
            Foreground = Brush("TextFillColorTertiaryBrush"),
        });
        var high = new TextBlock
        {
            Text = highLabel,
            FontSize = 10,
            Foreground = Brush("TextFillColorTertiaryBrush"),
        };
        Grid.SetColumn(high, 2);
        high.HorizontalAlignment = HorizontalAlignment.Right;
        endpoints.Children.Add(high);

        if (key == "gain")
        {
            var middle = new TextBlock
            {
                Text = Loc.T("slider.default"),
                FontSize = 10,
                Foreground = Brush("TextFillColorSecondaryBrush"),
            };
            Grid.SetColumn(middle, 1);
            endpoints.Children.Add(middle);
        }

        var panel = new StackPanel
        {
            Spacing = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            // A slider squeezed into whatever a translated label leaves over is
            // too short to aim with, so it takes a row of its own.
            Tag = NeedsFullWidth,
        };
        panel.Children.Add(row);
        panel.Children.Add(endpoints);

        var syncing = false;
        var timer = _ui.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(300);
        timer.IsRepeating = false;
        var pending = parsed;
        panel.Unloaded += (_, _) => timer.Stop();
        timer.Tick += (sender, _) =>
        {
            sender.Stop();
            ApplyFromControl(key, pending.ToString(System.Globalization.CultureInfo.InvariantCulture));
        };
        void Schedule(double next)
        {
            if (syncing || _populating || double.IsNaN(next)) return;
            pending = next;
            timer.Stop();
            timer.Start();
        }
        slider.ValueChanged += (_, args) =>
        {
            syncing = true;
            number.Value = args.NewValue;
            syncing = false;
            Schedule(args.NewValue);
        };
        number.ValueChanged += (_, args) =>
        {
            if (double.IsNaN(args.NewValue)) return;
            syncing = true;
            slider.Value = args.NewValue;
            syncing = false;
            Schedule(args.NewValue);
        };
        return panel;
    }

    private FrameworkElement BuildEqualizerControl(string initialBands)
    {
        const int BandCount = 8;
        const double MinDb = -12.0;
        const double MaxDb = 12.0;
        const double PadLeft = 28.0;
        const double PadRight = 10.0;
        const double PadY = 14.0;
        const double CanvasHeight = 148.0;

        string[] freqShort = { "60", "150", "400", "1k", "2.4k", "5k", "10k", "16k" };
        string[] freqFull = { "60 Hz", "150 Hz", "400 Hz", "1 kHz", "2.4 kHz", "5 kHz", "10 kHz", "16 kHz" };

        var bands = new double[BandCount];
        var parts = (initialBands ?? "").Split(',', StringSplitOptions.TrimEntries);
        for (var i = 0; i < Math.Min(BandCount, parts.Length); i++)
        {
            if (double.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && !double.IsNaN(v) && !double.IsInfinity(v))
            {
                bands[i] = Math.Round(Math.Clamp(v, MinDb, MaxDb), 1);
            }
        }

        var eqEnabled = (_settingValues.GetValueOrDefault("eq_enabled", "true")) is "true" or "1";
        var eqSmooth = (_settingValues.GetValueOrDefault("eq_smooth", "true")) is "true" or "1";

        string FormatBands() => string.Join(",", bands.Select(v =>
        {
            var r = Math.Abs(v) < 0.05 ? 0.0 : Math.Round(v, 1);
            return r.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        }));

        string FormatDb(double db)
        {
            var r = Math.Abs(db) < 0.05 ? 0.0 : Math.Round(db, 1);
            if (r == 0.0) return "0.0";
            return r > 0
                ? "+" + r.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                : "−" + Math.Abs(r).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        }

        var readoutText = new TextBlock
        {
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush("TextFillColorSecondaryBrush"),
        };
        var readoutBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 4, 9, 4),
            Background = Brush("ControlFillColorSecondaryBrush"),
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = readoutText,
        };

        var smoothToggle = new ToggleButton
        {
            Content = Loc.T("eq.smooth"),
            IsChecked = eqSmooth,
            Height = 26,
            Padding = new Thickness(10, 2, 10, 2),
            CornerRadius = new CornerRadius(6),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(smoothToggle, Loc.T("eq.smooth_tip"));

        var resetButton = new Button
        {
            Content = Loc.T("eq.reset"),
            Height = 26,
            Padding = new Thickness(10, 2, 10, 2),
            CornerRadius = new CornerRadius(6),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var enabledSwitch = new ToggleSwitch
        {
            IsOn = eqEnabled,
            OnContent = Loc.T("eq.on"),
            OffContent = Loc.T("eq.off"),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 11,
        };

        var controlsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        controlsRow.Children.Add(smoothToggle);
        controlsRow.Children.Add(resetButton);
        controlsRow.Children.Add(enabledSwitch);

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        readoutBadge.HorizontalAlignment = HorizontalAlignment.Left;
        header.Children.Add(readoutBadge);
        Grid.SetColumn(controlsRow, 1);
        header.Children.Add(controlsRow);

        var canvas = new Canvas
        {
            Height = CanvasHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
        };

        // Static horizontal guide lines (+12, +6, 0, -6, -12 dB) + subtle tick labels
        var gridLevels = new[] { 12.0, 6.0, 0.0, -6.0, -12.0 };
        var gridLines = new Microsoft.UI.Xaml.Shapes.Line[gridLevels.Length];
        var axisLabels = new TextBlock[3]; // +12, 0, -12
        var axisTexts = new[] { "+12", "0", "−12" };

        for (var g = 0; g < gridLevels.Length; g++)
        {
            var isZero = Math.Abs(gridLevels[g]) < 0.01;
            var line = new Microsoft.UI.Xaml.Shapes.Line
            {
                Stroke = Brush("TextFillColorTertiaryBrush"),
                StrokeThickness = isZero ? 1.2 : 0.8,
                Opacity = isZero ? 0.42 : 0.16,
                IsHitTestVisible = false,
            };
            gridLines[g] = line;
            canvas.Children.Add(line);
        }

        for (var a = 0; a < axisLabels.Length; a++)
        {
            var tb = new TextBlock
            {
                Text = axisTexts[a],
                FontSize = 9,
                Foreground = Brush("TextFillColorTertiaryBrush"),
                IsHitTestVisible = false,
            };
            axisLabels[a] = tb;
            canvas.Children.Add(tb);
        }

        // Faint vertical stems from 0 dB to each band handle
        var bandStems = new Microsoft.UI.Xaml.Shapes.Line[BandCount];
        for (var i = 0; i < BandCount; i++)
        {
            var stem = new Microsoft.UI.Xaml.Shapes.Line
            {
                StrokeThickness = 1.4,
                Opacity = 0.25,
                IsHitTestVisible = false,
            };
            bandStems[i] = stem;
            canvas.Children.Add(stem);
        }

        var fillGeometry = new PathGeometry();
        var fillFigure = new PathFigure { IsClosed = true, IsFilled = true };
        var fillStartLine = new LineSegment();
        var fillBeziers = new BezierSegment[BandCount - 1];
        var fillEndLine = new LineSegment();
        fillFigure.Segments.Add(fillStartLine);
        for (var i = 0; i < BandCount - 1; i++)
        {
            fillBeziers[i] = new BezierSegment();
            fillFigure.Segments.Add(fillBeziers[i]);
        }
        fillFigure.Segments.Add(fillEndLine);
        fillGeometry.Figures.Add(fillFigure);

        var fillPath = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = fillGeometry,
            IsHitTestVisible = false,
        };
        canvas.Children.Add(fillPath);

        var strokeGeometry = new PathGeometry();
        var strokeFigure = new PathFigure { IsClosed = false, IsFilled = false };
        var strokeBeziers = new BezierSegment[BandCount - 1];
        for (var i = 0; i < BandCount - 1; i++)
        {
            strokeBeziers[i] = new BezierSegment();
            strokeFigure.Segments.Add(strokeBeziers[i]);
        }
        strokeGeometry.Figures.Add(strokeFigure);

        var strokePath = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = strokeGeometry,
            StrokeThickness = 2.4,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
        };
        canvas.Children.Add(strokePath);

        var nodeHalos = new Microsoft.UI.Xaml.Shapes.Ellipse[BandCount];
        var nodeDots = new Microsoft.UI.Xaml.Shapes.Ellipse[BandCount];
        for (var i = 0; i < BandCount; i++)
        {
            var halo = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 22,
                Height = 22,
                Opacity = 0,
                IsHitTestVisible = false,
            };
            nodeHalos[i] = halo;
            canvas.Children.Add(halo);

            var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 11,
                Height = 11,
                StrokeThickness = 2.2,
                IsHitTestVisible = false,
            };
            nodeDots[i] = dot;
            canvas.Children.Add(dot);
        }

        // Synchronized 8-column frequency & dB footer aligned identically with canvas X positions
        var footerGrid = new Grid
        {
            Margin = new Thickness(PadLeft, 2, PadRight, 0),
        };
        var footerDb = new TextBlock[BandCount];
        var footerFreq = new TextBlock[BandCount];
        for (var i = 0; i < BandCount; i++)
        {
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var col = new StackPanel
            {
                Spacing = 1,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var dbText = new TextBlock
            {
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            };
            var hzText = new TextBlock
            {
                Text = freqShort[i],
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = Brush("TextFillColorSecondaryBrush"),
            };
            col.Children.Add(dbText);
            col.Children.Add(hzText);
            Grid.SetColumn(col, i);
            footerGrid.Children.Add(col);
            footerDb[i] = dbText;
            footerFreq[i] = hzText;
        }

        var graphCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 6, 6, 8),
            Background = Brush("ControlFillColorSecondaryBrush"),
            BorderBrush = Brush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 2,
                Children = { canvas, footerGrid },
            },
        };

        var panel = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Tag = NeedsFullWidth,
        };
        panel.Children.Add(header);
        panel.Children.Add(graphCard);

        var dragBand = -1;
        var hoverBand = -1;
        var dragStart = new double[BandCount];
        var pts = new Windows.Foundation.Point[BandCount];
        var lastFooterDb = new double[BandCount];
        Array.Fill(lastFooterDb, double.NaN);
        var lastReadout = "";
        bool? lastBrushEnabled = null;
        double lastLayoutWidth = -1;
        long lastLiveTick = 0;
        var lastLivePayload = "";

        var accentEnabledColor = Windows.UI.Color.FromArgb(255, 56, 189, 248);
        var deepEnabledColor = Windows.UI.Color.FromArgb(255, 45, 140, 255);
        var accentDisabledColor = Windows.UI.Color.FromArgb(140, 148, 163, 184);
        var deepDisabledColor = Windows.UI.Color.FromArgb(120, 100, 116, 139);

        LinearGradientBrush MakeStrokeBrush(Windows.UI.Color c0, Windows.UI.Color c1)
        {
            var b = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 0),
            };
            b.GradientStops.Add(new GradientStop { Color = c0, Offset = 0.0 });
            b.GradientStops.Add(new GradientStop { Color = c1, Offset = 1.0 });
            return b;
        }

        LinearGradientBrush MakeFillBrush(Windows.UI.Color cTop, Windows.UI.Color cMid, byte peakAlpha, byte zeroAlpha)
        {
            var b = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Windows.Foundation.Point(0, PadY),
                EndPoint = new Windows.Foundation.Point(0, PadY + UsableHeight()),
            };
            b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(peakAlpha, cTop.R, cTop.G, cTop.B), Offset = 0.0 });
            b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(zeroAlpha, cMid.R, cMid.G, cMid.B), Offset = 0.5 });
            b.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(peakAlpha, cTop.R, cTop.G, cTop.B), Offset = 1.0 });
            return b;
        }

        var enabledStrokeBrush = MakeStrokeBrush(accentEnabledColor, deepEnabledColor);
        var disabledStrokeBrush = MakeStrokeBrush(accentDisabledColor, deepDisabledColor);
        var enabledFillBrush = MakeFillBrush(accentEnabledColor, deepEnabledColor, 78, 10);
        var disabledFillBrush = MakeFillBrush(accentDisabledColor, deepDisabledColor, 22, 4);
        var enabledSolidBrush = new SolidColorBrush(accentEnabledColor);
        var disabledSolidBrush = new SolidColorBrush(accentDisabledColor);
        var dotFillIdle = Brush("SolidBackgroundFillColorBaseBrush");
        var activeBorderBrush = Brush("TextOnAccentFillColorPrimaryBrush");
        var zeroBrush = Brush("TextFillColorTertiaryBrush");
        var secondaryBrush = Brush("TextFillColorSecondaryBrush");
        var primaryBrush = Brush("TextFillColorPrimaryBrush");

        void SendLive(bool force)
        {
            var now = Environment.TickCount64;
            if (!force && now - lastLiveTick < 8) return;
            var encoded = FormatBands();
            var key = (eqEnabled ? "1:" : "0:") + encoded;
            if (!force && key == lastLivePayload) return;
            lastLiveTick = now;
            lastLivePayload = key;
            Send("live-eq", new()
            {
                ["enabled"] = eqEnabled,
                ["bands"] = encoded,
            });
        }

        double UsableWidth(double w) => Math.Max(80.0, w - PadLeft - PadRight);
        double UsableHeight() => Math.Max(40.0, CanvasHeight - 2.0 * PadY);
        double BandX(int index, double w) => PadLeft + UsableWidth(w) * (index + 0.5) / BandCount;
        double DbToY(double db) => PadY + (MaxDb - db) / (MaxDb - MinDb) * UsableHeight();
        double YToDb(double y)
        {
            var raw = MaxDb - (y - PadY) / UsableHeight() * (MaxDb - MinDb);
            return Math.Round(Math.Clamp(raw, MinDb, MaxDb), 1);
        }

        int NearestBand(double x, double w)
        {
            var best = 0;
            var bestDist = double.MaxValue;
            for (var i = 0; i < BandCount; i++)
            {
                var d = Math.Abs(x - BandX(i, w));
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            return best;
        }

        void Render()
        {
            var w = canvas.ActualWidth;
            if (w < 60) w = 380;
            var usableH = UsableHeight();
            var yZero = DbToY(0.0);

            var accentSolid = eqEnabled ? enabledSolidBrush : disabledSolidBrush;

            if (lastBrushEnabled != eqEnabled)
            {
                lastBrushEnabled = eqEnabled;
                strokePath.Stroke = eqEnabled ? enabledStrokeBrush : disabledStrokeBrush;
                fillPath.Fill = eqEnabled ? enabledFillBrush : disabledFillBrush;
                for (var i = 0; i < BandCount; i++)
                {
                    bandStems[i].Stroke = accentSolid;
                    nodeHalos[i].Fill = accentSolid;
                }
                graphCard.Opacity = eqEnabled ? 1.0 : 0.62;
                canvas.IsHitTestVisible = eqEnabled;
                smoothToggle.IsEnabled = eqEnabled;
            }

            if (Math.Abs(lastLayoutWidth - w) > 0.25)
            {
                lastLayoutWidth = w;
                var lineRight = Math.Max(PadLeft + 20, w - PadRight);
                for (var g = 0; g < gridLevels.Length; g++)
                {
                    var y = DbToY(gridLevels[g]);
                    gridLines[g].X1 = PadLeft - 4;
                    gridLines[g].X2 = lineRight;
                    gridLines[g].Y1 = y;
                    gridLines[g].Y2 = y;
                }
                var axisYs = new[] { DbToY(12.0), DbToY(0.0), DbToY(-12.0) };
                for (var a = 0; a < axisLabels.Length; a++)
                {
                    Canvas.SetLeft(axisLabels[a], 2);
                    Canvas.SetTop(axisLabels[a], axisYs[a] - 7);
                }
            }

            for (var i = 0; i < BandCount; i++)
            {
                var x = BandX(i, w);
                var y = DbToY(bands[i]);
                pts[i] = new Windows.Foundation.Point(x, y);

                var isActive = i == dragBand || i == hoverBand;
                bandStems[i].X1 = x;
                bandStems[i].X2 = x;
                bandStems[i].Y1 = yZero;
                bandStems[i].Y2 = y;
                bandStems[i].Opacity = isActive ? 0.55 : (Math.Abs(bands[i]) >= 0.05 ? 0.25 : 0.0);

                nodeHalos[i].Opacity = i == dragBand ? 0.34 : (i == hoverBand ? 0.22 : 0.0);
                Canvas.SetLeft(nodeHalos[i], x - nodeHalos[i].Width * 0.5);
                Canvas.SetTop(nodeHalos[i], y - nodeHalos[i].Height * 0.5);

                nodeDots[i].Fill = isActive ? accentSolid : dotFillIdle;
                nodeDots[i].Stroke = isActive ? activeBorderBrush : accentSolid;
                Canvas.SetLeft(nodeDots[i], x - nodeDots[i].Width * 0.5);
                Canvas.SetTop(nodeDots[i], y - nodeDots[i].Height * 0.5);

                if (Math.Abs(lastFooterDb[i] - bands[i]) > 0.01)
                {
                    lastFooterDb[i] = bands[i];
                    footerDb[i].Text = FormatDb(bands[i]);
                }
                footerDb[i].Foreground = (isActive || Math.Abs(bands[i]) >= 0.05) && eqEnabled
                    ? accentSolid
                    : zeroBrush;
            }

            // Smooth Catmull-Rom spline with Y control points clamped inside the graph bounds
            strokeFigure.StartPoint = pts[0];
            fillFigure.StartPoint = new Windows.Foundation.Point(pts[0].X, yZero);
            fillStartLine.Point = pts[0];
            fillEndLine.Point = new Windows.Foundation.Point(pts[BandCount - 1].X, yZero);

            for (var i = 0; i < BandCount - 1; i++)
            {
                var p0 = i > 0 ? pts[i - 1] : pts[0];
                var p1 = pts[i];
                var p2 = pts[i + 1];
                var p3 = i + 2 < BandCount ? pts[i + 2] : pts[BandCount - 1];

                var c1x = p1.X + (p2.X - p0.X) / 6.0;
                var c1y = Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6.0, PadY, PadY + usableH);
                var c2x = p2.X - (p3.X - p1.X) / 6.0;
                var c2y = Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6.0, PadY, PadY + usableH);

                var cp1 = new Windows.Foundation.Point(c1x, c1y);
                var cp2 = new Windows.Foundation.Point(c2x, c2y);

                strokeBeziers[i].Point1 = cp1;
                strokeBeziers[i].Point2 = cp2;
                strokeBeziers[i].Point3 = p2;

                fillBeziers[i].Point1 = cp1;
                fillBeziers[i].Point2 = cp2;
                fillBeziers[i].Point3 = p2;
            }

            // Update readout pill
            var focus = dragBand >= 0 ? dragBand : hoverBand;
            string nextReadout;
            Brush nextReadoutBrush;
            if (!eqEnabled)
            {
                nextReadout = focus >= 0
                    ? $"{Loc.T("eq.bypassed")}  ·  {freqFull[focus]}  {FormatDb(bands[focus])} dB"
                    : Loc.T("eq.bypassed");
                nextReadoutBrush = zeroBrush;
            }
            else if (focus >= 0)
            {
                nextReadout = $"{freqFull[focus]}   {FormatDb(bands[focus])} dB";
                nextReadoutBrush = accentSolid;
            }
            else
            {
                var maxAbs = 0.0;
                var hi = double.MinValue;
                var lo = double.MaxValue;
                for (var i = 0; i < BandCount; i++)
                {
                    var v = bands[i];
                    if (Math.Abs(v) > maxAbs) maxAbs = Math.Abs(v);
                    if (v > hi) hi = v;
                    if (v < lo) lo = v;
                }
                if (maxAbs < 0.05)
                {
                    nextReadout = Loc.T("eq.flat");
                    nextReadoutBrush = secondaryBrush;
                }
                else
                {
                    nextReadout = $"↑ {FormatDb(hi)} dB   ↓ {FormatDb(lo)} dB";
                    nextReadoutBrush = primaryBrush;
                }
            }
            if (nextReadout != lastReadout)
            {
                lastReadout = nextReadout;
                readoutText.Text = nextReadout;
            }
            readoutText.Foreground = nextReadoutBrush;

            var isFlat = true;
            for (var i = 0; i < BandCount; i++)
            {
                if (Math.Abs(bands[i]) >= 0.05)
                {
                    isFlat = false;
                    break;
                }
            }
            resetButton.IsEnabled = eqEnabled && !isFlat;
        }

        void ApplyBandDelta(int centerBand, double targetDb, double[] sourceBands)
        {
            if (Math.Abs(targetDb) < 0.15) targetDb = 0.0;
            targetDb = Math.Round(Math.Clamp(targetDb, MinDb, MaxDb), 1);

            if (eqSmooth)
            {
                var delta = targetDb - sourceBands[centerBand];
                for (var i = 0; i < BandCount; i++)
                {
                    var factor = Math.Pow(0.5, Math.Abs(i - centerBand));
                    bands[i] = Math.Round(Math.Clamp(sourceBands[i] + delta * factor, MinDb, MaxDb), 1);
                }
            }
            else
            {
                Array.Copy(sourceBands, bands, BandCount);
                bands[centerBand] = targetDb;
            }
        }

        canvas.SizeChanged += (_, _) => Render();
        canvas.Loaded += (_, _) => Render();

        canvas.PointerPressed += (_, e) =>
        {
            if (!eqEnabled) return;
            var pt = e.GetCurrentPoint(canvas).Position;
            var w = canvas.ActualWidth > 0 ? canvas.ActualWidth : 380;
            dragBand = NearestBand(pt.X, w);
            hoverBand = dragBand;
            Array.Copy(bands, dragStart, BandCount);
            ApplyBandDelta(dragBand, YToDb(pt.Y), dragStart);
            canvas.CapturePointer(e.Pointer);
            Render();
            SendLive(true);
            e.Handled = true;
        };

        canvas.PointerMoved += (_, e) =>
        {
            if (!eqEnabled) return;
            var pt = e.GetCurrentPoint(canvas).Position;
            var w = canvas.ActualWidth > 0 ? canvas.ActualWidth : 380;
            if (dragBand >= 0)
            {
                ApplyBandDelta(dragBand, YToDb(pt.Y), dragStart);
                Render();
                SendLive(false);
                e.Handled = true;
            }
            else
            {
                var nextHover = NearestBand(pt.X, w);
                if (nextHover != hoverBand)
                {
                    hoverBand = nextHover;
                    Render();
                }
            }
        };

        void EndDrag(PointerRoutedEventArgs? e)
        {
            if (dragBand < 0) return;
            dragBand = -1;
            if (e is not null)
            {
                try { canvas.ReleasePointerCapture(e.Pointer); } catch { }
            }
            Render();
            SendLive(true);
            ApplyFromControl("eq_bands", FormatBands());
        }

        canvas.PointerReleased += (_, e) =>
        {
            EndDrag(e);
            e.Handled = true;
        };

        canvas.PointerCaptureLost += (_, _) => EndDrag(null);

        canvas.PointerExited += (_, _) =>
        {
            if (dragBand < 0 && hoverBand >= 0)
            {
                hoverBand = -1;
                Render();
            }
        };

        canvas.DoubleTapped += (_, e) =>
        {
            if (!eqEnabled) return;
            var pt = e.GetPosition(canvas);
            var w = canvas.ActualWidth > 0 ? canvas.ActualWidth : 380;
            var target = NearestBand(pt.X, w);
            var snapshot = (double[])bands.Clone();
            ApplyBandDelta(target, 0.0, snapshot);
            Render();
            SendLive(true);
            ApplyFromControl("eq_bands", FormatBands());
            e.Handled = true;
        };

        smoothToggle.Click += (_, _) =>
        {
            eqSmooth = smoothToggle.IsChecked == true;
            ApplyFromControl("eq_smooth", eqSmooth ? "true" : "false");
        };

        resetButton.Click += (_, _) =>
        {
            Array.Clear(bands, 0, BandCount);
            Render();
            SendLive(true);
            ApplyFromControl("eq_bands", FormatBands());
        };

        enabledSwitch.Toggled += (_, _) =>
        {
            eqEnabled = enabledSwitch.IsOn;
            if (!eqEnabled)
            {
                dragBand = -1;
                hoverBand = -1;
            }
            Render();
            SendLive(true);
            ApplyFromControl("eq_enabled", eqEnabled ? "true" : "false");
        };

        Render();
        return panel;
    }

    private TextBox TextField(string key, string value)
    {
        var box = new TextBox { Text = value, MinWidth = 150 };
        box.LostFocus += (_, _) => ApplyFromControl(key, box.Text.Trim());
        return box;
    }

    private async void ApplyFromControl(string key, string value)
    {
        if (_populating) return;

        _settingValues[key] = value;

        // Judged before it is sent, so the warning appears as the value is
        // chosen rather than after the next reconnect fails. Refresh all three
        // codec keys together because PAC validation is a joint (rate, frame, octets) check.
        if (CodecJudgedKeys.Contains(key))
        {
            _codecValues[key] = value;
            RefreshCodecWarnings();
        }

        if (PresetControlledKeys.Contains(key) && !_customPreset)
        {
            _customPreset = true;
            _settingValues["preset"] = "custom";
            SetPresetSelection("custom");
            RefreshAllSettingStates();
            if (!await TrySend("set", new() { ["key"] = "preset", ["value"] = "custom" }))
                return;
            await TrySend("set", new() { ["key"] = key, ["value"] = value });
            return;
        }

        RefreshAllSettingStates();
        Apply(key, value);
    }

    private void SetPresetSelection(string value)
    {
        if (_presetBox is null) return;
        var index = -1;
        for (var position = 0; position < _presetBox.Items.Count; position++)
        {
            if (_presetBox.Items[position] is ComboBoxItem { Tag: string tag } && tag == value)
            {
                index = position;
                break;
            }
        }
        if (index < 0 || index >= _presetBox.Items.Count) return;
        var previous = _populating;
        _populating = true;
        _presetBox.SelectedIndex = index;
        _populating = previous;
    }

    private void Apply(string key, string value)
    {
        if (_populating)
        {
            return;
        }

        Send("set", new() { ["key"] = key, ["value"] = value });
    }

    private void RestorePendingMarker(string key, TextBlock marker)
    {
        if (!_pendingReconnectMarkers.Contains(key)) return;
        marker.Text = "● " + Loc.T("settings.reconnect_required");
        marker.Foreground = Brush("SystemFillColorCriticalBrush");
        marker.Opacity = 1;
    }

    private void OnApplied(JsonElement message)
    {
        var rawKey = Text(message, "key");
        var rawValue = Text(message, "value");
        _settingValues[rawKey] = rawValue;
        var needs = message.GetProperty("needs").EnumerateArray().ToList();
        if (rawKey == "run_in_background")
        {
            _runInBackground = rawValue is "true" or "1";
        }
        else if (rawKey == "start_with_windows")
        {
            try
            {
                SetStartupEnabled(rawValue is "true" or "1");
            }
            catch (Exception e)
            {
                SettingsNotice.IsOpen = true;
                SettingsNotice.Severity = InfoBarSeverity.Error;
                SettingsNotice.Message = Loc.T("settings.startup_error", e.Message);
            }
        }
        else if (rawKey == "language")
        {
            Loc.SetLanguage(rawValue);
            Relocalize();
        }
        else if (rawKey == "startup_reconnect_enabled")
        {
            _startupReconnectEnabled = rawValue is "true" or "1";
            if (!_startupReconnectEnabled) _startupReconnectTimer?.Stop();
        }

        // Enabling the headset Source ASE makes it a valid monitoring source;
        // disabling it removes that source. Refresh only this structural change.
        if (rawKey == "microphone_mode")
        {
            _settingsShape = "";
            Send("settings");
        }

        // A named preset changes several effective values at once. Ask for a
        // fresh model so the visible codec/radio controls always tell the truth.
        if (rawKey == "preset")
        {
            _customPreset = rawValue == "custom";
            SetPresetSelection(rawValue);
            // Named presets replace several visible values. Switching to Custom
            // alone changes no values and therefore must not rebuild the page
            // while the user is actively moving a slider.
            if (!_customPreset)
            {
                _settingsShape = "";
                Send("settings");
            }
        }
        var markerKey = rawKey is "eq_enabled" or "eq_smooth" ? "eq_bands" : rawKey;
        var key = Label(rawKey);

        // Recompute live diff against the active stream/ACL/adapter FIRST so
        // reverting a setting back to its active value or switching preset -> custom
        // with identical parameters clears red outlines and never nags "Apply now".
        RefreshAllSettingStates();

        var isActuallyUnapplied = _unappliedKeys.Contains(markerKey);
        if (!isActuallyUnapplied)
        {
            _pendingReconnectMarkers.Remove(markerKey);
            _pendingReconnectMarkers.Remove(rawKey);
            if (_savedMarkers.TryGetValue(markerKey, out var marker))
            {
                marker.Opacity = 1;
                marker.Text = "● " + Loc.T(needs.Count == 0 ? "settings.applied_now" : "common.saved");
                marker.Foreground = Brush("SystemFillColorSuccessBrush");

                var fade = _ui.CreateTimer();
                fade.Interval = TimeSpan.FromSeconds(2);
                fade.IsRepeating = false;
                fade.Tick += (t, _) =>
                {
                    if (!_unappliedKeys.Contains(markerKey)) marker.Opacity = 0;
                    t.Stop();
                };
                fade.Start();
            }
        }

        // If any settings genuinely differ from the active connection,
        // RefreshAllSettingStates() already configured SettingsNotice with the
        // accurate count and action button ("Apply now" / "Reconnect").
        if (_unappliedKeys.Count > 0)
        {
            return;
        }

        _pendingReconnectMarkers.Clear();
        _unappliedBannerOwned = false;
        SettingsNotice.ActionButton = null;
        SettingsNotice.Title = "";

        if (needs.Count == 0)
        {
            SettingsNotice.Severity = InfoBarSeverity.Success;
            SettingsNotice.Message = Loc.T("settings.saved_now", key);
            SettingsNotice.IsOpen = true;
            return;
        }

        if (_connectedAddress is not null && _activeState?.Connected == true)
        {
            // Reverted back to active value or switched preset with identical stream parameters.
            SettingsNotice.Severity = InfoBarSeverity.Success;
            SettingsNotice.Message = Loc.T("settings.matches_active", key);
            SettingsNotice.IsOpen = true;
            return;
        }

        SettingsNotice.Severity = InfoBarSeverity.Informational;
        SettingsNotice.Message = Loc.T("settings.saved_scope", key, Scope(Text(needs[0], "scope")));
        SettingsNotice.IsOpen = true;
    }

    private static bool RequiresFullAclReconnect(string key) => false;

    /// <summary>Rebuilds the audio stream (or reconnects when ACL settings changed) so pending changes take effect.</summary>
    private void ReconnectClicked(object sender, RoutedEventArgs e)
    {
        if (_connectedAddress is null)
        {
            return;
        }

        var needsFullAcl = _pendingReconnectMarkers.Any(RequiresFullAclReconnect)
            || _unappliedKeys.Any(RequiresFullAclReconnect);
        if (!needsFullAcl)
        {
            SettingsNotice.IsOpen = false;
            _unappliedBannerOwned = false;
            foreach (var pendingKey in _pendingReconnectMarkers)
            {
                if (_savedMarkers.TryGetValue(pendingKey, out var marker))
                    marker.Opacity = 0;
            }
            _pendingReconnectMarkers.Clear();
            Append(Loc.T("log.rebuild_stream"));
            Send("rebuild-stream");
            return;
        }

        _reconnectTo = _connectedAddress;
        SettingsNotice.IsOpen = false;
        _unappliedBannerOwned = false;
        Busy.IsActive = true;
        Append(Loc.T("log.reconnect_wait"));
        Send("disconnect", new() { ["validate"] = true, ["address"] = _connectedAddress });
    }

    private static int? TryInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : null;

    private static double? TryDouble(JsonElement element, string property) =>
        element.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : null;

    private static string? TryString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool TryBool(JsonElement element, string property, bool fallback = false) =>
        element.TryGetProperty(property, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : fallback;

    private void OnActiveState(JsonElement message)
    {
        var adapterOn = TryBool(message, "adapterOn");
        var commandStyle = TryString(message, "commandStyle");
        var connected = TryBool(message, "connected");
        var address = TryString(message, "address");

        ActiveAclSnapshot? acl = null;
        if (message.TryGetProperty("acl", out var aclEl) && aclEl.ValueKind == JsonValueKind.Object)
        {
            acl = new ActiveAclSnapshot(
                RequestedPhy: TryString(aclEl, "requestedPhy") ?? "auto",
                TxPhy: TryString(aclEl, "txPhy"),
                RxPhy: TryString(aclEl, "rxPhy"),
                PhyMatched: TryBool(aclEl, "phyMatched", true),
                IntervalMs: TryDouble(aclEl, "intervalMs"),
                Latency: TryInt(aclEl, "latency"),
                TimeoutMs: TryInt(aclEl, "timeoutMs"),
                ConfiguredLinkTimeoutS: TryInt(aclEl, "configuredLinkTimeoutS") ?? 10,
                ConfiguredIdleLinkLatency: TryInt(aclEl, "configuredIdleLinkLatency") ?? 0,
                MultipointYieldEnabled: TryBool(aclEl, "multipointYieldEnabled", true));
        }

        ActiveStreamSnapshot? stream = null;
        if (message.TryGetProperty("stream", out var streamEl) && streamEl.ValueKind == JsonValueKind.Object)
        {
            var cisList = new List<ActiveCisSnapshot>();
            if (streamEl.TryGetProperty("cis", out var cisArr) && cisArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cisArr.EnumerateArray())
                {
                    cisList.Add(new ActiveCisSnapshot(
                        Handle: TryInt(c, "handle") ?? 0,
                        AseId: TryInt(c, "aseId") ?? 0,
                        Side: TryString(c, "side") ?? "",
                        PhyTx: TryString(c, "phyTx"),
                        PhyRx: TryString(c, "phyRx"),
                        TransportLatencyMs: TryDouble(c, "transportLatencyMs"),
                        Ft: TryInt(c, "ft"),
                        Nse: TryInt(c, "nse"),
                        Bn: TryInt(c, "bn"),
                        MaxPdu: TryInt(c, "maxPdu"),
                        IsoIntervalMs: TryDouble(c, "isoIntervalMs")));
                }
            }
            stream = new ActiveStreamSnapshot(
                Preset: TryString(streamEl, "preset") ?? "range",
                AudioContext: TryString(streamEl, "audioContext") ?? "media",
                AudioMode: TryString(streamEl, "audioMode") ?? "stereo",
                PlaybackSource: TryString(streamEl, "playbackSource") ?? "",
                MicrophoneMode: TryString(streamEl, "microphoneMode") ?? "off",
                MicrophoneQuality: TryString(streamEl, "microphoneQuality") ?? "balanced",
                MicrophoneTarget: TryString(streamEl, "microphoneTarget") ?? "none",
                IdleTimeoutMin: TryString(streamEl, "idleTimeoutMin") ?? "0.167",
                RateHz: TryInt(streamEl, "rateHz") ?? 48000,
                FrameMs: TryDouble(streamEl, "frameMs") ?? 10.0,
                Octets: TryInt(streamEl, "octets") ?? 120,
                RequestedPhy: TryString(streamEl, "requestedPhy") ?? "1M",
                ActualPhy: TryString(streamEl, "actualPhy"),
                PhyMatched: TryBool(streamEl, "phyMatched", true),
                Retransmissions: TryInt(streamEl, "retransmissions") ?? 6,
                MaxLatencyMs: TryInt(streamEl, "maxLatencyMs") ?? 60,
                ActualTransportLatencyMs: TryDouble(streamEl, "actualTransportLatencyMs"),
                PresentationDelayMs: TryDouble(streamEl, "presentationDelayMs") ?? 40.0,
                Ft: TryInt(streamEl, "ft"),
                Nse: TryInt(streamEl, "nse"),
                Bn: TryInt(streamEl, "bn"),
                MaxPdu: TryInt(streamEl, "maxPdu"),
                IsoIntervalMs: TryDouble(streamEl, "isoIntervalMs"),
                Packing: TryString(streamEl, "packing") ?? "sequential",
                CisCount: TryInt(streamEl, "cisCount") ?? cisList.Count,
                Cis: cisList);
        }

        _activeState = new ActiveStateSnapshot(adapterOn, commandStyle, connected, address, acl, stream);
        RefreshAllSettingStates();
    }

    private void OnAclUpdated(JsonElement message)
    {
        if (_activeState?.Acl is not { } acl) return;
        _activeState = _activeState with
        {
            Acl = acl with
            {
                IntervalMs = TryDouble(message, "intervalMs") ?? acl.IntervalMs,
                Latency = TryInt(message, "latency") ?? acl.Latency,
                TimeoutMs = TryInt(message, "timeoutMs") ?? acl.TimeoutMs,
            }
        };
        RefreshAllSettingStates();
    }

    private void OnAclPhyUpdated(JsonElement message)
    {
        if (_activeState?.Acl is not { } acl) return;
        var tx = TryString(message, "txPhy") ?? acl.TxPhy;
        var rx = TryString(message, "rxPhy") ?? acl.RxPhy;
        var matched = acl.RequestedPhy switch
        {
            "1M" => tx == "1M" && rx == "1M",
            "2M" => tx == "2M" && rx == "2M",
            _ => true,
        };
        _activeState = _activeState with
        {
            Acl = acl with { TxPhy = tx, RxPhy = rx, PhyMatched = matched }
        };
        RefreshAllSettingStates();
    }

    private static void SetControlEnabled(FrameworkElement element, bool enabled)
    {
        if (element is Control control)
        {
            control.IsEnabled = enabled;
        }
        else if (element is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is FrameworkElement fe) SetControlEnabled(fe, enabled);
            }
        }
    }

    private string SettingValue(string key, string fallback = "") =>
        _settingValues.TryGetValue(key, out var v) ? v : fallback;

    private bool SettingBool(string key, bool fallback = false)
    {
        if (!_settingValues.TryGetValue(key, out var v)) return fallback;
        return v is "true" or "1" or "yes";
    }

    private double SettingNumber(string key, double fallback) =>
        _settingValues.TryGetValue(key, out var v)
        && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num)
            ? num
            : fallback;

    private string? GetDisabledReason(string key)
    {
        var micOn = SettingValue("microphone_mode", "off") == "on";
        var monitorOn = SettingBool("monitor_enabled", false);
        var reconnectOn = SettingBool("reconnect_enabled", true);
        var recoveryOn = SettingBool("audio_recovery_enabled", true);
        var mono = SettingValue("audio_mode", "stereo") == "mono";

        return key switch
        {
            "microphone_quality" or "microphone_target" or "microphone_gain" when !micOn
                => Loc.T("settings.disabled_mic_off"),
            "monitor_source" or "monitor_mode" or "monitor_gain" when !monitorOn
                => Loc.T("settings.disabled_monitor_off"),
            "reconnect_interval_s" or "reconnect_window_min" when !reconnectOn
                => Loc.T("settings.disabled_reconnect_off"),
            "audio_recovery_interval_s" or "audio_recovery_window_min" when !recoveryOn
                => Loc.T("settings.disabled_recovery_off"),
            "idle_timeout_min" when micOn
                => Loc.T("settings.disabled_idle_mic_on"),
            "swap_channels" when mono
                => Loc.T("settings.disabled_swap_mono"),
            _ => null,
        };
    }

    private static bool NumbersDiffer(string configured, double active, double tolerance = 0.05) =>
        double.TryParse(configured, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && Math.Abs(parsed - active) > tolerance;

    private static string PresetDisplayName(string preset) => preset switch
    {
        "range" => Loc.T("choice.range"),
        "google" => Loc.T("choice.google"),
        "custom" => Loc.T("choice.custom"),
        _ => preset,
    };

    private string FormatActiveValueForPresetKnob(string key, ActiveStreamSnapshot stream) => key switch
    {
        "rate_hz" => $"{stream.RateHz} Hz",
        "frame_ms" => $"{stream.FrameMs:0.#} ms",
        "octets" => $"{stream.Octets} B",
        "phy" => stream.ActualPhy is { } p
            ? (stream.PhyMatched ? $"{p} ✓" : $"{p} (⚠ requested {stream.RequestedPhy})")
            : stream.RequestedPhy,
        "retransmissions" => stream.Ft is { } ft ? $"RTN {stream.Retransmissions} (FT={ft}, NSE={stream.Nse})" : $"RTN {stream.Retransmissions}",
        "max_latency_ms" => stream.ActualTransportLatencyMs is { } actualMs
            ? $"{actualMs:0.#} ms (≤{stream.MaxLatencyMs} ms)"
            : $"≤{stream.MaxLatencyMs} ms",
        "presentation_delay_ms" => $"{stream.PresentationDelayMs:0.#} ms",
        _ => "",
    };

    private bool CheckUnapplied(string key, out string activeDisplay, out bool isAdapterScope)
    {
        activeDisplay = "";
        isAdapterScope = false;
        if (_activeState is not { } state) return false;

        if (key == "command_style")
        {
            if (state.AdapterOn && !string.IsNullOrEmpty(state.CommandStyle))
            {
                var configured = SettingValue("command_style", "class-device");
                if (!string.Equals(configured, state.CommandStyle, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = state.CommandStyle;
                    isAdapterScope = true;
                    return true;
                }
            }
            return false;
        }

        if (!state.Connected) return false;

        if (state.Acl is { } acl)
        {
            switch (key)
            {
                case "acl_phy":
                {
                    var configured = SettingValue("acl_phy", "auto");
                    if (!string.Equals(configured, acl.RequestedPhy, StringComparison.OrdinalIgnoreCase))
                    {
                        activeDisplay = acl.TxPhy is not null && acl.RxPhy is not null
                            ? $"TX {acl.TxPhy} / RX {acl.RxPhy} ({acl.RequestedPhy})"
                            : acl.RequestedPhy;
                        return true;
                    }
                    return false;
                }
                case "link_timeout_s":
                {
                    var configured = SettingValue("link_timeout_s", "10");
                    if (NumbersDiffer(configured, acl.ConfiguredLinkTimeoutS, 0.5))
                    {
                        activeDisplay = acl.TimeoutMs is { } ms
                            ? $"{acl.ConfiguredLinkTimeoutS} s (ACL {ms / 1000.0:0.#} s)"
                            : $"{acl.ConfiguredLinkTimeoutS} s";
                        return true;
                    }
                    return false;
                }
                case "idle_link_latency":
                {
                    var configured = SettingValue("idle_link_latency", "0");
                    if (NumbersDiffer(configured, acl.ConfiguredIdleLinkLatency, 0.5))
                    {
                        activeDisplay = acl.Latency is { } lat
                            ? $"{acl.ConfiguredIdleLinkLatency} (ACL {lat})"
                            : $"{acl.ConfiguredIdleLinkLatency}";
                        return true;
                    }
                    return false;
                }
                case "multipoint_yield_enabled":
                {
                    if (SettingBool("multipoint_yield_enabled", true) != acl.MultipointYieldEnabled)
                    {
                        activeDisplay = Loc.T(acl.MultipointYieldEnabled ? "common.on" : "common.off");
                        return true;
                    }
                    return false;
                }
            }
        }

        if (state.Stream is not { } stream) return false;

        switch (key)
        {
            case "preset":
            {
                var configuredPreset = SettingValue("preset", "range");
                // Switching to Custom never changes the headphones on its own:
                // each individual stream knob (rate, frame, octets, PHY, RTN,
                // max latency, presentation delay) compares itself directly
                // against the active stream and only turns red if it truly differs.
                if (string.Equals(configuredPreset, "custom", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                if (string.Equals(configuredPreset, stream.Preset, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                // Switching from Custom (or another preset) to Range / Google:
                // only mark unapplied if the target preset would actually change
                // at least one real stream parameter compared to what is running.
                var targetIsRange = string.Equals(configuredPreset, "range", StringComparison.OrdinalIgnoreCase);
                var expectedPhy = targetIsRange ? "1M" : "2M";
                var isGame = string.Equals(SettingValue("audio_context", "media"), "game", StringComparison.OrdinalIgnoreCase);
                var expectedOctets = (isGame || targetIsRange) ? 100 : 120;
                var activePhy = stream.ActualPhy ?? stream.RequestedPhy;
                var wouldChange =
                    !string.Equals(activePhy, expectedPhy, StringComparison.OrdinalIgnoreCase)
                    || stream.RateHz != 48000
                    || Math.Abs(stream.FrameMs - 10.0) > 0.1
                    || stream.Octets != expectedOctets
                    || (targetIsRange && (stream.Retransmissions > 7 || stream.MaxLatencyMs > 75));
                if (wouldChange)
                {
                    activeDisplay = PresetDisplayName(stream.Preset);
                    return true;
                }
                return false;
            }
            case "audio_context":
                if (!string.Equals(SettingValue("audio_context", "media"), stream.AudioContext, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = stream.AudioContext == "game" ? Loc.T("choice.context_game") : Loc.T("choice.context_media");
                    return true;
                }
                return false;
            case "audio_mode":
                if (!string.Equals(SettingValue("audio_mode", "stereo"), stream.AudioMode, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = stream.AudioMode == "mono" ? Loc.T("choice.mono") : Loc.T("choice.stereo");
                    return true;
                }
                return false;
            case "playback_source":
            {
                var configured = SettingValue("playback_source", "");
                if (!string.IsNullOrEmpty(configured) && !string.Equals(configured, stream.PlaybackSource, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = string.IsNullOrEmpty(stream.PlaybackSource) ? "default" : stream.PlaybackSource;
                    return true;
                }
                return false;
            }
            case "microphone_mode":
                if (!string.Equals(SettingValue("microphone_mode", "off"), stream.MicrophoneMode, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = stream.MicrophoneMode == "on" ? Loc.T("choice.mic_on") : Loc.T("choice.mic_off");
                    return true;
                }
                return false;
            case "microphone_quality":
                if (stream.MicrophoneMode == "on" && !string.Equals(SettingValue("microphone_quality", "balanced"), stream.MicrophoneQuality, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = stream.MicrophoneQuality;
                    return true;
                }
                return false;
            case "microphone_target":
                if (stream.MicrophoneMode == "on" && !string.Equals(SettingValue("microphone_target", "none"), stream.MicrophoneTarget, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = stream.MicrophoneTarget;
                    return true;
                }
                return false;
            case "idle_timeout_min":
                if (stream.MicrophoneMode != "on"
                    && double.TryParse(stream.IdleTimeoutMin, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var activeIdle)
                    && NumbersDiffer(SettingValue("idle_timeout_min", "0.167"), activeIdle, 0.05))
                {
                    activeDisplay = $"{activeIdle:0.##} min";
                    return true;
                }
                return false;
            case "rate_hz":
                if (_customPreset && NumbersDiffer(SettingValue("rate_hz", "48000"), stream.RateHz, 1.0))
                {
                    activeDisplay = $"{stream.RateHz} Hz";
                    return true;
                }
                return false;
            case "frame_ms":
                if (_customPreset && NumbersDiffer(SettingValue("frame_ms", "10"), stream.FrameMs, 0.1))
                {
                    activeDisplay = $"{stream.FrameMs:0.#} ms";
                    return true;
                }
                return false;
            case "octets":
                if (_customPreset && NumbersDiffer(SettingValue("octets", "120"), stream.Octets, 0.5))
                {
                    activeDisplay = $"{stream.Octets} B";
                    return true;
                }
                return false;
            case "phy":
                if (_customPreset && !string.Equals(SettingValue("phy", "1M"), stream.ActualPhy ?? stream.RequestedPhy, StringComparison.OrdinalIgnoreCase))
                {
                    activeDisplay = stream.ActualPhy ?? stream.RequestedPhy;
                    return true;
                }
                return false;
            case "retransmissions":
                if (_customPreset && NumbersDiffer(SettingValue("retransmissions", "13"), stream.Retransmissions, 0.5))
                {
                    activeDisplay = $"{stream.Retransmissions}";
                    return true;
                }
                return false;
            case "max_latency_ms":
                if (_customPreset && NumbersDiffer(SettingValue("max_latency_ms", "95"), stream.MaxLatencyMs, 0.5))
                {
                    activeDisplay = stream.ActualTransportLatencyMs is { } actualMs
                        ? $"{actualMs:0.#} ms (≤{stream.MaxLatencyMs} ms)"
                        : $"{stream.MaxLatencyMs} ms";
                    return true;
                }
                return false;
            case "presentation_delay_ms":
                if (_customPreset && NumbersDiffer(SettingValue("presentation_delay_ms", "40"), stream.PresentationDelayMs, 0.5))
                {
                    activeDisplay = $"{stream.PresentationDelayMs:0.#} ms";
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private string? BuildCustomQosInteractionNote(string key, out Microsoft.UI.Xaml.Media.Brush brush)
    {
        brush = Brush("SystemFillColorCautionBrush");
        if (!_customPreset) return null;

        var phyStr = SettingValue("phy", "2M");
        var is1M = string.Equals(phyStr, "1M", StringComparison.OrdinalIgnoreCase);
        var frameMs = SettingNumber("frame_ms", 10.0);
        var octets = (int)Math.Round(SettingNumber("octets", 120.0));
        var rtn = (int)Math.Round(SettingNumber("retransmissions", 13.0));
        var maxLat = (int)Math.Round(SettingNumber("max_latency_ms", 95.0));
        var presDelay = SettingNumber("presentation_delay_ms", 40.0);
        var cisCount = SettingValue("audio_mode", "stereo") == "mono" ? 1 : 2;

        if (key == "max_latency_ms" && _qosMaxTransportMs is { } maxHeadset && maxLat > maxHeadset)
        {
            brush = Brush("SystemFillColorCriticalBrush");
            return Loc.T("settings.qos_headset_transport_exceeded", maxHeadset);
        }

        if (key == "presentation_delay_ms" && _qosMinDelayUs is { } minUs && _qosMaxDelayUs is { } maxUs)
        {
            var minMs = minUs / 1000.0;
            var maxMs = maxUs / 1000.0;
            if (presDelay < minMs - 0.1 || presDelay > maxMs + 0.1)
            {
                brush = Brush("SystemFillColorCriticalBrush");
                return Loc.T("settings.qos_headset_delay_out_of_range", $"{minMs:0.#}", $"{maxMs:0.#}");
            }
        }

        if (key is "max_latency_ms" or "retransmissions" or "phy")
        {
            var intervalUs = (int)Math.Round(Math.Max(5.0, frameMs) * 1000.0);
            var singleUs = is1M ? 520 + octets * 8 : 410 + octets * 4;
            var groupUs = Math.Max(1, singleUs * cisCount);
            var pairsPerInterval = Math.Max(1, (intervalUs * 70 / 100) / groupUs);
            var intervalCeilMs = Math.Max(1, (int)Math.Ceiling(frameMs));
            var availIntervals = Math.Max(1, maxLat / intervalCeilMs);
            var estMaxRtn = Math.Max(0, availIntervals * pairsPerInterval - 1);
            var neededIntervals = Math.Clamp((int)Math.Ceiling((1.0 + rtn) / pairsPerInterval), 1, 10);
            var recMinLat = neededIntervals <= 1
                ? Math.Clamp(intervalCeilMs, 5, 100)
                : Math.Clamp(neededIntervals * intervalCeilMs + 10, 10, 100);

            if (rtn > estMaxRtn && key is "max_latency_ms" or "retransmissions")
            {
                return Loc.T("settings.qos_tight_warning", maxLat, phyStr, octets, estMaxRtn, rtn, recMinLat);
            }
            if (is1M && rtn >= 8 && maxLat >= 75 && key is "max_latency_ms" or "retransmissions" or "phy")
            {
                return Loc.T("settings.qos_1m_airtime_warning", rtn, maxLat);
            }
        }

        return null;
    }

    private void RefreshAllSettingStates()
    {
        if (_settingRows.Count == 0) return;

        _unappliedKeys.Clear();
        var presetAccent = Accent(45, 140, 255);
        var defaultRowBorder = Brush("CardStrokeColorDefaultBrush");
        var defaultCardBg = Brush("CardBackgroundFillColorDefaultBrush");
        var successBrush = Brush("SystemFillColorSuccessBrush");
        var criticalBrush = Brush("SystemFillColorCriticalBrush");
        var secondaryBrush = Brush("TextFillColorSecondaryBrush");
        var unappliedTag = "● " + Loc.T("settings.unapplied");
        var reconnectTag = "● " + Loc.T("settings.reconnect_required");

        foreach (var (key, row) in _settingRows)
        {
            var disabledReason = GetDisabledReason(key);
            if (disabledReason is not null)
            {
                SetControlEnabled(row.Control, false);
                row.Control.Opacity = 0.48;
                row.RowBorder.Background = DisabledRowBackgroundBrush;
                row.RowBorder.BorderBrush = defaultRowBorder;
                row.RowBorder.BorderThickness = new Thickness(0, 0, 0, 1);
                row.RowBorder.CornerRadius = new CornerRadius(4);
                row.RowBorder.Padding = new Thickness(6, 10, 6, 10);
                row.StateNote.Text = disabledReason;
                row.StateNote.Foreground = secondaryBrush;
                row.StateNote.Visibility = Visibility.Visible;
                if (row.Marker.Text == unappliedTag || row.Marker.Text == reconnectTag)
                    row.Marker.Opacity = 0;
                continue;
            }

            // Preset-governed knobs when an automatic preset (Range / Google) is selected:
            // muted gray visual cue so it's unmistakable they are governed by the preset,
            // while remaining clickable so editing automatically switches to Custom.
            if (PresetControlledKeys.Contains(key) && !_customPreset)
            {
                SetControlEnabled(row.Control, true);
                row.Control.Opacity = 0.72;
                row.RowBorder.Background = PresetGovernedBackgroundBrush;
                row.RowBorder.BorderBrush = PresetGovernedBorderBrush;
                row.RowBorder.BorderThickness = new Thickness(1);
                row.RowBorder.CornerRadius = new CornerRadius(6);
                row.RowBorder.Padding = new Thickness(8, 8, 8, 8);
                if (row.Marker.Text == unappliedTag || row.Marker.Text == reconnectTag)
                    row.Marker.Opacity = 0;

                var presetLabel = PresetDisplayName(SettingValue("preset", "range"));
                if (_activeState?.Stream is { } activeStream)
                {
                    var activeVal = FormatActiveValueForPresetKnob(key, activeStream);
                    if (key == "phy" && !activeStream.PhyMatched && activeStream.ActualPhy is { } badPhy)
                    {
                        row.RowBorder.BorderBrush = UnappliedBorderBrush;
                        row.RowBorder.BorderThickness = new Thickness(1.5);
                        row.RowBorder.Background = UnappliedBackgroundBrush;
                        row.StateNote.Text = Loc.T("settings.active_phy_mismatch", activeStream.RequestedPhy, badPhy);
                        row.StateNote.Foreground = criticalBrush;
                    }
                    else
                    {
                        row.StateNote.Text = Loc.T("settings.preset_governed", presetLabel, activeVal);
                        row.StateNote.Foreground = key == "phy" && activeStream.PhyMatched ? successBrush : secondaryBrush;
                    }
                }
                else
                {
                    row.StateNote.Text = Loc.T("settings.preset_governed_idle", presetLabel);
                    row.StateNote.Foreground = secondaryBrush;
                }
                row.StateNote.Visibility = Visibility.Visible;
                continue;
            }

            SetControlEnabled(row.Control, true);
            row.Control.Opacity = 1.0;

            if (CheckUnapplied(key, out var activeDisplay, out var isAdapterScope))
            {
                _unappliedKeys.Add(key);
                row.RowBorder.BorderBrush = UnappliedBorderBrush;
                row.RowBorder.BorderThickness = new Thickness(1.5);
                row.RowBorder.CornerRadius = new CornerRadius(row.IsPresetCard ? 8 : 7);
                row.RowBorder.Background = UnappliedBackgroundBrush;
                row.RowBorder.Padding = row.IsPresetCard
                    ? new Thickness(10, 6, 10, 6)
                    : new Thickness(8, 10, 8, 10);
                row.Marker.Text = unappliedTag;
                row.Marker.Foreground = criticalBrush;
                row.Marker.Opacity = 1;
                row.StateNote.Text = Loc.T(
                    isAdapterScope ? "settings.unapplied_adapter" : "settings.unapplied_active",
                    activeDisplay);
                row.StateNote.Foreground = criticalBrush;
                row.StateNote.Visibility = Visibility.Visible;
                continue;
            }

            // Applied / matching / disconnected state: restore clean border.
            if (row.IsPresetCard)
            {
                row.RowBorder.BorderBrush = presetAccent;
                row.RowBorder.BorderThickness = new Thickness(1);
                row.RowBorder.CornerRadius = new CornerRadius(8);
                row.RowBorder.Background = defaultCardBg;
                row.RowBorder.Padding = new Thickness(10, 6, 10, 6);
            }
            else
            {
                row.RowBorder.BorderBrush = defaultRowBorder;
                row.RowBorder.BorderThickness = new Thickness(0, 0, 0, 1);
                row.RowBorder.CornerRadius = new CornerRadius(0);
                row.RowBorder.Background = TransparentBrush;
                row.RowBorder.Padding = new Thickness(0, 10, 0, 10);
            }
            if (row.Marker.Text == unappliedTag || row.Marker.Text == reconnectTag)
                row.Marker.Opacity = 0;

            // Live hardware-verified notes & Custom QoS interaction warnings.
            string? noteText = null;
            Microsoft.UI.Xaml.Media.Brush noteBrush = secondaryBrush;
            var hardwareMismatch = false;

            if (key == "phy" && _activeState?.Stream is { } phyStream && phyStream.ActualPhy is { } actPhy)
            {
                if (phyStream.PhyMatched)
                {
                    noteText = Loc.T("settings.active_phy_ok", actPhy);
                    noteBrush = successBrush;
                }
                else
                {
                    noteText = Loc.T("settings.active_phy_mismatch", phyStream.RequestedPhy, actPhy);
                    noteBrush = criticalBrush;
                    hardwareMismatch = true;
                }
            }
            else if (key == "acl_phy" && _activeState?.Acl is { } aclState && aclState.TxPhy is not null && aclState.RxPhy is not null)
            {
                if (aclState.RequestedPhy == "auto")
                {
                    noteText = Loc.T("settings.active_acl_phy_auto", aclState.TxPhy, aclState.RxPhy);
                    noteBrush = secondaryBrush;
                }
                else if (aclState.PhyMatched)
                {
                    noteText = Loc.T("settings.active_acl_phy_ok", aclState.TxPhy, aclState.RxPhy);
                    noteBrush = successBrush;
                }
                else
                {
                    noteText = Loc.T("settings.active_acl_phy_mismatch", aclState.RequestedPhy, aclState.TxPhy, aclState.RxPhy);
                    noteBrush = criticalBrush;
                    hardwareMismatch = true;
                }
            }
            else if (key == "max_latency_ms" && _activeState?.Stream is { } latStream && latStream.ActualTransportLatencyMs is { } actualLat)
            {
                noteText = Loc.T("settings.active_transport_info",
                    $"{actualLat:0.##}", latStream.MaxLatencyMs, latStream.Ft?.ToString() ?? "?", latStream.Nse?.ToString() ?? "?", latStream.Packing);
                noteBrush = secondaryBrush;
            }
            else if (key is "link_timeout_s" or "idle_link_latency" && _activeState?.Acl is { } timingAcl
                     && timingAcl.IntervalMs is { } intMs && timingAcl.TimeoutMs is { } toutMs)
            {
                noteText = Loc.T("settings.active_acl_timing", $"{intMs:0.##}", timingAcl.Latency ?? 0, $"{toutMs / 1000.0:0.#}");
                noteBrush = secondaryBrush;
            }
            else if (key == "preset" && _activeState?.Stream is { } pStream && pStream.ActualPhy is { } pPhy)
            {
                noteText = _activeConfigurationText != "—"
                    ? _activeConfigurationText
                    : $"{PresetDisplayName(pStream.Preset)} · PHY {pPhy}";
                noteBrush = pStream.PhyMatched ? successBrush : criticalBrush;
                hardwareMismatch = !pStream.PhyMatched;
            }

            if (BuildCustomQosInteractionNote(key, out var qosBrush) is { } qosNote)
            {
                noteText = noteText is null ? qosNote : $"{noteText}\n{qosNote}";
                noteBrush = qosBrush;
            }

            if (hardwareMismatch)
            {
                row.RowBorder.BorderBrush = UnappliedBorderBrush;
                row.RowBorder.BorderThickness = new Thickness(1.5);
                row.RowBorder.CornerRadius = new CornerRadius(row.IsPresetCard ? 8 : 7);
                row.RowBorder.Background = UnappliedBackgroundBrush;
                if (!row.IsPresetCard) row.RowBorder.Padding = new Thickness(8, 10, 8, 10);
            }

            if (!string.IsNullOrEmpty(noteText))
            {
                row.StateNote.Text = noteText;
                row.StateNote.Foreground = noteBrush;
                row.StateNote.Visibility = Visibility.Visible;
            }
            else
            {
                row.StateNote.Text = "";
                row.StateNote.Visibility = Visibility.Collapsed;
            }
        }

        // Keep top SettingsNotice synchronized with the exact count of red-outlined unapplied settings.
        if (_reconnectNoticeOwned) return;
        if (SettingsNotice.IsOpen && SettingsNotice.Severity == InfoBarSeverity.Error) return;

        if (_unappliedKeys.Count > 0)
        {
            var onlyAdapter = _unappliedKeys.All(k => k == "command_style");
            var needsAcl = _unappliedKeys.Any(RequiresFullAclReconnect);
            SettingsNotice.Severity = InfoBarSeverity.Warning;
            SettingsNotice.Title = "";
            if (onlyAdapter)
            {
                SettingsNotice.Message = Loc.T("settings.unapplied_banner_adapter", _unappliedKeys.Count);
                SettingsNotice.ActionButton = null;
            }
            else if (needsAcl)
            {
                SettingsNotice.Message = Loc.T("settings.unapplied_banner_acl", _unappliedKeys.Count);
                var btn = new Button { Content = Loc.T("settings.reconnect") };
                btn.Click += ReconnectClicked;
                SettingsNotice.ActionButton = btn;
            }
            else
            {
                SettingsNotice.Message = Loc.T("settings.unapplied_banner_stream", _unappliedKeys.Count);
                var btn = new Button { Content = Loc.T("settings.apply_stream") };
                btn.Click += ReconnectClicked;
                SettingsNotice.ActionButton = btn;
            }
            SettingsNotice.IsOpen = true;
            _unappliedBannerOwned = true;
        }
        else if (_unappliedBannerOwned)
        {
            _unappliedBannerOwned = false;
            SettingsNotice.ActionButton = null;
            SettingsNotice.IsOpen = false;
        }
    }

    private async Task ReconnectAfterDelay(string address)
    {
        // The backend emits Disconnected only after ASE, CIS, CIG and ACL
        // teardown has completed. A further three-second delay duplicated that
        // settling time and made every settings reconnect unnecessarily slow.
        // Keep only a short guard for firmware that resumes advertising on the
        // next connection event rather than immediately.
        await Task.Delay(TimeSpan.FromMilliseconds(350));
        if (_connectedAddress is not null || !_adapterOn || _exitRequested || _quitting || _disconnecting) return;
        foreach (var row in _paired) if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
        foreach (var row in _found) if (row.Connecting) row.ApplyFrom(row.With(connecting: false));
        Update(address, row => row.With(connecting: true));
        Busy.IsActive = true;
        Send("connect", new() { ["address"] = address });
    }

    private const int GWLP_WNDPROC = -4;
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private WndProcDelegate? _wndProcDelegate;
    private IntPtr _prevWndProc;

    private void InstallSessionEndHook()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero || _prevWndProc != IntPtr.Zero) return;
        _wndProcDelegate = WindowProc;
        _prevWndProc = SetWindowLongPtr(hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_QUERYENDSESSION)
        {
            return new IntPtr(1);
        }
        if (msg == WM_ENDSESSION && wParam != IntPtr.Zero)
        {
            _exitRequested = true;
            _agent?.Dispose();
        }
        return _prevWndProc != IntPtr.Zero
            ? CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam)
            : IntPtr.Zero;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    /// <summary>
    /// Intercepts mouse wheel events on the control's inner template root before
    /// they bubble up to Slider, NumberBox, or closed ComboBox class handlers,
    /// and forwards the scroll delta to the enclosing ScrollViewer.
    /// </summary>
    private static void SuppressWheelEdit(Control control)
    {
        UIElement? hookedRoot = null;
        PointerEventHandler handler = (_, e) =>
        {
            if (control is ComboBox { IsDropDownOpen: true })
            {
                return;
            }

            e.Handled = true;
            var delta = e.GetCurrentPoint(control).Properties.MouseWheelDelta;
            if (delta != 0 && FindParentScrollViewer(control) is { } scroller)
            {
                var next = Math.Clamp(scroller.VerticalOffset - delta, 0.0, scroller.ScrollableHeight);
                scroller.ChangeView(null, next, null, disableAnimation: false);
            }
        };

        void TryHook()
        {
            if (VisualTreeHelper.GetChildrenCount(control) <= 0) return;
            if (VisualTreeHelper.GetChild(control, 0) is not UIElement root || ReferenceEquals(root, hookedRoot))
            {
                return;
            }
            hookedRoot?.RemoveHandler(UIElement.PointerWheelChangedEvent, handler);
            hookedRoot = root;
            root.AddHandler(UIElement.PointerWheelChangedEvent, handler, handledEventsToo: true);
        }

        control.Loaded += (_, _) => TryHook();
        control.SizeChanged += (_, _) => TryHook();
    }

    private static ScrollViewer? FindParentScrollViewer(DependencyObject? element)
    {
        var current = element;
        while (current is not null)
        {
            current = VisualTreeHelper.GetParent(current);
            if (current is ScrollViewer scroller &&
                scroller.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled)
            {
                return scroller;
            }
        }
        return null;
    }
}

