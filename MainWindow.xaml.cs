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
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using PilotEars.Audio;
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

public partial class MainWindow : Window
{
    private readonly AudioEngine _engine = new();
    private readonly DiscordDucker _ducker;
    private readonly Settings _settings;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _vpilotWatchTimer;
    private readonly DispatcherTimer _reconnectTimer;
    private int _reconnectAttempts;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _wasVPilotRunning;
    private bool _loaded;
    private bool _uiBuilt;   // sliders fire ValueChanged while the XAML is still loading
    private bool _reallyQuit;
    private string _lang = "EN";

    // live display state
    private double _inDisp = -90, _outDisp = -90;
    private DateTime _lastSignalUtc = DateTime.MinValue;
    private DateTime _lastSourceSignalUtc = DateTime.MinValue;
    private int _tick;
    private MMDevice? _sourceMeterDevice;
    private string? _sourceMeterDeviceId;

    private static readonly string[] BuiltinModes = { "VATSIM", "Live", "Aggressive", "Minimal" };
    private readonly Dictionary<string, Button> _modeButtons = new();

    public MainWindow()
    {
        InitializeComponent();
        _uiBuilt = true;
        _settings = Settings.Load();
        if (_settings.CompactMode) Width = 430;   // must be set before the first show
        // Ducker triggers off the smoothed envelope (stable across syllable gaps),
        // not the raw peak (would flutter and pump on speech).
        _ducker = new DiscordDucker(() => _engine.CurrentInputEnvelope);

        _meterTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _meterTimer.Tick += MeterTimer_Tick;
        _meterTimer.Start();

        // Polls every 2 seconds for vPilot/xPilot start — cheap, doesn't impact audio
        _vpilotWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _vpilotWatchTimer.Tick += VPilotWatchTimer_Tick;
        _vpilotWatchTimer.Start();

        // Device loss (unplug, BT sleep, driver reset) → show it and keep
        // retrying in the background until the devices are back.
        _reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _reconnectTimer.Tick += ReconnectTimer_Tick;
        _engine.UnexpectedlyStopped += ex => Dispatcher.BeginInvoke(() => OnEngineLost(ex));

        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += OnStateChanged;
    }

