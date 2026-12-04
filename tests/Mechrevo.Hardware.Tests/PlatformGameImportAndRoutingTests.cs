using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

internal sealed class CountingEcTransport : IEcTransport
{
    public Dictionary<ushort, byte> Memory { get; } = new();
    public List<ushort> WriteLog { get; } = new();
    public bool IsAvailable => true;

    public bool TryReadByte(ushort address, out byte value)
    {
        value = Memory.TryGetValue(address, out byte b) ? b : (byte)0;
        return true;
    }

    public bool TryWriteByte(ushort address, byte value)
    {
        Memory[address] = value;
        WriteLog.Add(address);
        return true;
    }
}

public class PlatformGameImportAndRoutingTests
{
    [Fact]
    public void SteamParsers_ExtractLibrariesAndAppManifests()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "label"     ""
                }
                "1"
                {
                    "path"      "D:\\Games\\SteamLibrary"
                }
            }
            """;

        var libs = PlatformGameDiscovery.ParseSteamLibraryFoldersVdf(vdf);
        Assert.Contains(@"C:\Program Files (x86)\Steam", libs);
        Assert.Contains(@"D:\Games\SteamLibrary", libs);

        const string acf = """
            "AppState"
            {
                "appid"         "1091500"
                "name"          "Cyberpunk 2077"
                "StateFlags"    "4"
                "installdir"    "Cyberpunk 2077"
            }
            """;

        var parsed = PlatformGameDiscovery.ParseSteamAppManifestAcf(acf);
        Assert.NotNull(parsed);
        Assert.Equal("1091500", parsed!.Value.AppId);
        Assert.Equal("Cyberpunk 2077", parsed.Value.Name);
        Assert.Equal("Cyberpunk 2077", parsed.Value.InstallDir);
        Assert.Equal(4, parsed.Value.StateFlags);
    }

    [Fact]
    public void EpicParser_AcceptsCompleteGamesAndFiltersDlcIncompleteAndEngines()
    {
        const string validGame = """
            {
                "DisplayName": "Alan Wake 2",
                "InstallLocation": "D:/EpicGames/AlanWake2",
                "LaunchExecutable": "AlanWake2.exe",
                "AppName": "aw2-main",
                "MainGameAppName": "aw2-main",
                "bIsIncompleteInstall": false,
                "AppCategories": ["games", "public"]
            }
            """;

        var ok = PlatformGameDiscovery.ParseEpicManifestItem(validGame);
        Assert.NotNull(ok);
        Assert.Equal("Alan Wake 2", ok!.Value.DisplayName);
        Assert.Equal(@"D:\EpicGames\AlanWake2", ok.Value.InstallLocation);
        Assert.Equal("AlanWake2.exe", ok.Value.LaunchExecutable);

        const string dlc = """
            {
                "DisplayName": "Alan Wake 2 Expansion",
                "InstallLocation": "D:/EpicGames/AlanWake2",
                "LaunchExecutable": "AlanWake2.exe",
                "AppName": "aw2-dlc",
                "MainGameAppName": "aw2-main",
                "bIsIncompleteInstall": false,
                "AppCategories": ["games"]
            }
            """;
        Assert.Null(PlatformGameDiscovery.ParseEpicManifestItem(dlc));

        const string engine = """
            {
                "DisplayName": "Unreal Engine 5.4",
                "InstallLocation": "D:/EpicGames/UE_5.4",
                "LaunchExecutable": "Engine/Binaries/Win64/UnrealEditor.exe",
                "AppName": "UE_5.4",
                "MainGameAppName": "UE_5.4",
                "bIsIncompleteInstall": false,
                "AppCategories": ["engines"]
            }
            """;
        Assert.Null(PlatformGameDiscovery.ParseEpicManifestItem(engine));

        const string incomplete = """
            {
                "DisplayName": "Half Downloaded",
                "InstallLocation": "D:/EpicGames/Half",
                "LaunchExecutable": "Half.exe",
                "AppName": "half",
                "MainGameAppName": "half",
                "bIsIncompleteInstall": true,
                "AppCategories": ["games"]
            }
            """;
        Assert.Null(PlatformGameDiscovery.ParseEpicManifestItem(incomplete));
    }

    [Fact]
    public void EaInstallerXmlParser_ExtractsRelativeExecutablePaths()
    {
        const string xml = """
            <DiPManifest>
              <runtime>
                <launcher>
                  <filePath>[HKEY_LOCAL_MACHINE\SOFTWARE\EA Games\Battlefield 2042\Install Dir]BF2042.exe</filePath>
                </launcher>
              </runtime>
            </DiPManifest>
            """;

        var exes = PlatformGameDiscovery.ParseEaInstallerDataXml(xml);
        Assert.Single(exes);
        Assert.Equal("BF2042.exe", exes[0]);
    }

    [Fact]
    public void DiscoverExecutableCandidates_PrefersMainGameOverLauncherAndEnforcesDepthAndFilters()
    {
        string root = Path.Combine(Path.GetTempPath(), $"mc-game-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "bin", "x64"));
            Directory.CreateDirectory(Path.Combine(root, "EasyAntiCheat"));
            Directory.CreateDirectory(Path.Combine(root, "a", "b", "c", "d", "e"));

            // Small launcher stub + excluded tools + real game binary + too-deep exe
            File.WriteAllBytes(Path.Combine(root, "REDprelauncher.exe"), new byte[120_000]);
            File.WriteAllBytes(Path.Combine(root, "unins000.exe"), new byte[500_000]);
            File.WriteAllBytes(Path.Combine(root, "CrashReporter.exe"), new byte[500_000]);
            File.WriteAllBytes(Path.Combine(root, "EasyAntiCheat", "EasyAntiCheat_EOS.exe"), new byte[500_000]);
            File.WriteAllBytes(Path.Combine(root, "bin", "x64", "Cyberpunk2077.exe"), new byte[4_000_000]);
            File.WriteAllBytes(Path.Combine(root, "a", "b", "c", "d", "e", "TooDeepGame.exe"), new byte[5_000_000]);

            var candidates = PlatformGameDiscovery.DiscoverExecutableCandidates(
                root,
                "Cyberpunk 2077",
                preferredRelativeOrFullPaths: null,
                new PlatformScanOptions(MaxDepth: 3, MaxFilesPerGameDir: 400));

            Assert.NotEmpty(candidates);
            Assert.Equal("Cyberpunk2077.exe", candidates[0].FileName);
            Assert.DoesNotContain(candidates, c => c.FileName.Equals("unins000.exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(candidates, c => c.FileName.Equals("CrashReporter.exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(candidates, c => c.FileName.Equals("EasyAntiCheat_EOS.exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(candidates, c => c.FileName.Equals("TooDeepGame.exe", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DiscoverExecutableCandidates_PrefersUnrealShippingBinaryAndHonorsCancellation()
    {
        string root = Path.Combine(Path.GetTempPath(), $"mc-ue-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "b1", "Binaries", "Win64"));
            File.WriteAllBytes(Path.Combine(root, "b1.exe"), new byte[200_000]);
            File.WriteAllBytes(Path.Combine(root, "b1", "Binaries", "Win64", "b1-Win64-Shipping.exe"), new byte[4_000_000]);

            var candidates = PlatformGameDiscovery.DiscoverExecutableCandidates(
                root,
                "Black Myth Wukong",
                preferredRelativeOrFullPaths: new[] { Path.Combine(root, "b1.exe") },
                new PlatformScanOptions(MaxDepth: 3));

            Assert.True(candidates.Count >= 2);
            Assert.Equal("b1-Win64-Shipping.exe", candidates[0].FileName);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var empty = PlatformGameDiscovery.DiscoverExecutableCandidates(root, "Black Myth Wukong", null, new PlatformScanOptions(), cancelled.Token);
            Assert.Empty(empty);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void HardwareOrchestrator_SafePerformanceRouting_PreservesFullWriteOnModeChangeAndIsolatesSameModeEdits()
    {
        var ec = new CountingEcTransport();
        var uefi = new FakeUefiTransport();
        string tmpState = Path.Combine(Path.GetTempPath(), $"mc-route-{Guid.NewGuid():N}.json");
        try
        {
            using var orch = new HardwareOrchestrator(
                ec,
                uefi,
                tmpState,
                whisperModeDriverOverride: (_, _, _) => true);

            // 1. Mode switch MUST execute full OEM write including complete RAM Fan 1.5 table
            ec.WriteLog.Clear();
            var (ok, _, stCustom) = orch.SetOperatingMode(OperatingMode.Custom, raiseOsd: false);
            Assert.True(ok);
            Assert.Contains(EcRegisterMap.FanModeControl, ec.WriteLog);
            Assert.Contains(EcRegisterMap.ApBiosControl, ec.WriteLog);
            Assert.Contains(EcRegisterMap.RamFanCpuDutyBase, ec.WriteLog);
            Assert.Contains(EcRegisterMap.RamFanGpuDutyBase, ec.WriteLog);

            // 2. Same-mode WhisperMode toggle writes ONLY WhisperMode EC flags (EC[1989]/[1990]), zero fan/mode/PL writes
            ec.WriteLog.Clear();
            var stWhisper = orch.UpdatePerformance(stCustom.Performance with { WhisperModeEnabled = !stCustom.Performance.WhisperModeEnabled });
            Assert.Contains(EcRegisterMap.ApOemByte5, ec.WriteLog);
            Assert.Contains(EcRegisterMap.ApOemByte6, ec.WriteLog);
            Assert.All(ec.WriteLog, addr => Assert.True(addr is EcRegisterMap.ApOemByte5 or EcRegisterMap.ApOemByte6));

            // 3. Same-mode PL1/PL2 slider tweak writes power registers without rewriting unchanged fan table
            ec.WriteLog.Clear();
            var stPower = orch.UpdatePerformance(stWhisper.Performance with { CpuPl1Watts = 95, CpuPl2Watts = 135 });
            Assert.Contains(EcRegisterMap.Pl1Setting, ec.WriteLog);
            Assert.Contains(EcRegisterMap.Pl2Setting, ec.WriteLog);
            Assert.DoesNotContain(EcRegisterMap.RamFanCpuDutyBase, ec.WriteLog);
            Assert.DoesNotContain(EcRegisterMap.FanModeControl, ec.WriteLog);

            // 4. Same-mode fan curve edit writes complete RAM Fan 1.5 table without rewriting PL/Mode registers
            ec.WriteLog.Clear();
            var editedCpu = stPower.Performance.FanCurve.CpuPoints.ToList();
            editedCpu[3] = editedCpu[3] with { DutyPercent = (byte)Math.Min(100, editedCpu[3].DutyPercent + 5) };
            var editedCurve = stPower.Performance.FanCurve with { CpuPoints = editedCpu, GpuPoints = editedCpu };
            orch.UpdatePerformance(stPower.Performance with { FanCurve = editedCurve });
            Assert.Contains(EcRegisterMap.RamFanCpuDutyBase, ec.WriteLog);
            Assert.Contains(EcRegisterMap.RamFanGpuDutyBase, ec.WriteLog);
            Assert.DoesNotContain(EcRegisterMap.Pl1Setting, ec.WriteLog);
            Assert.DoesNotContain(EcRegisterMap.FanModeControl, ec.WriteLog);
        }
        finally
        {
            if (File.Exists(tmpState)) File.Delete(tmpState);
        }
    }
}
