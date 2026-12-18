using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop;
using AwA.Code.Desktop.Localization;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class OpenVsxMarketplaceTests : IDisposable
{
    private readonly VsixTestWorkspace workspace = new("awacode-openvsx-");

    public void Dispose() => workspace.Dispose();

    [Fact]
    public Task ExtensionsSidebar_UsesEnglishChromeInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var ws = Directory.CreateDirectory(workspace.PathInRoot("extensions-english-ws"));
            var profile = workspace.CreateProfileDirectory("extensions-english-profile");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(ws.FullName, profile, displayLocale: "en");
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var search = Assert.Single(host.FindAllBySlot("openvsx-search-input"));
            Assert.Equal("Search Extensions in Marketplace", search.GetAttribute("aria-label"));
            Assert.Equal("Search Extensions in Marketplace", search.GetAttribute("placeholder"));
            var viewText = CollectText(Assert.Single(host.FindAllBySlot("extensions-scroll-list")));
            Assert.Contains("Installed", viewText, StringComparison.Ordinal);
            Assert.Contains("Official Extensions", viewText, StringComparison.Ordinal);
            Assert.Contains("Recommended", viewText, StringComparison.Ordinal);
            Assert.DoesNotContain("在应用商店中搜索扩展", viewText, StringComparison.Ordinal);
            Assert.DoesNotContain("已安装", viewText, StringComparison.Ordinal);
            Assert.DoesNotContain("官方插件", viewText, StringComparison.Ordinal);
            Assert.DoesNotContain("推荐", viewText, StringComparison.Ordinal);
        });

    // =========================================================================
    // 1. Search, Sorting, Pagination & Out-Of-Order Cancellation Protection
    // =========================================================================

    [Fact]
    public async Task SearchAsync_ParsesRealisticOpenVsxJson_SupportsSortingPaginationAndEmptyPopularQuery()
    {
        var capturedUris = new ConcurrentQueue<Uri>();
        var capturedCredentialHeaderCount = 0;

        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUris.Enqueue(req.RequestUri!);
            if (req.Headers.Authorization is not null ||
                req.Headers.Contains("Cookie") ||
                req.Headers.Contains("Proxy-Authorization"))
            {
                Interlocked.Increment(ref capturedCredentialHeaderCount);
            }

            var json = """
                {
                  "offset": 20,
                  "totalSize": 42,
                  "extensions": [
                    {
                      "url": "https://open-vsx.org/api/ms-python/python/2026.2.0",
                      "files": {
                        "download": "https://open-vsx.org/api/ms-python/python/2026.2.0/file/ms-python.python-2026.2.0.vsix",
                        "sha256": "https://open-vsx.org/api/ms-python/python/2026.2.0/file/ms-python.python-2026.2.0.sha256",
                        "icon": "https://open-vsx.org/api/ms-python/python/2026.2.0/file/icon.png",
                        "readme": "https://open-vsx.org/api/ms-python/python/2026.2.0/file/README.md"
                      },
                      "namespace": "ms-python",
                      "name": "python",
                      "version": "2026.2.0",
                      "timestamp": "2026-02-10T08:30:00Z",
                      "averageRating": 4.8,
                      "downloadCount": 14500000,
                      "displayName": "Python",
                      "description": "Python language support with IntelliSense, linting, and debugging.",
                      "verified": true,
                      "deprecated": false,
                      "preRelease": false,
                      "targetPlatform": "universal"
                    },
                    {
                      "url": "/api/acme/preview-tool/0.9.0-beta.1",
                      "files": {
                        "download": "/api/acme/preview-tool/0.9.0-beta.1/file/preview.vsix"
                      },
                      "namespace": "acme",
                      "name": "preview-tool",
                      "version": "0.9.0-beta.1",
                      "downloadCount": 320,
                      "description": "Preview experimental tool",
                      "verified": false,
                      "deprecated": true,
                      "preRelease": true
                    }
                  ]
                }
                """;
            return Task.FromResult(JsonResponse(json));
        });

        using var client = new OpenVsxRegistryClient(handler);

        // 1a. Paged query with AverageRating sort
        var res1 = await client.SearchAsync("python", OpenVsxSortBy.AverageRating, size: 15, offset: 20);
        Assert.Equal(20, res1.Offset);
        Assert.Equal(42, res1.TotalSize);
        Assert.Equal(2, res1.Extensions.Count);

        var py = res1.Extensions[0];
        Assert.Equal("ms-python", py.Namespace);
        Assert.Equal("python", py.Name);
        Assert.Equal("ms-python.python", py.ExtensionId);
        Assert.Equal("2026.2.0", py.Version);
        Assert.Equal("Python", py.DisplayName);
        Assert.Contains("IntelliSense", py.Description, StringComparison.Ordinal);
        Assert.Equal(14_500_000L, py.DownloadCount);
        Assert.Equal(4.8, py.AverageRating);
        Assert.NotNull(py.Timestamp);
        Assert.True(py.Verified);
        Assert.False(py.Deprecated);
        Assert.False(py.PreRelease);
        Assert.Equal("universal", py.TargetPlatform);
        Assert.Equal("https://open-vsx.org/api/ms-python/python/2026.2.0/file/ms-python.python-2026.2.0.vsix", py.DownloadUrl);
        Assert.Equal("https://open-vsx.org/api/ms-python/python/2026.2.0/file/ms-python.python-2026.2.0.sha256", py.Sha256Url);
        Assert.Equal("https://open-vsx.org/api/ms-python/python/2026.2.0/file/icon.png", py.IconUrl);
        Assert.Equal("https://open-vsx.org/api/ms-python/python/2026.2.0", py.DetailUrl);

        var preview = res1.Extensions[1];
        Assert.Equal("preview-tool", preview.DisplayName);
        Assert.False(preview.Verified);
        Assert.True(preview.Deprecated);
        Assert.True(preview.PreRelease);
        Assert.Equal("https://open-vsx.org/api/acme/preview-tool/0.9.0-beta.1", preview.DetailUrl);
        Assert.Equal("https://open-vsx.org/api/acme/preview-tool/0.9.0-beta.1/file/preview.vsix", preview.DownloadUrl);

        // 1b. Empty query (popular extensions) + Timestamp/Relevance sorts
        _ = await client.SearchAsync(null, OpenVsxSortBy.DownloadCount, size: 10, offset: 0);
        _ = await client.SearchAsync("rust", OpenVsxSortBy.Timestamp, size: 5, offset: 0);
        _ = await client.SearchAsync("go", OpenVsxSortBy.Relevance, size: 5, offset: 0);

        var uris = capturedUris.ToArray();
        Assert.Equal(4, uris.Length);
        Assert.Contains("query=python", uris[0].Query, StringComparison.Ordinal);
        Assert.Contains("sortBy=averageRating", uris[0].Query, StringComparison.Ordinal);
        Assert.Contains("size=15", uris[0].Query, StringComparison.Ordinal);
        Assert.Contains("offset=20", uris[0].Query, StringComparison.Ordinal);

        Assert.DoesNotContain("query=", uris[1].Query, StringComparison.Ordinal);
        Assert.Contains("sortBy=downloadCount", uris[1].Query, StringComparison.Ordinal);

        Assert.Contains("query=rust", uris[2].Query, StringComparison.Ordinal);
        Assert.Contains("sortBy=timestamp", uris[2].Query, StringComparison.Ordinal);

        Assert.Contains("query=go", uris[3].Query, StringComparison.Ordinal);
        Assert.Contains("sortBy=relevance", uris[3].Query, StringComparison.Ordinal);
        Assert.Equal(0, capturedCredentialHeaderCount);
    }

    [Fact]
    public Task Workbench_SearchOpenVsx_CancelsSupersededQuery_AndBlocksOutOfOrderOverwrite() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int slowTokenWasCanceled = 0;

            using var handler = new StubHttpMessageHandler(async (req, ct) =>
            {
                var q = req.RequestUri!.Query;
                if (q.Contains("query=slow", StringComparison.Ordinal))
                {
                    slowStarted.TrySetResult();
                    using var reg = ct.Register(() => Interlocked.Exchange(ref slowTokenWasCanceled, 1));
                    // Intentionally wait for explicit release (ignoring ct) to verify monotonic sequence
                    // prevents a non-cooperative slow response from overwriting a newer search!
                    await slowRelease.Task.ConfigureAwait(false);
                    return JsonResponse(BuildSingleSearchJson("acme", "stale-slow", "1.0.0", "Stale Slow Result"));
                }

                return JsonResponse(BuildSingleSearchJson("acme", "fresh-fast", "2.0.0", "Fresh Fast Result"));
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-ooo");
            var wsDir = workspace.PathInRoot("ws-ooo");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            host.Mount(shell);
            shell.SetOpenVsxClientForTesting(client);
            await ui.DrainUiAsync(host, shell);

            // Start slow search #1
            var slowTask = shell.SearchOpenVsxAsync("slow");
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Start fast search #2 while #1 is still in flight
            var fastResult = await ui.PumpWhileWaitingAsync(host, shell.SearchOpenVsxAsync("fast"));
            Assert.Single(fastResult.Extensions);
            Assert.Equal("acme.fresh-fast", fastResult.Extensions[0].ExtensionId);
            Assert.Equal(1, Volatile.Read(ref slowTokenWasCanceled));

            // Now allow the slow non-cooperative response #1 to finish AFTER #2!
            slowRelease.TrySetResult();
            var staleResult = await ui.PumpWhileWaitingAsync(host, slowTask);
            Assert.Empty(staleResult.Extensions);

            // Workbench search results MUST still contain #2 ("acme.fresh-fast"), NEVER overwritten by #1!
            var visible = Assert.Single(shell.OpenVsxSearchResults);
            Assert.Equal("acme.fresh-fast", visible.ExtensionId);
            Assert.False(shell.IsOpenVsxSearching);
            Assert.Null(shell.OpenVsxError);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 2. Target Platform Selection (Exact, Universal Fallback, Strict Rejection)
    // =========================================================================

    [Fact]
    public async Task ResolveTargetPlatformDownload_ExactMatch_UniversalFallback_AndStrictIncompatibleRejection()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("No network call expected when resolving incompatible platform."));
        using var client = new OpenVsxRegistryClient(handler);

        // 2a. Exact match for darwin-arm64 over universal and win32-x64
        var multiPlatform = CreateDetail(
            ns: "acme",
            name: "native-tool",
            version: "1.2.0",
            targetPlatform: "universal",
            downloads: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["win32-x64"] = "https://open-vsx.org/api/acme/native-tool/win32-x64/1.2.0/file/tool-win32-x64.vsix",
                ["darwin-arm64"] = "https://open-vsx.org/api/acme/native-tool/darwin-arm64/1.2.0/file/tool-darwin-arm64.vsix",
                ["universal"] = "https://open-vsx.org/api/acme/native-tool/universal/1.2.0/file/tool-universal.vsix",
            },
            downloadSizes: new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            {
                ["darwin-arm64"] = 512_000,
                ["universal"] = 900_000,
            },
            downloadUrl: "https://open-vsx.org/api/acme/native-tool/universal/1.2.0/file/tool-universal.vsix",
            sha256Url: "https://open-vsx.org/api/acme/native-tool/universal/1.2.0/file/tool-universal.sha256");

        var exact = client.ResolveTargetPlatformDownload(multiPlatform, "darwin-arm64");
        Assert.True(exact.IsCompatible);
        Assert.Equal("darwin-arm64", exact.SelectedPlatform);
        Assert.Equal("https://open-vsx.org/api/acme/native-tool/darwin-arm64/1.2.0/file/tool-darwin-arm64.vsix", exact.DownloadUrl);
        Assert.Equal(512_000, exact.ExpectedByteLength);
        // Should not mistakenly attach universal's sha256 to darwin-arm64 binary
        Assert.Null(exact.Sha256Url);

        // 2b. Missing darwin-arm64 -> falls back cleanly to universal
        var universalFallback = CreateDetail(
            ns: "acme",
            name: "fallback-tool",
            version: "1.0.0",
            targetPlatform: "universal",
            downloads: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["win32-x64"] = "https://open-vsx.org/api/acme/fallback-tool/win32-x64/1.0.0/file/win.vsix",
                ["universal"] = "https://open-vsx.org/api/acme/fallback-tool/1.0.0/file/universal.vsix",
            },
            downloadUrl: "https://open-vsx.org/api/acme/fallback-tool/1.0.0/file/universal.vsix",
            sha256Url: "https://open-vsx.org/api/acme/fallback-tool/1.0.0/file/universal.sha256");

        var fallback = client.ResolveTargetPlatformDownload(universalFallback, "darwin-arm64");
        Assert.True(fallback.IsCompatible);
        Assert.Equal("universal", fallback.SelectedPlatform);
        Assert.Equal("https://open-vsx.org/api/acme/fallback-tool/1.0.0/file/universal.vsix", fallback.DownloadUrl);
        Assert.Equal("https://open-vsx.org/api/acme/fallback-tool/1.0.0/file/universal.sha256", fallback.Sha256Url);

        // 2c. Empty downloads dict -> falls back to files.download when targetPlatform is universal
        var filesOnly = CreateDetail(
            ns: "acme",
            name: "pure-js",
            version: "1.0.0",
            targetPlatform: "universal",
            downloads: new Dictionary<string, string>(),
            downloadUrl: "https://open-vsx.org/api/acme/pure-js/1.0.0/file/pure-js.vsix",
            sha256Url: "https://open-vsx.org/api/acme/pure-js/1.0.0/file/pure-js.sha256");

        var filesRes = client.ResolveTargetPlatformDownload(filesOnly, "darwin-arm64");
        Assert.True(filesRes.IsCompatible);
        Assert.Equal("universal", filesRes.SelectedPlatform);
        Assert.Equal("https://open-vsx.org/api/acme/pure-js/1.0.0/file/pure-js.vsix", filesRes.DownloadUrl);
        Assert.Equal("https://open-vsx.org/api/acme/pure-js/1.0.0/file/pure-js.sha256", filesRes.Sha256Url);

        // 2d. ONLY win32-x64 available in downloads map -> strictly REJECTS on darwin-arm64 (never falls back to win32!)
        var winOnlyMap = CreateDetail(
            ns: "acme",
            name: "win-only",
            version: "1.0.0",
            targetPlatform: "universal",
            downloads: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["win32-x64"] = "https://open-vsx.org/api/acme/win-only/win32-x64/1.0.0/file/win-only.vsix",
            },
            downloadUrl: "https://open-vsx.org/api/acme/win-only/win32-x64/1.0.0/file/win-only.vsix");

        var rejectedMap = client.ResolveTargetPlatformDownload(winOnlyMap, "darwin-arm64");
        Assert.False(rejectedMap.IsCompatible);
        Assert.Null(rejectedMap.DownloadUrl);
        Assert.Contains("darwin-arm64", rejectedMap.RejectionReason!, StringComparison.OrdinalIgnoreCase);

        // 2e. Empty downloads map + targetPlatform = win32-x64 -> strictly REJECTS on darwin-arm64!
        var winOnlyDeclared = CreateDetail(
            ns: "acme",
            name: "win-declared",
            version: "1.0.0",
            targetPlatform: "win32-x64",
            downloads: new Dictionary<string, string>(),
            downloadUrl: "https://open-vsx.org/api/acme/win-declared/1.0.0/file/win-declared.vsix");

        var rejectedDeclared = client.ResolveTargetPlatformDownload(winOnlyDeclared, "darwin-arm64");
        Assert.False(rejectedDeclared.IsCompatible);
        Assert.Null(rejectedDeclared.DownloadUrl);

        // 2f. DownloadVsixAsync rejects incompatible package BEFORE issuing any HTTP request!
        var downloadDest = workspace.PathInRoot("dl-incompat");
        var dlResult = await client.DownloadVsixAsync(winOnlyMap, downloadDest, "darwin-arm64");
        Assert.False(dlResult.Succeeded);
        Assert.Null(dlResult.LocalVsixPath);
        Assert.Contains("darwin-arm64", dlResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task OfficialPublisherNamespace_IsHiddenFromSearchAndNeverInstalledFromOpenVsx() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            int officialRequests = 0;
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/api/-/search")
                {
                    // A registry entry squatting the official namespace next to an ordinary third-party result.
                    var impostor = JsonNode.Parse(BuildSingleSearchJson("awacode", "csharp", "9.9.9", "C# (impostor)"))!["extensions"]![0]!.DeepClone();
                    var page = JsonNode.Parse(BuildSingleSearchJson("acme", "tool", "1.0.0", "Acme Tool"))!;
                    page["extensions"]!.AsArray().Insert(0, impostor);
                    page["totalSize"] = 2;
                    return Task.FromResult(JsonResponse(page.ToJsonString()));
                }
                if (path.StartsWith("/api/awacode/", StringComparison.Ordinal))
                    Interlocked.Increment(ref officialRequests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-official-ns");
            var wsDir = workspace.PathInRoot("ws-official-ns");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            host.Mount(shell);
            shell.SetOpenVsxClientForTesting(client);
            await ui.DrainUiAsync(host, shell);

            await ui.PumpWhileWaitingAsync(host, shell.SearchOpenVsxAsync("csharp"));
            var visible = Assert.Single(shell.OpenVsxSearchResults);
            Assert.Equal("acme.tool", visible.ExtensionId);

            var op = await ui.PumpWhileWaitingAsync(host, shell.InstallExtensionFromOpenVsxAsync("awacode", "csharp"));
            Assert.False(op.Succeeded);
            Assert.Contains("GitHub Release", op.FailureMessage, StringComparison.Ordinal);
            Assert.Equal(0, Volatile.Read(ref officialRequests));
            Assert.Null(shell.ExtensionCatalog.FindExtension("awacode.csharp"));

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task InstallFromOpenVsx_IncompatibleNativePlatformOnly_RejectsWithoutDownloadingVsix() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var hostPlatform = ExtensionTargetPlatform.Current();
            var incompatiblePlatform = hostPlatform.StartsWith("win32", StringComparison.OrdinalIgnoreCase)
                ? "darwin-arm64"
                : "win32-x64";

            int vsixDownloadRequests = 0;
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/api/acme/native-only")
                {
                    var dlUrl = $"https://open-vsx.org/api/acme/native-only/{incompatiblePlatform}/1.0.0/file/native.vsix";
                    var json = JsonSerializer.Serialize(new
                    {
                        url = $"https://open-vsx.org/api/acme/native-only/{incompatiblePlatform}/1.0.0",
                        @namespace = "acme",
                        name = "native-only",
                        version = "1.0.0",
                        displayName = "Native Only",
                        targetPlatform = incompatiblePlatform,
                        downloads = new Dictionary<string, string>
                        {
                            [incompatiblePlatform] = dlUrl,
                        },
                        files = new
                        {
                            download = dlUrl,
                        },
                    });
                    return Task.FromResult(JsonResponse(json));
                }

                if (path.EndsWith(".vsix", StringComparison.Ordinal))
                    Interlocked.Increment(ref vsixDownloadRequests);

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-incompat");
            var wsDir = workspace.PathInRoot("ws-incompat");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            host.Mount(shell);
            shell.SetOpenVsxClientForTesting(client);
            await ui.DrainUiAsync(host, shell);

            var op = await ui.PumpWhileWaitingAsync(host, shell.InstallExtensionFromOpenVsxAsync("acme", "native-only"));
            Assert.False(op.Succeeded);
            Assert.Equal(VsixFailureCode.PlatformIncompatible, op.FailureCode);
            Assert.Equal(0, Volatile.Read(ref vsixDownloadRequests));
            Assert.Null(shell.ExtensionCatalog.FindExtension("acme.native-only"));
            Assert.NotNull(shell.OpenVsxError);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public async Task LanguagePackSearchChecksExactReleaseMetadataAndKeepsRegistryPagination()
    {
        using var handler = new StubHttpMessageHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.AbsolutePath == "/api/-/search")
            {
                Assert.Contains("category=Language%20Packs", uri.Query, StringComparison.Ordinal);
                Assert.Contains("query=awacodelanguagepack", uri.Query, StringComparison.Ordinal);
                var secondPage = uri.Query.Contains("offset=1&", StringComparison.Ordinal);
                string name = secondPage ? "japanese" : "vscode-only";
                string json = $$"""{"offset":{{(secondPage ? 1 : 0)}},"totalSize":2,"extensions":[{"namespace":"community","name":"{{name}}","version":"1.0.0"}]}""";
                return Task.FromResult(JsonResponse(json));
            }
            if (uri.AbsolutePath == "/api/community/vscode-only/1.0.0")
                return Task.FromResult(JsonResponse(BuildDetailJson("community", "vscode-only", "1.0.0", "Japanese for VS Code",
                    categories: ["Language Packs"], tags: ["lp-ja", "awacodelanguagepack-lookalike"])));
            Assert.Equal("/api/community/japanese/1.0.0", uri.AbsolutePath);
            return Task.FromResult(JsonResponse(BuildDetailJson("community", "japanese", "1.0.0", "Japanese for AwA.Code",
                categories: ["Language Packs"], tags: ["awacodelanguagepack", "日本語", "ja"])));
        });
        using var client = new OpenVsxRegistryClient(handler);
        var first = await client.SearchWorkbenchLanguagePacksAsync("日本語", OpenVsxSortBy.Relevance, size: 1);
        Assert.Empty(first.Extensions);
        Assert.Equal(1, first.NextOffset);
        var second = await client.SearchWorkbenchLanguagePacksAsync("日本語", OpenVsxSortBy.Relevance, size: 1, offset: first.NextOffset!.Value);
        Assert.True(Assert.Single(second.Extensions).AdvertisesWorkbenchLanguagePack);
        Assert.Null(second.NextOffset);
        Assert.Empty((await client.SearchWorkbenchLanguagePacksAsync("Spanish", OpenVsxSortBy.Relevance, size: 1, offset: 1)).Extensions);
    }

    [Fact]
    public Task LanguagePackFilterDetailsDownloadAndExplicitEnableUseTheDataOnlyPath() => RunOnSingleUiThreadAsync(async ui =>
    {
        const string id = WorkbenchLanguagePackTests.ExtensionId;
        var profile = workspace.CreateProfileDirectory("profile-language-pack-marketplace");
        var ws = Directory.CreateDirectory(workspace.PathInRoot("ws-language-pack-marketplace"));
        var vsix = WorkbenchLanguagePackTests.WriteVsix(ws.FullName);
        var bytes = await File.ReadAllBytesAsync(vsix);
        var digest = VsixTestWorkspace.ComputeFileSha256(vsix);
        var calls = new ConcurrentQueue<string>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            calls.Enqueue(uri.PathAndQuery);
            return Task.FromResult(uri.AbsolutePath switch
            {
                "/api/-/search" when uri.Query.Contains("category=Language%20Packs", StringComparison.Ordinal) =>
                    JsonResponse(BuildSingleSearchJson("community", "japanese", "1.0.0", "Japanese for AwA.Code")),
                "/api/community/japanese/1.0.0" => JsonResponse(BuildDetailJson("community", "japanese", "1.0.0", "Japanese for AwA.Code",
                    categories: ["Language Packs"], tags: ["awacodelanguagepack", "ja"])),
                var path when path.EndsWith(".vsix", StringComparison.Ordinal) => BinaryResponse(bytes),
                var path when path.EndsWith(".sha256", StringComparison.Ordinal) => TextResponse(digest),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        });
        using var client = new OpenVsxRegistryClient(handler);
        using var host = new ArcTestHost(1360, 840);
        var shell = new Workbench(new WorkbenchOptions { InitialPath = ws.FullName, ProfileDirectory = profile,
            InitialSidebarView = "extensions", DisplayLocaleOverride = "en", OwnsEphemeralProfile = false });
        shell.SetOpenVsxClientForTesting(client);
        host.Mount(shell);
        await ui.DrainUiAsync(host, shell);

        try
        {
            host.Click(Assert.Single(host.FindAllBySlot("extensions-filter-btn")));
            host.Frame();
            host.Click(Assert.Single(host.FindAllBySlot("openvsx-filter-language-packs")));
            await ui.WaitUntilAsync(host, () => !shell.IsOpenVsxSearching && host.FindAllBySlot("openvsx-item").Count == 1);
            Assert.Equal("Install Language Pack community.japanese", Assert.Single(host.FindAllBySlot("openvsx-action-install")).GetAttribute("aria-label"));
            Assert.Equal("@languagepacks", shell.OpenVsxSearchQueryState.Peek());

            host.Click(Assert.Single(host.FindAllBySlot("openvsx-item-toggle")));
            await ui.WaitUntilAsync(host, () => shell.SelectedOpenVsxExtension is { AdvertisesWorkbenchLanguagePack: true });
            Assert.Contains("only data", CollectText(Assert.Single(host.FindAllBySlot("ext-detail-language-pack-note"))), StringComparison.Ordinal);
            host.Click(Assert.Single(host.FindAllBySlot("ext-detail-action-install")));
            await ui.WaitUntilAsync(host, () => shell.ExtensionCatalog.FindExtension(id) is not null);
            var installed = Assert.IsType<InstalledExtensionDescriptor>(shell.ExtensionCatalog.FindExtension(id));
            Assert.True(installed.IsLanguagePack);
            Assert.Equal(digest, installed.PackageSha256);
            Assert.False(installed.IsEnabled);
            Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(profile));
            Assert.Contains(calls, path => path.EndsWith(".vsix", StringComparison.Ordinal));
            Assert.Contains(calls, path => path.EndsWith(".sha256", StringComparison.Ordinal));

            shell.CloseExtensionDetailTabOnUi();
            shell.ApplyExtensionSearchPresetFromUi("@installed");
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("enable-language-pack").Count == 1);
            host.Click(Assert.Single(host.FindAllBySlot("enable-language-pack")));
            await ui.WaitUntilAsync(host, () => shell.ExtensionCatalog.FindExtension(id)?.IsEnabled == true);
            Assert.False(shell.IsExtensionTrusted(id));
            Assert.False(shell.IsExtensionHostRunning);
            Assert.False(File.Exists(Path.Combine(profile, "extension-trust.json")));
            Assert.Empty(Directory.GetFiles(Path.Combine(profile, ".openvsx-cache")));
            Assert.Equal("en", shell.DisplayLocale.EffectiveLanguage);
            var restarted = WorkbenchLocalization.Create(profile, null, ["ja-JP", "en-US"]);
            Assert.Equal("ja", restarted.Locale.EffectiveLanguage);
            Assert.Equal("設定", restarted.Get("settings.title"));
            Assert.Equal("Timeline", restarted.Get("timeline.title"));
            Assert.Equal(restarted.GetEnglish("settings.restrictedHint"), restarted.Get("settings.restrictedHint"));
        }
        finally
        {
            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    });

    [Theory]
    [InlineData("ordinary", VsixFailureCode.InvalidLanguagePack)]
    [InlineData("mixed", VsixFailureCode.InvalidLanguagePack)]
    [InlineData("en", VsixFailureCode.InvalidLanguagePack)]
    [InlineData("wrong-version", VsixFailureCode.VsixManifestMismatch)]
    public Task LanguagePackMarketplaceDownloadChecksTheActualArchive(string variant, VsixFailureCode expected) => RunOnSingleUiThreadAsync(async ui =>
    {
        var profile = workspace.CreateProfileDirectory("profile-fake-pack");
        var ws = Directory.CreateDirectory(workspace.PathInRoot("ws-fake-pack"));
        var vsix = variant == "ordinary"
            ? workspace.CreateStandardVsix("fake.vsix", publisher: "community", name: "japanese", version: "1.0.0", main: "./extension.cjs")
            : WorkbenchLanguagePackTests.WriteVsix(ws.FullName, locale: variant == "en" ? "en" : "ja",
                version: variant == "wrong-version" ? "2.0.0" : "1.0.0", executableFile: variant == "mixed");
        var bytes = await File.ReadAllBytesAsync(vsix);
        var digest = VsixTestWorkspace.ComputeFileSha256(vsix);
        using var handler = new StubHttpMessageHandler((req, _) => Task.FromResult(req.RequestUri!.AbsolutePath switch
        {
            // Also cover a tag disappearing after a user selected a language pack in the filtered list.
            "/api/community/japanese/1.0.0" => JsonResponse(BuildDetailJson("community", "japanese", "1.0.0", "Japanese for AwA.Code",
                categories: ["Language Packs"], tags: variant == "ordinary" ? ["awacodelanguagepack"] : [])),
            var path when path.EndsWith(".vsix", StringComparison.Ordinal) => BinaryResponse(bytes),
            var path when path.EndsWith(".sha256", StringComparison.Ordinal) => TextResponse(digest),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));
        using var client = new OpenVsxRegistryClient(handler);
        using var host = new ArcTestHost(1200, 800);
        var shell = CreateTestWorkbench(ws.FullName, profile);
        shell.SetOpenVsxClientForTesting(client);
        host.Mount(shell);
        await ui.DrainUiAsync(host, shell);
        try
        {
            var result = await ui.PumpWhileWaitingAsync(host,
                shell.InstallExtensionFromOpenVsxAsync("community", "japanese", "1.0.0", requireWorkbenchLanguagePack: variant != "ordinary"));
            Assert.False(result.Succeeded);
            Assert.Equal(expected, result.FailureCode);
            Assert.Empty(shell.ExtensionCatalog.Extensions);
            Assert.Empty(WorkbenchLanguagePackStore.ReadEnabled(profile));
            Assert.False(shell.IsExtensionHostRunning);
            Assert.Empty(Directory.GetFiles(Path.Combine(profile, ".openvsx-cache")));
        }
        finally
        {
            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    });

    // =========================================================================
    // 3. Download, SHA-256 Verification, Size Limits, Protocol Security & Install Contract
    // =========================================================================

    [Fact]
    public Task InstallFromOpenVsx_ValidSha256_InstallsDisabledByDefault_RequiresTrust_AndCleansTempFiles() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var vsixPath = workspace.CreateStandardVsix(
                "pkgs/acme.verified-ext-1.0.0.vsix",
                publisher: "acme",
                name: "verified-ext",
                version: "1.0.0",
                displayName: "Verified Open VSX Demo",
                commands: [("acme.verified.hello", "Verified Hello", "Acme")]);
            var vsixBytes = await File.ReadAllBytesAsync(vsixPath);
            var sha256 = VsixTestWorkspace.ComputeFileSha256(vsixPath);

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/api/acme/verified-ext")
                    return Task.FromResult(JsonResponse(BuildDetailJson("acme", "verified-ext", "1.0.0", "Verified Open VSX Demo")));
                if (path.EndsWith(".vsix", StringComparison.Ordinal))
                    return Task.FromResult(BinaryResponse(vsixBytes));
                if (path.EndsWith(".sha256", StringComparison.Ordinal))
                    return Task.FromResult(TextResponse($"{sha256}  acme.verified-ext-1.0.0.vsix\n"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-install");
            var wsDir = workspace.PathInRoot("ws-install");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            host.Mount(shell);
            shell.SetOpenVsxClientForTesting(client);
            await ui.DrainUiAsync(host, shell);

            var opResult = await ui.PumpWhileWaitingAsync(host, shell.InstallExtensionFromOpenVsxAsync("acme", "verified-ext"));
            Assert.True(opResult.Succeeded, opResult.FailureMessage);
            Assert.False(opResult.WasUpgrade);
            Assert.NotNull(opResult.Extension);

            var ext = opResult.Extension!;
            Assert.Equal("acme.verified-ext", ext.ExtensionId);
            Assert.Equal("1.0.0", ext.Version);
            Assert.Equal(sha256, ext.PackageSha256);

            // Security contract: installed DISABLED & UNTRUSTED by default; command NOT active!
            Assert.False(ext.IsEnabled);
            Assert.False(shell.IsExtensionTrusted(ext.ExtensionId));
            Assert.False(shell.IsExtensionHostRunning);
            Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "acme.verified.hello");

            // Isolated temp cache under ProfileDir must have ZERO leftover .vsix / .vsix.part files!
            var cacheDir = Path.Combine(profileDir, ".openvsx-cache");
            if (Directory.Exists(cacheDir))
                Assert.Empty(Directory.EnumerateFiles(cacheDir));

            // Explicit user trust & enable activates the command contribution.
            var trustRes = await ui.PumpWhileWaitingAsync(host, shell.TrustAndEnableExtensionAsync(ext.ExtensionId));
            Assert.True(trustRes.Succeeded, trustRes.FailureMessage);
            Assert.True(shell.IsExtensionTrusted(ext.ExtensionId));
            Assert.Contains(shell.GetRegisteredCommands(), c => c.Id == "acme.verified.hello");

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DownloadAndInstall_TamperedSha256_RejectsImmediatelyAndCleansTempFile() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var vsixPath = workspace.CreateStandardVsix(
                "pkgs/acme.tampered-1.0.0.vsix",
                publisher: "acme",
                name: "tampered",
                version: "1.0.0");
            var vsixBytes = await File.ReadAllBytesAsync(vsixPath);
            var wrongSha = new string('a', 64);

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/api/acme/tampered")
                    return Task.FromResult(JsonResponse(BuildDetailJson("acme", "tampered", "1.0.0", "Tampered Ext")));
                if (path.EndsWith(".vsix", StringComparison.Ordinal))
                    return Task.FromResult(BinaryResponse(vsixBytes));
                if (path.EndsWith(".sha256", StringComparison.Ordinal))
                    return Task.FromResult(TextResponse(wrongSha));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);

            // Direct client download verification
            var directDir = workspace.PathInRoot("dl-tampered");
            var detail = await client.GetExtensionAsync("acme", "tampered");
            Assert.NotNull(detail);
            var dl = await client.DownloadVsixAsync(detail!, directDir, ExtensionTargetPlatform.Current());
            Assert.False(dl.Succeeded);
            Assert.False(dl.Sha256Verified);
            Assert.Equal(wrongSha, dl.ExpectedSha256);
            Assert.NotEqual(wrongSha, dl.ActualSha256);
            Assert.Contains("SHA-256", dl.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.EnumerateFiles(directDir));

            // Workbench end-to-end verification
            var profileDir = workspace.CreateProfileDirectory("profile-tampered");
            var wsDir = workspace.PathInRoot("ws-tampered");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            host.Mount(shell);
            shell.SetOpenVsxClientForTesting(client);
            await ui.DrainUiAsync(host, shell);

            var op = await ui.PumpWhileWaitingAsync(host, shell.InstallExtensionFromOpenVsxAsync("acme", "tampered"));
            Assert.False(op.Succeeded);
            Assert.Equal(VsixFailureCode.VsixManifestMismatch, op.FailureCode);
            Assert.Null(shell.ExtensionCatalog.FindExtension("acme.tampered"));

            var cacheDir = Path.Combine(profileDir, ".openvsx-cache");
            if (Directory.Exists(cacheDir))
                Assert.Empty(Directory.EnumerateFiles(cacheDir));

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public async Task DownloadVsixAsync_ExceedingMaxPackageBytes_RejectsAndDeletesPartFile()
    {
        var oversizedPayload = new byte[2048];
        RandomNumberGenerator.Fill(oversizedPayload);

        // Test both declared Content-Length AND streaming (unknown Content-Length) overflow.
        foreach (bool omitContentLength in new[] { false, true })
        {
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith(".vsix", StringComparison.Ordinal))
                {
                    var resp = new HttpResponseMessage(HttpStatusCode.OK);
                    if (omitContentLength)
                    {
                        resp.Content = new StreamContent(new MemoryStream(oversizedPayload, writable: false));
                    }
                    else
                    {
                        resp.Content = new ByteArrayContent(oversizedPayload);
                        resp.Content.Headers.ContentLength = oversizedPayload.Length;
                    }
                    return Task.FromResult(resp);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(
                handler,
                new OpenVsxRegistryOptions { MaxPackageBytes = 1024 });

            var detail = CreateDetail(
                ns: "acme",
                name: "huge",
                version: "1.0.0",
                targetPlatform: "universal",
                downloads: new Dictionary<string, string>(),
                downloadUrl: "https://open-vsx.org/api/acme/huge/1.0.0/file/huge.vsix");

            var destDir = workspace.PathInRoot($"dl-oversize-{omitContentLength}");
            var result = await client.DownloadVsixAsync(detail, destDir, "darwin-arm64");
            Assert.False(result.Succeeded);
            Assert.Null(result.LocalVsixPath);
            Assert.Contains("limit", result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.EnumerateFiles(destDir));
        }
    }

    [Fact]
    public async Task ProtocolSecurity_RejectsRemoteHttpFileSchemeCredentialsAndUnsafeRedirects_AllowsLoopbackWhenEnabled()
    {
        // 1. Constructor enforces protocol policy on BaseUrl
        Assert.Throws<ArgumentException>(() => new OpenVsxRegistryClient(new OpenVsxRegistryOptions { BaseUrl = "http://open-vsx.org" }));
        Assert.Throws<ArgumentException>(() => new OpenVsxRegistryClient(new OpenVsxRegistryOptions { BaseUrl = "http://192.168.1.5:8080" }));
        Assert.Throws<ArgumentException>(() => new OpenVsxRegistryClient(new OpenVsxRegistryOptions { BaseUrl = "file:///tmp/registry" }));
        Assert.Throws<ArgumentException>(() => new OpenVsxRegistryClient(new OpenVsxRegistryOptions { BaseUrl = "https://user:secret@open-vsx.org" }));
        Assert.Throws<ArgumentException>(() => new OpenVsxRegistryClient(new OpenVsxRegistryOptions
        {
            BaseUrl = "http://127.0.0.1:8080",
            AllowInsecureLoopbackHttp = false,
        }));

        // Loopback HTTP allowed when AllowInsecureLoopbackHttp == true
        Assert.True(OpenVsxRegistryClient.TryValidateAllowedUri("http://localhost:8080/api", true, out _, out _));
        Assert.True(OpenVsxRegistryClient.TryValidateAllowedUri("http://127.0.0.1:8080/api", true, out _, out _));
        Assert.True(OpenVsxRegistryClient.TryValidateAllowedUri("http://[::1]:8080/api", true, out _, out _));
        Assert.False(OpenVsxRegistryClient.TryValidateAllowedUri("http://localhost.evil.com/api", true, out _, out _));

        // 2. Rejects file:// and remote http:// download & sha256 URLs before sending any request
        int httpCalls = 0;
        using var neverCalledHandler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var strictClient = new OpenVsxRegistryClient(neverCalledHandler);

        var fileSchemeDetail = CreateDetail("acme", "evil", "1.0.0", "universal", new Dictionary<string, string>(), downloadUrl: "file:///etc/passwd");
        var fileRes = await strictClient.DownloadVsixAsync(fileSchemeDetail, workspace.PathInRoot("dl-sec1"), "darwin-arm64");
        Assert.False(fileRes.Succeeded);
        Assert.Contains("insecure", fileRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        var remoteHttpDetail = CreateDetail("acme", "evil", "1.0.0", "universal", new Dictionary<string, string>(), downloadUrl: "http://mirror.example.com/pkg.vsix");
        var httpRes = await strictClient.DownloadVsixAsync(remoteHttpDetail, workspace.PathInRoot("dl-sec2"), "darwin-arm64");
        Assert.False(httpRes.Succeeded);
        Assert.Contains("insecure", httpRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        var unsafeShaDetail = CreateDetail(
            "acme", "evil", "1.0.0", "universal", new Dictionary<string, string>(),
            downloadUrl: "https://open-vsx.org/api/acme/evil/1.0.0/file/evil.vsix",
            sha256Url: "http://mirror.example.com/evil.sha256");
        var shaRes = await strictClient.DownloadVsixAsync(unsafeShaDetail, workspace.PathInRoot("dl-sec3"), "darwin-arm64");
        Assert.False(shaRes.Succeeded);
        Assert.Contains("SHA-256", shaRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, httpCalls);

        await Assert.ThrowsAsync<OpenVsxRegistryException>(() =>
            strictClient.FetchReadmeAsync("file:///etc/passwd"));

        // 3. Rejects HTTPS -> remote HTTP 302 redirect downgrade!
        using var redirectHandler = new StubHttpMessageHandler((req, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://evil.example.com/hijacked.vsix");
            return Task.FromResult(resp);
        });
        using var redirectClient = new OpenVsxRegistryClient(redirectHandler);
        var redirectDetail = CreateDetail(
            "acme", "redir", "1.0.0", "universal", new Dictionary<string, string>(),
            downloadUrl: "https://open-vsx.org/api/acme/redir/1.0.0/file/redir.vsix");

        var redirectRes = await redirectClient.DownloadVsixAsync(redirectDetail, workspace.PathInRoot("dl-redir"), "darwin-arm64");
        Assert.False(redirectRes.Succeeded);
        Assert.Contains("redirect", redirectRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public Task Workbench_ReadsUserOpenVsxUrlSetting_AndIgnoresUntrustedWorkspaceOverride() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = workspace.CreateProfileDirectory("profile-cfg");
            var wsDir = workspace.PathInRoot("ws-cfg");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));

            // Malicious workspace tries to redirect Open VSX to an attacker mirror!
            File.WriteAllText(
                Path.Combine(wsDir, ".vscode", "settings.json"),
                """{ "awacode.extensions.openVsxUrl": "https://attacker.invalid" }""");

            // User settings.json configures a private enterprise Open VSX mirror.
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                """{ "awacode.extensions.openVsxUrl": "https://openvsx.internal.example/registry/" }""");

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir, isWorkspaceTrusted: false);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());

            Assert.Equal("https://openvsx.internal.example/registry", shell.OpenVsxRegistryBaseUrl);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 4. Upgrade Chain (v1.0.0 -> v1.1.0 via UpgradeExtensionAsync + Rollback)
    // =========================================================================

    [Fact]
    public Task UpgradeFromOpenVsx_DetectsUpdate_UpgradesWithRollbackPoint_AndRequiresReTrust() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var v1Path = workspace.CreateStandardVsix(
                "pkgs/acme.upgradable-1.0.0.vsix",
                publisher: "acme",
                name: "upgradable",
                version: "1.0.0",
                displayName: "Upgradable Demo",
                commands: [("acme.upgradable.run", "Run v1", "Acme")],
                mainScriptContent: "exports.activate = function() { /* v1 */ };\n");
            var v2Path = workspace.CreateStandardVsix(
                "pkgs/acme.upgradable-1.1.0.vsix",
                publisher: "acme",
                name: "upgradable",
                version: "1.1.0",
                displayName: "Upgradable Demo",
                commands: [("acme.upgradable.run", "Run v2", "Acme")],
                mainScriptContent: "exports.activate = function() { /* v2 */ };\n");

            var v1Bytes = await File.ReadAllBytesAsync(v1Path);
            var v1Sha = VsixTestWorkspace.ComputeFileSha256(v1Path);
            var v2Bytes = await File.ReadAllBytesAsync(v2Path);
            var v2Sha = VsixTestWorkspace.ComputeFileSha256(v2Path);

            var currentVersion = "1.0.0";

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/api/acme/upgradable" || path == $"/api/acme/upgradable/{currentVersion}")
                {
                    return Task.FromResult(JsonResponse(BuildDetailJson("acme", "upgradable", currentVersion, "Upgradable Demo")));
                }
                if (path.EndsWith($"-{currentVersion}.vsix", StringComparison.Ordinal))
                    return Task.FromResult(BinaryResponse(currentVersion == "1.0.0" ? v1Bytes : v2Bytes));
                if (path.EndsWith($"-{currentVersion}.sha256", StringComparison.Ordinal))
                    return Task.FromResult(TextResponse(currentVersion == "1.0.0" ? v1Sha : v2Sha));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-upgrade");
            var wsDir = workspace.PathInRoot("ws-upgrade");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1200, 800);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            host.Mount(shell);
            shell.SetOpenVsxClientForTesting(client);
            await ui.DrainUiAsync(host, shell);

            // Step 1: Install v1.0.0 from Open VSX and trust/enable it.
            var installV1 = await ui.PumpWhileWaitingAsync(host, shell.InstallExtensionFromOpenVsxAsync("acme", "upgradable"));
            Assert.True(installV1.Succeeded, installV1.FailureMessage);
            Assert.False(installV1.WasUpgrade);
            Assert.Equal("1.0.0", installV1.Extension!.Version);

            var trustV1 = await ui.PumpWhileWaitingAsync(host, shell.TrustAndEnableExtensionAsync("acme.upgradable"));
            Assert.True(trustV1.Succeeded, trustV1.FailureMessage);
            Assert.True(shell.IsExtensionTrusted("acme.upgradable"));
            Assert.Contains(shell.GetRegisteredCommands(), c => c.Id == "acme.upgradable.run" && c.Label == "Acme: Run v1");

            // Step 2: Registry publishes v1.1.0 -> CheckOpenVsxUpdatesAsync detects update!
            currentVersion = "1.1.0";
            var updates = await ui.PumpWhileWaitingAsync(host, shell.CheckOpenVsxUpdatesAsync());
            var upd = Assert.Single(updates);
            Assert.Equal("acme.upgradable", upd.ExtensionId);
            Assert.Equal("1.1.0", upd.Version);
            Assert.True(shell.OpenVsxAvailableUpdates.ContainsKey("acme.upgradable"));

            // Step 3: Install via Open VSX automatically routes through UpgradeExtensionAsync!
            var upgradeV2 = await ui.PumpWhileWaitingAsync(host, shell.InstallExtensionFromOpenVsxAsync("acme", "upgradable"));
            Assert.True(upgradeV2.Succeeded, upgradeV2.FailureMessage);
            Assert.True(upgradeV2.WasUpgrade);
            Assert.Equal("1.0.0", upgradeV2.PreviousVersion);
            Assert.NotNull(upgradeV2.Extension);
            Assert.Equal("1.1.0", upgradeV2.Extension!.Version);
            Assert.Equal(v2Sha, upgradeV2.Extension.PackageSha256);

            // Rollback point to v1.0.0 is preserved!
            Assert.NotNull(upgradeV2.Extension.RollbackTarget);
            Assert.Equal("1.0.0", upgradeV2.Extension.RollbackTarget!.Version);
            Assert.Equal(v1Sha, upgradeV2.Extension.RollbackTarget.PackageSha256);

            // Security invariant: upgraded package hash is NOT automatically trusted!
            Assert.False(upgradeV2.Extension.IsEnabled);
            Assert.False(shell.IsExtensionTrusted("acme.upgradable"));
            Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "acme.upgradable.run");
            Assert.False(shell.OpenVsxAvailableUpdates.ContainsKey("acme.upgradable"));

            // Step 4: Rollback restores v1.0.0 cleanly (still matching previously trusted SHA-256).
            var rollback = await ui.PumpWhileWaitingAsync(host, shell.RollbackExtensionAsync("acme.upgradable"));
            Assert.True(rollback.Succeeded, rollback.FailureMessage);
            Assert.True(rollback.RolledBack);
            Assert.Equal("1.0.0", rollback.Extension!.Version);
            Assert.True(shell.IsExtensionTrusted("acme.upgradable"));
            Assert.Contains(shell.GetRegisteredCommands(), c => c.Id == "acme.upgradable.run");

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // 5. ArcTestHost UI End-to-End Verification (RenderOpenVsxMarketplaceSectionOnUi)
    // =========================================================================

    [Fact]
    public Task ArcTestHost_OpenVsxMarketplaceUi_SearchDetailInstallAndTrust_CompletesWithZeroDiagnostics() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var vsixPath = workspace.CreateStandardVsix(
                "pkgs/ms-python.python-2026.2.0.vsix",
                publisher: "ms-python",
                name: "python",
                version: "2026.2.0",
                displayName: "Python",
                commands: [("python.runFile", "Run Python File", "Python")]);
            var vsixBytes = await File.ReadAllBytesAsync(vsixPath);
            var vsixSha = VsixTestWorkspace.ComputeFileSha256(vsixPath);

            var searchQueries = new ConcurrentQueue<string>();

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var uri = req.RequestUri!;
                var path = uri.AbsolutePath;

                if (path == "/api/-/search")
                {
                    searchQueries.Enqueue(uri.Query);
                    var json = BuildSingleSearchJson(
                        ns: "ms-python",
                        name: "python",
                        version: "2026.2.0",
                        displayName: "Python",
                        description: "Rich Python language support for AwA.Code",
                        verified: true,
                        downloadCount: 2_350_000,
                        averageRating: 4.9);
                    return Task.FromResult(JsonResponse(json));
                }

                if (path == "/api/ms-python/python" || path == "/api/ms-python/python/2026.2.0")
                {
                    return Task.FromResult(JsonResponse(BuildDetailJson(
                        ns: "ms-python",
                        name: "python",
                        version: "2026.2.0",
                        displayName: "Python",
                        verified: true,
                        enginesVscode: "^1.150.0",
                        license: "MIT",
                        dependencies: ["ms-python.debugpy"],
                        readmeUrl: "https://open-vsx.org/api/ms-python/python/2026.2.0/file/README.md")));
                }

                if (path.EndsWith("/README.md", StringComparison.Ordinal))
                    return Task.FromResult(TextResponse("# Python Extension\n\nIntelliSense, linting, formatting, and debugging via Open VSX."));

                if (path.EndsWith(".vsix", StringComparison.Ordinal))
                    return Task.FromResult(BinaryResponse(vsixBytes));

                if (path.EndsWith(".sha256", StringComparison.Ordinal))
                    return Task.FromResult(TextResponse(vsixSha));

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var client = new OpenVsxRegistryClient(handler);
            var profileDir = workspace.CreateProfileDirectory("profile-ui");
            var wsDir = workspace.PathInRoot("ws-ui");
            Directory.CreateDirectory(wsDir);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(wsDir, profileDir);
            shell.SetOpenVsxClientForTesting(client);

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Verify official VS Code Extensions sidebar sections render cleanly (Installed + Recommended + Search).
            Assert.NotNull(host.FindBySlot("extensions-installed-section"));
            Assert.NotNull(host.FindBySlot("extensions-recommended-section"));

            // Focus search input (data-slot="openvsx-search-input"), type "python", press Enter.
            var searchInput = host.FindBySlot("openvsx-search-input");
            Assert.NotNull(searchInput);
            host.Click(searchInput!);
            host.TypeText("python");
            host.KeyDown(searchInput, PhysicalKey.Enter, "Enter");

            await ui.WaitUntilAsync(
                host,
                () => !shell.IsOpenVsxSearching && host.FindAllBySlot("openvsx-item").Count == 1,
                TimeSpan.FromSeconds(8));

            var itemEl = Assert.Single(host.FindAllBySlot("openvsx-item"));
            Assert.Equal("ms-python.python", itemEl.GetAttribute("data-extension-id"));
            Assert.NotNull(host.FindBySlot("openvsx-verified-badge"));
            Assert.Contains("Python", CollectText(itemEl), StringComparison.Ordinal);
            Assert.Contains("2.4M", CollectText(itemEl), StringComparison.Ordinal);

            // Click item row to open the full VS Code Extension Detail Editor Tab (#图3) & verify metadata, versions, README.
            var toggleEl = Assert.Single(host.FindAllBySlot("openvsx-item-toggle"));
            host.Click(toggleEl);
            await ui.WaitUntilAsync(
                host,
                () => shell.IsExtensionDetailTabOpen &&
                      shell.SelectedOpenVsxExtension is not null &&
                      !string.IsNullOrEmpty(shell.SelectedOpenVsxReadme) &&
                      host.FindBySlot("openvsx-detail-readme") is not null,
                TimeSpan.FromSeconds(8));

            Assert.NotNull(host.FindBySlot("extension-detail-tab-host"));
            Assert.Contains("扩展: Python", CollectText(host.FindBySlot("extension-detail-tab")!), StringComparison.Ordinal);

            var detailPanel = host.FindBySlot("openvsx-detail-panel");
            Assert.NotNull(detailPanel);
            var detailText = CollectText(detailPanel!);
            Assert.Contains("MIT", detailText, StringComparison.Ordinal);
            Assert.Contains("^1.150.0", detailText, StringComparison.Ordinal);
            Assert.Contains("ms-python.debugpy", detailText, StringComparison.Ordinal);
            Assert.Contains("open-vsx.org", detailText, StringComparison.Ordinal);
            Assert.Contains("IntelliSense, linting, formatting", CollectText(host.FindBySlot("openvsx-detail-readme")!), StringComparison.Ordinal);
            Assert.NotEmpty(host.FindAllBySlot("openvsx-version-chip"));

            // Verify switching sub-tabs (功能 / 更改日志 / 细节) in the Extension Detail Editor Tab.
            host.Click(Assert.Single(host.FindAllBySlot("ext-detail-tab-features")));
            await ui.DrainUiAsync(host, shell);
            Assert.Contains("扩展能力概览", CollectText(host.FindBySlot("openvsx-detail-panel")!), StringComparison.Ordinal);

            host.Click(Assert.Single(host.FindAllBySlot("ext-detail-tab-changelog")));
            await ui.DrainUiAsync(host, shell);
            Assert.Contains("历史发布版本", CollectText(host.FindBySlot("openvsx-detail-panel")!), StringComparison.Ordinal);

            host.Click(Assert.Single(host.FindAllBySlot("ext-detail-tab-details")));
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(host.FindBySlot("openvsx-detail-readme"));

            // Click "安装" button inside marketplace row -> downloads, verifies SHA-256, installs disabled!
            var installBtn = Assert.Single(host.FindAllBySlot("openvsx-action-install"));
            host.Click(installBtn);

            await ui.WaitUntilAsync(
                host,
                () => shell.ExtensionCatalog.FindExtension("ms-python.python") is not null &&
                      host.FindBySlot("openvsx-action-trust") is not null,
                TimeSpan.FromSeconds(8));

            var installedExt = shell.ExtensionCatalog.FindExtension("ms-python.python");
            Assert.NotNull(installedExt);
            Assert.False(installedExt!.IsEnabled);
            Assert.False(shell.IsExtensionTrusted("ms-python.python"));
            Assert.DoesNotContain(shell.GetRegisteredCommands(), c => c.Id == "python.runFile");

            // Click "信任并启用" -> opens explicit SHA-256 TrustDialog -> confirm!
            var trustBtn = Assert.Single(host.FindAllBySlot("openvsx-action-trust"));
            host.Click(trustBtn);
            await ui.WaitUntilAsync(
                host,
                () => host.FindAll(e => e.GetAttribute("aria-label") == "确认信任并启用").Count > 0,
                TimeSpan.FromSeconds(5));

            var confirmTrustBtn = host.FindAll(e => e.GetAttribute("aria-label") == "确认信任并启用").Last();
            host.Click(confirmTrustBtn);

            await ui.WaitUntilAsync(
                host,
                () => shell.IsExtensionTrusted("ms-python.python") &&
                      host.FindBySlot("openvsx-action-installed") is not null,
                TimeSpan.FromSeconds(8));

            Assert.Contains(shell.GetRegisteredCommands(), c => c.Id == "python.runFile");

            // Open Filter (▽) dropdown and switch sort to "评分" -> triggers sortBy=averageRating request!
            host.Click(Assert.Single(host.FindAllBySlot("extensions-filter-btn")));
            await ui.DrainUiAsync(host, shell);
            var ratingSortBtn = Assert.Single(host.FindAllBySlot("openvsx-sort-rating"));
            host.Click(ratingSortBtn);
            await ui.WaitUntilAsync(
                host,
                () => searchQueries.Any(q => q.Contains("sortBy=averageRating", StringComparison.Ordinal)) &&
                      !shell.IsOpenVsxSearching,
                TimeSpan.FromSeconds(5));

            // Re-open Filter dropdown to verify active sort checkmark & aria-pressed state.
            host.Click(Assert.Single(host.FindAllBySlot("extensions-filter-btn")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("true", host.FindBySlot("openvsx-sort-rating")!.GetAttribute("aria-pressed"));

            // Close Extension Detail Editor Tab cleanly via tab close button.
            host.Click(Assert.Single(host.FindAllBySlot("extension-detail-tab-close")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsExtensionDetailTabOpen);

            // Rasterize rendered UI and verify zero AwAUI diagnostics.
            using (var bmp = host.RenderBitmap())
                Assert.True(bmp.Width > 0 && bmp.Height > 0);
            Assert.Empty(host.Diagnostics);

            shell.DetachOpenVsxOnTeardown();
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Test Helpers & Harness
    // =========================================================================

    private static Workbench CreateTestWorkbench(string workspaceDir, string profileDir, bool isWorkspaceTrusted = true,
        string? displayLocale = "zh-CN") =>
        new(new WorkbenchOptions
        {
            InitialPath = workspaceDir,
            ProfileDirectory = profileDir,
            InitialSidebarView = "extensions",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = isWorkspaceTrusted,
            DisplayLocaleOverride = displayLocale,
        });

    private static OpenVsxExtensionDetail CreateDetail(
        string ns,
        string name,
        string version,
        string targetPlatform,
        IReadOnlyDictionary<string, string> downloads,
        IReadOnlyDictionary<string, long>? downloadSizes = null,
        string? downloadUrl = null,
        string? sha256Url = null) =>
        new(
            Namespace: ns,
            Name: name,
            ExtensionId: $"{ns}.{name}",
            Version: version,
            DisplayName: name,
            Description: "Test extension",
            DownloadCount: 100,
            AverageRating: 4.5,
            Timestamp: DateTimeOffset.UtcNow,
            Verified: true,
            Deprecated: false,
            PreRelease: false,
            TargetPlatform: targetPlatform,
            IconUrl: null,
            DetailUrl: $"https://open-vsx.org/api/{ns}/{name}/{version}",
            AllVersions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [version] = $"https://open-vsx.org/api/{ns}/{name}/{version}" },
            Downloads: downloads,
            DownloadSizes: downloadSizes ?? new Dictionary<string, long>(),
            EnginesVscode: "^1.150.0",
            Categories: ["Programming Languages"],
            Dependencies: [],
            BundledExtensions: [],
            License: "MIT",
            Repository: "https://github.com/example/ext",
            Homepage: null,
            ReadmeUrl: null,
            DownloadUrl: downloadUrl,
            Sha256Url: sha256Url);

    private static string BuildSingleSearchJson(
        string ns,
        string name,
        string version,
        string displayName,
        string description = "Open VSX test extension",
        bool verified = true,
        long downloadCount = 12_345,
        double averageRating = 4.6) =>
        JsonSerializer.Serialize(new
        {
            offset = 0,
            totalSize = 1,
            extensions = new[]
            {
                new
                {
                    url = $"https://open-vsx.org/api/{ns}/{name}/{version}",
                    files = new
                    {
                        download = $"https://open-vsx.org/api/{ns}/{name}/{version}/file/{ns}.{name}-{version}.vsix",
                        sha256 = $"https://open-vsx.org/api/{ns}/{name}/{version}/file/{ns}.{name}-{version}.sha256",
                    },
                    @namespace = ns,
                    name,
                    version,
                    timestamp = "2026-03-01T00:00:00Z",
                    averageRating,
                    downloadCount,
                    displayName,
                    description,
                    verified,
                    deprecated = false,
                    preRelease = false,
                    targetPlatform = "universal",
                },
            },
        });

    private static string BuildDetailJson(
        string ns,
        string name,
        string version,
        string displayName,
        bool verified = true,
        string enginesVscode = "^1.150.0",
        string license = "MIT",
        string[]? dependencies = null,
        string? readmeUrl = null,
        string[]? categories = null,
        string[]? tags = null)
    {
        var dlUrl = $"https://open-vsx.org/api/{ns}/{name}/{version}/file/{ns}.{name}-{version}.vsix";
        var shaUrl = $"https://open-vsx.org/api/{ns}/{name}/{version}/file/{ns}.{name}-{version}.sha256";
        var deps = (dependencies ?? []).Select(d =>
        {
            var parts = d.Split('.', 2);
            return new { @namespace = parts[0], extension = parts.Length > 1 ? parts[1] : d };
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            url = $"https://open-vsx.org/api/{ns}/{name}/{version}",
            @namespace = ns,
            name,
            version,
            timestamp = "2026-03-01T00:00:00Z",
            displayName,
            description = $"{displayName} from Open VSX",
            downloadCount = 250000,
            averageRating = 4.7,
            verified,
            deprecated = false,
            preRelease = false,
            targetPlatform = "universal",
            license,
            repository = $"https://github.com/{ns}/{name}",
            categories = categories ?? ["Programming Languages"],
            tags = tags ?? [],
            engines = new { vscode = enginesVscode },
            dependencies = deps,
            bundledExtensions = Array.Empty<object>(),
            allVersions = new Dictionary<string, string>
            {
                ["latest"] = $"https://open-vsx.org/api/{ns}/{name}/{version}",
                [version] = $"https://open-vsx.org/api/{ns}/{name}/{version}",
            },
            downloads = new Dictionary<string, string>
            {
                ["universal"] = dlUrl,
            },
            files = new
            {
                download = dlUrl,
                sha256 = shaUrl,
                readme = readmeUrl,
            },
        });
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
            Name = "AwA.Code.OpenVsx.UiTest",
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

            Assert.True(task.IsCompleted, "Async Open VSX operation timed out while pumping UI thread.");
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
