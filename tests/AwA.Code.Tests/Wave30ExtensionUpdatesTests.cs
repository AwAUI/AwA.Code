using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Wave30ExtensionUpdatesTests : IDisposable
{
    private readonly VsixTestWorkspace workspace = new("awacode-wave30-extupd-");

    public void Dispose() => workspace.Dispose();

    // =========================================================================
    // 1. Concurrent Open VSX Update Check + Notification + Banner Rendering
    // =========================================================================

    [Fact]
    public Task ConcurrentOpenVsxUpdateCheck_FindsExactTwoUpdates_UpdatesBadgeNotificationAndPanel() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var alphaV1 = workspace.CreateStandardVsix(
                "pkgs/acme.alpha-1.0.0.vsix",
                publisher: "acme",
                name: "alpha",
                version: "1.0.0",
                displayName: "Acme Alpha");
            var betaV2 = workspace.CreateStandardVsix(
                "pkgs/acme.beta-2.0.0.vsix",
                publisher: "acme",
                name: "beta",
                version: "2.0.0",
                displayName: "Acme Beta");
            var currentV15 = workspace.CreateStandardVsix(
                "pkgs/acme.current-1.5.0.vsix",
                publisher: "acme",
                name: "current",
                version: "1.5.0",
                displayName: "Acme Current");
            var sideloadV04 = workspace.CreateStandardVsix(
                "pkgs/local.sideloaded-0.4.0.vsix",
                publisher: "local",
                name: "sideloaded",
                version: "0.4.0",
                displayName: "Local Sideloaded");

            int activeRequests = 0;
            int maxObservedConcurrency = 0;
            var requestedPaths = new ConcurrentQueue<string>();

            using var handler = new StubHttpMessageHandler(async (req, ct) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                requestedPaths.Enqueue(path);

                int current = Interlocked.Increment(ref activeRequests);
                UpdateMax(ref maxObservedConcurrency, current);
                try
                {
                    await Task.Delay(25, ct).ConfigureAwait(false);

                    return path switch
                    {
                        "/api/acme/alpha" => JsonResponse(BuildDetailJson("acme", "alpha", "1.2.0", "Acme Alpha")),
                        "/api/acme/beta" => JsonResponse(BuildDetailJson("acme", "beta", "2.3.1", "Acme Beta")),
                        "/api/acme/current" => JsonResponse(BuildDetailJson("acme", "current", "1.5.0", "Acme Current")),
                        "/api/local/sideloaded" => new HttpResponseMessage(HttpStatusCode.NotFound),
                        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                    };
                }
                finally
                {
                    Interlocked.Decrement(ref activeRequests);
                }
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-check");
            var wsDir = workspace.PathInRoot("ws-check");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1320, 820);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            shell.SetOpenVsxClientForTesting(client);
            shell.LocalOfficialCatalogPathOverrideForTesting = string.Empty;

            host.Mount(new ExtensionUpdatesHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(alphaV1))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(betaV2))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(currentV15))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(sideloadV04))).Succeeded);

            var candidates = await ui.PumpWhileWaitingAsync(host, shell.CheckAllExtensionUpdatesAsync(notifyUser: true));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, candidates.Count);
            Assert.Equal(2, shell.GetExtensionsUpdateBadgeCountOnUi());
            Assert.Equal(2, shell.ExtensionUpdateCandidates.Count);
            Assert.Equal(2, shell.OpenVsxAvailableUpdates.Count);
            Assert.NotNull(shell.ExtensionUpdatesLastCheckedUtc);
            Assert.InRange(maxObservedConcurrency, 1, 4);

            var alphaCand = Assert.Single(candidates, static c => c.ExtensionId.Equals("acme.alpha", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("1.0.0", alphaCand.InstalledVersion);
            Assert.Equal("1.2.0", alphaCand.AvailableVersion);
            Assert.Equal(ExtensionUpdateSource.OpenVsx, alphaCand.Source);
            Assert.NotNull(alphaCand.OpenVsxSummary);

            var betaCand = Assert.Single(candidates, static c => c.ExtensionId.Equals("acme.beta", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("2.0.0", betaCand.InstalledVersion);
            Assert.Equal("2.3.1", betaCand.AvailableVersion);
            Assert.Equal(ExtensionUpdateSource.OpenVsx, betaCand.Source);

            // Verify notification with "全部更新 (2)" action & "查看更新" action.
            var notification = Assert.Single(shell.ActiveToastNotifications, static n => n.Source == "扩展市场");
            Assert.Equal(NotificationSeverity.Info, notification.Severity);
            Assert.Contains("发现 2 个扩展可更新", notification.Message, StringComparison.Ordinal);
            Assert.Contains(notification.Actions, static a => a.Label == "全部更新 (2)" && a.IsPrimary);
            Assert.Contains(notification.Actions, static a => a.Label == "查看更新" && !a.IsPrimary);

            // Verify rendered UI inside harness slot.
            var harnessRoot = Assert.Single(host.FindAllBySlot("test-ext-updates-harness-slot"));
            var panel = Assert.Single(FindAllBySlot(harnessRoot, "extensions-updates-panel"));
            Assert.Equal("2", panel.GetAttribute("data-update-count"));

            var checkBtn = Assert.Single(FindAllBySlot(panel, "extensions-check-updates-btn"));
            Assert.Contains("检查更新", CollectText(checkBtn), StringComparison.Ordinal);

            var updateAllBtn = Assert.Single(FindAllBySlot(panel, "extensions-update-all-btn"));
            Assert.Contains("全部更新 (2)", CollectText(updateAllBtn), StringComparison.Ordinal);

            var statusEl = Assert.Single(FindAllBySlot(panel, "extensions-updates-status"));
            Assert.Contains("发现 2 个可更新扩展", CollectText(statusEl), StringComparison.Ordinal);
            Assert.Contains("上次检查", CollectText(statusEl), StringComparison.Ordinal);

            var cards = FindAllBySlot(panel, "extension-update-card");
            Assert.Equal(2, cards.Count);

            var alphaCard = Assert.Single(cards, static c => c.GetAttribute("data-extension-id") == "acme.alpha");
            var alphaCardText = CollectText(alphaCard);
            Assert.Contains("Acme Alpha", alphaCardText, StringComparison.Ordinal);
            Assert.Contains("v1.0.0 → v1.2.0", alphaCardText, StringComparison.Ordinal);
            Assert.Contains("Open VSX", alphaCardText, StringComparison.Ordinal);
            Assert.Single(FindAllBySlot(alphaCard, "extension-update-single-btn"));

            var betaCard = Assert.Single(cards, static c => c.GetAttribute("data-extension-id") == "acme.beta");
            var betaCardText = CollectText(betaCard);
            Assert.Contains("Acme Beta", betaCardText, StringComparison.Ordinal);
            Assert.Contains("v2.0.0 → v2.3.1", betaCardText, StringComparison.Ordinal);
            Assert.Contains("Open VSX", betaCardText, StringComparison.Ordinal);
            Assert.Single(FindAllBySlot(betaCard, "extension-update-single-btn"));

            using (var bmp = host.RenderBitmap())
                Assert.True(bmp.Width > 0 && bmp.Height > 0);
            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 2. One-Click Batch Update All (Open VSX Downloads + Upgrades + Toast)
    // =========================================================================

    [Fact]
    public Task UpdateAllAvailableExtensionsAsync_DownloadsAndUpgradesOutdatedOpenVsxPackages_ClearsBadgeAndEmitsToast() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var alphaV1 = workspace.CreateStandardVsix(
                "pkgs/acme.alpha-1.0.0.vsix",
                publisher: "acme",
                name: "alpha",
                version: "1.0.0",
                displayName: "Acme Alpha");
            var alphaV2 = workspace.CreateStandardVsix(
                "pkgs/acme.alpha-1.2.0.vsix",
                publisher: "acme",
                name: "alpha",
                version: "1.2.0",
                displayName: "Acme Alpha");
            var alphaV2Bytes = await File.ReadAllBytesAsync(alphaV2);
            var alphaV2Sha = VsixTestWorkspace.ComputeFileSha256(alphaV2);

            var betaV1 = workspace.CreateStandardVsix(
                "pkgs/acme.beta-2.0.0.vsix",
                publisher: "acme",
                name: "beta",
                version: "2.0.0",
                displayName: "Acme Beta");
            var betaV2 = workspace.CreateStandardVsix(
                "pkgs/acme.beta-2.3.1.vsix",
                publisher: "acme",
                name: "beta",
                version: "2.3.1",
                displayName: "Acme Beta");
            var betaV2Bytes = await File.ReadAllBytesAsync(betaV2);
            var betaV2Sha = VsixTestWorkspace.ComputeFileSha256(betaV2);

            var currentV15 = workspace.CreateStandardVsix(
                "pkgs/acme.current-1.5.0.vsix",
                publisher: "acme",
                name: "current",
                version: "1.5.0",
                displayName: "Acme Current");

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                return Task.FromResult(path switch
                {
                    "/api/acme/alpha" or "/api/acme/alpha/1.2.0" =>
                        JsonResponse(BuildDetailJson("acme", "alpha", "1.2.0", "Acme Alpha")),
                    "/api/acme/alpha/1.2.0/file/acme.alpha-1.2.0.vsix" => BinaryResponse(alphaV2Bytes),
                    "/api/acme/alpha/1.2.0/file/acme.alpha-1.2.0.sha256" => TextResponse(alphaV2Sha),

                    "/api/acme/beta" or "/api/acme/beta/2.3.1" =>
                        JsonResponse(BuildDetailJson("acme", "beta", "2.3.1", "Acme Beta")),
                    "/api/acme/beta/2.3.1/file/acme.beta-2.3.1.vsix" => BinaryResponse(betaV2Bytes),
                    "/api/acme/beta/2.3.1/file/acme.beta-2.3.1.sha256" => TextResponse(betaV2Sha),

                    "/api/acme/current" =>
                        JsonResponse(BuildDetailJson("acme", "current", "1.5.0", "Acme Current")),

                    _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                });
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-batch");
            var wsDir = workspace.PathInRoot("ws-batch");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1320, 820);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            shell.SetOpenVsxClientForTesting(client);
            shell.LocalOfficialCatalogPathOverrideForTesting = string.Empty;

            host.Mount(new ExtensionUpdatesHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(alphaV1))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(betaV1))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(currentV15))).Succeeded);

            // Call UpdateAllAvailableExtensionsAsync directly with empty cache -> verifies automatic silent pre-check!
            var report = await ui.PumpWhileWaitingAsync(host, shell.UpdateAllAvailableExtensionsAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(3, report.CheckedCount);
            Assert.Equal(2, report.UpdatesFoundCount);
            Assert.Equal(2, report.UpdatedCount);
            Assert.Equal(0, report.FailedCount);
            Assert.Empty(report.Failures);
            Assert.Contains("acme.alpha", report.UpdatedIds, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("acme.beta", report.UpdatedIds, StringComparer.OrdinalIgnoreCase);

            var installedAlpha = shell.ExtensionCatalog.FindExtension("acme.alpha");
            Assert.NotNull(installedAlpha);
            Assert.Equal("1.2.0", installedAlpha!.Version);
            Assert.Equal(alphaV2Sha, installedAlpha.PackageSha256);
            Assert.Equal("1.0.0", installedAlpha.RollbackTarget?.Version);

            var installedBeta = shell.ExtensionCatalog.FindExtension("acme.beta");
            Assert.NotNull(installedBeta);
            Assert.Equal("2.3.1", installedBeta!.Version);
            Assert.Equal(betaV2Sha, installedBeta.PackageSha256);
            Assert.Equal("2.0.0", installedBeta.RollbackTarget?.Version);

            var installedCurrent = shell.ExtensionCatalog.FindExtension("acme.current");
            Assert.NotNull(installedCurrent);
            Assert.Equal("1.5.0", installedCurrent!.Version);

            Assert.Equal(0, shell.GetExtensionsUpdateBadgeCountOnUi());
            Assert.Empty(shell.ExtensionUpdateCandidates);
            Assert.Empty(shell.OpenVsxAvailableUpdates);
            Assert.False(shell.IsUpdatingAllExtensions);
            Assert.Null(shell.ExtensionUpdateProgressText);

            var toast = Assert.Single(shell.ActiveToastNotifications, static n => n.Source == "扩展市场");
            Assert.Equal(NotificationSeverity.Info, toast.Severity);
            Assert.Contains("已更新 2 个扩展", toast.Message, StringComparison.Ordinal);

            // Panel now has no Update All button and no update cards.
            var harnessRoot = Assert.Single(host.FindAllBySlot("test-ext-updates-harness-slot"));
            var panel = Assert.Single(FindAllBySlot(harnessRoot, "extensions-updates-panel"));
            Assert.Equal("0", panel.GetAttribute("data-update-count"));
            Assert.Empty(FindAllBySlot(panel, "extensions-update-all-btn"));
            Assert.Empty(FindAllBySlot(panel, "extension-update-card"));

            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 3. Local Official AwA.Extensions Catalog + SHA-256 Verification & Tamper Rejection
    // =========================================================================

    [Fact]
    public Task LocalOfficialCatalog_DetectsUpdate_RejectsTamperedSha256_AndUpgradesWhenVerified() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var localRepoDir = workspace.PathInRoot("fake-awa-extensions");
            var registryDir = Path.Combine(localRepoDir, "registry");
            var artifactsDir = Path.Combine(localRepoDir, "artifacts");
            Directory.CreateDirectory(registryDir);
            Directory.CreateDirectory(artifactsDir);

            var v01Path = workspace.CreateStandardVsix(
                "pkgs/awacode.demo-0.1.0.vsix",
                publisher: "awacode",
                name: "demo",
                version: "0.1.0",
                displayName: "AwA Official Demo");

            var v02Path = workspace.CreateStandardVsix(
                "fake-awa-extensions/artifacts/awacode.demo-0.2.0.vsix",
                publisher: "awacode",
                name: "demo",
                version: "0.2.0",
                displayName: "AwA Official Demo");
            var trueV02Sha = VsixTestWorkspace.ComputeFileSha256(v02Path);
            var tamperedSha = new string('f', 64);
            Assert.NotEqual(trueV02Sha, tamperedSha, StringComparer.OrdinalIgnoreCase);

            var catalogPath = Path.Combine(registryDir, "catalog.json");
            WriteLocalCatalogJson(
                catalogPath,
                [
                    ("awacode.demo", "awacode", "demo", "0.2.0", "AwA Official Demo", "artifacts/awacode.demo-0.2.0.vsix", tamperedSha),
                ]);

            using var handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
            using var client = new OpenVsxRegistryClient(handler);

            var profileDir = workspace.CreateProfileDirectory("profile-local-official");
            var wsDir = workspace.PathInRoot("ws-local-official");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1320, 820);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            shell.SetOpenVsxClientForTesting(client);
            shell.LocalOfficialCatalogPathOverrideForTesting = catalogPath;

            host.Mount(new ExtensionUpdatesHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Install & trust v0.1.0.
            var installV01 = await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(v01Path));
            Assert.True(installV01.Succeeded, installV01.FailureMessage);
            var trustV01 = await ui.PumpWhileWaitingAsync(host, shell.TrustAndEnableExtensionAsync("awacode.demo"));
            Assert.True(trustV01.Succeeded, trustV01.FailureMessage);
            Assert.True(shell.IsExtensionTrusted("awacode.demo"));

            // Step A: Detect update from local catalog.json with tampered SHA-256 -> upgrade must be rejected!
            var detectedTampered = await ui.PumpWhileWaitingAsync(host, shell.CheckAllExtensionUpdatesAsync(notifyUser: false));
            await ui.DrainUiAsync(host, shell);

            var tamperedCand = Assert.Single(detectedTampered);
            Assert.Equal("awacode.demo", tamperedCand.ExtensionId);
            Assert.Equal("0.1.0", tamperedCand.InstalledVersion);
            Assert.Equal("0.2.0", tamperedCand.AvailableVersion);
            Assert.Equal(ExtensionUpdateSource.LocalOfficialCatalog, tamperedCand.Source);
            Assert.Equal(Path.GetFullPath(v02Path), tamperedCand.LocalVsixPath);
            Assert.Equal(tamperedSha, tamperedCand.ExpectedSha256);

            var harnessRoot = Assert.Single(host.FindAllBySlot("test-ext-updates-harness-slot"));
            var card = Assert.Single(FindAllBySlot(harnessRoot, "extension-update-card"));
            Assert.Equal("local-official", card.GetAttribute("data-update-source"));
            Assert.Contains("官方扩展库", CollectText(card), StringComparison.Ordinal);
            Assert.Contains("v0.1.0 → v0.2.0", CollectText(card), StringComparison.Ordinal);

            var tamperedResult = await ui.PumpWhileWaitingAsync(host, shell.UpdateSingleExtensionAsync("awacode.demo"));
            await ui.DrainUiAsync(host, shell);

            Assert.False(tamperedResult.Succeeded);
            Assert.Equal(VsixFailureCode.VsixManifestMismatch, tamperedResult.FailureCode);
            Assert.Contains("SHA-256", tamperedResult.FailureMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Installed v0.1.0 remains intact & trusted!
            var stillV01 = shell.ExtensionCatalog.FindExtension("awacode.demo");
            Assert.NotNull(stillV01);
            Assert.Equal("0.1.0", stillV01!.Version);
            Assert.True(stillV01.IsEnabled);
            Assert.True(shell.IsExtensionTrusted("awacode.demo"));
            Assert.Equal(1, shell.GetExtensionsUpdateBadgeCountOnUi());

            // Step B: Fix catalog.json SHA-256 -> re-check and perform SHA-256 verified single upgrade!
            WriteLocalCatalogJson(
                catalogPath,
                [
                    ("awacode.demo", "awacode", "demo", "0.2.0", "AwA Official Demo", "artifacts/awacode.demo-0.2.0.vsix", trueV02Sha),
                ]);

            var detectedVerified = await ui.PumpWhileWaitingAsync(host, shell.CheckAllExtensionUpdatesAsync(notifyUser: false));
            Assert.Single(detectedVerified);

            var verifiedResult = await ui.PumpWhileWaitingAsync(host, shell.UpdateSingleExtensionAsync("awacode.demo"));
            await ui.DrainUiAsync(host, shell);

            Assert.True(verifiedResult.Succeeded, verifiedResult.FailureMessage);
            Assert.True(verifiedResult.WasUpgrade);
            Assert.Equal("0.1.0", verifiedResult.PreviousVersion);
            Assert.NotNull(verifiedResult.Extension);
            Assert.Equal("0.2.0", verifiedResult.Extension!.Version);
            Assert.Equal(trueV02Sha, verifiedResult.Extension.PackageSha256);

            var upgraded = shell.ExtensionCatalog.FindExtension("awacode.demo");
            Assert.NotNull(upgraded);
            Assert.Equal("0.2.0", upgraded!.Version);
            Assert.Equal("0.1.0", upgraded.RollbackTarget?.Version);
            Assert.Equal(0, shell.GetExtensionsUpdateBadgeCountOnUi());
            Assert.Empty(shell.ExtensionUpdateCandidates);

            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 4. All Up-To-Date Check -> Emits "均为最新版本" Toast & Keeps Badge 0
    // =========================================================================

    [Fact]
    public Task CheckAllExtensionUpdatesAsync_WhenAllUpToDateOrIncompatiblePlatform_EmitsUpToDateToastAndKeepsBadgeZero() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var extOne = workspace.CreateStandardVsix(
                "pkgs/acme.one-1.0.0.vsix",
                publisher: "acme",
                name: "one",
                version: "1.0.0",
                displayName: "Acme One");
            var extNative = workspace.CreateStandardVsix(
                "pkgs/acme.native-1.0.0.vsix",
                publisher: "acme",
                name: "native",
                version: "1.0.0",
                displayName: "Acme Native");

            var profileDir = workspace.CreateProfileDirectory("profile-uptodate");
            var wsDir = workspace.PathInRoot("ws-uptodate");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1320, 820);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            var incompatiblePlatform = string.Equals(shell.OpenVsxHostTargetPlatform, "win32-x64", StringComparison.OrdinalIgnoreCase)
                ? "darwin-arm64"
                : "win32-x64";

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/api/acme/one")
                    return Task.FromResult(JsonResponse(BuildDetailJson("acme", "one", "1.0.0", "Acme One")));
                if (path == "/api/acme/native")
                    return Task.FromResult(JsonResponse(BuildDetailJson("acme", "native", "2.0.0", "Acme Native", targetPlatform: incompatiblePlatform)));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);
            shell.SetOpenVsxClientForTesting(client);
            shell.LocalOfficialCatalogPathOverrideForTesting = string.Empty;

            host.Mount(new ExtensionUpdatesHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(extOne))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(extNative))).Succeeded);

            var updates = await ui.PumpWhileWaitingAsync(host, shell.CheckAllExtensionUpdatesAsync(notifyUser: true));
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(updates);
            Assert.Equal(0, shell.GetExtensionsUpdateBadgeCountOnUi());
            Assert.Empty(shell.ExtensionUpdateCandidates);
            Assert.NotNull(shell.ExtensionUpdatesLastCheckedUtc);

            var toast = Assert.Single(shell.ActiveToastNotifications, static n => n.Source == "扩展市场");
            Assert.Equal(NotificationSeverity.Info, toast.Severity);
            Assert.Contains("均为最新版本", toast.Message, StringComparison.Ordinal);

            var harnessRoot = Assert.Single(host.FindAllBySlot("test-ext-updates-harness-slot"));
            var statusEl = Assert.Single(FindAllBySlot(harnessRoot, "extensions-updates-status"));
            Assert.Contains("所有已安装扩展均为最新", CollectText(statusEl), StringComparison.Ordinal);
            Assert.Empty(FindAllBySlot(harnessRoot, "extensions-update-all-btn"));

            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 5. Outdated Filter State Transitions & Dark / Light / High Contrast Themes
    // =========================================================================

    [Fact]
    public Task OutdatedFilterAndThemeAdaptation_TransitionsStateAndRendersCleanlyAcrossDarkLightAndHighContrast() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var outdatedVsix = workspace.CreateStandardVsix(
                "pkgs/acme.old-1.0.0.vsix",
                publisher: "acme",
                name: "old",
                version: "1.0.0",
                displayName: "Acme Old");
            var freshVsix = workspace.CreateStandardVsix(
                "pkgs/acme.fresh-3.0.0.vsix",
                publisher: "acme",
                name: "fresh",
                version: "3.0.0",
                displayName: "Acme Fresh");

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/api/acme/old")
                    return Task.FromResult(JsonResponse(BuildDetailJson("acme", "old", "1.1.0", "Acme Old")));
                if (path == "/api/acme/fresh")
                    return Task.FromResult(JsonResponse(BuildDetailJson("acme", "fresh", "3.0.0", "Acme Fresh")));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-themes");
            var wsDir = workspace.PathInRoot("ws-themes");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1320, 820);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            shell.SetOpenVsxClientForTesting(client);
            shell.LocalOfficialCatalogPathOverrideForTesting = string.Empty;

            host.Mount(new ExtensionUpdatesHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(outdatedVsix))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(freshVsix))).Succeeded);

            // Toggle filter on and off before check.
            Assert.False(shell.IsExtensionOutdatedFilterActive);
            shell.ToggleExtensionOutdatedFilterOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsExtensionOutdatedFilterActive);

            var harnessRoot = Assert.Single(host.FindAllBySlot("test-ext-updates-harness-slot"));
            var filterBtn = Assert.Single(FindAllBySlot(harnessRoot, "extensions-outdated-filter-btn"));
            Assert.Equal("true", filterBtn.GetAttribute("aria-pressed"));

            shell.ToggleExtensionOutdatedFilterOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsExtensionOutdatedFilterActive);
            Assert.Equal("false", Assert.Single(FindAllBySlot(harnessRoot, "extensions-outdated-filter-btn")).GetAttribute("aria-pressed"));

            // ShowOutdatedExtensionsOnUi opens Extensions sidebar, activates filter, and triggers initial check!
            Assert.Null(shell.ExtensionUpdatesLastCheckedUtc);
            shell.ShowOutdatedExtensionsOnUi();
            await ui.WaitUntilAsync(
                host,
                () => shell.ExtensionUpdatesLastCheckedUtc is not null && shell.GetExtensionsUpdateBadgeCountOnUi() == 1,
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsExtensionOutdatedFilterActive);
            var extActivity = host.FindAllBySlot("activity-item")
                .Single(static e => e.GetAttribute("data-activity-id") == "extensions");
            Assert.Equal("true", extActivity.GetAttribute("data-selected"));

            var oldExt = shell.ExtensionCatalog.FindExtension("acme.old")!;
            var freshExt = shell.ExtensionCatalog.FindExtension("acme.fresh")!;
            Assert.True(shell.ShouldIncludeInstalledExtensionInCurrentFilterOnUi(oldExt));
            Assert.False(shell.ShouldIncludeInstalledExtensionInCurrentFilterOnUi(freshExt));

            // Theme adaptation across Dark Modern, Light Modern, and High Contrast Dark.
            string[] themeChecks = ["Default Dark Modern", "Default Light Modern", "Default High Contrast"];
            string[] expectedKinds = ["dark", "light", "hc"];

            for (int i = 0; i < themeChecks.Length; i++)
            {
                shell.ApplyLiveThemeOverrideOnUi(themeChecks[i]);
                await ui.DrainUiAsync(host, shell);

                var currentHarness = Assert.Single(host.FindAllBySlot("test-ext-updates-harness-slot"));
                var panel = Assert.Single(FindAllBySlot(currentHarness, "extensions-updates-panel"));
                Assert.Equal(themeChecks[i], panel.GetAttribute("data-theme-id"));
                Assert.Equal(expectedKinds[i], panel.GetAttribute("data-theme-kind"));
                Assert.Equal("true", panel.GetAttribute("data-outdated-filter"));
                Assert.Single(FindAllBySlot(panel, "extension-update-card"));

                using var bmp = host.RenderBitmap();
                Assert.True(bmp.Width > 0 && bmp.Height > 0);
            }

            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 6. Dual-Source Merge Semantics (SemVer Winner / Verified Local Tie) + Auto-Check Setting
    // =========================================================================

    [Fact]
    public Task DualSourceMergeAndAutoCheckSetting_SelectsWinnerDeterministicallyAndHonorsConfigFlag() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var localRepoDir = workspace.PathInRoot("merge-awa-extensions");
            var registryDir = Path.Combine(localRepoDir, "registry");
            var artifactsDir = Path.Combine(localRepoDir, "artifacts");
            Directory.CreateDirectory(registryDir);
            Directory.CreateDirectory(artifactsDir);

            // Ext A: installed 0.1.0 -> local catalog 0.3.0 (verified) vs Open VSX 0.4.0 -> Open VSX wins!
            var extAInstalled = workspace.CreateStandardVsix(
                "pkgs/contoso.exta-0.1.0.vsix",
                publisher: "contoso",
                name: "exta",
                version: "0.1.0",
                displayName: "Ext A");
            var extALocal = workspace.CreateStandardVsix(
                "merge-awa-extensions/artifacts/contoso.exta-0.3.0.vsix",
                publisher: "contoso",
                name: "exta",
                version: "0.3.0",
                displayName: "Ext A");
            var extALocalSha = VsixTestWorkspace.ComputeFileSha256(extALocal);

            // Ext B: installed 0.1.0 -> local catalog 0.3.0 (verified) vs Open VSX 0.3.0 -> tie prefers LocalOfficialCatalog!
            var extBInstalled = workspace.CreateStandardVsix(
                "pkgs/contoso.extb-0.1.0.vsix",
                publisher: "contoso",
                name: "extb",
                version: "0.1.0",
                displayName: "Ext B");
            var extBLocal = workspace.CreateStandardVsix(
                "merge-awa-extensions/artifacts/contoso.extb-0.3.0.vsix",
                publisher: "contoso",
                name: "extb",
                version: "0.3.0",
                displayName: "Ext B");
            var extBLocalSha = VsixTestWorkspace.ComputeFileSha256(extBLocal);

            // Ext C (official publisher): local catalog 0.3.0 vs a same-named Open VSX entry 0.9.0 -> the registry is ignored,
            // because official extensions are only distributed through GitHub Releases.
            var extCInstalled = workspace.CreateStandardVsix(
                "pkgs/awacode.extc-0.1.0.vsix",
                publisher: "awacode",
                name: "extc",
                version: "0.1.0",
                displayName: "Ext C");
            var extCLocal = workspace.CreateStandardVsix(
                "merge-awa-extensions/artifacts/awacode.extc-0.3.0.vsix",
                publisher: "awacode",
                name: "extc",
                version: "0.3.0",
                displayName: "Ext C");
            var extCLocalSha = VsixTestWorkspace.ComputeFileSha256(extCLocal);
            int officialRegistryRequests = 0;

            var catalogPath = Path.Combine(registryDir, "catalog.json");
            WriteLocalCatalogJson(
                catalogPath,
                [
                    ("contoso.exta", "contoso", "exta", "0.3.0", "Ext A", "artifacts/contoso.exta-0.3.0.vsix", extALocalSha),
                    ("contoso.extb", "contoso", "extb", "0.3.0", "Ext B", "artifacts/contoso.extb-0.3.0.vsix", extBLocalSha),
                    ("awacode.extc", "awacode", "extc", "0.3.0", "Ext C", "artifacts/awacode.extc-0.3.0.vsix", extCLocalSha),
                ]);

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.StartsWith("/api/awacode/", StringComparison.Ordinal))
                    Interlocked.Increment(ref officialRegistryRequests);
                return Task.FromResult(path switch
                {
                    "/api/contoso/exta" => JsonResponse(BuildDetailJson("contoso", "exta", "0.4.0", "Ext A")),
                    "/api/contoso/extb" => JsonResponse(BuildDetailJson("contoso", "extb", "0.3.0", "Ext B")),
                    "/api/awacode/extc" => JsonResponse(BuildDetailJson("awacode", "extc", "0.9.0", "Ext C")),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                });
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-merge");
            var wsDir = workspace.PathInRoot("ws-merge");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            shell.SetOpenVsxClientForTesting(client);
            shell.LocalOfficialCatalogPathOverrideForTesting = catalogPath;

            host.Mount(new ExtensionUpdatesHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(extAInstalled))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(extBInstalled))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(extCInstalled))).Succeeded);

            // Explicitly disable extensions.autoCheckUpdates -> ScheduleAutoCheckExtensionUpdatesIfEnabledOnUi must be a no-op.
            await File.WriteAllTextAsync(
                Path.Combine(profileDir, "settings.json"),
                """{"extensions.autoCheckUpdates": false}""",
                Encoding.UTF8);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());

            shell.ScheduleAutoCheckExtensionUpdatesIfEnabledOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.ExtensionUpdatesLastCheckedUtc);

            // Enable extensions.autoCheckUpdates in user settings.json -> reload -> auto-check runs silently!
            await File.WriteAllTextAsync(
                Path.Combine(profileDir, "settings.json"),
                """{"extensions.autoCheckUpdates": true}""",
                Encoding.UTF8);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());

            shell.ScheduleAutoCheckExtensionUpdatesIfEnabledOnUi();
            await ui.WaitUntilAsync(
                host,
                () => shell.ExtensionUpdatesLastCheckedUtc is not null && shell.GetExtensionsUpdateBadgeCountOnUi() == 3,
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            // Silent check emits ZERO notifications!
            Assert.Empty(shell.ActiveToastNotifications);

            // Merge verification: Ext A -> OpenVsx 0.4.0; Ext B -> LocalOfficialCatalog 0.3.0; Ext C never asks Open VSX.
            var candA = shell.ExtensionUpdateCandidates["contoso.exta"];
            Assert.Equal(ExtensionUpdateSource.OpenVsx, candA.Source);
            Assert.Equal("0.4.0", candA.AvailableVersion);

            var candB = shell.ExtensionUpdateCandidates["contoso.extb"];
            Assert.Equal(ExtensionUpdateSource.LocalOfficialCatalog, candB.Source);
            Assert.Equal("0.3.0", candB.AvailableVersion);

            var candC = shell.ExtensionUpdateCandidates["awacode.extc"];
            Assert.Equal(ExtensionUpdateSource.LocalOfficialCatalog, candC.Source);
            Assert.Equal("0.3.0", candC.AvailableVersion);
            Assert.Equal(0, Volatile.Read(ref officialRegistryRequests));

            // Legacy OpenVsxAvailableUpdates mirrors only OpenVSX-sourced candidates.
            Assert.True(shell.OpenVsxAvailableUpdates.ContainsKey("contoso.exta"));
            Assert.False(shell.OpenVsxAvailableUpdates.ContainsKey("contoso.extb"));
            Assert.False(shell.OpenVsxAvailableUpdates.ContainsKey("awacode.extc"));

            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 7. Interactive UI Button Click (Single Update) & Partial Batch Failure Handling
    // =========================================================================

    [Fact]
    public Task InteractiveUpdateButtonsAndPartialBatchFailure_HandleSingleClickAndMixedBatchCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var localRepoDir = workspace.PathInRoot("mixed-awa-extensions");
            var registryDir = Path.Combine(localRepoDir, "registry");
            var artifactsDir = Path.Combine(localRepoDir, "artifacts");
            Directory.CreateDirectory(registryDir);
            Directory.CreateDirectory(artifactsDir);

            var okV1 = workspace.CreateStandardVsix("pkgs/awacode.ok-0.1.0.vsix", publisher: "awacode", name: "ok", version: "0.1.0", displayName: "AwA OK");
            var okV2 = workspace.CreateStandardVsix("mixed-awa-extensions/artifacts/awacode.ok-0.2.0.vsix", publisher: "awacode", name: "ok", version: "0.2.0", displayName: "AwA OK");
            var okV2Sha = VsixTestWorkspace.ComputeFileSha256(okV2);

            var badV1 = workspace.CreateStandardVsix("pkgs/awacode.bad-0.1.0.vsix", publisher: "awacode", name: "bad", version: "0.1.0", displayName: "AwA Bad");
            var badV2 = workspace.CreateStandardVsix("mixed-awa-extensions/artifacts/awacode.bad-0.2.0.vsix", publisher: "awacode", name: "bad", version: "0.2.0", displayName: "AwA Bad");
            _ = badV2;

            var catalogPath = Path.Combine(registryDir, "catalog.json");
            WriteLocalCatalogJson(
                catalogPath,
                [
                    ("awacode.ok", "awacode", "ok", "0.2.0", "AwA OK", "artifacts/awacode.ok-0.2.0.vsix", okV2Sha),
                    ("awacode.bad", "awacode", "bad", "0.2.0", "AwA Bad", "artifacts/awacode.bad-0.2.0.vsix", new string('0', 64)),
                ]);

            using var handler = new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
            using var client = new OpenVsxRegistryClient(handler);

            var profileDir = workspace.CreateProfileDirectory("profile-mixed");
            var wsDir = workspace.PathInRoot("ws-mixed");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1320, 820);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            shell.SetOpenVsxClientForTesting(client);
            shell.LocalOfficialCatalogPathOverrideForTesting = catalogPath;

            host.Mount(new ExtensionUpdatesHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(okV1))).Succeeded);
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.InstallVsixAsync(badV1))).Succeeded);

            // Click the rendered "检查更新" button via ArcTestHost.
            var harnessRoot = Assert.Single(host.FindAllBySlot("test-ext-updates-harness-slot"));
            var checkBtn = Assert.Single(FindAllBySlot(harnessRoot, "extensions-check-updates-btn"));
            host.Click(checkBtn);

            await ui.WaitUntilAsync(
                host,
                () => shell.ExtensionUpdatesLastCheckedUtc is not null && shell.GetExtensionsUpdateBadgeCountOnUi() == 2,
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            // Clear check toast before testing batch warning toast.
            shell.ClearAllNotificationsOnUi();
            await ui.DrainUiAsync(host, shell);

            // Run UpdateAllAvailableExtensionsAsync: awacode.ok succeeds, awacode.bad fails SHA-256 check!
            var report = await ui.PumpWhileWaitingAsync(host, shell.UpdateAllAvailableExtensionsAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(2, report.CheckedCount);
            Assert.Equal(2, report.UpdatesFoundCount);
            Assert.Equal(1, report.UpdatedCount);
            Assert.Equal(1, report.FailedCount);
            Assert.Equal(["awacode.ok"], report.UpdatedIds);
            var failure = Assert.Single(report.Failures);
            Assert.Equal("awacode.bad", failure.ExtensionId);
            Assert.Contains("SHA-256", failure.Error, StringComparison.OrdinalIgnoreCase);

            Assert.Equal("0.2.0", shell.ExtensionCatalog.FindExtension("awacode.ok")!.Version);
            Assert.Equal("0.1.0", shell.ExtensionCatalog.FindExtension("awacode.bad")!.Version);
            Assert.Equal(1, shell.GetExtensionsUpdateBadgeCountOnUi());

            var warnToast = Assert.Single(shell.ActiveToastNotifications, static n => n.Source == "扩展市场");
            Assert.Equal(NotificationSeverity.Warning, warnToast.Severity);
            Assert.Contains("已更新 1 个扩展，1 个失败", warnToast.Message, StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Test Harness & Reflection-Free Helpers
    // =========================================================================

    private sealed partial class ExtensionUpdatesBannerSlot(Workbench shell) : Component
    {
        protected override Node Build()
        {
            NodeList nodes = [];
            shell.RenderExtensionUpdatesBannerOnUi(nodes);
            var container = new Div
            {
                Style = "width:340px;height:100%;flex-shrink:0;display:flex;flex-direction:column;overflow-y:auto;",
                Children = nodes,
            };
            container.Attributes["data-slot"] = "test-ext-updates-harness-slot";
            return container;
        }
    }

    private sealed partial class ExtensionUpdatesHostHarness(Workbench shell) : Component
    {
        protected override Node Build() =>
            new Div
            {
                Style = "width:100%;height:100%;display:flex;flex-direction:row;overflow:hidden;",
                Children =
                [
                    new ExtensionUpdatesBannerSlot(shell),
                    new Div
                    {
                        Style = "flex:1;min-width:0;height:100%;display:flex;flex-direction:column;overflow:hidden;",
                        Children = [shell],
                    },
                ],
            };
    }

    private static Workbench CreateTestWorkbench(string workspaceDir, string profileDir) =>
        new(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            InitialSidebarView = "files",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private static void WriteLocalCatalogJson(
        string path,
        IReadOnlyList<(string Id, string Publisher, string Name, string Version, string DisplayName, string VsxRelativePath, string Sha256)> entries)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("name", "AwA.Extensions Test Catalog");
            writer.WritePropertyName("extensions");
            writer.WriteStartArray();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                writer.WriteStartObject();
                writer.WriteString("id", e.Id);
                writer.WriteString("publisher", e.Publisher);
                writer.WriteString("name", e.Name);
                writer.WriteString("version", e.Version);
                writer.WriteString("displayName", e.DisplayName);
                writer.WriteString("vsixRelativePath", e.VsxRelativePath);
                writer.WriteString("sha256", e.Sha256);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static string BuildDetailJson(
        string ns,
        string name,
        string version,
        string displayName,
        string targetPlatform = "universal")
    {
        var dlUrl = $"https://open-vsx.org/api/{ns}/{name}/{version}/file/{ns}.{name}-{version}.vsix";
        var shaUrl = $"https://open-vsx.org/api/{ns}/{name}/{version}/file/{ns}.{name}-{version}.sha256";
        var detailUrl = $"https://open-vsx.org/api/{ns}/{name}/{version}";

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("url", detailUrl);
            writer.WriteString("namespace", ns);
            writer.WriteString("name", name);
            writer.WriteString("version", version);
            writer.WriteString("timestamp", "2026-06-01T00:00:00Z");
            writer.WriteString("displayName", displayName);
            writer.WriteString("description", $"{displayName} Open VSX package");
            writer.WriteNumber("downloadCount", 42_000);
            writer.WriteNumber("averageRating", 4.8);
            writer.WriteBoolean("verified", true);
            writer.WriteBoolean("deprecated", false);
            writer.WriteBoolean("preRelease", false);
            writer.WriteString("targetPlatform", targetPlatform);
            writer.WriteString("license", "MIT");

            writer.WritePropertyName("engines");
            writer.WriteStartObject();
            writer.WriteString("vscode", "^1.150.0");
            writer.WriteEndObject();

            writer.WritePropertyName("allVersions");
            writer.WriteStartObject();
            writer.WriteString("latest", detailUrl);
            writer.WriteString(version, detailUrl);
            writer.WriteEndObject();

            writer.WritePropertyName("downloads");
            writer.WriteStartObject();
            writer.WriteString(targetPlatform, dlUrl);
            writer.WriteEndObject();

            writer.WritePropertyName("files");
            writer.WriteStartObject();
            writer.WriteString("download", dlUrl);
            writer.WriteString("sha256", shaUrl);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage TextResponse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "text/plain"),
    };

    private static HttpResponseMessage BinaryResponse(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = bytes.Length;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        List<Element> results = [];
        Walk(root, slot, results);
        return results;

        static void Walk(Element el, string targetSlot, List<Element> acc)
        {
            if (string.Equals(el.GetAttribute("data-slot"), targetSlot, StringComparison.Ordinal))
                acc.Add(el);
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], targetSlot, acc);
        }
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
                acc.Append(te.Content);
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], acc);
        }
    }

    private static void UpdateMax(ref int location, int value)
    {
        while (true)
        {
            int current = Volatile.Read(ref location);
            if (value <= current)
                return;
            if (Interlocked.CompareExchange(ref location, value, current) == current)
                return;
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ArcControls.Register();
            ArcTheme.Register();
            _ = ArcThemeManager.MotionLevel;

            using var ui = new UiTestContext();
            try
            {
                var bodyTask = body(ui);
                ui.PumpContinuationsUntilDone(bodyTask);
                bodyTask.GetAwaiter().GetResult();
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.Wave30.ExtUpdates.UiTest",
        };
        thread.Start();
        return done.Task;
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

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + 5000;
            while (shell.IsBusy && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;
            while (!task.IsCompleted && Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                await Task.Delay(10);
            }

            Assert.True(task.IsCompleted, "Async extension updates operation timed out while pumping UI thread.");
            await YieldOnUiAsync();
            host.Frame();
            return await task;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(8)).TotalMilliseconds;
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
