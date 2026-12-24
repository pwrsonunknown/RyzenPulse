using System.Runtime.InteropServices;
using Microsoft.Win32;
using RyzenPulse.Backend;

namespace RyzenPulse;

internal static class Program
{
    private delegate bool ConsoleCtrlHandler(int ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handler, bool add);

    private static readonly ConsoleCtrlHandler CtrlHandlerRef = OnConsoleCtrl;
    private static readonly object CleanupLock = new();
    private static readonly List<Action> CleanupHandlers = new();

    private static Mutex? _singleInstanceMutex;
    private static int _cleanupExecuted;

    public static void RegisterCleanup(Action callback)
    {
        lock (CleanupLock)
        {
            CleanupHandlers.Add(callback);
        }
    }

    public static void RunCleanupOnce()
    {
        if (Interlocked.Exchange(ref _cleanupExecuted, 1) != 0)
            return;

        List<Action> handlers;
        lock (CleanupLock)
        {
            handlers = CleanupHandlers.ToList();
        }

        foreach (var handler in handlers)
        {
            try { handler(); } catch { }
        }

        try { SafePowerCli.EmergencyCleanupAll(); } catch { }
    }

    private static bool OnConsoleCtrl(int ctrlType)
    {
        // Handles CTRL_C_EVENT (0), CTRL_BREAK_EVENT (1), CTRL_CLOSE_EVENT (2),
        // CTRL_LOGOFF_EVENT (5), CTRL_SHUTDOWN_EVENT (6)
        RunCleanupOnce();
        return false; // Allow OS signal termination to proceed after restoration
    }

    private static void InstallLifecycleGuards()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        AppDomain.CurrentDomain.ProcessExit += (_, _) => RunCleanupOnce();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => RunCleanupOnce();
        Application.ApplicationExit += (_, _) => RunCleanupOnce();
        Application.ThreadException += (_, exArgs) =>
        {
            RunCleanupOnce();
            try
            {
                MessageBox.Show(
                    $"RyzenPulse encountered an unexpected error and restored safe power defaults:\n\n{exArgs.Exception.Message}",
                    "RyzenPulse Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch { }
            Environment.Exit(1);
        };

        TaskScheduler.UnobservedTaskException += (_, exArgs) => exArgs.SetObserved();

        try { SystemEvents.SessionEnding += (_, _) => RunCleanupOnce(); } catch { }
        try
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                RunCleanupOnce();
                Application.Exit();
            };
        }
        catch { }

        try { SetConsoleCtrlHandler(CtrlHandlerRef, true); } catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        _singleInstanceMutex = new Mutex(true, @"Global\RyzenPulse_SingleInstance", out bool isNew);
        if (!isNew)
        {
            try
            {
                using var showEvt = EventWaitHandle.OpenExisting(@"Global\RyzenPulse_ShowEvent");
                showEvt.Set();
            }
            catch
            {
                MessageBox.Show("RyzenPulse is already running in the system tray.", "RyzenPulse", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            return;
        }

        InstallLifecycleGuards();

        try
        {
            ApplicationConfiguration.Initialize();
            bool startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            using var mainForm = new MainForm(startMinimized);
            Application.Run(mainForm);
        }
        finally
        {
            RunCleanupOnce();
            try { SetConsoleCtrlHandler(CtrlHandlerRef, false); } catch { }
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex?.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }
    }
}
