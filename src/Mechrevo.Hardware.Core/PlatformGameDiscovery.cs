using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Mechrevo.Hardware.Core;

public enum GamePlatform
{
    Steam = 0,
    Epic = 1,
    Ubisoft = 2,
    EA = 3
}

public sealed record DiscoveredExecutableCandidate(string FileName, string FullPath, int Score);

public sealed record DiscoveredPlatformGame(
    GamePlatform Platform,
    string PlatformName,
    string GameName,
    string InstallDirectory,
    string SelectedExecutablePath,
    string SelectedProcessName,
    IReadOnlyList<DiscoveredExecutableCandidate> Candidates);

public sealed record PlatformScanStatus(
    GamePlatform Platform,
    string PlatformName,
    bool IsInstalled,
    bool TimedOut,
    string? ErrorMessage,
    int FoundCount);

public sealed record PlatformScanProgress(
    GamePlatform? ActivePlatform,
    string StageMessage,
    int CompletedPlatforms,
    int TotalPlatforms,
    int DiscoveredCount);

public sealed record PlatformScanResult(
    IReadOnlyList<DiscoveredPlatformGame> Games,
    IReadOnlyList<PlatformScanStatus> PlatformStatuses,
    bool TimedOut,
    bool Cancelled,
    TimeSpan Elapsed);

public sealed record PlatformScanOptions(
    int GlobalTimeoutMs = 8000,
    int PerPlatformTimeoutMs = 4000,
    int PerDirectoryTimeoutMs = 1500,
    int MaxDepth = 3,
    int MaxFilesPerGameDir = 400);

