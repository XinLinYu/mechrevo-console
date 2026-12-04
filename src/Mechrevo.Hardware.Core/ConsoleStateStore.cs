using System.Text;
using System.Text.Json;
using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public enum ConsoleStateLoadOutcome
{
    NotFound = 0,
    LoadedPrimary = 1,
    RecoveredFromBackup = 2,
    CorruptPreserved = 3,
    LockUnavailable = 4
}

public enum CrossProcessLockStatus
{
    Acquired = 0,
    Busy = 1,
    AccessDenied = 2,
    Failed = 3
}

public sealed class CrossProcessLockHandle : IDisposable
{
    private FileStream? _stream;

    internal CrossProcessLockHandle(string stateFilePath, FileStream stream)
    {
        StateFilePath = stateFilePath;
        _stream = stream;
    }

    public string StateFilePath { get; }
    public bool IsHeld => _stream is not null;

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        stream?.Dispose();
    }
}

public readonly record struct CrossProcessLockResult(
    CrossProcessLockStatus Status,
    CrossProcessLockHandle? Handle,
    string ErrorDetail) : IDisposable
{
    public bool Acquired => Status == CrossProcessLockStatus.Acquired && Handle is { IsHeld: true };
    public void Dispose() => Handle?.Dispose();
}

public enum ExperimentalConsentReadStatus
{
    Valid = 0,
    NotFound = 1,
    Corrupt = 2,
    LockedOrUnreadable = 3,
    LockUnavailable = 4
}

public sealed record ExperimentalConsentRecord
{
    public int SchemaVersion { get; init; } = 1;
    public bool Enabled { get; init; }
    public string HardwareFingerprint { get; init; } = "";
    public long Revision { get; init; }
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;
}

public readonly record struct ExperimentalConsentReadResult(
    ExperimentalConsentReadStatus Status,
    ExperimentalConsentRecord? Record,
    string ErrorDetail = "");

public sealed record ConsoleStateLoadResult(
    ConsoleFullState? State,
    ConsoleStateLoadOutcome Outcome,
    string? Detail = null);

/// <summary>
/// Cross-process safe, crash-atomic state persistence store for console-state.json (ADR-0010):
/// - Serializes writes, backup recovery, and experimental consent transitions via an exclusive lock file.
/// - Refuses to merge, recover, or overwrite whenever the cross-process lock is not acquired (D04).
/// - Stores authoritative experimental hardware consent separately from rollbackable ordinary backups (D02).
/// - Writes to a temporary file with Flush(flushToDisk: true), validates JSON round-trip, and atomically replaces the target.
/// - Preserves unreadable corrupt files as console-state.corrupt-*.json and refuses blind empty overwrites.
/// </summary>
public static class ConsoleStateStore
{
    private const int DefaultLockTimeoutMs = 3000;
    private const int ErrorSharingViolation = unchecked((int)0x80070020);
    private const int ErrorLockViolation = unchecked((int)0x80070021);
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public static string GetBackupPath(string stateFilePath) => stateFilePath + ".bak";
    public static string GetPreUpgradeBackupPath(string stateFilePath) => stateFilePath + ".pre-upgrade.bak";
    public static string GetLockPath(string stateFilePath) => stateFilePath + ".lock";
    public static string GetExperimentalConsentPath(string stateFilePath) => stateFilePath + ".consent.json";

    private static ConsoleFullState StripExperimentalConsentForBackupRecovery(
        ConsoleFullState state,
        long minimumConsentRevision = 0)
    {
        long nextRevision = Math.Max(state.Preferences.ExperimentalConsentRevision + 1, minimumConsentRevision);
        if (string.IsNullOrWhiteSpace(state.Preferences.ExperimentalCompatibilityFingerprint) &&
            state.Preferences.ExperimentalConsentRevision >= minimumConsentRevision)
        {
            return state;
        }

        return state with
        {
            Preferences = state.Preferences with
            {
                ExperimentalCompatibilityFingerprint = "",
                ExperimentalConsentRevision = nextRevision
            }
        };
    }

