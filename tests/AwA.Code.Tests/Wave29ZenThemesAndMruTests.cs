using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Terminal;
using AwA.Arc.Tests;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Wave29ZenThemesAndMruTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. Expanded Built-in Color Theme Catalog & Theme-Matched Terminal Palettes
    // -------------------------------------------------------------------------

    [Fact]
    public void BuiltInColorThemeCatalog_RegistersAllNineThemesWithUniqueClassesPalettesAndFallback()
    {
        var all = BuiltInColorThemeCatalog.All;
        Assert.Equal(9, all.Count);

        string[] expectedOrder =
        [
            "Default Dark Modern",
            "Default Dark+",
            "One Dark Pro",
            "GitHub Dark Default",
            "Tokyo Night",
            "Catppuccin Mocha",
            "Monokai Pro",
            "Default Light Modern",
            "Default High Contrast",
        ];
        Assert.Equal(expectedOrder, all.Select(static t => t.Id).ToArray());

        // Every CSS class in the 9-theme catalog must be unique; Default Dark Modern uses empty default class.
        HashSet<string> cssClasses = [with(StringComparer.Ordinal)];
        for (int i = 0; i < all.Count; i++)
            Assert.True(cssClasses.Add(all[i].CssClass), $"Duplicate CSS class '{all[i].CssClass}' for theme '{all[i].Id}'.");

        Assert.Equal("", BuiltInColorThemeCatalog.ResolveCssClass("Default Dark Modern"));
        Assert.Equal("wb-theme-dark-modern", BuiltInColorThemeCatalog.ResolveRootCssClass("Default Dark Modern"));
        Assert.Equal("wb-theme-dark-plus", BuiltInColorThemeCatalog.ResolveCssClass("Default Dark+"));
        Assert.Equal("wb-theme-one-dark-pro", BuiltInColorThemeCatalog.ResolveCssClass("One Dark Pro"));
        Assert.Equal("wb-theme-github-dark", BuiltInColorThemeCatalog.ResolveCssClass("GitHub Dark Default"));
        Assert.Equal("wb-theme-tokyo-night", BuiltInColorThemeCatalog.ResolveCssClass("Tokyo Night"));
        Assert.Equal("wb-theme-catppuccin-mocha", BuiltInColorThemeCatalog.ResolveCssClass("Catppuccin Mocha"));
        Assert.Equal("wb-theme-monokai-pro", BuiltInColorThemeCatalog.ResolveCssClass("Monokai Pro"));
        Assert.Equal("wb-theme-light-modern", BuiltInColorThemeCatalog.ResolveCssClass("Default Light Modern"));
        Assert.Equal("wb-theme-hc-dark", BuiltInColorThemeCatalog.ResolveCssClass("Default High Contrast"));

        // Categories, base kinds, accents, backgrounds, chrome, and HostClearRgb match specification.
        var oneDark = BuiltInColorThemeCatalog.ResolveDescriptor("one dark pro");
        Assert.Equal("One Dark Pro", oneDark.Id);
        Assert.Equal("深色", oneDark.Category);
        Assert.Equal("dark", oneDark.BaseKind);
        Assert.Equal("#61afef", oneDark.Accent);
        Assert.Equal("#282c34", oneDark.Bg);
        Assert.Equal("#21252b", oneDark.Chrome);
        Assert.Equal((0x21, 0x25, 0x2b), oneDark.HostClearRgb);

        var light = BuiltInColorThemeCatalog.ResolveDescriptor("Default Light Modern");
        Assert.Equal("浅色", light.Category);
        Assert.Equal("light", light.BaseKind);
        Assert.True(light.IsLight);
        Assert.False(light.IsHighContrast);
        Assert.Equal((0xf8, 0xf8, 0xf8), light.HostClearRgb);

        var hc = BuiltInColorThemeCatalog.ResolveDescriptor("Default High Contrast");
        Assert.Equal("高对比度", hc.Category);
        Assert.Equal("hc", hc.BaseKind);
        Assert.True(hc.IsHighContrast);
        Assert.Equal((0x00, 0x00, 0x00), hc.HostClearRgb);

        // Fallback behavior for null, blank, and unknown theme IDs.
        Assert.Equal(BuiltInColorThemeCatalog.Default, BuiltInColorThemeCatalog.ResolveDescriptor(null));
        Assert.Equal(BuiltInColorThemeCatalog.Default, BuiltInColorThemeCatalog.ResolveDescriptor("   "));
        Assert.Equal(BuiltInColorThemeCatalog.Default, BuiltInColorThemeCatalog.ResolveDescriptor("Unknown Theme XYZ"));
        Assert.False(BuiltInColorThemeCatalog.TryGetDescriptor("Unknown Theme XYZ", out _));
        Assert.Equal(
            BuiltInColorThemeCatalog.ResolveTerminalPalette("Default Dark Modern"),
            BuiltInColorThemeCatalog.ResolveTerminalPalette("Unknown Theme XYZ"));

        // Crisp theme-matched TerminalPalette for all 5 new themes + existing dark/light/hc themes.
        VerifyTerminalPalette("One Dark Pro", new TerminalRgb(0x28, 0x2C, 0x34));
        VerifyTerminalPalette("GitHub Dark Default", new TerminalRgb(0x0D, 0x11, 0x17));
        VerifyTerminalPalette("Tokyo Night", new TerminalRgb(0x1A, 0x1B, 0x26));
        VerifyTerminalPalette("Catppuccin Mocha", new TerminalRgb(0x1E, 0x1E, 0x2E));
        VerifyTerminalPalette("Monokai Pro", new TerminalRgb(0x2D, 0x2A, 0x2E));
        VerifyTerminalPalette("Default Dark Modern", new TerminalRgb(0x1F, 0x1F, 0x1F));
        VerifyTerminalPalette("Default Dark+", new TerminalRgb(0x1E, 0x1E, 0x1E));
        VerifyTerminalPalette("Default Light Modern", new TerminalRgb(0xFF, 0xFF, 0xFF));
        VerifyTerminalPalette("Default High Contrast", new TerminalRgb(0x00, 0x00, 0x00));

        // All 5 new palettes have distinct backgrounds and distinct foregrounds.
        var fiveNewPalettes = new[]
        {
            BuiltInColorThemeCatalog.ResolveTerminalPalette("One Dark Pro"),
            BuiltInColorThemeCatalog.ResolveTerminalPalette("GitHub Dark Default"),
            BuiltInColorThemeCatalog.ResolveTerminalPalette("Tokyo Night"),
            BuiltInColorThemeCatalog.ResolveTerminalPalette("Catppuccin Mocha"),
            BuiltInColorThemeCatalog.ResolveTerminalPalette("Monokai Pro"),
        };
        Assert.Equal(5, fiveNewPalettes.Select(static p => p.Background).Distinct().Count());
        Assert.Equal(5, fiveNewPalettes.Select(static p => p.Foreground).Distinct().Count());

        static void VerifyTerminalPalette(string themeId, TerminalRgb expectedBg)
        {
            var palette = BuiltInColorThemeCatalog.ResolveTerminalPalette(themeId);
            Assert.NotNull(palette);
            Assert.Equal(expectedBg, palette.Background);
            Assert.NotEqual(palette.Background, palette.Foreground);
            Assert.NotNull(palette.Colors);
            Assert.Equal(256, palette.Colors.Length);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Transient Theme Preview & Color Theme QuickPick (Preview, Escape Cancel, Persist)
    // -------------------------------------------------------------------------

    [Fact]
    public Task ColorThemePreviewAndPicker_LivePreviewCancelsOnEscapeAndPersistsOnConfirm() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-themes-ws-").FullName;
            var filePath = WriteWorkspaceFile(wsDir, "Program.cs", "Console.WriteLine(\"Hello\");\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1) Direct transient preview updates active theme live without touching disk.
            Assert.Null(shell.TransientPreviewColorThemeId);
            Assert.Equal("Default Dark Modern", shell.ResolvedActiveColorThemeIdOnUi);
            Assert.False(File.Exists(shell.UserSettingsFilePath));

            long revBeforePreview = shell.AppearanceRevisionState.Peek();
            shell.SetTransientPreviewColorThemeOnUi("One Dark Pro");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("One Dark Pro", shell.TransientPreviewColorThemeId);
            Assert.Equal("One Dark Pro", shell.ResolvedActiveColorThemeIdOnUi);
            Assert.Equal("One Dark Pro", shell.EffectivePreviewOrConfiguredThemeIdOnUi);
            Assert.True(shell.AppearanceRevisionState.Peek() > revBeforePreview);
            Assert.False(File.Exists(shell.UserSettingsFilePath));

            long revBeforeClear = shell.AppearanceRevisionState.Peek();
            shell.ClearTransientPreviewColorThemeOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.Null(shell.TransientPreviewColorThemeId);
            Assert.Equal("Default Dark Modern", shell.ResolvedActiveColorThemeIdOnUi);
            Assert.True(shell.AppearanceRevisionState.Peek() > revBeforeClear);

            // 2) Open Color Theme Picker: renders all 9 themes with category descriptions & pre-selects current.
            shell.OpenColorThemePickerOnUi();
            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-item").Count == 9);
            await ui.DrainUiAsync(host, shell);

            var pickerItems = host.FindAllBySlot("quickpick-item");
            Assert.Equal(9, pickerItems.Count);
            Assert.Equal("true", pickerItems[0].GetAttribute("data-active"));
            Assert.Contains("Default Dark Modern", CollectText(pickerItems[0]), StringComparison.Ordinal);
            Assert.Contains(shell.L("themes.currentSuffix", shell.L("themes.category.dark")), CollectText(pickerItems[0]), StringComparison.Ordinal);
            Assert.Contains(shell.L("themes.category.light"), CollectText(pickerItems[7]), StringComparison.Ordinal);
            Assert.Contains(shell.L("themes.category.highContrast"), CollectText(pickerItems[8]), StringComparison.Ordinal);

            // ArrowDown moves highlight and triggers live transient preview without persisting to disk.
            var input = Assert.Single(host.FindAllBySlot("quickpick-input"));
            host.KeyDown(input, PhysicalKey.ArrowDown, "ArrowDown");
            await ui.WaitUntilAsync(host, () => string.Equals(shell.TransientPreviewColorThemeId, "Default Dark+", StringComparison.Ordinal));
            Assert.Equal("Default Dark+", shell.ResolvedActiveColorThemeIdOnUi);
            Assert.False(File.Exists(shell.UserSettingsFilePath));

            host.KeyDown(input, PhysicalKey.ArrowDown, "ArrowDown");
            await ui.WaitUntilAsync(host, () => string.Equals(shell.TransientPreviewColorThemeId, "One Dark Pro", StringComparison.Ordinal));
            Assert.Equal("One Dark Pro", shell.ResolvedActiveColorThemeIdOnUi);

            // Escape cancels picker and cleanly restores configured theme.
            host.KeyDown(input, PhysicalKey.Escape, "Escape");
            await ui.WaitUntilAsync(host, () => !shell.IsQuickPickOpen && shell.TransientPreviewColorThemeId is null);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("Default Dark Modern", shell.ResolvedActiveColorThemeIdOnUi);
            Assert.Equal(0, shell.ImperativeQuickPickCount);
            Assert.False(File.Exists(shell.UserSettingsFilePath));

            // 3) Re-open picker and confirm "Default Light Modern" -> persists to User settings.json!
            shell.OpenColorThemePickerOnUi();
            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-item").Count == 9);
            await ui.DrainUiAsync(host, shell);

            var lightItem = host.FindAllBySlot("quickpick-item")
                .Single(el => CollectText(el).Contains("Default Light Modern", StringComparison.Ordinal));
            host.Click(lightItem);

            await ui.WaitUntilAsync(
                host,
                () => !shell.IsQuickPickOpen &&
                      string.Equals(shell.CurrentColorThemeId, "Default Light Modern", StringComparison.Ordinal) &&
                      File.Exists(shell.UserSettingsFilePath));
            await ui.DrainUiAsync(host, shell);

            Assert.Null(shell.TransientPreviewColorThemeId);
            Assert.Equal("Default Light Modern", shell.ResolvedActiveColorThemeIdOnUi);
            Assert.Equal(0, shell.ImperativeQuickPickCount);

            var settingsJson = await File.ReadAllTextAsync(shell.UserSettingsFilePath);
            using (var doc = JsonDocument.Parse(settingsJson))
            {
                Assert.Equal("Default Light Modern", doc.RootElement.GetProperty("workbench.colorTheme").GetString());
            }

            // 4) Opening picker again pre-selects the persisted theme ("Default Light Modern").
            shell.OpenColorThemePickerOnUi();
            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-item").Count == 9);
            await ui.DrainUiAsync(host, shell);

            var reopenedItems = host.FindAllBySlot("quickpick-item");
            var preselected = Assert.Single(reopenedItems, el => el.GetAttribute("data-active") == "true");
            Assert.Contains("Default Light Modern", CollectText(preselected), StringComparison.Ordinal);
            Assert.Contains("当前", CollectText(preselected), StringComparison.Ordinal);

            // Clean cancel before teardown.
            var reopenedInput = Assert.Single(host.FindAllBySlot("quickpick-input"));
            host.KeyDown(reopenedInput, PhysicalKey.Escape, "Escape");
            await ui.WaitUntilAsync(host, () => !shell.IsQuickPickOpen);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Zen Mode Enter / Exit Layout Restoration & Exit Badge Pill
    // -------------------------------------------------------------------------

    [Fact]
    public Task ZenMode_HidesChromeRendersExitBadgeAndRestoresExactPreZenLayout() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-zen-ws-").FullName;
            var filePath = WriteWorkspaceFile(wsDir, "Notes.md", "# Zen Mode\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateTestWorkbench(filePath, sidebarView: "files");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Configure a rich non-default pre-Zen layout:
            // Primary Sidebar open (Search), Secondary Sidebar open, Bottom Panel open (Output), Centered Layout false.
            shell.ShowSearchSidebarFromCommandOnUi();
            shell.SetSecondarySideBarVisibleOnUi(true);
            shell.OpenBottomPanelTab(Workbench.OutputBottomPanelTabId);
            shell.SetCenteredEditorLayoutOnUi(false);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsZenModeActive);
            Assert.True(shell.IsPrimarySideBarOpenForTopMenuOnUi());
            Assert.True(shell.IsSecondarySideBarVisible);
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal(Workbench.OutputBottomPanelTabId, shell.ActiveBottomPanelTab);
            Assert.False(shell.IsCenteredEditorLayout);
            Assert.False(shell.ShouldHideStatusBarForZenModeOnUi);
            Assert.Null(shell.BuildZenModeExitBadgeOnUi());

            // Enter Zen Mode (and verify idempotent second call does NOT clobber saved snapshot).
            shell.EnterZenModeOnUi();
            shell.EnterZenModeOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsZenModeActive);
            Assert.False(shell.IsPrimarySideBarOpenForTopMenuOnUi());
            Assert.False(shell.IsSecondarySideBarVisible);
            Assert.Empty(host.FindAllBySlot("secondary-sidebar"));
            Assert.False(shell.IsBottomPanelOpen);
            Assert.Empty(host.FindAllBySlot("bottom-panel"));
            Assert.True(shell.IsCenteredEditorLayout);
            Assert.True(shell.ShouldHideStatusBarForZenModeOnUi);

            // Verify BuildZenModeExitBadgeOnUi renders clickable pill ("退出禅模式 (Esc)") and clicking exits Zen Mode!
            using (var badgeHost = new ArcTestHost(480, 120))
            {
                badgeHost.Mount(new ZenBadgeProbeHost(shell));
                await ui.DrainUiAsync(badgeHost, shell);

                var badge = Assert.Single(badgeHost.FindAllBySlot("zen-mode-exit-badge"));
                Assert.Contains(shell.L("themes.exitZen"), CollectText(badge), StringComparison.Ordinal);

                badgeHost.Click(badge);
                await ui.DrainUiAsync(badgeHost, shell);
                await ui.DrainUiAsync(host, shell);

                Assert.Empty(badgeHost.FindAllBySlot("zen-mode-exit-badge"));
                Assert.Empty(badgeHost.Diagnostics);
            }

            // Exact pre-Zen layout must be restored!
            Assert.False(shell.IsZenModeActive);
            Assert.True(shell.IsPrimarySideBarOpenForTopMenuOnUi());
            Assert.True(shell.IsSecondarySideBarVisible);
            Assert.Single(host.FindAllBySlot("secondary-sidebar"));
            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal(Workbench.OutputBottomPanelTabId, shell.ActiveBottomPanelTab);
            Assert.Single(host.FindAllBySlot("bottom-panel"));
            Assert.False(shell.IsCenteredEditorLayout);
            Assert.False(shell.ShouldHideStatusBarForZenModeOnUi);

            // Reverse direction: enter Zen Mode when all bars are CLOSED and centered layout is ALREADY true.
            shell.ToggleSidebarFromCommandOnUi();
            shell.SetSecondarySideBarVisibleOnUi(false);
            shell.CloseBottomPanel();
            shell.SetCenteredEditorLayoutOnUi(true);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsPrimarySideBarOpenForTopMenuOnUi());
            Assert.False(shell.IsSecondarySideBarVisible);
            Assert.False(shell.IsBottomPanelOpen);
            Assert.True(shell.IsCenteredEditorLayout);

            shell.ToggleZenModeOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsZenModeActive);

            shell.ToggleZenModeOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsZenModeActive);
            Assert.False(shell.IsPrimarySideBarOpenForTopMenuOnUi());
            Assert.False(shell.IsSecondarySideBarVisible);
            Assert.False(shell.IsBottomPanelOpen);
            Assert.True(shell.IsCenteredEditorLayout);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Centered Editor Layout Independent Toggle
    // -------------------------------------------------------------------------

    [Fact]
    public Task CenteredEditorLayout_TogglesIndependentlyWithoutEnteringZenMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-centered-ws-").FullName;
            var filePath = WriteWorkspaceFile(wsDir, "Main.cs", "class MainClass {}\n");

            using var host = new ArcTestHost(1200, 760);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsCenteredEditorLayout);
            Assert.False(shell.IsZenModeActive);

            long rev0 = shell.AppearanceRevisionState.Peek();
            shell.ToggleCenteredEditorLayoutOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsCenteredEditorLayout);
            Assert.False(shell.IsZenModeActive);
            Assert.True(shell.AppearanceRevisionState.Peek() > rev0);

            long rev1 = shell.AppearanceRevisionState.Peek();
            shell.SetCenteredEditorLayoutOnUi(true); // idempotent no-op
            Assert.Equal(rev1, shell.AppearanceRevisionState.Peek());

            shell.ToggleCenteredEditorLayoutOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsCenteredEditorLayout);
            Assert.False(shell.IsZenModeActive);
            Assert.True(shell.AppearanceRevisionState.Peek() > rev1);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 5. Command Palette MRU Ordering, Deduplication, and 16-Item Capacity Eviction
    // -------------------------------------------------------------------------

    [Fact]
    public Task CommandPaletteMru_OrdersDeduplicatesAndEvictsBeyondCapacity16() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-mru-ws-").FullName;

            using var host = new ArcTestHost(1024, 700);
            var shell = CreateTestWorkbench(wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(shell.GetCommandPaletteMruSnapshot());
            Assert.Equal(-1, shell.GetCommandPaletteMruIndex("workbench.action.files.save"));

            // Blank/whitespace IDs are ignored.
            shell.RecordCommandPaletteMruOnUi(null);
            shell.RecordCommandPaletteMruOnUi("   ");
            Assert.Empty(shell.GetCommandPaletteMruSnapshot());

            // Ordering: most recent command is at index 0.
            shell.RecordCommandPaletteMruOnUi("cmd.alpha");
            shell.RecordCommandPaletteMruOnUi("cmd.beta");
            shell.RecordCommandPaletteMruOnUi("cmd.gamma");

            Assert.Equal(["cmd.gamma", "cmd.beta", "cmd.alpha"], shell.GetCommandPaletteMruSnapshot());
            Assert.Equal(0, shell.GetCommandPaletteMruIndex("cmd.gamma"));
            Assert.Equal(1, shell.GetCommandPaletteMruIndex("cmd.beta"));
            Assert.Equal(2, shell.GetCommandPaletteMruIndex("cmd.alpha"));

            // Deduplication: re-recording an existing ID moves it to index 0 without duplicating.
            shell.RecordCommandPaletteMruOnUi("cmd.alpha");
            Assert.Equal(["cmd.alpha", "cmd.gamma", "cmd.beta"], shell.GetCommandPaletteMruSnapshot());
            Assert.Equal(0, shell.GetCommandPaletteMruIndex("cmd.alpha"));
            Assert.Equal(1, shell.GetCommandPaletteMruIndex("cmd.gamma"));
            Assert.Equal(2, shell.GetCommandPaletteMruIndex("cmd.beta"));

            // Re-recording current index 0 is an idempotent no-op.
            long revBeforeNoop = shell.CommandPaletteMruRevisionState.Peek();
            shell.RecordCommandPaletteMruOnUi("cmd.alpha");
            Assert.Equal(revBeforeNoop, shell.CommandPaletteMruRevisionState.Peek());

            // Capacity eviction: recording 20 distinct IDs retains exact 16 most recent.
            shell.ClearCommandPaletteMruOnUi();
            Assert.Empty(shell.GetCommandPaletteMruSnapshot());

            for (int i = 0; i < 20; i++)
                shell.RecordCommandPaletteMruOnUi($"cmd.{i}");

            var snapshot = shell.GetCommandPaletteMruSnapshot();
            Assert.Equal(Workbench.CommandPaletteMruCapacity, snapshot.Count);
            Assert.Equal(16, snapshot.Count);
            Assert.Equal("cmd.19", snapshot[0]);
            Assert.Equal("cmd.4", snapshot[15]);
            Assert.Equal(0, shell.GetCommandPaletteMruIndex("cmd.19"));
            Assert.Equal(15, shell.GetCommandPaletteMruIndex("cmd.4"));
            Assert.Equal(-1, shell.GetCommandPaletteMruIndex("cmd.3"));
            Assert.Equal(-1, shell.GetCommandPaletteMruIndex("cmd.0"));

            // Clear resets MRU completely.
            shell.ClearCommandPaletteMruOnUi();
            Assert.Empty(shell.GetCommandPaletteMruSnapshot());
            Assert.Equal(-1, shell.GetCommandPaletteMruIndex("cmd.19"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 6. Compare Active File With Clipboard (Live Diff View + Empty/No-Tab Guardrails)
    // -------------------------------------------------------------------------

    [Fact]
    public Task CompareActiveFileWithClipboard_OpensLiveDiffAndHandlesEmptyClipboardGracefully() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-clip-ws-").FullName;
            var filePath = WriteWorkspaceFile(wsDir, "Sample.cs", "int a = 1;\nint b = 2;\n");

            using var host = new ArcTestHost(1320, 820);
            var shell = CreateTestWorkbench(wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // 1) No active file open -> returns false gracefully without opening diff.
            shell.ClipboardTextProviderOverrideForTesting = _ => Task.FromResult<string?>("int a = 99;\n");
            bool noFileResult = await ui.PumpWhileWaitingAsync(host, shell.CompareActiveFileWithClipboardAsync());
            Assert.False(noFileResult);
            Assert.Null(shell.ActiveGitDiff);

            // Open Sample.cs and apply an unsaved in-memory edit to verify live buffer comparison.
            shell.OpenDocumentCore(filePath);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var activeTab = shell.ActiveTabState.Peek()!;
            var editBatch = new EditorDocumentEditBatch(
                activeTab.Session.Buffer.Version,
                [new EditorDocumentEdit(2, 1, 2, activeTab.Session.Buffer.GetLineContent(2).Length + 1, "int b = 200;")]);
            Assert.True(activeTab.Session.Buffer.ApplyEdits(editBatch).Applied);
            await ui.DrainUiAsync(host, shell);

            // 2) Empty clipboard -> returns false, notifies user, does NOT open diff view.
            shell.ClearAllNotificationsOnUi();
            shell.ClipboardTextProviderOverrideForTesting = _ => Task.FromResult<string?>("");
            bool emptyResult = await ui.PumpWhileWaitingAsync(host, shell.CompareActiveFileWithClipboardAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.False(emptyResult);
            Assert.Null(shell.ActiveGitDiff);
            Assert.Contains(shell.Notifications, n => n.Message.Contains(shell.L("compare.clipboardEmpty"), StringComparison.Ordinal));

            // 3) Null clipboard -> also returns false gracefully.
            shell.ClipboardTextProviderOverrideForTesting = _ => Task.FromResult<string?>(null);
            bool nullResult = await ui.PumpWhileWaitingAsync(host, shell.CompareActiveFileWithClipboardAsync());
            Assert.False(nullResult);
            Assert.Null(shell.ActiveGitDiff);

            // 4) Non-empty clipboard -> opens live read-only diff comparing clipboard (left) vs live buffer (right).
            const string clipboardSnippet = "int a = 1;\nint b = 42;\n";
            shell.ClipboardTextProviderOverrideForTesting = _ => Task.FromResult<string?>(clipboardSnippet);
            bool opened = await ui.PumpWhileWaitingAsync(host, shell.CompareActiveFileWithClipboardAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.True(opened);
            var diff = shell.ActiveGitDiff;
            Assert.NotNull(diff);
            Assert.Equal(shell.L("compare.clipboard"), diff!.LeftLabel);
            Assert.Equal("Sample.cs", diff.RightLabel);
            Assert.Equal(shell.L("compare.clipboardVs", "Sample.cs"), diff.Title);
            Assert.Equal(clipboardSnippet, diff.LeftText);
            Assert.Equal("int a = 1;\nint b = 200;\n", diff.RightText);
            Assert.Equal("csharp", diff.LanguageId);
            Assert.True(diff.IsReadOnly);

            var diffView = Assert.Single(host.FindAllBySlot("git-diff-view"));
            var header = Assert.Single(host.FindAllBySlot("git-diff-header"));
            Assert.Contains(shell.L("compare.clipboard"), CollectText(header), StringComparison.Ordinal);
            Assert.Contains("Sample.cs", CollectText(header), StringComparison.Ordinal);
            Assert.Equal("true", diffView.GetAttribute("data-diff-readonly"));

            // Closing diff returns cleanly to the editor.
            shell.CloseGitDiff();
            await ui.DrainUiAsync(host, shell);
            Assert.Null(shell.ActiveGitDiff);
            Assert.Empty(host.FindAllBySlot("git-diff-view"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 7. Zen Mode Configuration Overrides (zenMode.centerLayout / zenMode.hideStatusBar)
    // -------------------------------------------------------------------------

    [Fact]
    public Task ZenMode_RespectsCenterLayoutAndHideStatusBarConfigurationOverrides() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-zen-cfg-ws-").FullName;
            var filePath = WriteWorkspaceFile(wsDir, "Config.cs", "class Config {}\n");
            var profileDir = CreateTempDirectory("awacode-wave29-zen-cfg-profile-").FullName;
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                "{\n  \"zenMode.centerLayout\": false,\n  \"zenMode.hideStatusBar\": false\n}\n",
                Utf8NoBom);

            using var host = new ArcTestHost(1200, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = filePath,
                InitialSidebarView = "files",
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                ProfileDirectory = profileDir,
            });
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.EnterZenModeOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsZenModeActive);
            Assert.False(shell.IsPrimarySideBarOpenForTopMenuOnUi());
            Assert.False(shell.IsCenteredEditorLayout);
            Assert.False(shell.ShouldHideStatusBarForZenModeOnUi);

            shell.ExitZenModeOnUi();
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsZenModeActive);
            Assert.True(shell.IsPrimarySideBarOpenForTopMenuOnUi());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 8. Transient Theme Preview Live Terminal Palette Sync & Picker Cancellation
    // -------------------------------------------------------------------------

    [Fact]
    public Task TransientThemePreview_SyncsOpenTerminalPaletteAndPickerCancelCleansUp() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-term-theme-ws-").FullName;
            var filePath = WriteWorkspaceFile(wsDir, "App.cs", "class App {}\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(filePath);
            shell.ConfigureTerminalSessionFactory(opts => new FakeTerminalSession(opts));
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);
            _ = await ui.PumpWhileWaitingAsync(host, shell.CreateTerminalSessionAsync());
            shell.CloseBottomPanel();
            await ui.DrainUiAsync(host, shell);

            var term = shell.GetTerminalInstancesSnapshot()[0];
            shell.SetTransientPreviewColorThemeOnUi("Tokyo Night");
            Assert.Equal(new TerminalRgb(0x1A, 0x1B, 0x26), term.Backend.Palette.Background);

            shell.SetTransientPreviewColorThemeOnUi("Monokai Pro");
            Assert.Equal(new TerminalRgb(0x2D, 0x2A, 0x2E), term.Backend.Palette.Background);

            shell.ClearTransientPreviewColorThemeOnUi();
            Assert.Equal(new TerminalRgb(0x1F, 0x1F, 0x1F), term.Backend.Palette.Background);

            // Direct async Color Theme Picker cancellation clears transient preview & disposes session.
            using var cts = new CancellationTokenSource();
            var pickTask = shell.OpenColorThemePickerAsync(cts.Token);
            await ui.WaitUntilAsync(host, () => shell.IsQuickPickOpen);
            shell.SetTransientPreviewColorThemeOnUi("Catppuccin Mocha");
            Assert.Equal("Catppuccin Mocha", shell.TransientPreviewColorThemeId);

            cts.Cancel();
            var picked = await ui.PumpWhileWaitingAsync(host, pickTask);
            await ui.DrainUiAsync(host, shell);

            Assert.Null(picked);
            Assert.Null(shell.TransientPreviewColorThemeId);
            Assert.False(shell.IsQuickPickOpen);
            Assert.Equal(0, shell.ImperativeQuickPickCount);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 9. Command Palette MRU Thread-Safety Under Concurrent Access
    // -------------------------------------------------------------------------

    [Fact]
    public Task CommandPaletteMru_RemainsConsistentUnderConcurrentUpdatesAndReads() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-mru-conc-ws-").FullName;

            using var host = new ArcTestHost(900, 600);
            var shell = CreateTestWorkbench(wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                for (int i = 0; i < 60; i++)
                {
                    shell.RecordCommandPaletteMruOnUi($"worker.{worker}.cmd.{i % 24}");
                    _ = shell.GetCommandPaletteMruIndex($"worker.{worker}.cmd.{i % 24}");
                    var snap = shell.GetCommandPaletteMruSnapshot();
                    Assert.True(snap.Count <= Workbench.CommandPaletteMruCapacity);
                }
            })).ToArray();

            await ui.PumpWhileWaitingAsync(host, Task.WhenAll(workers));
            await ui.DrainUiAsync(host, shell);

            var finalSnapshot = shell.GetCommandPaletteMruSnapshot();
            Assert.Equal(Workbench.CommandPaletteMruCapacity, finalSnapshot.Count);
            Assert.Equal(finalSnapshot.Count, finalSnapshot.Distinct(StringComparer.Ordinal).Count());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private readonly Lock gate = new();
        private TerminalSessionState state = TerminalSessionState.Created;
        private int? exitCode;
        private bool disposed;

        public string TerminalId { get; } = options.TerminalId ?? $"fake-{Guid.NewGuid():N}";
        public string Title { get; } = options.Title ?? "fake-sh";
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Environment.CurrentDirectory;
        public bool IsPty => true;
        public int? ProcessId => 99999;
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public bool IsDisposed => Volatile.Read(ref disposed);
        public TerminalSessionState State { get { lock (gate) return state; } }
        public int? ExitCode { get { lock (gate) return exitCode; } }
        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken ct = default)
        {
            lock (gate) state = TerminalSessionState.Running;
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct = default) => ValueTask.CompletedTask;

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
        }

        public Task KillAsync(CancellationToken ct = default)
        {
            bool notify = false;
            lock (gate)
            {
                if (state == TerminalSessionState.Running)
                {
                    state = TerminalSessionState.Exited;
                    exitCode = 0;
                    notify = true;
                }
            }
            if (notify)
                Exited?.Invoke(0);
            _ = OutputReceived;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref disposed, true);
            lock (gate) state = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private sealed partial class ZenBadgeProbeHost(Workbench owner) : Component
    {
        protected override Node Build()
        {
            var badge = owner.BuildZenModeExitBadgeOnUi();
            return new Div { Children = badge is not null ? [badge] : [] };
        }
    }

    private DirectoryInfo CreateTempDirectory(string prefix)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")));
        tempDirectories.Add(dir);
        return dir;
    }

    private static string WriteWorkspaceFile(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, Utf8NoBom);
        return fullPath;
    }

    private Workbench CreateTestWorkbench(string initialPath, string sidebarView = "files")
    {
        var profileDir = CreateTempDirectory("awacode-wave29-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = sidebarView,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            ProfileDirectory = profileDir,
        });
    }

    private static string CollectText(Element element)
    {
        var sb = new StringBuilder();
        Collect(element, sb);
        return sb.ToString();

        static void Collect(Element node, StringBuilder target)
        {
            if (node is TextElement text && !string.IsNullOrEmpty(text.Content))
                target.Append(text.Content);
            foreach (var child in node.Children)
                Collect(child, target);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<SingleUiThreadPump, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ArcControls.Register();
            ArcTheme.Register();
            _ = ArcThemeManager.MotionLevel;

            var pump = new SingleUiThreadPump();
            var prevCtx = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(pump);
            Reactive.CurrentThreadDispatcher = pump;

            try
            {
                var task = body(pump);
                while (!task.IsCompleted)
                {
                    pump.DrainPending();
                    if (!task.IsCompleted)
                        Thread.Sleep(5);
                }

                pump.DrainPending();
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                Reactive.CurrentThreadDispatcher = prevDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "Wave29ZenThemesAndMruTests-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class SingleUiThreadPump : SynchronizationContext, IDispatcher
    {
        private readonly ConcurrentQueue<Action> queue = new();
        private readonly int threadId = Environment.CurrentManagedThreadId;

        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            queue.Enqueue(action);
        }

        public override void Post(SendOrPostCallback d, object? state) =>
            queue.Enqueue(() => d(state));

        public void DrainPending()
        {
            int guard = 0;
            while (queue.TryDequeue(out var work) && guard++ < 4096)
                work();
        }

        public Task DrainUiAsync(ArcTestHost host, Workbench shell, int frames = 4)
        {
            for (int i = 0; i < frames; i++)
            {
                DrainPending();
                host.Frame();
                DrainPending();
            }
            _ = shell;
            return Task.CompletedTask;
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (!task.IsCompleted)
            {
                DrainPending();
                host.Frame();
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for async Workbench task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (!task.IsCompleted)
            {
                DrainPending();
                host.Frame();
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for async Workbench task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            await task;
        }

        public async Task WaitUntilAsync(
            ArcTestHost host,
            Func<bool> condition,
            TimeSpan? timeout = null,
            Func<string>? diagnostics = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (true)
            {
                DrainPending();
                host.Frame();
                DrainPending();
                if (condition())
                    return;
                if (DateTime.UtcNow > deadline)
                {
                    var msg = diagnostics is not null ? diagnostics() : "Condition was not met before timeout.";
                    throw new TimeoutException($"WaitUntilAsync timed out: {msg}");
                }
                await Task.Delay(10);
            }
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < tempDirectories.Count; i++)
        {
            try
            {
                if (tempDirectories[i].Exists)
                    tempDirectories[i].Delete(recursive: true);
            }
            catch
            {
            }
        }
    }
}
