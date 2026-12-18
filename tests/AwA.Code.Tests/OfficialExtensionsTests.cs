using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwA.Arc.Tests;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class OfficialExtensionsTests : IDisposable
{
    private readonly VsixTestWorkspace workspace = new("awacode-official-ext-");

    public void Dispose() => workspace.Dispose();

    [Fact]
    public async Task FetchLatestCatalogAsync_ReadsGitHubReleaseCatalogAsset_AndResolvesUrls()
    {
        var catalogJson = """
            {
              "schemaVersion": 2,
              "name": "AwA.Extensions Official Catalog",
              "repository": "AwAUI/AwA.Extensions",
              "releaseTag": "v0.3.0",
              "extensions": [
                {
                  "id": "awacode.csharp",
                  "publisher": "awacode",
                  "name": "csharp",
                  "version": "0.3.0",
                  "displayName": "AwA C# (.NET & Roslyn)",
                  "description": "MIT C# Dev Kit parity",
                  "categories": ["Programming Languages", "Testing"],
                  "directory": "extensions/awa-csharp",
                  "assetName": "awacode.csharp-0.3.0.vsix",
                  "sha256": "1fe2a9d7cbc2d318380291f3d7fd8e4e1bc9a4344857ed75dc783e0a6e1881e6",
                  "byteLength": 112183,
                  "languages": ["csharp", "razor"],
                  "commandCount": 50,
                  "settingCount": 28
                }
              ]
            }
            """;

        var releaseJson = """
            {
              "tag_name": "v0.3.0",
              "assets": [
                {
                  "name": "catalog.json",
                  "browser_download_url": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.3.0/catalog.json",
                  "size": 1024
                },
                {
                  "name": "awacode.csharp-0.3.0.vsix",
                  "browser_download_url": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.3.0/awacode.csharp-0.3.0.vsix",
                  "size": 112183
                },
                {
                  "name": "awacode.csharp-0.3.0.vsix.sha256",
                  "browser_download_url": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.3.0/awacode.csharp-0.3.0.vsix.sha256",
                  "size": 95
                }
              ]
            }
            """;

        using var handler = new StubHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url == "https://api.github.com/repos/AwAUI/AwA.Extensions/releases/latest")
                return Task.FromResult(JsonResponse(releaseJson));
            if (url == "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.3.0/catalog.json")
                return Task.FromResult(JsonResponse(catalogJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new OfficialExtensionCatalogClient(handler);
        var catalog = await client.FetchLatestCatalogAsync();

        Assert.NotNull(catalog);
        Assert.Equal("v0.3.0", catalog!.ReleaseTag);
        Assert.Equal("AwAUI/AwA.Extensions", catalog.Repository);
        var ext = Assert.Single(catalog.Extensions);
        Assert.Equal("awacode.csharp", ext.Id);
        Assert.Equal("0.3.0", ext.Version);
        Assert.Equal("https://github.com/AwAUI/AwA.Extensions/releases/download/v0.3.0/awacode.csharp-0.3.0.vsix", ext.DownloadUrl);
        Assert.Equal("https://github.com/AwAUI/AwA.Extensions/releases/download/v0.3.0/awacode.csharp-0.3.0.vsix.sha256", ext.Sha256Url);
        Assert.Equal("https://raw.githubusercontent.com/AwAUI/AwA.Extensions/v0.3.0/extensions/awa-csharp/icon.svg", ext.IconUrl);
        Assert.Equal("https://raw.githubusercontent.com/AwAUI/AwA.Extensions/v0.3.0/extensions/awa-csharp/README.md", ext.ReadmeUrl);
        Assert.Equal(50, ext.CommandCount);
        Assert.Equal(28, ext.SettingCount);
    }

    [Fact]
    public async Task FetchLatestCatalogAsync_FallbackSynthesizesFromVsixAssetsAndSha256Sums()
    {
        var fakeSha = "a910a20f0fdfaba167e907bd2497aa52b5a84cc51d49fb5b1fac398b013bb760";
        var releaseJson = """
            {
              "tag_name": "v0.1.0",
              "assets": [
                {
                  "name": "awacode.go-0.1.0.vsix",
                  "browser_download_url": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.1.0/awacode.go-0.1.0.vsix",
                  "size": 33404
                },
                {
                  "name": "SHA256SUMS.txt",
                  "browser_download_url": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.1.0/SHA256SUMS.txt",
                  "size": 90
                }
              ]
            }
            """;

        using var handler = new StubHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(releaseJson));
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
                return Task.FromResult(TextResponse($"{fakeSha}  awacode.go-0.1.0.vsix\n"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new OfficialExtensionCatalogClient(handler);
        var catalog = await client.FetchLatestCatalogAsync();

        Assert.NotNull(catalog);
        var ext = Assert.Single(catalog!.Extensions);
        Assert.Equal("awacode.go", ext.Id);
        Assert.Equal("0.1.0", ext.Version);
        Assert.Equal(fakeSha, ext.ExpectedSha256);
        Assert.Equal(33404, ext.ByteLength);
    }

    [Theory]
    [InlineData("darwin-arm64", "awacode.csharp-0.3.0-darwin-arm64.vsix", "576cffd2bd2bc5ee0be576eb63f2c644b15baa63a334c68228b683b076a18faf", 4749274L)]
    [InlineData("linux-x64", "awacode.csharp-0.3.0.vsix", "1fe2a9d7cbc2d318380291f3d7fd8e4e1bc9a4344857ed75dc783e0a6e1881e6", 112183L)]
    public async Task FetchLatestCatalogAsync_PrefersPlatformPackageForHostPlatform(
        string hostPlatform, string expectedAsset, string expectedSha, long expectedBytes)
    {
        const string Base = "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.3.0";
        var catalogJson = """
            {
              "schemaVersion": 2,
              "repository": "AwAUI/AwA.Extensions",
              "releaseTag": "v0.3.0",
              "extensions": [
                {
                  "id": "awacode.csharp", "publisher": "awacode", "name": "csharp", "version": "0.3.0",
                  "assetName": "awacode.csharp-0.3.0.vsix",
                  "sha256": "1fe2a9d7cbc2d318380291f3d7fd8e4e1bc9a4344857ed75dc783e0a6e1881e6",
                  "byteLength": 112183,
                  "platforms": [
                    {
                      "targetPlatform": "darwin-arm64",
                      "assetName": "awacode.csharp-0.3.0-darwin-arm64.vsix",
                      "sha256": "576cffd2bd2bc5ee0be576eb63f2c644b15baa63a334c68228b683b076a18faf",
                      "byteLength": 4749274
                    }
                  ]
                }
              ]
            }
            """;
        var releaseJson = $$"""
            {
              "tag_name": "v0.3.0",
              "assets": [
                { "name": "catalog.json", "browser_download_url": "{{Base}}/catalog.json", "size": 1024 },
                { "name": "awacode.csharp-0.3.0.vsix", "browser_download_url": "{{Base}}/awacode.csharp-0.3.0.vsix", "size": 112183 },
                { "name": "awacode.csharp-0.3.0.vsix.sha256", "browser_download_url": "{{Base}}/awacode.csharp-0.3.0.vsix.sha256", "size": 95 },
                { "name": "awacode.csharp-0.3.0-darwin-arm64.vsix", "browser_download_url": "{{Base}}/awacode.csharp-0.3.0-darwin-arm64.vsix", "size": 4749274 },
                { "name": "awacode.csharp-0.3.0-darwin-arm64.vsix.sha256", "browser_download_url": "{{Base}}/awacode.csharp-0.3.0-darwin-arm64.vsix.sha256", "size": 108 }
              ]
            }
            """;

        using var handler = new StubHttpHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse(releaseJson));
            if (url == $"{Base}/catalog.json")
                return Task.FromResult(JsonResponse(catalogJson));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new OfficialExtensionCatalogClient(handler, new OfficialExtensionCatalogOptions { TargetPlatform = hostPlatform });
        var catalog = await client.FetchLatestCatalogAsync();

        var ext = Assert.Single(catalog!.Extensions);
        Assert.Equal(expectedAsset, ext.AssetName);
        Assert.Equal($"{Base}/{expectedAsset}", ext.DownloadUrl);
        Assert.Equal($"{Base}/{expectedAsset}.sha256", ext.Sha256Url);
        Assert.Equal(expectedSha, ext.ExpectedSha256);
        Assert.Equal(expectedBytes, ext.ByteLength);
        Assert.Equal(expectedAsset.Contains("darwin", StringComparison.Ordinal) ? "darwin-arm64" : "universal", ext.TargetPlatform);
    }

    [Theory]
    [InlineData("win32-x64", "awacode.csharp-0.4.0-beta.1-win32-x64.vsix", "win32-x64")]
    [InlineData("darwin-x64", "awacode.csharp-0.4.0-beta.1.vsix", "universal")]
    public async Task FetchLatestCatalogAsync_FallbackPicksMatchingPlatformAssetAndIgnoresOthers(
        string hostPlatform, string expectedAsset, string expectedPlatform)
    {
        const string Base = "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.4.0-beta.1";
        var releaseJson = $$"""
            {
              "tag_name": "v0.4.0-beta.1",
              "assets": [
                { "name": "awacode.csharp-0.4.0-beta.1.vsix", "browser_download_url": "{{Base}}/awacode.csharp-0.4.0-beta.1.vsix", "size": 100 },
                { "name": "awacode.csharp-0.4.0-beta.1-win32-x64.vsix", "browser_download_url": "{{Base}}/awacode.csharp-0.4.0-beta.1-win32-x64.vsix", "size": 200 },
                { "name": "awacode.csharp-0.4.0-beta.1-linux-arm64.vsix", "browser_download_url": "{{Base}}/awacode.csharp-0.4.0-beta.1-linux-arm64.vsix", "size": 300 }
              ]
            }
            """;

        using var handler = new StubHttpHandler((req, _) =>
            Task.FromResult(req.RequestUri!.AbsoluteUri.EndsWith("/releases/latest", StringComparison.Ordinal)
                ? JsonResponse(releaseJson)
                : new HttpResponseMessage(HttpStatusCode.NotFound)));

        using var client = new OfficialExtensionCatalogClient(handler, new OfficialExtensionCatalogOptions { TargetPlatform = hostPlatform });
        var catalog = await client.FetchLatestCatalogAsync();

        var ext = Assert.Single(catalog!.Extensions);
        Assert.Equal("awacode.csharp", ext.Id);
        Assert.Equal("0.4.0-beta.1", ext.Version);
        Assert.Equal(expectedAsset, ext.AssetName);
        Assert.Equal(expectedPlatform, ext.TargetPlatform);
    }

    [Fact]
    public async Task DownloadVsixAsync_VerifiesSha256_AndRejectsTamperedPayload()
    {
        var goodBytes = Encoding.UTF8.GetBytes("deterministic-vsix-payload-for-test");
        var goodSha = Convert.ToHexStringLower(SHA256.HashData(goodBytes));
        var badSha = new string('0', 64);

        using var handler = new StubHttpHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith(".vsix", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(goodBytes),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new OfficialExtensionCatalogClient(handler);
        var destDir = workspace.PathInRoot("dl-cache");

        // 1. Valid SHA-256 succeeds
        var ok = await client.DownloadVsixAsync(
            "awacode.go",
            "0.1.0",
            "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.1.0/awacode.go-0.1.0.vsix",
            destDir,
            expectedSha256: goodSha);
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.True(ok.Sha256Verified);
        Assert.Equal(goodSha, ok.ActualSha256);
        Assert.True(File.Exists(ok.LocalVsixPath!));

        // 2. Tampered SHA-256 is rejected and leaves no stray .part files
        var bad = await client.DownloadVsixAsync(
            "awacode.go",
            "0.1.0",
            "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.1.0/awacode.go-0.1.0.vsix",
            destDir,
            expectedSha256: badSha);
        Assert.False(bad.Succeeded);
        Assert.Contains("SHA-256", bad.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(destDir, "*.part"));

        // 3. Plain remote HTTP URL is blocked
        var insecure = await client.DownloadVsixAsync(
            "awacode.go",
            "0.1.0",
            "http://evil.example/awacode.go-0.1.0.vsix",
            destDir,
            expectedSha256: goodSha);
        Assert.False(insecure.Succeeded);
        Assert.Contains("Blocked insecure", insecure.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task ExtensionsSidebar_ShowsOfficialExtensionsSection_InstallsFromRelease_AndOpensDetail() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var vsixPath = workspace.CreateStandardVsix(
                "awacode.demo-0.2.0.vsix",
                publisher: "awacode",
                name: "demo",
                version: "0.2.0",
                engineVscode: "^1.85.0",
                displayName: "AwA Demo Official",
                main: null);
            var vsixBytes = await File.ReadAllBytesAsync(vsixPath);
            var vsixSha = Convert.ToHexStringLower(SHA256.HashData(vsixBytes));

            var catalogJson = $$"""
                {
                  "schemaVersion": 2,
                  "name": "AwA.Extensions Official Catalog",
                  "repository": "AwAUI/AwA.Extensions",
                  "releaseTag": "v0.2.0",
                  "extensions": [
                    {
                      "id": "awacode.demo",
                      "publisher": "awacode",
                      "name": "demo",
                      "version": "0.2.0",
                      "displayName": "AwA Demo Official",
                      "description": "Official demo extension delivered via GitHub Release",
                      "categories": ["Programming Languages"],
                      "assetName": "awacode.demo-0.2.0.vsix",
                      "downloadUrl": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.2.0/awacode.demo-0.2.0.vsix",
                      "iconUrl": "https://raw.githubusercontent.com/AwAUI/AwA.Extensions/v0.2.0/extensions/awa-demo/icon.svg",
                      "readmeUrl": "https://raw.githubusercontent.com/AwAUI/AwA.Extensions/v0.2.0/extensions/awa-demo/README.md",
                      "sha256": "{{vsixSha}}",
                      "byteLength": {{vsixBytes.Length}},
                      "languages": ["demo"],
                      "commandCount": 3,
                      "settingCount": 1
                    },
                    {
                      "id": "awacode.rust",
                      "publisher": "awacode",
                      "name": "rust",
                      "version": "0.1.0",
                      "displayName": "AwA Rust",
                      "description": "Rust & Cargo companion",
                      "assetName": "awacode.rust-0.1.0.vsix",
                      "downloadUrl": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.2.0/awacode.rust-0.1.0.vsix",
                      "sha256": "{{vsixSha}}",
                      "byteLength": {{vsixBytes.Length}},
                      "languages": ["rust"],
                      "commandCount": 12,
                      "settingCount": 14
                    }
                  ]
                }
                """;

            var releaseJson = """
                {
                  "tag_name": "v0.2.0",
                  "assets": [
                    {
                      "name": "catalog.json",
                      "browser_download_url": "https://github.com/AwAUI/AwA.Extensions/releases/download/v0.2.0/catalog.json",
                      "size": 1024
                    }
                  ]
                }
                """;

            using var officialHandler = new StubHttpHandler((req, _) =>
            {
                var url = req.RequestUri!.AbsoluteUri;
                if (url == "https://api.github.com/repos/AwAUI/AwA.Extensions/releases/latest")
                    return Task.FromResult(JsonResponse(releaseJson));
                if (url.EndsWith("/catalog.json", StringComparison.Ordinal))
                    return Task.FromResult(JsonResponse(catalogJson));
                if (url.EndsWith("/awacode.demo-0.2.0.vsix", StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(vsixBytes) });
                if (url.EndsWith("/icon.svg", StringComparison.Ordinal))
                    return Task.FromResult(TextResponse("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 16\"><rect width=\"16\" height=\"16\" fill=\"#0078d4\"/></svg>"));
                if (url.EndsWith("/README.md", StringComparison.Ordinal))
                    return Task.FromResult(TextResponse("# AwA Demo Official\n\nInstalled from GitHub Release."));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var officialClient = new OfficialExtensionCatalogClient(officialHandler);
            using var emptyOpenVsxClient = new OpenVsxRegistryClient(new StubHttpHandler((_, _) =>
                Task.FromResult(JsonResponse("""{"offset":0,"totalSize":0,"extensions":[]}"""))));

            var wsDir = Directory.CreateDirectory(workspace.PathInRoot("ws-official")).FullName;
            var profileDir = workspace.CreateProfileDirectory("profile-official");

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                InitialSidebarView = "extensions",
                DisableExtensionHost = true,
                IsWorkspaceTrusted = true,
                DisplayLocaleOverride = "zh-CN",
            });
            shell.LocalOfficialCatalogPathOverrideForTesting = string.Empty;
            shell.SetOpenVsxClientForTesting(emptyOpenVsxClient);
            shell.SetOfficialExtensionCatalogClientForTesting(officialClient);
            host.Mount(shell);

            await ui.WaitUntilAsync(
                host,
                () => host.FindAllBySlot("official-extension-item").Count == 2,
                TimeSpan.FromSeconds(8));

            // Verify all three accordion sections exist: 已安装 + 官方插件 + 推荐
            var installedHeader = host.FindBySlot("extensions-installed-section");
            var officialHeader = host.FindBySlot("extensions-official-section");
            var recommendedHeader = host.FindBySlot("extensions-recommended-section");
            Assert.NotNull(installedHeader);
            Assert.NotNull(officialHeader);
            Assert.NotNull(recommendedHeader);
            Assert.Contains("官方插件", CollectText(officialHeader!), StringComparison.Ordinal);

            // Verify @official search filter works
            shell.ApplyExtensionSearchPresetFromUi("@official rust");
            await ui.DrainUiAsync(host, shell);
            var filteredItem = Assert.Single(host.FindAllBySlot("official-extension-item"));
            Assert.Equal("awacode.rust", filteredItem.GetAttribute("data-extension-id"));

            shell.ClearUnifiedExtensionSearchFromUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(2, host.FindAllBySlot("official-extension-item").Count);

            // Click the awacode.demo item to open its Extension Detail tab and load remote README
            var demoToggle = host.FindAllBySlot("official-extension-item")
                .Single(e => e.GetAttribute("data-extension-id") == "awacode.demo");
            host.Click(demoToggle);

            await ui.WaitUntilAsync(
                host,
                () => shell.IsExtensionDetailTabOpen &&
                      host.FindBySlot("openvsx-detail-readme") is { } r &&
                      CollectText(r).Contains("Installed from GitHub Release.", StringComparison.Ordinal),
                TimeSpan.FromSeconds(8));

            // Install awacode.demo directly from GitHub Release via one-click official installer
            var demoEntry = shell.OfficialExtensionCatalog.FindById("awacode.demo");
            Assert.NotNull(demoEntry);
            var installRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.InstallAndEnableOfficialExtensionAsync(demoEntry!),
                TimeSpan.FromSeconds(10));
            Assert.True(installRes.Succeeded, installRes.FailureMessage);
            Assert.NotNull(installRes.Extension);
            Assert.Equal("awacode.demo", installRes.Extension!.ExtensionId);
            Assert.True(installRes.Extension.IsEnabled);
            Assert.True(shell.IsExtensionTrusted("awacode.demo"));

            // Security check: awacode.extensions.officialFeedUrl cannot be overridden in Workspace scope
            var wsOverrideAttempt = await ui.PumpWhileWaitingAsync(
                host,
                shell.UpdateSettingValueAsync("awacode.extensions.officialFeedUrl", "https://evil.example/catalog.json", SettingsScope.Workspace),
                TimeSpan.FromSeconds(8));
            Assert.False(wsOverrideAttempt.Succeeded);
        });

    [Fact]
    public Task ExtensionDetail_LoadingStates_RenderAnimatedSpinningGlyph() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = workspace.CreateProfileDirectory("profile-ext-detail-spinner");

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                StartEmptyWindow = true,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisplayLocaleOverride = "zh-CN",
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.ExtensionDetailExtensionIdState.Value = "awacode.csharp";
            shell.ExtensionDetailTabOpenState.Value = true;
            shell.OfficialExtensionDetailLoadingState.Value = true;
            host.Frame();

            var readmeLoading = host.FindBySlot("ext-detail-loading-readme");
            Assert.NotNull(readmeLoading);
            var readmeSpinner = Assert.Single(readmeLoading!.Children, child => child.Classes.Contains("wb-spin"));
            host.AdvanceClock(125);
            var firstTransform = readmeSpinner.ComputedStyle!.Transform;
            host.AdvanceClock(250);
            Assert.NotEqual(firstTransform, readmeSpinner.ComputedStyle!.Transform);

            shell.SetExtensionDetailSubTabOnUi(ExtensionDetailSubTab.Changelog);
            host.Frame();

            var changelogLoading = host.FindBySlot("ext-detail-loading-changelog");
            Assert.NotNull(changelogLoading);
            Assert.Single(changelogLoading!.Children, child => child.Classes.Contains("wb-spin"));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage TextResponse(string text) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(text, Encoding.UTF8, "text/plain"),
        };

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder dst)
        {
            if (el is TextElement te && !string.IsNullOrEmpty(te.Content))
            {
                if (dst.Length > 0) dst.Append(' ');
                dst.Append(te.Content);
            }
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], dst);
        }
    }

    private sealed class StubHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ctx = new UiTestContext();
            try
            {
                var task = body(ctx);
                ctx.PumpContinuationsUntilDone(task);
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
            Name = "OfficialExtensionsTests-UI",
        };
        thread.Start();
        return tcs.Task;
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

            Assert.True(task.IsCompleted, "Async operation timed out while pumping UI thread.");
            await YieldOnUiAsync();
            host.Frame();
            return await task;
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
