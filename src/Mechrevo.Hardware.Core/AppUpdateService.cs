using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mechrevo.Hardware.Core;

/// <summary>
/// Semantic version (Major.Minor.Patch[-Prerelease]) with strict SemVer 2.0 comparison.
/// </summary>
public readonly record struct SemVersion(int Major, int Minor, int Patch, string PreRelease = "") : IComparable<SemVersion>
{
    public bool IsPreRelease => !string.IsNullOrEmpty(PreRelease);

    public string ToDisplayString() => IsPreRelease
        ? $"v{Major}.{Minor}.{Patch}-{PreRelease}"
        : $"v{Major}.{Minor}.{Patch}";

    public string ToBareString() => IsPreRelease
        ? $"{Major}.{Minor}.{Patch}-{PreRelease}"
        : $"{Major}.{Minor}.{Patch}";

    public override string ToString() => ToBareString();

    public static bool TryParse(string? raw, out SemVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        // Strip SemVer build metadata (+sha...)
        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
            s = s[..plusIdx];

        string preRelease = "";
        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            preRelease = s[(dashIdx + 1)..].Trim();
            s = s[..dashIdx];
        }

        var parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4) return false;

        if (!int.TryParse(parts[0], out int major) || major < 0) return false;
        if (!int.TryParse(parts[1], out int minor) || minor < 0) return false;
        int patch = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0)) return false;

        version = new SemVersion(major, minor, patch, preRelease);
        return true;
    }

    public int CompareTo(SemVersion other)
    {
        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        // Stable release > pre-release of the same Major.Minor.Patch
        if (!IsPreRelease && !other.IsPreRelease) return 0;
        if (!IsPreRelease) return 1;
        if (!other.IsPreRelease) return -1;

        var leftIds = PreRelease.Split('.');
        var rightIds = other.PreRelease.Split('.');
        int count = Math.Min(leftIds.Length, rightIds.Length);
        for (int i = 0; i < count; i++)
        {
            bool leftNum = int.TryParse(leftIds[i], out int li);
            bool rightNum = int.TryParse(rightIds[i], out int ri);
            if (leftNum && rightNum)
            {
                cmp = li.CompareTo(ri);
                if (cmp != 0) return cmp;
            }
            else if (leftNum != rightNum)
            {
                // Numeric identifiers always have lower precedence than non-numeric identifiers
                return leftNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(leftIds[i], rightIds[i]);
                if (cmp != 0) return cmp;
            }
        }
        return leftIds.Length.CompareTo(rightIds.Length);
    }

    public static bool operator >(SemVersion left, SemVersion right) => left.CompareTo(right) > 0;
    public static bool operator <(SemVersion left, SemVersion right) => left.CompareTo(right) < 0;
    public static bool operator >=(SemVersion left, SemVersion right) => left.CompareTo(right) >= 0;
    public static bool operator <=(SemVersion left, SemVersion right) => left.CompareTo(right) <= 0;
}

/// <summary>
/// Central version accessor driven by Directory.Build.props assembly metadata.
/// </summary>
public static class AppVersionInfo
{
    public const string GitHubOwner = "XinLinYu";
    public const string GitHubRepo = "mechrevo-console";
    public const string GitHubRepoSlug = $"{GitHubOwner}/{GitHubRepo}";
    public const string GitHubProfileUrl = $"https://github.com/{GitHubOwner}";
    public const string GitHubRepoUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases/latest";
    public const string ReleasesPageUrl = $"{GitHubRepoUrl}/releases";

    public static SemVersion CurrentSemVersion { get; } = ResolveCurrentVersion();
    public static string CurrentVersionString => CurrentSemVersion.ToBareString();
    public static string DisplayVersion => CurrentSemVersion.ToDisplayString();

    private static SemVersion ResolveCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppVersionInfo).Assembly;
        var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (SemVersion.TryParse(infoAttr?.InformationalVersion, out var parsedInfo))
            return parsedInfo;

        var v = asm.GetName().Version;
        if (v is not null)
            return new SemVersion(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

        return new SemVersion(1, 0, 0);
    }
}

public enum UpdateStage
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    UpdateAvailable = 3,
    Downloading = 4,
    Verifying = 5,
    ReadyToInstall = 6,
    Failed = 7
}

