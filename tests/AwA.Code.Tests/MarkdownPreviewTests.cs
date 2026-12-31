using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Markdown;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class MarkdownPreviewTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-p20b-md-preview-");

    // =========================================================================
    // 1. Core Parser Unit Tests (MarkdownBlockParser)
    // =========================================================================

    [Fact]
    public void Parser_StripsYamlFrontmatter_AndPreservesExact1BasedSourceLines_WithCrlfAndLf()
    {
        var md = "---\r\ntitle: Live Preview\r\ntags:\r\n  - docs\r\n  - gfm\r\n---\r\n\r\n# Overview\r\n\r\nHello world.\r\n";
        var ast = MarkdownBlockParser.Parse(md);

        Assert.Equal(2, ast.Blocks.Count);
        var heading = Assert.IsType<MarkdownHeadingBlock>(ast.Blocks[0]);
        Assert.Equal(1, heading.Level);
        Assert.Equal("Overview", heading.PlainText);
        Assert.Equal("overview", heading.Slug);
        Assert.Equal(8, heading.SourceStartLine);
        Assert.Equal(8, heading.SourceEndLine);

        var para = Assert.IsType<MarkdownParagraphBlock>(ast.Blocks[1]);
        Assert.Equal("Hello world.", MarkdownBlockParser.ExtractPlainText(para.Inlines));
        Assert.Equal(10, para.SourceStartLine);
        Assert.Equal(10, para.SourceEndLine);

        // Standalone horizontal rules bracketing a heading must NOT be mistaken for YAML frontmatter.
        var nonFrontmatter = "---\n\n# Real Heading\n\n---\n";
        var nonFmAst = MarkdownBlockParser.Parse(nonFrontmatter);
        Assert.Equal(3, nonFmAst.Blocks.Count);
        Assert.IsType<MarkdownHorizontalRuleBlock>(nonFmAst.Blocks[0]);
        var realHeading = Assert.IsType<MarkdownHeadingBlock>(nonFmAst.Blocks[1]);
        Assert.Equal("Real Heading", realHeading.PlainText);
        Assert.Equal(3, realHeading.SourceStartLine);
        Assert.IsType<MarkdownHorizontalRuleBlock>(nonFmAst.Blocks[2]);
    }

    [Fact]
    public void Parser_HeadingsH1ToH6_GeneratesUniqueSlugs_AndStripsClosingHashes()
    {
        var md = """
            # Title One
            ## Overview
            ### Overview ###
            #### Overview
            ##### **API** `v2`
            ###### 快速开始 Guide
            """;

        var ast = MarkdownBlockParser.Parse(md);

        Assert.Equal(6, ast.Headings.Count);
        Assert.Equal(1, ast.Headings[0].Level);
        Assert.Equal("title-one", ast.Headings[0].Slug);

        Assert.Equal(2, ast.Headings[1].Level);
        Assert.Equal("overview", ast.Headings[1].Slug);

        Assert.Equal(3, ast.Headings[2].Level);
        Assert.Equal("Overview", ast.Headings[2].PlainText);
        Assert.Equal("overview-1", ast.Headings[2].Slug);

        Assert.Equal(4, ast.Headings[3].Level);
        Assert.Equal("overview-2", ast.Headings[3].Slug);

        Assert.Equal(5, ast.Headings[4].Level);
        Assert.Equal("API v2", ast.Headings[4].PlainText);
        Assert.Equal("api-v2", ast.Headings[4].Slug);
        Assert.Contains(ast.Headings[4].Inlines, static i => i is MarkdownStrongInline);
        Assert.Contains(ast.Headings[4].Inlines, static i => i is MarkdownCodeInline { Code: "v2" });

        Assert.Equal(6, ast.Headings[5].Level);
        Assert.Equal("快速开始-guide", ast.Headings[5].Slug);
    }

    [Fact]
    public void Parser_GfmTables_ParsesAllColumnAlignments_AndEscapedPipesInCode()
    {
        var md = """
            | Feature | Status | Score | Notes |
            | :--- | :---: | ---: | --- |
            | **Bold** | `a | b` | 100 | Escaped \| pipe |
            | ShortRow | OK |
            """;

        var ast = MarkdownBlockParser.Parse(md);
        var table = Assert.IsType<MarkdownTableBlock>(Assert.Single(ast.Blocks));

        Assert.Equal(1, table.SourceStartLine);
        Assert.Equal(4, table.SourceEndLine);
        Assert.Equal(
            [
                MarkdownTableColumnAlignment.Left,
                MarkdownTableColumnAlignment.Center,
                MarkdownTableColumnAlignment.Right,
                MarkdownTableColumnAlignment.None,
            ],
            table.Alignments);

        Assert.Equal(4, table.Headers.Count);
        Assert.Equal("Feature", MarkdownBlockParser.ExtractPlainText(table.Headers[0]));
        Assert.Equal("Notes", MarkdownBlockParser.ExtractPlainText(table.Headers[3]));

        Assert.Equal(2, table.Rows.Count);
        Assert.Equal("Bold", MarkdownBlockParser.ExtractPlainText(table.Rows[0][0]));
        Assert.Contains(table.Rows[0][0], static n => n is MarkdownStrongInline);
        Assert.Equal("a | b", MarkdownBlockParser.ExtractPlainText(table.Rows[0][1]));
        Assert.Contains(table.Rows[0][1], static n => n is MarkdownCodeInline { Code: "a | b" });
        Assert.Equal("100", MarkdownBlockParser.ExtractPlainText(table.Rows[0][2]));
        Assert.Equal("Escaped | pipe", MarkdownBlockParser.ExtractPlainText(table.Rows[0][3]));

        // Row with fewer cells is padded cleanly to header column count.
        Assert.Equal(4, table.Rows[1].Count);
        Assert.Equal("ShortRow", MarkdownBlockParser.ExtractPlainText(table.Rows[1][0]));
        Assert.Equal("OK", MarkdownBlockParser.ExtractPlainText(table.Rows[1][1]));
        Assert.Empty(table.Rows[1][2]);
        Assert.Empty(table.Rows[1][3]);
    }

    [Fact]
    public void Parser_AllFiveGitHubAlerts_AndStandardMultiLineBlockquote()
    {
        var md = """
            > [!NOTE]
            > Useful context here.

            > [!tip]
            > Helpful shortcut.

            > [!IMPORTANT]
            > Key architecture detail.

            > [!WARNING]
            > Watch out for edge cases.

            > [!CAUTION]
            > Destructive operation ahead.

            > Plain quote line 1
            > Plain quote line 2
            """;

        var ast = MarkdownBlockParser.Parse(md);
        Assert.Equal(6, ast.Blocks.Count);

        var expectedKinds = new string?[] { "NOTE", "TIP", "IMPORTANT", "WARNING", "CAUTION", null };
        for (int i = 0; i < expectedKinds.Length; i++)
        {
            var q = Assert.IsType<MarkdownQuoteBlock>(ast.Blocks[i]);
            Assert.Equal(expectedKinds[i], q.AlertKind);
            Assert.NotEmpty(q.Children);
        }

        var standardQuote = Assert.IsType<MarkdownQuoteBlock>(ast.Blocks[5]);
        var innerPara = Assert.IsType<MarkdownParagraphBlock>(Assert.Single(standardQuote.Children));
        Assert.Equal("Plain quote line 1 Plain quote line 2", MarkdownBlockParser.ExtractPlainText(innerPara.Inlines));
    }

    [Fact]
    public void Parser_Lists_HandlesTaskOrderedUnorderedAndNestedLists()
    {
        var md = """
            - [x] Completed task
            - [X] Uppercase checked
            - [ ] Pending task
              - Nested bullet A
              - Nested bullet B

            3. Step three
               1. Sub-step one
               2. Sub-step two
            4. Step four
            """;

        var ast = MarkdownBlockParser.Parse(md);
        Assert.Equal(2, ast.Blocks.Count);

        var taskList = Assert.IsType<MarkdownListBlock>(ast.Blocks[0]);
        Assert.False(taskList.Ordered);
        Assert.Equal(3, taskList.Items.Count);
        Assert.True(taskList.Items[0].TaskChecked);
        Assert.Equal("Completed task", MarkdownBlockParser.ExtractPlainText(taskList.Items[0].Inlines));
        Assert.True(taskList.Items[1].TaskChecked);
        Assert.False(taskList.Items[2].TaskChecked);
        Assert.Single(taskList.Items[2].Children);
        Assert.Equal(2, taskList.Items[2].Children[0].Items.Count);
        Assert.Equal("Nested bullet A", MarkdownBlockParser.ExtractPlainText(taskList.Items[2].Children[0].Items[0].Inlines));

        var orderedList = Assert.IsType<MarkdownListBlock>(ast.Blocks[1]);
        Assert.True(orderedList.Ordered);
        Assert.Equal(3, orderedList.StartNumber);
        Assert.Equal(2, orderedList.Items.Count);
        Assert.Equal("Step three", MarkdownBlockParser.ExtractPlainText(orderedList.Items[0].Inlines));
        var subOrdered = Assert.Single(orderedList.Items[0].Children);
        Assert.True(subOrdered.Ordered);
        Assert.Equal(1, subOrdered.StartNumber);
        Assert.Equal(2, subOrdered.Items.Count);
        Assert.Equal("Step four", MarkdownBlockParser.ExtractPlainText(orderedList.Items[1].Inlines));
    }

    [Fact]
    public void Parser_FencedCodeBlocks_AndHorizontalRules()
    {
        var md = """
            ```csharp
            var x = 42;
            Console.WriteLine(x);
            ```

            ---

            ~~~json
            {"ok": true}
            ~~~

            ***
            """;

        var ast = MarkdownBlockParser.Parse(md);
        Assert.Equal(4, ast.Blocks.Count);

        var cs = Assert.IsType<MarkdownCodeBlock>(ast.Blocks[0]);
        Assert.Equal("csharp", cs.Language);
        Assert.Equal("var x = 42;\nConsole.WriteLine(x);", cs.Code);
        Assert.Equal(1, cs.SourceStartLine);
        Assert.Equal(4, cs.SourceEndLine);

        Assert.IsType<MarkdownHorizontalRuleBlock>(ast.Blocks[1]);

        var json = Assert.IsType<MarkdownCodeBlock>(ast.Blocks[2]);
        Assert.Equal("json", json.Language);
        Assert.Equal("{\"ok\": true}", json.Code);

        Assert.IsType<MarkdownHorizontalRuleBlock>(ast.Blocks[3]);
    }

    [Fact]
    public void Parser_InlineFormatting_ParsesBoldItalicStrikeCodeLinksImagesAndEscapes()
    {
        var inlines = MarkdownBlockParser.ParseInlines(
            "Hello **bold**, *italic*, ***both***, ~~old~~, `code`, [**Arch**](./arch.md \"Title\"), ![Logo](./logo.png), snake_case_var, and \\*literal\\*.");

        Assert.Contains(inlines, static i => i is MarkdownStrongInline s && MarkdownBlockParser.ExtractPlainText(s.Children) == "bold");
        Assert.Contains(inlines, static i => i is MarkdownEmphasisInline e && MarkdownBlockParser.ExtractPlainText(e.Children) == "italic");
        Assert.Contains(inlines, static i => i is MarkdownStrongInline s &&
            s.Children.Count == 1 &&
            s.Children[0] is MarkdownEmphasisInline e &&
            MarkdownBlockParser.ExtractPlainText(e.Children) == "both");
        Assert.Contains(inlines, static i => i is MarkdownStrikethroughInline st && MarkdownBlockParser.ExtractPlainText(st.Children) == "old");
        Assert.Contains(inlines, static i => i is MarkdownCodeInline { Code: "code" });

        var link = Assert.Single(inlines.OfType<MarkdownLinkInline>());
        Assert.Equal("./arch.md", link.Url);
        Assert.Equal("Arch", MarkdownBlockParser.ExtractPlainText(link.Label));
        Assert.Contains(link.Label, static n => n is MarkdownStrongInline);

        var img = Assert.Single(inlines.OfType<MarkdownImageInline>());
        Assert.Equal("Logo", img.Alt);
        Assert.Equal("./logo.png", img.Url);

        var fullPlain = MarkdownBlockParser.ExtractPlainText(inlines);
        Assert.Contains("snake_case_var", fullPlain, StringComparison.Ordinal);
        Assert.Contains("*literal*", fullPlain, StringComparison.Ordinal);
        Assert.DoesNotContain(inlines, static i => i is MarkdownEmphasisInline e && MarkdownBlockParser.ExtractPlainText(e.Children) == "case");
    }

    [Fact]
    public void Parser_MalformedAndPathologicalInputs_NeverThrowsAndCompletesLinearly()
    {
        var unclosedFence = "```csharp\nvar unclosed = true;\n";
        var ast1 = MarkdownBlockParser.Parse(unclosedFence);
        var code = Assert.IsType<MarkdownCodeBlock>(Assert.Single(ast1.Blocks));
        Assert.Equal("csharp", code.Language);
        Assert.Contains("var unclosed = true;", code.Code, StringComparison.Ordinal);

        var malformedInlines = "[unclosed](http://x ![broken]( **unclosed *star ~~tilde `backtick";
        var ast2 = MarkdownBlockParser.Parse(malformedInlines);
        Assert.Single(ast2.Blocks);

        // Deeply nested quotes (40 levels) must not stack-overflow.
        var deepQuote = string.Concat(Enumerable.Repeat("> ", 40)) + "Deep leaf";
        var ast3 = MarkdownBlockParser.Parse(deepQuote);
        Assert.Single(ast3.Blocks);

        // Pathological unmatched delimiters must remain O(N) fast (< 1 second).
        var pathological = new string('*', 8000) + " " + new string('[', 8000) + " " + new string('`', 8000) + " " + new string('~', 8000);
        var sw = Stopwatch.StartNew();
        var ast4 = MarkdownBlockParser.Parse(pathological);
        sw.Stop();
        Assert.Single(ast4.Blocks);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected linear O(N) scan, took {sw.Elapsed.TotalMilliseconds:F1}ms.");
    }

    // =========================================================================
    // 2. ArcTestHost UI & Workbench Coordinator Tests
    // =========================================================================

    [Fact]
    public Task MarkdownPreviewView_OpensForRealMarkdownTab_RendersAllElements_SyncsLine_AndCopiesCode() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-render");
            var wsDir = CreateDir("ws-render");
            var readmePath = WriteFile(wsDir, "README.md", """
                ---
                title: AwA.Code Guide
                ---

                # AwA.Code Markdown Preview

                Intro with **bold**, *italic*, ~~legacy~~, `inlineCode()`, [Docs](./arch.md), and ![Arch Diagram](./arch.png).

                ## Feature Matrix

                | Module | Alignment | Status |
                | :--- | :---: | ---: |
                | Parser | CenterCell | 100% |
                | Preview | Ready | 100% |

                ```csharp
                var answer = 42;
                Console.WriteLine(answer);
                ```

                > [!NOTE]
                > Live preview syncs automatically.

                > [!TIP]
                > Click any heading to jump to its source line.

                > [!IMPORTANT]
                > Strictly AOT-safe and reflection-free.

                > [!WARNING]
                > Avoid editing generated output.

                > [!CAUTION]
                > Double-check destructive paths.

                > Classic blockquote note.

                - [x] Implement parser
                - [ ] Wire keyboard shortcut
                  - Nested child bullet

                1. First ordered step
                2. Second ordered step

                ---
                """);
            WriteFile(wsDir, "arch.md", "# Architecture\n\nDetails.\n");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: readmePath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.True(Workbench.IsMarkdownFilePath(readmePath));
            Assert.True(Workbench.IsMarkdownFilePath("notes.markdown"));
            Assert.True(Workbench.IsMarkdownFilePath("page.mdx"));
            Assert.True(Workbench.IsMarkdownFilePath("draft.mkd"));
            Assert.False(Workbench.IsMarkdownFilePath("Program.cs"));
            Assert.False(Workbench.IsMarkdownFilePath(null));

            Assert.False(shell.IsMarkdownPreviewOpenOnUi);
            Assert.True(shell.OpenMarkdownPreviewOnUi());
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.IsMarkdownPreviewOpenOnUi);
            Assert.True(shell.HasAttachedMarkdownPreviewBufferListener);

            var previewRoot = Assert.Single(host.FindAllBySlot("markdown-preview"));
            Assert.Equal("dark", previewRoot.GetAttribute("data-markdown-theme"));
            var header = Assert.Single(host.FindAllBySlot("markdown-preview-header"));
            Assert.Contains("预览 README.md", CollectText(header), StringComparison.Ordinal);
            Assert.Single(host.FindAllBySlot("markdown-preview-live-indicator"));
            Assert.Single(host.FindAllBySlot("markdown-preview-body"));

            // Headings
            var headings = host.FindAllBySlot("md-heading");
            Assert.Equal(2, headings.Count);
            Assert.Equal("1", headings[0].GetAttribute("data-level"));
            Assert.Equal("awacode-markdown-preview", headings[0].GetAttribute("data-slug"));
            Assert.Equal("2", headings[1].GetAttribute("data-level"));
            Assert.Equal("feature-matrix", headings[1].GetAttribute("data-slug"));

            // Table & column alignments
            Assert.Single(host.FindAllBySlot("md-table"));
            var headerCells = host.FindAllBySlot("md-table-header-cell");
            Assert.Equal(3, headerCells.Count);
            Assert.Equal("left", headerCells[0].GetAttribute("data-align"));
            Assert.Equal("center", headerCells[1].GetAttribute("data-align"));
            Assert.Equal("right", headerCells[2].GetAttribute("data-align"));

            // Alerts (all 5 GitHub kinds with distinct accent colors) & standard blockquote
            var alerts = host.FindAllBySlot("md-alert");
            Assert.Equal(5, alerts.Count);
            Assert.Equal(
                ["NOTE", "TIP", "IMPORTANT", "WARNING", "CAUTION"],
                alerts.Select(static a => a.GetAttribute("data-alert-kind") ?? string.Empty).ToArray());
            Assert.Contains("#3794ff", alerts[0].GetAttribute("style") ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#3fb950", alerts[1].GetAttribute("style") ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#a371f7", alerts[2].GetAttribute("style") ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#d29922", alerts[3].GetAttribute("style") ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#f85149", alerts[4].GetAttribute("style") ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Single(host.FindAllBySlot("md-blockquote"));

            // Task items, inline code, links, images, horizontal rule, fenced code block
            var taskItems = host.FindAllBySlot("md-task-item");
            Assert.Equal(2, taskItems.Count);
            Assert.Equal("true", taskItems[0].GetAttribute("data-checked"));
            Assert.Contains("☑", CollectText(taskItems[0]), StringComparison.Ordinal);
            Assert.Equal("false", taskItems[1].GetAttribute("data-checked"));
            Assert.Contains("☐", CollectText(taskItems[1]), StringComparison.Ordinal);

            Assert.NotEmpty(host.FindAllBySlot("md-inline-code"));
            Assert.Single(host.FindAllBySlot("md-link"));
            Assert.Single(host.FindAllBySlot("md-image"));
            Assert.Single(host.FindAllBySlot("md-hr"));

            var codeBlock = Assert.Single(host.FindAllBySlot("md-code-block"));
            Assert.Equal("csharp", codeBlock.GetAttribute("data-language"));
            Assert.Contains("var answer = 42;", CollectText(codeBlock), StringComparison.Ordinal);

            // Click H2 heading -> syncs exact source line in editor!
            int expectedH2Line = int.Parse(headings[1].GetAttribute("data-source-line")!);
            host.Click(headings[1]);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(expectedH2Line, shell.LastMarkdownPreviewSyncedLine);
            Assert.Equal(expectedH2Line, shell.MarkdownPreviewState.Peek()!.SourceTab.Selections[0].PositionLineNumber);

            // Click header "跳转源码" button -> syncs source line cleanly.
            var syncBtn = Assert.Single(host.FindAllBySlot("markdown-preview-sync-source"));
            host.Click(syncBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(expectedH2Line, shell.LastMarkdownPreviewSyncedLine);

            // Click code copy button -> copies code safely and flips badge to "已复制"!
            var copyBtn = Assert.Single(host.FindAllBySlot("md-code-copy"));
            host.Click(copyBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("var answer = 42;\nConsole.WriteLine(answer);", shell.LastMarkdownPreviewCopiedCode);
            Assert.Equal(shell.LastMarkdownPreviewCopiedCode, shell.LastCopiedClipboardText);
            var copyBtnAfter = Assert.Single(host.FindAllBySlot("md-code-copy"));
            Assert.Equal("true", copyBtnAfter.GetAttribute("data-copied"));
            Assert.Contains("已复制", CollectText(copyBtnAfter), StringComparison.Ordinal);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MarkdownPreviewView_LiveBufferEdit_UpdatesRenderedPreviewAutomatically() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-live-edit");
            var wsDir = CreateDir("ws-live-edit");
            var mdPath = WriteFile(wsDir, "Notes.md", "# Initial Heading\n\nOriginal paragraph.\n");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: mdPath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.OpenMarkdownPreviewOnUi());
            await ui.DrainUiAsync(host, shell);

            var bodyBefore = CollectText(Assert.Single(host.FindAllBySlot("markdown-preview-body")));
            Assert.Contains("Initial Heading", bodyBefore, StringComparison.Ordinal);
            Assert.Contains("Original paragraph.", bodyBefore, StringComparison.Ordinal);

            // Mutate the open EditorTab's live EditorDocument buffer directly.
            var sourceTab = shell.MarkdownPreviewState.Peek()!.SourceTab;
            long revBefore = shell.MarkdownPreviewContentRevisionState.Peek();
            ReplaceBufferText(sourceTab.Session.Buffer, """
                # Live Reloaded Heading

                > [!TIP]
                > Instant reactive preview update!

                - [x] Verified live edit sync
                """);

            await ui.WaitUntilAsync(
                host,
                () => shell.MarkdownPreviewContentRevisionState.Peek() > revBefore &&
                      CollectText(host.FindAllBySlot("markdown-preview-body").Single()).Contains("Live Reloaded Heading", StringComparison.Ordinal));
            await ui.DrainUiAsync(host, shell);

            var bodyAfter = CollectText(Assert.Single(host.FindAllBySlot("markdown-preview-body")));
            Assert.Contains("Live Reloaded Heading", bodyAfter, StringComparison.Ordinal);
            Assert.Contains("Instant reactive preview update!", bodyAfter, StringComparison.Ordinal);
            Assert.DoesNotContain("Original paragraph.", bodyAfter, StringComparison.Ordinal);

            var tipAlert = Assert.Single(host.FindAllBySlot("md-alert"));
            Assert.Equal("TIP", tipAlert.GetAttribute("data-alert-kind"));
            var task = Assert.Single(host.FindAllBySlot("md-task-item"));
            Assert.Equal("true", task.GetAttribute("data-checked"));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MarkdownPreviewView_LiveThemeSwitch_UpdatesDarkLightAndHighContrastCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-theme");
            var wsDir = CreateDir("ws-theme");
            var mdPath = WriteFile(wsDir, "ThemeDoc.md", "# Theme Parity\n\nParagraph text with `code`.\n");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: mdPath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.OpenMarkdownPreviewOnUi());
            await ui.DrainUiAsync(host, shell);

            // 1. Dark Modern
            var darkRoot = Assert.Single(host.FindAllBySlot("markdown-preview"));
            Assert.Equal("dark", darkRoot.GetAttribute("data-markdown-theme"));
            var darkStyle = darkRoot.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#1f1f1f", darkStyle, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#cccccc", darkStyle, StringComparison.OrdinalIgnoreCase);
            using (var darkBmp = host.RenderBitmap())
            {
                var (darkPx, lightPx) = SampleBrightnessCounts(darkBmp, darkRoot);
                Assert.True(darkPx > lightPx * 3, $"Expected dark preview surface in Dark Modern, got dark={darkPx}, light={lightPx}");
            }

            // 2. Switch live to Default Light Modern
            shell.ApplyLiveThemeOverrideOnUi("Default Light Modern");
            await ui.DrainUiAsync(host, shell);

            var lightRoot = Assert.Single(host.FindAllBySlot("markdown-preview"));
            Assert.Equal("light", lightRoot.GetAttribute("data-markdown-theme"));
            var lightStyle = lightRoot.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#ffffff", lightStyle, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#24292f", lightStyle, StringComparison.OrdinalIgnoreCase);
            using (var lightBmp = host.RenderBitmap())
            {
                var (darkPx, lightPx) = SampleBrightnessCounts(lightBmp, lightRoot);
                Assert.True(lightPx > darkPx * 3, $"Expected bright white surface in Light Modern, got light={lightPx}, dark={darkPx}");
            }

            // 3. Switch live to Default High Contrast
            shell.ApplyLiveThemeOverrideOnUi("Default High Contrast");
            await ui.DrainUiAsync(host, shell);

            var hcRoot = Assert.Single(host.FindAllBySlot("markdown-preview"));
            Assert.Equal("hc", hcRoot.GetAttribute("data-markdown-theme"));
            var hcStyle = hcRoot.GetAttribute("style") ?? string.Empty;
            Assert.Contains("#000000", hcStyle, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#ffffff", hcStyle, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("#6fc3df", hcStyle, StringComparison.OrdinalIgnoreCase);
            using (var hcBmp = host.RenderBitmap())
            {
                var (darkPx, lightPx) = SampleBrightnessCounts(hcBmp, hcRoot);
                Assert.True(darkPx > lightPx * 3, $"Expected pure black surface in High Contrast, got dark={darkPx}, light={lightPx}");
            }

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MarkdownPreviewView_RelativeLinkOpensTargetFileInWorkbench_AndInternalAnchorSyncsSourceLine() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-links");
            var wsDir = CreateDir("ws-links");
            var archPath = WriteFile(wsDir, "arch.md", "# Architecture\n\n## Core Layer\n\nClean separation.\n");
            var readmePath = WriteFile(wsDir, "README.md", """
                # Home

                Read [Arch](./arch.md) or jump to [Details](#details).

                Line filler 1.

                Line filler 2.

                ## Details

                Target section body.
                """);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: readmePath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.OpenMarkdownPreviewOnUi());
            await ui.DrainUiAsync(host, shell);

            // 1. Clicking `#details` anchor resolves internally & syncs source line to `## Details` (line 9).
            var anchorLink = host.FindAllBySlot("md-link")
                .Single(e => string.Equals(e.GetAttribute("data-url"), "#details", StringComparison.Ordinal));
            host.Click(anchorLink);
            await ui.WaitUntilAsync(host, () => shell.LastMarkdownPreviewSyncedLine == 9);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("details", shell.MarkdownPreviewActiveAnchorSlugState.Peek());

            // 2. Directory-traversal and unsafe URI schemes are safely rejected.
            Assert.False(await ui.PumpWhileWaitingAsync(host, shell.OpenMarkdownPreviewLinkAsync("../../../etc/passwd")));
            Assert.False(await ui.PumpWhileWaitingAsync(host, shell.OpenMarkdownPreviewLinkAsync("javascript:alert(1)")));
            Assert.False(await ui.PumpWhileWaitingAsync(host, shell.OpenMarkdownPreviewLinkAsync("./does-not-exist.md")));
            Assert.True(Documents.PathComparer.Equals(shell.ActiveDocument!.Path, readmePath));

            // 3. Clicking relative link `[Arch](./arch.md)` opens `arch.md` in Workbench!
            var archLink = host.FindAllBySlot("md-link")
                .Single(e => string.Equals(e.GetAttribute("data-url"), "./arch.md", StringComparison.Ordinal));
            host.Click(archLink);

            await ui.WaitUntilAsync(
                host,
                () => shell.ActiveDocument is not null &&
                      Documents.PathComparer.Equals(shell.ActiveDocument.Path, archPath),
                TimeSpan.FromSeconds(8));
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.TabCount >= 2);
            Assert.True(Documents.PathComparer.Equals(shell.ActiveDocument!.Path, archPath));

            // 4. Relative link with `#heading` fragment navigates to exact target line inside target file.
            Assert.True(await ui.PumpWhileWaitingAsync(host, shell.OpenMarkdownPreviewLinkAsync("./arch.md#core-layer")));
            await ui.DrainUiAsync(host, shell);
            Assert.True(Documents.PathComparer.Equals(shell.ActiveDocument!.Path, archPath));
            var archEditor = shell.ActiveEditor;
            Assert.NotNull(archEditor);
            Assert.Equal(3, archEditor!.GetSelections()[0].PositionLineNumber);

            // 5. Rebinding preview onto arch.md detaches README.md listener cleanly without leaking.
            var readmeTab = shell.MarkdownPreviewState.Peek()!.SourceTab;
            Assert.True(shell.OpenMarkdownPreviewOnUi());
            await ui.DrainUiAsync(host, shell);
            Assert.True(Documents.PathComparer.Equals(shell.MarkdownPreviewState.Peek()!.FilePath, archPath));
            long revAfterRebind = shell.MarkdownPreviewContentRevisionState.Peek();
            ReplaceBufferText(readmeTab.Session.Buffer, "# Detached Old Tab Edit\n");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(revAfterRebind, shell.MarkdownPreviewContentRevisionState.Peek());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // Regression for https://github.com/AwAUI/AwA.Code/issues/7
    [Fact]
    public Task MarkdownPreviewView_GoToSourceAndHeadingClick_ActivateHiddenSourceTab() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-goto-source");
            var wsDir = CreateDir("ws-goto-source");
            var otherPath = WriteFile(wsDir, "other.txt", "plain text\n");
            var filler = string.Concat(Enumerable.Range(1, 6).Select(static i => $"Filler line {i}.\n\n"));
            var readmePath = WriteFile(wsDir, "README.md", "# Home\n\nJump to [Details](#details).\n\n" + filler +"## Details\n\nTarget section body.\n");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: readmePath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.OpenMarkdownPreviewOnUi(toSide: true));
            await ui.DrainUiAsync(host, shell);
            var sourceTab = shell.MarkdownPreviewState.Peek()!.SourceTab;

            bool IsActive(string path) =>
                shell.ActiveDocument is { } doc && Documents.PathComparer.Equals(doc.Path, path);

            // 1. Hide the source tab behind another file, then click the H2 heading in the preview:
            //    the source tab comes back to the front at the heading's line.
            shell.OpenDocumentWithLifecycleOnUi(otherPath);
            await ui.WaitUntilAsync(host, () => IsActive(otherPath));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsMarkdownPreviewOpenOnUi);

            var details = host.FindAllBySlot("md-heading")
                .Single(e => string.Equals(e.GetAttribute("data-slug"), "details", StringComparison.Ordinal));
            int detailsLine = int.Parse(details.GetAttribute("data-source-line")!, System.Globalization.CultureInfo.InvariantCulture);
            host.Click(details);
            await ui.WaitUntilAsync(host, () => IsActive(readmePath));
            await ui.DrainUiAsync(host, shell);
            Assert.Same(sourceTab, shell.ActiveTabState.Peek());
            Assert.Equal(detailsLine, sourceTab.Selections[0].PositionLineNumber);
            Assert.NotNull(sourceTab.View);
            Assert.Equal(detailsLine, sourceTab.View!.GetSelections()[0].PositionLineNumber);

            // 2. Hide it again and use the header "Go to Source" button.
            shell.OpenDocumentWithLifecycleOnUi(otherPath);
            await ui.WaitUntilAsync(host, () => IsActive(otherPath));
            await ui.DrainUiAsync(host, shell);

            host.Click(Assert.Single(host.FindAllBySlot("markdown-preview-sync-source")));
            await ui.WaitUntilAsync(host, () => IsActive(readmePath));
            await ui.DrainUiAsync(host, shell);
            int synced = Assert.IsType<int>(shell.LastMarkdownPreviewSyncedLine);
            Assert.Same(sourceTab, shell.ActiveTabState.Peek());
            Assert.Equal(synced, sourceTab.Selections[0].PositionLineNumber);
            Assert.Equal(synced, shell.ActiveEditor!.GetSelections()[0].PositionLineNumber);

            // 3. In-preview `#anchor` links still only sync the hidden source; they never steal the tab.
            sourceTab.ApplySelections([ExtensionSelection.Collapsed(1, 1)]);
            shell.OpenDocumentWithLifecycleOnUi(otherPath);
            await ui.WaitUntilAsync(host, () => IsActive(otherPath));
            await ui.DrainUiAsync(host, shell);

            host.Click(host.FindAllBySlot("md-link")
                .Single(e => string.Equals(e.GetAttribute("data-url"), "#details", StringComparison.Ordinal)));
            await ui.WaitUntilAsync(host, () => sourceTab.Selections[0].PositionLineNumber == detailsLine);
            await ui.DrainUiAsync(host, shell);
            Assert.True(IsActive(otherPath));

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MarkdownPreviewView_ClosingPreviewUnsubscribesBufferListener_WithZeroLeaks() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-close-leak");
            var wsDir = CreateDir("ws-close-leak");
            var mdPath = WriteFile(wsDir, "Guide.md", "# Guide\n\nBody.\n");

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: mdPath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Toggle open
            shell.ToggleMarkdownPreviewOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsMarkdownPreviewOpenOnUi);
            Assert.True(shell.HasAttachedMarkdownPreviewBufferListener);
            var sourceTab = shell.MarkdownPreviewState.Peek()!.SourceTab;
            Assert.Single(host.FindAllBySlot("markdown-preview"));

            // Close via header close button
            host.Click(Assert.Single(host.FindAllBySlot("markdown-preview-close")));
            await ui.DrainUiAsync(host, shell);

            Assert.False(shell.IsMarkdownPreviewOpenOnUi);
            Assert.False(shell.HasAttachedMarkdownPreviewBufferListener);
            Assert.Empty(host.FindAllBySlot("markdown-preview"));

            // Subsequent buffer edits MUST NOT fire leaked listener or bump revision!
            long revisionAfterClose = shell.MarkdownPreviewContentRevisionState.Peek();
            ReplaceBufferText(sourceTab.Session.Buffer, "# Edited After Close\n\nNo leak!\n");
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(revisionAfterClose, shell.MarkdownPreviewContentRevisionState.Peek());
            Assert.False(shell.HasAttachedMarkdownPreviewBufferListener);

            // Toggle open again -> sees latest buffer text, then DisposeMarkdownPreviewOnUi cleans up.
            shell.ToggleMarkdownPreviewOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsMarkdownPreviewOpenOnUi);
            Assert.Contains("Edited After Close", CollectText(Assert.Single(host.FindAllBySlot("markdown-preview-body"))), StringComparison.Ordinal);

            shell.DisposeMarkdownPreviewOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsMarkdownPreviewOpenOnUi);
            Assert.False(shell.HasAttachedMarkdownPreviewBufferListener);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public void ScrollSyncMapper_MapsSourceLinesAndPreviewOffsetsBidirectionally_WithPiecewiseAnchors()
    {
        MarkdownScrollAnchor[] anchors =
        [
            new(StartLine: 1, EndLine: 2, TopPx: 0, BottomPx: 60),
            new(StartLine: 4, EndLine: 10, TopPx: 80, BottomPx: 320),
            new(StartLine: 12, EndLine: 20, TopPx: 350, BottomPx: 950),
            new(StartLine: 22, EndLine: 30, TopPx: 980, BottomPx: 1400),
        ];

        const int totalLines = 30;
        const double contentH = 1400;
        const double viewportH = 400; // maxScrollY = 1000

        // Top & bottom endpoints clamp cleanly.
        Assert.Equal(0.0, MarkdownScrollSyncMapper.MapSourceLineToPreviewScrollTop(1.0, totalLines, anchors, contentH, viewportH));
        Assert.Equal(1000.0, MarkdownScrollSyncMapper.MapSourceLineToPreviewScrollTop(30.0, totalLines, anchors, contentH, viewportH));
        Assert.Equal(1.0, MarkdownScrollSyncMapper.MapPreviewScrollTopToSourceLine(0.0, totalLines, anchors, contentH, viewportH));
        Assert.Equal(30.0, MarkdownScrollSyncMapper.MapPreviewScrollTopToSourceLine(1000.0, totalLines, anchors, contentH, viewportH));

        // Exact anchor alignment & round-trip monotonicity.
        double yAtLine12 = MarkdownScrollSyncMapper.MapSourceLineToPreviewScrollTop(12.0, totalLines, anchors, contentH, viewportH);
        Assert.Equal(350.0, yAtLine12, precision: 2);
        double roundTripLine12 = MarkdownScrollSyncMapper.MapPreviewScrollTopToSourceLine(yAtLine12, totalLines, anchors, contentH, viewportH);
        Assert.Equal(12.0, roundTripLine12, precision: 2);

        // Mid-block linear interpolation.
        double yAtLine16 = MarkdownScrollSyncMapper.MapSourceLineToPreviewScrollTop(16.0, totalLines, anchors, contentH, viewportH);
        Assert.True(yAtLine16 > 350.0 && yAtLine16 < 950.0);
        double roundTripLine16 = MarkdownScrollSyncMapper.MapPreviewScrollTopToSourceLine(yAtLine16, totalLines, anchors, contentH, viewportH);
        Assert.Equal(16.0, roundTripLine16, precision: 1);

        // Proportional fallback when no rendered anchors are available.
        double fallbackY = MarkdownScrollSyncMapper.MapSourceLineToPreviewScrollTop(15.5, totalLines, [], contentH, viewportH);
        Assert.Equal(500.0, fallbackY, precision: 2);
        double fallbackLine = MarkdownScrollSyncMapper.MapPreviewScrollTopToSourceLine(500.0, totalLines, [], contentH, viewportH);
        Assert.Equal(15.5, fallbackLine, precision: 2);
    }

    [Fact]
    public Task MarkdownPreviewView_BidirectionalScrollSync_SyncsEditorToPreviewAndPreviewToEditorWithoutFocusSteal() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-scroll-sync");
            var wsDir = CreateDir("ws-scroll-sync");

            var sb = new StringBuilder();
            for (int section = 1; section <= 24; section++)
            {
                sb.AppendLine($"## Section {section}");
                sb.AppendLine();
                for (int p = 1; p <= 3; p++)
                {
                    sb.AppendLine($"Paragraph {p} of section {section} with enough descriptive text to ensure realistic rendered height inside the Markdown preview viewport.");
                    sb.AppendLine();
                }
            }

            var mdPath = WriteFile(wsDir, "LongDoc.md", sb.ToString());

            using var host = new ArcTestHost(1360, 760);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: mdPath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.OpenMarkdownPreviewOnUi(tab: null, toSide: true));
            await ui.DrainUiAsync(host, shell);
            var sourceTab = shell.MarkdownPreviewState.Peek()!.SourceTab;

            var previewBody = Assert.Single(host.FindAllBySlot("markdown-preview-body"));
            var scrollController = previewBody.ScrollController;
            Assert.NotNull(scrollController);
            Assert.True(scrollController!.MaxOffset.Y > 200f, $"Expected scrollable preview, got MaxOffset.Y={scrollController.MaxOffset.Y}");

            // 1. Editor -> Preview scroll sync: scroll source editor to mid-document and trigger sync.
            Assert.True(sourceTab.RevealLineAtTopForScrollSync(110));
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.SyncMarkdownPreviewToSourceEditorViewportOnUi(sourceTab, force: true));
            await ui.DrainUiAsync(host, shell);

            double syncedPreviewOffsetY = scrollController.OffsetY;
            Assert.True(syncedPreviewOffsetY > 100.0, $"Expected preview to scroll down, got OffsetY={syncedPreviewOffsetY}");
            Assert.NotNull(shell.LastMarkdownPreviewSyncedFromEditorLine);
            Assert.True(shell.LastMarkdownPreviewSyncedFromEditorLine!.Value > 50.0);

            // Echo guard: programmatic preview scroll must not bounce back into source editor.
            Assert.Null(shell.LastMarkdownSourceSyncedFromPreviewLine);

            // 2. Preview -> Editor scroll sync: wait past the echo-guard window and scroll preview near the bottom.
            await Task.Delay(300);
            int originalCursorLine = sourceTab.CursorLine.Peek();
            double nearBottomY = scrollController.MaxOffset.Y * 0.85;
            scrollController.JumpTo(0, nearBottomY);
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.LastMarkdownSourceSyncedFromPreviewLine is > 120);

            int syncedSourceLine = shell.LastMarkdownSourceSyncedFromPreviewLine!.Value;
            Assert.True(syncedSourceLine > 120, $"Expected source editor to scroll past line 120, got {syncedSourceLine}");
            double? editorTopAfterPreviewScroll = sourceTab.CaptureTopVisibleLine();
            Assert.NotNull(editorTopAfterPreviewScroll);
            Assert.True(editorTopAfterPreviewScroll!.Value > 100.0, $"Expected source viewport top > 100, got {editorTopAfterPreviewScroll}");

            // Preview scrolling must preserve cursor selection (not move cursor to scrolled line).
            Assert.Equal(originalCursorLine, sourceTab.CursorLine.Peek());

            shell.DisposeMarkdownPreviewOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public void BlockEditor_ExtractsReplacesTogglesAndAppends_PreservingEolAndLineSpans()
    {
        var crlfDoc = "# Title\r\n\r\nFirst **bold** line\r\n\r\n- [ ] Task one\r\n- [x] Task two\r\n";

        // Extract & replace only line 3 while preserving CRLF.
        var region = MarkdownBlockEditor.ExtractRegion(crlfDoc, 3, 3);
        Assert.Equal("First **bold** line", region.SourceSlice);
        Assert.Equal("\r\n", region.Eol);

        var rep = MarkdownBlockEditor.ComputeLineRangeReplacement(crlfDoc, 3, 3, "Updated line 1\nUpdated line 2");
        Assert.True(rep.HasChange);
        Assert.Equal(3, rep.StartLine);
        Assert.Equal(4, rep.NewEndLine);
        Assert.Contains("\r\n", rep.ReplacementText, StringComparison.Ordinal);
        var updated = MarkdownBlockEditor.ApplyReplacement(crlfDoc, rep);
        Assert.Equal("# Title\r\n\r\nUpdated line 1\r\nUpdated line 2\r\n\r\n- [ ] Task one\r\n- [x] Task two\r\n", updated);

        // No-op replacement reports HasChange = false.
        var noOp = MarkdownBlockEditor.ComputeLineRangeReplacement(crlfDoc, 3, 3, "First **bold** line");
        Assert.False(noOp.HasChange);

        // Task checkbox toggles [ ] <-> [x] cleanly.
        var checkToggle = MarkdownBlockEditor.ComputeTaskCheckboxToggle(crlfDoc, 5);
        Assert.True(checkToggle.HasChange);
        var checkedDoc = MarkdownBlockEditor.ApplyReplacement(crlfDoc, checkToggle);
        Assert.Contains("- [x] Task one", checkedDoc, StringComparison.Ordinal);

        var uncheckToggle = MarkdownBlockEditor.ComputeTaskCheckboxToggle(crlfDoc, 6);
        Assert.True(uncheckToggle.HasChange);
        var uncheckedDoc = MarkdownBlockEditor.ApplyReplacement(crlfDoc, uncheckToggle);
        Assert.Contains("- [ ] Task two", uncheckedDoc, StringComparison.Ordinal);

        // Append block separates cleanly from existing content.
        var (appendEdit, newStart, newEnd) = MarkdownBlockEditor.ComputeAppendBlock("# Hello", "New paragraph");
        Assert.True(appendEdit.HasChange);
        Assert.Equal(3, newStart);
        Assert.Equal(3, newEnd);
        Assert.Equal("# Hello\n\nNew paragraph", MarkdownBlockEditor.ApplyReplacement("# Hello", appendEdit));
    }

    [Fact]
    public Task MarkdownLiveEditor_ExpandsOnlySelectedMinimalRegion_EditsBufferLive_AndTogglesTasks() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateDir("profile-live-editor");
            var wsDir = CreateDir("ws-live-editor");
            var initialMd =
                """
                # Welcome

                Original paragraph with **bold**.

                - First item
                - Second item
                - [ ] Ship live editor

                ```csharp
                Console.WriteLine(42);
                ```
                """;
            var mdPath = WriteFile(wsDir, "LiveEdit.md", initialMd);

            using var host = new ArcTestHost(1360, 860);
            var shell = CreateWorkbench(profileDir, wsDir, initialPath: mdPath);
            host.Mount(new MarkdownPreviewHostHarness(shell));
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // Open Live Markdown Editor (side-by-side so header toggle is also mounted).
            Assert.True(shell.OpenMarkdownEditorOnUi(tab: null, toSide: true));
            await ui.DrainUiAsync(host, shell);

            var previewRoot = Assert.Single(host.FindAllBySlot("markdown-preview"));
            Assert.Equal("true", previewRoot.GetAttribute("data-live-editor"));
            Assert.Empty(host.FindAllBySlot("md-inline-editor"));
            Assert.Single(host.FindAllBySlot("md-heading"));
            Assert.Single(host.FindAllBySlot("md-paragraph"));
            Assert.Single(host.FindAllBySlot("md-code-block"));

            var sourceTab = shell.MarkdownPreviewState.Peek()!.SourceTab;

            // 1. Clicking ONLY the paragraph expands ONLY that paragraph into raw Markdown;
            //    heading, list, and code block remain rendered.
            var paragraphEl = Assert.Single(host.FindAllBySlot("md-paragraph"));
            host.Click(paragraphEl);
            await ui.DrainUiAsync(host, shell);

            var inlineEditor = Assert.Single(host.FindAllBySlot("md-inline-editor"));
            Assert.Equal("3", inlineEditor.GetAttribute("data-source-line"));
            Assert.Equal("3", inlineEditor.GetAttribute("data-source-end-line"));
            Assert.Empty(host.FindAllBySlot("md-paragraph"));
            Assert.Single(host.FindAllBySlot("md-heading"));
            Assert.Single(host.FindAllBySlot("md-code-block"));

            // Live edits update the real EditorDocument buffer immediately.
            Assert.True(shell.UpdateMarkdownInlineEditDraftOnUi("Edited **live** paragraph!\nSecond edited line."));
            await ui.DrainUiAsync(host, shell);

            var liveText = sourceTab.Session.Buffer.GetText();
            Assert.Contains("Edited **live** paragraph!", liveText, StringComparison.Ordinal);
            Assert.Contains("Second edited line.", liveText, StringComparison.Ordinal);
            Assert.Single(host.FindAllBySlot("md-inline-editor"));
            Assert.Equal("4", Assert.Single(host.FindAllBySlot("md-inline-editor")).GetAttribute("data-source-end-line"));

            // Clicking Done collapses the inline editor back into rich Markdown preview.
            host.Click(Assert.Single(host.FindAllBySlot("md-inline-editor-done")));
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.FindAllBySlot("md-inline-editor"));
            Assert.Contains("Edited live paragraph!", CollectText(Assert.Single(host.FindAllBySlot("markdown-preview-body"))), StringComparison.Ordinal);

            // 2. Minimal-region list editing: editing a single list item leaves sibling list items rendered!
            var listItems = host.FindAllBySlot("md-list-item");
            Assert.Equal(2, listItems.Count);
            var secondItemLine = int.Parse(listItems[1].GetAttribute("data-source-line")!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(shell.BeginMarkdownInlineEditOnUi(secondItemLine, secondItemLine));
            await ui.DrainUiAsync(host, shell);

            var listInlineEditor = Assert.Single(host.FindAllBySlot("md-inline-editor"));
            Assert.Equal("true", listInlineEditor.GetAttribute("data-inline-list-item"));
            // First list item and task item remain rendered alongside the single expanded item!
            Assert.Single(host.FindAllBySlot("md-list-item"));
            Assert.Single(host.FindAllBySlot("md-task-item"));

            Assert.True(shell.UpdateMarkdownInlineEditDraftOnUi("- Second item updated"));
            shell.CommitMarkdownInlineEditOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Contains("- Second item updated", sourceTab.Session.Buffer.GetText(), StringComparison.Ordinal);
            Assert.Equal(2, host.FindAllBySlot("md-list-item").Count);

            // 3. Direct 1-click task checkbox toggle updates [ ] -> [x] in source buffer.
            var checkboxBtn = Assert.Single(host.FindAllBySlot("md-task-checkbox"));
            host.Click(checkboxBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.Contains("- [x] Ship live editor", sourceTab.Session.Buffer.GetText(), StringComparison.Ordinal);
            Assert.Equal("true", Assert.Single(host.FindAllBySlot("md-task-item")).GetAttribute("data-checked"));

            // 4. Append new block via append zone opens a fresh inline editor at end of document.
            host.Click(Assert.Single(host.FindAllBySlot("markdown-editor-append-block")));
            await ui.DrainUiAsync(host, shell);
            Assert.Single(host.FindAllBySlot("md-inline-editor"));
            Assert.True(shell.UpdateMarkdownInlineEditDraftOnUi("## Appended Section"));
            shell.CommitMarkdownInlineEditOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Contains("## Appended Section", sourceTab.Session.Buffer.GetText(), StringComparison.Ordinal);
            Assert.Equal(2, host.FindAllBySlot("md-heading").Count);

            // 5. Mode toggle switches back to Read-Only Preview cleanly.
            host.Click(Assert.Single(host.FindAllBySlot("markdown-editor-mode-toggle")));
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsMarkdownLiveEditorModeOnUi);
            Assert.Equal("false", Assert.Single(host.FindAllBySlot("markdown-preview")).GetAttribute("data-live-editor"));

            shell.DisposeMarkdownPreviewOnUi();
            await ui.DrainUiAsync(host, shell);
            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // =========================================================================
    // Test Harness & Helpers
    // =========================================================================

    /// <summary>
    /// Side-by-side host harness mounting <see cref="MarkdownPreviewView"/> alongside <see cref="Workbench"/>
    /// without editing <c>Workbench.Layout.cs</c>.
    /// </summary>
    private sealed partial class MarkdownPreviewHostHarness(Workbench shell) : Component
    {
        protected override Node Build()
        {
            var children = new NodeList
            {
                new Div
                {
                    Style = "flex:1;min-width:0;height:100%;display:flex;flex-direction:column;",
                    Children = [shell],
                },
            };

            if (shell.MarkdownPreviewState.Value is not null)
            {
                children.Add(new Div
                {
                    Style = "width:540px;height:100%;flex-shrink:0;display:flex;flex-direction:column;",
                    Children = [new MarkdownPreviewView(shell)],
                });
            }

            return new Div
            {
                Style = "width:100%;height:100%;display:flex;flex-direction:row;overflow:hidden;",
                Children = children,
            };
        }
    }

    private static void ReplaceBufferText(EditorDocument buffer, string newText)
    {
        int endLine = Math.Max(1, buffer.LineCount);
        int endCol = buffer.GetLineMaxColumn(endLine);
        var batch = new EditorDocumentEditBatch(
            buffer.Version,
            [new EditorDocumentEdit(1, 1, endLine, endCol, newText)])
        {
            Source = "test.markdown_edit",
        };
        var result = buffer.ApplyEdits(batch);
        Assert.True(result.Applied, result.Message);
    }

    private static (int DarkPixels, int LightPixels) SampleBrightnessCounts(Bitmap bitmap, Element el)
    {
        var rect = el.GetBoundingClientRect();
        Assert.True(rect.IsFinite && rect.Width > 4f && rect.Height > 4f, $"Element rect invalid: {rect}");

        int x0 = Math.Clamp((int)MathF.Ceiling(rect.Left) + 4, 0, Math.Max(0, bitmap.Width - 1));
        int y0 = Math.Clamp((int)MathF.Ceiling(rect.Top) + 44, 0, Math.Max(0, bitmap.Height - 1));
        int x1 = Math.Clamp((int)MathF.Floor(rect.Right) - 4, x0, bitmap.Width);
        int y1 = Math.Clamp((int)MathF.Floor(rect.Bottom) - 4, y0, bitmap.Height);

        int dark = 0;
        int light = 0;
        bool bgra = bitmap.Format == PixelFormat.Bgra8888;
        for (int y = y0; y < y1; y += 6)
        {
            var row = bitmap.GetRow(y);
            for (int x = x0; x < x1; x += 6)
            {
                int o = x * 4;
                if (o + 3 >= row.Length)
                    continue;
                byte r = bgra ? row[o + 2] : row[o];
                byte g = row[o + 1];
                byte b = bgra ? row[o] : row[o + 2];
                int luma = (r * 299 + g * 587 + b * 114) / 1000;
                if (luma < 100) dark++;
                else if (luma > 215) light++;
            }
        }
        return (dark, light);
    }

    private string CreateDir(string name)
    {
        var path = Path.Combine(tempRoot.FullName, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, Utf8NoBom);
        return full;
    }

    private static string CollectText(Element el)
    {
        var sb = new StringBuilder();
        Walk(el, sb);
        return sb.ToString();

        static void Walk(Element node, StringBuilder acc)
        {
            if (!string.IsNullOrEmpty(node.TextContent))
            {
                if (acc.Length > 0) acc.Append(' ');
                acc.Append(node.TextContent);
            }
            foreach (var child in node.Children)
                Walk(child, acc);
        }
    }

    private static Workbench CreateWorkbench(string profileDir, string workspaceDir, string? initialPath = null) =>
        new(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath ?? workspaceDir,
            ProfileDirectory = profileDir,
            DisableExtensionHost = true,
            IsWorkspaceTrusted = true,
            DisableConfigurationWatching = true,
            ConfigurationDebounceDelay = TimeSpan.FromMilliseconds(20),
        });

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
            Name = "p20b-markdown-preview-ui-test",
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
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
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
}
