using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mechrevo.Hardware.Core;
using Xunit;

namespace Mechrevo.Hardware.Tests;

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    public int RequestCount { get; private set; }
    public List<string> RequestedUrls { get; } = new();

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        RequestedUrls.Add(request.RequestUri?.ToString() ?? "");
        return Task.FromResult(_responder(request));
    }
}

public class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MechrevoConsoleUpdateTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("v1.0.0", 1, 0, 0, "")]
    [InlineData("1.2.3", 1, 2, 3, "")]
    [InlineData("v2.4.1.0", 2, 4, 1, "")]
    [InlineData("1.3.0-beta.2+abcdef", 1, 3, 0, "beta.2")]
    public void SemVersion_ParsesValidFormats(string raw, int maj, int min, int pat, string pre)
    {
        Assert.True(SemVersion.TryParse(raw, out var v));
        Assert.Equal(maj, v.Major);
        Assert.Equal(min, v.Minor);
        Assert.Equal(pat, v.Patch);
        Assert.Equal(pre, v.PreRelease);
    }

    [Fact]
    public void SemVersion_ComparesMajorMinorPatchAndPreReleaseCorrectly()
    {
        Assert.True(SemVersion.TryParse("v1.0.1", out var v101));
        Assert.True(SemVersion.TryParse("v1.0.0", out var v100));
        Assert.True(SemVersion.TryParse("v1.1.0", out var v110));
        Assert.True(SemVersion.TryParse("v2.0.0", out var v200));
        Assert.True(SemVersion.TryParse("v1.1.0-rc.1", out var v110rc1));

        Assert.True(v101 > v100);
        Assert.True(v110 > v101);
        Assert.True(v200 > v110);
        Assert.True(v110 > v110rc1);
        Assert.True(v110rc1 > v101);
    }

    [Fact]
    public void ParseSha256SumsForFile_ParsesStandardAndBinaryStarFormats()
    {
        string expectedHash = new string('a', 64);
        string otherHash = new string('b', 64);
        string content = $"""
            # Checksums for release v1.2.0
            {otherHash}  MechrevoConsole-Portable-v1.2.0-win-x64.zip
            {expectedHash} *MechrevoConsole-Setup-v1.2.0-x64.exe
            """;

        string? parsed = GitHubReleaseUpdater.ParseSha256SumsForFile(content, "MechrevoConsole-Setup-v1.2.0-x64.exe");
        Assert.Equal(expectedHash, parsed);

        string? missing = GitHubReleaseUpdater.ParseSha256SumsForFile(content, "nonexistent.exe");
        Assert.Null(missing);
    }

    [Fact]
    public async Task CheckAndAutoDownload_DownloadsVerifiesAndDeduplicatesCache()
    {
        byte[] fakeExe = Encoding.UTF8.GetBytes("MZ-FAKE-INNO-SETUP-PAYLOAD-V1.2.0");
        string expectedSha = Convert.ToHexString(SHA256.HashData(fakeExe)).ToLowerInvariant();
        string installerName = "MechrevoConsole-Setup-v1.2.0-x64.exe";

        string releaseJson = BuildReleaseJson("v1.2.0", installerName, fakeExe.Length, includeSums: true);
        string sumsBody = $"{expectedSha}  {installerName}\n";

        // Drop a stale old cached file to verify cleanup
        string staleFile = Path.Combine(_tempDir, "MechrevoConsole-Setup-v1.0.5-x64.exe");
        await File.WriteAllTextAsync(staleFile, "old");

        int exeDownloadHits = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
            if (url.EndsWith("SHA256SUMS.txt"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsBody, Encoding.UTF8, "text/plain") };
            if (url.EndsWith(installerName))
            {
                exeDownloadHits++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeExe) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var updater = new GitHubReleaseUpdater(
            httpClient: http,
            currentVersion: new SemVersion(1, 0, 0),
            latestReleaseApiUrl: "https://api.github.com/repos/XinLinYu/mechrevo-console/releases/latest",
            updatesDirectoryProvider: () => _tempDir);

        var stages = new List<UpdateStage>();
        updater.StateChanged += s => stages.Add(s.Stage);

        var result = await updater.CheckAndAutoDownloadAsync();

        Assert.Equal(UpdateStage.ReadyToInstall, result.Stage);
        Assert.Equal("v1.2.0", result.Release!.TagName);
        Assert.True(File.Exists(result.VerifiedInstallerPath));
        Assert.False(File.Exists(staleFile));
        Assert.Equal(1, exeDownloadHits);
        Assert.Contains(UpdateStage.Downloading, stages);
        Assert.Contains(UpdateStage.Verifying, stages);
        Assert.Equal(UpdateStage.ReadyToInstall, stages.Last());

        // Second check (manual) should hit local verified cache without re-downloading the .exe
        var result2 = await updater.CheckAndAutoDownloadAsync(isManual: true);
        Assert.Equal(UpdateStage.ReadyToInstall, result2.Stage);
        Assert.Equal(1, exeDownloadHits);
    }

    [Fact]
    public async Task CheckAndAutoDownload_RejectsTamperedSha256AndCleansPartFile()
    {
        byte[] fakeExe = Encoding.UTF8.GetBytes("TAMPERED-INSTALLER-BYTES");
        string wrongSha = new string('f', 64);
        string installerName = "MechrevoConsole-Setup-v1.3.0-x64.exe";
        string releaseJson = BuildReleaseJson("v1.3.0", installerName, fakeExe.Length, includeSums: true);
        string sumsBody = $"{wrongSha}  {installerName}\n";

        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
            if (url.EndsWith("SHA256SUMS.txt"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsBody, Encoding.UTF8, "text/plain") };
            if (url.EndsWith(installerName))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeExe) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var updater = new GitHubReleaseUpdater(
            httpClient: http,
            currentVersion: new SemVersion(1, 0, 0),
            updatesDirectoryProvider: () => _tempDir);

        var result = await updater.CheckAndAutoDownloadAsync();

        Assert.Equal(UpdateStage.Failed, result.Stage);
        Assert.Empty(result.VerifiedInstallerPath);
        Assert.False(File.Exists(Path.Combine(_tempDir, installerName)));
        Assert.False(File.Exists(Path.Combine(_tempDir, installerName + ".part")));
    }

    [Fact]
    public async Task CheckAndAutoDownload_ReturnsUpToDateWhenSameVersionOrNoReleases()
    {
        string releaseJson = BuildReleaseJson("v1.0.0", "MechrevoConsole-Setup-v1.0.0-x64.exe", 1024, includeSums: true);
        var handlerSame = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") });

        using (var http = new HttpClient(handlerSame))
        using (var updater = new GitHubReleaseUpdater(http, new SemVersion(1, 0, 0), updatesDirectoryProvider: () => _tempDir))
        {
            var res = await updater.CheckAndAutoDownloadAsync();
            Assert.Equal(UpdateStage.UpToDate, res.Stage);
        }

        var handler404 = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using (var http = new HttpClient(handler404))
        using (var updater = new GitHubReleaseUpdater(http, new SemVersion(1, 0, 0), updatesDirectoryProvider: () => _tempDir))
        {
            var res = await updater.CheckAndAutoDownloadAsync();
            Assert.Equal(UpdateStage.UpToDate, res.Stage);
        }
    }

    [Fact]
    public async Task CheckAndAutoDownload_RefusesUnverifiedInstallerWithoutSha256()
    {
        string releaseJson = BuildReleaseJson("v1.4.0", "MechrevoConsole-Setup-v1.4.0-x64.exe", 1024, includeSums: false);
        var handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") });

        using var http = new HttpClient(handler);
        using var updater = new GitHubReleaseUpdater(http, new SemVersion(1, 0, 0), updatesDirectoryProvider: () => _tempDir);

        var res = await updater.CheckAndAutoDownloadAsync();
        Assert.Equal(UpdateStage.Failed, res.Stage);
        Assert.Contains("SHA-256", res.ErrorMessage);
    }

    [Fact]
    public async Task CheckAndAutoDownload_AcceptsGitHubNativeAssetDigestWithoutSumsFile()
    {
        byte[] fakeExe = Encoding.UTF8.GetBytes("GITHUB-NATIVE-DIGEST-PAYLOAD-V1.5.0");
        string expectedSha = Convert.ToHexString(SHA256.HashData(fakeExe)).ToLowerInvariant();
        string installerName = "MechrevoConsole-Setup-v1.5.0-x64.exe";
        string releaseJson = JsonSerializer.Serialize(new
        {
            tag_name = "v1.5.0",
            name = "Mechrevo Console v1.5.0",
            body = "Native digest verification test",
            html_url = "https://github.com/XinLinYu/mechrevo-console/releases/tag/v1.5.0",
            draft = false,
            prerelease = false,
            assets = new object[]
            {
                new
                {
                    name = installerName,
                    size = fakeExe.Length,
                    digest = $"sha256:{expectedSha}",
                    browser_download_url = $"https://github.com/XinLinYu/mechrevo-console/releases/download/v1.5.0/{installerName}"
                }
            }
        });

        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
            if (url.EndsWith(installerName))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeExe) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var updater = new GitHubReleaseUpdater(http, new SemVersion(1, 0, 0), updatesDirectoryProvider: () => _tempDir);

        var res = await updater.CheckAndAutoDownloadAsync();
        Assert.Equal(UpdateStage.ReadyToInstall, res.Stage);
        Assert.Equal(expectedSha, res.Release!.ExpectedSha256);
        Assert.True(File.Exists(res.VerifiedInstallerPath));
    }

    [Theory]
    [InlineData(0, "0.0")]
    [InlineData(1048576, "1.0")]
    [InlineData(143526698, "136.9")]
    [InlineData(138516890, "132.1")]
    public void FormatMegabytes_FormatsExactOneDecimalPlace(long bytes, string expected)
    {
        Assert.Equal(expected, GitHubReleaseUpdater.FormatMegabytes(bytes));
    }

    [Fact]
    public void FormatReleaseNotesForDisplay_StripsMarkdownNoiseAndShaFence()
    {
        string raw = """
            ## 机械革命控制台 v1.0.2
            - **推荐下载**：`MechrevoConsole-Setup-v1.0.2-x64.exe`
            - **安全校验（SHA-256）**：
            ```text
            deadbeef  MechrevoConsole-Setup-v1.0.2-x64.exe
            ```
            ---
            - 优化窗口贝塞尔动效
            """;

        string formatted = GitHubReleaseUpdater.FormatReleaseNotesForDisplay(raw);
        Assert.DoesNotContain("##", formatted);
        Assert.DoesNotContain("**", formatted);
        Assert.DoesNotContain("`", formatted);
        Assert.DoesNotContain("deadbeef", formatted);
        Assert.Contains("• 推荐下载：MechrevoConsole-Setup-v1.0.2-x64.exe", formatted);
        Assert.Contains("• 优化窗口贝塞尔动效", formatted);
    }

    private static string BuildReleaseJson(string tag, string exeName, long exeSize, bool includeSums)
    {
        var assets = new List<object>
        {
            new
            {
                name = exeName,
                size = exeSize,
                browser_download_url = $"https://github.com/XinLinYu/mechrevo-console/releases/download/{tag}/{exeName}"
            }
        };
        if (includeSums)
        {
            assets.Add(new
            {
                name = "SHA256SUMS.txt",
                size = 128,
                browser_download_url = $"https://github.com/XinLinYu/mechrevo-console/releases/download/{tag}/SHA256SUMS.txt"
            });
        }

        return JsonSerializer.Serialize(new
        {
            tag_name = tag,
            name = $"Mechrevo Console {tag}",
            body = "- 新增自动检查与后台下载升级\n- 优化侧边栏视觉细节",
            html_url = $"https://github.com/XinLinYu/mechrevo-console/releases/tag/{tag}",
            published_at = "2026-11-28T10:00:00Z",
            draft = false,
            prerelease = false,
            assets
        });
    }
}
