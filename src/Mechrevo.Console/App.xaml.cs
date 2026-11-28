using Mechrevo.Hardware.Core;
using Microsoft.UI.Xaml;

namespace Mechrevo.Console;

public partial class App : Application
{
    private Window? _window;

    public static MainWindow? CurrentMainWindow { get; private set; }

    public App()
    {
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

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var main = new MainWindow();
        CurrentMainWindow = main;
        _window = main;
        _window.Activate();
    }
}
