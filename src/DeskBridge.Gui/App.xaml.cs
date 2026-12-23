using System.Windows;
using System.Windows.Interop;
using DeskBridge.Core.Localization;
using DeskBridge.Gui.Updates;
using DeskBridge.Platform.Windows;

namespace DeskBridge.Gui;

public partial class App : Application
{
    private SingleInstance? _instance;
    private FileHandover? _handover;

    private void OnStartup(object sender, StartupEventArgs e)
    {
        if (RunSecureMode(e.Args))
        {
            Shutdown();
            return;
        }
        // Explorer's menu (Send to, DeskBridge). Before anything that touches what the running copy has in use.
        if (Array.IndexOf(e.Args, Installation.SendArgument) is >= 0 and var send)
        {
            HandFilesOver(e.Args[(send + 1)..]);
            Shutdown();
            return;
        }
        Updater.CleanUpAfterUpdate(e.Args);
        DeskBridge.Platform.Windows.Priority.RaiseProcess(); // keyboard, mouse and video stay smooth on a busy PC
        DeskBridge.Platform.Windows.Input.CursorHider.Show(); // in case the app ended while the pointer was hidden
        DeskBridge.Platform.Windows.Audio.MutedDevices.RestoreLeftOver(); // and with this PC's output muted
        DeskBridge.Platform.Windows.Audio.DefaultMicrophone.Restore(null); // or VB-CABLE as its microphone

        // A crash leaves its story behind (crash.txt in the log folder), shown in the log at the next start, so it
        // can be read remotely; and the pointer is never left hidden.
        AppDomain.CurrentDomain.UnhandledException += (_, args) => RecordCrash(args.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, args) => RecordCrash(args.Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            FileLog.Write("[error] unobserved task exception: " + args.Exception);
            args.SetObserved();
        };
        var options = StartupOptions.Parse(e.Args);

        // Settings, Apps, Uninstall.
        if (e.Args.Contains("--uninstall"))
        {
            Installation.Uninstall();
            Shutdown();
            return;
        }
        // A published build started from a download: it runs from its install folder.
        if (options.SnapshotDir is null && Installation.MoveIntoPlace(e.Args))
        {
            Shutdown();
            return;
        }

        // Snapshots (development) may run next to a real instance; everything else is one per session.
        if (options.SnapshotDir is null)
        {
            _instance = SingleInstance.Acquire(() => Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowFromTray()));
            if (_instance is null)
            {
                Shutdown();
                return;
            }
            // "Run as administrator" is on but this copy was opened by hand (the Start menu) or restarted by an update
            // without those rights: the task opens it again as administrator. Not for other copies started minimized
            // (the task's own start at sign-in), so a task that cannot elevate never loops.
            if (!Elevation.IsElevated && (!options.Minimized || e.Args.Contains("--after-update"))
                && Elevation.TaskExists() && Elevation.HandOverToTask())
            {
                _instance.Dispose();
                _instance = null;
                Shutdown();
                return;
            }
        }

        var settings = UserSettings.Load(options.SettingsPath);
        L.SetLanguage(L.Resolve(options.Language ?? settings.Language, L.SystemLocales()));
        ThemeManager.Apply(options.Theme ?? settings.Theme);

        // The app lives in the notification area: closing the window does not end it, Quit does.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = new MainWindow(options, settings);
        MainWindow = window;
        window.Closed += (_, _) => Shutdown();
        SessionEnding += (_, _) => window.OnSessionEnding();
        if (options.SnapshotDir is null)
        {
            _handover = new FileHandover(FileHandover.SessionPipe,
                files => Dispatcher.BeginInvoke(() => window.SendFromExplorer(files)), FileLog.Write);
        }
        if (options.SnapshotDir is null)
            _ = Task.Run(Installation.Register); // the Start menu shortcut and the Apps entry, with this version

        if (options.Minimized && options.SnapshotDir is null)
            new WindowInteropHelper(window).EnsureHandle(); // started with Windows: agent and clipboard run, window stays hidden
        else
            window.Show();
    }

    /// <summary>Passes the files chosen in Explorer on to the running DeskBridge, which sends them.</summary>
    private static void HandFilesOver(string[] paths)
    {
        if (paths.Length == 0)
            return;
        var settings = UserSettings.Load(UserSettings.DefaultPath);
        L.SetLanguage(L.Resolve(settings.Language, L.SystemLocales()));
        string? problem = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (!Task.Run(() => FileHandover.SendAsync(FileHandover.SessionPipe, paths, TimeSpan.FromSeconds(3), timeout.Token)).GetAwaiter().GetResult())
                problem = L.T("DeskBridge is not running. Open it and send the files again.");
        }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException)
        {
            problem = L.T("DeskBridge could not take the files. Try again.");
        }
        if (problem is not null)
            MessageBox.Show(problem, "DeskBridge", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// The Windows service and its helper (both SYSTEM, see Secure.SecureService), and installing or removing the
    /// service from an elevated copy started for it. True when this process was one of those.
    /// </summary>
    private static bool RunSecureMode(string[] args)
    {
        if (args.Contains("--service"))
        {
            UseSecureLog();
            System.ServiceProcess.ServiceBase.Run(new Secure.HelperService());
            return true;
        }
        if (args.Contains("--secure-helper"))
        {
            UseSecureLog();
            Secure.SecureHelper.Run();
            return true;
        }
        // Started elevated by a copy without administrator rights, to bring the virtual display driver's device back.
        if (args.Contains(Platform.Windows.VirtualDisplays.MttVirtualDisplays.ReviveArgument))
        {
            Platform.Windows.VirtualDisplays.MttVirtualDisplays.ReviveDevice(FileLog.Write);
            return true;
        }
        if (args.Contains(Platform.Windows.VirtualDisplays.MttVirtualDisplays.RestartArgument))
        {
            Platform.Windows.VirtualDisplays.MttVirtualDisplays.RestartDevices(FileLog.Write);
            return true;
        }
        if (args.Contains("--install-service"))
        {
            Secure.SecureService.Install(Environment.ProcessPath!, FileLog.Write);
            return true;
        }
        if (args.Contains("--uninstall-service"))
        {
            Secure.SecureService.Uninstall(FileLog.Write);
            return true;
        }
        return false;
    }

    private static void UseSecureLog()
    {
        FileLog.Directory = FileLog.SecureDirectory;
        FileLog.Prefix = "secure";
    }

    private static void RecordCrash(Exception? ex)
    {
        try
        {
            DeskBridge.Platform.Windows.Input.CursorHider.Show();
            var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} DeskBridge {AppInfo.Version} ended with an error:\n{ex}";
            System.IO.Directory.CreateDirectory(FileLog.Directory);
            System.IO.File.WriteAllText(System.IO.Path.Combine(FileLog.Directory, "crash.txt"), text);
            FileLog.Write(text);
        }
        catch
        {
            // nothing more can be done while crashing
        }
    }

    /// <summary>The story of the last crash, if any (shown once in the log, then removed).</summary>
    public static string? TakeLastCrash()
    {
        var path = System.IO.Path.Combine(FileLog.Directory, "crash.txt");
        try
        {
            if (!System.IO.File.Exists(path))
                return null;
            var text = System.IO.File.ReadAllText(path);
            System.IO.File.Delete(path);
            return text;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _handover?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
