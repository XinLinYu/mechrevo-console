namespace Mechrevo.Hardware.Core;

/// <summary>
/// Centralizes portable cross-session runtime paths for Mechrevo.Service (Session 0 LocalSystem),
/// Mechrevo.Console / Mechrevo.TrayOsd (Session 1 interactive user), and elevated takeover scripts.
/// Defaults to %ProgramData%\MechrevoConsole so Session 0 and Session 1 share state consistently,
/// and supports overriding via the MECHREVO_CONSOLE_DATA_DIR environment variable.
/// </summary>
public static class ConsolePaths
{
    public const string DataDirEnvVar = "MECHREVO_CONSOLE_DATA_DIR";

    public static string GetDataRoot()
    {
        string? envDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrWhiteSpace(envDir))
            return Path.GetFullPath(envDir.Trim());

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
            return Path.Combine(programData, "MechrevoConsole");

        return Path.Combine(AppContext.BaseDirectory, "data");
    }

    public static string ConfigDirectory => Path.Combine(GetDataRoot(), "config");
    public static string LogsDirectory => Path.Combine(GetDataRoot(), "logs");
    public static string UpdatesDirectory => Path.Combine(GetDataRoot(), "updates");
    public static string StateFilePath => Path.Combine(ConfigDirectory, "console-state.json");
    public static string OemTakeoverSnapshotPath => Path.Combine(GetDataRoot(), "oem-takeover-snapshot.json");
    public static string OemStartupBackupDirectory => Path.Combine(GetDataRoot(), "oem-startup-backup");
    public static string TakeoverLogPath => Path.Combine(LogsDirectory, "takeover.log");
    public static string RuntimeLogPath => Path.Combine(LogsDirectory, "runtime.log");
    public static string HandoffStatusPath => Path.Combine(LogsDirectory, "handoff-last.json");
    public static string UiErrorLogPath => Path.Combine(LogsDirectory, "ui-errors.log");
    public static string UpdateLogPath => Path.Combine(LogsDirectory, "update.log");

    /// <summary>
    /// Returns a writable updates cache directory. Prefers %ProgramData%\MechrevoConsole\updates
    /// (consistent with ADR-0004) and gracefully falls back to %LocalAppData%\MechrevoConsole\updates
    /// if a standard user lacks write permission under %ProgramData%.
    /// </summary>
    public static string GetWritableUpdatesDirectory()
    {
        string primary = UpdatesDirectory;
        if (TryEnsureWritableDirectory(primary))
            return primary;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string fallback = Path.Combine(localAppData, "MechrevoConsole", "updates");
            if (TryEnsureWritableDirectory(fallback))
                return fallback;
        }

        string tempFallback = Path.Combine(Path.GetTempPath(), "MechrevoConsole", "updates");
        TryEnsureWritableDirectory(tempFallback);
        return tempFallback;
    }

    private static bool TryEnsureWritableDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".write-probe-{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string GetLegacyStartupBalancedScriptPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            return "";
        return Path.Combine(localAppData, "MechrevoStartupStatus", "Start-MechrevoBalanced.ps1");
    }

    public static string? FindWorkspaceRoot(string? startDirectory = null)
    {
        try
        {
            var dir = new DirectoryInfo(startDirectory ?? AppContext.BaseDirectory);
            for (int depth = 0; depth < 8 && dir is not null; depth++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "MechrevoConsole.sln")) ||
                    File.Exists(Path.Combine(dir.FullName, "tools", "Install-Takeover.ps1")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
        }
        catch { }
        return null;
    }

    public static string ResolveToolScript(string scriptFileName)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "tools", scriptFileName),
            Path.Combine(AppContext.BaseDirectory, "..", "tools", scriptFileName),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "tools", scriptFileName)
        };

        string? root = FindWorkspaceRoot();
        if (!string.IsNullOrEmpty(root))
            candidates.Add(Path.Combine(root, "tools", scriptFileName));

        foreach (var c in candidates)
        {
            try
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return "";
    }

    public static string ResolveSiblingExecutable(string bundleSubFolder, string exeFileName, string srcProjectName)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, exeFileName),
            Path.Combine(AppContext.BaseDirectory, "..", bundleSubFolder, exeFileName)
        };

        string? root = FindWorkspaceRoot();
        if (!string.IsNullOrEmpty(root))
        {
            candidates.Add(Path.Combine(root, "app", bundleSubFolder, exeFileName));
            candidates.Add(Path.Combine(root, "dist", bundleSubFolder, exeFileName));
            candidates.Add(Path.Combine(root, "src", srcProjectName, "bin", "x64", "Release", "net8.0-windows10.0.26100.0", "win-x64", "publish", exeFileName));
            candidates.Add(Path.Combine(root, "src", srcProjectName, "bin", "x64", "Release", "net8.0-windows10.0.26100.0", "win-x64", exeFileName));
            candidates.Add(Path.Combine(root, "src", srcProjectName, "bin", "x64", "Debug", "net8.0-windows10.0.26100.0", "win-x64", exeFileName));
        }

        foreach (var c in candidates)
        {
            try
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return "";
    }

    public static string? ResolveAssetFile(string fileName)
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", fileName),
            Path.Combine(AppContext.BaseDirectory, "..", "Console", "Assets", fileName),
            Path.Combine(AppContext.BaseDirectory, "..", "TrayOsd", "Assets", fileName)
        };

        string? root = FindWorkspaceRoot();
        if (!string.IsNullOrEmpty(root))
        {
            candidates.Add(Path.Combine(root, "app", "Console", "Assets", fileName));
            candidates.Add(Path.Combine(root, "app", "TrayOsd", "Assets", fileName));
            candidates.Add(Path.Combine(root, "src", "Mechrevo.Console", "Assets", fileName));
            candidates.Add(Path.Combine(root, "src", "Mechrevo.TrayOsd", "Assets", fileName));
        }

        foreach (var c in candidates)
        {
            try
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }
}
