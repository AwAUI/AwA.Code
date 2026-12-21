using System.Text.Json;
using AwA.Code.Core.Extensions;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.WebView;

namespace AwA.Code.Tests;

public sealed class WebviewResourceTests
{
    [Fact]
    public void WebviewThemesMatchWorkbenchAndSupplyOpaqueMenus()
    {
        foreach (var descriptor in BuiltInColorThemeCatalog.All)
        {
            var theme = WebviewTheme.Resolve(descriptor.Id);
            using var message = JsonDocument.Parse(theme.Packet);
            var root = message.RootElement;
            Assert.Equal("theme", root.GetProperty("action").GetString());
            Assert.Equal(descriptor.Id, root.GetProperty("id").GetString());
            Assert.Equal(descriptor.IsLight ? "vscode-light" : descriptor.IsHighContrast ? "vscode-high-contrast" : "vscode-dark",
                root.GetProperty("kind").GetString());

            var styles = root.GetProperty("styles");
            string Style(string key) => styles.GetProperty(key).GetString()!;
            Assert.Equal(descriptor.Bg, Style("editor-background"));
            Assert.Equal(descriptor.Chrome, Style("sideBar-background"));
            Assert.Equal(descriptor.Accent, Style("focusBorder"));
            Assert.Equal(theme.EditorBackground, Color.Parse(Style("editor-background")));
            Assert.Equal(theme.SidebarBackground, Color.Parse(Style("sideBar-background")));
            Assert.Equal(descriptor.IsHighContrast, styles.TryGetProperty("contrastBorder", out _));
            foreach (string key in new[] { "menu-background", "menu-foreground", "menu-border", "menu-selectionBackground",
                         "menu-selectionForeground", "quickInput-background", "editorWidget-background", "dropdown-background" })
                Assert.Matches("^#[a-fA-F0-9]{6}$", Style(key));
            Assert.NotEqual(Style("menu-background"), Style("menu-foreground"));
            Assert.NotEqual(Style("menu-selectionBackground"), Style("menu-selectionForeground"));
        }
    }

    [Fact]
    public void ManifestKeepsViewKindsAndConditionalContainers()
    {
        var bytes = """
            {"contributes":{"viewsContainers":{"secondarySidebar":[{"id":"chat","title":"Chat","when":"!usePrimary"}]},
              "views":{"chat":[{"id":"chat.list","name":"List"},{"id":"chat.page","name":"Page","type":"webview"}]}}}
            """u8.ToArray();
        Assert.True(VsixPackageInspector.TryParseContributionsFromPackageJsonBytes(bytes, "sample.chat", out var parsed, out var error), error);
        Assert.Equal("!usePrimary", Assert.Single(parsed!.ViewContainers).When);
        Assert.Equal(ExtensionViewKind.Tree, parsed.Views[0].Kind);
        Assert.Equal(ExtensionViewKind.Webview, parsed.Views[1].Kind);
    }

    [Fact]
    public void ActivityIconFallsBackForMissingAndOutOfPackageResources()
    {
        var root = Directory.CreateTempSubdirectory("awacode-activity-icon-");
        try
        {
            var package = root.CreateSubdirectory("extension").FullName;
            var outside = Path.Combine(root.FullName, "other.svg");
            File.WriteAllText(outside, """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><circle cx="8" cy="8" r="6"/></svg>""");
            var container = new ExtensionViewContainerContribution("activitybar", "test", "Testing");
            foreach (var icon in new[] { "missing.svg", "../other.svg", outside })
            {
                var node = ExtensionIconResolver.BuildActivityContainerIcon(container with { IconPath = icon }, package, isLight: false);
                Assert.Same(ExtensionIconResolver.BeakerIcon, Assert.IsType<AwAUI.UI.Svg>(node).Document);
            }
            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(Path.Combine(package, "link.svg"), outside);
                Assert.Null(ExtensionVisualAssets.GetPackageIcon(package, "link.svg"));
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task OnlyThePanelsOwnOriginAndGrantedFoldersServeAssets()
    {
        var root = Directory.CreateTempSubdirectory("awacode-webview-");
        try
        {
            var assets = root.CreateSubdirectory("allowed");
            var js = Path.Combine(assets.FullName, "a b.js");
            await File.WriteAllTextAsync(js, "ok");
            var outside = Path.Combine(root.FullName, "not-granted.txt");
            await File.WriteAllTextAsync(outside, "unrelated");
            var resources = new WebviewResources(Guid.NewGuid().ToString(), "<p>Hi</p>", [assets.FullName]);
            Uri Local(string path) => new(resources.Document, "/file/" + new Uri(path).AbsolutePath.TrimStart('/'));
            async Task<int> Status(Uri uri)
            {
                var response = await resources.HandleAsync(new WebResourceRequest(uri), default);
                using var content = response!.Content;
                return response.StatusCode;
            }
            Assert.Equal(200, await Status(resources.Document));
            Assert.Equal(200, await Status(Local(js)));
            Assert.Equal(403, await Status(Local(outside)));
            Assert.Equal(403, await Status(new UriBuilder(Local(js)) { Host = "wv-other" }.Uri));
            if (!OperatingSystem.IsWindows())
            {
                var alias = Path.Combine(assets.FullName, "outside.js");
                File.CreateSymbolicLink(alias, outside);
                Assert.Equal(403, await Status(Local(alias)));
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void VueFilesGetDedicatedSvgIcon()
    {
        var vueIcon = Assert.IsType<AwAUI.UI.Svg>(Workbench.FileIcon("Hello.vue"));
        Assert.Contains("wb-fi-vue", vueIcon.Class.ToString(), StringComparison.Ordinal);

        var genericIcon = Assert.IsType<AwAUI.UI.Svg>(Workbench.FileIcon("notes.txt"));
        Assert.DoesNotContain("wb-fi-vue", genericIcon.Class.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WebviewBootstrapIncludesWebKitScrollFixAndPointerDownDismissal()
    {
        var script = WebviewBootstrap.Create(null, WebviewTheme.Resolve("Default Dark Modern"), binary: false, sidebar: false);
        Assert.Contains("optimizeWebKitScrolling", script, StringComparison.Ordinal);
        Assert.Contains("background-attachment", script, StringComparison.Ordinal);
        Assert.Contains("pointerDown", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemeIconsMapPreviewAndAwauiToolbarCodicons()
    {
        var (previewIcon, _) = ExtensionIconResolver.ResolveThemeIcon("$(open-preview)");
        Assert.Same(AwA.Arc.ArcIcons.BookOpen, previewIcon);

        var (flameIcon, _) = ExtensionIconResolver.ResolveThemeIcon("$(flame)");
        Assert.Same(AwA.Arc.ArcIcons.Zap, flameIcon);

        var (trashIcon, _) = ExtensionIconResolver.ResolveThemeIcon("$(trash)");
        Assert.Same(AwA.Arc.ArcIcons.Trash2, trashIcon);

        var (cameraIcon, _) = ExtensionIconResolver.ResolveThemeIcon("$(device-camera)");
        Assert.Same(AwA.Arc.ArcIcons.Image, cameraIcon);

        var (outputIcon, _) = ExtensionIconResolver.ResolveThemeIcon("$(output)");
        Assert.Same(AwA.Arc.ArcIcons.Terminal, outputIcon);
    }
}
