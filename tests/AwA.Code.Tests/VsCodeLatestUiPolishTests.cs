using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core.Git;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class VsCodeLatestUiPolishTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p25-vscode1150-");

    [Fact]
    public Task ActivityBarPill_CutoutBadgeRing_AndMacTitleBarPolish_WorkAcrossThemes() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("activity-titlebar");
            var csFile = WriteFile(wsDir, "src/Program.cs", "Console.WriteLine(\"VS Code 1.150\");\n");

            var fakeGit = new StaticGitRepositoryService(
                wsDir,
                workingTree: [new GitFileChange("src/Program.cs", csFile, null, GitFileChangeKind.Modified, '.', 'M', IsStaged: false)],
                staged: [],
                untracked: []);

            using var host = new ArcTestHost(1360, 840);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = csFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                UseCustomWindowChrome = true,
                UseMacWindowControlsOverride = true,
                ShowResizeGripsOverride = false,
            });
            shell.ConfigureGitService(fakeGit);

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // 1. Title Bar: crisp 36px height, 24px pill command center, clean macOS traffic lights without chunky divider.
            var titleBar = Assert.Single(host.FindAllBySlot("workbench-titlebar"));
            Assert.InRange(titleBar.GetBoundingClientRect().Height, 35f, 37f);
            Assert.Single(host.FindAllBySlot("window-chrome-mac-controls"));
            Assert.Empty(host.FindAll(e => e.Classes.Contains("wb-title-divider")));

            var commandCenter = Assert.Single(host.FindAllBySlot("titlebar-quickopen"));
            Assert.InRange(commandCenter.GetBoundingClientRect().Height, 23f, 25f);

            // 2. Activity Bar: 36x36 rounded pill active indicator (no left vertical stripe) + cutout badge ring on SCM icon.
            Assert.Single(host.FindAllBySlot("activity-bar"));
            var filesItem = host.FindAllBySlot("activity-item")
                .Single(e => e.GetAttribute("data-activity-id") == "files");
            Assert.Contains("wb-selected", filesItem.Classes);
            Assert.Equal("true", filesItem.GetAttribute("data-selected"));
            Assert.Equal("true", filesItem.GetAttribute("aria-pressed"));
            var filesRect = filesItem.GetBoundingClientRect();
            Assert.InRange(filesRect.Width, 35f, 37f);
            Assert.InRange(filesRect.Height, 35f, 37f);

            var scmBadge = Assert.Single(host.FindAllBySlot("activity-scm-badge"));
            Assert.Equal("1", CollectText(scmBadge).Trim());

            // Click Search activity item -> active rounded pill moves cleanly.
            var searchItem = host.FindAllBySlot("activity-item")
                .Single(e => e.GetAttribute("data-activity-id") == "search");
            host.Click(searchItem);
            await ui.DrainUiAsync(host, shell);

            var searchItemAfter = host.FindAllBySlot("activity-item")
                .Single(e => e.GetAttribute("data-activity-id") == "search");
            var filesItemAfter = host.FindAllBySlot("activity-item")
                .Single(e => e.GetAttribute("data-activity-id") == "files");
            Assert.Contains("wb-selected", searchItemAfter.Classes);
            Assert.DoesNotContain("wb-selected", filesItemAfter.Classes);

            // Verify embedded Workbench.css carries exact VS Code 1.150 Activity Bar pill & cutout ring rules (no left stripe on .wb-activity/.wb-selected).
            var css = ReadEmbeddedWorkbenchCss().ReplaceLineEndings("\n");
            Assert.Contains("border-radius: 8px;", css, StringComparison.Ordinal);
            Assert.Contains("background: rgba(255, 255, 255, 0.09);", css, StringComparison.Ordinal);
            Assert.Contains("border: 1.5px solid var(--wb-activity);", css, StringComparison.Ordinal);
            Assert.Contains("font-variant-numeric: tabular-nums;", css, StringComparison.Ordinal);
            Assert.Contains("background: rgba(0, 0, 0, 0.08);", css, StringComparison.Ordinal);
            int selectedRuleStart = css.IndexOf(".wb-selected,\n.wb-activity.wb-selected {", StringComparison.Ordinal);
            Assert.True(selectedRuleStart >= 0, "Expected .wb-activity.wb-selected pill rule in Workbench.css.");
            int selectedRuleEnd = css.IndexOf('}', selectedRuleStart);
            var selectedRuleBlock = css[selectedRuleStart..selectedRuleEnd];
            Assert.DoesNotContain("border-left", selectedRuleBlock, StringComparison.Ordinal);

            // Switch live through Light Modern and High Contrast Dark with zero diagnostics.
            shell.ApplyLiveThemeOverrideOnUi("Default Light Modern");
            await ui.DrainUiAsync(host, shell);
            using (var lightBmp = host.RenderBitmap())
                Assert.True(lightBmp.Width > 0);

            shell.ApplyLiveThemeOverrideOnUi("Default High Contrast");
            await ui.DrainUiAsync(host, shell);
            using (var hcBmp = host.RenderBitmap())
                Assert.True(hcBmp.Width > 0);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Explorer_AggregatesFolderGitStatusDots_DimsBuildFolders_AndRendersIndentGuides() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("explorer-git-dim");
            var modifiedFile = WriteFile(wsDir, "src/App/Service.cs", "class Service {}\n");
            var untrackedInSrc = WriteFile(wsDir, "src/NewOnly/Fresh.cs", "class Fresh {}\n");
            var untrackedInDocs = WriteFile(wsDir, "docs/Notes.md", "# Draft\n");
            _ = WriteFile(wsDir, "clean/Plain.cs", "class Plain {}\n");
            _ = WriteFile(wsDir, "bin/Debug/app.dll", "binary");
            _ = WriteFile(wsDir, "obj/Debug/temp.cache", "cache");
            _ = WriteFile(wsDir, "node_modules/pkg/index.js", "module.exports = {};\n");

            var fakeGit = new StaticGitRepositoryService(
                wsDir,
                workingTree: [new GitFileChange("src/App/Service.cs", modifiedFile, null, GitFileChangeKind.Modified, '.', 'M', IsStaged: false)],
                staged: [],
                untracked:
                [
                    new GitFileChange("src/NewOnly/Fresh.cs", untrackedInSrc, null, GitFileChangeKind.Untracked, '?', '?', IsStaged: false),
                    new GitFileChange("docs/Notes.md", untrackedInDocs, null, GitFileChangeKind.Untracked, '?', '?', IsStaged: false),
                ]);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: wsDir);
            shell.ConfigureGitService(fakeGit);

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("explorer-folder-row").Count >= 6);
            await ui.PumpWhileWaitingAsync(host, shell.RefreshGitStatusAsync());
            await ui.DrainUiAsync(host, shell);

            // Preserve OPEN EDITORS initial expanded contract.
            var openEditorsHeader = Assert.Single(host.FindAllBySlot("explorer-open-editors-header"));
            Assert.Equal("true", openEditorsHeader.GetAttribute("aria-expanded"));

            // 1. Modified ancestor folder (`src`) -> amber text + 6px amber circular dot (`explorer-folder-git-dot`).
            var srcRow = FindFolderRowByName(host, "src");
            Assert.Equal("modified", srcRow.GetAttribute("data-git-status"));
            var srcDot = Assert.Single(FindAllBySlotInside(srcRow, "explorer-folder-git-dot"));
            Assert.Equal("modified", srcDot.GetAttribute("data-git-status"));
            Assert.Contains("wb-explorer-folder-git-dot-modified", srcDot.Classes);
            var srcDotRect = srcDot.GetBoundingClientRect();
            Assert.InRange(srcDotRect.Width, 5.5f, 6.5f);
            Assert.InRange(srcDotRect.Height, 5.5f, 6.5f);
            Assert.NotEmpty(FindAllInside(srcRow, e => e.Classes.Contains("wb-git-modified")));

            // 2. Untracked-only ancestor folder (`docs`) -> green text + 6px green circular dot.
            var docsRow = FindFolderRowByName(host, "docs");
            Assert.Equal("untracked", docsRow.GetAttribute("data-git-status"));
            var docsDot = Assert.Single(FindAllBySlotInside(docsRow, "explorer-folder-git-dot"));
            Assert.Equal("untracked", docsDot.GetAttribute("data-git-status"));
            Assert.Contains("wb-explorer-folder-git-dot-untracked", docsDot.Classes);
            Assert.NotEmpty(FindAllInside(docsRow, e => e.Classes.Contains("wb-git-untracked")));

            // 3. Clean folder (`clean`) -> no Git dot or dimmed class.
            var cleanRow = FindFolderRowByName(host, "clean");
            Assert.Null(cleanRow.GetAttribute("data-git-status"));
            Assert.Empty(FindAllBySlotInside(cleanRow, "explorer-folder-git-dot"));
            Assert.DoesNotContain("wb-explorer-dimmed", cleanRow.Classes);

            // 4. Ignored/build folders (`bin`, `obj`, `node_modules`) -> dimmed opacity class & attribute.
            foreach (var buildFolder in new[] { "bin", "obj", "node_modules" })
            {
                var buildRow = FindFolderRowByName(host, buildFolder);
                Assert.Contains("wb-explorer-dimmed", buildRow.Classes);
                Assert.Equal("true", buildRow.GetAttribute("data-dimmed"));
            }

            // 5. Expand `src` -> nested `App` (modified dot) & `NewOnly` (untracked dot) render vertical 1px indent guides!
            host.Click(srcRow);
            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("explorer-folder-row").Any(e => Path.GetFileName(e.GetAttribute("data-path")) == "App"));
            await ui.DrainUiAsync(host, shell);

            var appRow = FindFolderRowByName(host, "App");
            Assert.Equal("modified", appRow.GetAttribute("data-git-status"));
            Assert.Single(FindAllBySlotInside(appRow, "explorer-folder-git-dot"));
            var appGuide = Assert.Single(FindAllBySlotInside(appRow, "explorer-indent-guide"));
            Assert.InRange(appGuide.GetBoundingClientRect().Width, 0.5f, 1.5f);

            var newOnlyRow = FindFolderRowByName(host, "NewOnly");
            Assert.Equal("untracked", newOnlyRow.GetAttribute("data-git-status"));
            Assert.Single(FindAllBySlotInside(newOnlyRow, "explorer-folder-git-dot"));
            Assert.Single(FindAllBySlotInside(newOnlyRow, "explorer-indent-guide"));

            // Expand `App` -> nested file `Service.cs` renders 2 vertical indent guides (depth 2).
            host.Click(appRow);
            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("explorer-file-row").Any(e => Path.GetFileName(e.GetAttribute("data-path")) == "Service.cs"));
            await ui.DrainUiAsync(host, shell);

            var serviceFileRow = host.FindAllBySlot("explorer-file-row")
                .Single(e => Path.GetFileName(e.GetAttribute("data-path")) == "Service.cs");
            Assert.Equal(2, FindAllBySlotInside(serviceFileRow, "explorer-indent-guide").Count);

            // Verify CSS tokens for rounded pill selection + Light Modern Git folder colors + dimmed opacity.
            var css = ReadEmbeddedWorkbenchCss().ReplaceLineEndings("\n");
            Assert.Contains(".wb-explorer-dimmed { opacity: 0.56; }", css, StringComparison.Ordinal);
            Assert.Contains(".wb-theme-light-modern .wb-git-modified { color: #895503; }", css, StringComparison.Ordinal);
            Assert.Contains(".wb-theme-light-modern .wb-git-untracked { color: #388a34; }", css, StringComparison.Ordinal);
            Assert.Contains(".wb-theme-light-modern .wb-current { background: rgba(0, 120, 212, 0.12);", css, StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Terminal_SingleSessionFillsFullWidthWithActiveShellPill_TwoSessionsShowSidebar() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("terminal-shell-pill");
            var csFile = WriteFile(wsDir, "Main.cs", "class MainClass {}\n");

            int created = 0;
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: csFile);
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                int idx = Interlocked.Increment(ref created);
                var title = idx == 1 ? "zsh" : "bash";
                return new FakeTerminalSession(opts with { Title = title });
            });

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            // 0 sessions -> no active shell pill yet.
            Assert.Empty(host.FindAllBySlot("terminal-active-shell-pill"));

            // 1 session -> active shell pill (`[>_] zsh`) appears right in header, right-hand sidebar hidden, 100% full width!
            var term1 = await shell.CreateTerminalSessionAsync();
            await ui.DrainUiAsync(host, shell);

            var pill1 = Assert.Single(host.FindAllBySlot("terminal-active-shell-pill"));
            Assert.Equal(term1, pill1.GetAttribute("data-terminal-id"));
            Assert.Contains("zsh", CollectText(pill1), StringComparison.Ordinal);
            Assert.Single(host.FindAllBySlot("terminal-header-divider"));
            Assert.Empty(host.FindAllBySlot("terminal-session-list"));

            var panelRect1 = Assert.Single(host.FindAllBySlot("terminal-panel")).GetBoundingClientRect();
            var mainRect1 = Assert.Single(host.FindAllBySlot("terminal-main")).GetBoundingClientRect();
            Assert.True(
                MathF.Abs(panelRect1.Width - mainRect1.Width) <= 2f,
                $"Expected single-session terminal to fill 100% width; panel={panelRect1.Width:F1}, main={mainRect1.Width:F1}.");

            var viewportStyle = Assert.Single(host.FindAllBySlot("terminal-viewport")).GetAttribute("style") ?? string.Empty;
            Assert.Contains("padding:8px 12px 4px 14px;", viewportStyle, StringComparison.Ordinal);

            // 2 sessions -> right-hand slim session sidebar appears automatically and shell pill updates to active session!
            var term2 = await shell.CreateTerminalSessionAsync();
            await ui.DrainUiAsync(host, shell);

            var sidebarEl = Assert.Single(host.FindAllBySlot("terminal-session-list"));
            Assert.InRange(sidebarEl.GetBoundingClientRect().Width, 136f, 144f);
            Assert.Equal(2, host.FindAllBySlot("terminal-session-row").Count);

            var pill2 = Assert.Single(host.FindAllBySlot("terminal-active-shell-pill"));
            Assert.Equal(term2, pill2.GetAttribute("data-terminal-id"));
            Assert.Contains("bash", CollectText(pill2), StringComparison.Ordinal);

            var panelRect2 = Assert.Single(host.FindAllBySlot("terminal-panel")).GetBoundingClientRect();
            var mainRect2 = Assert.Single(host.FindAllBySlot("terminal-main")).GetBoundingClientRect();
            Assert.True(
                panelRect2.Width - mainRect2.Width >= 130f,
                $"Expected 2-session sidebar to reserve ~140px; panel={panelRect2.Width:F1}, main={mainRect2.Width:F1}.");

            // Kill 2nd session -> sidebar hides again and remaining single session fills 100% width with `zsh` pill!
            Assert.True(await shell.KillTerminalSessionAsync(term2));
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.FindAllBySlot("terminal-session-list"));
            var pillAfter = Assert.Single(host.FindAllBySlot("terminal-active-shell-pill"));
            Assert.Equal(term1, pillAfter.GetAttribute("data-terminal-id"));
            Assert.Contains("zsh", CollectText(pillAfter), StringComparison.Ordinal);

            var panelRect3 = Assert.Single(host.FindAllBySlot("terminal-panel")).GetBoundingClientRect();
            var mainRect3 = Assert.Single(host.FindAllBySlot("terminal-main")).GetBoundingClientRect();
            Assert.True(MathF.Abs(panelRect3.Width - mainRect3.Width) <= 2f);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RaisedSeamlessActiveTabs_EditorAndBottomPanel_HaveHighContrastInDarkLightAndHighContrastModern() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("raised-tabs-contrast");
            var alpha = WriteFile(wsDir, "src/Alpha.cs", "public class Alpha {}\n");
            var beta = WriteFile(wsDir, "src/Beta.cs", "public class Beta {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: alpha);
            shell.ConfigureTerminalSessionFactory(opts => new FakeTerminalSession(opts));

            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            shell.OpenDocumentCore(beta);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == beta);
            shell.OpenProblemsPanel();
            await ui.DrainUiAsync(host, shell);

            // Breadcrumbs seamless 22px + Status Bar 22px with `{}` language glyph.
            var crumbs = Assert.Single(host.FindAllBySlot("editor-breadcrumbs"));
            Assert.InRange(crumbs.GetBoundingClientRect().Height, 21f, 23f);

            var statusBar = Assert.Single(host.FindAllBySlot("workbench-status-bar"));
            Assert.InRange(statusBar.GetBoundingClientRect().Height, 21f, 23f);
            var statusLang = Assert.Single(host.FindAllBySlot("status-language"));
            Assert.Single(FindAllBySlotInside(statusLang, "status-language-glyph"));
            Assert.Contains("{}", CollectText(statusLang), StringComparison.Ordinal);

            // 1. Dark Modern: raised active editor tab & active panel tab have bright legible text on dark #1f1f1f surface,
            //    and ZERO top blue (#0078d4) accent line on active editor tab!
            host.AdvanceClock(300);
            var activeEditorTabDark = host.FindAllBySlot("editor-tab").Single(e => e.Classes.Contains("wb-active"));
            var activePanelTabDark = host.FindAllBySlot("panel-tab").Single(e => e.Classes.Contains("wb-panel-tab-active"));
            Assert.Equal("true", activeEditorTabDark.GetAttribute("data-active"));

            using (var darkBmp = host.RenderBitmap())
            {
                var (edDark, edLight) = SampleSurfaceBrightnessCounts(darkBmp, activeEditorTabDark);
                Assert.True(edDark > edLight, $"Expected dark raised editor tab card in Dark Modern, got dark={edDark}, light={edLight}");
                Assert.True(edLight > 10, $"Expected crisp bright foreground on Dark Modern active editor tab, got light={edLight}");

                var topBluePx = CountAccentBluePixelsOnTopEdge(darkBmp, activeEditorTabDark);
                Assert.Equal(0, topBluePx);

                var (pnDark, pnLight) = SampleSurfaceBrightnessCounts(darkBmp, activePanelTabDark);
                Assert.True(pnDark > pnLight, $"Expected dark raised panel tab card in Dark Modern, got dark={pnDark}, light={pnLight}");
                Assert.True(pnLight > 10, $"Expected crisp bright foreground on Dark Modern active panel tab, got light={pnLight}");
            }

            // 2. Light Modern: raised active editor tab & active panel tab render crisp dark text on white #ffffff card!
            shell.ApplyLiveThemeOverrideOnUi("Default Light Modern");
            await ui.DrainUiAsync(host, shell);
            host.Clock.Advance(TimeSpan.FromMilliseconds(200));
            host.Frame();

            var activeEditorTabLight = host.FindAllBySlot("editor-tab").Single(e => e.Classes.Contains("wb-active"));
            var activePanelTabLight = host.FindAllBySlot("panel-tab").Single(e => e.Classes.Contains("wb-panel-tab-active"));

            using (var lightBmp = host.RenderBitmap())
            {
                var (edDark, edLight) = SampleSurfaceBrightnessCounts(lightBmp, activeEditorTabLight);
                var diag = DescribeElementPixels(lightBmp, activeEditorTabLight);
                Assert.True(edLight > edDark, $"Expected white raised editor tab card in Light Modern, got light={edLight}, dark={edDark}; {diag}");
                Assert.True(edDark > 12, $"Expected crisp dark text on Light Modern active editor tab, got dark={edDark}; {diag}");

                var topBluePx = CountAccentBluePixelsOnTopEdge(lightBmp, activeEditorTabLight);
                Assert.Equal(0, topBluePx);

                var (pnDark, pnLight) = SampleSurfaceBrightnessCounts(lightBmp, activePanelTabLight);
                Assert.True(pnLight > pnDark, $"Expected white raised panel tab card in Light Modern, got light={pnLight}, dark={pnDark}");
                Assert.True(pnDark > 12, $"Expected crisp dark text on Light Modern active panel tab, got dark={pnDark}");
            }

            // 3. High Contrast Dark: crisp white text on pure black with visible border.
            shell.ApplyLiveThemeOverrideOnUi("Default High Contrast");
            await ui.DrainUiAsync(host, shell);
            host.Clock.Advance(TimeSpan.FromMilliseconds(200));
            host.Frame();

            var activeEditorTabHc = host.FindAllBySlot("editor-tab").Single(e => e.Classes.Contains("wb-active"));
            var activePanelTabHc = host.FindAllBySlot("panel-tab").Single(e => e.Classes.Contains("wb-panel-tab-active"));

            using (var hcBmp = host.RenderBitmap())
            {
                var (edDark, edLight) = SampleSurfaceBrightnessCounts(hcBmp, activeEditorTabHc);
                Assert.True(edDark > edLight);
                Assert.True(edLight > 12);

                var (pnDark, pnLight) = SampleSurfaceBrightnessCounts(hcBmp, activePanelTabHc);
                Assert.True(pnDark > pnLight);
                Assert.True(pnLight > 12);
            }

            // Verify critical CSS contracts remain intact (Hover !important fix, bottom debug overlay, Peek view, raised tab geometry).
            var css = ReadEmbeddedWorkbenchCss().ReplaceLineEndings("\n");
            Assert.Contains("[data-slot=\"code-editor-hover\"]", css, StringComparison.Ordinal);
            Assert.Contains("height: auto !important;", css, StringComparison.Ordinal);
            Assert.Contains(".wb-debug-inline-values-overlay", css, StringComparison.Ordinal);
            Assert.Contains("top: auto; bottom: 14px;", css, StringComparison.Ordinal);
            Assert.Contains(".wb-peek-view", css, StringComparison.Ordinal);
            Assert.Contains("border-bottom: 1px solid var(--wb-editor);", css, StringComparison.Ordinal);
            Assert.Contains("margin-bottom: -1px;", css, StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RoundedFrame_ModalBackdrop_KeepsTransparentWindowCorners() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            // The transparent rounded frame is only used off Windows (Windows relies on DWM rounding).
            if (OperatingSystem.IsWindows())
                return;

            var (profileDir, wsDir) = CreateWorkspace("rounded-frame-modal-corners");
            var vsCodeDir = Path.Combine(tempRoot.FullName, "rounded-frame-modal-corners", "vscode-user");
            WriteFile(vsCodeDir, "settings.json", "{ \"editor.fontSize\": 15 }\n");

            using var host = new ArcTestHost(1024, 640);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = wsDir,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
                IsWorkspaceTrusted = true,
                UseCustomWindowChrome = true,
                UseMacWindowControlsOverride = true,
                ShowResizeGripsOverride = false,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var root = host.FindAll(e => e.Classes.Contains("wb-root")).First();
            Assert.Contains("wb-frame-rounded", root.Classes);

            shell.OpenVsCodeImportDialogOnUi(vsCodeDir);
            await ui.WaitUntilAsync(host, () => shell.IsVsCodeImportDialogOpenOnUi && !shell.VsCodeImportBusyState.Peek());
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("vscode-import-backdrop"));

            using var bmp = host.RenderBitmap(Color.Transparent);
            int w = bmp.Width - 1, h = bmp.Height - 1;
            Assert.Equal(0f, bmp.GetPixel(0, 0).A);
            Assert.Equal(0f, bmp.GetPixel(w, 0).A);
            Assert.Equal(0f, bmp.GetPixel(0, h).A);
            Assert.Equal(0f, bmp.GetPixel(w, h).A);
            // The scrim itself still covers the window edges just inside the rounded corners.
            Assert.True(bmp.GetPixel(bmp.Width / 2, 0).A > 0.99f);
            Assert.True(bmp.GetPixel(0, bmp.Height / 2).A > 0.99f);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private static string ReadEmbeddedWorkbenchCss()
    {
        using var stream = typeof(Workbench).Assembly.GetManifestResourceStream("Workbench.css");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static Element FindFolderRowByName(ArcTestHost host, string folderName) =>
        host.FindAllBySlot("explorer-folder-row")
            .Single(e => string.Equals(Path.GetFileName(e.GetAttribute("data-path")), folderName, StringComparison.OrdinalIgnoreCase));

    private static List<Element> FindAllBySlotInside(Element root, string slot) =>
        FindAllInside(root, e => string.Equals(e.GetAttribute("data-slot"), slot, StringComparison.Ordinal));

    private static List<Element> FindAllInside(Element root, Func<Element, bool> predicate)
    {
        var results = new List<Element>();
        var stack = new Stack<Element>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var el = stack.Pop();
            if (predicate(el))
                results.Add(el);
            for (int i = el.Children.Count - 1; i >= 0; i--)
                stack.Push(el.Children[i]);
        }
        return results;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element el, StringBuilder acc)
        {
            if (el is TextElement t && !string.IsNullOrEmpty(t.Content))
            {
                if (acc.Length > 0)
                    acc.Append(' ');
                acc.Append(t.Content);
            }
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], acc);
        }
    }

    private static (int DarkPixels, int LightPixels) SampleSurfaceBrightnessCounts(Bitmap bitmap, Element element)
    {
        var rect = element.GetBoundingClientRect();
        Assert.True(rect.IsFinite && rect.Width > 4f && rect.Height > 4f, $"Element rect invalid: {rect}");

        int x0 = Math.Clamp((int)MathF.Ceiling(rect.Left) + 2, 0, bitmap.Width - 1);
        int x1 = Math.Clamp((int)MathF.Floor(rect.Right) - 2, x0, bitmap.Width);
        int y0 = Math.Clamp((int)MathF.Ceiling(rect.Top) + 2, 0, bitmap.Height - 1);
        int y1 = Math.Clamp((int)MathF.Floor(rect.Bottom) - 2, y0, bitmap.Height);

        int dark = 0;
        int light = 0;
        bool bgra = bitmap.Format == PixelFormat.Bgra8888;
        for (int y = y0; y < y1; y++)
        {
            var row = bitmap.GetRow(y);
            for (int x = x0; x < x1; x++)
            {
                int o = x * 4;
                byte r = bgra ? row[o + 2] : row[o];
                byte g = row[o + 1];
                byte b = bgra ? row[o] : row[o + 2];
                int luma = (r * 299 + g * 587 + b * 114) / 1000;
                if (luma < 100)
                    dark++;
                else if (luma > 180)
                    light++;
            }
        }

        return (dark, light);
    }

    private static string DescribeElementPixels(Bitmap bitmap, Element element)
    {
        var r = element.GetBoundingClientRect();
        bool bgra = bitmap.Format == PixelFormat.Bgra8888;
        string Sample(float fx, float fy)
        {
            int x = Math.Clamp((int)fx, 0, bitmap.Width - 1);
            int y = Math.Clamp((int)fy, 0, bitmap.Height - 1);
            var row = bitmap.GetRow(y);
            int o = x * 4;
            byte cr = bgra ? row[o + 2] : row[o];
            byte cg = row[o + 1];
            byte cb = bgra ? row[o] : row[o + 2];
            return $"({cr},{cg},{cb})";
        }
        var childInfo = string.Join("; ", element.Children.Select(c =>
            $"{c.GetType().Name}.{string.Join('.', c.Classes)}@{c.GetBoundingClientRect()} bg={c.ComputedStyle?.BackgroundColor}"));
        return $"rect={r} bg={element.ComputedStyle?.BackgroundColor} color={element.ComputedStyle?.Color} tl={Sample(r.Left + 4, r.Top + 4)} mid={Sample(r.Left + r.Width / 2, r.Top + r.Height / 2)} br={Sample(r.Right - 4, r.Bottom - 4)} children=[{childInfo}]";
    }

    private static int CountAccentBluePixelsOnTopEdge(Bitmap bitmap, Element element)
    {
        var rect = element.GetBoundingClientRect();
        int x0 = Math.Clamp((int)MathF.Ceiling(rect.Left) + 6, 0, bitmap.Width - 1);
        int x1 = Math.Clamp((int)MathF.Floor(rect.Right) - 6, x0, bitmap.Width);
        int y0 = Math.Clamp((int)MathF.Floor(rect.Top), 0, bitmap.Height - 1);
        int y1 = Math.Clamp(y0 + 3, y0, bitmap.Height);

        int blueCount = 0;
        bool bgra = bitmap.Format == PixelFormat.Bgra8888;
        for (int y = y0; y < y1; y++)
        {
            var row = bitmap.GetRow(y);
            for (int x = x0; x < x1; x++)
            {
                int o = x * 4;
                byte r = bgra ? row[o + 2] : row[o];
                byte g = row[o + 1];
                byte b = bgra ? row[o] : row[o + 2];
                // Detect VS Code old blue accent (#0078d4 / #005fb8): strong blue channel dominating red.
                if (b > 150 && b - r > 100 && g > 70)
                    blueCount++;
            }
        }
        return blueCount;
    }

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var root = Path.Combine(tempRoot.FullName, name);
        var profile = Path.Combine(root, "profile");
        var ws = Path.Combine(root, "ws");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(ws);
        return (profile, ws);
    }

    private static string WriteFile(string dir, string relPath, string content)
    {
        var full = Path.Combine(dir, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(string profileDir, string workspaceDir, string? initialPath) =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch
        {
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var ui = new UiTestContext();
            var prevSync = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            Reactive.CurrentThreadDispatcher = ui.Dispatcher;
            try
            {
                var task = body(ui);
                while (!task.IsCompleted)
                    ui.Pump(10);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
            finally
            {
                Reactive.CurrentThreadDispatcher = prevDispatcher;
                SynchronizationContext.SetSynchronizationContext(prevSync);
            }
        })
        {
            IsBackground = true,
            Name = "p25-vscode1150-ui",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class StaticGitRepositoryService(
        string repoRoot,
        IReadOnlyList<GitFileChange> workingTree,
        IReadOnlyList<GitFileChange> staged,
        IReadOnlyList<GitFileChange> untracked) : IGitRepositoryService
    {
        private readonly GitRepositorySnapshot snapshot = new(
            IsGitAvailable: true,
            IsRepository: true,
            RepositoryRoot: repoRoot,
            BranchName: "main",
            HeadOid: "0123456789abcdef0123456789abcdef01234567",
            UpstreamBranch: null,
            AheadCount: 0,
            BehindCount: 0,
            StagedChanges: staged,
            WorkingTreeChanges: workingTree,
            UntrackedFiles: untracked,
            MergeConflicts: []);

        public bool IsGitAvailable => true;
        public string? GitExecutablePath => "git";

        public Task<string?> DiscoverRepositoryRootAsync(string workspacePath, CancellationToken ct = default) =>
            Task.FromResult<string?>(repoRoot);

        public Task<GitRepositorySnapshot> GetStatusAsync(string root, CancellationToken ct = default) =>
            Task.FromResult(snapshot);

        public Task<GitBlobSnapshot> ReadHeadFileAsync(string root, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<GitBlobSnapshot> ReadIndexFileAsync(string root, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<GitBlobSnapshot> ReadIndexStageFileAsync(string root, string relativePath, int stage, CancellationToken ct = default) =>
            Task.FromResult(GitBlobSnapshot.Missing);

        public Task<IReadOnlyList<GitCommitSummary>> GetRecentCommitsAsync(string root, int maxCount = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GitCommitSummary>>([]);

        public Task<GitOperationResult> StageAsync(string root, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(snapshot));

        public Task<GitOperationResult> StageAllAsync(string root, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(snapshot));

        public Task<GitOperationResult> UnstageAsync(string root, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(snapshot));

        public Task<GitOperationResult> UnstageAllAsync(string root, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(snapshot));

        public Task<GitOperationResult> DiscardWorkingTreeChangesAsync(string root, IReadOnlyList<string> relativePaths, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(snapshot));

        public Task<GitOperationResult> DeleteUntrackedFileAsync(string root, string relativePath, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(snapshot));

        public Task<GitOperationResult> CommitAsync(string root, string message, CancellationToken ct = default) =>
            Task.FromResult(GitOperationResult.Success(snapshot));
    }

    private sealed class FakeTerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private volatile TerminalSessionState state = TerminalSessionState.Created;
        private int? exitCode;

        public string TerminalId { get; } = string.IsNullOrWhiteSpace(options.TerminalId)
            ? $"fake-{Guid.NewGuid():N}"
            : options.TerminalId!;
        public string Title { get; } = string.IsNullOrWhiteSpace(options.Title) ? "zsh" : options.Title!;
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Path.GetTempPath();
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;
        public bool IsPty => true;
        public int? ProcessId => 42425;
        public TerminalSessionState State => state;
        public int? ExitCode => exitCode;

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken ct = default)
        {
            state = TerminalSessionState.Running;
            OutputReceived?.Invoke(Encoding.UTF8.GetBytes($"{Title}% "));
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
            if (state == TerminalSessionState.Running)
            {
                state = TerminalSessionState.Exited;
                exitCode = 0;
                Exited?.Invoke(0);
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            state = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UiTestContext
    {
        private readonly BlockingCollection<Action> queue = new();

        public UiTestContext()
        {
            SyncContext = new QueuedSyncContext(queue);
            Dispatcher = new QueuedDispatcher(queue, Environment.CurrentManagedThreadId);
        }

        public SynchronizationContext SyncContext { get; }
        public IDispatcher Dispatcher { get; }

        public void Pump(int waitMs = 0)
        {
            if (waitMs > 0 && queue.TryTake(out var first, waitMs))
                first();
            while (queue.TryTake(out var action))
                action();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell, int maxMs = 4000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(maxMs);
            do
            {
                Pump();
                host.Frame();
                if (!shell.IsBusy && !shell.IsExtensionBusy && queue.Count == 0)
                    break;
                await Task.Yield();
                Pump(10);
            }
            while (DateTime.UtcNow < deadline);

            Pump();
            host.Frame();
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for UI condition.");
                Pump(10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, int timeoutMs = 8000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!task.IsCompleted)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for async task.");
                Pump(10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
            return await task;
        }

        private sealed class QueuedSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) => queue.Add(() => d(state));
            public override void Send(SendOrPostCallback d, object? state) => d(state);
        }

        private sealed class QueuedDispatcher(BlockingCollection<Action> queue, int threadId) : IDispatcher
        {
            public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;
            public void Post(Action action) => queue.Add(action);
        }
    }
}
