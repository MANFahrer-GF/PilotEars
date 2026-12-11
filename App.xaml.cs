using System.IO.Pipes;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using PilotEars.Control;
using Velopack;
using Velopack.Sources;

namespace PilotEars;

/// <summary>
/// Owns the one controller and the remote-control pipe of this user session.
/// <c>PilotEars.exe</c> opens the window; <c>PilotEars.exe --headless</c> runs
/// without one (AeroACARS starts it like that). A second start never builds a
/// second audio chain: it asks the running instance to show its window.
/// </summary>
public partial class App : System.Windows.Application
{
    // GitHub release channel that Velopack uses for update checks.
    private const string UpdateUrl = "https://github.com/MANFahrer-GF/PilotEars";
    private const string InstanceMutexName = @"Local\PilotEars.Instance.v1";
    private const string RegistryKey = @"Software\PilotEars";

    // Set once a background download finishes and is ready to apply on restart.
    // MainWindow watches this and shows the visible "Update ready" pill.
    public static UpdateManager? PendingUpdateManager;
    public static UpdateInfo? PendingUpdateInfo;
    public static event System.Action? UpdateReady;

    public static new App Current => (App)System.Windows.Application.Current;

    public PilotEarsController Controller { get; private set; } = null!;
    public PipeServer? Pipe { get; private set; }

    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    // Only the instance that owns the mutex may replay the Discord crash journal:
    // a second start that exits must not undo the running instance's ducking.
    private static volatile bool _isTheInstance;
    private bool _startedHeadless;
    /// <summary>Started with --headless (tray only); an update restarts it the same way.</summary>
    public bool StartedHeadless => _startedHeadless;
    private MainWindow? _window;
    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _quitting;

    public App()
    {
        // VelopackApp.Build().Run() handles install/uninstall/update events
        // (when this exe is launched by the installer with special command-line
        // flags). For normal launches this is a no-op.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ =>
            {
                UnregisterInstallPath();
                new RegistryAutoStart().SetEnabled(false);   // no Run entry pointing at a deleted exe
            })
            .Run();