    public static CrossProcessLockResult TryAcquireCrossProcessLock(string stateFilePath, int timeoutMs = DefaultLockTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
            return new CrossProcessLockResult(CrossProcessLockStatus.Failed, null, "状态文件路径为空。");

        string lockPath = GetLockPath(stateFilePath);
        try
        {
            string? dir = Path.GetDirectoryName(stateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new CrossProcessLockResult(
                CrossProcessLockStatus.AccessDenied,
                null,
                $"无权访问配置目录（{stateFilePath}）：{ex.Message}。请以管理员身份运行或检查目录权限。");
        }
        catch (Exception ex)
        {
            return new CrossProcessLockResult(
                CrossProcessLockStatus.Failed,
                null,
                $"无法准备配置互斥锁目录：{ex.Message}");
        }

        long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (true)
        {
            try
            {
                var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new CrossProcessLockResult(
                    CrossProcessLockStatus.Acquired,
                    new CrossProcessLockHandle(stateFilePath, fs),
                    "");
            }
            catch (UnauthorizedAccessException ex)
            {
                return new CrossProcessLockResult(
                    CrossProcessLockStatus.AccessDenied,
                    null,
                    $"无权获取配置互斥锁（{lockPath}）：{ex.Message}。请以管理员身份运行或检查目录权限。");
            }
            catch (IOException ex) when (IsTransientLockContention(ex))
            {
                if (Environment.TickCount64 >= deadline)
                {
                    return new CrossProcessLockResult(
                        CrossProcessLockStatus.Busy,
                        null,
                        "配置正被其他进程占用（获取互斥锁超时），请稍后重试。");
                }
                Thread.Sleep(25);
            }
            catch (IOException ex)
            {
                return new CrossProcessLockResult(
                    CrossProcessLockStatus.Failed,
                    null,
                    $"无法创建或打开配置互斥锁（{lockPath}）：{ex.Message}");
            }
        }
    }

    private static bool IsTransientLockContention(IOException ex) =>
        ex.HResult == ErrorSharingViolation || ex.HResult == ErrorLockViolation;

    public static ConsoleStateLoadResult Load(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
            return new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.NotFound);

        using var lockRes = TryAcquireCrossProcessLock(stateFilePath);
        if (!lockRes.Acquired)
        {
            LogStateNotice($"Load aborted: cross-process lock unavailable ({lockRes.Status}): {lockRes.ErrorDetail}");
            return new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.LockUnavailable, lockRes.ErrorDetail);
        }

