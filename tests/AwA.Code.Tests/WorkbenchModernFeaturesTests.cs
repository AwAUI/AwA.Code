using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Localization;
using AwA.Code.Core.Updates;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchModernFeaturesTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p10-modern-");

    [Fact]
    public Task Overlays_AlwaysMountInTheWorkbenchPortal_SoOpeningAWebviewCannotReparentThem() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            // The portal host used to be chosen by webview count, so the first webview opening (or the
            // last closing) moved open overlays between parents and remounted them, dropping typed input.
            var (profileDir, wsDir) = CreateWorkspace("overlay-portal");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenCommandPaletteOnUi();
            await ui.DrainUiAsync(host, shell);
            host.TypeText("Configure");
            host.Frame();
            var search = host.FindBySlot("command-palette-search")!;

            static bool InPortal(AwAUI.UI.Element element)
            {
                for (var e = element.Parent; e is not null; e = e.Parent)
                    if (e.Tag == AwAUI.UI.OverlayRoot.LayerTag) return true;
                return false;
            }
            Assert.True(InPortal(search), "Without any webview, overlays must already live in the stable portal.");

            // An unrelated re-render keeps the very same mounted element (no remount).
            shell.SetTransientPreviewColorThemeOnUi("Default Light Modern");
            await ui.DrainUiAsync(host, shell);
            Assert.Same(search, host.FindBySlot("command-palette-search"));
        });

    [Fact]
    public Task DisplayLanguage_ExplorerSettingsAndPaletteShareLocale_AndSelectionAppliesOnNextLaunch() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("display-language");
            UiLocalePreferenceStore.Write(profileDir, "en");
            WriteFile(wsDir, "sample.txt", "example");
            using (var host = new ArcTestHost(1360, 840))
            {
                var shell = CreateWorkbench(profileDir, wsDir, displayLocale: null);
                host.Mount(shell);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal("en", shell.DisplayLocale.EffectiveLanguage);
                Assert.Equal("New File", host.FindBySlot("explorer-new-file")!.GetAttribute("aria-label"));
                Assert.Contains("Editor font size in pixels.", shell.GetVisibleSettings("font size")
                    .Single(item => item.Key == "editor.fontSize").Description, StringComparison.Ordinal);
                shell.OpenCommandPaletteOnUi();
                await ui.DrainUiAsync(host, shell);
                var configure = Assert.Single(host.FindAll(e => e.GetAttribute("data-command-id") == Workbench.ConfigureLocaleCommand));
                Assert.Contains("Configure Display Language", CollectText(configure), StringComparison.Ordinal);
                host.Click(configure);
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == 3);
                host.KeyDown(host.Focused, PhysicalKey.Escape);
                await ui.WaitUntilAsync(host, () => host.FindBySlot("quickpick") is null);
                Assert.Equal("en", UiLocalePreferenceStore.Read(profileDir).Selection);

                shell.OpenSettingsOnUi();
                await ui.DrainUiAsync(host, shell);
                Assert.Equal("Settings", host.FindBySlot("settings-modal")!.GetAttribute("aria-label"));
                host.Click(Assert.Single(host.FindAllBySlot("settings-display-language")));
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == 3);
                host.Click(Assert.Single(host.FindAll(e => e.GetAttribute("data-slot") == "quickpick-item" && e.GetAttribute("data-handle") == "2")));
                await ui.WaitUntilAsync(host, () => UiLocalePreferenceStore.Read(profileDir).Selection == "zh-CN");
                Assert.Equal("en", shell.DisplayLocale.EffectiveLanguage);
                Assert.Equal("Settings", host.FindBySlot("settings-modal")!.GetAttribute("aria-label"));
            }

            using (var host = new ArcTestHost(1360, 840))
            {
                var shell = CreateWorkbench(profileDir, wsDir, displayLocale: null);
                host.Mount(shell);
                await ui.DrainUiAsync(host, shell);
                Assert.Equal("zh-CN", shell.DisplayLocale.EffectiveLanguage);
                Assert.Equal("新建文件", host.FindBySlot("explorer-new-file")!.GetAttribute("aria-label"));
                shell.OpenCommandPaletteOnUi();
                await ui.DrainUiAsync(host, shell);
                host.TypeText("Configure Display Language");
                host.Frame();
                var configure = Assert.Single(host.FindAll(e => e.GetAttribute("data-command-id") == Workbench.ConfigureLocaleCommand));
                Assert.Contains("配置显示语言", CollectText(configure), StringComparison.Ordinal);
            }
        });

    [Fact]
    public Task ManageGearMenu_ToggleSubmenusPersistThemeAndDensity_EscapeDismissAndOpenSettingsModal() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var previousTheme = ArcThemeManager.Peek();
            var (profileDir, wsDir) = CreateWorkspace("manage-menu");
            var csFile = WriteFile(wsDir, "Program.cs", "public class Program { public static void Main() {} }\n");

            try
            {
                await using var stubUpdateService = new AppUpdateService(
                    profileDir,
                    client: new GitHubReleaseUpdateClient(
                        new StubUpToDateHttpHandler(),
                        disposeHandler: true));
                using var host = new ArcTestHost(1360, 840);
                var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile, updateService: stubUpdateService);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                await ui.DrainUiAsync(host, shell);

                Assert.False(shell.IsManageMenuOpen);
                Assert.Empty(host.FindAllBySlot("manage-menu"));

                // 1. Click bottom-left Manage Gear button -> opens Manage Gear popover menu (#图1).
                var gearBtn = Assert.Single(host.FindAllBySlot("activity-manage"));
                Assert.Equal("管理", gearBtn.GetAttribute("aria-label"));
                host.Click(gearBtn);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.IsManageMenuOpen);
                var menu = Assert.Single(host.FindAllBySlot("manage-menu"));
                var menuText = CollectText(menu);
                Assert.Contains("命令面板...", menuText);
                Assert.Contains("配置文件", menuText);
                Assert.Contains("设置", menuText);
                Assert.Contains("扩展", menuText);
                Assert.Contains("键盘快捷方式", menuText);
                Assert.Contains("代码片段", menuText);
                Assert.Contains("任务", menuText);
                Assert.Contains("主题", menuText);
                Assert.Contains("布局密度", menuText);
                Assert.Contains("备份和同步设置...", menuText);
                Assert.Contains("检查更新...", menuText);

                // 2. Open Theme submenu -> switch to Default Light Modern -> persists to settings.json & updates root + editor live!
                var themeRow = host.FindAll(e =>
                    e.GetAttribute("data-slot") == "manage-menu-item" &&
                    e.GetAttribute("data-action-id") == "theme").Single();
                host.Click(themeRow);
                await ui.DrainUiAsync(host, shell);

                var themeSubmenu = Assert.Single(host.FindAllBySlot("manage-submenu"));
                Assert.Equal("theme", themeSubmenu.GetAttribute("data-submenu-id"));
                var darkModernOpt = host.FindAll(e =>
                    e.GetAttribute("data-slot") == "manage-submenu-item" &&
                    e.GetAttribute("data-value") == "Default Dark Modern").Single();
                Assert.Equal("true", darkModernOpt.GetAttribute("data-selected"));

                var lightModernOpt = host.FindAll(e =>
                    e.GetAttribute("data-slot") == "manage-submenu-item" &&
                    e.GetAttribute("data-value") == "Default Light Modern").Single();
                host.Click(lightModernOpt);
                await ui.WaitUntilAsync(host, () => shell.CurrentColorThemeId == "Default Light Modern");
                await ui.DrainUiAsync(host, shell);

                Assert.False(shell.IsManageMenuOpen);
                var wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-theme-light-modern", wbRoot.Classes);
                Assert.NotNull(shell.ActiveEditor);
                Assert.False(shell.ActiveEditor!.UseVsCodeDarkModernPalette);

                var userSettingsPath = Path.Combine(profileDir, "settings.json");
                Assert.True(File.Exists(userSettingsPath));
                using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(userSettingsPath)))
                {
                    Assert.Equal("Default Light Modern", doc.RootElement.GetProperty("workbench.colorTheme").GetString());
                }

                // Switch back to Default Dark Modern via Manage Menu.
                host.Click(Assert.Single(host.FindAllBySlot("activity-manage")));
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-menu-item" && e.GetAttribute("data-action-id") == "theme").Single());
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-submenu-item" && e.GetAttribute("data-value") == "Default Dark Modern").Single());
                await ui.WaitUntilAsync(host, () => shell.CurrentColorThemeId == "Default Dark Modern");
                await ui.DrainUiAsync(host, shell);

                wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-theme-dark-modern", wbRoot.Classes);
                Assert.True(shell.ActiveEditor!.UseVsCodeDarkModernPalette);

                // 3. Open Layout Density submenu -> switch to comfortable, then compact -> persists & applies live classes!
                host.Click(Assert.Single(host.FindAllBySlot("activity-manage")));
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-menu-item" && e.GetAttribute("data-action-id") == "density").Single());
                await ui.DrainUiAsync(host, shell);

                Assert.Equal("density", Assert.Single(host.FindAllBySlot("manage-submenu")).GetAttribute("data-submenu-id"));
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-submenu-item" && e.GetAttribute("data-value") == "comfortable").Single());
                await ui.WaitUntilAsync(host, () => shell.CurrentLayoutDensity == "comfortable");
                await ui.DrainUiAsync(host, shell);

                wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-density-comfortable", wbRoot.Classes);

                host.Click(Assert.Single(host.FindAllBySlot("activity-manage")));
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-menu-item" && e.GetAttribute("data-action-id") == "density").Single());
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-submenu-item" && e.GetAttribute("data-value") == "compact").Single());
                await ui.WaitUntilAsync(host, () => shell.CurrentLayoutDensity == "compact");
                await ui.DrainUiAsync(host, shell);

                wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-density-compact", wbRoot.Classes);

                // 4. Press Escape while Manage Menu is open -> dismisses cleanly.
                host.Click(Assert.Single(host.FindAllBySlot("activity-manage")));
                await ui.DrainUiAsync(host, shell);
                Assert.True(shell.IsManageMenuOpen);
                host.KeyDown(Assert.Single(host.FindAllBySlot("manage-menu")), PhysicalKey.Escape);
                await ui.DrainUiAsync(host, shell);
                Assert.False(shell.IsManageMenuOpen);
                Assert.Empty(host.FindAllBySlot("manage-menu"));

                // 5. Clicking "检查更新..." posts bottom-right version notification toast with "打开设置" button.
                shell.ClearAllNotificationsOnUi();
                await ui.DrainUiAsync(host, shell);
                host.Click(Assert.Single(host.FindAllBySlot("activity-manage")));
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-menu-item" && e.GetAttribute("data-action-id") == "check-updates").Single());
                await ui.WaitUntilAsync(host, () => host.FindAllBySlot("notification-toast").Count == 1);
                await ui.DrainUiAsync(host, shell);

                var updateToast = Assert.Single(host.FindAllBySlot("notification-toast"));
                Assert.Contains("VS Code 1.150.0", CollectText(updateToast));

                // 6. Clicking "设置" inside Manage Menu closes menu & opens Floating Settings Modal (#图2).
                host.Click(Assert.Single(host.FindAllBySlot("activity-manage")));
                await ui.DrainUiAsync(host, shell);
                host.Click(host.FindAll(e => e.GetAttribute("data-slot") == "manage-menu-item" && e.GetAttribute("data-action-id") == "settings").Single());
                await ui.DrainUiAsync(host, shell);

                Assert.False(shell.IsManageMenuOpen);
                Assert.True(shell.SettingsModalOpenState.Peek());
                Assert.Single(host.FindAllBySlot("settings-modal"));

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                ArcThemeManager.Apply(previousTheme);
            }
        });

    [Fact]
    public Task ManageGearMenu_UsesEnglishLabelsAndSubmenusInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("manage-menu-english");
            var sampleFile = WriteFile(wsDir, "Sample.txt", "Hello\n");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: sampleFile, displayLocale: "en");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var shellText = CollectText(host.Root.RootElement);
            Assert.Contains("Ln 1, Col 1", shellText, StringComparison.Ordinal);
            Assert.Contains("Spaces: 4", shellText, StringComparison.Ordinal);
            Assert.Contains("Plain Text", shellText, StringComparison.Ordinal);
            Assert.DoesNotContain("行 1", shellText, StringComparison.Ordinal);
            Assert.DoesNotContain("大纲", shellText, StringComparison.Ordinal);
            Assert.DoesNotContain("时间线", shellText, StringComparison.Ordinal);

            shell.OpenManageMenuOnUi();
            await ui.DrainUiAsync(host, shell);
            var menu = Assert.Single(host.FindAllBySlot("manage-menu"));
            var menuText = CollectText(menu);
            Assert.Contains("Keyboard Shortcuts", menuText, StringComparison.Ordinal);
            Assert.Contains("Layout Density", menuText, StringComparison.Ordinal);
            Assert.DoesNotContain("键盘快捷方式", menuText, StringComparison.Ordinal);
            Assert.DoesNotContain("布局密度", menuText, StringComparison.Ordinal);

            shell.SetManageMenuActiveSubmenuOnUi("theme");
            await ui.DrainUiAsync(host, shell);
            var picker = Assert.Single(host.FindAll(e =>
                e.GetAttribute("data-slot") == "manage-submenu-item" &&
                e.GetAttribute("data-value") == "__picker__"));
            Assert.Equal("Color Theme (Live Preview)...", picker.GetAttribute("aria-label"));

            shell.SetManageMenuActiveSubmenuOnUi("density");
            await ui.DrainUiAsync(host, shell);
            var densityText = CollectText(Assert.Single(host.FindAllBySlot("manage-submenu")));
            Assert.Contains("Compact", densityText, StringComparison.Ordinal);
            Assert.Contains("Default", densityText, StringComparison.Ordinal);
            Assert.Contains("Comfortable", densityText, StringComparison.Ordinal);
            Assert.DoesNotContain("紧凑", densityText, StringComparison.Ordinal);
            Assert.DoesNotContain("舒适", densityText, StringComparison.Ordinal);
        });

    [Fact]
    public Task RemainingWorkbenchChrome_UsesEnglishInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("remaining-english-chrome");
            var sampleFile = WriteFile(wsDir, "Sample.cs", "class Sample { }\n");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: sampleFile, displayLocale: "en");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.OpenCommandPaletteOnUi();
            await ui.DrainUiAsync(host, shell);
            var quickOpen = Assert.Single(host.FindAllBySlot("quickopen-overlay"));
            Assert.Equal("Search commands or command IDs", Assert.Single(host.FindAllBySlot("quickopen-input")).GetAttribute("placeholder"));
            Assert.DoesNotContain("搜索命令", CollectText(quickOpen), StringComparison.Ordinal);
            host.KeyDown(host.Focused, PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);

            shell.ShowNotificationOnUi(NotificationSeverity.Info, "Localization regression", source: "Tests");
            shell.ToggleNotificationDrawerOnUi();
            await ui.DrainUiAsync(host, shell);
            var drawer = Assert.Single(host.FindAllBySlot("notification-drawer"));
            Assert.Contains("Clear All", CollectText(drawer), StringComparison.Ordinal);
            Assert.DoesNotContain("全部清除", CollectText(drawer), StringComparison.Ordinal);

            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);
            var problemsText = CollectText(Assert.Single(host.FindAllBySlot("problems-panel")));
            Assert.Contains("Filter problems", problemsText, StringComparison.Ordinal);
            Assert.Contains("No problems", problemsText, StringComparison.Ordinal);
            Assert.DoesNotContain("筛选问题", problemsText, StringComparison.Ordinal);

            shell.OpenKeybindingsEditorTabOnUi();
            await ui.DrainUiAsync(host, shell);
            var keybindingsText = CollectText(Assert.Single(host.FindAllBySlot("keybindings-editor")));
            Assert.Contains("Command", keybindingsText, StringComparison.Ordinal);
            Assert.Contains("Keybinding", keybindingsText, StringComparison.Ordinal);
            Assert.DoesNotContain("键绑定", keybindingsText, StringComparison.Ordinal);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);
            var terminalText = CollectText(Assert.Single(host.FindAllBySlot("terminal-panel")));
            Assert.Contains("New Terminal", terminalText, StringComparison.Ordinal);
            Assert.DoesNotContain("新建终端", terminalText, StringComparison.Ordinal);
        });

    [Fact]
    public Task SettingsOpenModes_CommandShortcutModalPopOutEditorTab_AndCliOverlayViews_WorkCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("settings-modes");
            var csFile = WriteFile(wsDir, "App.cs", "class App {}\n");

            // 1. Default modal mode: Cmd/Ctrl+, opens Floating Settings Modal; pop-out opens Settings Editor Tab.
            using (var host = new ArcTestHost(1360, 840))
            {
                var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                await ui.DrainUiAsync(host, shell);

                var openRes = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.DispatchCommandAsync("workbench.action.openSettings", CommandOrigin.Keybinding).AsTask());
                Assert.True(openRes.Succeeded);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.SettingsModalOpenState.Peek());
                Assert.Single(host.FindAllBySlot("settings-modal"));

                // Pop out modal into full editor tab with tab bar header.
                host.Click(Assert.Single(host.FindAllBySlot("settings-modal-popout")));
                await ui.DrainUiAsync(host, shell);

                Assert.False(shell.SettingsModalOpenState.Peek());
                Assert.True(shell.SettingsEditorTabOpenState.Peek());
                Assert.Empty(host.FindAllBySlot("settings-modal"));
                Assert.Single(host.FindAllBySlot("settings-editor-tab-host"));
                Assert.Single(host.FindAllBySlot("settings-editor-tab"));
                Assert.Single(host.FindAllBySlot("settings-editor-page"));

                // Closing via tab header close button returns cleanly to code editor.
                host.Click(Assert.Single(host.FindAllBySlot("settings-editor-tab-close")));
                await ui.DrainUiAsync(host, shell);
                Assert.False(shell.SettingsEditorTabOpenState.Peek());
                Assert.Empty(host.FindAllBySlot("settings-editor-tab-host"));

                // Switch workbench.settings.openMode -> "tab" -> workbench.action.openSettings2 opens Editor Tab directly.
                var modeWrite = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.UpdateSettingValueAsync("workbench.settings.openMode", "tab", SettingsScope.User));
                Assert.True(modeWrite.Succeeded, modeWrite.ErrorMessage);
                await ui.DrainUiAsync(host, shell);

                var open2Res = await ui.PumpWhileWaitingAsync(
                    host,
                    shell.DispatchCommandAsync("workbench.action.openSettings2", CommandOrigin.Palette).AsTask());
                Assert.True(open2Res.Succeeded);
                await ui.DrainUiAsync(host, shell);
                Assert.True(shell.SettingsEditorTabOpenState.Peek());
                Assert.Single(host.FindAllBySlot("settings-editor-tab-host"));

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // 2. CLI --view settings-modal opens Settings Modal automatically on mount.
            using (var host = new ArcTestHost(1360, 840))
            {
                var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile, initialSidebarView: "settings-modal");
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.SettingsModalOpenState.Peek());
                Assert.Single(host.FindAllBySlot("settings-modal"));

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            // 3. CLI --view manage-menu opens Manage Gear Popover Menu automatically on mount.
            using (var host = new ArcTestHost(1360, 840))
            {
                var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile, initialSidebarView: "manage-menu");
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                await ui.DrainUiAsync(host, shell);

                Assert.True(shell.IsManageMenuOpen);
                Assert.Single(host.FindAllBySlot("manage-menu"));

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        });

    [Fact]
    public Task NotificationCenter_ToastsActionsDismissStatusBarBellDrawerAndBackupBridge_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("notifications");
            var csFile = WriteFile(wsDir, "Main.cs", "class Main {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // Initially no active toasts and bell has zero unread.
            Assert.Empty(host.FindAllBySlot("notification-toast"));
            var bell = Assert.Single(host.FindAllBySlot("status-notification-bell"));
            Assert.Equal("0", bell.GetAttribute("data-unread"));

            // 1. Push toast matching #图3 with primary ("安装") and secondary ("显示建议") actions.
            bool primaryInvoked = false;
            bool secondaryInvoked = false;
            var toastItem = shell.ShowNotificationOnUi(
                NotificationSeverity.Info,
                "你的系统上安装了 Docker。是否要为其安装推荐的 Dev Containers 扩展?",
                source: "扩展推荐",
                actions:
                [
                    new WorkbenchNotificationAction("安装", IsPrimary: true, OnInvoke: () => primaryInvoked = true),
                    new WorkbenchNotificationAction("显示建议", IsPrimary: false, OnInvoke: () => secondaryInvoked = true),
                ]);
            await ui.DrainUiAsync(host, shell);

            var toastEl = Assert.Single(host.FindAllBySlot("notification-toast"));
            Assert.Equal(toastItem.Id, toastEl.GetAttribute("data-notification-id"));
            Assert.Equal("info", toastEl.GetAttribute("data-severity"));
            Assert.Contains("Docker", CollectText(toastEl));
            Assert.Single(host.FindAllBySlot("status-notification-dot"));

            var actionBtns = host.FindAllBySlot("notification-action-btn");
            Assert.Equal(2, actionBtns.Count);
            Assert.Equal("true", actionBtns[0].GetAttribute("data-primary"));
            Assert.Equal("false", actionBtns[1].GetAttribute("data-primary"));

            // Clicking primary action invokes callback and dismisses toast!
            host.Click(actionBtns[0]);
            await ui.DrainUiAsync(host, shell);
            Assert.True(primaryInvoked);
            Assert.False(secondaryInvoked);
            Assert.Empty(host.FindAllBySlot("notification-toast"));

            // 2. Push warning toast and dismiss via close button (×).
            var warnItem = shell.ShowNotificationOnUi(
                NotificationSeverity.Warning,
                "工作区存在未保存的更改。",
                source: "工作台");
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("notification-toast"));

            var closeBtn = host.FindAll(e =>
                e.GetAttribute("data-slot") == "notification-dismiss-btn" &&
                e.GetAttribute("data-notification-id") == warnItem.Id).Single();
            host.Click(closeBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("notification-toast"));

            // 3. Click Status Bar Bell -> opens Notification History Drawer showing both items; "全部清除" clears history!
            host.Click(Assert.Single(host.FindAllBySlot("status-notification-bell")));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsNotificationDrawerOpen);
            var drawerEl = Assert.Single(host.FindAllBySlot("notification-drawer"));
            var drawerListEl = Assert.Single(host.FindAllBySlot("notification-drawer-list"));
            var drawerItems = host.FindAllBySlot("notification-drawer-item");
            Assert.Equal(2, drawerItems.Count);
            Assert.Equal(0, shell.UnreadNotificationCount);

            var drawerRect = drawerEl.GetBoundingClientRect();
            var listRect = drawerListEl.GetBoundingClientRect();
            Assert.True(drawerRect.Height >= 140f && drawerRect.Height <= 460f,
                $"Expected notification drawer to expand for 2 items (140..460px), got {drawerRect.Height:F1}px.");
            Assert.True(listRect.Height >= 100f,
                $"Expected notification drawer body not to collapse, got {listRect.Height:F1}px.");
            foreach (var itemEl in drawerItems)
            {
                var itemRect = itemEl.GetBoundingClientRect();
                Assert.True(itemRect.Height >= 50f,
                    $"Expected notification drawer item to render full height, got {itemRect.Height:F1}px.");
            }

            // Overflowing list (8 items) caps cleanly at drawer max-height without squishing individual cards.
            for (int i = 0; i < 6; i++)
                shell.ShowNotificationOnUi(NotificationSeverity.Info, $"批处理通知 #{i + 1}", source: "测试");
            await ui.DrainUiAsync(host, shell);
            var overflowDrawerRect = Assert.Single(host.FindAllBySlot("notification-drawer")).GetBoundingClientRect();
            var overflowListRect = Assert.Single(host.FindAllBySlot("notification-drawer-list")).GetBoundingClientRect();
            Assert.True(overflowDrawerRect.Height <= 461f,
                $"Expected overflowing notification drawer to cap at 460px, got {overflowDrawerRect.Height:F1}px.");
            Assert.True(overflowListRect.Height is >= 380f and <= 425f,
                $"Expected overflowing notification drawer list height in 380..425px, got {overflowListRect.Height:F1}px.");
            foreach (var itemEl in host.FindAllBySlot("notification-drawer-item"))
            {
                var itemRect = itemEl.GetBoundingClientRect();
                Assert.True(itemRect.Height >= 45f,
                    $"Expected overflowing notification item not to squish, got {itemRect.Height:F1}px.");
            }

            host.Click(Assert.Single(host.FindAllBySlot("notification-drawer-clear")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(shell.Notifications);
            var emptyEl = Assert.Single(host.FindAllBySlot("notification-drawer-empty"));
            Assert.True(emptyEl.GetBoundingClientRect().Height >= 30f,
                $"Expected empty notification drawer placeholder to be visible, got {emptyEl.GetBoundingClientRect().Height:F1}px.");

            // Close drawer via Bell toggle.
            host.Click(Assert.Single(host.FindAllBySlot("status-notification-bell")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsNotificationDrawerOpen);

            // 4. Settings backup automatically bridges through NotifySettingsEventOnUi -> posts a toast!
            var backupRes = await ui.PumpWhileWaitingAsync(host, shell.ExportSettingsBackupAsync());
            Assert.True(backupRes.Succeeded, backupRes.ErrorMessage);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("notification-toast").Count >= 1);
            await ui.DrainUiAsync(host, shell);

            var backupToast = Assert.Single(host.FindAllBySlot("notification-toast"));
            Assert.Contains("备份", CollectText(backupToast));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task LiveEditorAndShellSettings_PropagateImmediatelyToOpenCodeEditorAndRootClasses() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var previousTheme = ArcThemeManager.Peek();
            var (profileDir, wsDir) = CreateWorkspace("live-editor-settings");
            var csFile = WriteFile(wsDir, "Sample.cs", "namespace Demo;\npublic class Sample { public int Value => 42; }\n");

            try
            {
                await using var stubUpdateService = new AppUpdateService(
                    profileDir,
                    client: new GitHubReleaseUpdateClient(
                        new StubUpToDateHttpHandler(),
                        disposeHandler: true));
                using var host = new ArcTestHost(1360, 840);
                var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile, updateService: stubUpdateService);
                host.Mount(shell);
                await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
                await ui.DrainUiAsync(host, shell);

                var editor = shell.ActiveEditor;
                Assert.NotNull(editor);

                // Defaults on CodeEditor match VS Code 1.150.0 defaults.
                Assert.Equal(1, editor!.MinimapScale);
                Assert.Equal("always", editor.MinimapShowSlider);
                Assert.Equal(120, editor.MinimapMaxColumn);
                Assert.True(editor.MinimapRenderCharacters);
                Assert.True(editor.StickyScroll);
                Assert.Equal(5, editor.StickyScrollMaxLineCount);
                Assert.True(editor.ShowCodeLens);
                Assert.Equal("line", editor.CursorStyle);
                Assert.Equal("blink", editor.CursorBlinking);
                Assert.Equal("selection", editor.RenderWhitespace);
                Assert.True(editor.SmoothScrolling);

                // Update ALL new editor settings live -> propagate immediately to mounted CodeEditor!
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.minimap.scale", 3, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.minimap.showSlider", "mouseover", SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.minimap.maxColumn", 80, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.minimap.renderCharacters", false, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.stickyScroll.maxLineCount", 9, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.codeLens", false, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.cursorStyle", "block", SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.cursorBlinking", "solid", SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.renderWhitespace", "all", SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.smoothScrolling", false, SettingsScope.User))).Succeeded);
                await ui.DrainUiAsync(host, shell);

                Assert.Equal(3, editor.MinimapScale);
                Assert.Equal("mouseover", editor.MinimapShowSlider);
                Assert.Equal(80, editor.MinimapMaxColumn);
                Assert.False(editor.MinimapRenderCharacters);
                Assert.Equal(9, editor.StickyScrollMaxLineCount);
                Assert.False(editor.ShowCodeLens);
                Assert.Equal("block", editor.CursorStyle);
                Assert.Equal("solid", editor.CursorBlinking);
                Assert.Equal("all", editor.RenderWhitespace);
                Assert.False(editor.SmoothScrolling);

                // Shell visibility & motion settings: breadcrumbs.enabled, workbench.statusBar.visible, awacode.motion.level, color themes.
                Assert.Single(host.FindAllBySlot("editor-breadcrumbs"));
                Assert.Single(host.FindAllBySlot("workbench-status-bar"));

                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("breadcrumbs.enabled", false, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.statusBar.visible", false, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("awacode.motion.level", "reduced", SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.colorTheme", "Default High Contrast", SettingsScope.User))).Succeeded);
                await ui.DrainUiAsync(host, shell);

                Assert.Empty(host.FindAllBySlot("editor-breadcrumbs"));
                Assert.Empty(host.FindAllBySlot("workbench-status-bar"));
                var wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-motion-reduced", wbRoot.Classes);
                Assert.Contains("wb-theme-hc-dark", wbRoot.Classes);

                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("awacode.motion.level", "off", SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("breadcrumbs.enabled", true, SettingsScope.User))).Succeeded);
                Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("workbench.statusBar.visible", true, SettingsScope.User))).Succeeded);
                await ui.DrainUiAsync(host, shell);

                wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
                Assert.Contains("wb-motion-off", wbRoot.Classes);
                Assert.Single(host.FindAllBySlot("editor-breadcrumbs"));
                Assert.Single(host.FindAllBySlot("workbench-status-bar"));

                Assert.Empty(host.Diagnostics);
                host.Dispose();
                await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                ArcThemeManager.Apply(previousTheme);
            }
        });

    [Fact]
    public Task WorkspaceReferenceCodeLensAnalyzer_EmitsChineseReferenceCountsForCSharpTypeScriptPython_AndCommandPopulatesReferencesPanel() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("codelens-refs");

            var csMain = WriteFile(wsDir, "GalleryModules.cs", string.Join('\n',
            [
                "namespace Demo;",
                "public interface IGalleryAssemblyLoader",
                "{",
                "    Task<bool> LoadAsync(string name);",
                "}",
                "public static class GalleryModules",
                "{",
                "    public const string SpecialAssembly = \"AwA.Arc.Special\";",
                "    public static Task<bool> Boot(IGalleryAssemblyLoader loader) => loader.LoadAsync(SpecialAssembly);",
                "}",
            ]) + "\n");

            WriteFile(wsDir, "Consumer.cs", string.Join('\n',
            [
                "namespace Demo;",
                "public sealed class Consumer",
                "{",
                "    public Task<bool> Run(IGalleryAssemblyLoader loader) => GalleryModules.Boot(loader);",
                "    public string Name => GalleryModules.SpecialAssembly;",
                "}",
            ]) + "\n");

            var tsFile = WriteFile(wsDir, "service.ts", string.Join('\n',
            [
                "export interface AuthToken { value: string; }",
                "export function createToken(raw: string): AuthToken {",
                "    return { value: raw };",
                "}",
                "export const defaultToken = createToken('abc');",
            ]) + "\n");

            var pyFile = WriteFile(wsDir, "worker.py", string.Join('\n',
            [
                "class JobRunner:",
                "    def run(self):",
                "        return 1",
                "",
                "def start_job():",
                "    runner = JobRunner()",
                "    return runner.run()",
                "",
                "result = start_job()",
            ]) + "\n");

            // 1. Verify accurate Chinese reference labels for C#, TypeScript, and Python.
            var csEntries = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
                await File.ReadAllTextAsync(csMain),
                new Uri(Path.GetFullPath(csMain)),
                "csharp",
                wsDir,
                openDocumentsByRealPath: null,
                CancellationToken.None);

            var loaderEntry = Assert.Single(csEntries, static e => e.Declaration.SymbolName == "IGalleryAssemblyLoader");
            Assert.Equal("2 个引用", loaderEntry.Label);
            var loadAsyncEntry = Assert.Single(csEntries, static e => e.Declaration.SymbolName == "LoadAsync");
            Assert.Equal("1 个引用", loadAsyncEntry.Label);
            var modulesEntry = Assert.Single(csEntries, static e => e.Declaration.SymbolName == "GalleryModules");
            Assert.Equal("2 个引用", modulesEntry.Label);
            var specialConstEntry = Assert.Single(csEntries, static e => e.Declaration.SymbolName == "SpecialAssembly");
            Assert.Equal("2 个引用", specialConstEntry.Label);

            var tsEntries = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
                await File.ReadAllTextAsync(tsFile),
                new Uri(Path.GetFullPath(tsFile)),
                "typescript",
                wsDir,
                openDocumentsByRealPath: null,
                CancellationToken.None);
            Assert.Equal("1 个引用", Assert.Single(tsEntries, static e => e.Declaration.SymbolName == "AuthToken").Label);
            Assert.Equal("1 个引用", Assert.Single(tsEntries, static e => e.Declaration.SymbolName == "createToken").Label);

            var pyEntries = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
                await File.ReadAllTextAsync(pyFile),
                new Uri(Path.GetFullPath(pyFile)),
                "python",
                wsDir,
                openDocumentsByRealPath: null,
                CancellationToken.None);
            Assert.Equal("1 个引用", Assert.Single(pyEntries, static e => e.Declaration.SymbolName == "JobRunner").Label);
            Assert.Equal("1 个引用", Assert.Single(pyEntries, static e => e.Declaration.SymbolName == "start_job").Label);

            // 2. Live WorkspaceReferenceCodeLensProvider wired onto mounted CodeEditors (C#, TS, Python)
            //    honors editor.codeLens = false/true and routes click commands to the bottom References panel!
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csMain);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var csEditor = shell.ActiveEditor!;
            await ui.PumpWhileWaitingAsync(host, csEditor.RefreshCodeLensesAsync());
            await ui.WaitUntilAsync(host, () => csEditor.CodeLensCount >= 4);

            var csVisibleLenses = csEditor.GetVisibleCodeLenses();
            Assert.Contains(csVisibleLenses, static l =>
                l.Command is { Id: WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId, Title: "2 个引用" } &&
                l.Range.StartLineNumber == 2); // IGalleryAssemblyLoader
            Assert.Contains(csVisibleLenses, static l =>
                l.Command is { Id: WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId, Title: "1 个引用" } &&
                l.Range.StartLineNumber == 4); // LoadAsync
            var modulesLens = Assert.Single(csVisibleLenses, static l => l.Range.StartLineNumber == 6);
            Assert.Equal("2 个引用", modulesLens.Command?.Title);
            Assert.Equal(WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId, modulesLens.Command?.Id);

            // Setting editor.codeLens = false hides live CodeLenses immediately; true restores them.
            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.codeLens", false, SettingsScope.User))).Succeeded);
            await ui.DrainUiAsync(host, shell);
            Assert.False(csEditor.ShowCodeLens);
            Assert.Equal(0, csEditor.CodeLensCount);
            Assert.Empty(csEditor.GetVisibleCodeLenses());

            Assert.True((await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.codeLens", true, SettingsScope.User))).Succeeded);
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, csEditor.RefreshCodeLensesAsync());
            await ui.WaitUntilAsync(host, () => csEditor.CodeLensCount >= 4);

            // Invoking the live CodeLens command via the editor's ExternalCommandHandler path populates References panel.
            Assert.NotNull(modulesLens.Command);
            var invoked = await ui.PumpWhileWaitingAsync(
                host,
                shell.ExecuteArcLanguageCommandFromEditorAsync(
                    new Uri(Path.GetFullPath(csMain)),
                    modulesLens.Command!));
            Assert.True(invoked);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsBottomPanelOpen);
            Assert.Equal(Workbench.ReferencesBottomPanelTabId, shell.ActiveBottomPanelTab);
            Assert.NotNull(shell.ActiveReferencesResult);
            Assert.Equal("GalleryModules", shell.ActiveReferencesResult!.SymbolLabel);
            Assert.True(shell.ActiveReferencesResult.TotalCount >= 3);

            // Opening TypeScript & Python files also attaches live reference CodeLenses.
            shell.OpenDocumentCore(tsFile);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null && !ReferenceEquals(shell.ActiveEditor, csEditor));
            var tsEditor = shell.ActiveEditor!;
            await ui.PumpWhileWaitingAsync(host, tsEditor.RefreshCodeLensesAsync());
            await ui.WaitUntilAsync(host, () => tsEditor.CodeLensCount >= 2);
            Assert.Contains(tsEditor.GetVisibleCodeLenses(), static l => l.Command?.Title == "1 个引用");

            shell.OpenDocumentCore(pyFile);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null && !ReferenceEquals(shell.ActiveEditor, tsEditor));
            var pyEditor = shell.ActiveEditor!;
            await ui.PumpWhileWaitingAsync(host, pyEditor.RefreshCodeLensesAsync());
            await ui.WaitUntilAsync(host, () => pyEditor.CodeLensCount >= 2);
            Assert.Contains(pyEditor.GetVisibleCodeLenses(), static l => l.Command?.Title == "1 个引用");

            // Switching to an unsupported language disposes the provider registration cleanly and clears lenses.
            Assert.NotNull(pyEditor.Document);
            pyEditor.Document!.SetLanguage("plaintext");
            await ui.DrainUiAsync(host, shell);
            await ui.PumpWhileWaitingAsync(host, pyEditor.RefreshCodeLensesAsync());
            await ui.WaitUntilAsync(host, () => pyEditor.CodeLensCount == 0);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // ---- Helpers ----

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var baseDir = Path.Combine(tempRoot.FullName, name);
        var profileDir = Path.Combine(baseDir, "profile");
        var wsDir = Path.Combine(baseDir, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(
        string profileDir,
        string workspaceDir,
        string? initialPath = null,
        string? initialSidebarView = null,
        AppUpdateService? updateService = null,
        string? displayLocale = "zh-CN")
    {
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            DisplayLocaleOverride = displayLocale,
            InitialSidebarView = initialSidebarView,
            DisableExtensionHost = true,
            IsWorkspaceTrusted = true,
            UpdateService = updateService,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });
    }

    private sealed class StubUpToDateHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = $"{{\"tag_name\":\"v{AppVersionInfo.Current.VersionString}\",\"name\":\"AwA Code\",\"body\":\"\",\"html_url\":\"https://github.com/AwAUI/AwA.Code/releases\",\"prerelease\":false,\"draft\":false,\"assets\":[]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        }
    }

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
            Name = "ModernFeaturesUiTestThread",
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

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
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
