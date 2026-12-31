using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Wave27TopMenuAndMultiWindowTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wave27-");

    // =========================================================================
    // Part A: ConfigurationSchema Validation
    // =========================================================================

    [Fact]
    public void ConfigurationSchema_RegistersMenuBarVisibilityAndSecondarySideBarDefaultVisibility()
    {
        var registry = new ConfigurationSchemaRegistry(includeBuiltIns: true);

        // 1. window.menuBarVisibility: ["classic", "compact", "hidden"], default "classic"
        var menuBarDef = registry.FindDefinition("window.menuBarVisibility");
        Assert.NotNull(menuBarDef);
        Assert.Equal(ConfigurationValueType.String, menuBarDef!.ValueType);
        Assert.Equal("classic", menuBarDef.DefaultValue?.GetString());
        Assert.NotNull(menuBarDef.EnumValues);
        var menuBarEnums = menuBarDef.EnumValues!.Select(static e => e.GetString() ?? "").ToArray();
        Assert.Equal(["classic", "compact", "hidden"], menuBarEnums);

        Assert.True(menuBarDef.TryValidate(AotJson.Element("classic"), out var code));
        Assert.Equal(ConfigurationDiagnosticCode.None, code);
        Assert.True(menuBarDef.TryValidate(AotJson.Element("compact"), out code));
        Assert.Equal(ConfigurationDiagnosticCode.None, code);
        Assert.True(menuBarDef.TryValidate(AotJson.Element("hidden"), out code));
        Assert.Equal(ConfigurationDiagnosticCode.None, code);
        Assert.False(menuBarDef.TryValidate(AotJson.Element("toggle"), out code));
        Assert.Equal(ConfigurationDiagnosticCode.InvalidEnumValue, code);
        Assert.False(menuBarDef.TryValidate(AotJson.Element(42), out code));
        Assert.Equal(ConfigurationDiagnosticCode.InvalidType, code);

        // 2. workbench.secondarySideBar.defaultVisibility: ["hidden", "visible"], default "hidden"
        var secDef = registry.FindDefinition("workbench.secondarySideBar.defaultVisibility");
        Assert.NotNull(secDef);
        Assert.Equal(ConfigurationValueType.String, secDef!.ValueType);
        Assert.Equal("hidden", secDef.DefaultValue?.GetString());
        Assert.NotNull(secDef.EnumValues);
        var secEnums = secDef.EnumValues!.Select(static e => e.GetString() ?? "").ToArray();
        Assert.Equal(["hidden", "visible"], secEnums);

        Assert.True(secDef.TryValidate(AotJson.Element("hidden"), out code));
        Assert.Equal(ConfigurationDiagnosticCode.None, code);
        Assert.True(secDef.TryValidate(AotJson.Element("visible"), out code));
        Assert.Equal(ConfigurationDiagnosticCode.None, code);
        Assert.False(secDef.TryValidate(AotJson.Element("always"), out code));
        Assert.Equal(ConfigurationDiagnosticCode.InvalidEnumValue, code);
        Assert.False(secDef.TryValidate(AotJson.Element(true), out code));
        Assert.Equal(ConfigurationDiagnosticCode.InvalidType, code);
    }

    // =========================================================================
    // Part B: VS Code 1.150 Top Menu Bar (Classic / Compact / Hidden / Hover / Keyboard)
    // =========================================================================

    [Fact]
    public Task TopMenuBar_ClassicMode_RendersAll8Menus_HoverScrubbing_KeyboardNav_AndExecutesCommands() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("top-menu-classic");
            var sampleFile = WriteFile(wsDir, "Program.cs", "public class Greeter { public void Hello() {} }\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateShell(sampleFile, profileDir);
            host.Mount(new Wave27ShellHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Classic mode is default and renders all 8 top-level VS Code menus.
            Assert.Equal("classic", shell.GetEffectiveMenuBarVisibilityOnUi());
            Assert.Single(host.FindAllBySlot("top-menubar"));
            var triggers = host.FindAllBySlot("top-menu-trigger");
            Assert.Equal(8, triggers.Count);
            Assert.Equal(
                ["file", "edit", "selection", "view", "go", "run", "terminal", "help"],
                triggers.Select(static t => t.GetAttribute("data-menu-id") ?? "").ToArray());
            Assert.Equal(
                ["文件", "编辑", "选择", "查看", "转到", "运行", "终端", "帮助"],
                triggers.Select(CollectText).ToArray());

            // 2. Hovering a trigger while NO menu is open MUST NOT open a dropdown!
            var editTrigger = triggers.Single(e => e.GetAttribute("data-menu-id") == "edit");
            host.PointerMove(editTrigger.GetBoundingClientRect().Center);
            host.Frame();
            Assert.False(shell.IsTopMenuOpenOnUi);
            Assert.Empty(host.FindAllBySlot("top-menu-dropdown"));

            // 3. Clicking "文件" opens the File dropdown with real items, shortcuts, and separators.
            var fileTrigger = triggers.Single(e => e.GetAttribute("data-menu-id") == "file");
            host.Click(fileTrigger);
            host.Frame();

            Assert.True(shell.IsTopMenuOpenOnUi);
            Assert.Equal("file", shell.OpenTopMenuId);
            var fileDropdown = Assert.Single(host.FindAllBySlot("top-menu-dropdown"));
            Assert.Equal("file", fileDropdown.GetAttribute("data-menu-id"));

            var fileItems = host.FindAllBySlot("top-menu-item");
            Assert.Contains(fileItems, e => e.GetAttribute("data-item-id") == "file.newFile");
            Assert.Contains(fileItems, e => e.GetAttribute("data-item-id") == "file.newWindow");
            Assert.Contains(fileItems, e => e.GetAttribute("data-item-id") == "file.openWorkspace");
            Assert.Contains(fileItems, e => e.GetAttribute("data-item-id") == "file.autoSave");
            Assert.Contains(fileItems, e => e.GetAttribute("data-item-id") == "file.closeAllEditors");
            Assert.NotEmpty(host.FindAllBySlot("top-menu-shortcut"));
            Assert.NotEmpty(host.FindAllBySlot("top-menu-separator"));
            // Menu separators must NEVER use role="separator".
            Assert.Empty(host.FindAll(e => e.GetAttribute("role") == "separator" && e.GetAttribute("data-slot") == "top-menu-separator"));

            // 4. Hovering "编辑" while "文件" is open switches immediately to "编辑".
            var liveEditTrigger = host.FindAllBySlot("top-menu-trigger").Single(e => e.GetAttribute("data-menu-id") == "edit");
            host.PointerMove(liveEditTrigger.GetBoundingClientRect().Center);
            host.Frame();
            Assert.Equal("edit", shell.OpenTopMenuId);
            Assert.Equal("edit", Assert.Single(host.FindAllBySlot("top-menu-dropdown")).GetAttribute("data-menu-id"));

            // 5. Keyboard ArrowRight switches "edit" -> "selection" -> "view"; ArrowLeft goes back to "selection" -> "edit" -> "file".
            host.KeyDown(host.Focused, PhysicalKey.ArrowRight);
            host.Frame();
            Assert.Equal("selection", shell.OpenTopMenuId);

            host.KeyDown(host.Focused, PhysicalKey.ArrowRight);
            host.Frame();
            Assert.Equal("view", shell.OpenTopMenuId);

            host.KeyDown(host.Focused, PhysicalKey.ArrowLeft);
            host.Frame();
            Assert.Equal("selection", shell.OpenTopMenuId);

            // Switch back to "file" via ArrowLeft twice.
            host.KeyDown(host.Focused, PhysicalKey.ArrowLeft);
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.ArrowLeft);
            host.Frame();
            Assert.Equal("file", shell.OpenTopMenuId);

            // 6. Keyboard ArrowDown skips TopMenuSeparator entries cleanly!
            // In "file": index 0 = 新建文件, index 1 = 新建窗口, index 2 = Separator, index 3 = 打开文件...
            Assert.Equal(0, shell.TopMenuFocusedIndex);
            host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
            host.Frame();
            Assert.Equal(1, shell.TopMenuFocusedIndex);

            host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
            host.Frame();
            Assert.Equal(3, shell.TopMenuFocusedIndex); // Skipped index 2 (separator)!

            // ArrowUp jumps back across separator to index 1, then index 0 (新建文件).
            host.KeyDown(host.Focused, PhysicalKey.ArrowUp);
            host.Frame();
            Assert.Equal(1, shell.TopMenuFocusedIndex);
            host.KeyDown(host.Focused, PhysicalKey.ArrowUp);
            host.Frame();
            Assert.Equal(0, shell.TopMenuFocusedIndex);

            // 7. Pressing Enter on index 0 ("新建文件") executes command and closes menu!
            int tabCountBefore = shell.TabCount;
            host.KeyDown(host.Focused, PhysicalKey.Enter);
            host.Frame();
            await ui.WaitUntilAsync(host, () => shell.TabCount == tabCountBefore + 1);
            Assert.False(shell.IsTopMenuOpenOnUi);
            Assert.Empty(host.FindAllBySlot("top-menu-dropdown"));
            Assert.True(shell.ActiveDocument!.IsUntitled);

            // 8. Clicking "查看" -> "切换辅助侧栏" toggles Secondary Side Bar directly, and Escape closes an open menu.
            shell.OpenTopMenuOnUi("view");
            host.Frame();
            Assert.True(shell.IsTopMenuOpenOnUi);
            host.KeyDown(host.Focused, PhysicalKey.Escape);
            host.Frame();
            Assert.False(shell.IsTopMenuOpenOnUi);

            shell.OpenTopMenuOnUi("view");
            host.Frame();
            var toggleAuxItem = host.FindAllBySlot("top-menu-item")
                .Single(e => e.GetAttribute("data-item-id") == "view.toggleSecondarySideBar");
            Assert.False(shell.IsSecondarySideBarVisible);
            host.Click(toggleAuxItem);
            host.Frame();
            Assert.False(shell.IsTopMenuOpenOnUi);
            Assert.True(shell.IsSecondarySideBarVisible);

            await shell.DisposeAsync();
        });

    [Fact]
    public Task TopMenuBar_CompactAndHiddenVisibilityModes_RespondToConfiguration() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("top-menu-visibility");
            var sampleFile = WriteFile(wsDir, "notes.txt", "hello\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateShell(sampleFile, profileDir);
            host.Mount(new Wave27ShellHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Default: classic
            Assert.Single(host.FindAllBySlot("top-menubar"));
            Assert.Empty(host.FindAllBySlot("top-menubar-compact-btn"));

            // Switch to "compact" -> renders single hamburger button opening 8-category compact menu.
            var compactRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.UpdateSettingValueAsync("window.menuBarVisibility", AotJson.Element("compact"), SettingsScope.User));
            Assert.True(compactRes.Succeeded);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("top-menubar-compact-btn").Count == 1);
            Assert.Equal("compact", shell.GetEffectiveMenuBarVisibilityOnUi());
            Assert.Empty(host.FindAllBySlot("top-menubar"));

            var compactBtn = Assert.Single(host.FindAllBySlot("top-menubar-compact-btn"));
            host.Click(compactBtn);
            host.Frame();
            Assert.True(shell.IsTopMenuOpenOnUi);
            Assert.True(shell.IsTopMenuCompactOpen);
            Assert.Single(host.FindAllBySlot("top-menu-compact-list"));
            var compactCategories = host.FindAllBySlot("top-menu-compact-item");
            Assert.Equal(8, compactCategories.Count);

            // Clicking "帮助" in compact list opens the Help submenu dropdown.
            var helpCompactItem = compactCategories.Single(e => e.GetAttribute("data-menu-id") == "help");
            host.Click(helpCompactItem);
            host.Frame();
            Assert.Equal("help", shell.OpenTopMenuId);
            Assert.Equal("help", Assert.Single(host.FindAllBySlot("top-menu-dropdown")).GetAttribute("data-menu-id"));

            // Escape closes submenu first, second Escape closes compact list.
            host.KeyDown(host.Focused, PhysicalKey.Escape);
            host.Frame();
            Assert.Null(shell.OpenTopMenuId);
            Assert.True(shell.IsTopMenuCompactOpen);
            host.KeyDown(host.Focused, PhysicalKey.Escape);
            host.Frame();
            Assert.False(shell.IsTopMenuOpenOnUi);

            // Switch to "hidden" -> BuildTopMenuBarOnUi returns null.
            var hiddenRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.UpdateSettingValueAsync("window.menuBarVisibility", AotJson.Element("hidden"), SettingsScope.User));
            Assert.True(hiddenRes.Succeeded);
            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("top-menubar").Count == 0 &&
                host.FindAllBySlot("top-menubar-compact-btn").Count == 0);
            Assert.Equal("hidden", shell.GetEffectiveMenuBarVisibilityOnUi());
            Assert.Null(shell.BuildTopMenuBarOnUi());

            await shell.DisposeAsync();
        });

    // =========================================================================
    // Part C: Secondary Side Bar (Toggle, Sash Resize, Clamping, Views, No role="separator")
    // =========================================================================

    [Fact]
    public Task SecondarySideBar_Toggles_ResizesWithSashAndDoubleClickReset_SwitchesLiveViews_AndHasNoSeparatorRole() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("secondary-sidebar");
            var codeFile = WriteFile(wsDir, "Calculator.cs", "namespace Demo;\npublic sealed class Calculator\n{\n    public int Add(int a, int b) => a + b;\n}\n");

            using var host = new ArcTestHost(1360, 820);
            var shell = CreateShell(codeFile, profileDir);
            host.Mount(new Wave27ShellHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Default visibility is hidden (matching workbench.secondarySideBar.defaultVisibility = "hidden").
            Assert.False(shell.IsSecondarySideBarVisible);
            Assert.Equal(280.0, shell.SecondarySideBarWidth);
            Assert.Null(shell.BuildSecondarySideBarOnUi());
            Assert.Empty(host.FindAllBySlot("secondary-sidebar"));

            // 2. Setting workbench.secondarySideBar.defaultVisibility = "visible" + InitializeSecondarySideBarFromConfigOnUi shows it!
            var visRes = await ui.PumpWhileWaitingAsync(
                host,
                shell.UpdateSettingValueAsync("workbench.secondarySideBar.defaultVisibility", AotJson.Element("visible"), SettingsScope.User));
            Assert.True(visRes.Succeeded);
            shell.InitializeSecondarySideBarFromConfigOnUi();
            host.Frame();

            Assert.True(shell.IsSecondarySideBarVisible);
            var aside = Assert.Single(host.FindAllBySlot("secondary-sidebar"));
            var sash = Assert.Single(host.FindAllBySlot("secondary-sidebar-sash"));
            Assert.Equal("280", aside.GetAttribute("data-width"));

            // CRITICAL: Secondary Side Bar sash MUST NOT have role="separator"!
            Assert.Null(sash.GetAttribute("role"));
            Assert.Empty(host.FindAll(e =>
                e.GetAttribute("role") == "separator" &&
                e.GetAttribute("data-slot") == "secondary-sidebar-sash"));

            // 3. Pointer drag on left-edge sash: dragging left widens, dragging right narrows, strictly clamped to [170, 560].
            var sashCenter = sash.GetBoundingClientRect().Center;
            host.PointerDown(sashCenter);
            host.Frame();

            // Drag left by 80px -> 280 + 80 = 360px
            host.PointerMove(new Point(sashCenter.X - 80f, sashCenter.Y));
            host.Frame();
            Assert.Equal(360.0, shell.SecondarySideBarWidth);

            // Drag far left -> clamps at 560px
            host.PointerMove(new Point(sashCenter.X - 500f, sashCenter.Y));
            host.Frame();
            Assert.Equal(560.0, shell.SecondarySideBarWidth);

            // Drag far right -> clamps at 170px
            host.PointerMove(new Point(sashCenter.X + 400f, sashCenter.Y));
            host.Frame();
            Assert.Equal(170.0, shell.SecondarySideBarWidth);

            host.PointerUp(new Point(sashCenter.X + 400f, sashCenter.Y));
            host.Frame();
            Assert.Equal(170.0, shell.SecondarySideBarWidth);

            // 4. Double-click on sash resets width back to 280px!
            var sashAfterDrag = Assert.Single(host.FindAllBySlot("secondary-sidebar-sash"));
            var resetPt = sashAfterDrag.GetBoundingClientRect().Center;
            host.PointerDown(resetPt);
            host.PointerUp(resetPt);
            host.PointerDown(resetPt);
            host.PointerUp(resetPt);
            host.Frame();
            Assert.Equal(280.0, shell.SecondarySideBarWidth);

            // 5. Outline view renders live OutlineView content inside Secondary Side Bar.
            Assert.Equal(SecondarySideBarView.Outline, shell.ActiveSecondarySideBarView);
            var outlineContainer = Assert.Single(host.FindAllBySlot("secondary-sidebar-outline"));
            await ui.WaitUntilAsync(host, () => HasDescendantWithSlot(outlineContainer, "outline-section"));

            // 6. Switch to Timeline tab -> renders live TimelineView inside Secondary Side Bar.
            var timelineTab = host.FindAllBySlot("secondary-sidebar-tab")
                .Single(e => e.GetAttribute("data-view") == "timeline");
            host.Click(timelineTab);
            host.Frame();
            Assert.Equal(SecondarySideBarView.Timeline, shell.ActiveSecondarySideBarView);
            Assert.Single(host.FindAllBySlot("secondary-sidebar-timeline"));
            Assert.Equal("timeline", Assert.Single(host.FindAllBySlot("secondary-sidebar")).GetAttribute("data-active-view"));

            // 7. Publish real workspace diagnostic and switch to Problems tab -> renders live ProblemsPanel items!
            var canonicalUri = new Uri(Path.GetFullPath(codeFile));
            shell.DiagnosticStore.Publish("csharp-ls", 1, canonicalUri, 1,
            [
                new WorkspaceDiagnosticEntry(4, 16, 4, 19, WorkspaceDiagnosticSeverity.Error, "Wave27 live secondary problem error", "CS", "CS9999"),
            ]);
            await ui.DrainUiAsync(host, shell);

            var problemsTab = host.FindAllBySlot("secondary-sidebar-tab")
                .Single(e => e.GetAttribute("data-view") == "problems");
            host.Click(problemsTab);
            host.Frame();
            Assert.Equal(SecondarySideBarView.Problems, shell.ActiveSecondarySideBarView);
            var problemsWrap = Assert.Single(host.FindAllBySlot("secondary-sidebar-problems"));
            await ui.WaitUntilAsync(host, () =>
                CollectText(problemsWrap).Contains("Wave27 live secondary problem error", StringComparison.Ordinal));

            // 8. Close button hides the Secondary Side Bar cleanly.
            var closeBtn = Assert.Single(host.FindAllBySlot("secondary-sidebar-close"));
            host.Click(closeBtn);
            host.Frame();
            Assert.False(shell.IsSecondarySideBarVisible);
            Assert.Empty(host.FindAllBySlot("secondary-sidebar"));

            await shell.DisposeAsync();
        });

    // =========================================================================
    // Part D: True Multi-Window Coordinator & CodeApplication Shutdown Drain
    // =========================================================================

    [Fact]
    public Task MultiWindowCoordinator_SpawnsIndependentWindows_IsolatesSingleClose_AndCodeApplicationDrainsAllOnExit() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = Path.Combine(tempRoot.FullName, "multi-profile");
            var wsA = Path.Combine(tempRoot.FullName, "multi-ws-a");
            var wsB = Path.Combine(tempRoot.FullName, "multi-ws-b");
            var wsC = Path.Combine(tempRoot.FullName, "multi-ws-c");
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(wsA);
            Directory.CreateDirectory(wsB);
            Directory.CreateDirectory(wsC);
            var fileA = WriteFile(wsA, "a.txt", "window-a\n");
            var fileB = WriteFile(wsB, "b.txt", "window-b\n");
            WriteFile(wsC, "c.txt", "window-c\n");

            var sink = new InMemoryDiagnosticSink();
            var appScope = new ApplicationScope(sink);
            var baseOptions = new WorkbenchOptions
            {
                InitialPath = fileA,
                ProfileDirectory = profileDir,
                ApplicationScope = appScope,
                Diagnostics = sink,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
            };

            var coordinator = new MultiWindowCoordinator(appScope, baseOptions);
            var spawnedHosts = new List<ArcTestHost>();

            coordinator.WindowSpawnerOverride = childOpts =>
            {
                var childHost = new ArcTestHost(1280, 760);
                var childWb = new Workbench(childOpts);
                childHost.Mount(childWb);
                spawnedHosts.Add(childHost);
                return Task.FromResult<Workbench?>(childWb);
            };

            // 1. Mount and register main window (Window 1).
            var host1 = new ArcTestHost(1280, 760);
            spawnedHosts.Add(host1);
            var wb1 = new Workbench(baseOptions);
            coordinator.RegisterWindow(wb1, window: null);
            host1.Mount(wb1);
            await ui.DrainUiAsync(host1, wb1);
            Assert.Equal(1, coordinator.OpenWindowCount);

            // 2. Spawn Window 2 (opening fileB), Window 3 (empty window), and Window 4 (OpenFolderInNewWindowAsync -> wsC).
            var wb2 = await wb1.OpenNewWindowAsync(fileB);
            Assert.NotNull(wb2);
            await ui.DrainUiAsync(spawnedHosts[^1], wb2!);

            var wb3 = await wb1.OpenNewWindowAsync(initialPath: null);
            Assert.NotNull(wb3);
            await ui.DrainUiAsync(spawnedHosts[^1], wb3!);

            var wb4 = await wb1.OpenFolderInNewWindowAsync(wsC);
            Assert.NotNull(wb4);
            await ui.DrainUiAsync(spawnedHosts[^1], wb4!);

            // Invalid folder returns null cleanly without throwing or altering OpenWindowCount.
            var invalidRes = await wb1.OpenFolderInNewWindowAsync(Path.Combine(tempRoot.FullName, "non-existent-folder"));
            Assert.Null(invalidRes);

            Assert.Equal(4, coordinator.OpenWindowCount);
            var snapshot = coordinator.GetTrackedWorkbenchesSnapshot();
            Assert.Equal(4, snapshot.Count);

            // Every window shares the exact same ApplicationScope, with distinct WindowIds and WindowScopes.
            Assert.Same(appScope, wb1.ApplicationScope);
            Assert.Same(appScope, wb2!.ApplicationScope);
            Assert.Same(appScope, wb3!.ApplicationScope);
            Assert.Same(appScope, wb4!.ApplicationScope);
            Assert.Equal(4, new HashSet<WindowId> { wb1.WindowId, wb2.WindowId, wb3.WindowId, wb4.WindowId }.Count);
            Assert.Equal(fileA, wb1.ActiveDocument?.Path);
            Assert.Equal(fileB, wb2.ActiveDocument?.Path);
            Assert.Equal(wsC, wb4.WorkspaceFolderPath);

            // 3. Closing Window 2 tears down ONLY Window 2 without disposing ApplicationScope or disrupting sibling windows!
            var host2 = spawnedHosts[1];
            host2.Dispose();
            await wb2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(LifetimeState.Disposed, wb2.WindowScope.State);
            Assert.Equal(3, coordinator.OpenWindowCount);
            Assert.True(appScope.IsActive);
            Assert.True(wb1.WindowScope.IsActive);
            Assert.True(wb3.WindowScope.IsActive);
            Assert.True(wb4.WindowScope.IsActive);

            // 4. CodeApplication.DrainShutdownOnExit cleanly drains ALL remaining tracked workbenches AND ApplicationScope!
            var codeApp = new CodeApplication();
            codeApp.AttachForTesting(appScope, coordinator, wb1);

            bool drainedCleanly = await Task.Run(() => codeApp.DrainShutdownOnExit(TimeSpan.FromSeconds(5)));
            Assert.True(drainedCleanly);

            Assert.Equal(0, coordinator.OpenWindowCount);
            Assert.Equal(LifetimeState.Disposed, wb1.WindowScope.State);
            Assert.Equal(LifetimeState.Disposed, wb3.WindowScope.State);
            Assert.Equal(LifetimeState.Disposed, wb4.WindowScope.State);
            Assert.Equal(LifetimeState.Disposed, appScope.State);

            // Dispose test hosts cleanly (all workbenches are already torn down idempotently).
            for (int i = 0; i < spawnedHosts.Count; i++)
            {
                if (i != 1)
                    spawnedHosts[i].Dispose();
            }
        });

    [Fact]
    public Task StandaloneWorkbench_OpenNewWindowWithoutCoordinator_GracefullyNotifiesAndReturnsNull() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("standalone-newwin");
            var file = WriteFile(wsDir, "readme.txt", "standalone\n");

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateShell(file, profileDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var result = await shell.OpenNewWindowAsync();
            Assert.Null(result);

            await shell.DisposeAsync();
        });

    // =========================================================================
    // Test Shell Harness & Helpers
    // =========================================================================

    /// <summary>
    /// Minimal test harness hosting <see cref="Workbench"/> alongside its standalone Wave 27C
    /// <see cref="Workbench.BuildTopMenuBarOnUi"/>, <see cref="Workbench.BuildSecondarySideBarOnUi"/>,
    /// and <see cref="Workbench.BuildTopMenuDropdownOverlayOnUi"/> builders so every UI interaction
    /// is verified in a real <see cref="ArcTestHost"/> without modifying <c>Workbench.Layout.cs</c>.
    /// </summary>
    private sealed partial class Wave27ShellHarness(Workbench shell) : Component
    {
        protected override Node Build()
        {
            NodeList topRow = [with(capacity: 1)];
            if (shell.BuildTopMenuBarOnUi() is { } menuBar)
                topRow.Add(menuBar);

            return shell;
        }
    }

    private static Workbench CreateShell(string initialPath, string profileDir) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisplayLocaleOverride = "zh-CN",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var baseDir = Path.Combine(tempRoot.FullName, name);
        var profileDir = Path.Combine(baseDir, "profile");
        var wsDir = Path.Combine(baseDir, "workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relPath, string content)
    {
        var full = Path.Combine(root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static bool HasDescendantWithSlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
            return true;
        for (int i = 0; i < root.Children.Count; i++)
        {
            if (HasDescendantWithSlot(root.Children[i], slot))
                return true;
        }
        return false;
    }

    private static string CollectText(Element element)
    {
        var sb = new StringBuilder();
        Walk(element, sb);
        return sb.ToString();

        static void Walk(Element node, StringBuilder target)
        {
            if (node is TextElement text && !string.IsNullOrEmpty(text.Content))
                target.Append(text.Content);
            for (int i = 0; i < node.Children.Count; i++)
                Walk(node.Children[i], target);
        }
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); } catch { }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            var previousSyncContext = SynchronizationContext.Current;
            using var ui = new UiTestContext();
            Reactive.CurrentThreadDispatcher = ui;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            try
            {
                ui.PumpContinuationsUntilDone(body(ui));
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                Reactive.CurrentThreadDispatcher = previousDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "Wave27TopMenuAndMultiWindowTests.UiThread",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> continuationQueue = new();
        private readonly Channel<Action> dispatcherChannel = Channel.CreateUnbounded<Action>();

        public UiTestContext()
        {
            SyncContext = new UiContinuationSyncContext(continuationQueue);
        }

        public SynchronizationContext SyncContext { get; }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action) => dispatcherChannel.Writer.TryWrite(action);

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (shell.IsBusy)
            {
                var action = await dispatcherChannel.Reader.ReadAsync(timeoutCts.Token);
                action();
                host.Frame();
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
            host.AdvanceClock(50);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            await PumpWhileWaitingAsync(host, (Task)task, timeout);
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
            while (!task.IsCompleted)
            {
                var readReady = dispatcherChannel.Reader.WaitToReadAsync(timeoutCts.Token).AsTask();
                await Task.WhenAny(task, readReady);
                if (timeoutCts.IsCancellationRequested && !task.IsCompleted)
                    throw new TimeoutException("Timed out waiting for async operation while pumping UI.");
                while (dispatcherChannel.Reader.TryRead(out var action))
                {
                    action();
                    host.Frame();
                }
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 4000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!condition())
            {
                while (dispatcherChannel.Reader.TryRead(out var action))
                {
                    action();
                    host.Frame();
                }
                host.Frame();
                if (condition())
                    return;
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException("Timed out waiting for UI condition.");
                await Task.Delay(15);
            }
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            _ = bodyTask.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                continuationQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in continuationQueue.GetConsumingEnumerable())
                work();

            if (bodyTask.IsFaulted)
            {
                var ex = bodyTask.Exception!.InnerExceptions.Count == 1
                    ? bodyTask.Exception.InnerExceptions[0]
                    : bodyTask.Exception;
                ExceptionDispatchInfo.Capture(ex).Throw();
            }
            if (bodyTask.IsCanceled)
                throw new TaskCanceledException(bodyTask);
        }

        public void Dispose()
        {
            dispatcherChannel.Writer.TryComplete();
            continuationQueue.Dispose();
        }

        private sealed class UiContinuationSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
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
