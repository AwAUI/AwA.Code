using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core.Commands;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using EditorSelection = AwA.Arc.Editor.TextSelection;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class CompleteSettingsAndNavigationE2ETests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p13d-e2e-");

    [Fact]
    public Task AllEditorSettings_PropagateLiveToOpenCodeEditor_AndDetectIndentationHonorsExplicitOverrides() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("editor-settings");
            var twoSpaceFile = WriteFile(wsDir, "two_space.cs",
                "public class Sample\n{\n  public void Run()\n  {\n    var x = 1;\n  }\n}\n");
            var tabFile = WriteFile(wsDir, "tab_indented.cs",
                "public class TabSample\n{\n\tpublic void Run()\n\t{\n\t\tvar x = 1;\n\t}\n}\n");
            var noIndentPy = WriteFile(wsDir, "plain.py", "x = 1\ny = 2\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: twoSpaceFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Auto-detect 2-space indentation on newly opened file when editor.detectIndentation = true and no explicit override exists.
            Assert.Equal(2, shell.ActiveEditor!.TabSize);
            Assert.True(shell.ActiveEditor.InsertSpaces);

            // 2. Open tab-indented file -> auto-detects InsertSpaces = false.
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync(
                "vscode.open",
                CommandOrigin.Palette,
                args: [new Uri(tabFile).AbsoluteUri]).AsTask());
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "tab_indented.cs", StringComparison.OrdinalIgnoreCase) &&
                shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.ActiveEditor!.InsertSpaces);

            // 3. Push ALL new Wave 13 CodeEditor settings + [python] tabSize override into settings.json and reload.
            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            await File.WriteAllTextAsync(
                userSettingsPath,
                """
                {
                  "editor.cursorSmoothCaretAnimation": "on",
                  "editor.cursorBlinking": "smooth",
                  "editor.cursorStyle": "block",
                  "editor.lineNumbers": "relative",
                  "editor.lineHeight": 26,
                  "editor.bracketPairColorization.enabled": false,
                  "editor.hover.enabled": false,
                  "editor.hover.delay": 650,
                  "editor.quickSuggestions": false,
                  "editor.suggestOnTriggerCharacters": false,
                  "editor.acceptSuggestionOnEnter": "off",
                  "editor.find.seedSearchStringFromSelection": "selection",
                  "editor.find.autoFindInSelection": "multiline",
                  "editor.accessibilityPageSize": 250,
                  "editor.detectIndentation": false,
                  "[python]": {
                    "editor.tabSize": 3
                  }
                }
                """,
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());
            await ui.DrainUiAsync(host, shell);

            var editor = shell.ActiveEditor!;
            Assert.Equal("on", editor.CursorSmoothCaretAnimation);
            Assert.Equal("smooth", editor.CursorBlinking);
            Assert.Equal("block", editor.CursorStyle);
            Assert.Equal("relative", editor.LineNumbersMode);
            Assert.True(editor.ShowLineNumbers);
            Assert.Equal(26, editor.LineHeightPx);
            Assert.False(editor.BracketPairColorizationEnabled);
            Assert.False(editor.HoverEnabled);
            Assert.Equal(650, editor.HoverDelayMs);
            Assert.False(editor.QuickSuggestions);
            Assert.False(editor.SuggestOnTriggerCharacters);
            Assert.Equal("off", editor.AcceptSuggestionOnEnter);
            Assert.Equal("selection", editor.FindSeedSearchStringFromSelection);
            Assert.Equal("multiline", editor.FindAutoFindInSelection);
            Assert.Equal(250, editor.AccessibilityPageSize);
            // detectIndentation = false restores configured defaults (4 spaces).
            Assert.Equal(4, editor.TabSize);
            Assert.True(editor.InsertSpaces);

            // 4. Setting editor.lineNumbers = "off" hides line numbers immediately.
            var writeOff = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.lineNumbers", "off", SettingsScope.User));
            Assert.True(writeOff.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor!.LineNumbersMode == "off");
            Assert.False(shell.ActiveEditor!.ShowLineNumbers);

            // 5. Re-enable detectIndentation = true and open plain.py (no clear indent) -> preserves explicit [python] editor.tabSize = 3!
            var writeDetect = await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("editor.detectIndentation", true, SettingsScope.User));
            Assert.True(writeDetect.Succeeded);
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync(
                "vscode.open",
                CommandOrigin.Palette,
                args: [new Uri(noIndentPy).AbsoluteUri]).AsTask());
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "plain.py", StringComparison.OrdinalIgnoreCase) &&
                shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(3, shell.ActiveEditor!.TabSize);

            await shell.BeginTeardownAsync();
        });

    [Fact]
    public Task FileSaveSettings_TrimTrailingWhitespace_InsertFinalNewline_Eol_AndAutoSaveAfterDelayPersistToDisk() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("file-save");
            var targetFile = WriteFile(wsDir, "notes.txt", "initial");

            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            await File.WriteAllTextAsync(
                userSettingsPath,
                """
                {
                  "files.trimTrailingWhitespace": true,
                  "files.insertFinalNewline": true,
                  "files.eol": "\r\n",
                  "files.autoSave": "off"
                }
                """,
                Utf8NoBom);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: targetFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());
            await ui.DrainUiAsync(host, shell);

            // Edit buffer with trailing spaces/tabs and no final newline, then trigger manual save.
            var editor = shell.ActiveEditor!;
            editor.SetText("alpha   \t \nbeta  ");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.ActiveDocument!.Dirty);

            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.files.save", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => !shell.ActiveDocument!.Dirty);
            await ui.DrainUiAsync(host, shell);

            var diskAfterSave = await File.ReadAllTextAsync(targetFile, Utf8NoBom);
            Assert.Equal("alpha\r\nbeta\r\n", diskAfterSave);

            // Now enable files.autoSave = "afterDelay" (120ms) and files.eol = "\n".
            await File.WriteAllTextAsync(
                userSettingsPath,
                """
                {
                  "files.trimTrailingWhitespace": true,
                  "files.insertFinalNewline": true,
                  "files.eol": "\n",
                  "files.autoSave": "afterDelay",
                  "files.autoSaveDelay": 120
                }
                """,
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());
            await ui.DrainUiAsync(host, shell);

            editor.SetText("gamma   \ndelta  ");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.ActiveDocument!.Dirty);

            // Without calling Save, auto-save fires after delay and persists transformed LF content to disk!
            await ui.WaitUntilAsync(host, () => !shell.ActiveDocument!.Dirty, TimeSpan.FromSeconds(4));
            var diskAfterAutoSave = await File.ReadAllTextAsync(targetFile, Utf8NoBom);
            Assert.Equal("gamma\ndelta\n", diskAfterAutoSave);

            await shell.BeginTeardownAsync();
        });

    [Fact]
    public Task ShellSearchGitDiffZoomSettingsShowTabsAndStartupEditor_WorkEndToEnd() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("shell-settings");
            var codeFile = WriteFile(wsDir, "App.cs", "public class App\n{\n    public string Alpha = \"alpha\";\n}\n");
            WriteFile(wsDir, "README.md", "# Startup Readme\n");
            WriteFile(wsDir, ".gitignore", "ignored.txt\n");
            WriteFile(wsDir, "ignored.txt", "Alpha ignored needle\n");

            var userSettingsPath = Path.Combine(profileDir, "settings.json");
            await File.WriteAllTextAsync(
                userSettingsPath,
                """
                {
                  "search.smartCase": true,
                  "search.useIgnoreFiles": true,
                  "git.enabled": false,
                  "diffEditor.renderSideBySide": false,
                  "diffEditor.ignoreTrimWhitespace": false,
                  "window.zoomLevel": 1,
                  "workbench.settings.editor": "json",
                  "workbench.editor.showTabs": "none",
                  "problems.autoReveal": false
                }
                """,
                Utf8NoBom);

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: codeFile, initialSidebarView: "changes");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());
            await ui.DrainUiAsync(host, shell);

            // 1. search.smartCase + search.useIgnoreFiles:
            //    lowercase "alpha" matches both "Alpha" and "alpha" inside App.cs, while ignoring ignored.txt.
            var lowerSearch = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("alpha"));
            Assert.Equal(2, lowerSearch.TotalMatchCount);
            Assert.DoesNotContain(lowerSearch.Files, f => f.RelativePath.EndsWith("ignored.txt", StringComparison.OrdinalIgnoreCase));

            //    mixed-case "Alpha" becomes case-sensitive under search.smartCase -> matches ONLY "Alpha" (1 match).
            var upperSearch = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("Alpha"));
            Assert.Equal(1, upperSearch.TotalMatchCount);

            //    disabling search.useIgnoreFiles includes ignored.txt!
            await ui.PumpWhileWaitingAsync(host, shell.UpdateSettingValueAsync("search.useIgnoreFiles", false, SettingsScope.User));
            await ui.DrainUiAsync(host, shell);
            var unignoredSearch = await ui.PumpWhileWaitingAsync(host, shell.SearchWorkspaceAsync("Alpha"));
            Assert.Contains(unignoredSearch.Files, f => f.RelativePath.EndsWith("ignored.txt", StringComparison.OrdinalIgnoreCase));

            // 2. git.enabled = false renders disabled notice in SCM sidebar.
            Assert.Single(host.FindAllBySlot("scm-git-disabled"));

            // 3. workbench.editor.showTabs = "none" hides editor tab strip.
            Assert.Empty(host.FindAllBySlot("editor-tab-strip"));
            Assert.NotEmpty(host.FindAllBySlot("tab-strip-hidden"));

            // 4. window.zoomLevel = 1 + zoomIn / zoomOut / zoomReset persist & reflect on .wb-root.
            var wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
            Assert.Equal("1", wbRoot.GetAttribute("data-zoom-level"));
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.zoomIn", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => Math.Abs(shell.EffectiveZoomLevelOnUi - 2.0) < 0.01);
            await ui.DrainUiAsync(host, shell);
            wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
            Assert.Equal("2", wbRoot.GetAttribute("data-zoom-level"));
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.zoomReset", CommandOrigin.Keybinding).AsTask());
            await ui.WaitUntilAsync(host, () => Math.Abs(shell.EffectiveZoomLevelOnUi) < 0.01);

            // 5. diffEditor.renderSideBySide = false & diffEditor.ignoreTrimWhitespace = false propagate to DiffEditor.
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.compareSaved", CommandOrigin.Palette).AsTask());
            await ui.DrainUiAsync(host, shell);
            var savedDiff = Assert.Single(host.FindAllBySlot("saved-diff-view"));
            Assert.Equal("false", savedDiff.GetAttribute("data-diff-side-by-side"));
            Assert.Equal("false", savedDiff.GetAttribute("data-diff-ignore-trim-whitespace"));
            await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("workbench.action.returnToEditor", CommandOrigin.Palette).AsTask());
            await ui.DrainUiAsync(host, shell);

            // 6. workbench.settings.editor = "json" opens user settings.json directly instead of visual modal.
            shell.OpenSettingsOnUi();
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "settings.json", StringComparison.OrdinalIgnoreCase));
            Assert.False(shell.SettingsModalOpenState.Peek());

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            // 7. workbench.startupEditor = "none" renders empty stage (no WelcomeView) on folder open.
            var (profileNone, wsNone) = CreateWorkspace("startup-none");
            WriteFile(wsNone, "README.md", "# Should Not Open\n");
            await File.WriteAllTextAsync(
                Path.Combine(profileNone, "settings.json"),
                """{ "workbench.startupEditor": "none" }""",
                Utf8NoBom);
            using (var noneHost = new ArcTestHost(1280, 760))
            {
                var noneShell = CreateWorkbench(profileNone, wsNone, initialPath: wsNone);
                noneHost.Mount(noneShell);
                await ui.PumpWhileWaitingAsync(noneHost, noneShell.ReloadConfigurationAsync());
                await ui.DrainUiAsync(noneHost, noneShell);
                Assert.Single(noneHost.FindAllBySlot("empty-editor-stage"));
                Assert.Equal(0, noneShell.TabCount);
                await noneShell.BeginTeardownAsync();
            }

            // 8. workbench.startupEditor = "readme" auto-opens README.md on folder open.
            var (profileReadme, wsReadme) = CreateWorkspace("startup-readme");
            WriteFile(wsReadme, "README.md", "# Auto Opened Readme\n");
            await File.WriteAllTextAsync(
                Path.Combine(profileReadme, "settings.json"),
                """{ "workbench.startupEditor": "readme" }""",
                Utf8NoBom);
            using (var readmeHost = new ArcTestHost(1280, 760))
            {
                var readmeShell = CreateWorkbench(profileReadme, wsReadme, initialPath: wsReadme);
                readmeHost.Mount(readmeShell);
                await ui.PumpWhileWaitingAsync(readmeHost, readmeShell.ReloadConfigurationAsync());
                await ui.WaitUntilAsync(readmeHost, () =>
                    readmeShell.ActiveDocument is not null &&
                    string.Equals(Path.GetFileName(readmeShell.ActiveDocument.Path), "README.md", StringComparison.OrdinalIgnoreCase));
                await readmeShell.BeginTeardownAsync();
            }
        });

    [Fact]
    public Task DualEngineHover_CrossFileNavigation_References_ExactBackForwardHistory_QuickOpenHash_AndContextMenus() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("nav-and-menus");
            var contractsFile = WriteFile(wsDir, "Contracts.cs",
                "namespace Demo;\n" +
                "\n" +
                "/// <summary>Greets a user cleanly.</summary>\n" +
                "public interface IGreeter\n" +
                "{\n" +
                "    /// <summary>Formats a greeting message.</summary>\n" +
                "    string Greet(string name);\n" +
                "}\n");
            var serviceFile = WriteFile(wsDir, "GreeterService.cs",
                "namespace Demo;\n" +
                "\n" +
                "public sealed class ConsoleGreeter : IGreeter\n" +
                "{\n" +
                "    public string Greet(string name) => $\"Hello {name}\";\n" +
                "}\n");
            var programFile = WriteFile(wsDir, "Program.cs",
                "namespace Demo;\n" +
                "\n" +
                "public static class Program\n" +
                "{\n" +
                "    public static void Main()\n" +
                "    {\n" +
                "        IGreeter greeter = new ConsoleGreeter();\n" +
                "        var text = greeter.Greet(\"AwA\");\n" +
                "    }\n" +
                "}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: programFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Dual-engine Hover on IGreeter (line 7, col 12) returns rich signature + XML doc comment!
            shell.ActiveEditor!.SetSelections([new EditorSelection(7, 12, 7, 12)], "test");
            await ui.DrainUiAsync(host, shell);
            var hover = await ui.PumpWhileWaitingAsync(host, shell.ShowHoverAsync(new TextPosition(7, 12)));
            Assert.NotNull(hover);
            Assert.Contains("IGreeter", hover!.Markdown);
            Assert.Contains("Greets a user cleanly.", hover.Markdown);

            // 2. Cross-file Go-to-Definition (F12) on IGreeter jumps from Program.cs:7:12 -> Contracts.cs:4!
            var defResult = await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("editor.action.revealDefinition", CommandOrigin.Keybinding).AsTask());
            Assert.True(defResult.Succeeded);
            Assert.True(defResult.Value is true);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "Contracts.cs", StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);
            var landedPos = shell.ActiveEditor!.GetPosition();
            Assert.NotNull(landedPos);
            Assert.Equal(4, landedPos!.Value.LineNumber);

            // 3. Exact (File, Line, Column) NavigateBack -> restores Program.cs line 7 col 12, NavigateForward -> Contracts.cs line 4!
            Assert.True(shell.CanNavigateBack);
            Assert.True(shell.NavigateBackOnUi());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Program.cs", Path.GetFileName(shell.ActiveDocument!.Path));
            var backPos = shell.ActiveEditor!.GetPosition();
            Assert.NotNull(backPos);
            Assert.Equal(7, backPos!.Value.LineNumber);
            Assert.Equal(12, backPos.Value.Column);

            Assert.True(shell.CanNavigateForward);
            Assert.True(shell.NavigateForwardOnUi());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Contracts.cs", Path.GetFileName(shell.ActiveDocument!.Path));
            Assert.Equal(4, shell.ActiveEditor!.GetPosition()!.Value.LineNumber);

            // 4. Go-to-Implementation from IGreeter in Contracts.cs jumps to ConsoleGreeter in GreeterService.cs!
            shell.ActiveEditor!.SetSelections([new EditorSelection(4, 20, 4, 20)], "test");
            await ui.DrainUiAsync(host, shell);
            var implResult = await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("editor.action.goToImplementation", CommandOrigin.Keybinding).AsTask());
            Assert.True(implResult.Succeeded);
            Assert.True(implResult.Value is true);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "GreeterService.cs", StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);

            // 5. Go-to-Type-Definition on `greeter` variable in Program.cs:7:20 jumps to IGreeter in Contracts.cs!
            Assert.True(shell.NavigateBackOnUi()); // back to Contracts.cs
            Assert.True(shell.NavigateBackOnUi()); // back to Program.cs
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Program.cs", Path.GetFileName(shell.ActiveDocument!.Path));
            shell.ActiveEditor!.SetSelections([new EditorSelection(7, 20, 7, 20)], "test");
            await ui.DrainUiAsync(host, shell);
            var typeDefResult = await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("editor.action.goToTypeDefinition", CommandOrigin.Palette).AsTask());
            Assert.True(typeDefResult.Succeeded);
            Assert.True(typeDefResult.Value is true);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "Contracts.cs", StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);

            // 6. Find All References on IGreeter populates References bottom panel across workspace files!
            shell.ActiveEditor!.SetSelections([new EditorSelection(4, 20, 4, 20)], "test");
            await ui.DrainUiAsync(host, shell);
            var refsResult = await ui.PumpWhileWaitingAsync(host, shell.DispatchCommandAsync("editor.action.goToReferences", CommandOrigin.Keybinding).AsTask());
            Assert.True(refsResult.Succeeded);
            await ui.WaitUntilAsync(host, () => shell.IsBottomPanelOpen && shell.ActiveBottomPanelTab == Workbench.ReferencesBottomPanelTabId);
            var refsList = Assert.IsAssignableFrom<IReadOnlyList<LanguageClientLocation>>(refsResult.Value);
            Assert.True(refsList.Count >= 3);

            // 7. Quick Open `#` workspace symbol search finds ConsoleGreeter and navigates cleanly!
            shell.OpenQuickOpen("#ConsoleGreeter");
            await ui.WaitUntilAsync(host, () => shell.IsQuickOpenOpenOnUi && shell.VisibleQuickOpenEntries.Any(e => e.Label == "ConsoleGreeter"));
            var accepted = await ui.PumpWhileWaitingAsync(host, shell.AcceptQuickOpenSelectionAsync(0));
            Assert.True(accepted);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                string.Equals(Path.GetFileName(shell.ActiveDocument.Path), "GreeterService.cs", StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);

            // 8. Editor Tab right-click context menu mounts in root overlay and dismisses on Escape!
            var editorTabEl = host.FindAllBySlot("editor-tab").First();
            RightClickElement(host, editorTabEl);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsExplorerOrTabContextMenuOpen);
            var tabMenu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            Assert.Equal("editor-tab", tabMenu.GetAttribute("data-menu-kind"));
            var tabMenuText = CollectText(tabMenu);
            Assert.Contains("关闭", tabMenuText);
            Assert.Contains("复制路径", tabMenuText);

            var wbRoot = host.FindAll(e => e.Classes.Contains("wb-root")).First();
            host.KeyDown(wbRoot, PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsExplorerOrTabContextMenuOpen);
            Assert.Empty(host.FindAllBySlot("explorer-context-menu"));

            // 9. Explorer file row right-click context menu mounts in root overlay and dismisses on Escape!
            var explorerFileRow = host.FindAll(e =>
                e.Classes.Contains("wb-file") &&
                CollectText(e).Contains("Program.cs", StringComparison.OrdinalIgnoreCase)).First();
            RightClickElement(host, explorerFileRow);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsExplorerOrTabContextMenuOpen);
            var expMenu = Assert.Single(host.FindAllBySlot("explorer-context-menu"));
            Assert.Equal("explorer-file", expMenu.GetAttribute("data-menu-kind"));
            var expMenuText = CollectText(expMenu);
            Assert.Contains("重命名", expMenuText);
            Assert.Contains("删除", expMenuText);

            host.KeyDown(wbRoot, PhysicalKey.Escape);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsExplorerOrTabContextMenuOpen);

            // 10. Enriched Editor right-click context menu contains all standard navigation & modification commands!
            var editorPane = host.FindAllBySlot("editor-pane").First(e => !e.Classes.Contains("wb-hidden"));
            RightClickElement(host, editorPane);
            await ui.DrainUiAsync(host, shell);
            var editorCtxMenu = Assert.Single(host.FindAllBySlot("editor-context-menu"));
            var editorCtxText = CollectText(editorCtxMenu);
            Assert.Contains("转到定义", editorCtxText);
            Assert.Contains("速览定义", editorCtxText);
            Assert.Contains("转到类型定义", editorCtxText);
            Assert.Contains("转到实现", editorCtxText);
            Assert.Contains("查找所有引用", editorCtxText);
            Assert.Contains("重命名符号", editorCtxText);
            Assert.Contains("格式化文档", editorCtxText);

            await shell.BeginTeardownAsync();
        });

    [Fact]
    public Task EditorContextMenu_UsesEnglishLabelsInEnglishMode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("english-editor-context-menu");
            var file = WriteFile(wsDir, "Sample.cs", "public class Sample { }\n");

            using var host = new ArcTestHost(1280, 760);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: file, displayLocale: "en");
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var editorPane = host.FindAllBySlot("editor-pane").First(e => !e.Classes.Contains("wb-hidden"));
            RightClickElement(host, editorPane);
            await ui.DrainUiAsync(host, shell);

            var menu = Assert.Single(host.FindAllBySlot("editor-context-menu"));
            var text = CollectText(menu);
            Assert.Contains("Undo", text, StringComparison.Ordinal);
            Assert.Contains("Rename Symbol", text, StringComparison.Ordinal);
            Assert.Contains("Format Document", text, StringComparison.Ordinal);
            Assert.Contains("Show Call Hierarchy", text, StringComparison.Ordinal);
            Assert.Contains("Split Editor Right", text, StringComparison.Ordinal);
            Assert.DoesNotContain("重命名符号", text, StringComparison.Ordinal);
            Assert.DoesNotContain("格式化文档", text, StringComparison.Ordinal);
            Assert.DoesNotContain("向右拆分编辑器", text, StringComparison.Ordinal);

            await shell.BeginTeardownAsync();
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

    private static string WriteFile(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(fullPath, content, Utf8NoBom);
        return fullPath;
    }

    private static Workbench CreateWorkbench(
        string profileDir,
        string workspaceDir,
        string? initialPath = null,
        bool isTrusted = true,
        string? initialSidebarView = null,
        string displayLocale = "zh-CN") =>
        new(new WorkbenchOptions
        {
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            DisplayLocaleOverride = displayLocale,
            IsWorkspaceTrusted = isTrusted,
            DisableConfigurationWatching = true,
            DisableExtensionHost = true,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
            InitialSidebarView = initialSidebarView,
        });

    private static void RightClickElement(ArcTestHost host, Element target)
    {
        var rect = target.GetBoundingClientRect();
        var pt = new Point(rect.X + Math.Max(4, rect.Width / 2), rect.Y + Math.Max(4, rect.Height / 2));
        host.PointerDown(pt, PointerButtons.Right);
        host.PointerUp(pt, PointerButtons.Right);
        host.Frame();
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
                acc.Append(t.Content);
                acc.Append(' ');
            }
            for (int i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], acc);
        }
    }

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

    private static Task RunOnSingleUiThreadAsync(Func<SingleThreadUiRunner, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var runner = new SingleThreadUiRunner();
            try
            {
                var task = body(runner);
                runner.PumpContinuationsUntilDone(task);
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
            Name = "AwA.Code.P13D.UiTest",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class SingleThreadUiRunner : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private ArcTestHost? activeHost;

        public SingleThreadUiRunner()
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
