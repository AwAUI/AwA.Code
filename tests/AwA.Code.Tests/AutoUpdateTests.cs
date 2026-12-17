using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Updates;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class AutoUpdateTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-updates-");

    [Fact]
    public Task CheckingForUpdates_RotatesStatusBarGlyphUntilCheckEnds() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                StartEmptyWindow = true,
                ProfileDirectory = tempRoot.CreateSubdirectory("spinner-profile").FullName,
                DisableExtensionHost = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.AppUpdateStateState.Value = new UpdateState.Checking(IsManual: true);
            host.Frame();
            var indicator = Assert.Single(host.FindAllBySlot("status-update"));
            var glyph = Assert.Single(indicator.Children, child => child.Classes.Contains("wb-spin"));
            host.AdvanceClock(125);
            var firstTransform = glyph.ComputedStyle!.Transform;
            host.AdvanceClock(250);
            Assert.NotEqual(firstTransform, glyph.ComputedStyle!.Transform);

            shell.AppUpdateStateState.Value = new UpdateState.UpToDate(new SemVer(0, 1, 2), DateTimeOffset.UtcNow, IsManual: true);
            host.Frame();
            Assert.Empty(host.FindAllBySlot("status-update"));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task WorkbenchAboutDialog_UsesEnglishLabelsInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                StartEmptyWindow = true,
                ProfileDirectory = tempRoot.CreateSubdirectory("english-about-profile").FullName,
                DisplayLocaleOverride = "en",
                DisableExtensionHost = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            shell.AppUpdateStateState.Value = new UpdateState.UpToDate(
                new SemVer(0, 1, 3),
                DateTimeOffset.UtcNow,
                IsManual: true);
            await ui.DrainUiAsync(host, shell);

            var result = await shell.DispatchCommandAsync("workbench.action.showAboutDialog", CommandOrigin.Palette);
            Assert.True(result.Succeeded);
            await ui.DrainUiAsync(host, shell);

            var dialog = Assert.Single(host.FindAllBySlot("about-dialog"));
            var text = CollectText(dialog);
            Assert.Contains("Stable", text, StringComparison.Ordinal);
            Assert.Contains("compatibility baseline", text, StringComparison.Ordinal);
            Assert.Contains("Commit", text, StringComparison.Ordinal);
            Assert.Contains("Runtime", text, StringComparison.Ordinal);
            Assert.Contains("Operating system", text, StringComparison.Ordinal);
            Assert.Contains("Source Repository", text, StringComparison.Ordinal);
            Assert.Contains("You're up to date", text, StringComparison.Ordinal);
            Assert.Contains("Copy Version Info", text, StringComparison.Ordinal);
            Assert.Contains("Close", text, StringComparison.Ordinal);
            Assert.DoesNotContain("稳定版", text, StringComparison.Ordinal);
            Assert.DoesNotContain("兼容基准", text, StringComparison.Ordinal);
            Assert.DoesNotContain("复制版本信息", text, StringComparison.Ordinal);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public void AppVersionInfo_ParsesTags_ResolvesRids_AndFormatsAboutSummary()
    {
        Assert.True(AppVersionInfo.TryParseVersionTag("v1.2.3", out var stable));
        Assert.Equal(new SemVer(1, 2, 3), stable);

        Assert.True(AppVersionInfo.TryParseVersionTag("0.4.0-beta.2", out var pre));
        Assert.Equal(new SemVer(0, 4, 0, "beta.2"), pre);

        Assert.False(AppVersionInfo.TryParseVersionTag("not-a-version", out _));

        Assert.Equal("osx-arm64", AppVersionInfo.ResolveCurrentRuntimeIdentifier(OSPlatform.OSX, Architecture.Arm64));
        Assert.Equal("osx-x64", AppVersionInfo.ResolveCurrentRuntimeIdentifier(OSPlatform.OSX, Architecture.X64));
        Assert.Equal("win-x64", AppVersionInfo.ResolveCurrentRuntimeIdentifier(OSPlatform.Windows, Architecture.X64));
        Assert.Equal("win-arm64", AppVersionInfo.ResolveCurrentRuntimeIdentifier(OSPlatform.Windows, Architecture.Arm64));
        Assert.Equal("linux-x64", AppVersionInfo.ResolveCurrentRuntimeIdentifier(OSPlatform.Linux, Architecture.X64));
        Assert.Equal("linux-arm64", AppVersionInfo.ResolveCurrentRuntimeIdentifier(OSPlatform.Linux, Architecture.Arm64));

        var summary = AppVersionInfo.Current.FormatAboutSummary();
        Assert.Contains("AwA Code", summary);
        Assert.Contains("VS Code compatibility baseline", summary);

        Assert.Equal("Windows 11 (Build 26300)", AppVersionInfo.FormatFriendlyOsDescription("Microsoft Windows 10.0.26300"));
        Assert.Equal("Windows 10 (Build 19045)", AppVersionInfo.FormatFriendlyOsDescription("Microsoft Windows 10.0.19045"));
        Assert.Equal("macOS 15.2", AppVersionInfo.FormatFriendlyOsDescription("Darwin 24.2.0 Darwin Kernel Version 24.2.0", new Version(15, 2, 0)));
        Assert.Equal("macOS 15.2.1", AppVersionInfo.FormatFriendlyOsDescription("Darwin 24.2.0 Darwin Kernel Version 24.2.0", new Version(15, 2, 1)));
        Assert.Equal("macOS (Darwin 24.2.0)", AppVersionInfo.FormatFriendlyOsDescription("Darwin 24.2.0 Darwin Kernel Version 24.2.0"));
        Assert.Equal("Linux 6.8.0-45-generic", AppVersionInfo.FormatFriendlyOsDescription("Linux 6.8.0-45-generic #45-Ubuntu SMP"));
    }

    [Fact]
    public async Task GitHubReleaseUpdateClient_ParsesRelease_MatchesRid_EnrichesSha256Sums_AndVerifiesDownload()
    {
        var zipBytes = CreateSampleZipArchive(new Dictionary<string, string>
        {
            ["AwA Code.exe"] = "fake-win-exe",
            ["README.txt"] = "hello",
        });
        var zipSha256 = ComputeSha256Hex(zipBytes);

        var releaseJson = """
        {
          "tag_name": "v0.3.0",
          "name": "AwA Code v0.3.0",
          "body": "### Highlights\n- Auto-update support",
          "html_url": "https://github.com/AwAUI/AwA.Code/releases/tag/v0.3.0",
          "published_at": "2026-12-15T00:00:00Z",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "AwA.Code-0.3.0-osx-arm64.zip",
              "browser_download_url": "https://github.com/AwAUI/AwA.Code/releases/download/v0.3.0/AwA.Code-0.3.0-osx-arm64.zip",
              "size": 1000
            },
            {
              "name": "AwA.Code-0.3.0-win-x64.zip",
              "browser_download_url": "https://github.com/AwAUI/AwA.Code/releases/download/v0.3.0/AwA.Code-0.3.0-win-x64.zip",
              "size": 1234
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://github.com/AwAUI/AwA.Code/releases/download/v0.3.0/SHA256SUMS.txt",
              "size": 200
            }
          ]
        }
        """;

        var sumsText = $"{zipSha256}  AwA.Code-0.3.0-win-x64.zip\n";

        var handler = new MapHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
        {
            ["https://api.github.com/repos/AwAUI/AwA.Code/releases/latest"] = (HttpStatusCode.OK, Utf8NoBom.GetBytes(releaseJson), "application/json"),
            ["https://github.com/AwAUI/AwA.Code/releases/download/v0.3.0/SHA256SUMS.txt"] = (HttpStatusCode.OK, Utf8NoBom.GetBytes(sumsText), "text/plain"),
            ["https://github.com/AwAUI/AwA.Code/releases/download/v0.3.0/AwA.Code-0.3.0-win-x64.zip"] = (HttpStatusCode.OK, zipBytes, "application/octet-stream"),
        });

        using var client = new GitHubReleaseUpdateClient(handler, disposeHandler: true);
        var opts = new UpdateFeedOptions
        {
            CurrentVersion = new SemVer(0, 1, 0),
            RuntimeIdentifier = "win-x64",
        };

        var release = await client.GetLatestReleaseAsync(opts);
        Assert.NotNull(release);
        Assert.Equal(new SemVer(0, 3, 0), release.Version);
        Assert.NotNull(release.Asset);
        Assert.Equal("AwA.Code-0.3.0-win-x64.zip", release.Asset.Name);
        Assert.Equal(UpdateArchiveFormat.Zip, release.Asset.Format);
        Assert.Equal(zipSha256, release.Asset.ExpectedSha256);

        var destZip = Path.Combine(tempRoot.FullName, "dl", "AwA.Code-0.3.0-win-x64.zip");
        var dlResult = await client.DownloadAssetAsync(release.Asset, destZip, opts);
        Assert.True(dlResult.ChecksumVerified);
        Assert.Equal(zipSha256, dlResult.ActualSha256);
        Assert.True(File.Exists(dlResult.ArchivePath));
    }

    [Fact]
    public async Task GitHubReleaseUpdateClient_SupportsPrereleaseChannel_ManifestFeed_AndRejectsTamperedSha256()
    {
        var releasesListJson = """
        [
          {
            "tag_name": "v0.4.0-beta.1",
            "name": "AwA Code v0.4.0-beta.1",
            "body": "Preview build",
            "html_url": "https://github.com/AwAUI/AwA.Code/releases/tag/v0.4.0-beta.1",
            "draft": false,
            "prerelease": true,
            "assets": [
              {
                "name": "AwA.Code-0.4.0-beta.1-linux-x64.tar.gz",
                "browser_download_url": "https://github.com/AwAUI/AwA.Code/releases/download/v0.4.0-beta.1/AwA.Code-0.4.0-beta.1-linux-x64.tar.gz",
                "size": 512,
                "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000"
              }
            ]
          },
          {
            "tag_name": "v0.3.0",
            "name": "AwA Code v0.3.0",
            "body": "Stable build",
            "html_url": "https://github.com/AwAUI/AwA.Code/releases/tag/v0.3.0",
            "draft": false,
            "prerelease": false,
            "assets": []
          }
        ]
        """;

        var manifestJson = """
        {
          "version": "0.5.0",
          "tag": "v0.5.0",
          "channel": "stable",
          "releaseNotes": "Custom mirror release",
          "platforms": {
            "osx-arm64": {
              "fileName": "AwA.Code-0.5.0-osx-arm64.zip",
              "url": "downloads/AwA.Code-0.5.0-osx-arm64.zip",
              "size": 42,
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            }
          }
        }
        """;

        var handler = new MapHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
        {
            ["https://api.github.com/repos/AwAUI/AwA.Code/releases?per_page=15"] = (HttpStatusCode.OK, Utf8NoBom.GetBytes(releasesListJson), "application/json"),
            ["https://github.com/AwAUI/AwA.Code/releases/download/v0.4.0-beta.1/AwA.Code-0.4.0-beta.1-linux-x64.tar.gz"] = (HttpStatusCode.OK, Utf8NoBom.GetBytes("corrupted-bytes"), "application/octet-stream"),
            ["http://127.0.0.1:8787/releases/update-manifest.json"] = (HttpStatusCode.OK, Utf8NoBom.GetBytes(manifestJson), "application/json"),
        });

        using var client = new GitHubReleaseUpdateClient(handler, disposeHandler: true);

        // 1. Prerelease channel picks 0.4.0-beta.1 with GitHub native digest
        var preOpts = new UpdateFeedOptions
        {
            CurrentVersion = new SemVer(0, 3, 0),
            Channel = UpdateChannel.Prerelease,
            RuntimeIdentifier = "linux-x64",
        };
        var preRelease = await client.GetLatestReleaseAsync(preOpts);
        Assert.NotNull(preRelease);
        Assert.Equal(new SemVer(0, 4, 0, "beta.1"), preRelease.Version);
        Assert.NotNull(preRelease.Asset);
        Assert.Equal(new string('0', 64), preRelease.Asset.ExpectedSha256);

        // 2. Tampered download fails SHA-256 verification and leaves no final file behind
        var badDest = Path.Combine(tempRoot.FullName, "bad.tar.gz");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadAssetAsync(preRelease.Asset, badDest, preOpts));
        Assert.Contains("SHA-256", ex.Message);
        Assert.False(File.Exists(badDest));

        // 3. Direct custom update-manifest.json feed resolves relative asset URLs
        var manifestOpts = new UpdateFeedOptions
        {
            CurrentVersion = new SemVer(0, 1, 0),
            FeedUrl = "http://127.0.0.1:8787/releases/update-manifest.json",
            RuntimeIdentifier = "osx-arm64",
        };
        var manifestRelease = await client.GetLatestReleaseAsync(manifestOpts);
        Assert.NotNull(manifestRelease);
        Assert.Equal(new SemVer(0, 5, 0), manifestRelease.Version);
        Assert.NotNull(manifestRelease.Asset);
        Assert.Equal("http://127.0.0.1:8787/releases/downloads/AwA.Code-0.5.0-osx-arm64.zip", manifestRelease.Asset.DownloadUrl);

        // 4. Rejects insecure non-loopback HTTP feed URLs and embedded credentials
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GetLatestReleaseAsync(new UpdateFeedOptions { FeedUrl = "http://example.com/update-manifest.json" }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GetLatestReleaseAsync(new UpdateFeedOptions { FeedUrl = "https://user:pass@example.com/update-manifest.json" }));
    }

    [Fact]
    public async Task UpdateArchiveExtractor_HandlesMacAppZip_LinuxTarGz_AndBlocksZipSlip()
    {
        // 1. macOS .app bundle zip
        var macZipPath = Path.Combine(tempRoot.FullName, "mac.zip");
        await File.WriteAllBytesAsync(macZipPath, CreateSampleZipArchive(new Dictionary<string, string>
        {
            ["AwA Code.app/Contents/Info.plist"] = "<plist/>",
            ["AwA Code.app/Contents/MacOS/AwA Code"] = "#!/bin/sh\necho ok\n",
        }));

        var macPayload = await UpdateArchiveExtractor.ExtractAndResolvePayloadAsync(
            macZipPath,
            UpdateArchiveFormat.Zip,
            Path.Combine(tempRoot.FullName, "extract-mac"),
            targetOsOverride: OSPlatform.OSX);
        Assert.EndsWith("AwA Code.app", macPayload, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(macPayload, "Contents", "MacOS", "AwA Code")));

        // 2. Linux .tar.gz with top-level wrapper folder
        var linuxTarPath = Path.Combine(tempRoot.FullName, "linux.tar.gz");
        CreateSampleTarGzArchive(linuxTarPath, new Dictionary<string, string>
        {
            ["AwA.Code-0.2.0-linux-x64/AwA Code"] = "#!/bin/sh\necho linux\n",
            ["AwA.Code-0.2.0-linux-x64/extension-host/bridge.mjs"] = "// bridge",
        });

        var linuxPayload = await UpdateArchiveExtractor.ExtractAndResolvePayloadAsync(
            linuxTarPath,
            UpdateArchiveFormat.TarGz,
            Path.Combine(tempRoot.FullName, "extract-linux"),
            targetOsOverride: OSPlatform.Linux);
        Assert.True(File.Exists(Path.Combine(linuxPayload, "AwA Code")));
        Assert.True(File.Exists(Path.Combine(linuxPayload, "extension-host", "bridge.mjs")));

        // 3. ZipSlip traversal is strictly rejected
        var evilZipPath = Path.Combine(tempRoot.FullName, "evil.zip");
        await File.WriteAllBytesAsync(evilZipPath, CreateSampleZipArchive(new Dictionary<string, string>
        {
            ["../escape.txt"] = "boom",
        }));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateArchiveExtractor.ExtractAndResolvePayloadAsync(
                evilZipPath,
                UpdateArchiveFormat.Zip,
                Path.Combine(tempRoot.FullName, "extract-evil"),
                targetOsOverride: OSPlatform.Linux));

        // 4. Zip embedded POSIX symlink (S_IFLNK = 0xA000) is strictly rejected and cleans up extract dir
        var symlinkZipPath = Path.Combine(tempRoot.FullName, "symlink.zip");
        using (var fs = File.Create(symlinkZipPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("AwA Code");
            entry.ExternalAttributes = (0xA1FF << 16);
            using var w = new StreamWriter(entry.Open(), Utf8NoBom);
            w.Write("/etc/passwd");
        }

        var symlinkExtractDir = Path.Combine(tempRoot.FullName, "extract-symlink");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateArchiveExtractor.ExtractAndResolvePayloadAsync(
                symlinkZipPath,
                UpdateArchiveFormat.Zip,
                symlinkExtractDir,
                targetOsOverride: OSPlatform.Linux));
        Assert.False(Directory.Exists(symlinkExtractDir));
    }

    [Fact]
    public void UpdateInstaller_EvaluatesTargets_AndGeneratesCrossPlatformHandoffScripts()
    {
        // Development build detection
        var devTarget = UpdateInstaller.EvaluateInstallTarget(
            processPathOverride: Path.Combine(tempRoot.FullName, "src", "AwA.Code.Desktop", "bin", "Release", "net11.0", "AwA Code"),
            baseDirectoryOverride: Path.Combine(tempRoot.FullName, "src", "AwA.Code.Desktop", "bin", "Release", "net11.0"));
        Assert.Equal(UpdateInstallTargetKind.DevelopmentBuild, devTarget.Kind);
        Assert.False(devTarget.CanSelfUpdateInPlace);

        // macOS .app bundle detection + script generation
        var appsDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "Apps")).FullName;
        var appBundle = Path.Combine(appsDir, "AwA Code.app");
        var macExe = Path.Combine(appBundle, "Contents", "MacOS", "AwA Code");
        Directory.CreateDirectory(Path.GetDirectoryName(macExe)!);
        File.WriteAllText(macExe, "old");

        var macTarget = UpdateInstaller.EvaluateInstallTarget(
            processPathOverride: macExe,
            baseDirectoryOverride: Path.GetDirectoryName(macExe),
            osOverride: OSPlatform.OSX);
        Assert.Equal(UpdateInstallTargetKind.MacOsAppBundle, macTarget.Kind);
        Assert.True(macTarget.CanSelfUpdateInPlace);
        Assert.Equal(appBundle, macTarget.InstallPath);

        var stagedMac = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "staged", "AwA Code.app")).FullName;
        ProcessStartInfo? capturedPosixPsi = null;
        var macResult = UpdateInstaller.LaunchSelfUpdateHandoff(
            macTarget,
            stagedMac,
            Path.Combine(tempRoot.FullName, "staging"),
            currentProcessId: 12345,
            relaunchWorkspacePath: Path.Combine(tempRoot.FullName, "my workspace"),
            osOverride: OSPlatform.OSX,
            processStarter: psi => { capturedPosixPsi = psi; return true; });

        Assert.True(macResult.Succeeded);
        Assert.True(macResult.ShouldExitApplication);
        Assert.NotNull(macResult.HelperScriptPath);
        Assert.NotNull(capturedPosixPsi);
        var posixScript = File.ReadAllText(macResult.HelperScriptPath!);
        Assert.Contains("xattr -dr com.apple.quarantine", posixScript);
        Assert.Contains("ditto \"$STAGED\" \"$NEW_STAGE\"", posixScript);
        Assert.Contains("if kill -0 \"$PID\" 2>/dev/null; then", posixScript);
        Assert.Contains("open -n \"$TARGET\"", posixScript);
        Assert.Contains("AwA Code.app", posixScript);

        // Windows portable script generation
        var winDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "WinInstall")).FullName;
        var winExe = Path.Combine(winDir, "AwA Code.exe");
        File.WriteAllText(winExe, "old");
        var winTarget = UpdateInstaller.EvaluateInstallTarget(
            processPathOverride: winExe,
            baseDirectoryOverride: winDir,
            osOverride: OSPlatform.Windows);
        Assert.Equal(UpdateInstallTargetKind.PortableDirectory, winTarget.Kind);

        var stagedWin = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "staged-win")).FullName;
        ProcessStartInfo? capturedWinPsi = null;
        var winResult = UpdateInstaller.LaunchSelfUpdateHandoff(
            winTarget,
            stagedWin,
            Path.Combine(tempRoot.FullName, "staging-win"),
            currentProcessId: 54321,
            relaunchWorkspacePath: null,
            osOverride: OSPlatform.Windows,
            processStarter: psi => { capturedWinPsi = psi; return true; });

        Assert.True(winResult.Succeeded);
        Assert.True(winResult.ShouldExitApplication);
        Assert.NotNull(capturedWinPsi);
        Assert.Equal("powershell.exe", capturedWinPsi!.FileName);
        var psScript = File.ReadAllText(winResult.HelperScriptPath!);
        Assert.Contains("Copy-Item -LiteralPath $staged -Destination $newStage", psScript);
        Assert.Contains("-Filter 'unins*'", psScript);
        Assert.Contains("Move-Item -LiteralPath $target -Destination $backup", psScript);
        Assert.Contains("if (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) { exit 1 }", psScript);
        Assert.Contains("Start-Process -FilePath $exePath", psScript);

        // Native installer assets (.dmg, .exe, .deb, .rpm) must not be selected as in-app archive payloads.
        Assert.True(GitHubReleaseUpdateClient.ScoreAssetForRid("AwA.Code-0.2.0-osx-arm64.dmg", "osx-arm64") < 0);
        Assert.True(GitHubReleaseUpdateClient.ScoreAssetForRid("AwA.Code-Setup-0.2.0-win-x64.exe", "win-x64") < 0);
        Assert.True(GitHubReleaseUpdateClient.ScoreAssetForRid("AwA.Code-0.2.0-linux-x64.deb", "linux-x64") < 0);
        Assert.True(GitHubReleaseUpdateClient.ScoreAssetForRid("AwA.Code-0.2.0-linux-x64.rpm", "linux-x64") < 0);
        Assert.True(GitHubReleaseUpdateClient.ScoreAssetForRid("AwA.Code-0.2.0-osx-arm64.zip", "osx-arm64") > 0);
        Assert.True(GitHubReleaseUpdateClient.ScoreAssetForRid("AwA.Code-0.2.0-win-x64.zip", "win-x64") > 0);
        Assert.True(GitHubReleaseUpdateClient.ScoreAssetForRid("AwA.Code-0.2.0-linux-x64.tar.gz", "linux-x64") > 0);
    }

    [Fact]
    public async Task AppUpdateService_BackgroundAutoDownloads_PersistsAcrossRestart_SkipVersion_AndPostUpdateNotes()
    {
        var profileDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "profile-svc")).FullName;
        var installDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "portable-install")).FullName;
        var exePath = Path.Combine(installDir, "AwA Code");
        await File.WriteAllTextAsync(exePath, "old");

        var zipBytes = CreateSampleZipArchive(new Dictionary<string, string>
        {
            ["AwA Code"] = "#!/bin/sh\necho new\n",
        });
        var zipSha = ComputeSha256Hex(zipBytes);

        var releaseJson = $$"""
        {
          "tag_name": "v1.5.0",
          "name": "AwA Code v1.5.0",
          "body": "Major update",
          "html_url": "https://github.com/AwAUI/AwA.Code/releases/tag/v1.5.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "AwA.Code-1.5.0-osx-arm64.zip",
              "browser_download_url": "https://github.com/AwAUI/AwA.Code/releases/download/v1.5.0/AwA.Code-1.5.0-osx-arm64.zip",
              "size": {{zipBytes.Length}},
              "digest": "sha256:{{zipSha}}"
            }
          ]
        }
        """;

        var handler = new MapHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
        {
            ["https://api.github.com/repos/AwAUI/AwA.Code/releases/latest"] = (HttpStatusCode.OK, Utf8NoBom.GetBytes(releaseJson), "application/json"),
            ["https://github.com/AwAUI/AwA.Code/releases/download/v1.5.0/AwA.Code-1.5.0-osx-arm64.zip"] = (HttpStatusCode.OK, zipBytes, "application/octet-stream"),
        });

        var portableTarget = new UpdateInstallTarget(UpdateInstallTargetKind.PortableDirectory, installDir, exePath);
        var opts = new UpdateFeedOptions
        {
            CurrentVersion = new SemVer(1, 0, 0),
            RuntimeIdentifier = "osx-arm64",
        };

        // 1. Background check in Default mode automatically downloads & stages -> ReadyToInstall
        await using (var svc1 = new AppUpdateService(
            profileDir,
            opts,
            new GitHubReleaseUpdateClient(handler, disposeHandler: false),
            installTargetResolver: () => portableTarget,
            processStarterOverride: _ => true,
            targetOsOverride: OSPlatform.Linux))
        {
            var state = await svc1.CheckForUpdatesAsync(
                isManual: false,
                settingsOverride: UpdateSettingsSnapshot.Default);

            var ready = Assert.IsType<UpdateState.ReadyToInstall>(state);
            Assert.Equal(new SemVer(1, 5, 0), ready.Release.Version);
            Assert.Equal(zipSha, ready.VerifiedSha256);
            Assert.True(ready.CanSelfUpdateInPlace);
            Assert.True(Directory.Exists(ready.StagedPayloadDirectory));
        }

        // 2. Restarting on old version (1.0.0) restores ReadyToInstall from state.json without network!
        await using (var svc2 = new AppUpdateService(
            profileDir,
            opts,
            new GitHubReleaseUpdateClient(new MapHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>()), disposeHandler: true),
            installTargetResolver: () => portableTarget,
            processStarterOverride: _ => true,
            targetOsOverride: OSPlatform.Linux))
        {
            var restored = Assert.IsType<UpdateState.ReadyToInstall>(svc2.CurrentState);
            Assert.Equal(new SemVer(1, 5, 0), restored.Release.Version);

            // Apply marks PendingReleaseNotesVersion = 1.5.0
            var applyRes = await svc2.ApplyStagedUpdateAndRestartAsync();
            Assert.True(applyRes.Succeeded);
            Assert.True(applyRes.ShouldExitApplication);
        }

        // 3. Launching new version (1.5.0) cleans up stale staging and consumes release notes prompt once
        await using (var svc3 = new AppUpdateService(
            profileDir,
            opts with { CurrentVersion = new SemVer(1, 5, 0) },
            new GitHubReleaseUpdateClient(new MapHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>()), disposeHandler: true),
            installTargetResolver: () => portableTarget,
            targetOsOverride: OSPlatform.Linux))
        {
            Assert.IsType<UpdateState.Idle>(svc3.CurrentState);
            Assert.True(svc3.TryConsumeJustUpdatedReleaseNotesVersion(out var justUpdated));
            Assert.Equal("1.5.0", justUpdated);
            Assert.False(svc3.TryConsumeJustUpdatedReleaseNotesVersion(out _));
        }

        // 4. SkipVersion suppresses background notification while manual check still finds it
        var profile2 = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "profile-skip")).FullName;
        await using (var svc4 = new AppUpdateService(
            profile2,
            opts,
            new GitHubReleaseUpdateClient(handler, disposeHandler: true),
            installTargetResolver: () => portableTarget,
            targetOsOverride: OSPlatform.Linux))
        {
            await svc4.SkipVersionAsync("1.5.0");
            var bgState = await svc4.CheckForUpdatesAsync(
                isManual: false,
                settingsOverride: new UpdateSettingsSnapshot(UpdateMode.Start, UpdateChannel.Stable, true, null));
            Assert.IsType<UpdateState.UpToDate>(bgState);

            var manualState = await svc4.CheckForUpdatesAsync(
                isManual: true,
                settingsOverride: new UpdateSettingsSnapshot(UpdateMode.Manual, UpdateChannel.Stable, true, null));
            var avail = Assert.IsType<UpdateState.Available>(manualState);
            Assert.Equal(new SemVer(1, 5, 0), avail.Release.Version);

            var bgDisabled = await svc4.CheckForUpdatesAsync(
                isManual: false,
                settingsOverride: new UpdateSettingsSnapshot(UpdateMode.None, UpdateChannel.Stable, true, null));
            var bgDisabledTyped = Assert.IsType<UpdateState.Disabled>(bgDisabled);
            Assert.False(bgDisabledTyped.IsManual);

            var disabledState = await svc4.CheckForUpdatesAsync(
                isManual: true,
                settingsOverride: new UpdateSettingsSnapshot(UpdateMode.None, UpdateChannel.Stable, true, null));
            var manualDisabledTyped = Assert.IsType<UpdateState.Disabled>(disabledState);
            Assert.True(manualDisabledTyped.IsManual);
        }
    }

    [Fact]
    public Task WorkbenchUpdatesUi_ManageBadge_StatusBarPill_HelpMenu_AndAboutDialog_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "ui-profile")).FullName;
            var wsDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "ui-ws")).FullName;
            var sampleFile = Path.Combine(wsDir, "Program.cs");
            await File.WriteAllTextAsync(sampleFile, "class Program {}\n", Utf8NoBom);

            var zipBytes = CreateSampleZipArchive(new Dictionary<string, string>
            {
                ["AwA Code"] = "#!/bin/sh\necho v9\n",
            });
            var zipSha = ComputeSha256Hex(zipBytes);
            var releaseJson = $$"""
            {
              "tag_name": "v9.9.9",
              "name": "AwA Code v9.9.9",
              "body": "Brand new release",
              "html_url": "https://github.com/AwAUI/AwA.Code/releases/tag/v9.9.9",
              "draft": false,
              "prerelease": false,
              "assets": [
                {
                  "name": "AwA.Code-9.9.9-osx-arm64.zip",
                  "browser_download_url": "https://github.com/AwAUI/AwA.Code/releases/download/v9.9.9/AwA.Code-9.9.9-osx-arm64.zip",
                  "size": {{zipBytes.Length}},
                  "digest": "sha256:{{zipSha}}"
                }
              ]
            }
            """;

            var handler = new MapHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[], string)>
            {
                ["https://api.github.com/repos/AwAUI/AwA.Code/releases/latest"] = (HttpStatusCode.OK, Utf8NoBom.GetBytes(releaseJson), "application/json"),
                ["https://github.com/AwAUI/AwA.Code/releases/download/v9.9.9/AwA.Code-9.9.9-osx-arm64.zip"] = (HttpStatusCode.OK, zipBytes, "application/octet-stream"),
            });

            var installDir = Directory.CreateDirectory(Path.Combine(tempRoot.FullName, "ui-install")).FullName;
            var portableTarget = new UpdateInstallTarget(
                UpdateInstallTargetKind.PortableDirectory,
                installDir,
                Path.Combine(installDir, "AwA Code"));

            await using var updateService = new AppUpdateService(
                profileDir,
                new UpdateFeedOptions
                {
                    CurrentVersion = new SemVer(0, 1, 0),
                    RuntimeIdentifier = "osx-arm64",
                },
                new GitHubReleaseUpdateClient(handler, disposeHandler: true),
                installTargetResolver: () => portableTarget,
                processStarterOverride: _ => true,
                targetOsOverride: OSPlatform.Linux);

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                DisplayLocaleOverride = "zh-CN",
                InitialPath = sampleFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                UpdateService = updateService,
                ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Initially no update badge or status bar update pill.
            Assert.Empty(host.FindAllBySlot("activity-manage-badge"));
            Assert.Empty(host.FindAllBySlot("status-update"));

            // 1. Trigger manual check via command -> Available state, badge on Manage gear, status bar pill, toast!
            var checkRes = await shell.DispatchCommandAsync("update.checkForUpdates", CommandOrigin.Palette);
            Assert.True(checkRes.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.CurrentUpdateState is UpdateState.Available);
            await ui.DrainUiAsync(host, shell);

            Assert.Single(host.FindAllBySlot("activity-manage-badge"));
            var statusPill = Assert.Single(host.FindAllBySlot("status-update"));
            Assert.Contains("9.9.9", CollectText(statusPill));

            // Manage menu label reflects "下载更新 (v9.9.9)..."
            shell.OpenManageMenuOnUi();
            await ui.DrainUiAsync(host, shell);
            var checkItem = host.FindAll(e =>
                e.GetAttribute("data-slot") == "manage-menu-item" &&
                e.GetAttribute("data-action-id") == "check-updates").Single();
            Assert.Contains("下载更新 (v9.9.9)", CollectText(checkItem));

            // 2. Click Manage menu item -> downloads, verifies SHA-256, extracts -> ReadyToInstall!
            host.Click(checkItem);
            await ui.WaitUntilAsync(host, () => shell.CurrentUpdateState is UpdateState.ReadyToInstall);
            await ui.DrainUiAsync(host, shell);

            statusPill = Assert.Single(host.FindAllBySlot("status-update"));
            Assert.Contains("重启以更新 v9.9.9", CollectText(statusPill));

            // 3. Open About dialog via command -> displays version & copies summary -> Escape closes!
            var aboutRes = await shell.DispatchCommandAsync("workbench.action.showAboutDialog", CommandOrigin.Palette);
            Assert.True(aboutRes.Succeeded);
            await ui.DrainUiAsync(host, shell);

            var aboutDialog = Assert.Single(host.FindAllBySlot("about-dialog"));
            var aboutText = CollectText(aboutDialog);
            Assert.Contains("AwA Code", aboutText);
            Assert.Contains("1.150.0", aboutText);
            Assert.Single(host.FindAllBySlot("about-version-badge"));
            Assert.Single(host.FindAllBySlot("about-channel-badge"));
            Assert.Single(host.FindAllBySlot("about-repo-link"));
            Assert.Single(host.FindAllBySlot("about-release-notes"));
            var statusBanner = Assert.Single(host.FindAllBySlot("about-update-status"));
            Assert.Contains("9.9.9", CollectText(statusBanner));

            var copyBtn = Assert.Single(host.FindAllBySlot("about-copy"));
            Assert.Contains("复制版本信息", CollectText(copyBtn));
            host.Click(copyBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(shell.LastCopiedClipboardText);
            Assert.Contains("AwA Code", shell.LastCopiedClipboardText);
            Assert.Contains("已复制", CollectText(Assert.Single(host.FindAllBySlot("about-copy"))));

            // Pressing Escape on the focused About dialog closes it cleanly.
            host.KeyDown(Assert.Single(host.FindAllBySlot("about-dialog")), PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsAboutDialogOpen);
            Assert.Empty(host.FindAllBySlot("about-dialog"));

            // 3b. Dirty unsaved file blocks RestartToUpdateFromUi before launching helper script.
            Assert.IsType<UpdateState.ReadyToInstall>(shell.CurrentUpdateState);
            shell.ActiveDocument!.Edit(shell.ActiveDocument.Text + "\n// unsaved change\n");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.ActiveDocument!.Dirty);
            Assert.Equal(1, shell.CountAuthoritativeDirtyDocumentsForRestart());
            shell.ClearAllNotificationsOnUi();
            await ui.DrainUiAsync(host, shell);
            shell.RestartToUpdateFromUi();
            await ui.DrainUiAsync(host, shell);
            Assert.IsType<UpdateState.ReadyToInstall>(shell.CurrentUpdateState);
            var dirtyWarnToast = Assert.Single(host.FindAllBySlot("notification-toast"));
            Assert.Contains("未保存", CollectText(dirtyWarnToast));

            // 4. Help menu contains update & about entries
            var helpCategory = Workbench.TopMenuCategories.Single(c => c.Id == "help");
            Assert.Contains(helpCategory.Items, i => i is TopMenuActionItem a && a.Id == "help.checkForUpdates");
            Assert.Contains(helpCategory.Items, i => i is TopMenuActionItem a && a.Id == "help.releaseNotes");
            Assert.Contains(helpCategory.Items, i => i is TopMenuActionItem a && a.Id == "help.about");

            // 5. Application settings include update.mode, update.channel, update.showReleaseNotes, update.feedUrl
            var appSettings = shell.BuildSettingsItemViewModels(SettingsScope.User, string.Empty, "application");
            Assert.Contains(appSettings, s => s.Descriptor.Key == "update.mode");
            Assert.Contains(appSettings, s => s.Descriptor.Key == "update.channel");
            Assert.Contains(appSettings, s => s.Descriptor.Key == "update.showReleaseNotes");
            Assert.Contains(appSettings, s => s.Descriptor.Key == "update.feedUrl");

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private static byte[] CreateSampleZipArchive(IReadOnlyDictionary<string, string> entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static void CreateSampleTarGzArchive(string outputPath, IReadOnlyDictionary<string, string> entries)
    {
        using var fs = File.Create(outputPath);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        using var tar = new TarWriter(gz, TarEntryFormat.Pax);
        foreach (var (name, content) in entries)
        {
            var bytes = Utf8NoBom.GetBytes(content);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(bytes),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            };
            tar.WriteEntry(entry);
        }
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement t && !string.IsNullOrEmpty(t.Content))
                acc.Append(t.Content);
            foreach (var child in el.Children)
                Walk(child, acc);
        }
    }

    private sealed class MapHttpMessageHandler(
        IReadOnlyDictionary<string, (HttpStatusCode Status, byte[] Body, string ContentType)> routes)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (routes.TryGetValue(key, out var hit))
            {
                var content = new ByteArrayContent(hit.Body);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(hit.ContentType);
                return Task.FromResult(new HttpResponseMessage(hit.Status) { Content = content });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AutoUpdateUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            previousDispatcher = Reactive.CurrentThreadDispatcher;
            previousSyncCtx = SynchronizationContext.Current;
            syncContext = new QueueSynchronizationContext(uiQueue);
            Reactive.CurrentThreadDispatcher = this;
            SynchronizationContext.SetSynchronizationContext(syncContext);
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action)
        {
            try
            {
                uiQueue.Add(() =>
                {
                    action();
                    activeHost?.Frame();
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench? _ = null)
        {
            activeHost = host;
            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            await YieldOnUiAsync();
            host.Frame();
            Assert.True(condition(), "Condition did not become true before timeout.");
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            syncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
            return tcs.Task;
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            _ = bodyTask.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                uiQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in uiQueue.GetConsumingEnumerable())
                work();
        }

        public void Dispose()
        {
            activeHost = null;
            SynchronizationContext.SetSynchronizationContext(previousSyncCtx);
            Reactive.CurrentThreadDispatcher = previousDispatcher;
            uiQueue.Dispose();
        }

        private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}
