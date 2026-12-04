using System.Diagnostics;
using System.Text;

namespace Mechrevo.Hardware.Core;

/// <summary>
/// Cross-session, privacy-sanitized, size-rolling structured runtime log stored at
/// %ProgramData%\MechrevoConsole\logs\runtime.log (with single .1 backup).
/// Records key hardware, MUX, OEM handoff, performance, fan curve, and guardrail events
/// without spamming high-frequency telemetry ticks.
/// </summary>
public static class RuntimeDiagnosticLog
{
    public const long DefaultMaxBytes = 2 * 1024 * 1024;

    private static readonly object ProcessGate = new();
    private static readonly string DefaultSourceTag = ResolveDefaultSourceTag();

    public static void Write(string category, string message, string? source = null) =>
        WriteToPath(ConsolePaths.RuntimeLogPath, category, message, source, DefaultMaxBytes);

    public static void WriteToPath(
        string logPath,
        string category,
        string message,
        string? source = null,
        long maxBytes = DefaultMaxBytes)
    {
        if (string.IsNullOrWhiteSpace(logPath) || string.IsNullOrWhiteSpace(message)) return;

        string safeCategory = string.IsNullOrWhiteSpace(category) ? "GENERAL" : category.Trim().ToUpperInvariant();
        string safeSource = string.IsNullOrWhiteSpace(source) ? DefaultSourceTag : source.Trim();
        string sanitized = SanitizeMessage(message);
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{safeSource}] [{safeCategory}] {sanitized}\n";

        lock (ProcessGate)
        {
            try
            {
                string? dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                using var fileLock = TryAcquireFileLock(logPath + ".lock");
                RotateIfOversized(logPath, maxBytes);
                File.AppendAllText(logPath, line, Encoding.UTF8);
            }
            catch
            {
                // Logging is strictly best-effort and must never disrupt hardware or UI flows.
            }
        }
    }

    public static string SanitizeMessage(string message)
    {
        string sanitized = OemEnvironmentDiscovery.SanitizeUserPaths(message);
        return sanitized
            .Replace("\r\n", " | ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
    }

    private static void RotateIfOversized(string logPath, long maxBytes)
    {
        if (maxBytes <= 0 || !File.Exists(logPath)) return;
        var info = new FileInfo(logPath);
        if (info.Length < maxBytes) return;

        string backupPath = logPath + ".1";
        File.Move(logPath, backupPath, overwrite: true);
    }

    private static FileStream? TryAcquireFileLock(string lockPath)
    {
        long deadline = Environment.TickCount64 + 160;
        while (Environment.TickCount64 <= deadline)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Thread.Sleep(15);
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    private static string ResolveDefaultSourceTag()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            string shortName = proc.ProcessName switch
            {
                "Mechrevo.Service" => "Service",
                "Mechrevo.Console" => "Console",
                "Mechrevo.TrayOsd" => "TrayOsd",
                _ => proc.ProcessName
            };
            return $"S{proc.SessionId}/{shortName}";
        }
        catch
        {
            return "App";
        }
    }
}