        InstallCrashHandlers();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _startedHeadless = e.Args.Any(a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase));

        // one instance per user session: one controller, never two audio chains on one device
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out _ownsMutex);
        if (!_ownsMutex)
        {
            if (!_startedHeadless && !AskRunningInstanceToShowWindow())
                System.Windows.MessageBox.Show(Ui.Loc.T("alreadyRunning"), "PilotEars",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        // If the previous run died while Discord was ducked, put its volume back.
        // Only here, as the one instance: a second start must not undo the running
        // instance's ducking (or delete its journal) in the middle of a transmission.
        _isTheInstance = true;
        Audio.DuckRestoreJournal.RestoreLeftovers();

        RegisterInstallPath(force: e.Args.Any(a => string.Equals(a, "--register", StringComparison.OrdinalIgnoreCase)));
        Controller = new PilotEarsController();
        Ui.Loc.Lang = Controller.Config.Language ?? "DE";
        Pipe = new PipeServer(Controller, AppVersion());
        Pipe.ShowWindowRequested += () => Dispatcher.BeginInvoke(() => ShowMainWindow());
        Pipe.ShutdownRequested += () => Dispatcher.BeginInvoke(Quit);
        Pipe.PendingUpdateVersion = () => PendingUpdateInfo?.TargetFullRelease.Version.ToString();
        Pipe.ApplyUpdateRequested += () => Dispatcher.BeginInvoke(ApplyPendingUpdateAndQuit);
        Pipe.Start();
        // the tray follows changes made over the pipe (language, tray option)
        Controller.ConfigChanged += (cfg, _) => Dispatcher.BeginInvoke(() =>
        {
            if (_window is null) Ui.Loc.Lang = cfg.Language ?? "DE";
            UpdateTray();
        });

        // Fire-and-forget update check on startup. Downloads in the background
        // and notifies MainWindow via UpdateReady so user sees a visible pill.
        _ = TryCheckForUpdatesAsync();
        // Pilot Ears often runs for days in the tray: look again now and then.
        _updateTimer = new System.Windows.Threading.DispatcherTimer { Interval = UpdateRecheck };
        _updateTimer.Tick += (_, _) => { if (PendingUpdateInfo is null) _ = TryCheckForUpdatesAsync(); };
        _updateTimer.Start();

        if (_startedHeadless) UpdateTray();
        else ShowMainWindow(atStartup: true);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // A driver call that hangs while stopping must not leave an invisible
        // zombie that holds the instance lock: wait 5 s, then restore Discord and go.
        var stop = Task.Run(() =>
        {
            try { Pipe?.Dispose(); } catch { }
            try { (Controller as IDisposable)?.Dispose(); } catch { }
        });
        if (!stop.Wait(TimeSpan.FromSeconds(5)))
        {
            LogCrash("exit", new TimeoutException("audio did not stop within 5 s"));
            if (_isTheInstance) Audio.DiscordDucker.EmergencyRestoreAll();
            if (_ownsMutex) try { _instanceMutex?.ReleaseMutex(); } catch { }
            Environment.Exit(1);
        }
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        if (_ownsMutex) try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    // ═══════════════════════════ window / tray ═══════════════════════════

    public void ShowMainWindow() => ShowMainWindow(atStartup: false);

    private void ShowMainWindow(bool atStartup)
    {
        if (_quitting) return;
        if (_window is null)
        {
            _window = new MainWindow(Controller, startMinimized: atStartup);
            _window.Closed += (_, _) => { _window = null; OnWindowClosed(); };
            _window.Show();
        }
        else
        {
            _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
        }
        UpdateTray();
    }

    // Started with the window: closing it ends PilotEars. Started headless (by
    // AeroACARS): the window was only a look inside; keep running in the background.
    private void OnWindowClosed()
    {
        if (_startedHeadless && !_quitting) UpdateTray();
        else Quit();
    }

    private static readonly TimeSpan UpdateRecheck = TimeSpan.FromHours(6);
    private System.Windows.Threading.DispatcherTimer? _updateTimer;

    /// <summary>
    /// Installs the downloaded update after Pilot Ears has exited and starts it
    /// again the same way (window or --headless). Used by the window's update
    /// button and by AeroACARS (showWindow with update:true).
    /// </summary>
    public void ApplyPendingUpdateAndQuit()
    {
        try
        {
            if (PendingUpdateManager is { } mgr && PendingUpdateInfo is { } info)
                mgr.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: false, restart: true,
                    restartArgs: StartedHeadless ? new[] { "--headless" } : Array.Empty<string>());
        }
        catch { /* Velopack applies it on the next manual launch */ }
        Quit();
    }

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        try { _window?.CloseForGood(); } catch { }
        Shutdown();
    }

    /// <summary>Tray icon: always in headless mode or while the window is hidden; else if the user wants it.</summary>
    public void UpdateTray()
    {
        bool windowVisible = _window is { IsVisible: true };
        bool want = !_quitting && (!windowVisible || Controller?.Config.MinimizeToTray == true);
        if (!want)
        {
            if (_tray is not null) _tray.Visible = false;
            return;
        }
        if (_tray is null)
        {
            _tray = new System.Windows.Forms.NotifyIcon { Icon = Ui.Logo.RenderIcon(32), Text = "PilotEars" };
            _tray.DoubleClick += (_, _) => ShowMainWindow();
        }
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Ui.Loc.T("trayShow")).Click += (_, _) => ShowMainWindow();
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(Ui.Loc.T("trayQuit")).Click += (_, _) => Quit();
        _tray.ContextMenuStrip?.Dispose();
        _tray.ContextMenuStrip = menu;
        _tray.Visible = true;
    }

    /// <returns>false if the running instance did not answer.</returns>
    private static bool AskRunningInstanceToShowWindow()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeServer.DefaultPipeName, PipeDirection.InOut);
            pipe.Connect(2000);
            var line = Encoding.UTF8.GetBytes("{\"id\":1,\"cmd\":\"showWindow\"}\n");
            pipe.Write(line);
            pipe.Flush();
            using var reader = new System.IO.StreamReader(pipe);
            // the answer means the request arrived (the window opens right after);
            // never hang invisibly waiting for it
            var answer = reader.ReadLineAsync();
            return answer.Wait(TimeSpan.FromSeconds(3)) && answer.Result is not null;
        }
        catch { return false; /* the other instance is starting or stuck */ }
    }

    // ═══════════════════════════ install path for AeroACARS ═══════════════════════════

    // HKCU\Software\PilotEars\InstallPath = full path of PilotEars.exe. Written by
    // installed (Velopack) copies on every start; dev builds only with --register,
    // so a test run never redirects AeroACARS to a build folder.
    private static void RegisterInstallPath(bool force)
    {
        try
        {
            bool installed;
            try { installed = new UpdateManager(new GithubSource(UpdateUrl, null, false)).IsInstalled; }
            catch { installed = false; }
            if (!installed && !force) return;
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKey);
            key.SetValue("InstallPath", Environment.ProcessPath ?? "");
            key.SetValue("ApiVersion", PilotEarsController.ApiVersion);
        }
        catch { }
    }

    private static void UnregisterInstallPath()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(RegistryKey, throwOnMissingSubKey: false); } catch { }
    }

    public static string AppVersion()
    {
        try
        {
            var mgr = new UpdateManager(new GithubSource(UpdateUrl, null, false));
            if (mgr.CurrentVersion is { } v) return v.ToString();
        }
        catch { }
        var info = typeof(App).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        return (info ?? typeof(App).Assembly.GetName().Version?.ToString(3) ?? "?").Split('+')[0];   // not installed (portable / built here)
    }

    // ═══════════════════════════ crash safety / updates ═══════════════════════════

    public static string CrashLogPath { get; } = System.IO.Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
        "PilotEars", "crash.log");

    // Whatever happens, never leave Discord quiet or a device muted.
    private void InstallCrashHandlers()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            LogCrash("UI", e.Exception);
            if (_isTheInstance) Audio.DiscordDucker.EmergencyRestoreAll();
            System.Windows.MessageBox.Show(
                Ui.Loc.F("crashMsg", CrashLogPath),
                "PilotEars", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        };
        System.AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            LogCrash("background", e.ExceptionObject as System.Exception);
            if (_isTheInstance) Audio.DiscordDucker.EmergencyRestoreAll();
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("task", e.Exception);
            e.SetObserved();   // a forgotten task must not take the app down
        };
        System.AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (_isTheInstance) Audio.DiscordDucker.EmergencyRestoreAll(); };
    }

    internal static void LogCrash(string where, System.Exception? ex)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CrashLogPath)!);
            var info = new System.IO.FileInfo(CrashLogPath);
            if (info.Exists && info.Length > 512 * 1024) info.Delete();   // keep it small
            System.IO.File.AppendAllText(CrashLogPath,
                $"[{System.DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where}: {ex}\n\n");
        }
        catch { }
    }

    private static async System.Threading.Tasks.Task TryCheckForUpdatesAsync()
    {
        try
        {
            var mgr = new UpdateManager(new GithubSource(UpdateUrl, accessToken: null, prerelease: false));
            if (!mgr.IsInstalled) return;  // running from dev / portable — skip
            var info = await mgr.CheckForUpdatesAsync();
            if (info is null) return;
            await mgr.DownloadUpdatesAsync(info);

            // Stash so MainWindow can apply on user click.
            PendingUpdateManager = mgr;
            PendingUpdateInfo = info;

            // Hop to UI thread before raising — MainWindow handler touches WPF controls.
            if (System.Windows.Application.Current?.Dispatcher is { } d)
                await d.InvokeAsync(() => UpdateReady?.Invoke());
        }
        catch
        {
            // Update check is best-effort — never block the app.
        }
    }
}
