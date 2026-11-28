using Mechrevo.Contracts;

namespace Mechrevo.Console.Views;

public interface IConsoleModuleView
{
    void RefreshFromState(ConsoleFullState state);
    void RefreshTelemetry(TelemetrySnapshot telemetry);
    void OnThemeChanged(bool isLightTheme);
}
