using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

public class Issue2AuditRegressionTests
{
    private sealed class SelectiveFailingEcTransport : IEcTransport
    {
        public Dictionary<ushort, byte> Memory { get; } = new();
        public HashSet<ushort> FailingReadAddresses { get; } = new();
        public bool IsAvailable { get; set; } = true;

        public bool TryReadByte(ushort address, out byte value)
        {
            if (!IsAvailable || FailingReadAddresses.Contains(address))
            {
                value = 0;
                return false;
            }
            value = Memory.TryGetValue(address, out byte b) ? b : (byte)0;
            return true;
        }

        public bool TryWriteByte(ushort address, byte value)
        {
            if (!IsAvailable) return false;
            Memory[address] = value;
            return true;
        }
    }

    // =========================================================================
    // P1-01: Locked console-state.json MUST report save failure explicitly,
    // distinguishing session-only effect vs persistence across reboot.
    // =========================================================================
    [Fact]
    public void P1_01_LockedStateFile_ReportsUnsavedFailureForGeneralAndOtherSettings()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p101-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            var initial = new ConsoleFullState
            {
                General = new GeneralSettings { OsdEnabled = true, KeyboardSleepMinutes = 0 },
                Preferences = new AppPreferences { Theme = ThemePreference.System }
            };
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, initial, allowEmptyAppBindingsOverwrite: true));

            var ec = new FakeEcTransport();
            var uefi = new FakeUefiTransport();
            using var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false);

            // Exclusively lock console-state.json to reproduce antivirus / concurrent lock failure
            using (var locker = new FileStream(statePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var cur = orch.GetFullState().General;
                Assert.True(cur.OsdEnabled);

                var (ok, msg, st) = orch.UpdateGeneral(cur with { OsdEnabled = false });
                Assert.False(ok);
                Assert.Contains("未保存", msg);
                Assert.Contains("本次已生效", msg);
                Assert.Contains("重启后", msg);
                Assert.False(st.General.OsdEnabled);

                var (patchOk, patchMsg, patchSt) = orch.PatchGeneral(new GeneralSettingsPatch { KeyboardSleepMinutes = 5 });
                Assert.False(patchOk);
                Assert.Contains("未保存", patchMsg);
                Assert.Contains("本次已生效", patchMsg);
                Assert.Equal(5, patchSt.General.KeyboardSleepMinutes);

                var (prefOk, prefMsg, _) = orch.PatchPreferences(new AppPreferencesPatch { Theme = ThemePreference.Dark });
                Assert.False(prefOk);
                Assert.Contains("未保存", prefMsg);

                var (startupOk, startupMsg, startupSt) = orch.SetStartupModeDetailed(applyOnBoot: true, OperatingMode.Turbo);
                Assert.False(startupOk);
                Assert.Contains("未保存", startupMsg);
                Assert.False(startupSt.Takeover.ApplyStartupModeOnBoot);

                var (lightOk, lightMsg, _) = orch.UpdateLightingDetailed(new KeyboardLightingSettings { PowerOn = false });
                Assert.False(lightOk);
                Assert.Contains("未保存", lightMsg);

                var (batOk, batMsg, _) = orch.UpdateBattery(new BatterySettings { HealthMode = BatteryHealthMode.Healthy60, ChargeUpLimitPercent = 60, ChargeDownLimitPercent = 50 });
                Assert.False(batOk);
                Assert.Contains("未保存", batMsg);

                var (bindOk, bindMsg, _) = orch.UpdateAppBindingsDetailed(new AppBindingConfig { GlobalEnabled = false });
                Assert.False(bindOk);
                Assert.Contains("未保存", bindMsg);
            }

            // Re-reading disk after releasing lock confirms OSD remained true on disk (matching the warning)
            var diskAfterLock = ConsoleStateStore.Load(statePath);
            Assert.NotNull(diskAfterLock.State);
            Assert.True(diskAfterLock.State!.General.OsdEnabled);

            // Once unlocked, saving succeeds and persists cleanly
            var (okAfterUnlock, msgAfterUnlock, _) = orch.PatchGeneral(new GeneralSettingsPatch { OsdEnabled = false });
            Assert.True(okAfterUnlock);
            Assert.Equal("设置已生效", msgAfterUnlock);

            var diskAfterSuccess = ConsoleStateStore.Load(statePath);
            Assert.NotNull(diskAfterSuccess.State);
            Assert.False(diskAfterSuccess.State!.General.OsdEnabled);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P1-02: Once Backend A revokes experimental consent, stale Backend B writes
    // (ordinary UpdateGeneral / UpdatePreferences / direct ConsoleStateStore write),
    // reconnect, and restart MUST NEVER restore the revoked consent.
    // =========================================================================
    [Fact]
    public void P1_02_RevokedExperimentalConsent_CannotBeRestoredByStaleBackendOrDirectStoreWrite()
    {
        var auroraGm6ar57c = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "JiguangX Series GM6AR57C",
            ProductName: "JiguangX Series GM6AR57C",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6AR57C",
            BiosVersion: "N.1.04MRO04");

        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 25;
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x01 }, RawSize = 180 };
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p102-{Guid.NewGuid():N}");
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            using var orchA = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);
            using var orchB = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);

            // 1. Unlock on A and let B observe the unlocked state (Rev = 1)
            var (unlockOk, _, unlockedA) = orchA.SetExperimentalCompatibility(true);
            Assert.True(unlockOk);
            string unlockedFp = unlockedA.Preferences.ExperimentalCompatibilityFingerprint;
            Assert.NotEmpty(unlockedFp);
            Assert.Equal(1, unlockedA.Preferences.ExperimentalConsentRevision);

            var staleSnapshotB = orchB.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, staleSnapshotB.Capabilities.CompatibilityTier);
            Assert.Equal(unlockedFp, staleSnapshotB.Preferences.ExperimentalCompatibilityFingerprint);
            Assert.Equal(1, staleSnapshotB.Preferences.ExperimentalConsentRevision);

            // 2. Backend A explicitly revokes experimental compatibility (Rev = 2, FP = "")
            var (revokeOk, _, revokedA) = orchA.SetExperimentalCompatibility(false);
            Assert.True(revokeOk);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, revokedA.Capabilities.CompatibilityTier);
            Assert.False(revokedA.Capabilities.IsHardwareCompatible);
            Assert.Equal("", revokedA.Preferences.ExperimentalCompatibilityFingerprint);
            Assert.Equal(2, revokedA.Preferences.ExperimentalConsentRevision);

            // 3. Stale Backend B attempts ordinary UpdateGeneral -> MUST reconcile revocation, reject write, and NEVER re-enable consent
            var (genOk, _, genStateB) = orchB.UpdateGeneral(staleSnapshotB.General with { OsdEnabled = false });
            Assert.False(genOk);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, genStateB.Capabilities.CompatibilityTier);
            Assert.False(genStateB.Capabilities.IsHardwareCompatible);
            Assert.Equal("", genStateB.Preferences.ExperimentalCompatibilityFingerprint);
            Assert.Equal(2, genStateB.Preferences.ExperimentalConsentRevision);

            // 4. Stale Backend B attempts UpdatePreferences carrying old FP & Rev=1 -> theme updates, consent stays revoked
            var (prefOk, _, prefStateB) = orchB.UpdatePreferencesDetailed(staleSnapshotB.Preferences with { Theme = ThemePreference.Dark });
            Assert.True(prefOk);
            Assert.Equal("", prefStateB.Preferences.ExperimentalCompatibilityFingerprint);
            Assert.Equal(2, prefStateB.Preferences.ExperimentalConsentRevision);

            // 5. Even a direct ConsoleStateStore.TrySaveAtomic race with stale (FP=unlockedFp, Rev=1) MUST keep disk revoked (FP="", Rev=2)!
            bool directSaved = ConsoleStateStore.TrySaveAtomic(
                statePath,
                staleSnapshotB with { General = staleSnapshotB.General with { OsdEnabled = false } },
                out _,
                out var effectiveDisk);
            Assert.True(directSaved);
            Assert.Equal("", effectiveDisk.Preferences.ExperimentalCompatibilityFingerprint);
            Assert.Equal(2, effectiveDisk.Preferences.ExperimentalConsentRevision);

            // 6. Both primary and .bak stay revoked; SyncFromHardware (reconnect) and fresh restart remain locked
            var primaryDisk = ConsoleStateStore.TryReadPrimarySnapshotLocked(statePath);
            Assert.NotNull(primaryDisk);
            Assert.Equal("", primaryDisk!.Preferences.ExperimentalCompatibilityFingerprint);
            Assert.Equal(2, primaryDisk.Preferences.ExperimentalConsentRevision);

            string bakPath = ConsoleStateStore.GetBackupPath(statePath);
            var bakDisk = JsonSerializer.Deserialize<ConsoleFullState>(File.ReadAllText(bakPath));
            Assert.NotNull(bakDisk);
            Assert.Equal("", bakDisk!.Preferences.ExperimentalCompatibilityFingerprint);

            var syncedA = orchA.SyncFromHardware();
            var syncedB = orchB.SyncFromHardware();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, syncedA.Capabilities.CompatibilityTier);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, syncedB.Capabilities.CompatibilityTier);
            Assert.False(syncedA.Capabilities.IsHardwareCompatible);
            Assert.False(syncedB.Capabilities.IsHardwareCompatible);

            using var orchRestarted = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);
            var restartedState = orchRestarted.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, restartedState.Capabilities.CompatibilityTier);
            Assert.False(restartedState.Capabilities.IsHardwareCompatible);
            Assert.Equal("", restartedState.Preferences.ExperimentalCompatibilityFingerprint);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P2-03: Consecutive / concurrent general setting edits (e.g. KeyboardSleepMinutes=5
    // immediately followed by OsdEnabled=false) MUST NOT overwrite each other.
    // =========================================================================
    [Fact]
    public async Task P2_03_ConcurrentGeneralPatches_PreserveBothEditsInMemoryAndAfterRestart()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p203-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            var ec = new FakeEcTransport();
            var uefi = new FakeUefiTransport();
            using (var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false))
            {
                var baseline = orch.GetFullState().General;
                Assert.Equal(0, baseline.KeyboardSleepMinutes);
                Assert.True(baseline.OsdEnabled);

                using var startGate = new Barrier(2);
                var taskSleep = Task.Run(() =>
                {
                    startGate.SignalAndWait();
                    return orch.PatchGeneral(new GeneralSettingsPatch { KeyboardSleepMinutes = 5 });
                });
                var taskOsd = Task.Run(() =>
                {
                    startGate.SignalAndWait();
                    return orch.PatchGeneral(new GeneralSettingsPatch { OsdEnabled = false });
                });

                var results = await Task.WhenAll(taskSleep, taskOsd);
                Assert.True(results[0].Success);
                Assert.True(results[1].Success);

                var settled = orch.GetFullState().General;
                Assert.Equal(5, settled.KeyboardSleepMinutes);
                Assert.False(settled.OsdEnabled);

                // Diff-based patch from stale baseline also touches only the modified field
                var diffOnlyUsb = GeneralSettingsPatch.Diff(baseline, baseline with { UsbSleepChargeEnabled = true });
                Assert.Null(diffOnlyUsb.KeyboardSleepMinutes);
                Assert.Null(diffOnlyUsb.OsdEnabled);
                Assert.Equal(true, diffOnlyUsb.UsbSleepChargeEnabled);

                var (usbOk, _, usbState) = orch.PatchGeneral(diffOnlyUsb);
                Assert.True(usbOk);
                Assert.True(usbState.General.UsbSleepChargeEnabled);
                Assert.Equal(5, usbState.General.KeyboardSleepMinutes);
                Assert.False(usbState.General.OsdEnabled);
            }

            // Reopen fresh orchestrator and confirm all edits persisted across restart
            using var reopened = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false);
            var afterRestart = reopened.GetFullState().General;
            Assert.Equal(5, afterRestart.KeyboardSleepMinutes);
            Assert.False(afterRestart.OsdEnabled);
            Assert.True(afterRestart.UsbSleepChargeEnabled);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P2-04: Hiding taskbar battery bar offline (direct disk write by TrayOsd)
    // MUST stay hidden after service recovers, saves unrelated settings, and restarts.
    // =========================================================================
    [Fact]
    public void P2_04_OfflineTaskbarHide_NotClobberedByStaleServiceSavesOrRestart()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p204-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            var initial = new ConsoleFullState
            {
                General = new GeneralSettings { OsdEnabled = true },
                Preferences = new AppPreferences
                {
                    Theme = ThemePreference.System,
                    TaskbarBluetooth = new TaskbarBluetoothSettings { Enabled = true }
                }
            };
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, initial, allowEmptyAppBindingsOverwrite: true));

            var ec = new FakeEcTransport();
            var uefi = new FakeUefiTransport();
            using (var orchService = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false))
            {
                var staleServiceSnapshot = orchService.GetFullState();
                Assert.True(staleServiceSnapshot.Preferences.TaskbarBluetooth.Enabled);

                // 1. Simulate TrayOsd hiding widget while service is unreachable (even without manually bumping revision!)
                bool offlineHidden = ConsoleStateStore.TryUpdateAtomic(
                    statePath,
                    existing => existing with
                    {
                        Preferences = (existing.Preferences ?? new AppPreferences()) with
                        {
                            TaskbarBluetooth = (existing.Preferences?.TaskbarBluetooth ?? new TaskbarBluetoothSettings()) with { Enabled = false }
                        }
                    });
                Assert.True(offlineHidden);

                var diskRightAfterHide = ConsoleStateStore.TryReadPrimarySnapshotLocked(statePath);
                Assert.NotNull(diskRightAfterHide);
                Assert.False(diskRightAfterHide!.Preferences.TaskbarBluetooth.Enabled);
                Assert.True(diskRightAfterHide.Preferences.TaskbarBluetoothRevision >= 1);

                // 2. Even a direct stale full-snapshot save to ConsoleStateStore MUST NOT overwrite Enabled back to true!
                bool directOk = ConsoleStateStore.TrySaveAtomic(statePath, staleServiceSnapshot, out _, out var merged);
                Assert.True(directOk);
                Assert.False(merged.Preferences.TaskbarBluetooth.Enabled);

                // 3. Service recovers and saves an unrelated General setting -> MUST keep Enabled=false!
                var (genOk, _, genSt) = orchService.PatchGeneral(new GeneralSettingsPatch { OsdEnabled = false });
                Assert.True(genOk);
                Assert.False(genSt.Preferences.TaskbarBluetooth.Enabled);

                // 4. Service saves an unrelated Preference using stale pre-hide AppPreferences snapshot -> MUST keep Enabled=false!
                var (prefOk, _, prefSt) = orchService.UpdatePreferencesDetailed(staleServiceSnapshot.Preferences with { Theme = ThemePreference.Dark });
                Assert.True(prefOk);
                Assert.False(prefSt.Preferences.TaskbarBluetooth.Enabled);
                Assert.Equal(ThemePreference.Dark, prefSt.Preferences.Theme);

                // 5. Service GetFullState (polled by TrayOsd GuardianLoop) reports Enabled=false
                Assert.False(orchService.GetFullState().Preferences.TaskbarBluetooth.Enabled);
            }

            // 6. Restart: taskbar battery bar stays hidden while unrelated edits remain persisted
            using var orchRestarted = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false);
            var restarted = orchRestarted.GetFullState();
            Assert.False(restarted.Preferences.TaskbarBluetooth.Enabled);
            Assert.False(restarted.General.OsdEnabled);
            Assert.Equal(ThemePreference.Dark, restarted.Preferences.Theme);

            // 7. Explicit user re-enable later (with verified revision baseline) succeeds and persists
            var (reenableOk, _, reenabled) = orchRestarted.PatchPreferences(
                new AppPreferencesPatch
                {
                    TaskbarBluetooth = restarted.Preferences.TaskbarBluetooth with { Enabled = true },
                    ExpectedTaskbarBluetoothRevision = restarted.Preferences.TaskbarBluetoothRevision
                });
            Assert.True(reenableOk);
            Assert.True(reenabled.Preferences.TaskbarBluetooth.Enabled);
            Assert.True(ConsoleStateStore.Load(statePath).State!.Preferences.TaskbarBluetooth.Enabled);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P2-05: Single EC flag read failure (e.g. only TriggerByte / UsbSleepCharge fails)
    // MUST NOT report the whole group Available or display unknown state as "Off",
    // MUST preserve prior known value with UnavailableRetryable status, and recover on retry.
    // =========================================================================
    [Fact]
    public void P2_05_SingleEcFlagReadFailure_MarksItemRetryablePreservesKnownValueAndRecoversOnRetry()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p205-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            // Seed disk with UsbSleepChargeEnabled = true
            var persisted = new ConsoleFullState
            {
                General = new GeneralSettings
                {
                    WinKeyLocked = false,
                    UsbSleepChargeEnabled = true,
                    FnKeyLocked = false,
                    AcRecoveryEnabled = false,
                    TouchpadEnabled = true
                }
            };
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, persisted, allowEmptyAppBindingsOverwrite: true));

            // Simulated hardware has UsbSleepCharge ON (0x10), WinKey ON (0x01), FnLock ON (0x10), AcRecovery ON (0x08), Touchpad ON (0x08),
            // but ONLY TriggerByte (UsbSleepCharge) transiently fails to read!
            var ec = new SelectiveFailingEcTransport();
            ec.Memory[EcRegisterMap.StatusByte] = 0x01;
            ec.Memory[EcRegisterMap.TriggerByte] = 0x10;
            ec.Memory[EcRegisterMap.BiosOemByte] = 0x10;
            ec.Memory[EcRegisterMap.AcRecoveryEc] = 0x08;
            ec.Memory[EcRegisterMap.ApOemByte4] = 0x08;
            ec.FailingReadAddresses.Add(EcRegisterMap.TriggerByte);

            var uefi = new FakeUefiTransport { Available = false };

            // 1. Engine-level verification: TryReadEcFlags MUST return false; ReadEcFlagsDetailed MUST isolate ONLY UsbSleepCharge as null
            var engine = new GeneralDevicesEngine(ec, uefi);
            Assert.False(engine.TryReadEcFlags(out _, out _, out _, out _));

            var detailed = engine.ReadEcFlagsDetailed();
            Assert.Equal(true, detailed.WinKeyLocked);
            Assert.Null(detailed.UsbSleepChargeEnabled);
            Assert.Equal(true, detailed.FnKeyLocked);
            Assert.Equal(true, detailed.AcRecoveryEnabled);
            Assert.Equal(true, detailed.TouchpadEnabled);
            Assert.False(detailed.AllCoreFlagsRead);

            // 2. Orchestrator boot with partial EC read failure:
            //    - UsbSleepChargeEnabled stays true (NOT overwritten to false) AND UsbSleepChargeStatus is UnavailableRetryable
            //    - Other readable flags accurately reflect live hardware with Available status
            //    - Aggregate EcFlagsStatus is UnavailableRetryable so retry UI is surfaced
            using var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false);
            var bootGen = orch.GetFullState().General;

            Assert.True(bootGen.UsbSleepChargeEnabled);
            Assert.Equal(HardwareItemStatus.UnavailableRetryable, bootGen.UsbSleepChargeStatus);
            Assert.Equal(HardwareItemStatus.UnavailableRetryable, bootGen.EcFlagsStatus);

            Assert.True(bootGen.WinKeyLocked);
            Assert.Equal(HardwareItemStatus.Available, bootGen.WinKeyStatus);
            Assert.True(bootGen.FnKeyLocked);
            Assert.Equal(HardwareItemStatus.Available, bootGen.FnKeyStatus);
            Assert.True(bootGen.AcRecoveryEnabled);
            Assert.Equal(HardwareItemStatus.Available, bootGen.AcRecoveryStatus);
            Assert.True(bootGen.TouchpadEnabled);
            Assert.Equal(HardwareItemStatus.Available, bootGen.TouchpadStatus);

            // 3. Retry after transient EC read failure clears -> UsbSleepCharge becomes Available with real hardware value
            ec.FailingReadAddresses.Remove(EcRegisterMap.TriggerByte);
            var retried = orch.SyncFromHardware().General;
            Assert.True(retried.UsbSleepChargeEnabled);
            Assert.Equal(HardwareItemStatus.Available, retried.UsbSleepChargeStatus);
            Assert.Equal(HardwareItemStatus.Available, retried.EcFlagsStatus);

            // 4. Genuine hardware OFF (TriggerByte = 0x00) is clearly distinguished as UsbSleepChargeEnabled=false + Available
            ec.Memory[EcRegisterMap.TriggerByte] = 0x00;
            var genuineOff = orch.SyncFromHardware().General;
            Assert.False(genuineOff.UsbSleepChargeEnabled);
            Assert.Equal(HardwareItemStatus.Available, genuineOff.UsbSleepChargeStatus);
            Assert.Equal(HardwareItemStatus.Available, genuineOff.EcFlagsStatus);

            // 5. Cold boot with NO disk state + TriggerByte failure still distinguishes "unreadable" from "off"
            //    (also verified with enforceCompatibilityGate: true on a verified Mechrevo SMBIOS!)
            var gm6pq7x = new SmbiosIdentity("MECHREVO", "GM6PQ7X", "GM6PQ7X", "MECHREVO", "GM6PQ7X", "N.1.06MRO16");
            string emptyStatePath = Path.Combine(tmpDir, "empty-state.json");
            ec.FailingReadAddresses.Add(EcRegisterMap.TriggerByte);
            using var orchFresh = new HardwareOrchestrator(ec, uefi, emptyStatePath, enforceCompatibilityGate: true, smbiosOverride: gm6pq7x);
            var freshGen = orchFresh.GetFullState().General;
            Assert.Equal(HardwareItemStatus.UnavailableRetryable, freshGen.UsbSleepChargeStatus);
            Assert.Equal(HardwareItemStatus.UnavailableRetryable, freshGen.EcFlagsStatus);
            Assert.Equal(HardwareItemStatus.Available, freshGen.WinKeyStatus);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P1-02 · A: After Backend A revokes experimental consent, if the primary
    // state file is unreadable/locked (FileShare.None OR FileShare.Write|Delete),
    // stale Backend B MUST fail closed BEFORE writing EC and drop ExperimentalUnlocked.
    // =========================================================================
    [Theory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Write | FileShare.Delete)]
    public void P1_02A_RevokedConsent_PrimaryFileUnreadable_BlocksEcWriteBeforeHardwareAccess(FileShare lockShare)
    {
        var auroraGm6ar57c = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "JiguangX Series GM6AR57C",
            ProductName: "JiguangX Series GM6AR57C",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6AR57C",
            BiosVersion: "N.1.04MRO04");

        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 25;
        ec.Memory[EcRegisterMap.TriggerByte] = 0x00; // USB sleep charge bit 0x10 initially 0
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x01 }, RawSize = 180 };
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p102a-{Guid.NewGuid():N}");
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            using var orchA = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);

            // 1. A unlocks (rev 1); B starts and confirms unlocked
            var (unlockOk, _, _) = orchA.SetExperimentalCompatibility(true);
            Assert.True(unlockOk);

            using var orchB = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);
            var bBefore = orchB.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, bBefore.Capabilities.CompatibilityTier);
            Assert.Equal(1, bBefore.Preferences.ExperimentalConsentRevision);

            // 2. A revokes (rev 2, empty FP); B does NOT refresh
            var (revokeOk, _, revokedA) = orchA.SetExperimentalCompatibility(false);
            Assert.True(revokeOk);
            Assert.Equal(2, revokedA.Preferences.ExperimentalConsentRevision);
            Assert.Equal("", revokedA.Preferences.ExperimentalCompatibilityFingerprint);

            // 3. Hold primary state file without read sharing; B attempts EC write (USB sleep charge)
            using (var locker = new FileStream(statePath, FileMode.Open, FileAccess.Write, lockShare))
            {
                var (patchOk, patchMsg, patchState) = orchB.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true });
                Assert.False(patchOk);
                Assert.DoesNotContain("仅本次已生效", patchMsg);
                Assert.Contains("试验性兼容授权", patchMsg);
                Assert.Equal((byte)0x00, (byte)(ec.Memory[EcRegisterMap.TriggerByte] & 0x10));
                Assert.NotEqual(HardwareCompatibilityTier.ExperimentalUnlocked, patchState.Capabilities.CompatibilityTier);
                Assert.False(patchState.Capabilities.IsHardwareCompatible);
            }

            // 4. Primary file remains version 2, empty fingerprint
            var diskAfter = ConsoleStateStore.TryReadPrimarySnapshotLocked(statePath);
            Assert.NotNull(diskAfter);
            Assert.Equal(2, diskAfter!.Preferences.ExperimentalConsentRevision);
            Assert.Equal("", diskAfter.Preferences.ExperimentalCompatibilityFingerprint);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P1-02 · B: Even if .bak was locked during revocation and primary later
    // corrupts, recovering ordinary settings from .bak / .pre-upgrade.bak MUST
    // NEVER re-enable ExperimentalUnlocked!
    // =========================================================================
    [Fact]
    public void P1_02B_RevokedConsentWithLockedBackup_CorruptPrimaryRecoveryStaysLocked()
    {
        var auroraGm6ar57c = new SmbiosIdentity(
            SystemManufacturer: "MECHREVO",
            SystemModel: "JiguangX Series GM6AR57C",
            ProductName: "JiguangX Series GM6AR57C",
            BaseBoardManufacturer: "MECHREVO",
            BaseBoardProduct: "GM6AR57C",
            BiosVersion: "N.1.04MRO04");

        var ec = new FakeEcTransport();
        ec.Memory[EcRegisterMap.ProjectId] = 25;
        var uefi = new FakeUefiTransport { Data = new UniwillNvramStruct { OemDisplayMode = 0x01 }, RawSize = 180 };
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p102b-{Guid.NewGuid():N}");
        string statePath = Path.Combine(tmpDir, "console-state.json");
        string bakPath = ConsoleStateStore.GetBackupPath(statePath);
        string preUpgradeBakPath = ConsoleStateStore.GetPreUpgradeBackupPath(statePath);

        try
        {
            using (var orch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c))
            {
                // Save an ordinary preference BEFORE unlock so .bak carries both Theme=Dark and rev 1 unlocked
                var (themeOk, _, _) = orch.PatchPreferences(new AppPreferencesPatch { Theme = ThemePreference.Dark });
                Assert.True(themeOk);
                var (unlockOk, _, unlocked) = orch.SetExperimentalCompatibility(true);
                Assert.True(unlockOk);
                Assert.Equal(1, unlocked.Preferences.ExperimentalConsentRevision);
                Assert.True(File.Exists(bakPath));

                // Keep a pre-upgrade copy carrying rev 1 unlocked as well
                File.Copy(bakPath, preUpgradeBakPath, overwrite: true);

                // Hold .bak read-only to prevent overwrite while revoking
                using (var bakLock = new FileStream(bakPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var (revokeOk, _, revoked) = orch.SetExperimentalCompatibility(false);
                    Assert.True(revokeOk);
                    Assert.Equal(2, revoked.Preferences.ExperimentalConsentRevision);
                    Assert.Equal("", revoked.Preferences.ExperimentalCompatibilityFingerprint);
                }

                // Confirm primary is rev 2, empty FP, then corrupt primary JSON
                var primaryBeforeCorrupt = ConsoleStateStore.TryReadPrimarySnapshotLocked(statePath);
                Assert.NotNull(primaryBeforeCorrupt);
                Assert.Equal(2, primaryBeforeCorrupt!.Preferences.ExperimentalConsentRevision);
                Assert.Equal("", primaryBeforeCorrupt.Preferences.ExperimentalCompatibilityFingerprint);
            }

            File.WriteAllText(statePath, "{ bad primary");

            // Recreate backend triggering .bak recovery -> ordinary settings recover, consent MUST stay locked!
            using (var recoveredOrch = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c))
            {
                var st = recoveredOrch.GetFullState();
                Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, st.Capabilities.CompatibilityTier);
                Assert.False(st.Capabilities.IsHardwareCompatible);
                Assert.Equal("", st.Preferences.ExperimentalCompatibilityFingerprint);
                Assert.True(st.Preferences.ExperimentalConsentRevision >= 2);
                Assert.Equal(ThemePreference.Dark, st.Preferences.Theme);
            }

            // Delete .bak and corrupt primary again so .pre-upgrade.bak recovery runs -> MUST STILL stay locked!
            File.Delete(bakPath);
            File.WriteAllText(statePath, "{ bad primary 2");
            using var preUpgradeRecovered = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: true, smbiosOverride: auroraGm6ar57c);
            var preSt = preUpgradeRecovered.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, preSt.Capabilities.CompatibilityTier);
            Assert.False(preSt.Capabilities.IsHardwareCompatible);
            Assert.Equal("", preSt.Preferences.ExperimentalCompatibilityFingerprint);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P2-03 (Dual Backends): Two separate HardwareOrchestrator instances sharing
    // one config file submitting single-field GeneralSettingsPatch sequentially
    // MUST preserve both edits on disk and after restart.
    // =========================================================================
    [Fact]
    public void P2_03_TwoSeparateBackends_SingleFieldGeneralPatches_PreserveBothFields()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p203-dual-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            var initial = new ConsoleFullState
            {
                General = new GeneralSettings { KeyboardSleepMinutes = 0, OsdEnabled = true }
            };
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, initial, allowEmptyAppBindingsOverwrite: true));

            var ec = new FakeEcTransport();
            var uefi = new FakeUefiTransport();
            using (var orchA = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false))
            using (var orchB = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false))
            {
                var initB = orchB.GetFullState().General;
                Assert.Equal(0, initB.KeyboardSleepMinutes);
                Assert.True(initB.OsdEnabled);

                // A sets KeyboardSleepMinutes=5 only
                var (okA, _, _) = orchA.PatchGeneral(new GeneralSettingsPatch { KeyboardSleepMinutes = 5 });
                Assert.True(okA);
                Assert.Equal(5, ConsoleStateStore.Load(statePath).State!.General.KeyboardSleepMinutes);

                // B (still holding stale KeyboardSleepMinutes=0) sets OsdEnabled=false only
                var (okB, _, stB) = orchB.PatchGeneral(new GeneralSettingsPatch { OsdEnabled = false });
                Assert.True(okB);
                Assert.False(stB.General.OsdEnabled);
                Assert.Equal(5, stB.General.KeyboardSleepMinutes);
            }

            // Disk and freshly reconstructed backend C MUST have both edits!
            var disk = ConsoleStateStore.Load(statePath).State!;
            Assert.Equal(5, disk.General.KeyboardSleepMinutes);
            Assert.False(disk.General.OsdEnabled);

            using var orchC = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false);
            var stC = orchC.GetFullState().General;
            Assert.Equal(5, stC.KeyboardSleepMinutes);
            Assert.False(stC.OsdEnabled);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // P2-04 (Stale Page Style Edit): After TrayOsd hides taskbar widget offline,
    // a stale page changing Style ONLY (via legacy full snapshot OR field-level
    // TaskbarBluetoothPatch) MUST keep Enabled=false!
    // =========================================================================
    [Fact]
    public void P2_04_StalePageStyleEdit_DoesNotReEnableOfflineHiddenTaskbarWidget()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"mc-p204-style-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string statePath = Path.Combine(tmpDir, "console-state.json");

        try
        {
            var initialWidget = new TaskbarBluetoothSettings
            {
                Enabled = true,
                Style = TaskbarBluetoothBatteryStyle.RingInside
            };
            var initial = new ConsoleFullState
            {
                Preferences = new AppPreferences
                {
                    TaskbarBluetooth = initialWidget,
                    TaskbarBluetoothRevision = 0
                }
            };
            Assert.True(ConsoleStateStore.SaveAtomic(statePath, initial, allowEmptyAppBindingsOverwrite: true));

            var ec = new FakeEcTransport();
            var uefi = new FakeUefiTransport();
            using var orchService = new HardwareOrchestrator(ec, uefi, statePath, enforceCompatibilityGate: false);

            // 1. Service reads initial state; stale page keeps old snapshot (Enabled=true, Style=RingInside, Rev=0)
            var initialState = orchService.GetFullState();
            var oldWidget = initialState.Preferences.TaskbarBluetooth;
            Assert.True(oldWidget.Enabled);
            Assert.Equal(TaskbarBluetoothBatteryStyle.RingInside, oldWidget.Style);
            Assert.Equal(0, initialState.Preferences.TaskbarBluetoothRevision);

            // 2. TrayOsd hides widget offline directly on disk -> Enabled=false, Rev=1
            Assert.True(ConsoleStateStore.TryUpdateAtomic(
                statePath,
                existing => existing with
                {
                    Preferences = (existing.Preferences ?? new AppPreferences()) with
                    {
                        TaskbarBluetooth = (existing.Preferences?.TaskbarBluetooth ?? new TaskbarBluetoothSettings()) with { Enabled = false }
                    }
                }));
            var afterHide = ConsoleStateStore.Load(statePath).State!;
            Assert.False(afterHide.Preferences.TaskbarBluetooth.Enabled);
            Assert.Equal(1, afterHide.Preferences.TaskbarBluetoothRevision);

            // 3. Stale page sending unversioned legacy full-object AppPreferencesPatch.TaskbarBluetooth ->
            //    MUST reject conflict, keep Enabled=false, and NEVER bump TaskbarBluetoothRevision!
            var (legacyOk, legacyMsg, legacySt) = orchService.PatchPreferences(new AppPreferencesPatch
            {
                TaskbarBluetooth = oldWidget with { Style = TaskbarBluetoothBatteryStyle.CompactBar }
            });
            Assert.False(legacyOk);
            Assert.Contains("刷新", legacyMsg);
            Assert.Equal(TaskbarBluetoothBatteryStyle.RingInside, legacySt.Preferences.TaskbarBluetooth.Style);
            Assert.False(legacySt.Preferences.TaskbarBluetooth.Enabled);
            Assert.Equal(1, legacySt.Preferences.TaskbarBluetoothRevision);

            var diskAfterLegacy = ConsoleStateStore.Load(statePath).State!;
            Assert.Equal(TaskbarBluetoothBatteryStyle.RingInside, diskAfterLegacy.Preferences.TaskbarBluetooth.Style);
            Assert.False(diskAfterLegacy.Preferences.TaskbarBluetooth.Enabled);
            Assert.Equal(1, diskAfterLegacy.Preferences.TaskbarBluetoothRevision);

            // 4. Stale page using field-level TaskbarBluetoothPatch (even after service already polled) ->
            //    updates ONLY Style to Percentage while keeping Enabled=false and advancing revision once (1 -> 2)!
            _ = orchService.GetFullState();
            var (patchOk, _, patchSt) = orchService.PatchPreferences(new AppPreferencesPatch
            {
                TaskbarBluetoothPatch = new TaskbarBluetoothSettingsPatch { Style = TaskbarBluetoothBatteryStyle.Percentage }
            });
            Assert.True(patchOk);
            Assert.Equal(TaskbarBluetoothBatteryStyle.Percentage, patchSt.Preferences.TaskbarBluetooth.Style);
            Assert.False(patchSt.Preferences.TaskbarBluetooth.Enabled);
            Assert.Equal(2, patchSt.Preferences.TaskbarBluetoothRevision);

            // 5. Explicit stale ExpectedTaskbarBluetoothRevision (0 < 2) MUST be rejected and keep Enabled=false!
            var (staleRevOk, staleRevMsg, staleRevSt) = orchService.PatchPreferences(new AppPreferencesPatch
            {
                TaskbarBluetooth = oldWidget with { Style = TaskbarBluetoothBatteryStyle.SolidBatteryInside },
                ExpectedTaskbarBluetoothRevision = 0
            });
            Assert.False(staleRevOk);
            Assert.Contains("刷新", staleRevMsg);
            Assert.False(staleRevSt.Preferences.TaskbarBluetooth.Enabled);
            Assert.Equal(TaskbarBluetoothBatteryStyle.Percentage, ConsoleStateStore.Load(statePath).State!.Preferences.TaskbarBluetooth.Style);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
