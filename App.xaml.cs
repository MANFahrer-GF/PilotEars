using System.Configuration;
using System.Data;
using Velopack;
using Velopack.Sources;

namespace PilotEars;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    // GitHub release channel that Velopack uses for update checks.
    private const string UpdateUrl = "https://github.com/MANFahrer-GF/PilotEars";

    // Set once a background download finishes and is ready to apply on restart.
    // MainWindow watches this and shows the visible "Update ready" pill.
    public static UpdateManager? PendingUpdateManager;
    public static UpdateInfo? PendingUpdateInfo;
    public static event System.Action? UpdateReady;

    public App()
    {
        // VelopackApp.Build().Run() handles install/uninstall/update events
        // (when this exe is launched by the installer with special command-line
        // flags). For normal launches this is a no-op.
        VelopackApp.Build().Run();

        // If the previous run died while Discord was ducked, put its volume back.
        Audio.DuckRestoreJournal.RestoreLeftovers();
        InstallCrashHandlers();

        // Fire-and-forget update check on startup. Downloads in the background
        // and notifies MainWindow via UpdateReady so user sees a visible pill.
        _ = TryCheckForUpdatesAsync();
    }

    public static string CrashLogPath { get; } = System.IO.Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
        "PilotEars", "crash.log");

    // Whatever happens, never leave Discord quiet or a device muted.
    private void InstallCrashHandlers()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            LogCrash("UI", e.Exception);
            Audio.DiscordDucker.EmergencyRestoreAll();
            System.Windows.MessageBox.Show(
                "PilotEars hit an unexpected error and has to close.\n" +
                "Discord's volume has been restored.\n\nDetails: " + CrashLogPath,
                "PilotEars", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        };
        System.AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            LogCrash("background", e.ExceptionObject as System.Exception);
            Audio.DiscordDucker.EmergencyRestoreAll();
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("task", e.Exception);
            e.SetObserved();   // a forgotten task must not take the app down
        };
        System.AppDomain.CurrentDomain.ProcessExit += (_, _) => Audio.DiscordDucker.EmergencyRestoreAll();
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
            if (Current?.Dispatcher is { } d)
                await d.InvokeAsync(() => UpdateReady?.Invoke());
        }
        catch
        {
            // Update check is best-effort — never block the app.
        }
    }
}