public sealed record UpdateReleaseInfo
{
    public string TagName { get; init; } = "";
    public SemVersion Version { get; init; }
    public string Title { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public string HtmlUrl { get; init; } = AppVersionInfo.ReleasesPageUrl;
    public DateTimeOffset? PublishedAt { get; init; }
    public string InstallerAssetName { get; init; } = "";
    public string InstallerDownloadUrl { get; init; } = "";
    public long InstallerSizeBytes { get; init; }
    public string ExpectedSha256 { get; init; } = "";
}

public sealed record UpdateStateSnapshot
{
    public UpdateStage Stage { get; init; } = UpdateStage.Idle;
    public SemVersion CurrentVersion { get; init; } = AppVersionInfo.CurrentSemVersion;
    public UpdateReleaseInfo? Release { get; init; }
    public double DownloadProgressPercent { get; init; }
    public long DownloadedBytes { get; init; }
    public long TotalBytes { get; init; }
    public string VerifiedInstallerPath { get; init; } = "";
    public string StatusMessage { get; init; } = "";
    public string ErrorMessage { get; init; } = "";
    public bool IsManualCheck { get; init; }

    public bool HasActiveUpdate =>
        Release is not null &&
        Stage is UpdateStage.UpdateAvailable or UpdateStage.Downloading or UpdateStage.Verifying or UpdateStage.ReadyToInstall;
}

/// <summary>
/// Checks GitHub Releases on startup (or manually), automatically downloads the verified
/// Inno Setup installer into a local cache directory with deduplication &amp; SHA-256 verification,
/// and launches the installer on explicit user confirmation.
/// </summary>
public sealed class GitHubReleaseUpdater : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly SemVersion _currentVersion;
    private readonly string _latestReleaseApiUrl;
    private readonly Func<string> _updatesDirectoryProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private UpdateStateSnapshot _currentState;

    public UpdateStateSnapshot CurrentState => _currentState;
    public event Action<UpdateStateSnapshot>? StateChanged;

