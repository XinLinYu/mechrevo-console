using System.Runtime.InteropServices;
using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

// Extended regression matrix covering every D01..D07 verification case (A/B/C) on temporary files and fake transports.
public sealed class V134ExtendedAcceptanceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mc-v134-ext-").FullName;
    private string StatePath => Path.Combine(_dir, "console-state.json");

    private static readonly SmbiosIdentity Aurora = new(
        "MECHREVO", "JiguangX Series GM6AR57C", "JiguangX Series GM6AR57C",
        "MECHREVO", "GM6AR57C", "N.1.04MRO04");

    private static readonly SmbiosIdentity VerifiedGm6pq7x = new(
        "MECHREVO", "GM6PQ7X", "GM6PQ7X",
        "MECHREVO", "GM6PQ7X", "N.1.06MRO16");

    private void Seed(ConsoleFullState? custom = null) =>
        Assert.True(ConsoleStateStore.SaveAtomic(StatePath, custom ?? new ConsoleFullState
        {
            General = new GeneralSettings { OsdEnabled = true, KeyboardSleepMinutes = 0 },
            Preferences = new AppPreferences
            {
                Theme = ThemePreference.Dark,
                AutoRestoreOnCrashEnabled = false,
                TaskbarBluetooth = new TaskbarBluetoothSettings
                {
                    Enabled = true,
                    Style = TaskbarBluetoothBatteryStyle.RingInside
                }
            }
        }, allowEmptyAppBindingsOverwrite: true));

    private static FakeEcTransport NewEc() => new()
    {
        Memory =
        {
            [EcRegisterMap.ProjectId] = 25,
            [EcRegisterMap.ApOemByte] = 0x81,
            [EcRegisterMap.TriggerByte] = 0x00,
            [EcRegisterMap.StatusByte] = 0x00,
            [EcRegisterMap.FanModeControl] = 0x00,
            [EcRegisterMap.AcRecoveryEc] = 0x00,
            [EcRegisterMap.ApOemByte5] = 0x00,
            [EcRegisterMap.ApOemByte6] = 0x00,
            [EcRegisterMap.KbPowerAndBright] = 0x40
        }
    };

    private static UniwillNvramStruct ValidNvram(byte projectId = 25, byte muxCode = 0x01) => new()
    {
        OemBoardSsid = 0x1D051558u,
        SupportByte = 0x03A5,
        ProjectID = projectId,
        APVersionCheck = 25,
        OemDisplayMode = muxCode,
        RGBKeyboard1A = new byte[8],
        RGBKeyboard08 = new byte[8],
        SmartLightbar1A = new byte[8],
        SmartLightbar08 = new byte[8],
        Reserved = new byte[76]
    };

    private HardwareOrchestrator Open(
        IEcTransport ec,
        IUefiTransport? uefi = null,
        bool gate = true,
        SmbiosIdentity? smbios = null,
        Func<(int DefaultTgpWatts, int MaxTgpWatts)>? gpuBoundsProvider = null) =>
        new(
            ec,
            uefi ?? new FakeUefiTransport { Data = ValidNvram(), RawSize = 180 },
            StatePath,
            enforceCompatibilityGate: gate,
            smbiosOverride: smbios ?? Aurora,
            livePowerSourceProvider: () => LivePowerSourceState.AcOnline,
            whisperModeDriverOverride: (_, _, _) => true,
            gpuPowerBoundsProvider: gpuBoundsProvider);

    // =========================================================================
    // D01-A (Reverse order): Revoke acquires lock FIRST -> subsequent writer sees revocation and performs 0 writes.
    // =========================================================================
    [Fact]
    public void D01A_RevokeFirstBlocksQueuedWriterWithZeroHardwareWrites()
    {
        Seed();
        var ec = new WriteTrackingEcTransport(NewEc());
        using var control = Open(ec, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);
        using var writer = Open(ec, gate: true);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, writer.GetFullState().Capabilities.CompatibilityTier);

        ec.ResetWrites();
        var revoked = control.SetExperimentalCompatibility(false);
        Assert.True(revoked.Success);
        Assert.Equal(2, revoked.State.Preferences.ExperimentalConsentRevision);

        var writeAttempt = writer.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true });
        Assert.False(writeAttempt.Success);
        Assert.Equal(0, ec.WriteCount);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, writeAttempt.State.Capabilities.CompatibilityTier);
    }

    // =========================================================================
    // D01-B: Primary unreadable under FileShare.None AND FileShare.Write|Delete -> 0 experimental writes;
    // unlocking recovers confirmed unlock without re-consent.
    // =========================================================================
    [Theory]
    [InlineData(FileShare.None)]
    [InlineData(FileShare.Write | FileShare.Delete)]
    public void D01B_PrimaryUnreadableBlocksExperimentalWritesAndRecoversWhenUnlocked(FileShare share)
    {
        Seed();
        var ec = new WriteTrackingEcTransport(NewEc());
        using var control = Open(ec, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);
        using var writer = Open(ec, gate: true);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, writer.GetFullState().Capabilities.CompatibilityTier);

        ec.ResetWrites();
        using (var held = File.Open(StatePath, FileMode.Open, FileAccess.Write, share))
        {
            Assert.False(writer.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true }).Success);
            Assert.False(writer.SetOperatingMode(OperatingMode.Turbo).Success);
            Assert.False(writer.SetFanBoost(true).Success);
            Assert.Equal(0, ec.WriteCount);
        }

        var resumed = writer.GetFullState();
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, resumed.Capabilities.CompatibilityTier);
        Assert.Equal(1, resumed.Preferences.ExperimentalConsentRevision);
        Assert.True(writer.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true }).Success);
        Assert.True(ec.WriteCount > 0);
    }

    // =========================================================================
    // D01-C: Non-general entrypoints (Performance, FanBoost, MUX, Lighting, Battery, TempSleep, ScanCode)
    // emit 0 writes after revocation; Verified machine continues working normally without experimental gate.
    // =========================================================================
    [Fact]
    public void D01C_AllSideEffectEntrypointsRespectRevocationAndVerifiedMachineUnaffected()
    {
        Seed();
        var ec = new WriteTrackingEcTransport(NewEc());
        var uefi = new FakeUefiTransport { Data = ValidNvram(projectId: 25, muxCode: 0x01), RawSize = 180 };
        using var control = Open(ec, uefi, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);
        using var stale = Open(ec, uefi, gate: true);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, stale.GetFullState().Capabilities.CompatibilityTier);

        Assert.True(control.SetExperimentalCompatibility(false).Success);
        ec.ResetWrites();
        byte muxBefore = uefi.Data.OemDisplayMode;

        Assert.False(stale.SetOperatingMode(OperatingMode.Turbo).Success);
        Assert.False(stale.SetFanBoost(true).Success);
        Assert.False(stale.UpdatePerformanceDetailed(stale.GetFullState().Performance with { CpuPl1Watts = 90 }).Success);
        Assert.False(stale.SetMuxModeDetailed(MuxDisplayMode.DiscreteOnly).Success);
        Assert.False(stale.UpdateLightingDetailed(new KeyboardLightingSettings { PowerOn = false }).Success);
        Assert.False(stale.UpdateBattery(new BatterySettings { HealthMode = BatteryHealthMode.Healthy60, ChargeUpLimitPercent = 60, ChargeDownLimitPercent = 50 }).Success);
        stale.SetKeyboardTempSleep(true);
        stale.HandleScanCode(176);
        stale.HandleScanCode(195);

        Assert.Equal(0, ec.WriteCount);
        Assert.Equal(muxBefore, uefi.Data.OemDisplayMode);

        // Verified machine (GM6PQ7X) does NOT use experimental consent gate and writes normally!
        var verifiedEc = new WriteTrackingEcTransport(NewEc());
        using var verifiedOrch = Open(verifiedEc, gate: true, smbios: VerifiedGm6pq7x);
        Assert.Equal(HardwareCompatibilityTier.Verified, verifiedOrch.GetFullState().Capabilities.CompatibilityTier);
        var usbRes = verifiedOrch.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true });
        Assert.True(usbRes.Success);
        Assert.True(verifiedEc.WriteCount > 0);
        Assert.True(verifiedOrch.SetOperatingMode(OperatingMode.Turbo).Success);
    }

    // =========================================================================
    // D02-A: Rolling .bak AND .pre-upgrade.bak recovery after 1->2->3->4 restores ordinary settings
    // while keeping stale B and fresh backend locked and preserving authoritative revocation revision.
    // =========================================================================
    [Fact]
    public void D02A_RollingBackupRecoveryPreservesOrdinarySettingsAndNeverRevertsRevocation()
    {
        Seed();
        var ec = new WriteTrackingEcTransport(NewEc());
        using var control = Open(ec, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);  // rev 1
        Assert.True(control.SetExperimentalCompatibility(false).Success); // rev 2
        Assert.True(control.PatchPreferences(new AppPreferencesPatch { Theme = ThemePreference.Light }).Success);
        Assert.True(control.SetExperimentalCompatibility(true).Success);  // rev 3 (syncs Theme=Light + rev 3 into .bak)

        using var staleB = Open(ec, gate: true);
        Assert.Equal(3, staleB.GetFullState().Preferences.ExperimentalConsentRevision);

        // Hold .bak so it retains rev 3 unlocked + Theme=Light when control revokes at rev 4
        using (var held = File.Open(ConsoleStateStore.GetBackupPath(StatePath), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var revoked = control.SetExperimentalCompatibility(false);
            Assert.True(revoked.Success);
            Assert.Equal(4, revoked.State.Preferences.ExperimentalConsentRevision);
        }

        // Corrupt primary so ConsoleStateStore.Load recovers from rolling .bak
        File.WriteAllText(StatePath, "{ corrupt primary");
        var load = ConsoleStateStore.Load(StatePath);
        Assert.Equal(ConsoleStateLoadOutcome.RecoveredFromBackup, load.Outcome);
        Assert.EndsWith(".bak", load.Detail);
        Assert.Equal(ThemePreference.Light, load.State!.Preferences.Theme);
        Assert.Empty(load.State.Preferences.ExperimentalCompatibilityFingerprint);

        ec.ResetWrites();
        var staleAttempt = staleB.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true });
        Assert.False(staleAttempt.Success);
        Assert.Equal(0, ec.WriteCount);

        using var freshBackend = Open(ec, gate: true);
        var freshState = freshBackend.GetFullState();
        Assert.Equal(ThemePreference.Light, freshState.Preferences.Theme);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, freshState.Capabilities.CompatibilityTier);
        Assert.Equal(4, freshState.Preferences.ExperimentalConsentRevision);
        Assert.False(freshBackend.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true }).Success);
        Assert.Equal(0, ec.WriteCount);
    }

    // =========================================================================
    // D02-B: Missing, corrupt, or locked authoritative consent file (with valid AND invalid primary config)
    // NEVER unlocks from old memory, primary JSON mirror, or backups; ordinary config readability stays independent.
    // =========================================================================
    [Theory]
    [InlineData("missing", true)]
    [InlineData("missing", false)]
    [InlineData("corrupt", true)]
    [InlineData("corrupt", false)]
    [InlineData("locked", true)]
    [InlineData("locked", false)]
    public void D02B_AuthoritativeConsentMissingCorruptOrLockedFailsClosedIndependentlyOfPrimary(
        string consentFault,
        bool primaryValid)
    {
        Seed();
        var ec = new WriteTrackingEcTransport(NewEc());
        using var control = Open(ec, gate: true);
        Assert.True(control.SetExperimentalCompatibility(true).Success);
        Assert.True(control.PatchPreferences(new AppPreferencesPatch { Theme = ThemePreference.Dark }).Success);

        using var running = Open(ec, gate: true);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, running.GetFullState().Capabilities.CompatibilityTier);

        string consentPath = ConsoleStateStore.GetExperimentalConsentPath(StatePath);
        Assert.True(File.Exists(consentPath));

        if (!primaryValid)
            File.WriteAllText(StatePath, "{ invalid primary");

        FileStream? consentLocker = null;
        try
        {
            if (consentFault == "missing")
                File.Delete(consentPath);
            if (consentFault == "corrupt")
                File.WriteAllText(consentPath, "{ bad consent json");
            if (consentFault == "locked")
                consentLocker = File.Open(consentPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            ec.ResetWrites();
            var runningAttempt = running.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true });
            Assert.False(runningAttempt.Success);
            Assert.Equal(0, ec.WriteCount);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, runningAttempt.State.Capabilities.CompatibilityTier);

            using var fresh = Open(ec, gate: true);
            var freshState = fresh.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, freshState.Capabilities.CompatibilityTier);
            Assert.False(freshState.Capabilities.IsHardwareCompatible);
            // Ordinary preference (Theme=Dark) still loads from valid primary OR recovers from .bak!
            Assert.Equal(ThemePreference.Dark, freshState.Preferences.Theme);
            Assert.False(fresh.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true }).Success);
            Assert.Equal(0, ec.WriteCount);
        }
        finally
        {
            consentLocker?.Dispose();
        }

        // For temporary lock (not deleted/corrupted), releasing lock restores valid consent without re-prompting!
        if (consentFault == "locked")
        {
            var recovered = running.GetFullState();
            Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, recovered.Capabilities.CompatibilityTier);
        }
    }

    // =========================================================================
    // D02-C: Reconnect/Sync only refreshes (never auto-unlocks revoked service); explicit re-consent
    // aligns both instances A and B to the new revision.
    // =========================================================================
    [Fact]
    public void D02C_RefreshNeverAutoUnlocksAndExplicitReconsentSynchronizesBothInstances()
    {
        Seed();
        var ec = NewEc();
        using var a = Open(ec, gate: true);
        using var b = Open(ec, gate: true);

        Assert.True(a.SetExperimentalCompatibility(true).Success);  // rev 1
        Assert.True(a.SetExperimentalCompatibility(false).Success); // rev 2
        Assert.True(a.SetExperimentalCompatibility(true).Success);  // rev 3
        Assert.Equal(3, b.GetFullState().Preferences.ExperimentalConsentRevision);

        Assert.True(a.SetExperimentalCompatibility(false).Success); // rev 4
        var refreshedB = b.SyncFromHardware();
        Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, refreshedB.Capabilities.CompatibilityTier);
        Assert.Equal(4, refreshedB.Preferences.ExperimentalConsentRevision);

        var regranted = b.SetExperimentalCompatibility(true);       // rev 5
        Assert.True(regranted.Success);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, regranted.State.Capabilities.CompatibilityTier);
        Assert.Equal(5, regranted.State.Preferences.ExperimentalConsentRevision);

        var syncedA = a.GetFullState();
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, syncedA.Capabilities.CompatibilityTier);
        Assert.Equal(5, syncedA.Preferences.ExperimentalConsentRevision);
    }

    // =========================================================================
    // D02-D: Upgrade / unavailable authoritative consent with stale primary mirror fingerprint:
    // ordinary settings MUST save cleanly without flipping experimental mode back to authorized
    // or entering RunBootGuardrails hardware recovery writes (even when OverClockRecoveryFlag == 1).
    // =========================================================================
    [Theory]
    [InlineData("upgrade_missing")]
    [InlineData("corrupt")]
    [InlineData("locked")]
    public void D02D_StalePrimaryMirrorWithUnavailableConsent_SavesOrdinaryPrefsWithoutUnlockOrBootRecovery(string consentFault)
    {
        var ec = new WriteTrackingEcTransport(NewEc());
        var recoveryNvram = ValidNvram() with { OverClockRecoveryFlag = 1 };
        var uefi = new FakeUefiTransport { Data = recoveryNvram, RawSize = 180 };

        // Obtain the real hardware fingerprint for Aurora and simulate an unlocked config
        Seed(new ConsoleFullState
        {
            General = new GeneralSettings { OsdEnabled = true, KeyboardSleepMinutes = 0 },
            Preferences = new AppPreferences
            {
                Theme = ThemePreference.Dark,
                AutoRestoreOnCrashEnabled = true
            }
        });

        string consentPath = ConsoleStateStore.GetExperimentalConsentPath(StatePath);
        string staleMirrorFp;
        using (var setupOrch = Open(ec, uefi: new FakeUefiTransport { Data = ValidNvram(), RawSize = 180 }, gate: true))
        {
            var unlocked = setupOrch.SetExperimentalCompatibility(true);
            Assert.True(unlocked.Success);
            staleMirrorFp = unlocked.State.Preferences.ExperimentalCompatibilityFingerprint;
            Assert.NotEmpty(staleMirrorFp);
        }

        // Verify primary JSON holds the stale mirror fingerprint + AutoRestoreOnCrashEnabled=true
        var diskBefore = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!;
        Assert.Equal(staleMirrorFp, diskBefore.Preferences.ExperimentalCompatibilityFingerprint);
        Assert.True(diskBefore.Preferences.AutoRestoreOnCrashEnabled);

        using var runningOrch = Open(ec, uefi, gate: true);
        Assert.Equal(HardwareCompatibilityTier.ExperimentalUnlocked, runningOrch.GetFullState().Capabilities.CompatibilityTier);
        // Re-arm BIOS OverClockRecoveryFlag=1 after initial authorized boot check
        uefi.Data = uefi.Data with { OverClockRecoveryFlag = 1 };

        FileStream? consentLocker = null;
        try
        {
            if (consentFault == "upgrade_missing")
                File.Delete(consentPath);
            if (consentFault == "corrupt")
                File.WriteAllText(consentPath, "{ bad consent");
            if (consentFault == "locked")
                consentLocker = File.Open(consentPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            // 1. Fresh post-upgrade / post-fault instance with stale mirror in console-state.json
            ec.ResetWrites();
            using (var upgradedOrch = Open(ec, uefi, gate: true))
            {
                var initState = upgradedOrch.GetFullState();
                Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, initState.Capabilities.CompatibilityTier);
                Assert.False(initState.Capabilities.IsHardwareCompatible);
                Assert.Equal("", initState.Preferences.ExperimentalCompatibilityFingerprint);
                Assert.Equal(0, ec.WriteCount);
                Assert.Equal((byte)1, uefi.Data.OverClockRecoveryFlag);

                // Saving ordinary preference (Theme=Light) succeeds, MUST NOT unlock or run boot recovery!
                var themeSave = upgradedOrch.PatchPreferences(new AppPreferencesPatch { Theme = ThemePreference.Light });
                Assert.True(themeSave.Success, themeSave.Message);
                Assert.Equal(ThemePreference.Light, themeSave.State.Preferences.Theme);
                Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, themeSave.State.Capabilities.CompatibilityTier);
                Assert.False(themeSave.State.Capabilities.IsHardwareCompatible);
                Assert.Equal("", themeSave.State.Preferences.ExperimentalCompatibilityFingerprint);
                Assert.Equal(0, ec.WriteCount);
                Assert.Equal((byte)1, uefi.Data.OverClockRecoveryFlag);

                // Saving ordinary startup mode & app bindings also succeeds without unlocking!
                var startupSave = upgradedOrch.SetStartupModeDetailed(applyOnBoot: true, OperatingMode.Office);
                Assert.True(startupSave.Success, startupSave.Message);
                Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, startupSave.State.Capabilities.CompatibilityTier);
                Assert.False(startupSave.State.Capabilities.IsHardwareCompatible);
                Assert.Equal(0, ec.WriteCount);
                Assert.Equal((byte)1, uefi.Data.OverClockRecoveryFlag);

                // Hardware writes remain strictly blocked!
                Assert.False(upgradedOrch.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = true }).Success);
                Assert.False(upgradedOrch.SetOperatingMode(OperatingMode.Turbo).Success);
                Assert.Equal(0, ec.WriteCount);
            }

            // 2. Previously unlocked running instance saving an ordinary preference also drops lock and writes 0 hardware!
            var runningThemeSave = runningOrch.PatchPreferences(new AppPreferencesPatch { Theme = ThemePreference.System });
            Assert.True(runningThemeSave.Success, runningThemeSave.Message);
            Assert.Equal(ThemePreference.System, runningThemeSave.State.Preferences.Theme);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, runningThemeSave.State.Capabilities.CompatibilityTier);
            Assert.False(runningThemeSave.State.Capabilities.IsHardwareCompatible);
            Assert.Equal("", runningThemeSave.State.Preferences.ExperimentalCompatibilityFingerprint);
            Assert.Equal(0, ec.WriteCount);
            Assert.Equal((byte)1, uefi.Data.OverClockRecoveryFlag);

            var persistedAfter = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!;
            Assert.Equal(ThemePreference.System, persistedAfter.Preferences.Theme);
            Assert.True(persistedAfter.Takeover.ApplyStartupModeOnBoot);
            Assert.Equal(OperatingMode.Office, persistedAfter.Takeover.ConfiguredStartupMode);
        }
        finally
        {
            consentLocker?.Dispose();
        }
    }

    // =========================================================================
    // D03-A/B/C: Conflicting OEM/driver GPU bounds block EC 1859..1862 across presets AND full orchestrator
    // updates even with pre-saved high GPU values on disk; missing/invalid SmartAPC stays blocked;
    // valid OEM 70W/20W/15W works with driver 115W and with driver bounds missing (0,0).
    // =========================================================================
    [Fact]
    public void D03_FullMatrix_ConflictMissingAndValidGpuPowerProfiles()
    {
        var gpuRegs = new[]
        {
            EcRegisterMap.GpuCtgpDbCtrl,
            EcRegisterMap.GpuCtgpDelta,
            EcRegisterMap.GpuDbTotalPower,
            EcRegisterMap.GpuDbMaxBoost
        };

        // D03-A: OEM 120 W vs driver 115 W — pre-saved high GPU values on disk + UpdatePerformanceDetailed + SetOperatingMode
        var conflictingApc = new SmartApcTableData(120, 145, 174, 0, 20, 15, 87, 120, 45);
        Seed(new ConsoleFullState
        {
            Performance = PerformanceEngine.CreatePreset(OperatingMode.Turbo) with
            {
                GpuBaseTgpWatts = 120,
                GpuMaxTgpWatts = 140,
                GpuConfigurableTgpWatts = 125,
                GpuDynamicBoostWatts = 15
            },
            Preferences = new AppPreferences { AutoRestoreOnCrashEnabled = false }
        });
        var conflictEc = new SmartApcEcTransport(NewEc(), conflictingApc);
        using (var orch = Open(conflictEc, gate: false, gpuBoundsProvider: () => (50, 115)))
        {
            var modeRes = orch.SetOperatingMode(OperatingMode.Turbo);
            Assert.True(modeRes.Success);
            Assert.Equal(0, modeRes.State.Performance.GpuMaxTgpWatts);
            Assert.All(gpuRegs, r => Assert.False(conflictEc.Inner.Memory.ContainsKey(r)));
            // CPU registers still written!
            Assert.True(conflictEc.Inner.Memory.ContainsKey(EcRegisterMap.Pl1Setting));

            var updateRes = orch.UpdatePerformanceDetailed(modeRes.State.Performance with
            {
                Mode = OperatingMode.Custom,
                CpuPl1Watts = 95,
                CpuPl2Watts = 115,
                GpuBaseTgpWatts = 120,
                GpuMaxTgpWatts = 140,
                GpuConfigurableTgpWatts = 125,
                GpuDynamicBoostWatts = 15
            });
            Assert.True(updateRes.Success);
            Assert.Equal(0, updateRes.State.Performance.GpuBaseTgpWatts);
            Assert.Equal(0, updateRes.State.Performance.GpuMaxTgpWatts);
            Assert.Equal((byte)95, conflictEc.Inner.Memory[EcRegisterMap.Pl1Setting]);
            Assert.All(gpuRegs, r => Assert.False(conflictEc.Inner.Memory.ContainsKey(r)));
        }

        // D03-B: Missing or invalid SmartAPC with driver (50, 115) -> 0 GPU writes, never fabricates 25W DB
        var invalidApc = new SmartApcTableData(0xFF, 0xFF, 0xFF, 0, 20, 15, 87, 0xFF, 45);
        Assert.False(invalidApc.IsValid);
        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (50, 115), null));
        Assert.Equal((0, 0, 0, 0), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (50, 115), invalidApc));

        // D03-C: Valid OEM 70W base, 20W cTGP range, 15W DB with driver 115W AND with missing driver (0,0)
        var validApc = new SmartApcTableData(110, 140, 174, 0, 20, 15, 87, 70, 45);
        Assert.True(validApc.IsValid);
        Assert.Equal((70, 105, 90, 15), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (50, 115), validApc));
        Assert.Equal((70, 105, 90, 15), PerformanceEngine.ComputeGpuPowerProfile(OperatingMode.Turbo, (0, 0), validApc));

        var validEc = new SmartApcEcTransport(NewEc(), validApc);
        var validEngine = new PerformanceEngine(validEc, new FakeUefiTransport(), whisperModeDriverOverride: (_, _, _) => true, gpuPowerBoundsProvider: () => (50, 115));
        var validPreset = validEngine.CreatePresetForHardware(OperatingMode.Turbo, (50, 115), validApc);
        Assert.True(validEngine.ApplyModeAndSettings(validPreset, onBattery: false, writeCpuVoltageOffset: false).FanCurveVerified);
        Assert.Equal((byte)20, validEc.Inner.Memory[EcRegisterMap.GpuCtgpDelta]);
        Assert.Equal((byte)15, validEc.Inner.Memory[EcRegisterMap.GpuDbMaxBoost]);
    }

    // =========================================================================
    // D03-D: Live SmartAPC read failure right before write MUST skip EC[1859..1862] GPU power writes
    // (never trusting cached/parameter bounds), while preserving CPU power limits, fan control,
    // AND the valid path where live SmartAPC IS readable while NVIDIA driver ceiling is missing (0,0).
    // =========================================================================
    [Fact]
    public void D03D_LiveSmartApcFailureBeforeWriteSkipsGpuOnlyAndDriverlessLiveOemStillWrites()
    {
        var gpuRegs = new[]
        {
            EcRegisterMap.GpuCtgpDbCtrl,
            EcRegisterMap.GpuCtgpDelta,
            EcRegisterMap.GpuDbTotalPower,
            EcRegisterMap.GpuDbMaxBoost
        };
        var validApc = new SmartApcTableData(110, 140, 174, 0, 20, 15, 87, 70, 45);

        // 1. Direct PerformanceEngine entry with precomputed/cached valid bounds, but live SmartAPC fails at write time
        var directEc = new SmartApcEcTransport(NewEc(), validApc);
        var directEngine = new PerformanceEngine(
            directEc,
            new FakeUefiTransport(),
            whisperModeDriverOverride: (_, _, _) => true,
            gpuPowerBoundsProvider: () => (50, 115));
        var cachedPreset = directEngine.CreatePresetForHardware(OperatingMode.Turbo, (50, 115), validApc);
        Assert.Equal(70, cachedPreset.GpuBaseTgpWatts);
        Assert.Equal(105, cachedPreset.GpuMaxTgpWatts);

        directEc.FailSmartApcRead = true;
        Assert.True(directEngine.ApplyModeAndSettings(cachedPreset, onBattery: false, writeCpuVoltageOffset: false).FanCurveVerified);
        Assert.All(gpuRegs, r => Assert.False(directEc.Inner.Memory.ContainsKey(r)));
        // CPU power limits & fan control still applied cleanly!
        Assert.True(directEc.Inner.Memory.ContainsKey(EcRegisterMap.Pl1Setting));
        Assert.True(directEc.Inner.Memory.ContainsKey(EcRegisterMap.Pl2Setting));
        Assert.True(directEc.Inner.Memory.ContainsKey(EcRegisterMap.Pl4Setting));
        Assert.Equal((byte)0x10, directEc.Inner.Memory[EcRegisterMap.FanModeControl]);

        directEngine.ApplyPowerAndGpuTuningOnly(cachedPreset, onBattery: false, voltageChanged: false);
        Assert.All(gpuRegs, r => Assert.False(directEc.Inner.Memory.ContainsKey(r)));

        // 2. Full HardwareOrchestrator: SmartAPC readable on startup, then fails before mode switch / perf update
        Seed();
        var orchEc = new SmartApcEcTransport(NewEc(), validApc);
        using (var orch = Open(orchEc, gate: false, gpuBoundsProvider: () => (50, 115)))
        {
            Assert.Equal(70, orch.GetFullState().Performance.GpuBaseTgpWatts);
            Assert.Equal(105, orch.GetFullState().Performance.GpuMaxTgpWatts);

            // Now live SmartAPC becomes unreadable before write
            orchEc.FailSmartApcRead = true;
            var turboRes = orch.SetOperatingMode(OperatingMode.Turbo);
            Assert.True(turboRes.Success, turboRes.Message);
            Assert.Equal(0, turboRes.State.Performance.GpuBaseTgpWatts);
            Assert.Equal(0, turboRes.State.Performance.GpuMaxTgpWatts);
            Assert.All(gpuRegs, r => Assert.False(orchEc.Inner.Memory.ContainsKey(r)));
            Assert.True(orchEc.Inner.Memory.ContainsKey(EcRegisterMap.Pl1Setting));
            Assert.Equal((byte)0x10, orchEc.Inner.Memory[EcRegisterMap.FanModeControl]);

            var customRes = orch.UpdatePerformanceDetailed(cachedPreset with
            {
                Mode = OperatingMode.Custom,
                CpuPl1Watts = 92,
                CpuPl2Watts = 112
            });
            Assert.True(customRes.Success, customRes.Message);
            Assert.Equal(0, customRes.State.Performance.GpuBaseTgpWatts);
            Assert.Equal(0, customRes.State.Performance.GpuMaxTgpWatts);
            Assert.Equal((byte)92, orchEc.Inner.Memory[EcRegisterMap.Pl1Setting]);
            Assert.All(gpuRegs, r => Assert.False(orchEc.Inner.Memory.ContainsKey(r)));

            // 3. Valid live SmartAPC recovers while NVIDIA driver provides NO ceiling (0, 0) -> GPU EC writes succeed!
            orchEc.FailSmartApcRead = false;
        }

        var driverlessEc = new SmartApcEcTransport(NewEc(), validApc);
        using (var driverlessOrch = Open(driverlessEc, gate: false, gpuBoundsProvider: () => (0, 0)))
        {
            var turboDriverless = driverlessOrch.SetOperatingMode(OperatingMode.Turbo);
            Assert.True(turboDriverless.Success, turboDriverless.Message);
            Assert.Equal(70, turboDriverless.State.Performance.GpuBaseTgpWatts);
            Assert.Equal(105, turboDriverless.State.Performance.GpuMaxTgpWatts);
            Assert.Equal((byte)20, driverlessEc.Inner.Memory[EcRegisterMap.GpuCtgpDelta]);
            Assert.Equal((byte)15, driverlessEc.Inner.Memory[EcRegisterMap.GpuDbMaxBoost]);
            Assert.Equal((byte)255, driverlessEc.Inner.Memory[EcRegisterMap.GpuDbTotalPower]);
        }
    }

    // =========================================================================
    // D04-A/B/C: Contention preserves both edits; AccessDenied on .lock refuses fake recovery/consent;
    // releasing permission fault restores normal Load/Update/Reconcile with no self-lock.
    // =========================================================================
    [Fact]
    public async Task D04BC_ConcurrentEditsAndLockAccessDeniedRecoveryWithoutSelfLock()
    {
        Seed();

        // D04-B: Two instances concurrently patching distinct software fields preserve both edits
        var ec = NewEc();
        using (var a = Open(ec, gate: false))
        using (var b = Open(ec, gate: false))
        {
            using var gate = new Barrier(2);
            var t1 = Task.Run(() => { gate.SignalAndWait(); return a.PatchGeneral(new GeneralSettingsPatch { KeyboardSleepMinutes = 10 }); });
            var t2 = Task.Run(() => { gate.SignalAndWait(); return b.PatchGeneral(new GeneralSettingsPatch { OsdEnabled = false }); });
            var res = await Task.WhenAll(t1, t2);
            Assert.True(res[0].Success);
            Assert.True(res[1].Success);
        }
        var merged = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!;
        Assert.Equal(10, merged.General.KeyboardSleepMinutes);
        Assert.False(merged.General.OsdEnabled);

        // D04-C: Simulate AccessDenied on .lock (ReadOnly file attribute triggers UnauthorizedAccessException on ReadWrite open)
        string lockPath = ConsoleStateStore.GetLockPath(StatePath);
        File.WriteAllText(lockPath, "");
        File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        File.WriteAllText(StatePath, "{ corrupt primary while lock denied");

        try
        {
            var deniedLoad = ConsoleStateStore.Load(StatePath);
            Assert.Equal(ConsoleStateLoadOutcome.LockUnavailable, deniedLoad.Outcome);
            Assert.Null(deniedLoad.State);
            // Primary was NOT falsely repaired from .bak while lock was denied
            Assert.Contains("corrupt primary", File.ReadAllText(StatePath));

            bool transformRan = false;
            bool updated = ConsoleStateStore.TryUpdateAtomic(StatePath, st => { transformRan = true; return st; });
            Assert.False(updated);
            Assert.False(transformRan);

            using var blockedOrch = Open(NewEc(), gate: true);
            Assert.Equal(HardwareCompatibilityTier.ExperimentalCandidate, blockedOrch.GetFullState().Capabilities.CompatibilityTier);
            Assert.False(blockedOrch.SetExperimentalCompatibility(true).Success);
        }
        finally
        {
            File.SetAttributes(lockPath, FileAttributes.Normal);
        }

        // Once permission fault is cleared, recovery and updates succeed cleanly with no self-lock!
        var recovered = ConsoleStateStore.Load(StatePath);
        Assert.Equal(ConsoleStateLoadOutcome.RecoveredFromBackup, recovered.Outcome);
        Assert.NotNull(recovered.State);
        Assert.True(ConsoleStateStore.TryUpdateAtomic(StatePath, st => st with { General = st.General with { KeyboardSleepMinutes = 15 } }));
        Assert.Equal(15, ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.General.KeyboardSleepMinutes);
    }

    // =========================================================================
    // D05-B & D05-C: USB read failure / write rejection / readback mismatch NEVER report success or fake OFF;
    // true same-value OFF skips EC write; pure software patch does not touch EC.
    // =========================================================================
    [Fact]
    public void D05BC_UsbHardwareFailuresReportedHonestlyAndSameValueOrSoftwareSkipsEcWrite()
    {
        Seed(new ConsoleFullState
        {
            General = new GeneralSettings { UsbSleepChargeEnabled = true, OsdEnabled = true, KeyboardSleepMinutes = 0 },
            Preferences = new AppPreferences { AutoRestoreOnCrashEnabled = false }
        });

        var faultEc = new FaultInjectingEcTransport(NewEc());
        faultEc.Inner.Memory[EcRegisterMap.TriggerByte] = 0x10; // Hardware USB ON

        using var orch = Open(faultEc, gate: false);
        Assert.True(orch.GetFullState().General.UsbSleepChargeEnabled);

        // 1. Read failure
        faultEc.FailReadTrigger = true;
        var readFail = orch.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = false });
        Assert.False(readFail.Success);
        Assert.Contains("读取失败", readFail.Message);
        Assert.Equal(HardwareItemStatus.UnavailableRetryable, readFail.State.General.UsbSleepChargeStatus);
        Assert.True(ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.General.UsbSleepChargeEnabled);
        faultEc.FailReadTrigger = false;

        // 2. Write rejected
        faultEc.FailWriteTrigger = true;
        var writeFail = orch.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = false });
        Assert.False(writeFail.Success);
        Assert.Contains("写入失败", writeFail.Message);
        Assert.Equal(HardwareItemStatus.UnavailableRetryable, writeFail.State.General.UsbSleepChargeStatus);
        Assert.True(ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.General.UsbSleepChargeEnabled);
        faultEc.FailWriteTrigger = false;

        // 3. Post-write readback mismatch (write succeeds superficially, bit stays 1)
        faultEc.IgnoreTriggerClearWrite = true;
        var mismatchFail = orch.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = false });
        Assert.False(mismatchFail.Success);
        Assert.Contains("回读不一致", mismatchFail.Message);
        Assert.Equal(HardwareItemStatus.UnavailableRetryable, mismatchFail.State.General.UsbSleepChargeStatus);
        Assert.True(ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.General.UsbSleepChargeEnabled);
        faultEc.IgnoreTriggerClearWrite = false;

        // 4. Healthy OFF succeeds and clears bit preserving other bits
        faultEc.Inner.Memory[EcRegisterMap.TriggerByte] = 0x1A; // bit 4 ON + bits 1,3 ON
        var offOk = orch.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = false });
        Assert.True(offOk.Success);
        Assert.Equal((byte)0x0A, faultEc.Inner.Memory[EcRegisterMap.TriggerByte]);
        Assert.False(ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.General.UsbSleepChargeEnabled);

        // 5. D05-C: True same-value OFF skips EC write (0 writes)
        faultEc.ResetCounts();
        var sameOff = orch.PatchGeneral(new GeneralSettingsPatch { UsbSleepChargeEnabled = false });
        Assert.True(sameOff.Success);
        Assert.Equal(0, faultEc.TriggerWrites);

        // 6. D05-C: Pure software patch does NOT touch EC at all
        faultEc.ResetCounts();
        var swOnly = orch.PatchGeneral(new GeneralSettingsPatch { OsdEnabled = false, KeyboardSleepMinutes = 5 });
        Assert.True(swOnly.Success);
        Assert.Equal(0, faultEc.TotalReads);
        Assert.Equal(0, faultEc.TotalWrites);
    }

    // =========================================================================
    // D06-B & D06-C: Field-level Style + explicit Enabled each bump revision exactly once;
    // conditional expected revision enforced under lock; IPC rejection/timeout never falls back to offline write;
    // unrelated preferences (Theme) require no taskbar revision.
    // =========================================================================
    [Fact]
    public async Task D06BC_FieldPatchesRevisionCadenceAndIpcConflictNeverBypassesToOfflineDisk()
    {
        Seed();
        using var service = Open(NewEc(), gate: false);

        // Hide offline -> rev 1
        Assert.True(ConsoleStateStore.TryUpdateAtomic(StatePath, d => d with
        {
            Preferences = d.Preferences with
            {
                TaskbarBluetooth = d.Preferences.TaskbarBluetooth with { Enabled = false }
            }
        }));
        Assert.Equal(1, service.GetFullState().Preferences.TaskbarBluetoothRevision);

        // D06-B step 1: Under hidden state, patch Style ONLY with current rev 1 -> Style changes, Enabled stays false, rev 1 -> 2
        var styleRes = service.PatchPreferences(new AppPreferencesPatch
        {
            TaskbarBluetoothPatch = new TaskbarBluetoothSettingsPatch { Style = TaskbarBluetoothBatteryStyle.CompactBar },
            ExpectedTaskbarBluetoothRevision = 1
        });
        Assert.True(styleRes.Success);
        Assert.False(styleRes.State.Preferences.TaskbarBluetooth.Enabled);
        Assert.Equal(TaskbarBluetoothBatteryStyle.CompactBar, styleRes.State.Preferences.TaskbarBluetooth.Style);
        Assert.Equal(2, styleRes.State.Preferences.TaskbarBluetoothRevision);

        // D06-B step 2: Explicit Enabled=true with rev 2 -> Enabled becomes true, Style preserved, rev 2 -> 3
        var enableRes = service.PatchPreferences(new AppPreferencesPatch
        {
            TaskbarBluetoothPatch = new TaskbarBluetoothSettingsPatch { Enabled = true },
            ExpectedTaskbarBluetoothRevision = 2
        });
        Assert.True(enableRes.Success);
        Assert.True(enableRes.State.Preferences.TaskbarBluetooth.Enabled);
        Assert.Equal(TaskbarBluetoothBatteryStyle.CompactBar, enableRes.State.Preferences.TaskbarBluetooth.Style);
        Assert.Equal(3, enableRes.State.Preferences.TaskbarBluetoothRevision);

        // D06-C: Another writer hides offline -> rev 4; stale ExpectedTaskbarBluetoothRevision=3 rejected at disk lock boundary
        Assert.True(ConsoleStateStore.TryUpdateAtomic(StatePath, d => d with
        {
            Preferences = d.Preferences with
            {
                TaskbarBluetooth = d.Preferences.TaskbarBluetooth with { Enabled = false }
            }
        }));
        var staleConditional = service.PatchPreferences(new AppPreferencesPatch
        {
            TaskbarBluetoothPatch = new TaskbarBluetoothSettingsPatch { Style = TaskbarBluetoothBatteryStyle.Percentage },
            ExpectedTaskbarBluetoothRevision = 3
        });
        Assert.False(staleConditional.Success);
        Assert.False(staleConditional.State.Preferences.TaskbarBluetooth.Enabled);
        Assert.Equal(4, ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences.TaskbarBluetoothRevision);

        // Unrelated preference (Theme) needs no taskbar revision and keeps Enabled=false
        var themeRes = service.PatchPreferences(new AppPreferencesPatch { Theme = ThemePreference.Light });
        Assert.True(themeRes.Success);
        Assert.Equal(ThemePreference.Light, ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences.Theme);
        Assert.False(ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences.TaskbarBluetooth.Enabled);

        // D06-C IPC helper: Service business rejection MUST NOT fall back to offline disk write!
        var conflictStateJson = JsonSerializer.Serialize(service.GetFullState());
        var rejectedRes = await TaskbarBluetoothPersistence.PersistPatchAsync(
            new TaskbarBluetoothSettingsPatch { Enabled = true },
            StatePath,
            offlineOnly: false,
            sendPatchAsync: _ => Task.FromResult(new IpcCallResult(true, new IpcResponse { Success = false, Error = "conflict", PayloadJson = conflictStateJson })),
            queryStateAsync: () => Task.FromResult(new IpcCallResult(true, new IpcResponse { Success = true, PayloadJson = conflictStateJson })));
        Assert.Equal(TaskbarPatchPersistenceOutcome.RejectedByService, rejectedRes.Outcome);
        Assert.False(ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences.TaskbarBluetooth.Enabled);
        Assert.Equal(4, ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences.TaskbarBluetoothRevision);

        // D06-C IPC helper: Pipe connected + response timeout reconciles without blind offline overwrite
        var timeoutRes = await TaskbarBluetoothPersistence.PersistPatchAsync(
            new TaskbarBluetoothSettingsPatch { Enabled = true },
            StatePath,
            offlineOnly: false,
            sendPatchAsync: _ => Task.FromResult(new IpcCallResult(true, null)),
            queryStateAsync: () => Task.FromResult(new IpcCallResult(true, new IpcResponse { Success = true, PayloadJson = conflictStateJson })));
        Assert.Equal(TaskbarPatchPersistenceOutcome.TimedOutReconciled, timeoutRes.Outcome);
        Assert.False(ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences.TaskbarBluetooth.Enabled);

        // D06-C IPC helper: Service genuinely unreachable (!PipeConnected) applies offline field patch advancing rev once (4 -> 5)
        var offlineRes = await TaskbarBluetoothPersistence.PersistPatchAsync(
            new TaskbarBluetoothSettingsPatch { Style = TaskbarBluetoothBatteryStyle.Percentage },
            StatePath,
            offlineOnly: false,
            sendPatchAsync: _ => Task.FromResult(new IpcCallResult(false, null)),
            queryStateAsync: () => Task.FromResult(new IpcCallResult(false, null)));
        Assert.Equal(TaskbarPatchPersistenceOutcome.AppliedOfflineToDisk, offlineRes.Outcome);
        var afterOffline = ConsoleStateStore.TryReadPrimarySnapshotLocked(StatePath)!.Preferences;
        Assert.False(afterOffline.TaskbarBluetooth.Enabled);
        Assert.Equal(TaskbarBluetoothBatteryStyle.Percentage, afterOffline.TaskbarBluetooth.Style);
        Assert.Equal(5, afterOffline.TaskbarBluetoothRevision);
    }

    // =========================================================================
    // D07-A/B/C: Invalid UEFI payloads (all-0, all-0xFF, short) rejected while keeping raw data;
    // valid 180 B & 184 B variable-length headers with zero optional flags accepted; EC/degraded faults isolated.
    // =========================================================================
    [Fact]
    public void D07_FullMatrix_InvalidHeadersValidVariableLengthsAndIndependentFaults()
    {
        var readableEc = new EcRegisterDiagnostic { ProjectId = 26 };

        // D07-A: 180B all-zero, 180B all-0xFF, and short 64B payload
        var allZero = new byte[180];
        var allFF = Enumerable.Repeat((byte)0xFF, 180).ToArray();
        var shortBuf = new byte[64];
        shortBuf[(int)Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ProjectID))] = 26;

        foreach (var badBytes in new[] { allZero, allFF, shortBuf })
        {
            var parsed = HardwareDiagnosticCollector.ParseUefiCapabilities(badBytes, badBytes.Length, NativeUefiTransport.UniwillVarName);
            Assert.Equal(false, parsed.HasValidStructure);
            Assert.NotEmpty(parsed.ValidationNote);

            var snap = new HardwareDiagnosticSnapshot
            {
                CollectedByElevatedService = true,
                NativeAcpiIoctlReady = true,
                EcRegisters = readableEc,
                UefiStructAvailable = true,
                UefiRawSize = badBytes.Length,
                UefiCapabilities = parsed
            };
            var outcome = HardwareDiagnosticCollector.EvaluateCopyOutcome(snap, expectedElevatedService: true);
            Assert.False(outcome.IsComplete);
            Assert.Contains("UEFI", outcome.ToastTitle);
            Assert.DoesNotContain("完整", outcome.ToastTitle);
        }

        // D07-B: Valid 180B and 184B identity headers with optional flags = 0 -> Complete!
        foreach (int len in new[] { 180, 184 })
        {
            var validBytes = new byte[len];
            validBytes[(int)Marshal.OffsetOf<UniwillNvramStruct>(nameof(UniwillNvramStruct.ProjectID))] = 26;
            var parsed = HardwareDiagnosticCollector.ParseUefiCapabilities(validBytes, len, NativeUefiTransport.OemMagicVarName);
            Assert.Equal(true, parsed.HasValidStructure);

            var snap = new HardwareDiagnosticSnapshot
            {
                CollectedByElevatedService = true,
                NativeAcpiIoctlReady = true,
                EcRegisters = readableEc,
                UefiStructAvailable = true,
                UefiRawSize = len,
                UefiCapabilities = parsed
            };
            var outcome = HardwareDiagnosticCollector.EvaluateCopyOutcome(snap, expectedElevatedService: true);
            Assert.True(outcome.IsComplete, outcome.ToastTitle);
            Assert.Contains("完整", outcome.ToastTitle);
        }

        // D07-C: Valid UEFI + unreadable EC -> Missing EC; Service degraded -> Degraded
        var valid180 = new byte[180];
        BitConverter.GetBytes(0x1D051558u).CopyTo(valid180, 0);
        var validParsed = HardwareDiagnosticCollector.ParseUefiCapabilities(valid180, 180, NativeUefiTransport.OemMagicVarName);

        var missingEc = HardwareDiagnosticCollector.EvaluateCopyOutcome(new HardwareDiagnosticSnapshot
        {
            CollectedByElevatedService = true,
            NativeAcpiIoctlReady = false,
            BiosWmiEcReady = false,
            EcRegisters = null,
            UefiStructAvailable = true,
            UefiCapabilities = validParsed
        }, expectedElevatedService: true);
        Assert.False(missingEc.IsComplete);
        Assert.Contains("EC", missingEc.ToastTitle);

        var degraded = HardwareDiagnosticCollector.EvaluateCopyOutcome(new HardwareDiagnosticSnapshot
        {
            CollectedByElevatedService = false,
            CollectorIsAdmin = false,
            NativeAcpiIoctlReady = true,
            EcRegisters = readableEc,
            UefiStructAvailable = true,
            UefiCapabilities = validParsed
        }, expectedElevatedService: true);
        Assert.False(degraded.IsComplete);
        Assert.True(degraded.DegradedFromElevatedService);
        Assert.Contains("降级", degraded.ToastTitle);
    }

    public void Dispose()
    {
        try
        {
            string lockPath = ConsoleStateStore.GetLockPath(StatePath);
            if (File.Exists(lockPath))
                File.SetAttributes(lockPath, FileAttributes.Normal);
        }
        catch { }
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class WriteTrackingEcTransport(FakeEcTransport inner) : IEcTransport
    {
        private int _writes;
        public int WriteCount => Volatile.Read(ref _writes);
        public void ResetWrites() => Interlocked.Exchange(ref _writes, 0);
        public bool IsAvailable => inner.IsAvailable;
        public bool TryReadByte(ushort address, out byte value) => inner.TryReadByte(address, out value);
        public bool TryWriteByte(ushort address, byte value)
        {
            Interlocked.Increment(ref _writes);
            return inner.TryWriteByte(address, value);
        }
    }

    private sealed class SmartApcEcTransport(FakeEcTransport inner, SmartApcTableData apc) : IEcTransport
    {
        public FakeEcTransport Inner => inner;
        public bool FailSmartApcRead { get; set; }
        public bool IsAvailable => inner.IsAvailable;
        public bool NativeIoctlAvailable => true;
        public bool TryReadByte(ushort address, out byte value) => inner.TryReadByte(address, out value);
        public bool TryWriteByte(ushort address, byte value) => inner.TryWriteByte(address, value);
        public bool TryReadSmartApcTable(out SmartApcTableData table)
        {
            if (FailSmartApcRead)
            {
                table = default;
                return false;
            }
            table = apc;
            return apc.IsValid;
        }
    }

    private sealed class FaultInjectingEcTransport(FakeEcTransport inner) : IEcTransport
    {
        public FakeEcTransport Inner => inner;
        public bool FailReadTrigger { get; set; }
        public bool FailWriteTrigger { get; set; }
        public bool IgnoreTriggerClearWrite { get; set; }
        public int TotalReads { get; private set; }
        public int TotalWrites { get; private set; }
        public int TriggerWrites { get; private set; }
        public void ResetCounts() { TotalReads = 0; TotalWrites = 0; TriggerWrites = 0; }
        public bool IsAvailable => inner.IsAvailable;
        public bool TryReadByte(ushort address, out byte value)
        {
            TotalReads++;
            if (FailReadTrigger && address == EcRegisterMap.TriggerByte)
            {
                value = 0;
                return false;
            }
            return inner.TryReadByte(address, out value);
        }
        public bool TryWriteByte(ushort address, byte value)
        {
            TotalWrites++;
            if (address == EcRegisterMap.TriggerByte)
            {
                TriggerWrites++;
                if (FailWriteTrigger) return false;
                if (IgnoreTriggerClearWrite && (value & 0x10) == 0) return true;
            }
            return inner.TryWriteByte(address, value);
        }
    }
}