        return LoadWithLock(lockRes.Handle!);
    }

    internal static (ConsoleStateLoadResult StateLoad, ExperimentalConsentReadResult ConsentRead) LoadWithExperimentalConsent(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
        {
            return (
                new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.NotFound),
                new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.NotFound, null));
        }

        using var lockRes = TryAcquireCrossProcessLock(stateFilePath);
        if (!lockRes.Acquired)
        {
            LogStateNotice($"LoadWithExperimentalConsent aborted: cross-process lock unavailable ({lockRes.Status}): {lockRes.ErrorDetail}");
            return (
                new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.LockUnavailable, lockRes.ErrorDetail),
                new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.LockUnavailable, null, lockRes.ErrorDetail));
        }

        var stateLoad = LoadWithLock(lockRes.Handle!);
        var consentRead = TryReadExperimentalConsentWithLock(lockRes.Handle!);
        return (stateLoad, consentRead);
    }

    internal static ConsoleStateLoadResult LoadWithLock(CrossProcessLockHandle lockHandle)
    {
        string stateFilePath = lockHandle.StateFilePath;
        bool primaryExists = File.Exists(stateFilePath);
        bool primaryHadContent = false;
        bool primaryLocked = false;
        if (primaryExists)
        {
            try { primaryHadContent = new FileInfo(stateFilePath).Length > 0; } catch { primaryHadContent = true; }
            if (TryReadJsonWithRetry(stateFilePath, out var primaryState, out primaryLocked) && primaryState is not null)
                return new ConsoleStateLoadResult(primaryState, ConsoleStateLoadOutcome.LoadedPrimary);
            if (primaryLocked)
            {
                LogStateNotice("Load aborted: primary state file is read-locked by another handle.");
                return new ConsoleStateLoadResult(null, ConsoleStateLoadOutcome.LockUnavailable, "主配置文件正被其他进程独占锁定。");
            }
        }

        var authConsent = TryReadExperimentalConsentWithLock(lockHandle);
        long minConsentRev = authConsent.Status == ExperimentalConsentReadStatus.Valid && authConsent.Record is not null
            ? authConsent.Record.Revision
            : 0;

        // Primary missing or corrupt -> attempt recovery from rolling .bak then .pre-upgrade.bak.
        // Safety guardrail (D02): backup recovery restores ordinary user settings ONLY and NEVER re-grants
        // experimental hardware write authorization from a potentially stale backup file.
        foreach (string backupPath in new[] { GetBackupPath(stateFilePath), GetPreUpgradeBackupPath(stateFilePath) })
        {
            if (File.Exists(backupPath) && TryReadJsonWithRetry(backupPath, out var recovered) && recovered is not null)
            {
                if (primaryExists && primaryHadContent)
                    ArchiveCorruptPrimaryLocked(stateFilePath);

                bool strippedConsent = !string.IsNullOrWhiteSpace(recovered.Preferences.ExperimentalCompatibilityFingerprint);
                recovered = StripExperimentalConsentForBackupRecovery(recovered, minConsentRev);

                try
                {
                    WriteAtomicallyLocked(
                        stateFilePath,
                        recovered,
                        updateBackup: strippedConsent,
                        syncBackupWithLatest: strippedConsent);
                }
                catch { }
                LogStateNotice($"Recovered state from backup '{Path.GetFileName(backupPath)}' (rules={recovered.AppBinding.Rules.Count}, consentStripped={strippedConsent}).");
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

    public static ConsoleFullState? TryReadPrimarySnapshotLocked(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath)) return null;
        using var lockRes = TryAcquireCrossProcessLock(stateFilePath);
        if (!lockRes.Acquired) return null;
        return TryReadPrimarySnapshotWithLock(lockRes.Handle!, out _);
    }

    internal static ConsoleFullState? TryReadPrimarySnapshotWithLock(
        CrossProcessLockHandle lockHandle,
        out bool lockedByOtherHandle)
    {
        lockedByOtherHandle = false;
        if (TryReadJsonWithRetry(lockHandle.StateFilePath, out var primary, out lockedByOtherHandle) && primary is not null)
        {
            return primary;
        }
        return null;
    }

    public static ExperimentalConsentReadResult TryReadExperimentalConsentLocked(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
            return new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.NotFound, null);

        using var lockRes = TryAcquireCrossProcessLock(stateFilePath);
        if (!lockRes.Acquired)
        {
            return new ExperimentalConsentReadResult(
                ExperimentalConsentReadStatus.LockUnavailable,
                null,
                lockRes.ErrorDetail);
        }

        return TryReadExperimentalConsentWithLock(lockRes.Handle!);
    }

    public static string TryReadAuthoritativeExperimentalFingerprint(string stateFilePath)
    {
        var consent = TryReadExperimentalConsentLocked(stateFilePath);
        if (consent.Status == ExperimentalConsentReadStatus.Valid &&
            consent.Record is { Enabled: true } rec &&
            !string.IsNullOrWhiteSpace(rec.HardwareFingerprint))
        {
            return rec.HardwareFingerprint;
        }
        return "";
    }

    internal static ExperimentalConsentReadResult TryReadExperimentalConsentWithLock(CrossProcessLockHandle lockHandle)
    {
        string consentPath = GetExperimentalConsentPath(lockHandle.StateFilePath);
        if (!File.Exists(consentPath))
            return new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.NotFound, null);

        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                using var fs = new FileStream(consentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length == 0)
                {
                    if (attempt < 3) { Thread.Sleep(40); continue; }
                    return new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.Corrupt, null, "权威试验性授权记录为空。");
                }
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string json = sr.ReadToEnd();
                if (string.IsNullOrWhiteSpace(json))
                {
                    if (attempt < 3) { Thread.Sleep(40); continue; }
                    return new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.Corrupt, null, "权威试验性授权记录为空。");
                }
                var record = JsonSerializer.Deserialize<ExperimentalConsentRecord>(json);
                if (record is null || record.Revision < 0 || (record.Enabled && string.IsNullOrWhiteSpace(record.HardwareFingerprint)))
                {
                    return new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.Corrupt, null, "权威试验性授权记录结构无效。");
                }
                return new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.Valid, record);
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(45);
            }
            catch (IOException ex)
            {
                return new ExperimentalConsentReadResult(
                    ExperimentalConsentReadStatus.LockedOrUnreadable,
                    null,
                    $"权威试验性授权记录不可读：{ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                return new ExperimentalConsentReadResult(
                    ExperimentalConsentReadStatus.LockedOrUnreadable,
                    null,
                    $"无权读取权威试验性授权记录：{ex.Message}");
            }
            catch (JsonException) when (attempt < 2)
            {
                Thread.Sleep(40);
            }
            catch (Exception ex)
            {
                return new ExperimentalConsentReadResult(
                    ExperimentalConsentReadStatus.Corrupt,
                    null,
                    $"权威试验性授权记录解析失败：{ex.Message}");
            }
        }

        return new ExperimentalConsentReadResult(ExperimentalConsentReadStatus.Corrupt, null, "权威试验性授权记录无效。");
    }

    internal static bool TryWriteExperimentalConsentWithLock(
        CrossProcessLockHandle lockHandle,
        ExperimentalConsentRecord record,
        out string errorDetail)
    {
        errorDetail = "";
        string consentPath = GetExperimentalConsentPath(lockHandle.StateFilePath);
        string tmpPath = $"{consentPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(consentPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(record, WriteOptions);
            var verified = JsonSerializer.Deserialize<ExperimentalConsentRecord>(json);
            if (verified is null)
                throw new InvalidOperationException("Serialized ExperimentalConsentRecord failed verification.");

            byte[] utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(utf8, 0, utf8.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, consentPath, overwrite: true);
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            errorDetail = $"无权写入试验性兼容授权记录（{consentPath}）：{ex.Message}。请以管理员身份运行或检查目录权限。";
            LogStateNotice($"WriteExperimentalConsent unauthorized: {ex.Message}");
            return false;
        }
        catch (IOException ex)
        {
            errorDetail = $"写入试验性兼容授权记录失败（文件可能正被占用）：{ex.Message}";
            LogStateNotice($"WriteExperimentalConsent IO failure: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            errorDetail = $"写入试验性兼容授权记录失败（{ex.GetType().Name}）：{ex.Message}";
            LogStateNotice($"WriteExperimentalConsent failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    public static bool TryComputePrimaryFileFingerprint(string stateFilePath, out ulong hash, out long length) =>
        TryComputeFileFingerprint(stateFilePath, out hash, out length);

    internal static bool TryComputeFileFingerprint(string filePath, out ulong hash, out long length)
    {
        hash = 0;
        length = -1;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            length = fs.Length;
            ulong h = 14695981039346656037UL;
            byte[] buf = new byte[4096];
            int read;
            while ((read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    h ^= buf[i];
                    h *= 1099511628211UL;
                }
            }
            hash = h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static ConsoleFullState? TryReadSnapshot(string stateFilePath)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath)) return null;
        if (TryReadJsonWithRetry(stateFilePath, out var primary) && primary is not null)
            return primary;
        if (TryReadJsonWithRetry(GetBackupPath(stateFilePath), out var bak) && bak is not null)
            return StripExperimentalConsentForBackupRecovery(bak);
        if (TryReadJsonWithRetry(GetPreUpgradeBackupPath(stateFilePath), out var pre) && pre is not null)
            return StripExperimentalConsentForBackupRecovery(pre);
        return null;
    }

    /// <summary>
    /// Atomically saves state to disk with rolling backup. Unless explicitly opted in,
    /// refuses to erase existing non-empty AppBinding rules, experimental consent fingerprint,
    /// newer experimental consent revisions, newer taskbar bluetooth revisions, or observed hybrid MUX code on disk.
    /// </summary>
    public static bool SaveAtomic(
        string stateFilePath,
        ConsoleFullState state,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false) =>
        TrySaveAtomic(stateFilePath, state, out _, out _, allowEmptyAppBindingsOverwrite, allowClearExperimentalConsent);

    public static bool TrySaveAtomic(
        string stateFilePath,
        ConsoleFullState state,
        out string errorDetail,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false) =>
        TrySaveAtomic(stateFilePath, state, out errorDetail, out _, allowEmptyAppBindingsOverwrite, allowClearExperimentalConsent);

    public static bool TrySaveAtomic(
        string stateFilePath,
        ConsoleFullState state,
        out string errorDetail,
        out ConsoleFullState effectiveState,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false,
        Func<ConsoleFullState, ConsoleFullState>? mergeOntoDisk = null)
    {
        errorDetail = "";
        effectiveState = state;
        if (string.IsNullOrWhiteSpace(stateFilePath))
        {
            errorDetail = "状态文件路径为空。";
            return false;
        }

        using var lockRes = TryAcquireCrossProcessLock(stateFilePath);
        if (!lockRes.Acquired)
        {
            errorDetail = lockRes.ErrorDetail;
            LogStateNotice($"SaveAtomic aborted: cross-process lock unavailable ({lockRes.Status}): {lockRes.ErrorDetail}");
            return false;
        }

        return TrySaveAtomicWithLock(
            lockRes.Handle!,
            state,
            out errorDetail,
            out effectiveState,
            allowEmptyAppBindingsOverwrite,
            allowClearExperimentalConsent,
            mergeOntoDisk);
    }

    internal static bool TrySaveAtomicWithLock(
        CrossProcessLockHandle lockHandle,
        ConsoleFullState state,
        out string errorDetail,
        out ConsoleFullState effectiveState,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false,
        Func<ConsoleFullState, ConsoleFullState>? mergeOntoDisk = null,
        bool syncAuthoritativeRevocation = true)
    {
        errorDetail = "";
        effectiveState = state;
        string stateFilePath = lockHandle.StateFilePath;

        try
        {
            ConsoleFullState? onDisk = null;
            if (File.Exists(stateFilePath))
            {
                if (TryReadJsonWithRetry(stateFilePath, out var parsedDisk, out bool readLocked))
                {
                    onDisk = parsedDisk;
                }
                if (readLocked)
                {
                    errorDetail = "写入配置文件失败（文件正被其他进程占用且无法读取校验）";
                    LogStateNotice("SaveAtomic aborted: primary state file is read-locked by another handle.");
                    return false;
                }
            }

            if (onDisk is not null)
            {
                if (mergeOntoDisk is not null)
                {
                    effectiveState = mergeOntoDisk(onDisk);
                }
                effectiveState = PreserveProtectedFields(
                    effectiveState,
                    onDisk,
                    allowEmptyAppBindingsOverwrite,
                    allowClearExperimentalConsent);
            }

            // Monotonic revocation mirror: if an external caller explicitly revokes via SaveAtomic
            // with allowClearExperimentalConsent=true and a strictly newer revision, advance the
            // authoritative consent record to revoked; NEVER grant or re-enable consent here.
            var authConsent = TryReadExperimentalConsentWithLock(lockHandle);
            if (authConsent.Status == ExperimentalConsentReadStatus.Valid && authConsent.Record is { } authRec)
            {
                bool explicitNewerRevoke =
                    syncAuthoritativeRevocation &&
                    allowClearExperimentalConsent &&
                    string.IsNullOrWhiteSpace(effectiveState.Preferences.ExperimentalCompatibilityFingerprint) &&
                    effectiveState.Preferences.ExperimentalConsentRevision > authRec.Revision;
                if (explicitNewerRevoke)
                {
                    var revokedRecord = new ExperimentalConsentRecord
                    {
                        Enabled = false,
                        HardwareFingerprint = "",
                        Revision = effectiveState.Preferences.ExperimentalConsentRevision,
                        UpdatedAtUtc = DateTime.UtcNow
                    };
                    if (!TryWriteExperimentalConsentWithLock(lockHandle, revokedRecord, out errorDetail))
                        return false;
                }
                bool shouldSyncAuthoritativeMirror =
                    !explicitNewerRevoke &&
                    !allowClearExperimentalConsent &&
                    (authRec.Revision > effectiveState.Preferences.ExperimentalConsentRevision ||
                     (!authRec.Enabled &&
                      authRec.Revision == effectiveState.Preferences.ExperimentalConsentRevision &&
                      !string.IsNullOrWhiteSpace(effectiveState.Preferences.ExperimentalCompatibilityFingerprint)));
                if (shouldSyncAuthoritativeMirror)
                {
                    effectiveState = effectiveState with
                    {
                        Preferences = effectiveState.Preferences with
                        {
                            ExperimentalCompatibilityFingerprint = authRec.Enabled ? authRec.HardwareFingerprint : "",
                            ExperimentalConsentRevision = authRec.Revision
                        }
                    };
                }
            }

            bool consentChanged =
                !string.Equals(
                    effectiveState.Preferences.ExperimentalCompatibilityFingerprint ?? "",
                    onDisk?.Preferences.ExperimentalCompatibilityFingerprint ?? "",
                    StringComparison.OrdinalIgnoreCase) ||
                effectiveState.Preferences.ExperimentalConsentRevision != (onDisk?.Preferences.ExperimentalConsentRevision ?? 0);

            WriteAtomicallyLocked(stateFilePath, effectiveState, updateBackup: true, syncBackupWithLatest: consentChanged);
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            errorDetail = $"无权写入配置文件（{stateFilePath}）：{ex.Message}。请以管理员身份运行或重新启用独立接管以修复目录权限。";
            LogStateNotice($"SaveAtomic unauthorized: {ex.Message}");
            return false;
        }
        catch (IOException ex)
        {
            errorDetail = $"写入配置文件失败（文件可能正被占用或受安全软件拦截）：{ex.Message}";
            LogStateNotice($"SaveAtomic IO failure: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            errorDetail = $"写入配置文件失败（{ex.GetType().Name}）：{ex.Message}";
            LogStateNotice($"SaveAtomic failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Safely reads the latest valid state on disk, applies a narrow field transform, and writes atomically.
    /// Never overwrites an existing unreadable/corrupt file with an uninitialized default object,
    /// and never proceeds without holding the cross-process lock.
    /// </summary>
    public static bool TryUpdateAtomic(
        string stateFilePath,
        Func<ConsoleFullState, ConsoleFullState> transform,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false) =>
        TryUpdateAtomic(stateFilePath, transform, out _, allowEmptyAppBindingsOverwrite, allowClearExperimentalConsent);

    public static bool TryUpdateAtomic(
        string stateFilePath,
        Func<ConsoleFullState, ConsoleFullState> transform,
        out ConsoleFullState? writtenState,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false)
    {
        writtenState = null;
        if (string.IsNullOrWhiteSpace(stateFilePath)) return false;

        using var lockRes = TryAcquireCrossProcessLock(stateFilePath);
        if (!lockRes.Acquired)
        {
            LogStateNotice($"TryUpdateAtomic aborted: cross-process lock unavailable ({lockRes.Status}): {lockRes.ErrorDetail}");
            return false;
        }

        return TryUpdateAtomicWithLock(
            lockRes.Handle!,
            transform,
            out writtenState,
            allowEmptyAppBindingsOverwrite,
            allowClearExperimentalConsent);
    }

    internal static bool TryUpdateAtomicWithLock(
        CrossProcessLockHandle lockHandle,
        Func<ConsoleFullState, ConsoleFullState> transform,
        out ConsoleFullState? writtenState,
        bool allowEmptyAppBindingsOverwrite = false,
        bool allowClearExperimentalConsent = false)
    {
        writtenState = null;
        string stateFilePath = lockHandle.StateFilePath;

        try
        {
            var authConsent = TryReadExperimentalConsentWithLock(lockHandle);
            long minConsentRev = authConsent.Status == ExperimentalConsentReadStatus.Valid && authConsent.Record is not null
                ? authConsent.Record.Revision
                : 0;

            ConsoleFullState? loadedBase = null;
            if (File.Exists(stateFilePath))
            {
                bool primaryRead = TryReadJsonWithRetry(stateFilePath, out var existing, out bool primaryLocked);
                if (primaryRead && existing is not null)
                {
                    loadedBase = existing;
                }
                if (loadedBase is null && !primaryLocked && TryReadJsonWithRetry(GetBackupPath(stateFilePath), out var bak) && bak is not null)
                {
                    loadedBase = StripExperimentalConsentForBackupRecovery(bak, minConsentRev);
                }
                if (loadedBase is null)
                {
                    LogStateNotice("TryUpdateAtomic aborted: existing state file is unreadable and no backup succeeded.");
                    return false;
                }
            }
            var baseState = loadedBase ?? new ConsoleFullState();

            var updated = PreserveProtectedFields(
                transform(baseState),
                baseState,
                allowEmptyAppBindingsOverwrite,
                allowClearExperimentalConsent);

            if (authConsent.Status == ExperimentalConsentReadStatus.Valid &&
                authConsent.Record is { } authRec &&
                !allowClearExperimentalConsent &&
                (authRec.Revision > updated.Preferences.ExperimentalConsentRevision ||
                 (!authRec.Enabled &&
                  authRec.Revision == updated.Preferences.ExperimentalConsentRevision &&
                  !string.IsNullOrWhiteSpace(updated.Preferences.ExperimentalCompatibilityFingerprint))))
            {
                updated = updated with
                {
                    Preferences = updated.Preferences with
                    {
                        ExperimentalCompatibilityFingerprint = authRec.Enabled ? authRec.HardwareFingerprint : "",
                        ExperimentalConsentRevision = authRec.Revision
                    }
                };
            }

            bool consentChanged =
                !string.Equals(
                    updated.Preferences.ExperimentalCompatibilityFingerprint ?? "",
                    baseState.Preferences.ExperimentalCompatibilityFingerprint ?? "",
                    StringComparison.OrdinalIgnoreCase) ||
                updated.Preferences.ExperimentalConsentRevision != baseState.Preferences.ExperimentalConsentRevision;

            WriteAtomicallyLocked(stateFilePath, updated, updateBackup: true, syncBackupWithLatest: consentChanged);
            writtenState = updated;
            return true;
        }
        catch (Exception ex)
        {
            LogStateNotice($"TryUpdateAtomic failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static ConsoleFullState PreserveProtectedFields(
        ConsoleFullState candidate,
        ConsoleFullState existing,
        bool allowEmptyAppBindingsOverwrite,
        bool allowClearExperimentalConsent)
    {
        var result = candidate;

        if (!allowEmptyAppBindingsOverwrite &&
            result.AppBinding.Rules.Count == 0 &&
            existing.AppBinding.Rules.Count > 0)
        {
            result = result with { AppBinding = existing.AppBinding };
            LogStateNotice($"Protected {existing.AppBinding.Rules.Count} existing AppBinding rules from accidental empty overwrite.");
        }

        var prefs = result.Preferences;
        bool prefsChanged = false;

        if (!allowClearExperimentalConsent)
        {
            bool diskHasNewerConsent = existing.Preferences.ExperimentalConsentRevision > prefs.ExperimentalConsentRevision;
            bool accidentalEmptyConsent =
                !diskHasNewerConsent &&
                string.IsNullOrWhiteSpace(prefs.ExperimentalCompatibilityFingerprint) &&
                !string.IsNullOrWhiteSpace(existing.Preferences.ExperimentalCompatibilityFingerprint);

            if (diskHasNewerConsent)
            {
                prefs = prefs with
                {
                    ExperimentalCompatibilityFingerprint = existing.Preferences.ExperimentalCompatibilityFingerprint,
                    ExperimentalConsentRevision = existing.Preferences.ExperimentalConsentRevision
                };
                prefsChanged = true;
                LogStateNotice($"Preserved newer on-disk experimental consent state (rev {existing.Preferences.ExperimentalConsentRevision} > {candidate.Preferences.ExperimentalConsentRevision}).");
            }
            if (accidentalEmptyConsent)
            {
                prefs = prefs with
                {
                    ExperimentalCompatibilityFingerprint = existing.Preferences.ExperimentalCompatibilityFingerprint,
                    ExperimentalConsentRevision = Math.Max(prefs.ExperimentalConsentRevision, existing.Preferences.ExperimentalConsentRevision)
                };
                prefsChanged = true;
                LogStateNotice("Protected existing ExperimentalCompatibilityFingerprint from accidental empty overwrite.");
            }
        }

        var candTaskbar = (prefs.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
        var diskTaskbar = (existing.Preferences.TaskbarBluetooth ?? new TaskbarBluetoothSettings()).Normalized();
        bool diskHasNewerTaskbar = existing.Preferences.TaskbarBluetoothRevision > prefs.TaskbarBluetoothRevision;
        bool sameRevTaskbarChanged =
            !diskHasNewerTaskbar &&
            existing.Preferences.TaskbarBluetoothRevision == prefs.TaskbarBluetoothRevision &&
            candTaskbar != diskTaskbar;
        if (diskHasNewerTaskbar)
        {
            prefs = prefs with
            {
                TaskbarBluetooth = diskTaskbar,
                TaskbarBluetoothRevision = existing.Preferences.TaskbarBluetoothRevision
            };
            prefsChanged = true;
            LogStateNotice($"Preserved newer on-disk TaskbarBluetooth settings (rev {existing.Preferences.TaskbarBluetoothRevision} > {candidate.Preferences.TaskbarBluetoothRevision}).");
        }
        if (sameRevTaskbarChanged)
        {
            prefs = prefs with
            {
                TaskbarBluetooth = candTaskbar,
                TaskbarBluetoothRevision = existing.Preferences.TaskbarBluetoothRevision + 1
            };
            prefsChanged = true;
        }

        bool canRestoreObservedMux =
            prefs.ObservedHybridMuxCode == 0 &&
            existing.Preferences.ObservedHybridMuxCode is 1 or 4 &&
            (string.IsNullOrWhiteSpace(prefs.ObservedHybridMuxFingerprint) ||
             string.Equals(prefs.ObservedHybridMuxFingerprint, existing.Preferences.ObservedHybridMuxFingerprint, StringComparison.OrdinalIgnoreCase));

        if (canRestoreObservedMux)
        {
            prefs = prefs with
            {
                ObservedHybridMuxCode = existing.Preferences.ObservedHybridMuxCode,
                ObservedHybridMuxFingerprint = existing.Preferences.ObservedHybridMuxFingerprint
            };
            prefsChanged = true;
        }

        return prefsChanged ? result with { Preferences = prefs } : result;
    }

    private static void WriteAtomicallyLocked(string stateFilePath, ConsoleFullState state, bool updateBackup, bool syncBackupWithLatest = false)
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
                if (updateBackup && !syncBackupWithLatest)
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
                if (updateBackup && syncBackupWithLatest)
                {
                    try { File.Copy(stateFilePath, bakPath, overwrite: true); } catch { }
                }
                return;
            }

            File.Move(tmpPath, stateFilePath, overwrite: true);
            if (updateBackup)
            {
                try { File.Copy(stateFilePath, bakPath, overwrite: true); } catch { }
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

    private static bool TryReadJsonWithRetry(string path, out ConsoleFullState? state) =>
        TryReadJsonWithRetry(path, out state, out _);

    private static bool TryReadJsonWithRetry(string path, out ConsoleFullState? state, out bool lockedByOtherHandle)
    {
        state = null;
        lockedByOtherHandle = false;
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
                lockedByOtherHandle = true;
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                lockedByOtherHandle = true;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                lockedByOtherHandle = true;
                return false;
            }
            catch (JsonException) when (attempt < 2)
            {
                lockedByOtherHandle = false;
                Thread.Sleep(45);
            }
            catch
            {
                lockedByOtherHandle = false;
                return false;
            }
        }
        return false;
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
