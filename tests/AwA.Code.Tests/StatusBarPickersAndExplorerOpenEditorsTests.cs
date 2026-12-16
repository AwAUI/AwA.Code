using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class StatusBarPickersAndExplorerOpenEditorsTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p17c-status-");

    [Fact]
    public Task LanguageModePickerAndQuickOpenTrackThemeWhileOpen() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("picker-theme");
            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, initialPath: WriteFile(wsDir, "notes.txt", "hello"));
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            shell.OpenLanguageModePickerOnUi();
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count > 1);
            shell.SetTransientPreviewColorThemeOnUi("Default Light Modern");
            await ui.DrainUiAsync(host, shell);
            host.AdvanceClock(200); // Finish the row's 140 ms color transition.

            Assert.Equal(Color.Parse("#f8f8f8"), host.FindBySlot("quickpick")!.ComputedStyle!.BackgroundColor.Value);
            Assert.Equal(Color.Parse("#1f1f1f"), host.FindBySlot("quickpick-title")!.ComputedStyle!.Color.Value);
            var selected = Assert.Single(host.FindAllBySlot("quickpick-item"), row => row.GetAttribute("data-active") == "true");
            Assert.Equal(Color.Parse("#d6ebff"), selected.ComputedStyle!.BackgroundColor.Value);
            Assert.Equal(Color.Parse("#3b3b3b"), host.FindAll(e => e.Classes.Contains("wb-qp-label"))[1].ComputedStyle!.Color.Value);
            Assert.Equal(Color.Parse("#616161"), host.FindAll(e => e.Classes.Contains("wb-qp-detail"))[1].ComputedStyle!.Color.Value);

            host.KeyDown(host.FindBySlot("quickpick-input")!, PhysicalKey.Escape, "Escape");
            await ui.WaitUntilAsync(host, () => !shell.IsQuickPickOpen);
            shell.OpenQuickOpen(":");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(Color.Parse("#f8f8f8"), host.FindBySlot("quickopen-panel")!.ComputedStyle!.BackgroundColor.Value);
            shell.SetTransientPreviewColorThemeOnUi("One Dark Pro");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(Color.Parse("#282c34"), host.FindBySlot("quickopen-panel")!.ComputedStyle!.BackgroundColor.Value);
            shell.CloseQuickOpen();
            shell.ClearTransientPreviewColorThemeOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task StatusBar_CursorAndLanguageModePickers_OpenQuickOpenAndSwitchLanguageCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("cursor-lang");
            var csFile = WriteFile(wsDir, "Program.cs", "class Program\n{\n    static void Main() {}\n}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, initialPath: csFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Clicking status-cursor opens Quick Open in ":" (Go to Line) mode.
            var cursorBtn = Assert.Single(host.FindAllBySlot("status-cursor"));
            Assert.Contains("行 1", CollectText(cursorBtn), StringComparison.Ordinal);
            host.Click(cursorBtn);
            await ui.WaitUntilAsync(host, () => shell.IsQuickOpenOpen);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(":", shell.QuickOpenQuery);
            shell.CloseQuickOpen();
            await ui.WaitUntilAsync(host, () => !shell.IsQuickOpenOpen);
            await ui.DrainUiAsync(host, shell);

            // 2. Clicking status-language opens Language Mode picker; selecting Python updates UI & buffer language.
            var langBtn = Assert.Single(host.FindAllBySlot("status-language"));
            Assert.Contains("C#", CollectText(langBtn), StringComparison.Ordinal);
            Assert.Equal("csharp", langBtn.GetAttribute("data-language-id"));

            host.Click(langBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count > 5);
            await ui.DrainUiAsync(host, shell);

            var pythonItem = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("Python", StringComparison.Ordinal) &&
                             CollectText(e).Contains("python", StringComparison.Ordinal));
            host.Click(pythonItem);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor?.Document?.LanguageId == "python");
            await ui.DrainUiAsync(host, shell);

            var updatedLangBtn = Assert.Single(host.FindAllBySlot("status-language"));
            Assert.Contains("Python", CollectText(updatedLangBtn), StringComparison.Ordinal);
            Assert.Equal("python", updatedLangBtn.GetAttribute("data-language-id"));
            Assert.Equal("python", shell.ActiveEditor!.Document!.LanguageId);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task StatusBar_EndOfLineAndEncodingPickers_UpdateDocumentBufferStatusBarAndDisk() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("eol-encoding");
            var txtFile = WriteFile(wsDir, "readme.txt", "line one\nline two\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, initialPath: txtFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Clicking status-eol opens EOL picker; switching LF -> CRLF updates status bar, buffer EOL, and Saved.Eol on save.
            var eolBtn = Assert.Single(host.FindAllBySlot("status-eol"));
            Assert.Equal("LF", CollectText(eolBtn).Trim());

            host.Click(eolBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == 2);
            await ui.DrainUiAsync(host, shell);

            var crlfItem = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("CRLF", StringComparison.Ordinal));
            host.Click(crlfItem);
            await ui.WaitUntilAsync(host, () =>
                CollectText(Assert.Single(host.FindAllBySlot("status-eol"))).Trim() == "CRLF");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(EndOfLineSequence.CRLF, shell.ActiveEditor!.Document!.EndOfLineSequence);

            // Saving persists CRLF to disk and updates WorkingCopy.Saved.Eol.
            await ui.PumpWhileWaitingAsync(host, shell.ActiveDocument!.SaveAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("\r\n", shell.ActiveDocument!.Saved.Eol);
            Assert.Contains("\r\n", File.ReadAllText(txtFile), StringComparison.Ordinal);

            // Switch back to LF via picker.
            host.Click(Assert.Single(host.FindAllBySlot("status-eol")));
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == 2);
            await ui.DrainUiAsync(host, shell);

            var lfItem = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("LF", StringComparison.Ordinal) &&
                             !CollectText(e).Contains("CRLF", StringComparison.Ordinal));
            host.Click(lfItem);
            await ui.WaitUntilAsync(host, () =>
                CollectText(Assert.Single(host.FindAllBySlot("status-eol"))).Trim() == "LF");
            await ui.PumpWhileWaitingAsync(host, shell.ActiveDocument!.SaveAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("\n", shell.ActiveDocument!.Saved.Eol);
            Assert.DoesNotContain("\r\n", File.ReadAllText(txtFile), StringComparison.Ordinal);

            // 2. Clicking status-encoding opens Encoding picker; "通过编码保存" -> "UTF-8 BOM" writes BOM and updates status bar.
            var encBtn = Assert.Single(host.FindAllBySlot("status-encoding"));
            Assert.Equal("UTF-8", CollectText(encBtn).Trim());

            host.Click(encBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == 2);
            await ui.DrainUiAsync(host, shell);

            var saveWithEncItem = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("通过编码保存", StringComparison.Ordinal));
            host.Click(saveWithEncItem);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == AwA.Code.Core.TextFileEncodings.All.Count);
            await ui.DrainUiAsync(host, shell);

            var utf8BomItem = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("UTF-8 BOM", StringComparison.Ordinal));
            host.Click(utf8BomItem);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null &&
                shell.ActiveDocument.Saved.EncodingLabel == "UTF-8 BOM" &&
                host.FindAllBySlot("status-encoding").FirstOrDefault() is { } el &&
                CollectText(el).Trim() == "UTF-8 BOM");
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(shell.ActiveDocument);
            Assert.Equal("UTF-8 BOM", CollectText(Assert.Single(host.FindAllBySlot("status-encoding"))).Trim());
            Assert.Equal("UTF-8 BOM", shell.ActiveDocument!.Saved.EncodingLabel);
            var diskBytes = File.ReadAllBytes(txtFile);
            Assert.True(diskBytes.Length >= 3 && diskBytes[0] == 0xEF && diskBytes[1] == 0xBB && diskBytes[2] == 0xBF);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task StatusBar_IndentationPicker_ConvertsTabsAndSpacesCleanlyAndUpdatesStatusBar() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("indentation");
            var codeFile = WriteFile(wsDir, "Sample.cs", "class Sample\n{\n\tvoid Run()\n\t{\n\t\tint x = 1;\n\t}\n}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, initialPath: codeFile);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1. Click status-indent -> convert tabs to spaces.
            var indentBtn = Assert.Single(host.FindAllBySlot("status-indent"));
            host.Click(indentBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count >= 7);
            await ui.DrainUiAsync(host, shell);

            var toSpacesItem = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("将缩进转换为空格", StringComparison.Ordinal));
            host.Click(toSpacesItem);
            await ui.WaitUntilAsync(host, () => !(shell.ActiveEditor?.Document?.GetText().Contains('\t') ?? true));
            await ui.DrainUiAsync(host, shell);

            var spacesText = shell.ActiveEditor!.Document!.GetText().Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Contains("    void Run()", spacesText, StringComparison.Ordinal);
            Assert.Contains("        int x = 1;", spacesText, StringComparison.Ordinal);
            Assert.Equal("空格: 4", CollectText(Assert.Single(host.FindAllBySlot("status-indent"))).Trim());

            // 2. Click status-indent -> convert spaces back to tabs.
            host.Click(Assert.Single(host.FindAllBySlot("status-indent")));
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count >= 7);
            await ui.DrainUiAsync(host, shell);

            var toTabsItem = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("将缩进转换为制表符", StringComparison.Ordinal));
            host.Click(toTabsItem);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor?.Document?.GetText().Contains("\t\tint x = 1;", StringComparison.Ordinal) == true);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("制表符大小: 4", CollectText(Assert.Single(host.FindAllBySlot("status-indent"))).Trim());

            // 3. Change tab size to 2 via status-indent picker.
            host.Click(Assert.Single(host.FindAllBySlot("status-indent")));
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count >= 7);
            await ui.DrainUiAsync(host, shell);

            var size2Item = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("更改缩进大小: 2", StringComparison.Ordinal));
            host.Click(size2Item);
            await ui.WaitUntilAsync(host, () =>
                CollectText(Assert.Single(host.FindAllBySlot("status-indent"))).Trim() == "制表符大小: 2");
            await ui.DrainUiAsync(host, shell);

            // 4. Verify all 6 Wave 17 commands are registered in CommandService.
            string[] expectedCommands =
            [
                "workbench.action.editor.changeLanguageMode",
                "workbench.action.editor.changeEOL",
                "workbench.action.editor.changeEncoding",
                "editor.action.changeIndentation",
                "editor.action.indentationToSpaces",
                "editor.action.indentationToTabs",
            ];
            foreach (var cmdId in expectedCommands)
                Assert.True(shell.CommandService.Commands.TryGetDescriptor(cmdId, out _), $"Missing command: {cmdId}");

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task ExplorerOpenEditorsSection_ListsTabsSwitchesActiveTabClosesTabAndTogglesCollapse() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("open-editors");
            var alpha = WriteFile(wsDir, "src/Alpha.cs", "class Alpha {}\n");
            var beta = WriteFile(wsDir, "src/Beta.cs", "class Beta {}\n");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, initialPath: wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenRecentPathFromWelcomeOnUi(alpha);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == alpha);
            await ui.DrainUiAsync(host, shell);

            // Open second file so 2 tabs appear in OPEN EDITORS.
            shell.OpenRecentPathFromWelcomeOnUi(beta);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == beta);
            await ui.DrainUiAsync(host, shell);

            var openEditorsSection = Assert.Single(host.FindAllBySlot("explorer-open-editors"));
            Assert.Equal("2", openEditorsSection.GetAttribute("data-open-count"));
            var rows = host.FindAllBySlot("explorer-open-editor-row");
            Assert.Equal(2, rows.Count);

            // Clicking Alpha row switches the active tab back to Alpha.
            var alphaRow = rows.Single(e => e.GetAttribute("data-path") == alpha);
            Assert.Equal("false", alphaRow.GetAttribute("data-active"));
            host.Click(alphaRow);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == alpha);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("true", host.FindAllBySlot("explorer-open-editor-row")
                .Single(e => e.GetAttribute("data-path") == alpha)
                .GetAttribute("data-active"));

            // Clicking inline close button closes Beta without switching away from Alpha.
            var closeBetaBtn = host.FindAllBySlot("explorer-open-editor-close")
                .Single(e => e.GetAttribute("data-path") == beta);
            host.Click(closeBetaBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("explorer-open-editor-row").Count == 1);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(alpha, shell.ActiveDocument?.Path);
            Assert.Equal("1", Assert.Single(host.FindAllBySlot("explorer-open-editors")).GetAttribute("data-open-count"));

            // Clicking header collapses and re-expands OPEN EDITORS cleanly.
            var headerBtn = Assert.Single(host.FindAllBySlot("explorer-open-editors-header"));
            Assert.Equal("true", headerBtn.GetAttribute("aria-expanded"));
            host.Click(headerBtn);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("false", Assert.Single(host.FindAllBySlot("explorer-open-editors-header")).GetAttribute("aria-expanded"));
            Assert.Empty(host.FindAllBySlot("explorer-open-editor-row"));

            host.Click(Assert.Single(host.FindAllBySlot("explorer-open-editors-header")));
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("explorer-open-editor-row"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Breadcrumbs_ClickingFolderSegmentOpensFolderPickerAndClickingFileOpensSymbolsQuickOpen() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("breadcrumbs-picker");
            var firstFile = WriteFile(wsDir, "src/features/Alpha.cs", "class Alpha {}\n");
            var siblingFile = WriteFile(wsDir, "src/features/Beta.cs", "class Beta {}\n");
            var nestedFile = WriteFile(wsDir, "src/features/nested/Gamma.cs", "class Gamma {}\n");
            _ = WriteFile(wsDir, "src/features/bin/Ignored.dll", "ignored");
            _ = WriteFile(wsDir, "src/features/node_modules/pkg.js", "ignored");

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, initialPath: wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenRecentPathFromWelcomeOnUi(firstFile);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == firstFile);
            await ui.DrainUiAsync(host, shell);

            // Breadcrumbs renders clickable folder buttons ("src", "features") while preserving breadcrumb-segment slots.
            var folderButtons = host.FindAllBySlot("breadcrumb-folder");
            Assert.Equal(2, folderButtons.Count);
            Assert.Equal(["src", "features"], host.FindAllBySlot("breadcrumb-segment").Select(CollectText).ToArray());

            // 1. Clicking "features" breadcrumb opens QuickPick listing dirs-first (nested/) + sibling files, skipping bin/node_modules.
            var featuresBtn = folderButtons.Single(e => CollectText(e).Trim() == "features");
            host.Click(featuresBtn);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == 3);
            await ui.DrainUiAsync(host, shell);

            var qpTexts = host.FindAllBySlot("quickpick-item").Select(CollectText).ToArray();
            Assert.Contains("nested/", qpTexts[0], StringComparison.Ordinal);
            Assert.Contains(qpTexts, t => t.Contains("Alpha.cs", StringComparison.Ordinal));
            Assert.Contains(qpTexts, t => t.Contains("Beta.cs", StringComparison.Ordinal));
            Assert.DoesNotContain(qpTexts, t => t.Contains("bin", StringComparison.Ordinal));
            Assert.DoesNotContain(qpTexts, t => t.Contains("node_modules", StringComparison.Ordinal));

            // Selecting sibling file Beta.cs opens it directly!
            var betaPick = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("Beta.cs", StringComparison.Ordinal));
            host.Click(betaPick);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == siblingFile);
            await ui.DrainUiAsync(host, shell);

            // 1b. Clicking "features" -> clicking subfolder "nested/" drills into nested/ and opens Gamma.cs!
            host.Click(host.FindAllBySlot("breadcrumb-folder").Single(e => CollectText(e).Trim() == "features"));
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("quickpick-item").Count == 3);
            await ui.DrainUiAsync(host, shell);

            var nestedFolderPick = host.FindAllBySlot("quickpick-item")
                .Single(e => CollectText(e).Contains("nested/", StringComparison.Ordinal));
            host.Click(nestedFolderPick);
            await ui.WaitUntilAsync(host, () =>
                host.FindAllBySlot("quickpick-item").Count == 1 &&
                CollectText(host.FindAllBySlot("quickpick-item")[0]).Contains("Gamma.cs", StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);

            host.Click(Assert.Single(host.FindAllBySlot("quickpick-item")));
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == nestedFile);
            await ui.DrainUiAsync(host, shell);

            // 2. Clicking breadcrumb-file opens Document Symbols Quick Open ("@").
            var fileCrumb = Assert.Single(host.FindAllBySlot("breadcrumb-file"));
            host.Click(fileCrumb);
            await ui.WaitUntilAsync(host, () => shell.IsQuickOpenOpen);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("@", shell.QuickOpenQuery);
            shell.CloseQuickOpen();
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DiffEditorHeader_ShowsHunkCounter_CyclesPrevNextChanges_AndTogglesInlineAndWhitespace() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir) = CreateWorkspace("diff-header-nav");
            var leftFile = WriteFile(wsDir, "Left.cs", string.Join('\n',
                "line 1",
                "hunk A original",
                "line 3",
                "line 4",
                "hunk B original",
                "line 6",
                "  whitespace line",
                "line 8",
                "hunk C original",
                "line 10") + "\n");
            var rightFile = WriteFile(wsDir, "Right.cs", string.Join('\n',
                "line 1",
                "hunk A modified",
                "line 3",
                "line 4",
                "hunk B modified",
                "line 6",
                "    whitespace line   ",
                "line 8",
                "hunk C modified",
                "line 10") + "\n");
            var sameFile = WriteFile(wsDir, "Same.cs", File.ReadAllText(leftFile));

            using var host = new ArcTestHost(1360, 840);
            var shell = CreateWorkbench(profileDir, initialPath: wsDir);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            // 1. Open two-file comparison diff (uses SourceControlView.BuildDiffView).
            shell.SelectFileForCompareOnUi(leftFile);
            shell.CompareFileWithSelectedOnUi(rightFile);
            await ui.WaitUntilAsync(host, () => host.FindAllBySlot("git-diff-view").Count == 1);
            await ui.DrainUiAsync(host, shell);

            var diffView = Assert.Single(host.FindAllBySlot("git-diff-view"));
            Assert.Equal("true", diffView.GetAttribute("data-diff-side-by-side"));
            Assert.Equal("true", diffView.GetAttribute("data-diff-ignore-trim-whitespace"));

            // With ignoreTrimWhitespace = true, exactly 3 changed hunks (A, B, C) are detected.
            var counter = Assert.Single(host.FindAllBySlot("diff-hunk-counter"));
            Assert.Equal("更改 1 / 3", CollectText(counter).Trim());
            Assert.Equal("3", counter.GetAttribute("data-hunk-count"));
            Assert.Equal("1", counter.GetAttribute("data-active-hunk"));

            // 2. Cycle Next change: 1/3 -> 2/3 -> 3/3 -> wraps to 1/3.
            host.Click(Assert.Single(host.FindAllBySlot("diff-next-change")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("更改 2 / 3", CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim());

            host.Click(Assert.Single(host.FindAllBySlot("diff-next-change")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("更改 3 / 3", CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim());

            host.Click(Assert.Single(host.FindAllBySlot("diff-next-change")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("更改 1 / 3", CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim());

            // 3. Cycle Previous change: 1/3 -> wraps to 3/3 -> 2/3.
            host.Click(Assert.Single(host.FindAllBySlot("diff-prev-change")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("更改 3 / 3", CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim());

            host.Click(Assert.Single(host.FindAllBySlot("diff-prev-change")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("更改 2 / 3", CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim());

            // 4. Toggle Inline vs Side-by-Side mode directly from Diff header.
            var inlineToggle = Assert.Single(host.FindAllBySlot("diff-toggle-inline"));
            Assert.Equal("false", inlineToggle.GetAttribute("data-inline-mode"));
            host.Click(inlineToggle);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("false", Assert.Single(host.FindAllBySlot("git-diff-view")).GetAttribute("data-diff-side-by-side"));
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("diff-toggle-inline")).GetAttribute("data-inline-mode"));

            host.Click(Assert.Single(host.FindAllBySlot("diff-toggle-inline")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("git-diff-view")).GetAttribute("data-diff-side-by-side"));
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("diff-toggle-inline")).GetAttribute("data-inline-mode"));

            // 5. Toggle Ignore Trim Whitespace: turning it OFF surfaces the 4th whitespace-only hunk.
            var wsToggle = Assert.Single(host.FindAllBySlot("diff-toggle-whitespace"));
            Assert.Equal("true", wsToggle.GetAttribute("data-ignore-whitespace"));
            host.Click(wsToggle);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("false", Assert.Single(host.FindAllBySlot("git-diff-view")).GetAttribute("data-diff-ignore-trim-whitespace"));
            Assert.Equal("更改 1 / 4", CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim());

            host.Click(Assert.Single(host.FindAllBySlot("diff-toggle-whitespace")));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("更改 1 / 3", CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim());

            // 6. Identical comparison renders "无差异" and disables prev/next buttons.
            shell.SelectFileForCompareOnUi(leftFile);
            shell.CompareFileWithSelectedOnUi(sameFile);
            await ui.WaitUntilAsync(host, () =>
                CollectText(Assert.Single(host.FindAllBySlot("diff-hunk-counter"))).Trim() == "无差异");
            await ui.DrainUiAsync(host, shell);

            Assert.Equal("true", Assert.Single(host.FindAllBySlot("diff-prev-change")).GetAttribute("aria-disabled"));
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("diff-next-change")).GetAttribute("aria-disabled"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private (string ProfileDir, string WorkspaceDir) CreateWorkspace(string name)
    {
        var profileDir = Path.Combine(tempRoot.FullName, $"{name}-profile");
        var wsDir = Path.Combine(tempRoot.FullName, $"{name}-workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        return (profileDir, wsDir);
    }

    private static string WriteFile(string dir, string relPath, string content)
    {
        var full = Path.GetFullPath(Path.Combine(dir, relPath));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static Workbench CreateWorkbench(string profileDir, string initialPath) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
        });

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Walk(root, sb);
        return sb.ToString();

        static void Walk(Element element, StringBuilder output)
        {
            if (element is TextElement t && !string.IsNullOrEmpty(t.Content))
            {
                if (output.Length > 0)
                    output.Append(' ');
                output.Append(t.Content);
            }

            foreach (var child in element.Children)
                Walk(child, output);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var ui = new UiTestContext();
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            Reactive.CurrentThreadDispatcher = ui.Dispatcher;
            try
            {
                var task = body(ui);
                while (!task.IsCompleted)
                    ui.Pump(waitMs: 5);
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                Reactive.CurrentThreadDispatcher = null;
                SynchronizationContext.SetSynchronizationContext(null);
            }
        })
        {
            IsBackground = true,
            Name = "AwA.Code.P17C.UI",
        };
        thread.Start();
        return tcs.Task;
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

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            for (int i = 0; i < 6; i++)
            {
                Pump();
                host.Frame();
                await Task.Yield();
                Pump();
            }
            _ = shell;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for UI condition.");
                Pump(waitMs: 10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(8));
            while (!task.IsCompleted)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for async operation.");
                Pump(waitMs: 10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(8));
            while (!task.IsCompleted)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for async operation.");
                Pump(waitMs: 10);
                host.Frame();
                await Task.Yield();
            }
            Pump();
            host.Frame();
            await task;
        }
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

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch { }
    }
}
