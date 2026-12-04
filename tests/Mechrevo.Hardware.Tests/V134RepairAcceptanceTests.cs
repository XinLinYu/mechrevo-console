using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

// Keep these tests on a temporary config and fake transports; they never write a real EC or UEFI variable.
public sealed class V134RepairAcceptanceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mc-v134-accept-").FullName;
    private string StatePath => Path.Combine(_dir, "console-state.json");
    private static readonly SmbiosIdentity Aurora = new(
        "MECHREVO", "JiguangX Series GM6AR57C", "JiguangX Series GM6AR57C",
        "MECHREVO", "GM6AR57C", "N.1.04MRO04");

    private void Seed() => Assert.True(ConsoleStateStore.SaveAtomic(StatePath, new ConsoleFullState
    {
        General = new GeneralSettings { OsdEnabled = true, KeyboardSleepMinutes = 0 },
        Preferences = new AppPreferences
        {
            AutoRestoreOnCrashEnabled = false,
            TaskbarBluetooth = new TaskbarBluetoothSettings
            {
                Enabled = true, Style = TaskbarBluetoothBatteryStyle.RingInside
            }
        }
    }));

    private static FakeEcTransport NewEc() => new()
    {
        Memory = { [EcRegisterMap.ProjectId] = 25, [EcRegisterMap.TriggerByte] = 0 }
    };

    private HardwareOrchestrator Open(IEcTransport ec, bool gate = false) =>
        new(ec, new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 1 }, RawSize = 180 },
            StatePath, enforceCompatibilityGate: gate, smbiosOverride: Aurora, whisperModeDriverOverride: (_, _, _) => true);

    private static bool UsbOn(FakeEcTransport ec) => (ec.Memory[EcRegisterMap.TriggerByte] & 0x10) != 0;

    private static Task<T> Worker<T>(Func<T> action) =>
        Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [Fact]
    public async Task D01_NoEcWriteAfterRevocationAcknowledgement()
    {
        Seed();
        var ec = NewEc();
        using var paused = new PausedEcTransport(ec);
        using var control = Open(ec, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);
        using var writer = Open(paused, gate: true);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, writer.GetFullState().Capabilities.CompatibilityTier);

        var pending = Worker(() =>
        {
            paused.ArmOnThisThread();
            return writer.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true });
        });
        Task<(bool Success, string Message, ConsoleFullState State)>? revoke = null;
        try
        {
            await paused.ReachedEc.Task.WaitAsync(TimeSpan.FromSeconds(7));
            revoke = Worker(() =>
            {
                var r = control.SetExperimentalCompatibility(false);
                if (r.Success) Volatile.Write(ref paused.Acknowledged, 1);
                return r;
            });
            // A correct implementation may wait for this operation or return a truthful retryable failure.
            await Task.WhenAny(revoke, Task.Delay(1800));
        }
        finally { paused.Resume.Set(); }

        var update = await pending.WaitAsync(TimeSpan.FromSeconds(8));
        var first = await revoke!.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.False(paused.WroteAfterAcknowledgement,
            $"An EC write happened after the revoke succeeded (revision {first.State.Preferences.ExperimentalConsentRevision}); write Success={update.Success}");
        if (!first.Success)
        {
            Assert.NotEmpty(first.Message);
            Assert.True(control.SetExperimentalCompatibility(false).Success);
        }
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, control.GetFullState().Capabilities.CompatibilityTier);
    }

    [Fact]
    public void D01_Control_UnlockRecoversAfterTemporaryUnreadabilityIfNeverRevoked()
    {
        Seed();
        var ec = NewEc();
        using var control = Open(ec, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);
        using var writer = Open(ec, gate: true);
        using (var file = File.Open(StatePath, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.False(writer.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true }).Success);
            Assert.False(UsbOn(ec));
        }
        var resumed = writer.GetFullState();
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, resumed.Capabilities.CompatibilityTier);
        Assert.Equal(1, resumed.Preferences.ExperimentalConsentRevision);
    }

    [Fact]
    public void D02_PreUpgradeRecoveryCannotMakeOldMemoryAuthoritative()
    {
        Seed();
        var ec = NewEc();
        using var control = Open(ec, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);  // rev 1
        File.Copy(StatePath, ConsoleStateStore.GetPreUpgradeBackupPath(StatePath));
        Assert.True(control.SetExperimentalCompatibility(false).Success); // rev 2
        Assert.True(control.SetExperimentalCompatibility(true).Success);  // rev 3
        using var stale = Open(ec, gate: true);
        Assert.Equal(3, stale.GetFullState().Preferences.ExperimentalConsentRevision);

        long restoredRevision;
        using (var held = File.Open(ConsoleStateStore.GetBackupPath(StatePath), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var revoked = control.SetExperimentalCompatibility(false);
            Assert.True(revoked.Success);
            Assert.Equal(4, revoked.State.Preferences.ExperimentalConsentRevision);
            File.WriteAllText(StatePath, "{ invalid test primary");
            var restored = ConsoleStateStore.Load(StatePath);
            Assert.Equal(ConsoleStateLoadOutcome.RecoveredFromBackup, restored.Outcome);
            Assert.EndsWith(".pre-upgrade.bak", restored.Detail);
            Assert.Empty(restored.State!.Preferences.ExperimentalCompatibilityFingerprint);
            restoredRevision = restored.State.Preferences.ExperimentalConsentRevision;
        }
        var r = stale.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true });
        Assert.True(!r.Success && !UsbOn(ec),
            $"Revoke rev=4, restored rev={restoredRevision}; stale rev=3 request Success={r.Success}, EC USB={UsbOn(ec)}");
    }

    [Fact]
    public void D03_ConflictingOemAndDriverGpuLimitsMustNotWriteGpuRegisters()
    {
        var apc = new SmartApcTableData(120, 145, 174, 0, 20, 15, 87, 120, 45);
        Assert.True(apc.IsValid);
        var ec = NewEc();
        ec.Memory[EcRegisterMap.ApOemByte] = 0x81;
        var engine = new PerformanceEngine(ec, new FakeUefiTransport(), whisperModeDriverOverride: (_, _, _) => true);
        var preset = engine.CreatePresetForHardware(OperatingMode.Turbo, (50, 115), apc);
        Assert.True(engine.ApplyModeAndSettings(preset, onBattery: false, writeCpuVoltageOffset: false).FanCurveVerified);

        var gpu = new[] { EcRegisterMap.GpuCtgpDbCtrl, EcRegisterMap.GpuCtgpDelta,
                          EcRegisterMap.GpuDbTotalPower, EcRegisterMap.GpuDbMaxBoost };
        Assert.True(preset.GpuMaxTgpWatts <= 115 && gpu.All(x => !ec.Memory.ContainsKey(x)),
            $"OEM=120 W, driver max=115 W; computed max={preset.GpuMaxTgpWatts} W; GPU EC registers written={gpu.Count(ec.Memory.ContainsKey)}");
    }

    [Fact]
    public void D04_WriteCannotProceedWithoutTheCrossProcessLock()
    {
        Seed();
        var initial = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!;
        bool ok;
        bool mergeRan = false;
        using (var held = File.Open(StatePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            ok = ConsoleStateStore.TrySaveAtomic(StatePath, initial, out _, out _,
                mergeOntoDisk: disk =>
                {
                    mergeRan = true;
                    return disk with { General = disk.General with { KeyboardSleepMinutes = 5 } };
                });
        }
        int minutes = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.General.KeyboardSleepMinutes;
        Assert.True(!ok && !mergeRan && minutes == 0,
            $"Lock held: save Success={ok}, merge invoked={mergeRan}, saved minutes={minutes}");
    }

    [Fact]
    public void D05_ExplicitUsbOffMustChangeTheLiveRegisterNotJustJson()
    {
        Seed();
        var ec = NewEc();
        using var a = Open(ec);
        using var b = Open(ec);
        Assert.False(b.GetFullState().General.UsbSleepChargeEnabled);
        Assert.True(a.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true }).Success);
        Assert.True(UsbOn(ec));

        var r = b.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = false });
        bool saved = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.General.UsbSleepChargeEnabled;
        Assert.True(r.Success && !UsbOn(ec) && !saved,
            $"OFF returned Success={r.Success}, simulated EC USB={UsbOn(ec)}, JSON USB={saved}");
    }

    [Fact]
    public void D06_LegacyStyleSnapshotDoesNotUndoOfflineHideAfterPolling()
    {
        Seed();
        using var service = Open(NewEc());
        var oldWidget = service.GetFullState().Preferences.TaskbarBluetooth;
        Assert.True(oldWidget.Enabled);
        Assert.True(ConsoleStateStore.TryUpdateAtomic(StatePath, disk => disk with
        {
            Preferences = disk.Preferences with
            {
                TaskbarBluetooth = disk.Preferences.TaskbarBluetooth with { Enabled = false }
            }
        }));
        var polled = service.GetFullState().Preferences;
        Assert.False(polled.TaskbarBluetooth.Enabled);
        var r = service.PatchPreferences(new AppPreferencesPatch
        {
            TaskbarBluetooth = oldWidget with { Style = TaskbarBluetoothBatteryStyle.CompactBar }
        });
        var saved = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences;
        Assert.False(saved.TaskbarBluetooth.Enabled,
            $"Hide was observed at rev={polled.TaskbarBluetoothRevision}; legacy style Success={r.Success}, saved Enabled={saved.TaskbarBluetooth.Enabled}");
    }

    [Fact]
    public void D07_AllZeroUefiPayloadDoesNotQualifyAsCompleteDiagnostic()
    {
        var bytes = new byte[180];
        var uefi = HardwareDiagnosticCollector.ParseUefiCapabilities(bytes, bytes.Length, NativeUefiTransport.UniwillVarName);
        var snapshot = new HardwareDiagnosticSnapshot
        {
            CollectedByElevatedService = true,
            NativeAcpiIoctlReady = true,
            EcRegisters = new EcRegisterDiagnostic { ProjectId = 26 },
            UefiStructAvailable = uefi.RawSize >= NativeUefiTransport.MinimumPayloadSize,
            UefiCapabilities = uefi
        };
        var verdict = HardwareDiagnosticCollector.EvaluateCopyOutcome(snapshot, expectedElevatedService: true);
        Assert.False(verdict.IsComplete, verdict.ToastTitle);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class PausedEcTransport(FakeEcTransport inner) : IEcTransport, IDisposable
    {
        private int _thread, _reads;
        internal int Acknowledged;
        internal bool WroteAfterAcknowledgement;
        internal TaskCompletionSource ReachedEc { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Resume { get; } = new();
        internal void ArmOnThisThread() => _thread = Environment.CurrentManagedThreadId;
        public bool IsAvailable => true;
        public bool TryReadByte(ushort address, out byte value)
        {
            if (address == EcRegisterMap.TriggerByte && Environment.CurrentManagedThreadId == _thread &&
                Interlocked.Increment(ref _reads) == 1)
            {
                ReachedEc.TrySetResult();
                if (!Resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test did not schedule revoke");
            }
            return inner.TryReadByte(address, out value);
        }
        public bool TryWriteByte(ushort address, byte value)
        {
            if (address == EcRegisterMap.TriggerByte && (value & 0x10) != 0 && Volatile.Read(ref Acknowledged) != 0)
                WroteAfterAcknowledgement = true;
            return inner.TryWriteByte(address, value);
        }
        public void Dispose() => Resume.Dispose();
    }
}
