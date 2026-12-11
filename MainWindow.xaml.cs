using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using ComboBox = System.Windows.Controls.ComboBox;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using PilotEars.Audio;
using PilotEars.Control;
using PilotEars.Ui;
// Disambiguate WPF vs WinForms (we use WPF for everything except NotifyIcon)
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using MenuItem = System.Windows.Controls.MenuItem;
using ContextMenu = System.Windows.Controls.ContextMenu;

namespace PilotEars;

/// <summary>
/// Display and input only. Everything that matters (audio, ducking, settings,
/// presets, reconnecting) lives in <see cref="PilotEarsController"/>, which
/// AeroACARS drives through the pipe at the same time.
/// </summary>
public partial class MainWindow : Window
{
    private readonly PilotEarsController _ctl;
    private readonly MeterTap _meters;
    private readonly DispatcherTimer _meterTimer;
    private bool _loaded;
    private bool _uiBuilt;      // sliders fire ValueChanged while the XAML is still loading
    private bool _applyingUi;   // settings → controls: don't echo the values back
    private bool _reallyClose;
    private string _lang = "DE";

    // live display state
    private double _inDisp = -90, _outDisp = -90;
    private DateTime _lastSignalUtc = DateTime.MinValue;
    private DateTime _lastSourceSignalUtc = DateTime.MinValue;
    private int _tick;
    private MMDevice? _sourceMeterDevice;
    private string? _sourceMeterDeviceId;

    private readonly Dictionary<string, Button> _modeButtons = new();

    private Settings Cfg => _ctl.Config;

    private readonly bool _startMinimized;

    /// <param name="startMinimized">Only for the window opened at app start: "start minimized" must not hide a window the user asked for later.</param>
    public MainWindow(PilotEarsController controller, bool startMinimized = false)
    {
        _ctl = controller;
        _startMinimized = startMinimized;
        InitializeComponent();
        _uiBuilt = true;
        if (Cfg.CompactMode) Width = 430;   // must be set before the first show

        _meters = _ctl.CreateMeterTap();
        _meterTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _meterTimer.Tick += MeterTimer_Tick;
        _meterTimer.Start();

        // The controller may change from the pipe at any time: refresh, never block it.
        _ctl.StatusChanged += OnControllerStatus;
        _ctl.ConfigChanged += OnControllerConfig;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        StateChanged += OnStateChanged;
    }

    private void OnControllerStatus(ControllerStatus s) => Dispatcher.BeginInvoke(() =>
    {
        if (!_loaded) return;
        if (!s.Running) ClearLiveDisplay();
        PowerHint.ToolTip = s.LastError?.Message;
        UpdatePresetHighlight();
        _status = (Status)(-1);
        UpdateStatus(DateTime.UtcNow);
    });

    private void OnControllerConfig(Settings cfg, object? source)
    {
        if (ReferenceEquals(source, this)) return;   // our own change: the controls already show it
        Dispatcher.BeginInvoke(() =>
        {
            if (!_loaded) return;
            ApplySettingsToUi();
            SelectDevicesFromConfig();
            if (cfg.Language != _lang) SetLanguage(cfg.Language);
        });
    }

    /// <summary>Change settings through the controller; shows invalid choices instead of crashing.</summary>
    private bool Set(Action<Settings> edit, bool saveNow = false)
    {
        if (!_loaded || _applyingUi) return false;
        try
        {
            _ctl.UpdateConfig(edit, this, saveNow);
            return true;
        }
        catch (ControllerException ex)
        {
            ShowError(ex);
            return false;
        }
    }

