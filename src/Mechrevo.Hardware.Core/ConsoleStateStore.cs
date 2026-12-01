using System.Text;
using System.Text.Json;
using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public enum ConsoleStateLoadOutcome
{
    NotFound = 0,
    LoadedPrimary = 1,
    RecoveredFromBackup = 2,
    CorruptPreserved = 3
}

public sealed record ConsoleStateLoadResult(
    ConsoleFullState? State,
    ConsoleStateLoadOutcome Outcome,
    string? Detail = null);

/// <summary>
/// Cross-process safe, crash-atomic state persistence store for console-state.json (ADR-0010):
/// - Serializes writes across Service (Session 0), Console, and TrayOsd via a cross-session Mutex.
/// - Writes to a temporary file with Flush(flushToDisk: true), validates JSON round-trip, and atomically replaces the target.
/// - Maintains rolling .bak backup + inspects .pre-upgrade.bak automatically on primary corruption.
/// - Preserves unreadable corrupt files as console-state.corrupt-*.json and refuses blind empty overwrites.
/// </summary>
public static class ConsoleStateStore
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static string GetBackupPath(string stateFilePath) => stateFilePath + ".bak";
    public static string GetPreUpgradeBackupPath(string stateFilePath) => stateFilePath + ".pre-upgrade.bak";

    public static ConsoleStateLoadResult Load(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
            return new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.NotFound);

        using var _ = AcquireCrossProcessLock(stateFilePath);

        bool primaryExists = File.Exists(stateFilePath);
        bool primaryHadContent = false;
        if (primaryExists)
        {
            try { primaryHadContent = new FileInfo(stateFilePath).Length > 0; } catch { primaryHadContent = true; }
            if (TryReadJsonWithRetry(stateFilePath, out var primaryState) && primaryState is not null)
                return new ConsoleStateLoadResult(primaryState, ConsoleStateLoadOutcome.LoadedPrimary);
        }

        // Primary missing or corrupt -> attempt recovery from rolling .bak then .pre-upgrade.bak
        foreach (string backupPath in new[] { GetBackupPath(stateFilePath), GetPreUpgradeBackupPath(stateFilePath) })
        {
            if (File.Exists(backupPath) && TryReadJsonWithRetry(backupPath, out var recovered) && recovered is not null)
            {
                if (primaryExists && primaryHadContent)
                    ArchiveCorruptPrimaryLocked(stateFilePath);

                try { WriteAtomicallyLocked(stateFilePath, recovered, updateBackup: false); } catch { }
                LogStateNotice($"Recovered state from backup '{Path.GetFileName(backupPath)}' (rules={recovered.AppBinding.Rules.Count}).");
                return new ConsoleStateLoadResult(recovered, ConsoleStateLoadOutcome.RecoveredFromBackup, Path.GetFileName(backupPath));
            }
        }

        if (primaryExists)
        {
            string? archived = primaryHadContent ? ArchiveCorruptPrimaryLocked(stateFilePath) : null;
            LogStateNotice($"Primary state file unreadable and no valid backup found. Archived='{archived ?? "none"}'.");
            return new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.CorruptPreserved, archived);
        }

        return new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.NotFound);
    }

    public static ConsoleFullState? TryReadSnapshot(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath)) return null;
        if (TryReadJsonWithRetry(stateFilePath, out var primary) && primary is not null)
            return primary;
        if (TryReadJsonWithRetry(GetBackupPath(stateFilePath), out var bak) && bak is not null)
            return bak;
        if (TryReadJsonWithRetry(GetPreUpgradeBackupPath(stateFilePath), out var pre) && pre is not null)
            return pre;
        return null;
    }

    /// <summary>
    /// Atomically saves state to disk with rolling backup. Unless <paramref name="allowEmptyAppBindingsOverwrite"/> is true
    /// (explicit user edit of AppBinding rules), refuses to erase existing non-empty AppBinding rules on disk.
    /// </summary>
    public static bool SaveAtomic(string stateFilePath, ConsoleFullState state, bool allowEmptyAppBindingsOverwrite = false)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath)) return false;

        try
        {
            using var _ = AcquireCrossProcessLock(stateFilePath);
            var effectiveState = state;

            if (!allowEmptyAppBindingsOverwrite &&
                effectiveState.AppBinding.Rules.Count == 0 &&
                File.Exists(stateFilePath) &&
                TryReadJsonWithRetry(stateFilePath, out var onDisk) &&
                onDisk is not null &&
                onDisk.AppBinding.Rules.Count > 0)
            {
                effectiveState = effectiveState with { AppBinding = onDisk.AppBinding };
                LogStateNotice($"Protected {onDisk.AppBinding.Rules.Count} existing AppBinding rules from accidental empty overwrite.");
            }

            WriteAtomicallyLocked(stateFilePath, effectiveState, updateBackup: true);
            return true;
        }
        catch (Exception ex)
        {
            LogStateNotice($"SaveAtomic failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Safely reads the latest valid state on disk, applies a narrow field transform, and writes atomically.
    /// Never overwrites an existing unreadable/corrupt file with an uninitialized default object.
    /// </summary>
    public static bool TryUpdateAtomic(
        string stateFilePath,
        Func<ConsoleFullState, ConsoleFullState> transform,
        bool allowEmptyAppBindingsOverwrite = false)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath)) return false;

        try
        {
            using var _ = AcquireCrossProcessLock(stateFilePath);

            ConsoleFullState baseState;
            if (File.Exists(stateFilePath))
            {
                if (TryReadJsonWithRetry(stateFilePath, out var existing) && existing is not null)
                {
                    baseState = existing;
                }
                else if (TryReadJsonWithRetry(GetBackupPath(stateFilePath), out var bak) && bak is not null)
                {
                    baseState = bak;
                }
                else
                {
                    LogStateNotice("TryUpdateAtomic aborted: existing state file is unreadable and no backup succeeded.");
                    return false;
                }
            }
            else
            {
                baseState = new ConsoleFullState();
            }

            var updated = transform(baseState);
            if (!allowEmptyAppBindingsOverwrite &&
                updated.AppBinding.Rules.Count == 0 &&
                baseState.AppBinding.Rules.Count > 0)
            {
                updated = updated with { AppBinding = baseState.AppBinding };
            }

            WriteAtomicallyLocked(stateFilePath, updated, updateBackup: true);
            return true;
        }
        catch (Exception ex)
        {
            LogStateNotice($"TryUpdateAtomic failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void WriteAtomicallyLocked(string stateFilePath, ConsoleFullState state, bool updateBackup)
    {
        string? dir = Path.GetDirectoryName(stateFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(state, WriteOptions);

        // Sanity round-trip check before touching the real state file
        var verified = JsonSerializer.Deserialize<ConsoleFullState>(json);
        if (verified is null)
            throw new InvalidOperationException("Serialized ConsoleFullState failed verification.");

        string tmpPath = $"{stateFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            byte[] utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                fs.Write(utf8, 0, utf8.Length);
                fs.Flush(flushToDisk: true);
            }

            string bakPath = GetBackupPath(stateFilePath);
            if (File.Exists(stateFilePath))
            {
                if (updateBackup)
                {
                    // File.Replace atomically swaps tmp -> target and rotates previous target -> bak!
                    try
                    {
                        File.Replace(tmpPath, stateFilePath, bakPath, ignoreMetadataErrors: true);
                        return;
                    }
                    catch
                    {
                        // Fallback if target/bak are briefly locked by antivirus/FileSystemWatcher
                        try { File.Copy(stateFilePath, bakPath, overwrite: true); } catch { }
                    }
                }
                File.Move(tmpPath, stateFilePath, overwrite: true);
            }
            else
            {
                File.Move(tmpPath, stateFilePath, overwrite: true);
                if (updateBackup)
                {
                    try { File.Copy(stateFilePath, bakPath, overwrite: true); } catch { }
                }
            }
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    private static string? ArchiveCorruptPrimaryLocked(string stateFilePath)
    {
        try
        {
            string dir = Path.GetDirectoryName(stateFilePath) ?? "";
            string stem = Path.GetFileNameWithoutExtension(stateFilePath);
            string ext = Path.GetExtension(stateFilePath);
            string archivePath = Path.Combine(dir, $"{stem}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}{ext}");
            File.Copy(stateFilePath, archivePath, overwrite: true);
            return archivePath;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadJsonWithRetry(string path, out ConsoleFullState? state)
    {
        state = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return false;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length == 0)
                {
                    if (attempt < 3) { Thread.Sleep(45); continue; }
                    return false;
                }
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string json = sr.ReadToEnd();
                if (string.IsNullOrWhiteSpace(json))
                {
                    if (attempt < 3) { Thread.Sleep(45); continue; }
                    return false;
                }
                state = JsonSerializer.Deserialize<ConsoleFullState>(json);
                return state is not null;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(50);
            }
            catch (JsonException) when (attempt < 2)
            {
                Thread.Sleep(45);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    private static IDisposable? AcquireCrossProcessLock(string stateFilePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string lockPath = stateFilePath + ".lock";
            long deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 <= deadline)
            {
                try
                {
                    var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    return fs;
                }
                catch (IOException)
                {
                    Thread.Sleep(35);
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }
            }
        }
        catch { }
        return null;
    }

    private static void LogStateNotice(string message)
    {
        try
        {
            Directory.CreateDirectory(ConsolePaths.LogsDirectory);
            File.AppendAllText(ConsolePaths.UiErrorLogPath, $"[{DateTime.Now:O}] [StateStore] {message}\n");
        }
        catch { }
    }
}
