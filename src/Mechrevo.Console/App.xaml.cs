using System.Diagnostics;
using System.Runtime.InteropServices;
using Mechrevo.Console.Services;
using Mechrevo.Hardware.Core;
using Microsoft.UI.Xaml;

namespace Mechrevo.Console;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private Window? _window;

    public static MainWindow? CurrentMainWindow { get; private set; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public App()
    {
        SandboxRuntime.InitializeFromProcess();

        // Enforce single Console instance per user session (ADR-0010), isolated per sandbox mode:
        // if already running, wake & bring existing window to foreground instead of spawning a second conflicting UI.
        var mutex = new Mutex(initiallyOwned: true, SandboxRuntime.SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            TryActivateExistingConsoleInstance();
            Environment.Exit(0);
            return;
        }
        _singleInstanceMutex = mutex;

        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            try
            {
                Directory.CreateDirectory(ConsolePaths.LogsDirectory);
                File.AppendAllText(ConsolePaths.UiErrorLogPath,
                    $"[{DateTime.Now:O}] {e.Exception}\n");
            }
            catch { }
        };
    }

    private static void TryActivateExistingConsoleInstance()
    {
        try
        {
            var cliArgs = Environment.GetCommandLineArgs();
            int pageCode = cliArgs.Any(a => string.Equals(a, "--page=bluetooth", StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
            uint msg = RegisterWindowMessageW(SandboxRuntime.NavigateWindowMessageName);
            int selfPid = Environment.ProcessId;
            string? selfPath = Environment.ProcessPath;

            var existing = Process.GetProcessesByName("Mechrevo.Console");
            try
            {
                foreach (var p in existing)
                {
                    if (p.Id == selfPid) continue;
                    if (SandboxRuntime.IsSandbox && !string.IsNullOrEmpty(selfPath))
                    {
                        string? otherPath = null;
                        try { otherPath = p.MainModule?.FileName; } catch { }
                        if (!string.Equals(otherPath, selfPath, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        PostMessageW(p.MainWindowHandle, msg, new IntPtr(pageCode), IntPtr.Zero);
                        return;
                    }
                }
            }
            finally
            {
                foreach (var p in existing) p.Dispose();
            }
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var main = new MainWindow();
        CurrentMainWindow = main;
        _window = main;
        _window.Activate();
    }
}