    // ═══════════════════════════ window / tray ═══════════════════════════

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (Cfg.MinimizeToTray && WindowState == WindowState.Minimized)
        {
            Hide();
            App.Current.UpdateTray();
        }
    }

    // Native title bar: no maximize box, dark chrome on Windows 10/11.
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private bool _backdropApplied;

    // Dark title-bar mode, rounded Windows 11 corners and the Mica backdrop.
    // Windows 10 (no Mica) keeps the solid navy background.
    private void ApplyNativeTitleBarTweaks()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            SetWindowLong(hwnd, -16, GetWindowLong(hwnd, -16) & ~0x10000 & ~0x80000);   // WS_MAXIMIZEBOX, WS_SYSMENU (own buttons)
            int dark = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)     // DWMWA_USE_IMMERSIVE_DARK_MODE
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));          // early Win10 builds
            int round = 2;                                                      // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));             // DWMWA_WINDOW_CORNER_PREFERENCE
            if (!_backdropApplied)
            {
                int mica = 2;                                                   // DWMSBT_MAINWINDOW (Mica)
                if (DwmSetWindowAttribute(hwnd, 38, ref mica, sizeof(int)) == 0) // DWMWA_SYSTEMBACKDROP_TYPE
                {
                    if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: { } target })
                        target.BackgroundColor = Colors.Transparent;
                    // a translucent navy veil over Mica: depth from the wallpaper,
                    // but always enough contrast for the text
                    RootBorder.Background = Frozen(Color.FromArgb(0xc8, 0x0b, 0x0e, 0x17));
                    _backdropApplied = true;
                }
            }
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0002 | 0x0001 | 0x0004 | 0x0020);
        }
        catch { /* cosmetic */ }
    }

    // ═══════════════════════════ own title bar / compact view ═══════════════════════════

    private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject src) return;
        // don't steal clicks from buttons, sliders, combo boxes …
        for (var d = src; d is not null && d != sender; d = VisualTreeHelper.GetParent(d))
            if (d is ButtonBase or Slider or ComboBox or TextBoxBase) return;
        try { DragMove(); } catch { }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    private void CompactButton_Click(object sender, RoutedEventArgs e) => SetCompact(!Cfg.CompactMode);

    private void PinToggle_Click(object sender, RoutedEventArgs e)
    {
        bool pin = PinToggle.IsChecked == true;
        Set(s => s.CompactTopmost = pin);
        Topmost = Cfg.CompactMode && pin;
    }

    // Compact: a small strip with start button, mini scope and status — for
    // using PilotEars next to the sim. Optionally always on top.
    private void SetCompact(bool compact)
    {
        if (_loaded) Set(s => s.CompactMode = compact);
        FullView.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactView.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        double right = Left + ActualWidth;
        double w = compact ? 430 : 900;
        Width = w;
        if (_loaded)
            Dispatcher.BeginInvoke(() =>
            {
                Width = w;
                if (!double.IsNaN(right)) Left = Math.Max(SystemParameters.VirtualScreenLeft, right - w);   // keep the right edge
            }, DispatcherPriority.Loaded);
        Topmost = compact && Cfg.CompactTopmost;
        PinToggle.IsChecked = Cfg.CompactTopmost;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyNativeTitleBarTweaks();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyNativeTitleBarTweaks();
        Icon = Logo.Render(64);
        MaxHeight = SystemParameters.WorkArea.Height;   // small screens: the page scrolls
        BuildModeCards();
        ApplySettingsToUi();
        SetLanguage(Cfg.Language ?? "DE");
        SetCompact(Cfg.CompactMode);
        VersionLabel.Text = "v" + App.AppVersion();
        _loaded = true;

        if (App.PendingUpdateInfo is not null) ShowUpdateBanner();
        App.UpdateReady += ShowUpdateBanner;

        if (_startMinimized && Cfg.StartMinimized) WindowState = WindowState.Minimized;

        await LoadDevicesAsync();
        UpdateSetupState();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Tray mode: the X button hides to the tray instead of quitting.
        if (Cfg.MinimizeToTray && !_reallyClose)
        {
            e.Cancel = true;
            Hide();
            App.Current.UpdateTray();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _meterTimer.Stop();
        _ctl.StatusChanged -= OnControllerStatus;
        _ctl.ConfigChanged -= OnControllerConfig;
        App.UpdateReady -= ShowUpdateBanner;
        _meters.Dispose();
        try { _sourceMeterDevice?.Dispose(); } catch { }
    }

    /// <summary>Close for real, even in tray mode (app shutdown).</summary>
    public void CloseForGood()
    {
        _reallyClose = true;
        Close();
    }

    // ═══════════════════════════ startup options ═══════════════════════════

    private void AutoStartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _applyingUi) return;
        try { _ctl.SetStartWithWindows(AutoStartWithWindowsBox.IsChecked == true, source: this); }
        catch (ControllerException)
        {
            // Windows refused (policy, antivirus): show what is really set
            _applyingUi = true;
            try { AutoStartWithWindowsBox.IsChecked = _ctl.StartWithWindows; }
            finally { _applyingUi = false; }
        }
    }

    private void AutoEngageOnVPilot_Changed(object sender, RoutedEventArgs e)
    {
        bool on = AutoEngageOnVPilotBox.IsChecked == true;
        Set(s => s.AutoEngageOnVPilot = on, saveNow: true);
    }

    private void MinimizeToTray_Changed(object sender, RoutedEventArgs e)
    {
        bool on = MinimizeToTrayBox.IsChecked == true;
        if (Set(s => s.MinimizeToTray = on, saveNow: true)) App.Current.UpdateTray();
    }

    private void StartMinimized_Changed(object sender, RoutedEventArgs e)
    {
        bool on = StartMinimizedBox.IsChecked == true;
        Set(s => s.StartMinimized = on, saveNow: true);
    }

    private void ShowUpdateBanner()
    {
        UpdateBanner.Content = Loc.T("updateReady");
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void UpdateBanner_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.PendingUpdateManager is { } mgr && App.PendingUpdateInfo is { } info)
                mgr.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: false, restart: true,
                    restartArgs: App.Current.StartedHeadless ? new[] { "--headless" } : Array.Empty<string>());
        }
        catch { /* Velopack applies it on the next manual launch */ }
        App.Current.Quit();
    }

    // ═══════════════════════════ live display (30 fps) ═══════════════════════════

    private static readonly Brush GreyBrush = Frozen(Color.FromRgb(0x5d, 0x65, 0x75));
    private static readonly Brush GreenBrush = Frozen(Color.FromRgb(0x34, 0xd3, 0x99));
    private static readonly Brush AmberBrush = Frozen(Color.FromRgb(0xfb, 0xbf, 0x24));
    private static readonly Brush RedBrush = Frozen(Color.FromRgb(0xf8, 0x71, 0x71));
    private static readonly Brush BlueBrush = Frozen(Color.FromRgb(0x38, 0xbd, 0xf8));
    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private void MeterTimer_Tick(object? sender, EventArgs e)
    {
        _tick++;
        var now = DateTime.UtcNow;

        // max-hold since the last frame → no peak is ever missed by the display
        if (_ctl.IsRunning && _meters.Take() is { } m)
        {
            // fast up, gentle down: smooth, rounded curves instead of a saw-tooth
            _inDisp = Smooth(_inDisp, m.InPeakDb);
            _outDisp = Smooth(_outDisp, m.OutPeakDb);
            if (m.InPeakDb > -50) _lastSignalUtc = now;

            double duck = 1 - m.DiscordLevel;
            if (Cfg.CompactMode) MiniScope.Push(_inDisp, _outDisp, duck);
            else Scope.Push(_inDisp, _outDisp, duck);

            // the power halo breathes with what you hear
            double level = Math.Clamp((_outDisp + 48) / 42, 0, 1);
            PowerHalo.Opacity = MiniHalo.Opacity = 0.15 + 0.85 * level;

            if (_tick % 4 == 0)
            {
                InLevelText.Text = DbText(_inDisp);
                OutLevelText.Text = MiniLevelText.Text = DbText(_outDisp);
                var g = m.AgcGainDb;
                GainText.Text = (g >= 0 ? "+" : "") + g.ToString("0") + " dB";
            }
        }

        UpdateDiscordLive();
        if (_tick % 3 == 0) UpdateSourceSignal(now);
        if (_tick % 5 == 0) UpdateStatus(now);
        if (_tick % 15 == 0 && FineExpander.IsExpanded) UpdateDiagnostics();
    }

    private static double Smooth(double shown, double now) => shown + (now - shown) * (now > shown ? 0.55 : 0.12);
    private static string DbText(double db) => db <= -60 ? "—" : $"{db:0} dB";

    private static float PeakToDb(float linear) =>
        linear <= 1e-6f ? float.NegativeInfinity : 20f * MathF.Log10(linear);

    private static double DbToMeter(double db) =>
        double.IsFinite(db) ? Math.Clamp((db + 60.0) * (100.0 / 60.0), 0, 100) : 0;

    private void ClearLiveDisplay()
    {
        Scope.Clear();
        MiniScope.Clear();
        _inDisp = _outDisp = -90;
        InLevelText.Text = OutLevelText.Text = MiniLevelText.Text = GainText.Text = "—";
        _meters.Take();
    }

    private enum Status { Off, Setup, Live, Waiting, Ducking, Lost }
    private Status _status = (Status)(-1);

    private void UpdateStatus(DateTime now)
    {
        var cs = _ctl.Status;
        Status s;
        if (cs.State == EngineState.Reconnecting) s = Status.Lost;
        else if (cs.Running)
            s = cs.DuckingActive ? Status.Ducking
              : (now - _lastSignalUtc).TotalSeconds < 3 ? Status.Live : Status.Waiting;
        else s = SetupComplete() ? Status.Off : Status.Setup;
        if (s == _status) return;
        _status = s;

        (string key, Brush dot, Color bg) = s switch
        {
            Status.Lost => ("statusLost", RedBrush, Color.FromArgb(0x30, 0xfb, 0x71, 0x85)),
            Status.Ducking => ("statusDucking", AmberBrush, Color.FromArgb(0x30, 0xfb, 0xbf, 0x24)),
            Status.Live => ("statusLive", GreenBrush, Color.FromArgb(0x30, 0x34, 0xd3, 0x99)),
            Status.Waiting => ("statusWaiting", GreenBrush, Color.FromArgb(0x1c, 0x34, 0xd3, 0x99)),
            Status.Setup => ("statusSetup", BlueBrush, Color.FromArgb(0x30, 0x22, 0xd3, 0xee)),
            _ => ("statusOff", GreyBrush, Color.FromArgb(0x14, 0xff, 0xff, 0xff)),
        };
        StatusText.Text = MiniStatusText.Text = Loc.T(key);
        StatusDot.Fill = MiniStatusDot.Fill = dot;
        StatusPill.Background = Frozen(bg);
        UpdatePowerButton();
    }

    private void UpdatePowerButton()
    {
        var cs = _ctl.Status;
        bool on = cs.Running, lost = cs.State == EngineState.Reconnecting;
        PowerText.Text = Loc.T(on ? "powerStop" : "powerStart");
        var ring = on ? (Brush)FindResource("AccentGradientDiag") : lost ? RedBrush : Frozen(Color.FromArgb(0x26, 0xff, 0xff, 0xff));
        var icon = on ? (Brush)FindResource("AccentGradientDiag") : (Brush)FindResource("TextSecondary");
        PowerRing.Stroke = MiniRing.Stroke = ring;
        PowerIcon.Stroke = MiniPowerIcon.Stroke = icon;
        PowerText.Foreground = on ? (Brush)FindResource("AccentGradient") : (Brush)FindResource("TextPrimary");
        if (!on) PowerHalo.Opacity = MiniHalo.Opacity = 0;
        PowerHint.Text = on ? Loc.F("powerHintOn", cs.LatencyMs)
                       : lost ? (cs.ReconnectAttempts > 0 ? $"{Loc.T("engineLost")} ({cs.ReconnectAttempts})" : Loc.T("engineLost"))
                       : SetupComplete() ? Loc.T("powerHintOff") : Loc.T("powerHintSetup");
        CompareButton.IsEnabled = on;
    }

    private void UpdateDiscordLive()
    {
        var ducker = _ctl.Ducker;
        float reduction = ducker.CurrentReduction;
        double remaining = 100.0 * (1 - reduction);
        DuckLiveMeter.Value = remaining;
        if (_tick % 3 == 0) DuckLiveLabel.Text = $"{remaining:0}%";

        if (_tick % 3 == 0) UpdatePttLive();
        if (_tick % 10 != 0) return;
        var dev = ducker.LastDiscordDeviceNames;
        bool found = !string.IsNullOrEmpty(dev) && ducker.LastDiscordSessionCount > 0
                     || !string.IsNullOrEmpty(dev) && !ducker.IsRunning;
        DiscordStatusText.Text = string.IsNullOrEmpty(dev) ? Loc.T("discordNotFound") : Loc.F("discordFound", dev);
        DiscordDot.Fill = found ? (ducker.IsCurrentlyDucking ? AmberBrush : GreenBrush) : GreyBrush;
        var seen = ducker.LastSeenProcessNames;
        DiscordStatusText.ToolTip = string.IsNullOrEmpty(seen)
            ? Loc.T("discordNoApps")
            : Loc.T("discordSeen") + "\n  " + seen.Replace(", ", "\n  ");
    }

    // "Is vPilot's audio arriving at the source device?" — works even before
    // Start, straight from the endpoint's peak meter (no capture needed).
    private void UpdateSourceSignal(DateTime now)
    {
        string? id = (InputDeviceBox.SelectedItem as DeviceItem)?.Id;
        if (id != _sourceMeterDeviceId)
        {
            try { _sourceMeterDevice?.Dispose(); } catch { }
            _sourceMeterDevice = string.IsNullOrEmpty(id) ? null : ResolveDevice(id);
            _sourceMeterDeviceId = id;
        }
        float peak = 0;
        try { peak = _sourceMeterDevice?.AudioMeterInformation.MasterPeakValue ?? 0; }
        catch { _sourceMeterDeviceId = null; }
        double db = PeakToDb(peak);
        SourceMeter.Value = DbToMeter(db);
        if (db > -55) _lastSourceSignalUtc = now;
        bool signal = (now - _lastSourceSignalUtc).TotalSeconds < 2;
        SourceSignalText.Text = Loc.T(signal ? "signalYes" : "signalNo");
        SourceSignalText.Foreground = signal ? GreenBrush : (Brush)FindResource("TextTertiary");
    }

    private void UpdateDiagnostics()
    {
        var engine = _ctl.Engine;
        var b = engine.Bridge;
        DiagText.Text = !_ctl.IsRunning || b is null
            ? Loc.T("diagOff")
            : Loc.F("diag", engine.InputFormatDescription ?? "", engine.OutputFormatDescription ?? "",
                    b.AverageBufferedMs, b.TargetMs, b.DriftCorrectionPpm, b.Underruns);
    }

    // ═══════════════════════════ devices ═══════════════════════════

    private async Task LoadDevicesAsync(bool disableWhileLoading = true)
    {
        // disableWhileLoading=false from DropDownOpened: toggling IsEnabled on an
        // open popup makes WPF close it immediately.
        if (disableWhileLoading) { InputDeviceBox.IsEnabled = false; OutputDeviceBox.IsEnabled = false; }

        // Enumerate off the UI thread (cold COM init can take ~500 ms).
        var infos = await Task.Run(_ctl.GetDevices);
        var devices = infos.Select(d => new DeviceItem(d.Id, d.Name)).ToList();

        _suppressDeviceSelectionEvent = true;
        try
        {
            InputDeviceBox.ItemsSource = devices;
            OutputDeviceBox.ItemsSource = devices.ToList();
            var discordChoices = new List<DeviceItem> { new("", Loc.T("discordSrcNone")) };
            discordChoices.AddRange(devices);
            DiscordSourceBox.ItemsSource = discordChoices;
            SelectDevicesFromConfig();

            // New user: preselect nothing for the source (it must be an UNUSED
            // output, we can't guess it), but the default device for the headset.
            if (OutputDeviceBox.SelectedItem is null && Cfg.OutputDeviceId is null &&
                infos.FirstOrDefault(d => d.IsDefault) is { } def)
            {
                OutputDeviceBox.SelectedItem = ((List<DeviceItem>)OutputDeviceBox.ItemsSource).FirstOrDefault(d => d.Id == def.Id);
            }
        }
        finally { _suppressDeviceSelectionEvent = false; }

        if (disableWhileLoading) { InputDeviceBox.IsEnabled = true; OutputDeviceBox.IsEnabled = true; }
        UpdateSetupState();
    }

    private void SelectDevicesFromConfig()
    {
        bool was = _suppressDeviceSelectionEvent;
        _suppressDeviceSelectionEvent = true;
        try
        {
            var c = Cfg;
            if (InputDeviceBox.ItemsSource is List<DeviceItem> ins)
                InputDeviceBox.SelectedItem = ins.FirstOrDefault(d => SameId(d.Id, c.InputDeviceId));
            if (OutputDeviceBox.ItemsSource is List<DeviceItem> outs)
                OutputDeviceBox.SelectedItem = outs.FirstOrDefault(d => SameId(d.Id, c.OutputDeviceId));
            if (DiscordSourceBox.ItemsSource is List<DeviceItem> dis && dis.Count > 0)
                DiscordSourceBox.SelectedItem = dis.FirstOrDefault(d => SameId(d.Id, c.DiscordSourceDeviceId ?? "")) ?? dis[0];
        }
        finally { _suppressDeviceSelectionEvent = was; }
        UpdateSetupState();
    }

    private static bool SameId(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static MMDevice? ResolveDevice(string id)
    {
        try { return new MMDeviceEnumerator().GetDevice(id); }
        catch { return null; }
    }

    private bool SetupComplete() =>
        InputDeviceBox.SelectedItem is DeviceItem i && OutputDeviceBox.SelectedItem is DeviceItem o && i.Id != o.Id;

    private void UpdateSetupState()
    {
        var src = (InputDeviceBox.SelectedItem as DeviceItem)?.FriendlyName;
        var dst = (OutputDeviceBox.SelectedItem as DeviceItem)?.FriendlyName;
        SetupSummary.Text = src is null || dst is null ? "" : $"{Truncate(src, 34)}  →  {Truncate(dst, 34)}";
        if (!SetupComplete()) SetupExpander.IsExpanded = true;
        _status = (Status)(-1);   // re-evaluate pill + power hint
        UpdateStatus(DateTime.UtcNow);
    }

    private bool _suppressDeviceSelectionEvent;

    private async void DeviceBox_DropDownOpened(object sender, EventArgs e)
    {
        // pick up devices plugged in since the last look (USB, Bluetooth)
        await LoadDevicesAsync(disableWhileLoading: false);
    }

    private void DeviceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _suppressDeviceSelectionEvent) return;
        var inId = (InputDeviceBox.SelectedItem as DeviceItem)?.Id;
        var outId = (OutputDeviceBox.SelectedItem as DeviceItem)?.Id;
        // running → the controller switches devices on the fly
        // a box without selection = that device is unplugged right now: keep its id
        if (!Set(s => { s.InputDeviceId = inId ?? s.InputDeviceId; s.OutputDeviceId = outId ?? s.OutputDeviceId; }, saveNow: true))
            SelectDevicesFromConfig();
        UpdateSetupState();
    }

    private void DiscordSourceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _suppressDeviceSelectionEvent) return;
        var id = (DiscordSourceBox.SelectedItem as DeviceItem)?.Id;
        Set(s => s.DiscordSourceDeviceId = string.IsNullOrEmpty(id) ? null : id, saveNow: true);
    }

    private async void TestToneButton_Click(object sender, RoutedEventArgs e)
    {
        if (OutputDeviceBox.SelectedItem is not DeviceItem item) return;
        var dev = ResolveDevice(item.Id);
        if (dev is null) return;
        TestToneButton.IsEnabled = false;
        try { await TestTone.PlayAsync(dev); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "PilotEars", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { dev.Dispose(); TestToneButton.IsEnabled = true; }
    }

    // ═══════════════════════════ settings → controls ═══════════════════════════

    private void ApplySettingsToUi()
    {
        var c = Cfg;
        _applyingUi = true;
        try
        {
            LatencySlider.Value = c.LatencyMs;
            TargetSlider.Value = c.NormalizerTargetDb;
            CeilingSlider.Value = c.LimiterCeilingDb;
            ReleaseSlider.Value = c.LimiterReleaseMs;
            LookaheadSlider.Value = c.LimiterLookaheadMs;
            PanSlider.Value = c.Pan;
            DuckEnabledBox.IsChecked = c.DuckEnabled;
            DuckAmountSlider.Value = c.DuckAmount;
            DuckThresholdSlider.Value = 20.0 * Math.Log10(Math.Max(c.DuckThreshold, 1e-6f));
            AutoStartWithWindowsBox.IsChecked = _ctl.StartWithWindows;
            AutoEngageOnVPilotBox.IsChecked = c.AutoEngageOnVPilot;
            MinimizeToTrayBox.IsChecked = c.MinimizeToTray;
            StartMinimizedBox.IsChecked = c.StartMinimized;
            DuckControls.Opacity = c.DuckEnabled ? 1 : 0.45;
            PttDuckBox.IsChecked = c.PttDuckEnabled;
            PttAmountSlider.Value = c.PttDuckAmount;
            PttControls.Opacity = c.PttDuckEnabled ? 1 : 0.45;
            if (_loaded && c.CompactMode != (CompactView.Visibility == Visibility.Visible)) SetCompact(c.CompactMode);
        }
        finally { _applyingUi = false; }
        UpdateLabels();
        RebuildPresetButtons();
        RebuildExtraPrograms();
    }

    private void UpdateLabels()
    {
        if (!_uiBuilt) return;
        TargetLabel.Text = $"{TargetSlider.Value:0} dB";
        Scope.TargetDb = TargetSlider.Value;
        var p = PanSlider.Value;
        PanLabel.Text = Math.Abs(p) < 0.05 ? Loc.T("center")
                      : p < 0 ? $"{Loc.T("left")} {(int)(-p * 100)}" : $"{Loc.T("right")} {(int)(p * 100)}";
        DuckAmountLabel.Text = $"−{DuckAmountSlider.Value * 100:0}%";
        PttAmountLabel.Text = PttAmountSlider.Value >= 0.995 ? Loc.T("pttOff") : $"−{PttAmountSlider.Value * 100:0}%";
        CeilingLabel.Text = $"{CeilingSlider.Value:0.#}";
        ReleaseLabel.Text = $"{ReleaseSlider.Value:0}";
        LookaheadLabel.Text = $"{LookaheadSlider.Value:0}";
        LatencyLabel.Text = $"{LatencySlider.Value:0}";
        DuckThresholdLabel.Text = $"{DuckThresholdSlider.Value:0}";
    }

    // ═══════════════════════════ start / stop ═══════════════════════════

    private void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // a manual click always wins over the background reconnect
            if (_ctl.IsRunning) _ctl.Stop();
            else _ctl.Start();
        }
        catch (ControllerException ex)
        {
            if (ex.Code is ErrorCodes.NoDevices or ErrorCodes.SameDevice) SetupExpander.IsExpanded = true;
            ShowError(ex);
        }
        _lastSignalUtc = DateTime.MinValue;
        _status = (Status)(-1);
        UpdateStatus(DateTime.UtcNow);
    }

    private void ShowError(ControllerException ex)
    {
        var (text, icon) = ex.Code switch
        {
            ErrorCodes.NoDevices => (Loc.T("pickDevices"), MessageBoxImage.Information),
            ErrorCodes.SameDevice => (Loc.T("sameDevices"), MessageBoxImage.Information),
            ErrorCodes.DeviceNotFound => (Loc.T("startErr") + "\n\nDevice no longer available.", MessageBoxImage.Error),
            ErrorCodes.DiscordNotFound => (Loc.T("notFoundMsg"), MessageBoxImage.Information),
            ErrorCodes.AlreadyRunning => ((string?)null, MessageBoxImage.None),
            _ => ($"{Loc.T("startErr")}\n\n{ex.Message}", MessageBoxImage.Error),
        };
        if (text is not null) MessageBox.Show(this, text, "PilotEars", MessageBoxButton.OK, icon);
    }

    // Hold-to-compare: the limiter keeps its delay in bypass, so A/B has no time jump.
    private void CompareButton_Down(object sender, MouseButtonEventArgs e)
    {
        if (!_ctl.IsRunning) return;
        _ctl.Bypass = true;
        CompareButton.BorderBrush = AmberBrush;
        CompareButton.Foreground = AmberBrush;
        CompareButton.CaptureMouse();
        e.Handled = true;
    }

    private void CompareButton_Up(object sender, EventArgs e)
    {
        if (!_ctl.Bypass && CompareButton.BorderBrush != AmberBrush) return;
        _ctl.Bypass = false;
        CompareButton.ClearValue(Button.BorderBrushProperty);
        CompareButton.ClearValue(Button.ForegroundProperty);
        if (CompareButton.IsMouseCaptured) CompareButton.ReleaseMouseCapture();
    }

    // ═══════════════════════════ sliders ═══════════════════════════

    private void LatencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        int v = (int)LatencySlider.Value;
        Set(s => s.LatencyMs = v);   // running audio restarts in the next radio pause
    }

    private void TargetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)TargetSlider.Value;
        Set(s => s.NormalizerTargetDb = v);
    }

    private void CeilingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)CeilingSlider.Value;
        Set(s => s.LimiterCeilingDb = v);
    }

    private void LookaheadSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)LookaheadSlider.Value;
        Set(s => s.LimiterLookaheadMs = v);
    }

    private void ReleaseSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)ReleaseSlider.Value;
        Set(s => s.LimiterReleaseMs = v);
    }

    private void PanSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)PanSlider.Value;
        Set(s => s.Pan = v);
    }

    private void DuckEnabled_Changed(object sender, RoutedEventArgs e)
    {
        bool on = DuckEnabledBox.IsChecked == true;
        DuckControls.Opacity = on ? 1 : 0.45;
        // The loop keeps running (detection + meters); Enabled=false restores volumes.
        Set(s => s.DuckEnabled = on, saveNow: true);
    }

    private void DuckAmountSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)DuckAmountSlider.Value;
        Set(s => s.DuckAmount = v);
    }

    // ── push-to-talk ducking (2.0.4) ──

    private void PttDuck_Changed(object sender, RoutedEventArgs e)
    {
        bool on = PttDuckBox.IsChecked == true;
        PttControls.Opacity = on ? 1 : 0.45;
        Set(s => s.PttDuckEnabled = on, saveNow: true);
    }

    private void PttAmountSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)PttAmountSlider.Value;
        Set(s => s.PttDuckAmount = v);
    }

    private void PttAssign_Click(object sender, RoutedEventArgs e)
    {
        if (_ctl.PttCapturing) _ctl.CancelPttCapture();
        else _ctl.StartPttCapture(this);
        UpdatePttLive();
    }

    private void PttClear_Click(object sender, RoutedEventArgs e)
    {
        _ctl.CancelPttCapture();
        Set(s => { s.PttBinding = null; s.PttDeviceName = null; }, saveNow: true);
        UpdatePttLive();
    }

    private void UpdatePttLive()
    {
        if (!_uiBuilt) return;
        var i = _ctl.GetPttInfo();
        PttKeyText.Text = PttText(i);
        PttDot.Fill = i.Binding is null ? GreyBrush : i.Pressed ? AmberBrush : GreenBrush;
        PttAssignButton.Content = Loc.T(i.Capturing ? "pttCancel" : "pttAssign");
        PttClearButton.IsEnabled = i.Binding is not null && !i.Capturing;
    }

    internal static string PttText(Control.PttInfo i)
    {
        if (i.Capturing) return Loc.T("pttWaiting");
        if (i.Binding is null) return Loc.T("pttNone");
        var name = i.Kind switch
        {
            "key" => i.KeyName ?? $"VK {i.Code}",
            "mouse" => Loc.F("pttMouse", i.Code switch { 4 => 3, 5 => 4, _ => 5 }),
            _ => Loc.F("pttJoy", string.IsNullOrWhiteSpace(i.Device) ? "Joystick" : i.Device!, i.Button ?? 0),
        };
        return Loc.F(i.Pressed ? "pttKeyHeld" : "pttKey", name);
    }

    private void DuckThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        float v = (float)Math.Pow(10.0, DuckThresholdSlider.Value / 20.0);
        Set(s => s.DuckThreshold = v);
    }

    // ═══════════════════════════ modes / presets ═══════════════════════════

    private void BuildModeCards()
    {
        ModeGrid.Children.Clear();
        _modeButtons.Clear();
        var names = Presets.BuiltinNames;
        for (int i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var btn = new Button
            {
                Style = (Style)FindResource("ModeCard"),
                Margin = new Thickness(0, 0, i < names.Length - 1 ? 8 : 0, 0),
            };
            btn.Click += (_, _) => ApplyPreset(name, custom: false);
            ModeGrid.Children.Add(btn);
            _modeButtons[name] = btn;
        }
        UpdateModeTexts();
    }

    private void UpdateModeTexts()
    {
        foreach (var (name, btn) in _modeButtons)
        {
            var m = Presets.Builtin(name)!.Value;
            btn.Padding = new Thickness(12, 9, 12, 9);
            btn.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center;
            btn.Content = new TextBlock { Text = Loc.T("mode." + name), FontSize = 13.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            // the explanation appears on hover instead of taking up space
            var tip = new StackPanel { MaxWidth = 260 };
            tip.Children.Add(new TextBlock { Text = Loc.T("mode." + name), FontWeight = FontWeights.SemiBold, FontSize = 13 });
            tip.Children.Add(new TextBlock { Text = Loc.T($"mode.{name}.d"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Opacity = 0.85 });
            tip.Children.Add(new TextBlock
            {
                Text = $"{m.Target:0} dB · " + (m.Lookahead > 0 ? Loc.F("modeLa", m.Lookahead) : Loc.T("modeNoLa")),
                Margin = new Thickness(0, 6, 0, 0), Opacity = 0.6, FontSize = 11,
            });
            btn.ToolTip = tip;
            ToolTipService.SetInitialShowDelay(btn, 250);
        }
    }

    private void ApplyPreset(string name, bool custom)
    {
        try
        {
            _ctl.ApplyPreset(name, custom, this);
        }
        catch (ControllerException ex)
        {
            ShowError(ex);
            return;
        }
        ApplySettingsToUi();
    }

    private void UpdatePresetHighlight()
    {
        var active = _ctl.ActivePreset;
        bool isCustom = _ctl.ActivePresetIsCustom;
        var normal = (Style)FindResource("ModeCard");
        var activeStyle = (Style)FindResource("ModeCardActive");
        foreach (var (name, btn) in _modeButtons)
            btn.Style = !isCustom && active == name ? activeStyle : normal;

        var chip = (Style)FindResource("Chip");
        var chipActive = (Style)FindResource("ChipActive");
        foreach (var child in CustomPresetsPanel.Children)
            if (child is Button b && b.Tag is PresetData p)
                b.Style = isCustom && p.Name == active ? chipActive : chip;
    }

    private void RebuildPresetButtons()
    {
        CustomPresetsPanel.Children.Clear();
        var presets = Cfg.CustomPresets;
        if (presets.Count > 0)
            CustomPresetsPanel.Children.Add(new TextBlock
            {
                Text = Loc.T("myModes"), Style = (Style)FindResource("Label"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 6),
            });

        foreach (var p in presets)
        {
            var name = p.Name;
            var btn = new Button { Style = (Style)FindResource("Chip"), Content = p.Name, Tag = p };
            btn.Click += (_, _) => ApplyPreset(name, custom: true);
            var del = new MenuItem { Header = Loc.T("deletePreset") };
            del.Click += (_, _) =>
            {
                if (Set(s => s.CustomPresets.RemoveAll(x => x.Name == name), saveNow: true)) RebuildPresetButtons();
            };
            btn.ContextMenu = new ContextMenu { Items = { del } };
            CustomPresetsPanel.Children.Add(btn);
        }

        var add = new Button { Style = (Style)FindResource("Chip"), Content = Loc.T("saveMode"), Foreground = BlueBrush, BorderBrush = Brushes.Transparent, Background = Brushes.Transparent };
        add.Click += SavePreset_Click;
        CustomPresetsPanel.Children.Add(add);
        UpdatePresetHighlight();
    }

    // Programs the user added for "start automatically" (chips: click removes).
    private void RebuildExtraPrograms()
    {
        ExtraProgramsPanel.Children.Clear();
        foreach (var name in Cfg.ExtraClientPrograms)
        {
            var chip = new Button { Style = (Style)FindResource("Chip"), Content = name + ".exe  ×", ToolTip = Loc.T("removeProgram"), FontSize = 11 };
            var n = name;
            chip.Click += (_, _) =>
            {
                if (Set(s => s.ExtraClientPrograms.RemoveAll(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase)), saveNow: true))
                    RebuildExtraPrograms();
            };
            ExtraProgramsPanel.Children.Add(chip);
        }
        var add = new Button
        {
            Style = (Style)FindResource("Chip"), Content = Loc.T("addProgram"), ToolTip = Loc.T("addProgram.tip"), FontSize = 11,
            Foreground = BlueBrush, BorderBrush = Brushes.Transparent, Background = Brushes.Transparent,
        };
        add.Click += AddProgram_Click;
        ExtraProgramsPanel.Children.Add(add);
    }

    private void AddProgram_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("pickExeTitle"),
            Filter = "Programme / Programs (*.exe)|*.exe",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        var name = VatsimClients.NormalizeProgram(dlg.FileName);
        if (string.IsNullOrEmpty(name)) return;
        if (VatsimClients.IsVatsimClient(name, Cfg.ExtraClientPrograms))
        {
            MessageBox.Show(this, Loc.F("programKnown", name + ".exe"), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (Set(s => s.ExtraClientPrograms.Add(name), saveNow: true)) RebuildExtraPrograms();
    }

    private void SavePreset_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PresetNameDialog(Loc.T("dlgSaveTitle"), Loc.T("dlgSavePrompt"), Loc.T("btnSave"), Loc.T("btnCancel")) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var name = dlg.PresetName;
        bool saved = Set(s =>
        {
            s.CustomPresets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            s.CustomPresets.Add(new PresetData
            {
                Name = name,
                TargetDb = s.NormalizerTargetDb,
                CeilingDb = s.LimiterCeilingDb,
                ReleaseMs = s.LimiterReleaseMs,
                LookaheadMs = s.LimiterLookaheadMs,
                Pan = s.Pan,
            });
        }, saveNow: true);
        if (saved) ApplyPreset(name, custom: true);   // same values: just marks it active
    }

    // ═══════════════════════════ language ═══════════════════════════

    private void LangButton_Click(object sender, RoutedEventArgs e) =>
        SetLanguage(sender == LangDeButton ? "DE" : "EN");

    private void SetLanguage(string lang)
    {
        _lang = lang;
        Loc.Lang = lang;
        LangDeButton.IsChecked = lang == "DE";
        LangEnButton.IsChecked = lang == "EN";
        ApplyTexts(this);
        Scope.TargetLabel = Loc.T("scopeTarget");
        Scope.EmptyText = Loc.T("scopeEmpty");
        Scope.InvalidateVisual();
        FooterPre.Text = Loc.T("footerPre");
        FooterPost.Text = Loc.T("footerPost");
        if (UpdateBanner.Visibility == Visibility.Visible) UpdateBanner.Content = Loc.T("updateReady");
        UpdateModeTexts();
        RebuildPresetButtons();
        RebuildExtraPrograms();
        App.Current.UpdateTray();
        UpdateLabels();
        if (DiscordSourceBox.ItemsSource is List<DeviceItem> items && items.Count > 0 && items[0].Id == "")
        {
            // relabel the "(automatic)" entry without losing the selection
            var sel = DiscordSourceBox.SelectedIndex;
            items[0] = new DeviceItem("", Loc.T("discordSrcNone"));
            _suppressDeviceSelectionEvent = true;
            DiscordSourceBox.Items.Refresh();
            DiscordSourceBox.SelectedIndex = sel;
            _suppressDeviceSelectionEvent = false;
        }
        _status = (Status)(-1);
        UpdateStatus(DateTime.UtcNow);
        if (Cfg.Language != lang) Set(s => s.Language = lang, saveNow: true);
    }

    // Elements carry their text key in Tag; "<key>.tip" becomes the tooltip.
    private static void ApplyTexts(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is FrameworkElement fe && fe.Tag is string key && Loc.Has(key))
            {
                switch (fe)
                {
                    case TextBlock tb: tb.Text = Loc.T(key); break;
                    case ContentControl cc when cc.Content is null or string: cc.Content = Loc.T(key); break;
                }
                if (Loc.Has(key + ".tip")) fe.ToolTip = Loc.T(key + ".tip");
                else if (fe is ContentControl { Content: not (null or string) }) fe.ToolTip = Loc.T(key);   // icon buttons
            }
            ApplyTexts(child);
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // ═══════════════════════════ help / Discord ═══════════════════════════

    private void HelpButton_Click(object sender, RoutedEventArgs e) =>
        new HelpDialog(_lang) { Owner = this }.ShowDialog();

    private async void DiscordAutoBtn_Click(object sender, RoutedEventArgs e)
    {
        DiscordAutoBtn.IsEnabled = false;
        DiscordAutoBtn.Content = "…";
        DiscordDetection? found = null;
        try { found = await _ctl.AutoDetectDiscordAsync(this); }
        catch (ControllerException ex) { ShowError(ex); }
        finally
        {
            DiscordAutoBtn.Content = Loc.T("btnFind");
            DiscordAutoBtn.IsEnabled = true;
        }
        if (found is null) return;

        // the device list may predate the device Discord uses: refresh once
        if (FindDiscordItemById(found.DeviceId) is null) await LoadDevicesAsync(disableWhileLoading: false);
        if (FindDiscordItemById(found.DeviceId) is null)
        {
            MessageBox.Show(this, Loc.F("notInListMsg", found.DeviceNames), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SelectDevicesFromConfig();
        if (SameId(Cfg.OutputDeviceId, found.DeviceId))
            MessageBox.Show(this, Loc.T("sameDeviceNote"), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private DeviceItem? FindDiscordItemById(string? id) =>
        string.IsNullOrEmpty(id) ? null
        : (DiscordSourceBox.ItemsSource as IEnumerable<DeviceItem>)?.FirstOrDefault(d => SameId(d.Id, id));

    private async void TestDuckButton_Click(object sender, RoutedEventArgs e)
    {
        TestDuckButton.IsEnabled = false;
        var testTask = _ctl.TestDuckingAsync();
        for (int s = 2; s > 0; s--)
        {
            TestDuckButton.Content = Loc.F("testRunning", s);
            await Task.Delay(1000);
        }
        int sessions = await testTask;
        TestDuckButton.Content = sessions == 0 ? Loc.T("testFailed") : Loc.F("testOk", sessions);
        TestDuckButton.Foreground = sessions == 0 ? RedBrush : GreenBrush;
        await Task.Delay(2500);
        TestDuckButton.Content = Loc.T("btnTest");
        TestDuckButton.ClearValue(Button.ForegroundProperty);
        TestDuckButton.IsEnabled = true;
    }
}