    public GitHubReleaseUpdater(
        HttpClient? httpClient = null,
        SemVersion? currentVersion = null,
        string? latestReleaseApiUrl = null,
        Func<string>? updatesDirectoryProvider = null)
    {
        _currentVersion = currentVersion ?? AppVersionInfo.CurrentSemVersion;
        _latestReleaseApiUrl = string.IsNullOrWhiteSpace(latestReleaseApiUrl)
            ? AppVersionInfo.LatestReleaseApiUrl
            : latestReleaseApiUrl;
        _updatesDirectoryProvider = updatesDirectoryProvider ?? ConsolePaths.GetWritableUpdatesDirectory;

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseProxy = true
            };
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(15)
            };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MechrevoConsole", _currentVersion.ToBareString()));
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            _ownsHttpClient = true;
        }

        _currentState = new UpdateStateSnapshot
        {
            Stage = UpdateStage.Idle,
            CurrentVersion = _currentVersion,
            StatusMessage = $"当前版本 {_currentVersion.ToDisplayString()}"
        };
    }

    public async Task<UpdateStateSnapshot> CheckAndAutoDownloadAsync(bool isManual = false, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
            return _currentState;

        try
        {
            // Keep existing ready installer intact if a silent check fires while already ready
            if (!isManual && _currentState.Stage == UpdateStage.ReadyToInstall &&
                !string.IsNullOrEmpty(_currentState.VerifiedInstallerPath) &&
                File.Exists(_currentState.VerifiedInstallerPath))
            {
                return _currentState;
            }

            PublishState(_currentState with
            {
                Stage = UpdateStage.Checking,
                IsManualCheck = isManual,
                ErrorMessage = "",
                StatusMessage = "正在检查新版本..."
            });

            using var metaCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            metaCts.CancelAfter(TimeSpan.FromSeconds(20));

            using var req = new HttpRequestMessage(HttpMethod.Get, _latestReleaseApiUrl);
            if (req.Headers.UserAgent.Count == 0)
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("MechrevoConsole", _currentVersion.ToBareString()));
            if (req.Headers.Accept.Count == 0)
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, metaCts.Token);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                WriteLog("GitHub Releases returned 404 (no published release yet).");
                return PublishState(new UpdateStateSnapshot
                {
                    Stage = UpdateStage.UpToDate,
                    CurrentVersion = _currentVersion,
                    IsManualCheck = isManual,
                    StatusMessage = $"当前已是最新版本 ({_currentVersion.ToDisplayString()})"
                });
            }

            if (!resp.IsSuccessStatusCode)
            {
                string msg = $"检查更新失败 (HTTP {(int)resp.StatusCode})";
                WriteLog($"{msg} from {_latestReleaseApiUrl}");
                return PublishState(new UpdateStateSnapshot
                {
                    Stage = UpdateStage.Failed,
                    CurrentVersion = _currentVersion,
                    IsManualCheck = isManual,
                    StatusMessage = msg,
                    ErrorMessage = msg
                });
            }

            string json = await resp.Content.ReadAsStringAsync(metaCts.Token);
            var parsed = ParseGitHubReleaseJson(json, out string? sha256SumsUrl, out string? parseError);
            if (parsed is null)
            {
                string msg = parseError ?? "无法解析远程版本信息";
                WriteLog($"Parse failed: {msg}");
                return PublishState(new UpdateStateSnapshot
                {
                    Stage = UpdateStage.Failed,
                    CurrentVersion = _currentVersion,
                    IsManualCheck = isManual,
                    StatusMessage = msg,
                    ErrorMessage = msg
                });
            }

            if (parsed.Version <= _currentVersion)
            {
                WriteLog($"Up to date: current={_currentVersion.ToDisplayString()}, remote={parsed.Version.ToDisplayString()}");
                return PublishState(new UpdateStateSnapshot
                {
                    Stage = UpdateStage.UpToDate,
                    CurrentVersion = _currentVersion,
                    Release = parsed,
                    IsManualCheck = isManual,
                    StatusMessage = $"当前已是最新版本 ({_currentVersion.ToDisplayString()})"
                });
            }

            // Resolve expected SHA-256 checksum (prefer SHA256SUMS.txt, fallback to GitHub asset digest)
            string expectedSha = parsed.ExpectedSha256;
            if (string.IsNullOrEmpty(expectedSha) && !string.IsNullOrEmpty(sha256SumsUrl))
            {
                expectedSha = await FetchExpectedSha256Async(sha256SumsUrl, parsed.InstallerAssetName, metaCts.Token) ?? "";
            }

            if (!IsValidSha256Hex(expectedSha))
            {
                string msg = $"发现新版本 {parsed.Version.ToDisplayString()}，但缺少有效的 SHA-256 校验文件，已取消自动下载。";
                WriteLog(msg);
                return PublishState(new UpdateStateSnapshot
                {
                    Stage = UpdateStage.Failed,
                    CurrentVersion = _currentVersion,
                    Release = parsed,
                    IsManualCheck = isManual,
                    StatusMessage = msg,
                    ErrorMessage = msg
                });
            }

            var release = parsed with { ExpectedSha256 = expectedSha.ToLowerInvariant() };

            string updatesDir = _updatesDirectoryProvider();
            Directory.CreateDirectory(updatesDir);
            string safeFileName = Path.GetFileName(release.InstallerAssetName);
            string targetPath = Path.Combine(updatesDir, safeFileName);

            CleanupStaleCachedInstallers(updatesDir, safeFileName);

            // Cache hit: already downloaded & hash-verified in a previous session
            if (File.Exists(targetPath))
            {
                string cachedHash = await ComputeFileSha256Async(targetPath, ct);
                if (string.Equals(cachedHash, release.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    long cachedLen = new FileInfo(targetPath).Length;
                    WriteLog($"Cache hit for {release.Version.ToDisplayString()}: {targetPath}");
                    return PublishState(new UpdateStateSnapshot
                    {
                        Stage = UpdateStage.ReadyToInstall,
                        CurrentVersion = _currentVersion,
                        Release = release,
                        DownloadProgressPercent = 100,
                        DownloadedBytes = cachedLen,
                        TotalBytes = cachedLen,
                        VerifiedInstallerPath = targetPath,
                        IsManualCheck = isManual,
                        StatusMessage = $"新版本 {release.Version.ToDisplayString()} 已下载就绪，点击即可升级"
                    });
                }

                try { File.Delete(targetPath); } catch { }
            }

            // Signal update available & begin background download
            PublishState(new UpdateStateSnapshot
            {
                Stage = UpdateStage.UpdateAvailable,
                CurrentVersion = _currentVersion,
                Release = release,
                TotalBytes = release.InstallerSizeBytes,
                IsManualCheck = isManual,
                StatusMessage = $"发现新版本 {release.Version.ToDisplayString()}，准备后台下载..."
            });

            string partPath = targetPath + ".part";
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }

            using var dlReq = new HttpRequestMessage(HttpMethod.Get, release.InstallerDownloadUrl);
            if (dlReq.Headers.UserAgent.Count == 0)
                dlReq.Headers.UserAgent.Add(new ProductInfoHeaderValue("MechrevoConsole", _currentVersion.ToBareString()));

            using var dlResp = await _http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!dlResp.IsSuccessStatusCode)
            {
                string msg = $"下载新版本失败 (HTTP {(int)dlResp.StatusCode})";
                WriteLog(msg);
                return PublishState(new UpdateStateSnapshot
                {
                    Stage = UpdateStage.Failed,
                    CurrentVersion = _currentVersion,
                    Release = release,
                    IsManualCheck = isManual,
                    StatusMessage = msg,
                    ErrorMessage = msg
                });
            }

            long totalBytes = dlResp.Content.Headers.ContentLength ?? release.InstallerSizeBytes;
            PublishState(new UpdateStateSnapshot
            {
                Stage = UpdateStage.Downloading,
                CurrentVersion = _currentVersion,
                Release = release,
                DownloadProgressPercent = 0,
                DownloadedBytes = 0,
                TotalBytes = totalBytes,
                IsManualCheck = isManual,
                StatusMessage = $"正在后台下载 {release.Version.ToDisplayString()} (0%)..."
            });

            await using (var remoteStream = await dlResp.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                double lastReportedPct = -1;
                long lastReportTick = Environment.TickCount64;

                while (true)
                {
                    int read = await remoteStream.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;

                    double pct = totalBytes > 0 ? Math.Clamp(downloaded * 100.0 / totalBytes, 0, 100) : 0;
                    long now = Environment.TickCount64;
                    if (pct - lastReportedPct >= 2.0 || now - lastReportTick >= 250 || downloaded == totalBytes)
                    {
                        lastReportedPct = pct;
                        lastReportTick = now;
                        PublishState(new UpdateStateSnapshot
                        {
                            Stage = UpdateStage.Downloading,
                            CurrentVersion = _currentVersion,
                            Release = release,
                            DownloadProgressPercent = pct,
                            DownloadedBytes = downloaded,
                            TotalBytes = totalBytes,
                            IsManualCheck = isManual,
                            StatusMessage = totalBytes > 0
                                ? $"正在后台下载 {release.Version.ToDisplayString()} ({pct:0}%)..."
                                : $"正在后台下载 {release.Version.ToDisplayString()} ({FormatMegabytes(downloaded)} MB)..."
                        });
                    }
                }
            }

            PublishState(new UpdateStateSnapshot
            {
                Stage = UpdateStage.Verifying,
                CurrentVersion = _currentVersion,
                Release = release,
                DownloadProgressPercent = 100,
                DownloadedBytes = totalBytes,
                TotalBytes = totalBytes,
                IsManualCheck = isManual,
                StatusMessage = $"正在校验 {release.Version.ToDisplayString()} 安装包完整性..."
            });

            string actualHash = await ComputeFileSha256Async(partPath, ct);
            if (!string.Equals(actualHash, release.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(partPath); } catch { }
                string msg = $"安装包 SHA-256 校验未通过，已丢弃损坏文件。";
                WriteLog($"{msg} expected={release.ExpectedSha256}, actual={actualHash}");
                return PublishState(new UpdateStateSnapshot
                {
                    Stage = UpdateStage.Failed,
                    CurrentVersion = _currentVersion,
                    Release = release,
                    IsManualCheck = isManual,
                    StatusMessage = msg,
                    ErrorMessage = msg
                });
            }

            File.Move(partPath, targetPath, overwrite: true);
            long finalSize = new FileInfo(targetPath).Length;
            WriteLog($"Verified update installer ready: {targetPath} (sha256={actualHash})");

            return PublishState(new UpdateStateSnapshot
            {
                Stage = UpdateStage.ReadyToInstall,
                CurrentVersion = _currentVersion,
                Release = release,
                DownloadProgressPercent = 100,
                DownloadedBytes = finalSize,
                TotalBytes = finalSize,
                VerifiedInstallerPath = targetPath,
                IsManualCheck = isManual,
                StatusMessage = $"新版本 {release.Version.ToDisplayString()} 已下载就绪，点击即可升级"
            });
        }
        catch (OperationCanceledException)
        {
            WriteLog("Update check/download cancelled or timed out.");
            return PublishState(new UpdateStateSnapshot
            {
                Stage = UpdateStage.Failed,
                CurrentVersion = _currentVersion,
                Release = _currentState.Release,
                IsManualCheck = isManual,
                StatusMessage = "检查更新超时，稍后重试",
                ErrorMessage = "网络请求超时"
            });
        }
        catch (Exception ex)
        {
            WriteLog($"Update error: {ex.Message}");
            return PublishState(new UpdateStateSnapshot
            {
                Stage = UpdateStage.Failed,
                CurrentVersion = _currentVersion,
                Release = _currentState.Release,
                IsManualCheck = isManual,
                StatusMessage = $"检查更新失败：{ex.Message}",
                ErrorMessage = ex.Message
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public static UpdateReleaseInfo? ParseGitHubReleaseJson(string json, out string? sha256SumsUrl, out string? error)
    {
        sha256SumsUrl = null;
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
            {
                error = "远程版本为草稿，已忽略";
                return null;
            }
            if (root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True)
            {
                error = "远程版本为预发布版，已忽略";
                return null;
            }

            string tagName = root.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "").Trim() : "";
            if (!SemVersion.TryParse(tagName, out var semVer))
            {
                error = $"无法识别远程版本号：{tagName}";
                return null;
            }

            string title = root.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? "").Trim() : "";
            if (string.IsNullOrWhiteSpace(title)) title = semVer.ToDisplayString();

            string body = root.TryGetProperty("body", out var bodyProp) ? (bodyProp.GetString() ?? "").Trim() : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? (urlProp.GetString() ?? AppVersionInfo.ReleasesPageUrl) : AppVersionInfo.ReleasesPageUrl;
            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubProp) &&
                pubProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(pubProp.GetString(), out var dto))
            {
                publishedAt = dto;
            }

            string installerName = "";
            string installerUrl = "";
            long installerSize = 0;
            string digestSha256 = "";

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    string aName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    string aUrl = asset.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? "") : "";
                    long aSize = asset.TryGetProperty("size", out var asz) && asz.TryGetInt64(out long sz) ? sz : 0;

                    if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(aUrl))
                        continue;

                    if (aName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                        (aName.Contains("sha256", StringComparison.OrdinalIgnoreCase) && aName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                    {
                        sha256SumsUrl = aUrl;
                        continue;
                    }

                    if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        bool isPreferredSetup = aName.Contains("Setup", StringComparison.OrdinalIgnoreCase);
                        if (string.IsNullOrEmpty(installerUrl) || isPreferredSetup)
                        {
                            installerName = aName;
                            installerUrl = aUrl;
                            installerSize = aSize;
                            digestSha256 = ExtractSha256FromGitHubDigest(
                                asset.TryGetProperty("digest", out var dg) ? dg.GetString() : null);
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(installerUrl))
            {
                error = $"版本 {semVer.ToDisplayString()} 未附带 Windows 安装包 (.exe)";
                return null;
            }

            return new UpdateReleaseInfo
            {
                TagName = tagName,
                Version = semVer,
                Title = title,
                ReleaseNotes = body,
                HtmlUrl = htmlUrl,
                PublishedAt = publishedAt,
                InstallerAssetName = installerName,
                InstallerDownloadUrl = installerUrl,
                InstallerSizeBytes = installerSize,
                ExpectedSha256 = digestSha256
            };
        }
        catch (Exception ex)
        {
            error = $"解析 GitHub Release JSON 失败：{ex.Message}";
            return null;
        }
    }

    public static string? ParseSha256SumsForFile(string sumsContent, string targetFileName)
    {
        if (string.IsNullOrWhiteSpace(sumsContent) || string.IsNullOrWhiteSpace(targetFileName))
            return null;

        string targetBase = Path.GetFileName(targetFileName.Trim());
        var lines = sumsContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length < 66 || line.StartsWith('#')) continue;

            // Format: "<64-hex>  <filename>" or "<64-hex> *<filename>" or "<64-hex> <filename>"
            int firstSpace = line.IndexOfAny(new[] { ' ', '\t' });
            if (firstSpace != 64) continue;

            string hash = line[..64];
            if (!IsValidSha256Hex(hash)) continue;

            string filePart = line[64..].Trim().TrimStart('*').Trim();
            string candidateBase = Path.GetFileName(filePart);
            if (string.Equals(candidateBase, targetBase, StringComparison.OrdinalIgnoreCase))
                return hash.ToLowerInvariant();
        }
        return null;
    }

    public static string FormatMegabytes(long bytes)
    {
        if (bytes <= 0) return "0.0";
        return (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);
    }

    public static string FormatReleaseNotesForDisplay(string? rawMarkdown)
    {
        if (string.IsNullOrWhiteSpace(rawMarkdown)) return "";

        var sb = new StringBuilder();
        bool inCodeFence = false;
        var lines = rawMarkdown.Replace("\r\n", "\n").Split('\n');
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
                continue;
            }
            if (inCodeFence) continue;
            if (line.Trim() is "---" or "***") continue;

            // Skip raw SHA-256 heading line since updater already verifies SHA-256 automatically
            if (line.Contains("安全校验（SHA-256）", StringComparison.OrdinalIgnoreCase))
                continue;

            string cleaned = Regex.Replace(line, @"^\s*#{1,6}\s+", "");
            cleaned = Regex.Replace(cleaned, @"\*\*([^*]+)\*\*", "$1");
            cleaned = cleaned.Replace("`", "");
            cleaned = Regex.Replace(cleaned, @"^\s*[-*]\s+", "• ");
            cleaned = Regex.Replace(cleaned, @"\[([^\]]+)\]\([^)]+\)", "$1");

            if (string.IsNullOrWhiteSpace(cleaned))
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n", StringComparison.Ordinal))
                    sb.Append('\n');
                continue;
            }

            sb.AppendLine(cleaned.Trim());
        }

        return sb.ToString().Trim();
    }

    public static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 64) return false;
        foreach (char c in hex)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Re-verifies SHA-256 and launches the Inno Setup installer with /SILENT /MECHREVO_AUTOUPDATE=1
    /// (automatic overwrite progress bar; still pops up interactive confirmation if Uninstall-Reinstall is required).
    /// </summary>
    public static async Task<(bool Launched, bool UserCancelledUac, string Message, Process? Process)> LaunchVerifiedInstallerAsync(
        string installerPath,
        string expectedSha256,
        bool silentOverwriteMode = true)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
                return (false, false, "未找到已下载的安装程序，请重新检查更新。", null);

            if (IsValidSha256Hex(expectedSha256))
            {
                string currentHash = await ComputeFileSha256Async(installerPath);
                if (!string.Equals(currentHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    return (false, false, "安装程序校验失败，文件可能已被修改，请重新下载。", null);
            }

            string args = silentOverwriteMode
                ? "/SILENT /MECHREVO_AUTOUPDATE=1"
                : "/MECHREVO_AUTOUPDATE=1";

            var psi = new ProcessStartInfo(installerPath, args)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? ""
            };

            var proc = Process.Start(psi);
            if (proc is null)
                return (false, false, "无法启动安装程序。", null);

            WriteLog($"Launched verified update installer: {installerPath} {args}");
            return (true, false, "安装程序已启动", proc);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, true, "已取消管理员授权，本次更新未执行。", null);
        }
        catch (Exception ex)
        {
            WriteLog($"LaunchVerifiedInstallerAsync failed: {ex.Message}");
            return (false, false, $"启动安装程序失败：{ex.Message}", null);
        }
    }

    private async Task<string?> FetchExpectedSha256Async(string sumsUrl, string targetAssetName, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, sumsUrl);
            if (req.Headers.UserAgent.Count == 0)
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("MechrevoConsole", _currentVersion.ToBareString()));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string content = await resp.Content.ReadAsStringAsync(ct);
            return ParseSha256SumsForFile(content, targetAssetName);
        }
        catch (Exception ex)
        {
            WriteLog($"Failed to fetch SHA256SUMS.txt: {ex.Message}");
            return null;
        }
    }

    private static string ExtractSha256FromGitHubDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return "";
        const string prefix = "sha256:";
        if (digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string hex = digest[prefix.Length..].Trim();
            if (IsValidSha256Hex(hex)) return hex.ToLowerInvariant();
        }
        return "";
    }

    private static void CleanupStaleCachedInstallers(string updatesDir, string keepFileName)
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(updatesDir))
            {
                string name = Path.GetFileName(path);
                if (string.Equals(name, keepFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(path); } catch { }
                }
            }
        }
        catch { }
    }

    private UpdateStateSnapshot PublishState(UpdateStateSnapshot snapshot)
    {
        _currentState = snapshot;
        StateChanged?.Invoke(snapshot);
        return snapshot;
    }

    private static void WriteLog(string message)
    {
        try
        {
            Directory.CreateDirectory(ConsolePaths.LogsDirectory);
            File.AppendAllText(ConsolePaths.UpdateLogPath, $"[{DateTime.Now:O}] {message}\n");
        }
        catch { }
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