/// <summary>
/// Metadata-first, strictly bounded game discovery engine for Steam, Epic, Ubisoft Connect, and EA App.
/// Enforces ADR-0006: never crawls full drives; resolves official local manifests/registry only,
/// skips reparse points (symlinks/junctions), caps depth &amp; file count, isolates errors,
/// and preserves partial results on per-directory / per-platform / global hard timeout.
/// </summary>
public static partial class PlatformGameDiscovery
{
    private static readonly HashSet<string> IgnoredSteamAppIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "228980",  // Steamworks Common Redistributables
        "1070560", // Steam Linux Runtime
        "1391110", // Steam Linux Runtime - Soldier
        "1628350", // Steam Linux Runtime - Sniper
        "1493710", // Proton Experimental
        "1887720", // Proton 7.0
        "2180100", // Proton Hotfix
        "2348590", // Proton 8.0
        "2805730", // Proton 9.0
        "250820",  // SteamVR
        "1007"     // Steam Client
    };

    private static readonly string[] NonGameTitleKeywords =
    {
        "redistributable", "dedicated server", "soundtrack", "artbook", "art book",
        "mod tools", "modkit", "creation kit", "authoring tools", "benchmark tool",
        "steamvr", "proton ", "steam linux runtime", "unreal engine", "ea app",
        "ubisoft connect", "uplay", "origin", "epic games launcher", "epic online services",
        "ea anticheat", "ea javelin", "punkbuster", "visual c++"
    };

    private static readonly HashSet<string> IgnoredSubdirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "__installer", "_commonredist", "commonredist", "redist", "redistributables",
        "directx", "dxredist", "dotnet", "vcredist", "support", "installers",
        "easyanticheat", "easyanticheat_eos", "battleye", "eaanticheat", "anticheat",
        "crashreport", "crashreporter", "crashhandler", "crashdumps", "dumps",
        "extras", "bonus", "soundtrack", "ost", "artbook", "modtools", "sdk",
        "tools", "prerequisites", "prereq", "thirdparty", "monobleedingedge",
        "steam_settings", "locales", "swiftshader", "shaders", "movies", "videos",
        "audio", "sounds", "textures", "assets", "maps", "localization", "logs", "cache"
    };

    private static readonly string[] ExcludedExeSubstrings =
    {
        "unins", "uninstall", "setup", "install", "redist", "vcredist", "vc_redist",
        "dxsetup", "dxwebsetup", "dotnet", "prereq", "ue4prereq", "ueprereq",
        "crashreport", "crashhandler", "crashpad", "bugsplat", "werfault", "dump",
        "easyanticheat", "eac_", "beservice", "battleye", "eaanticheat", "eaaanticheat",
        "punkbuster", "pbsvc", "oalinst", "physx", "openal", "7z", "7za",
        "cefprocess", "cefsharp", "qtwebengine", "webhelper", "epicwebhelper",
        "steamwebhelper", "uplaywebcore", "updater", "autoupdate", "patcher",
        "repair", "activation", "cleanup", "diagnostic", "sysinfo", "sendreport",
        "unitycrashhandler", "zendesk", "telemetry", "helper", "service", "daemon",
        "watchdog", "monitor", "reporter", "upload", "downloader", "redistrib",
        "shadercompiler", "unrealpak", "usmap", "ffmpeg", "ffprobe", "node", "python",
        "cmd", "powershell", "conhost", "regsvr", "msiexec", "touchup", "ealink",
        "eacore", "igoproxy", "link2ea", "originthinsetup", "upc", "ubisoftgame"
    };

    private static readonly string[] DemotedExeSubstrings =
    {
        "launcher", "prelauncher", "bootstrap", "config", "settings", "options",
        "editor", "server", "dedicated", "tool", "benchmark", "modmanager",
        "safemode", "trial", "demo", "vr"
    };

    public static string GetPlatformDisplayName(GamePlatform platform) => platform switch
    {
        GamePlatform.Steam => "Steam",
        GamePlatform.Epic => "Epic",
        GamePlatform.Ubisoft => "Ubisoft",
        GamePlatform.EA => "EA",
        _ => platform.ToString()
    };

    public static Task<PlatformScanResult> ScanAsync(
        PlatformScanOptions? options = null,
        IProgress<PlatformScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PlatformScanOptions();
        return Task.Run(() => ScanCore(options, progress, cancellationToken), CancellationToken.None);
    }

    private static PlatformScanResult ScanCore(
        PlatformScanOptions options,
        IProgress<PlatformScanProgress>? progress,
        CancellationToken userCt)
    {
        var sw = Stopwatch.StartNew();
        using var globalCts = CancellationTokenSource.CreateLinkedTokenSource(userCt);
        if (options.GlobalTimeoutMs > 0)
            globalCts.CancelAfter(options.GlobalTimeoutMs);

        var allGames = new List<DiscoveredPlatformGame>();
        var seenInstallDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenProcessKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var statuses = new List<PlatformScanStatus>(4);

        GamePlatform[] platforms = { GamePlatform.Steam, GamePlatform.Epic, GamePlatform.Ubisoft, GamePlatform.EA };
        bool globalTimedOut = false;

        for (int i = 0; i < platforms.Length; i++)
        {
            var platform = platforms[i];
            string pName = GetPlatformDisplayName(platform);

            if (userCt.IsCancellationRequested)
                break;

            if (globalCts.IsCancellationRequested)
            {
                globalTimedOut = true;
                statuses.Add(new PlatformScanStatus(platform, pName, false, true, "全局扫描超时，已跳过剩余平台", 0));
                continue;
            }

            progress?.Report(new PlatformScanProgress(platform, $"正在扫描 {pName} 已安装游戏...", i, platforms.Length, allGames.Count));

            using var platCts = CancellationTokenSource.CreateLinkedTokenSource(globalCts.Token);
            if (options.PerPlatformTimeoutMs > 0)
                platCts.CancelAfter(options.PerPlatformTimeoutMs);

            var foundForPlatform = new List<DiscoveredPlatformGame>();
            bool isInstalled = false;
            bool platTimedOut = false;
            string? errMsg = null;

            try
            {
                isInstalled = platform switch
                {
                    GamePlatform.Steam => DiscoverSteamGames(options, foundForPlatform, platCts.Token),
                    GamePlatform.Epic => DiscoverEpicGames(options, foundForPlatform, platCts.Token),
                    GamePlatform.Ubisoft => DiscoverUbisoftGames(options, foundForPlatform, platCts.Token),
                    GamePlatform.EA => DiscoverEaGames(options, foundForPlatform, platCts.Token),
                    _ => false
                };
            }
            catch (OperationCanceledException)
            {
                if (userCt.IsCancellationRequested)
                    break;
                platTimedOut = true;
                if (globalCts.IsCancellationRequested)
                    globalTimedOut = true;
            }
            catch (Exception ex)
            {
                errMsg = ex.Message;
            }

            if (platCts.IsCancellationRequested && !userCt.IsCancellationRequested)
            {
                platTimedOut = true;
                if (globalCts.IsCancellationRequested)
                    globalTimedOut = true;
            }

            int addedCount = 0;
            foreach (var game in foundForPlatform)
            {
                string normDir = NormalizeDirPath(game.InstallDirectory);
                string normProc = AppBindingEvaluator.NormalizeProcessKey(game.SelectedProcessName);
                if (string.IsNullOrEmpty(normProc)) continue;
                if (!string.IsNullOrEmpty(normDir) && !seenInstallDirs.Add(normDir)) continue;
                if (!seenProcessKeys.Add(normProc)) continue;
                allGames.Add(game);
                addedCount++;
            }

            statuses.Add(new PlatformScanStatus(platform, pName, isInstalled || addedCount > 0, platTimedOut, errMsg, addedCount));
            progress?.Report(new PlatformScanProgress(platform, $"{pName} 扫描完成（发现 {addedCount} 款）", i + 1, platforms.Length, allGames.Count));
        }

        sw.Stop();
        bool cancelled = userCt.IsCancellationRequested;
        if (!cancelled && globalCts.IsCancellationRequested)
            globalTimedOut = true;

        var orderedGames = allGames
            .OrderBy(g => (int)g.Platform)
            .ThenBy(g => g.GameName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new PlatformScanResult(orderedGames, statuses, globalTimedOut, cancelled, sw.Elapsed);
    }

    #region Steam Discovery (Registry -> libraryfolders.vdf -> appmanifest_*.acf)

    private static bool DiscoverSteamGames(PlatformScanOptions options, List<DiscoveredPlatformGame> output, CancellationToken ct)
    {
        string? steamPath = TryReadRegistryString(RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath")
            ?? TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath")
            ?? TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath");

        if (string.IsNullOrWhiteSpace(steamPath))
            return false;

        steamPath = NormalizeRegistryPath(steamPath);
        if (!Directory.Exists(steamPath))
            return false;

        var libraryRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath };
        string vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
        {
            try
            {
                string vdfText = File.ReadAllText(vdfPath);
                foreach (var lib in ParseSteamLibraryFoldersVdf(vdfText))
                {
                    if (Directory.Exists(lib))
                        libraryRoots.Add(lib);
                }
            }
            catch { }
        }

        foreach (var libRoot in libraryRoots)
        {
            ct.ThrowIfCancellationRequested();
            string steamapps = Path.Combine(libRoot, "steamapps");
            if (!Directory.Exists(steamapps)) continue;

            IEnumerable<string> manifests;
            try { manifests = Directory.EnumerateFiles(steamapps, "appmanifest_*.acf", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            foreach (var acfPath in manifests)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string text = File.ReadAllText(acfPath);
                    var parsed = ParseSteamAppManifestAcf(text);
                    if (parsed is null) continue;
                    var (appId, name, installDir, stateFlags) = parsed.Value;

                    if (IgnoredSteamAppIds.Contains(appId)) continue;
                    if (stateFlags.HasValue && stateFlags.Value != 0 && (stateFlags.Value & 4) == 0) continue;
                    if (IsNonGameTitle(name)) continue;

                    string fullInstallDir = Path.Combine(steamapps, "common", installDir);
                    if (!Directory.Exists(fullInstallDir)) continue;

                    var candidates = DiscoverExecutableCandidates(fullInstallDir, name, preferredRelativeOrFullPaths: null, options, ct);
                    if (candidates.Count == 0) continue;

                    output.Add(BuildDiscoveredGame(GamePlatform.Steam, name, fullInstallDir, candidates));
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }

        return true;
    }

    public static List<string> ParseSteamLibraryFoldersVdf(string vdfContent)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(vdfContent)) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Modern Steam VDF: "path"  "D:\\SteamLibrary"
        foreach (Match m in SteamVdfPathRegex().Matches(vdfContent))
        {
            string raw = UnescapeVdfString(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(raw) && seen.Add(raw))
                results.Add(raw);
        }
        // Legacy Steam VDF: "1"  "D:\\SteamLibrary"
        foreach (Match m in SteamVdfLegacyRegex().Matches(vdfContent))
        {
            string raw = UnescapeVdfString(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(raw) && seen.Add(raw))
                results.Add(raw);
        }
        return results;
    }

    public static (string AppId, string Name, string InstallDir, int? StateFlags)? ParseSteamAppManifestAcf(string acfContent)
    {
        if (string.IsNullOrWhiteSpace(acfContent)) return null;
        string? appId = ExtractVdfValue(acfContent, "appid");
        string? name = ExtractVdfValue(acfContent, "name");
        string? installDir = ExtractVdfValue(acfContent, "installdir");
        string? stateStr = ExtractVdfValue(acfContent, "StateFlags");

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(installDir))
            return null;

        int? flags = int.TryParse(stateStr, out int f) ? f : null;
        return (appId ?? "", name.Trim(), installDir.Trim(), flags);
    }

    private static string? ExtractVdfValue(string content, string key)
    {
        var m = Regex.Match(content, $"\"{Regex.Escape(key)}\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
        return m.Success ? UnescapeVdfString(m.Groups[1].Value) : null;
    }

    private static string UnescapeVdfString(string raw) => raw.Replace(@"\\", @"\").Trim();

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SteamVdfPathRegex();

    [GeneratedRegex("\"\\d+\"\\s+\"([A-Za-z]:[^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SteamVdfLegacyRegex();

    #endregion

    #region Epic Games Store Discovery (ProgramData Manifests\*.item)

    private static bool DiscoverEpicGames(PlatformScanOptions options, List<DiscoveredPlatformGame> output, CancellationToken ct)
    {
        var manifestDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? regAppData = TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Epic Games\EpicGamesLauncher", "AppDataPath")
            ?? TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\Epic Games\EpicGamesLauncher", "AppDataPath");

        if (!string.IsNullOrWhiteSpace(regAppData))
            manifestDirs.Add(Path.Combine(NormalizeRegistryPath(regAppData), "Manifests"));

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
            manifestDirs.Add(Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests"));

        bool anyDirExists = false;
        foreach (var dir in manifestDirs)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(dir)) continue;
            anyDirExists = true;

            IEnumerable<string> itemFiles;
            try { itemFiles = Directory.EnumerateFiles(dir, "*.item", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            foreach (var itemFile in itemFiles)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string json = File.ReadAllText(itemFile);
                    var parsed = ParseEpicManifestItem(json);
                    if (parsed is null) continue;
                    var (displayName, installLocation, launchExe) = parsed.Value;

                    if (IsNonGameTitle(displayName)) continue;
                    if (!Directory.Exists(installLocation)) continue;

                    var preferred = string.IsNullOrWhiteSpace(launchExe)
                        ? null
                        : new[] { Path.Combine(installLocation, launchExe) };

                    var candidates = DiscoverExecutableCandidates(installLocation, displayName, preferred, options, ct);
                    if (candidates.Count == 0) continue;

                    output.Add(BuildDiscoveredGame(GamePlatform.Epic, displayName, installLocation, candidates));
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }

        return anyDirExists;
    }

    public static (string DisplayName, string InstallLocation, string LaunchExecutable)? ParseEpicManifestItem(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("bIsIncompleteInstall", out var inc) && inc.ValueKind == JsonValueKind.True)
                return null;

            string appName = root.TryGetProperty("AppName", out var an) ? (an.GetString() ?? "") : "";
            string mainGameAppName = root.TryGetProperty("MainGameAppName", out var mg) ? (mg.GetString() ?? "") : "";
            if (!string.IsNullOrWhiteSpace(mainGameAppName) &&
                !string.IsNullOrWhiteSpace(appName) &&
                !string.Equals(mainGameAppName, appName, StringComparison.OrdinalIgnoreCase))
            {
                return null; // DLC or add-on manifest
            }

            if (root.TryGetProperty("AppCategories", out var cats) && cats.ValueKind == JsonValueKind.Array)
            {
                bool hasAnyCategory = false;
                bool isGame = false;
                bool isEngineOrPlugin = false;
                foreach (var c in cats.EnumerateArray())
                {
                    string? val = c.GetString();
                    if (string.IsNullOrWhiteSpace(val)) continue;
                    hasAnyCategory = true;
                    if (val.Equals("games", StringComparison.OrdinalIgnoreCase)) isGame = true;
                    if (val.Equals("engines", StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("plugins", StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("editors", StringComparison.OrdinalIgnoreCase) ||
                        val.Equals("modkits", StringComparison.OrdinalIgnoreCase))
                    {
                        isEngineOrPlugin = true;
                    }
                }
                if (isEngineOrPlugin || (hasAnyCategory && !isGame))
                    return null;
            }

            string displayName = root.TryGetProperty("DisplayName", out var dn) ? (dn.GetString()?.Trim() ?? "") : "";
            string installLoc = root.TryGetProperty("InstallLocation", out var il) ? (il.GetString()?.Trim() ?? "") : "";
            string launchExe = root.TryGetProperty("LaunchExecutable", out var le) ? (le.GetString()?.Trim() ?? "") : "";

            if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(installLoc))
                return null;

            return (displayName, NormalizeRegistryPath(installLoc), launchExe.Replace('/', '\\'));
        }
        catch
        {
            return null;
        }
    }

    #endregion

    #region Ubisoft Connect Discovery (Registry Installs + Uninstall DisplayName)

    private static bool DiscoverUbisoftGames(PlatformScanOptions options, List<DiscoveredPlatformGame> output, CancellationToken ct)
    {
        bool foundLauncher = false;
        var discoveredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string[] installRoots =
        {
            @"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs",
            @"SOFTWARE\Ubisoft\Launcher\Installs"
        };

        foreach (var regRoot in installRoots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = Registry.LocalMachine.OpenSubKey(regRoot, writable: false);
                if (baseKey is null) continue;
                foundLauncher = true;

                foreach (var subId in baseKey.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var sub = baseKey.OpenSubKey(subId, writable: false);
                        string? installDir = sub?.GetValue("InstallDir") as string;
                        if (string.IsNullOrWhiteSpace(installDir)) continue;

                        installDir = NormalizeRegistryPath(installDir);
                        if (!Directory.Exists(installDir) || !discoveredDirs.Add(NormalizeDirPath(installDir)))
                            continue;

                        string? displayName = null;
                        string? iconHint = null;
                        foreach (var uninstBase in new[]
                        {
                            $@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Uplay Install {subId}",
                            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Uplay Install {subId}"
                        })
                        {
                            using var uk = Registry.LocalMachine.OpenSubKey(uninstBase, writable: false);
                            if (uk is null) continue;
                            displayName ??= uk.GetValue("DisplayName") as string;
                            iconHint ??= uk.GetValue("DisplayIcon") as string;
                        }

                        if (string.IsNullOrWhiteSpace(displayName))
                            displayName = Path.GetFileName(installDir.TrimEnd('\\', '/'));

                        if (string.IsNullOrWhiteSpace(displayName) || IsNonGameTitle(displayName))
                            continue;

                        var preferred = ParseExecutableHint(iconHint);
                        var candidates = DiscoverExecutableCandidates(installDir, displayName, preferred, options, ct);
                        if (candidates.Count == 0) continue;

                        output.Add(BuildDiscoveredGame(GamePlatform.Ubisoft, displayName.Trim(), installDir, candidates));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        if (!foundLauncher)
        {
            foundLauncher = TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Ubisoft\Launcher", "InstallDir") is not null;
        }

        return foundLauncher;
    }

    #endregion

    #region EA App Discovery (Registry EA Games / Uninstall + __Installer\installerdata.xml)

    private static bool DiscoverEaGames(PlatformScanOptions options, List<DiscoveredPlatformGame> output, CancellationToken ct)
    {
        bool eaInstalled = TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\Electronic Arts\EA Desktop", "InstallLocation") is not null
            || TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Electronic Arts\EA Desktop", "InstallLocation") is not null
            || TryReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Origin", "ClientPath") is not null
            || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EA Desktop"));

        var entries = new List<(string DisplayName, string InstallDir, string? IconHint)>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddEntry(string? name, string? dir, string? iconHint)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            string norm = NormalizeRegistryPath(dir);
            if (!Directory.Exists(norm)) return;
            string key = NormalizeDirPath(norm);
            if (!seenDirs.Add(key)) return;

            string finalName = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(norm.TrimEnd('\\', '/')) : name.Trim();
            if (string.IsNullOrWhiteSpace(finalName) || IsNonGameTitle(finalName)) return;
            entries.Add((finalName, norm, iconHint));
        }

        // 1. Direct EA Games & Electronic Arts registry subkeys
        string[] eaRegRoots =
        {
            @"SOFTWARE\WOW6432Node\EA Games",
            @"SOFTWARE\EA Games",
            @"SOFTWARE\WOW6432Node\Electronic Arts",
            @"SOFTWARE\Electronic Arts"
        };

        foreach (var rootPath in eaRegRoots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = Registry.LocalMachine.OpenSubKey(rootPath, writable: false);
                if (baseKey is null) continue;
                foreach (var subName in baseKey.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsNonGameTitle(subName)) continue;
                    try
                    {
                        using var sub = baseKey.OpenSubKey(subName, writable: false);
                        if (sub is null) continue;
                        string? dir = sub.GetValue("Install Dir") as string
                            ?? sub.GetValue("InstallDir") as string
                            ?? sub.GetValue("InstallLocation") as string;
                        string? disp = sub.GetValue("DisplayName") as string ?? subName;
                        TryAddEntry(disp, dir, null);
                    }
                    catch { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // 2. Windows Uninstall registry entries published by Electronic Arts / containing __Installer\installerdata.xml
        string[] uninstallRoots =
        {
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var uRoot in uninstallRoots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var baseKey = Registry.LocalMachine.OpenSubKey(uRoot, writable: false);
                if (baseKey is null) continue;
                foreach (var subName in baseKey.GetSubKeyNames())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var sub = baseKey.OpenSubKey(subName, writable: false);
                        if (sub is null) continue;
                        string? publisher = sub.GetValue("Publisher") as string;
                        string? installLoc = sub.GetValue("InstallLocation") as string;
                        if (string.IsNullOrWhiteSpace(installLoc)) continue;

                        bool isEaPub = !string.IsNullOrWhiteSpace(publisher) &&
                            (publisher.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase) ||
                             publisher.Equals("EA", StringComparison.OrdinalIgnoreCase));

                        string normLoc = NormalizeRegistryPath(installLoc);
                        bool hasEaInstallerXml = Directory.Exists(normLoc) &&
                            File.Exists(Path.Combine(normLoc, "__Installer", "installerdata.xml"));

                        if (!isEaPub && !hasEaInstallerXml) continue;

                        string? displayName = sub.GetValue("DisplayName") as string;
                        string? iconHint = sub.GetValue("DisplayIcon") as string;
                        TryAddEntry(displayName, normLoc, iconHint);
                    }
                    catch { }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        if (entries.Count > 0) eaInstalled = true;

        foreach (var (displayName, installDir, iconHint) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var preferred = new List<string>();
            string xmlPath = Path.Combine(installDir, "__Installer", "installerdata.xml");
            if (File.Exists(xmlPath))
            {
                try
                {
                    string xml = File.ReadAllText(xmlPath);
                    foreach (var relExe in ParseEaInstallerDataXml(xml))
                        preferred.Add(Path.Combine(installDir, relExe));
                }
                catch { }
            }
            var iconHints = ParseExecutableHint(iconHint);
            if (iconHints is not null) preferred.AddRange(iconHints);

            var candidates = DiscoverExecutableCandidates(installDir, displayName, preferred, options, ct);
            if (candidates.Count == 0) continue;

            output.Add(BuildDiscoveredGame(GamePlatform.EA, displayName, installDir, candidates));
        }

        return eaInstalled;
    }

    public static List<string> ParseEaInstallerDataXml(string xmlContent)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(xmlContent)) return results;
        try
        {
            var doc = XDocument.Parse(xmlContent);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fp in doc.Descendants().Where(e => e.Name.LocalName.Equals("filePath", StringComparison.OrdinalIgnoreCase)))
            {
                string raw = fp.Value.Trim();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                // Strip leading registry/installdir placeholders like "[HKEY_LOCAL_MACHINE\...\Install Dir]BF2042.exe"
                int closeBracket = raw.LastIndexOf(']');
                if (closeBracket >= 0 && closeBracket + 1 < raw.Length)
                    raw = raw[(closeBracket + 1)..];
                raw = raw.TrimStart('\\', '/').Replace('/', '\\');
                if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && seen.Add(raw))
                    results.Add(raw);
            }
        }
        catch { }
        return results;
    }

    #endregion

    #region Bounded Executable Discovery & Heuristic Ranking

    public static List<DiscoveredExecutableCandidate> DiscoverExecutableCandidates(
        string gameRootDir,
        string gameName,
        IReadOnlyList<string>? preferredRelativeOrFullPaths,
        PlatformScanOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new PlatformScanOptions();
        if (string.IsNullOrWhiteSpace(gameRootDir) || !Directory.Exists(gameRootDir))
            return new List<DiscoveredExecutableCandidate>();

        using var dirCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (options.PerDirectoryTimeoutMs > 0)
            dirCts.CancelAfter(options.PerDirectoryTimeoutMs);
        var token = dirCts.Token;

        var preferredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collectedExePaths = new List<(string FullPath, int Depth)>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (preferredRelativeOrFullPaths is not null)
        {
            foreach (var p in preferredRelativeOrFullPaths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                string full = Path.IsPathRooted(p) ? p : Path.Combine(gameRootDir, p);
                try
                {
                    full = Path.GetFullPath(full);
                    if (full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                    {
                        preferredPaths.Add(full);
                        if (seenFiles.Add(full))
                            collectedExePaths.Add((full, 0));
                    }
                }
                catch { }
            }
        }

        // Iterative BFS with strict depth cap, reparse-point skipping, and visited-file cap
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((gameRootDir, 0));
        int visitedFiles = 0;

        while (queue.Count > 0 && visitedFiles < options.MaxFilesPerGameDir)
        {
            if (token.IsCancellationRequested) break;
            var (currentDir, depth) = queue.Dequeue();

            try
            {
                foreach (var file in Directory.EnumerateFiles(currentDir))
                {
                    if (token.IsCancellationRequested) break;
                    visitedFiles++;
                    if (visitedFiles > options.MaxFilesPerGameDir) break;

                    if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (seenFiles.Add(file))
                        collectedExePaths.Add((file, depth));
                }
            }
            catch { }

            if (depth >= options.MaxDepth || visitedFiles >= options.MaxFilesPerGameDir || token.IsCancellationRequested)
                continue;

            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(currentDir))
                {
                    if (token.IsCancellationRequested) break;
                    string subName = Path.GetFileName(subDir);
                    if (string.IsNullOrEmpty(subName) || IgnoredSubdirectoryNames.Contains(subName))
                        continue;

                    try
                    {
                        var attrs = File.GetAttributes(subDir);
                        // NEVER follow symlinks / directory junctions / mount points
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch { continue; }

                    queue.Enqueue((subDir, depth + 1));
                }
            }
            catch { }
        }

        if (collectedExePaths.Count == 0)
            return new List<DiscoveredExecutableCandidate>();

        var nameTokens = ExtractTokens(gameName);
        var scoredByProc = new Dictionary<string, DiscoveredExecutableCandidate>(StringComparer.OrdinalIgnoreCase);

        foreach (var (fullPath, depth) in collectedExePaths)
        {
            string fileName = Path.GetFileName(fullPath);
            string stem = Path.GetFileNameWithoutExtension(fullPath);
            bool isPreferred = preferredPaths.Contains(fullPath);

            if (!isPreferred && IsExcludedExecutable(fileName))
                continue;
            // Even if manifest-listed, still skip hard-excluded crash/uninstaller/redist helpers
            if (isPreferred && IsHardExcludedEvenIfPreferred(fileName))
                continue;

            int score = ScoreExecutableCandidate(fullPath, stem, depth, isPreferred, nameTokens);
            string procKey = AppBindingEvaluator.NormalizeProcessKey(fileName);
            if (string.IsNullOrEmpty(procKey)) continue;

            if (!scoredByProc.TryGetValue(procKey, out var existing) || score > existing.Score)
                scoredByProc[procKey] = new DiscoveredExecutableCandidate(fileName, fullPath, score);
        }

        return scoredByProc.Values
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
    }

    private static int ScoreExecutableCandidate(string fullPath, string stem, int depth, bool isPreferred, HashSet<string> gameNameTokens)
    {
        int score = 0;
        string lowerStem = stem.ToLowerInvariant();
        string lowerPath = fullPath.ToLowerInvariant();

        // Unreal Engine actual runtime shipping executable is almost always the real game process
        if (lowerStem.EndsWith("-win64-shipping") || lowerStem.EndsWith("-wingdk-shipping") || lowerStem.EndsWith("-shipping"))
            score += 125;

        if (isPreferred)
            score += 65;

        if (lowerPath.Contains(@"\win64\") || lowerPath.Contains(@"\x64\") || lowerPath.Contains(@"\bin\"))
            score += 20;

        // Depth preference (shallower is usually cleaner unless Shipping binary)
        score += depth switch { 0 => 16, 1 => 10, 2 => 5, _ => 0 };

        // Demote launchers / settings / editors / servers so real game exe wins over wrapper
        foreach (var demoted in DemotedExeSubstrings)
        {
            if (lowerStem.Contains(demoted))
            {
                score -= 95;
                break;
            }
        }

        // Token similarity between game title and exe name
        if (gameNameTokens.Count > 0)
        {
            var exeTokens = ExtractTokens(stem);
            int overlap = exeTokens.Count(t => gameNameTokens.Contains(t));
            if (overlap > 0)
                score += Math.Min(50, overlap * 24);
            else
            {
                string compactGame = string.Concat(gameNameTokens);
                string compactExe = string.Concat(exeTokens);
                if (compactExe.Length >= 3 && (compactGame.Contains(compactExe) || compactExe.Contains(compactGame)))
                    score += 36;
            }
        }

        // Binary size heuristic: real games are usually multi-MB, stubs/bootstrappers are <500KB
        try
        {
            long len = new FileInfo(fullPath).Length;
            if (len >= 15_000_000) score += 42;
            else if (len >= 3_000_000) score += 24;
            else if (len >= 800_000) score += 8;
            else if (len < 400_000) score -= 24;
        }
        catch { }

        return score;
    }

    private static bool IsExcludedExecutable(string fileName)
    {
        string lower = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(lower)) return true;
        foreach (var bad in ExcludedExeSubstrings)
        {
            if (lower.Contains(bad))
                return true;
        }
        return false;
    }

    private static bool IsHardExcludedEvenIfPreferred(string fileName)
    {
        string lower = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        return lower.Contains("unins") || lower.Contains("redist") || lower.Contains("crashreport") || lower.Contains("crashhandler");
    }

    private static bool IsNonGameTitle(string title)
    {
        string lower = title.Trim().ToLowerInvariant();
        foreach (var kw in NonGameTitleKeywords)
        {
            if (lower.Contains(kw))
                return true;
        }
        return false;
    }

    private static HashSet<string> ExtractTokens(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TokenRegex().Matches(text))
        {
            string tok = m.Value.ToLowerInvariant();
            if (tok.Length >= 2 && tok is not ("the" or "and" or "for" or "win64" or "x64" or "exe" or "game" or "shipping"))
                set.Add(tok);
        }
        return set;
    }

    [GeneratedRegex("[A-Za-z0-9]+")]
    private static partial Regex TokenRegex();

    #endregion

    #region Helpers

    private static DiscoveredPlatformGame BuildDiscoveredGame(
        GamePlatform platform,
        string gameName,
        string installDir,
        List<DiscoveredExecutableCandidate> candidates)
    {
        var top = candidates[0];
        return new DiscoveredPlatformGame(
            platform,
            GetPlatformDisplayName(platform),
            gameName,
            installDir,
            top.FullPath,
            top.FileName,
            candidates);
    }

    private static string? TryReadRegistryString(RegistryHive hive, string subKeyPath, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch { return null; }
    }

    private static string NormalizeRegistryPath(string raw)
        => raw.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');

    private static string NormalizeDirPath(string dir)
    {
        try { return Path.GetFullPath(dir).TrimEnd('\\', '/').ToLowerInvariant(); }
        catch { return dir.Trim().TrimEnd('\\', '/').ToLowerInvariant(); }
    }

    private static IReadOnlyList<string>? ParseExecutableHint(string? rawHint)
    {
        if (string.IsNullOrWhiteSpace(rawHint)) return null;
        string cleaned = rawHint.Trim().Trim('"');
        int comma = cleaned.IndexOf(',');
        if (comma > 0) cleaned = cleaned[..comma].Trim().Trim('"');
        if (cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return new[] { cleaned };
        return null;
    }

    #endregion
}