    // ═══════════════════════════ window / tray ═══════════════════════════

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_settings.MinimizeToTray && WindowState == WindowState.Minimized)
        {
            EnsureTrayIcon();
            Hide();
        }
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null) { _trayIcon.Visible = true; return; }
        _trayIcon = new System.Windows.Forms.NotifyIcon { Icon = RenderLogoToIcon(32), Text = "PilotEars", Visible = true };
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
        RebuildTrayMenu();
    }

    private void RebuildTrayMenu()
    {
        if (_trayIcon is null) return;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("trayShow")).Click += (_, _) => ShowFromTray();
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(Loc.T("trayQuit")).Click += (_, _) =>
        {
            _reallyQuit = true;
            if (_trayIcon is not null) _trayIcon.Visible = false;
            System.Windows.Application.Current.Shutdown();
        };
        _trayIcon.ContextMenuStrip?.Dispose();
        _trayIcon.ContextMenuStrip = menu;
    }

    private void HideTrayIcon()
    {
        if (_trayIcon is null) return;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayIcon = null;
    }

    private System.Drawing.Icon RenderLogoToIcon(int size)
    {
        var rtb = RenderLogo(size);
        using var ms = new System.IO.MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        encoder.Save(ms);
        ms.Position = 0;
        using var bmp = new System.Drawing.Bitmap(ms);
        // Icon.FromHandle does not own the HICON: clone it into a self-owned
        // icon and free the native handle, otherwise every call leaks a GDI handle.
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)temp.Clone();
        }
        finally { DestroyIcon(hIcon); }
    }

    private RenderTargetBitmap RenderLogo(int size)
    {
        // The logo is authored in a 64×64 coordinate system.
        var drawing = ((DrawingImage)FindResource("AppLogo")).Drawing;
        var visual = new DrawingVisual();
        using (var ctx = visual.RenderOpen())
        {
            ctx.PushTransform(new ScaleTransform(size / 64.0, size / 64.0));
            ctx.DrawDrawing(drawing);
            ctx.Pop();
        }
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        return rtb;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyIcon(IntPtr hIcon);

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        if (_trayIcon is not null && !_settings.MinimizeToTray) _trayIcon.Visible = false;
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
    private void CompactButton_Click(object sender, RoutedEventArgs e) => SetCompact(!_settings.CompactMode);

    private void PinToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.CompactTopmost = PinToggle.IsChecked == true;
        Topmost = _settings.CompactMode && _settings.CompactTopmost;
        _settings.Save();
    }

    // Compact: a small strip with start button, mini scope and status — for
    // using PilotEars next to the sim. Optionally always on top.
    private void SetCompact(bool compact)
    {
        _settings.CompactMode = compact;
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
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        Topmost = compact && _settings.CompactTopmost;
        PinToggle.IsChecked = _settings.CompactTopmost;
        if (_loaded) _settings.Save();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyNativeTitleBarTweaks();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyNativeTitleBarTweaks();
        Icon = RenderLogo(64);
        MaxHeight = SystemParameters.WorkArea.Height;   // small screens: the page scrolls
        BuildModeCards();
        ApplySettingsToUi();
        SetLanguage(_settings.Language ?? "DE");
        SetCompact(_settings.CompactMode);
        VersionLabel.Text = "v" + AppVersion();
        _loaded = true;

        if (App.PendingUpdateInfo is not null) ShowUpdateBanner();
        App.UpdateReady += ShowUpdateBanner;

        if (_settings.StartMinimized) WindowState = WindowState.Minimized;

        await LoadDevicesAsync();
        UpdateSetupState();
    }

    private static string AppVersion()
    {
        try
        {
            var mgr = new Velopack.UpdateManager(new Velopack.Sources.GithubSource("https://github.com/MANFahrer-GF/PilotEars", null, false));
            if (mgr.CurrentVersion is { } v) return v.ToString();
        }
        catch { }
        var info = typeof(App).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        return (info ?? "dev").Split('+')[0] + " (dev)";
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Tray mode: the X button hides to the tray instead of quitting.
        if (_settings.MinimizeToTray && !_reallyQuit)
        {
            e.Cancel = true;
            EnsureTrayIcon();
            Hide();
            return;
        }
        _meterTimer.Stop();
        _vpilotWatchTimer.Stop();
        _reconnectTimer.Stop();
        if (_trayIcon is not null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
        PersistSettings();
        _ducker.Dispose();
        _engine.Dispose();
        try { _sourceMeterDevice?.Dispose(); } catch { }
    }

    // ═══════════════════════════ auto-engage / startup options ═══════════════════════════

    private void VPilotWatchTimer_Tick(object? sender, EventArgs e)
    {
        if (!_loaded || !_settings.AutoEngageOnVPilot) return;
        bool running;
        try { running = AnyProcessStartingWith("vPilot") || AnyProcessStartingWith("xPilot"); }
        catch { return; }
        // Rising edge only; never auto-stop (a vPilot restart must not kill audio).
        if (running && !_wasVPilotRunning && !_engine.IsRunning)
            StartEngine(showErrors: false);
        _wasVPilotRunning = running;
    }

    private static bool AnyProcessStartingWith(string prefix)
    {
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try { if (p.ProcessName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true; }
            catch { }
            finally { p.Dispose(); }
        }
        return false;
    }

    private void AutoStartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (_loaded) AutoStart.SetEnabled(AutoStartWithWindowsBox.IsChecked == true);
    }

    private void AutoEngageOnVPilot_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _settings.AutoEngageOnVPilot = AutoEngageOnVPilotBox.IsChecked == true;
        _settings.Save();
    }

    private void MinimizeToTray_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _settings.MinimizeToTray = MinimizeToTrayBox.IsChecked == true;
        _settings.Save();
        if (_settings.MinimizeToTray) EnsureTrayIcon(); else HideTrayIcon();
    }

    private void StartMinimized_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _settings.StartMinimized = StartMinimizedBox.IsChecked == true;
        _settings.Save();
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
            PersistSettings();
            if (App.PendingUpdateManager is { } mgr && App.PendingUpdateInfo is { } info)
                mgr.WaitExitThenApplyUpdates(info.TargetFullRelease);
        }
        catch { /* Velopack applies it on the next manual launch */ }
        _reallyQuit = true;
        System.Windows.Application.Current.Shutdown();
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

        if (_engine.IsRunning)
        {
            // max-hold since the last frame → no peak is ever missed by the display
            float inDb = PeakToDb(_engine.TakeInputPeak());
            float outDb = PeakToDb(_engine.TakeOutputPeak());
            // fast up, gentle down: smooth, rounded curves instead of a saw-tooth
            _inDisp = Smooth(_inDisp, Finite(inDb));
            _outDisp = Smooth(_outDisp, Finite(outDb));
            if (inDb > -50) _lastSignalUtc = now;

            double duck = _ducker.CurrentDuckAmount * _ducker.DuckAmount;
            if (_settings.CompactMode) MiniScope.Push(_inDisp, _outDisp, duck);
            else Scope.Push(_inDisp, _outDisp, duck);

            // the power halo breathes with what you hear
            double level = Math.Clamp((_outDisp + 48) / 42, 0, 1);
            PowerHalo.Opacity = MiniHalo.Opacity = 0.15 + 0.85 * level;

            if (_tick % 4 == 0)
            {
                InLevelText.Text = DbText(_inDisp);
                OutLevelText.Text = MiniLevelText.Text = DbText(_outDisp);
                var g = _engine.CurrentAgcGainDb;
                GainText.Text = (g >= 0 ? "+" : "") + g.ToString("0") + " dB";
            }
        }

        UpdateDiscordLive();
        if (_tick % 3 == 0) UpdateSourceSignal(now);
        if (_tick % 5 == 0) UpdateStatus(now);
        if (_tick % 15 == 0 && FineExpander.IsExpanded) UpdateDiagnostics();
    }

    private static double Finite(float db) => float.IsFinite(db) ? db : -90;
    private static double Smooth(double shown, double now) => shown + (now - shown) * (now > shown ? 0.55 : 0.12);
    private static string DbText(double db) => db <= -60 ? "—" : $"{db:0} dB";

    private static float PeakToDb(float linear) =>
        linear <= 1e-6f ? float.NegativeInfinity : 20f * MathF.Log10(linear);

    private static double DbToMeter(double db) =>
        double.IsFinite(db) ? Math.Clamp((db + 60.0) * (100.0 / 60.0), 0, 100) : 0;

    private enum Status { Off, Setup, Live, Waiting, Ducking, Lost }
    private Status _status = (Status)(-1);

    private void UpdateStatus(DateTime now)
    {
        Status s;
        if (_reconnectTimer.IsEnabled) s = Status.Lost;
        else if (_engine.IsRunning)
            s = _ducker.IsCurrentlyDucking ? Status.Ducking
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
        bool on = _engine.IsRunning;
        PowerText.Text = Loc.T(on ? "powerStop" : "powerStart");
        var ring = on ? (Brush)FindResource("AccentGradientDiag") : _reconnectTimer.IsEnabled ? RedBrush : Frozen(Color.FromArgb(0x26, 0xff, 0xff, 0xff));
        var icon = on ? (Brush)FindResource("AccentGradientDiag") : (Brush)FindResource("TextSecondary");
        PowerRing.Stroke = MiniRing.Stroke = ring;
        PowerIcon.Stroke = MiniPowerIcon.Stroke = icon;
        PowerText.Foreground = on ? (Brush)FindResource("AccentGradient") : (Brush)FindResource("TextPrimary");
        if (!on) PowerHalo.Opacity = MiniHalo.Opacity = 0;
        PowerHint.Text = on ? Loc.F("powerHintOn", Math.Round(_engine.EstimatedLatencyMs))
                       : _reconnectTimer.IsEnabled ? Loc.T("engineLost")
                       : SetupComplete() ? Loc.T("powerHintOff") : Loc.T("powerHintSetup");
        CompareButton.IsEnabled = on;
    }

    private void UpdateDiscordLive()
    {
        float reduction = _ducker.CurrentDuckAmount * _ducker.DuckAmount;
        double remaining = 100.0 * (1 - reduction);
        DuckLiveMeter.Value = remaining;
        if (_tick % 3 == 0) DuckLiveLabel.Text = $"{remaining:0}%";

        if (_tick % 10 != 0) return;
        var dev = _ducker.LastDiscordDeviceNames;
        bool found = !string.IsNullOrEmpty(dev) && _ducker.LastDiscordSessionCount > 0
                     || !string.IsNullOrEmpty(dev) && !_ducker.IsRunning;
        DiscordStatusText.Text = string.IsNullOrEmpty(dev) ? Loc.T("discordNotFound") : Loc.F("discordFound", dev);
        DiscordDot.Fill = found ? (_ducker.IsCurrentlyDucking ? AmberBrush : GreenBrush) : GreyBrush;
        var seen = _ducker.LastSeenProcessNames;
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
        var b = _engine.Bridge;
        DiagText.Text = !_engine.IsRunning || b is null
            ? Loc.T("diagOff")
            : Loc.F("diag", _engine.InputFormatDescription ?? "", _engine.OutputFormatDescription ?? "",
                    b.AverageBufferedMs, b.TargetMs, b.DriftCorrectionPpm, b.Underruns);
    }

    // ═══════════════════════════ devices ═══════════════════════════

    private async Task LoadDevicesAsync(bool disableWhileLoading = true)
    {
        // disableWhileLoading=false from DropDownOpened: toggling IsEnabled on an
        // open popup makes WPF close it immediately.
        if (disableWhileLoading) { InputDeviceBox.IsEnabled = false; OutputDeviceBox.IsEnabled = false; }

        // Enumerate off the UI thread (cold COM init can take ~500 ms). Only
        // strings cross back: MMDevice instances are apartment-bound.
        var devices = await Task.Run(() =>
        {
            try
            {
                return new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .Select(d => new DeviceItem(d.ID, d.FriendlyName)).ToList();
            }
            catch { return new List<DeviceItem>(); }
        });

        _suppressDeviceSelectionEvent = true;
        try
        {
            InputDeviceBox.ItemsSource = devices;
            OutputDeviceBox.ItemsSource = devices.ToList();
            var discordChoices = new List<DeviceItem> { new("", Loc.T("discordSrcNone")) };
            discordChoices.AddRange(devices);
            DiscordSourceBox.ItemsSource = discordChoices;

            InputDeviceBox.SelectedItem = devices.FirstOrDefault(d => d.Id == _settings.InputDeviceId);
            OutputDeviceBox.SelectedItem = ((List<DeviceItem>)OutputDeviceBox.ItemsSource).FirstOrDefault(d => d.Id == _settings.OutputDeviceId);
            // New user: preselect nothing for the source (it must be an UNUSED
            // output, we can't guess it), but the default device for the headset.
            if (OutputDeviceBox.SelectedItem is null && _settings.OutputDeviceId is null)
            {
                try
                {
                    using var def = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    OutputDeviceBox.SelectedItem = ((List<DeviceItem>)OutputDeviceBox.ItemsSource).FirstOrDefault(d => d.Id == def.ID);
                }
                catch { }
            }
            DiscordSourceBox.SelectedItem = discordChoices.FirstOrDefault(d => d.Id == (_settings.DiscordSourceDeviceId ?? "")) ?? discordChoices[0];
        }
        finally { _suppressDeviceSelectionEvent = false; }

        if (disableWhileLoading) { InputDeviceBox.IsEnabled = true; OutputDeviceBox.IsEnabled = true; }
        UpdateSetupState();
    }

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
        PersistSettings();
        UpdateSetupState();
        ApplyAllToDucker();
        if (_engine.IsRunning)
        {
            // switch devices on the fly — a brief gap, like changing tracks
            StopEngine();
            StartEngine(showErrors: true);
        }
    }

    private void DiscordSourceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _suppressDeviceSelectionEvent) return;
        if (DiscordSourceBox.SelectedItem is DeviceItem item)
            _ducker.LastDiscordDeviceId = _ducker.PinnedDeviceId = string.IsNullOrEmpty(item.Id) ? null : item.Id;
        ApplyAllToDucker();
        PersistSettings();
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

    // ═══════════════════════════ settings ═══════════════════════════

    private void ApplySettingsToUi()
    {
        LatencySlider.Value = _settings.LatencyMs;
        TargetSlider.Value = _settings.NormalizerTargetDb;
        CeilingSlider.Value = _settings.LimiterCeilingDb;
        ReleaseSlider.Value = _settings.LimiterReleaseMs;
        LookaheadSlider.Value = _settings.LimiterLookaheadMs;
        PanSlider.Value = _settings.Pan;
        DuckEnabledBox.IsChecked = _settings.DuckEnabled;
        DuckAmountSlider.Value = _settings.DuckAmount;
        DuckThresholdSlider.Value = 20.0 * Math.Log10(Math.Max(_settings.DuckThreshold, 1e-6f));
        AutoStartWithWindowsBox.IsChecked = AutoStart.IsEnabled;
        AutoEngageOnVPilotBox.IsChecked = _settings.AutoEngageOnVPilot;
        MinimizeToTrayBox.IsChecked = _settings.MinimizeToTray;
        StartMinimizedBox.IsChecked = _settings.StartMinimized;
        if (_settings.MinimizeToTray) EnsureTrayIcon();
        DuckControls.Opacity = _settings.DuckEnabled ? 1 : 0.45;
        ApplyAllToDucker();
        UpdateLabels();
        HighlightMatchingMode();
    }

    private void PersistSettings()
    {
        if (InputDeviceBox.SelectedItem is DeviceItem inItem) _settings.InputDeviceId = inItem.Id;
        if (OutputDeviceBox.SelectedItem is DeviceItem outItem) _settings.OutputDeviceId = outItem.Id;
        _settings.LatencyMs = (int)LatencySlider.Value;
        _settings.NormalizerTargetDb = (float)TargetSlider.Value;
        _settings.LimiterCeilingDb = (float)CeilingSlider.Value;
        _settings.LimiterReleaseMs = (float)ReleaseSlider.Value;
        _settings.LimiterLookaheadMs = (float)LookaheadSlider.Value;
        _settings.Pan = (float)PanSlider.Value;
        _settings.DuckEnabled = DuckEnabledBox.IsChecked == true;
        _settings.DuckAmount = (float)DuckAmountSlider.Value;
        _settings.DuckThreshold = (float)Math.Pow(10.0, DuckThresholdSlider.Value / 20.0);
        if (DiscordSourceBox.SelectedItem is DeviceItem dItem)
            _settings.DiscordSourceDeviceId = string.IsNullOrEmpty(dItem.Id) ? null : dItem.Id;
        _settings.Language = _lang;
        _settings.Save();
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
        CeilingLabel.Text = $"{CeilingSlider.Value:0.#}";
        ReleaseLabel.Text = $"{ReleaseSlider.Value:0}";
        LookaheadLabel.Text = $"{LookaheadSlider.Value:0}";
        LatencyLabel.Text = $"{LatencySlider.Value:0}";
        DuckThresholdLabel.Text = $"{DuckThresholdSlider.Value:0}";
    }

    // ═══════════════════════════ start / stop ═══════════════════════════

    private void OnEngineLost(Exception? ex)
    {
        if (!_engine.IsRunning) return;   // capture + playback both report it — handle once
        StopEngine();
        _reconnectAttempts = 0;
        _reconnectTimer.Start();
        PowerHint.ToolTip = ex?.Message;
        UpdateStatus(DateTime.UtcNow);
    }

    private void ReconnectTimer_Tick(object? sender, EventArgs e)
    {
        if (_engine.IsRunning) { _reconnectTimer.Stop(); return; }
        _reconnectAttempts++;
        if (StartEngine(showErrors: false)) _reconnectTimer.Stop();
        PowerHint.Text = $"{Loc.T("engineLost")} ({_reconnectAttempts})";
    }

    private void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        _reconnectTimer.Stop();   // a manual click always wins over the background reconnect
        if (_engine.IsRunning) StopEngine();
        else StartEngine(showErrors: true);
    }

    private void StopEngine()
    {
        _ducker.Stop();
        _engine.Stop();
        Scope.Clear();
        MiniScope.Clear();
        _inDisp = _outDisp = -90;
        InLevelText.Text = OutLevelText.Text = MiniLevelText.Text = GainText.Text = "—";
        _status = (Status)(-1);
        UpdateStatus(DateTime.UtcNow);
    }

    private bool StartEngine(bool showErrors)
    {
        if (InputDeviceBox.SelectedItem is not DeviceItem inItem || OutputDeviceBox.SelectedItem is not DeviceItem outItem)
        {
            if (showErrors)
            {
                SetupExpander.IsExpanded = true;
                MessageBox.Show(this, Loc.T("pickDevices"), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return false;
        }
        if (inItem.Id == outItem.Id)
        {
            if (showErrors)
            {
                SetupExpander.IsExpanded = true;
                MessageBox.Show(this, Loc.T("sameDevices"), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return false;
        }
        var inDev = ResolveDevice(inItem.Id);
        var outDev = ResolveDevice(outItem.Id);
        if (inDev is null || outDev is null)
        {
            if (showErrors)
                MessageBox.Show(this, Loc.T("startErr") + "\n\nDevice no longer available.", "PilotEars",
                                MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        try
        {
            _engine.Start(inDev, outDev, (int)LatencySlider.Value);
            ApplyAllToEngine();
            ApplyAllToDucker();
            _engine.Bypass = false;
            // A device the user picked restricts ducking to it; automatic = every device.
            var pinned = (DiscordSourceBox.SelectedItem as DeviceItem)?.Id;
            _ducker.PinnedDeviceId = string.IsNullOrEmpty(pinned) ? null : pinned;
            if (_ducker.PinnedDeviceId is not null) _ducker.LastDiscordDeviceId = _ducker.PinnedDeviceId;
            // The loop always runs (detection + meters); Enabled gates volume changes.
            _ducker.Start();
            _lastSignalUtc = DateTime.MinValue;
            PersistSettings();
            _status = (Status)(-1);
            UpdateStatus(DateTime.UtcNow);
            return true;
        }
        catch (Exception ex)
        {
            if (showErrors)
                MessageBox.Show(this, $"{Loc.T("startErr")}\n\n{ex.Message}", "PilotEars", MessageBoxButton.OK, MessageBoxImage.Error);
            _engine.Stop();
            return false;
        }
    }

    private void ApplyAllToEngine()
    {
        _engine.NormalizerTargetDb = (float)TargetSlider.Value;
        _engine.LimiterCeilingDb = (float)CeilingSlider.Value;
        _engine.LimiterReleaseMs = (float)ReleaseSlider.Value;
        _engine.LimiterLookaheadMs = (float)LookaheadSlider.Value;
        _engine.Pan = (float)PanSlider.Value;
    }

    private void ApplyAllToDucker()
    {
        _ducker.Enabled = DuckEnabledBox.IsChecked == true;
        _ducker.DuckAmount = (float)DuckAmountSlider.Value;
        _ducker.TriggerThreshold = (float)Math.Pow(10.0, DuckThresholdSlider.Value / 20.0);
        _ducker.AttackMs = Math.Max(1, _settings.DuckAttackMs);
        _ducker.ReleaseMs = Math.Max(1, _settings.DuckReleaseMs);

        // Discord on its own device (e.g. a USB speakerphone): duck + mute that
        // device's master, per-app volume alone is often ignored by USB DSPs.
        // Same device as the radio: per-app only (must not quiet the radio).
        string? discordDevId = (DiscordSourceBox.SelectedItem as DeviceItem)?.Id;
        string? outputDevId = (OutputDeviceBox.SelectedItem as DeviceItem)?.Id;
        _ducker.DuckDeviceMasterAlso = !string.IsNullOrEmpty(discordDevId) && !string.IsNullOrEmpty(outputDevId)
                                       && !string.Equals(discordDevId, outputDevId, StringComparison.OrdinalIgnoreCase);
    }

    // Hold-to-compare: the limiter keeps its delay in bypass, so A/B has no time jump.
    private void CompareButton_Down(object sender, MouseButtonEventArgs e)
    {
        if (!_engine.IsRunning) return;
        _engine.Bypass = true;
        CompareButton.BorderBrush = AmberBrush;
        CompareButton.Foreground = AmberBrush;
        CompareButton.CaptureMouse();
        e.Handled = true;
    }

    private void CompareButton_Up(object sender, EventArgs e)
    {
        if (!_engine.Bypass && CompareButton.BorderBrush != AmberBrush) return;
        _engine.Bypass = false;
        CompareButton.ClearValue(Button.BorderBrushProperty);
        CompareButton.ClearValue(Button.ForegroundProperty);
        if (CompareButton.IsMouseCaptured) CompareButton.ReleaseMouseCapture();
    }

    // ═══════════════════════════ sliders ═══════════════════════════

    private void LatencySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLabels();

    private void TargetSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        if (_loaded) _engine.NormalizerTargetDb = (float)TargetSlider.Value;
        ClearPresetIfManual();
    }

    private void CeilingSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        if (_loaded) _engine.LimiterCeilingDb = (float)CeilingSlider.Value;
        ClearPresetIfManual();
    }

    private void LookaheadSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        if (_loaded) _engine.LimiterLookaheadMs = (float)LookaheadSlider.Value;
        ClearPresetIfManual();
    }

    private void ReleaseSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        if (_loaded) _engine.LimiterReleaseMs = (float)ReleaseSlider.Value;
        ClearPresetIfManual();
    }

    private void PanSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        if (_loaded) _engine.Pan = (float)PanSlider.Value;
    }

    private void DuckEnabled_Changed(object sender, RoutedEventArgs e)
    {
        DuckControls.Opacity = DuckEnabledBox.IsChecked == true ? 1 : 0.45;
        if (!_loaded) return;
        // The loop keeps running (detection + meters); Enabled=false restores volumes.
        _ducker.Enabled = DuckEnabledBox.IsChecked == true;
        _settings.DuckEnabled = _ducker.Enabled;
        _settings.Save();
    }

    private void DuckAmountSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        if (_loaded) _ducker.DuckAmount = (float)DuckAmountSlider.Value;
    }

    private void DuckThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateLabels();
        if (_loaded) _ducker.TriggerThreshold = (float)Math.Pow(10.0, DuckThresholdSlider.Value / 20.0);
    }

    // ═══════════════════════════ modes / presets ═══════════════════════════

    private bool _applyingPreset;
    private string? _activePreset;
    private bool _activePresetIsCustom;   // a custom preset may share a builtin's name

    private record struct Mode(float Target, float Ceiling, float Release, float Lookahead, float Latency);

    // VATSIM = reference values users confirmed for VATSIM radio.
    private static Mode BuiltinMode(string name) => name switch
    {
        "VATSIM" => new(-18f, -3f, 200f, 150f, 170f),
        "Live" => new(-15f, -3f, 50f, 5f, float.NaN),
        "Aggressive" => new(-12f, -3f, 30f, 5f, float.NaN),
        _ => new(-20f, -1f, 100f, 0f, float.NaN),   // Minimal
    };

    private void BuildModeCards()
    {
        ModeGrid.Children.Clear();
        _modeButtons.Clear();
        for (int i = 0; i < BuiltinModes.Length; i++)
        {
            var name = BuiltinModes[i];
            var btn = new Button
            {
                Style = (Style)FindResource("ModeCard"),
                Margin = new Thickness(0, 0, i < BuiltinModes.Length - 1 ? 8 : 0, 0),
            };
            btn.Click += (_, _) =>
            {
                var m = BuiltinMode(name);
                ApplyPreset(m.Target, m.Ceiling, m.Release, m.Lookahead, latency: m.Latency);
                SetActivePreset(name);
            };
            ModeGrid.Children.Add(btn);
            _modeButtons[name] = btn;
        }
        UpdateModeTexts();
    }

    private void UpdateModeTexts()
    {
        foreach (var (name, btn) in _modeButtons)
        {
            var m = BuiltinMode(name);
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

    private void ApplyPreset(float target, float ceiling, float release, float lookahead,
                             float pan = float.NaN, float latency = float.NaN)
    {
        _applyingPreset = true;
        try
        {
            TargetSlider.Value = target;
            CeilingSlider.Value = ceiling;
            ReleaseSlider.Value = release;
            LookaheadSlider.Value = lookahead;
            if (!float.IsNaN(pan)) PanSlider.Value = pan;
            if (!float.IsNaN(latency)) LatencySlider.Value = latency;
        }
        finally { _applyingPreset = false; }
        PersistSettings();
    }

    private void ClearPresetIfManual()
    {
        if (_loaded && !_applyingPreset && _activePreset is not null) SetActivePreset(null);
    }

    private void SetActivePreset(string? name, bool isCustom = false)
    {
        _activePreset = name;
        _activePresetIsCustom = isCustom;
        UpdatePresetHighlight();
    }

    // On start: light up the mode whose values the saved settings still match.
    private void HighlightMatchingMode()
    {
        foreach (var name in BuiltinModes)
        {
            var m = BuiltinMode(name);
            if (Math.Abs(TargetSlider.Value - m.Target) < 0.01 && Math.Abs(CeilingSlider.Value - m.Ceiling) < 0.01 &&
                Math.Abs(ReleaseSlider.Value - m.Release) < 0.5 && Math.Abs(LookaheadSlider.Value - m.Lookahead) < 0.5)
            {
                SetActivePreset(name);
                return;
            }
        }
        SetActivePreset(null);
    }

    private void UpdatePresetHighlight()
    {
        var normal = (Style)FindResource("ModeCard");
        var active = (Style)FindResource("ModeCardActive");
        foreach (var (name, btn) in _modeButtons)
            btn.Style = !_activePresetIsCustom && _activePreset == name ? active : normal;

        var chip = (Style)FindResource("Chip");
        var chipActive = (Style)FindResource("ChipActive");
        foreach (var child in CustomPresetsPanel.Children)
            if (child is Button b && b.Tag is PresetData p)
                b.Style = _activePresetIsCustom && p.Name == _activePreset ? chipActive : chip;
    }

    private void RebuildPresetButtons()
    {
        CustomPresetsPanel.Children.Clear();
        if (_settings.CustomPresets.Count > 0)
            CustomPresetsPanel.Children.Add(new TextBlock
            {
                Text = Loc.T("myModes"), Style = (Style)FindResource("Label"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 6),
            });

        foreach (var p in _settings.CustomPresets)
        {
            var captured = p;
            var btn = new Button { Style = (Style)FindResource("Chip"), Content = p.Name, Tag = p };
            btn.Click += (_, _) =>
            {
                ApplyPreset(captured.TargetDb, captured.CeilingDb, captured.ReleaseMs, captured.LookaheadMs, captured.Pan);
                SetActivePreset(captured.Name, isCustom: true);
            };
            var del = new MenuItem { Header = Loc.T("deletePreset") };
            del.Click += (_, _) => { _settings.CustomPresets.Remove(captured); _settings.Save(); RebuildPresetButtons(); };
            btn.ContextMenu = new ContextMenu { Items = { del } };
            CustomPresetsPanel.Children.Add(btn);
        }

        var add = new Button { Style = (Style)FindResource("Chip"), Content = Loc.T("saveMode"), Foreground = BlueBrush, BorderBrush = Brushes.Transparent, Background = Brushes.Transparent };
        add.Click += SavePreset_Click;
        CustomPresetsPanel.Children.Add(add);
        UpdatePresetHighlight();
    }

    private void SavePreset_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PresetNameDialog(Loc.T("dlgSaveTitle"), Loc.T("dlgSavePrompt"), Loc.T("btnSave"), Loc.T("btnCancel")) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var name = dlg.PresetName;
        _settings.CustomPresets.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        _settings.CustomPresets.Add(new PresetData
        {
            Name = name,
            TargetDb = (float)TargetSlider.Value,
            CeilingDb = (float)CeilingSlider.Value,
            ReleaseMs = (float)ReleaseSlider.Value,
            LookaheadMs = (float)LookaheadSlider.Value,
            Pan = (float)PanSlider.Value,
        });
        _settings.Save();
        RebuildPresetButtons();
        SetActivePreset(name, isCustom: true);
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
        RebuildTrayMenu();
        UpdateLabels();
        if (DiscordSourceBox.ItemsSource is List<DeviceItem> items && items.Count > 0 && items[0].Id == "")
        {
            // relabel the "(automatic)" entry without losing the selection
            var sel = DiscordSourceBox.SelectedIndex;
            items[0] = new DeviceItem("", Loc.T("discordSrcNone"));
            DiscordSourceBox.Items.Refresh();
            DiscordSourceBox.SelectedIndex = sel;
        }
        _status = (Status)(-1);
        UpdateStatus(DateTime.UtcNow);
        if (_loaded) PersistSettings();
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
        // Free scan across all devices with a few retries — Discord's session
        // can be momentarily inactive.
        DiscordAutoBtn.IsEnabled = false;
        DiscordAutoBtn.Content = "…";
        bool found = false;
        try { found = await _ducker.ScanWithRetryAsync(attempts: 4, delayMs: 150); }
        finally
        {
            DiscordAutoBtn.Content = Loc.T("btnFind");
            DiscordAutoBtn.IsEnabled = true;
        }

        var detected = _ducker.LastDiscordDeviceNames;
        if (!found || string.IsNullOrEmpty(detected))
        {
            MessageBox.Show(this, Loc.T("notFoundMsg"), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // Match by device id (exact), refresh the list once if needed.
        var detectedId = _ducker.LastDiscordDeviceId;
        var match = FindDiscordItemById(detectedId);
        if (match is null && !string.IsNullOrEmpty(detectedId))
        {
            await LoadDevicesAsync(disableWhileLoading: false);
            match = FindDiscordItemById(detectedId);
        }
        if (match is null)
        {
            MessageBox.Show(this, Loc.F("notInListMsg", detected), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _suppressDeviceSelectionEvent = true;
        DiscordSourceBox.SelectedItem = match;
        _suppressDeviceSelectionEvent = false;
        _ducker.LastDiscordDeviceId = _ducker.PinnedDeviceId = match.Id;
        ApplyAllToDucker();
        PersistSettings();
        if (OutputDeviceBox.SelectedItem is DeviceItem outItem && outItem.Id == match.Id)
            MessageBox.Show(this, Loc.T("sameDeviceNote"), "PilotEars", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private DeviceItem? FindDiscordItemById(string? id) =>
        string.IsNullOrEmpty(id) ? null
        : (DiscordSourceBox.ItemsSource as IEnumerable<DeviceItem>)?.FirstOrDefault(d =>
              string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));

    private async void TestDuckButton_Click(object sender, RoutedEventArgs e)
    {
        TestDuckButton.IsEnabled = false;
        var testTask = _ducker.ForceDuckAsync(2000);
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
