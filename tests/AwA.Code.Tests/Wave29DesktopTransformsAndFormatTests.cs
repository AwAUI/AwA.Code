using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Formatting;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave29DesktopTransformsAndFormatTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. Line Transforms (All 6 Operations + Range/Caret Rules + Single-Step Undo)
    // -------------------------------------------------------------------------

    [Fact]
    public Task LineTransforms_AllSixOperations_WholeDocumentAndLineRangeSelection_RestoreExactOriginalOnSingleUndo() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-line-transforms-ws-").FullName;
            var initial = "delta  \ncharlie\t\nalpha\ncharlie\t\nbravo \n";
            var filePath = WriteWorkspaceFile(wsDir, "notes.txt", initial);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var tab = shell.ActiveTabState.Peek()!;
            var buffer = tab.Session.Buffer;
            Assert.Equal(initial, buffer.GetText());

            // 1a) SortLinesAscending (whole document with caret-only selection) + single-step Undo.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 1)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.SortLinesAscending, out bool changed));
            Assert.True(changed);
            Assert.Equal("alpha\nbravo \ncharlie\t\ncharlie\t\ndelta  \n", buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());
            Assert.False(tab.Document.Dirty);

            // 1b) SortLinesAscending on multi-line selection ending at column 1 of line 4 (excludes line 4, matching VS Code).
            tab.ApplySelections([new ExtensionSelection(2, 1, 4, 1)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.SortLinesAscending, out changed));
            Assert.True(changed);
            Assert.Equal("delta  \nalpha\ncharlie\t\ncharlie\t\nbravo \n", buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 2) SortLinesDescending (whole document) + single-step Undo.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 1)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.SortLinesDescending, out changed));
            Assert.True(changed);
            Assert.Equal("delta  \ncharlie\t\ncharlie\t\nbravo \nalpha\n", buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 3) DeleteDuplicateLines (whole document) + single-step Undo.
            tab.ApplySelections([ExtensionSelection.Collapsed(2, 3)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.DeleteDuplicateLines, out changed));
            Assert.True(changed);
            Assert.Equal("delta  \ncharlie\t\nalpha\nbravo \n", buffer.GetText());
            // Re-running on deduplicated text is a clean no-op.
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.DeleteDuplicateLines, out changed));
            Assert.False(changed);
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 4) ReverseLines (whole document) + single-step Undo.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 1)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.ReverseLines, out changed));
            Assert.True(changed);
            Assert.Equal("bravo \ncharlie\t\nalpha\ncharlie\t\ndelta  \n", buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 5a) JoinLines with single caret on line 1 joins lines 1 and 2 only + single-step Undo.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 2)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.JoinLines, out changed));
            Assert.True(changed);
            Assert.Equal("delta charlie\nalpha\ncharlie\t\nbravo \n", buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 5b) JoinLines with multi-line selection (lines 2..4, ending at line 5 col 1) joins lines 2..4 only.
            tab.ApplySelections([new ExtensionSelection(2, 1, 5, 1)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.JoinLines, out changed));
            Assert.True(changed);
            Assert.Equal("delta  \ncharlie alpha charlie\nbravo \n", buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 6) TrimTrailingWhitespace (whole document) + single-step Undo.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 1)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TrimTrailingWhitespace, out changed));
            Assert.True(changed);
            Assert.Equal("delta\ncharlie\nalpha\ncharlie\nbravo\n", buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());
            Assert.False(tab.Document.Dirty);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 2. Case Transforms (Selected Spans, Multi-Cursor Atomic Undo, Caret-Word Expansion)
    // -------------------------------------------------------------------------

    [Fact]
    public Task CharacterCaseTransforms_SelectedSpansMultiCursorAndCaretWordExpansion_RestoreExactOriginalOnSingleUndo() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-case-transforms-ws-").FullName;
            var initial =
                "const parseHTMLDocument = my_var_name;\n" +
                "const my-kebab-var = hello_world;\n" +
                "   spaced   words   \n";
            var filePath = WriteWorkspaceFile(wsDir, "sample.ts", initial);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var tab = shell.ActiveTabState.Peek()!;
            var buffer = tab.Session.Buffer;
            Assert.Equal(initial, buffer.GetText());

            // 1) Selected span: Uppercase, Lowercase, TitleCase, SnakeCase, CamelCase — each with single-step Undo.
            // Select "parseHTMLDocument" on line 1 (cols 7..24).
            tab.ApplySelections([new ExtensionSelection(1, 7, 1, 24)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToUppercase, out bool changed));
            Assert.True(changed);
            Assert.Equal("const PARSEHTMLDOCUMENT = my_var_name;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            tab.ApplySelections([new ExtensionSelection(1, 7, 1, 24)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToLowercase, out changed));
            Assert.True(changed);
            Assert.Equal("const parsehtmldocument = my_var_name;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Select "hello_world" on line 2 (cols 22..33) -> TitleCase => "Hello_World".
            tab.ApplySelections([new ExtensionSelection(2, 22, 2, 33)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToTitleCase, out changed));
            Assert.True(changed);
            Assert.Equal("const my-kebab-var = Hello_World;", buffer.GetLineContent(2));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Select "parseHTMLDocument" on line 1 -> SnakeCase => "parse_html_document".
            tab.ApplySelections([new ExtensionSelection(1, 7, 1, 24)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToSnakeCase, out changed));
            Assert.True(changed);
            Assert.Equal("const parse_html_document = my_var_name;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Select "my_var_name" on line 1 (cols 27..38) -> CamelCase => "myVarName".
            tab.ApplySelections([new ExtensionSelection(1, 27, 1, 38)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToCamelCase, out changed));
            Assert.True(changed);
            Assert.Equal("const parseHTMLDocument = myVarName;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 2) Multi-cursor atomic transform across lines (including reversed selection): ONE Undo restores all!
            tab.ApplySelections(
                [
                    new ExtensionSelection(1, 24, 1, 7),  // reversed selection on "parseHTMLDocument"
                    new ExtensionSelection(2, 7, 2, 19),  // "my-kebab-var"
                    new ExtensionSelection(2, 22, 2, 33), // "hello_world"
                ],
                source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToSnakeCase, out changed));
            Assert.True(changed);
            Assert.Equal("const parse_html_document = my_var_name;", buffer.GetLineContent(1));
            Assert.Equal("const my_kebab_var = hello_world;", buffer.GetLineContent(2));
            // Single Undo atomically restores both line 1 and line 2!
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());
            Assert.False(tab.Document.Dirty);

            // 3) Caret-only word expansion (all 5 case transforms) + single-step Undo.
            // Caret inside "parseHTMLDocument" -> SnakeCase.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 12)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToSnakeCase, out changed));
            Assert.True(changed);
            Assert.Equal("const parse_html_document = my_var_name;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Caret inside "my_var_name" -> CamelCase.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 30)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToCamelCase, out changed));
            Assert.True(changed);
            Assert.Equal("const parseHTMLDocument = myVarName;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Caret inside "my-kebab-var" -> CamelCase (includes internal hyphens for identifier transforms).
            tab.ApplySelections([ExtensionSelection.Collapsed(2, 10)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToCamelCase, out changed));
            Assert.True(changed);
            Assert.Equal("const myKebabVar = hello_world;", buffer.GetLineContent(2));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Caret inside "hello_world" -> TitleCase.
            tab.ApplySelections([ExtensionSelection.Collapsed(2, 25)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToTitleCase, out changed));
            Assert.True(changed);
            Assert.Equal("const my-kebab-var = Hello_World;", buffer.GetLineContent(2));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Caret at right boundary of "const" (col 6) -> Uppercase.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 6)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToUppercase, out changed));
            Assert.True(changed);
            Assert.Equal("CONST parseHTMLDocument = my_var_name;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Caret inside "HTML" of "parseHTMLDocument" -> Lowercase.
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 13)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToLowercase, out changed));
            Assert.True(changed);
            Assert.Equal("const parsehtmldocument = my_var_name;", buffer.GetLineContent(1));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // Caret on whitespace (not touching any word) on line 3 -> falls back to transforming entire line!
            tab.ApplySelections([ExtensionSelection.Collapsed(3, 2)], source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToUppercase, out changed));
            Assert.True(changed);
            Assert.Equal("   SPACED   WORDS   ", buffer.GetLineContent(3));
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());
            Assert.False(tab.Document.Dirty);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 3. Offline Local Format Fallback (JSON, JSONC, CSPROJ/XML, C#, Indent/EOL/Config, Undo)
    // -------------------------------------------------------------------------

    [Fact]
    public Task FormatActiveDocumentWithFallbackAsync_JsonJsoncXmlCsprojAndCSharp_RespectsIndentEolSettingsAndSingleStepUndo() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-local-format-ws-").FullName;
            var profileDir = CreateTempDirectory("awacode-wave29-local-format-profile-").FullName;

            // Configure files.trimTrailingWhitespace + files.insertFinalNewline in user settings.json to verify config plumbing.
            WriteWorkspaceFile(
                profileDir,
                "settings.json",
                """
                {
                  "files.trimTrailingWhitespace": true,
                  "files.insertFinalNewline": true
                }
                """);

            var uglyJson = "{\"name\":\"AwA.Code\",\"nested\":{\"enabled\":true,\"items\":[1,2]}}";
            var jsonPath = WriteWorkspaceFile(wsDir, "data.json", uglyJson);

            var uglyJsonc =
                "{\n" +
                "// user theme setting\n" +
                "\"workbench.colorTheme\":\"Tokyo Night\",/* inline comment */\n" +
                "\"editor.tabSize\":2,\n" +
                "}";
            var jsoncPath = WriteWorkspaceFile(wsDir, "settings.json", uglyJsonc);

            var uglyCsproj =
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><!-- target --><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>";
            var csprojPath = WriteWorkspaceFile(wsDir, "App.csproj", uglyCsproj);

            var uglyCSharp =
                "public class Demo   \n" +
                "{\n" +
                "public void Run(int x)  \n" +
                "{\n" +
                "switch (x)\n" +
                "{\n" +
                "case 1:\n" +
                "Console.WriteLine(\"one\");\n" +
                "break;\n" +
                "}\n" +
                "}\n" +
                "}";
            var csPath = WriteWorkspaceFile(wsDir, "Demo.cs", uglyCSharp);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(jsonPath, profileDirOverride: profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1) Ugly .json with NO LSP running -> formats with 2 spaces & CRLF when configured on tab, single-step Undo restores exact original!
            var jsonTab = shell.ActiveTabState.Peek()!;
            Assert.True(shell.SetActiveTabIndentationOnUi(insertSpaces: true, tabSize: 2));
            Assert.True(shell.SetActiveTabEndOfLineOnUi("\r\n"));
            await ui.DrainUiAsync(host, shell);

            var originalJsonBeforeFormat = jsonTab.Session.Buffer.GetText();
            var formattedJsonOk = await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.True(formattedJsonOk);

            var formattedJson = jsonTab.Session.Buffer.GetText();
            Assert.Contains("\r\n", formattedJson, StringComparison.Ordinal);
            Assert.Contains("  \"name\": \"AwA.Code\",\r\n", formattedJson, StringComparison.Ordinal);
            Assert.Contains("    \"enabled\": true,\r\n", formattedJson, StringComparison.Ordinal);
            Assert.EndsWith("\r\n", formattedJson, StringComparison.Ordinal);

            // Single-step Undo restores exact pre-format text.
            Assert.True(jsonTab.Session.Buffer.Undo());
            Assert.Equal(originalJsonBeforeFormat, jsonTab.Session.Buffer.GetText());

            // 2) Comment-bearing settings.json (JSONC) -> preserves comments & trailing commas + single-step Undo.
            shell.OpenRecentPathFromWelcomeOnUi(jsoncPath);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == jsoncPath);
            await ui.DrainUiAsync(host, shell);

            var jsoncTab = shell.ActiveTabState.Peek()!;
            Assert.True(shell.SetActiveTabIndentationOnUi(insertSpaces: true, tabSize: 2));
            var formattedJsoncOk = await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.True(formattedJsoncOk);

            var formattedJsonc = jsoncTab.Session.Buffer.GetText();
            Assert.Contains("  // user theme setting\n", formattedJsonc, StringComparison.Ordinal);
            Assert.Contains("  \"workbench.colorTheme\": \"Tokyo Night\", /* inline comment */\n", formattedJsonc, StringComparison.Ordinal);
            Assert.Contains("  \"editor.tabSize\": 2,\n", formattedJsonc, StringComparison.Ordinal);
            Assert.EndsWith("\n", formattedJsonc, StringComparison.Ordinal);

            Assert.True(jsoncTab.Session.Buffer.Undo());
            Assert.Equal(uglyJsonc, jsoncTab.Session.Buffer.GetText());

            // 3) .csproj / XML with Tab indentation -> formats cleanly with tabs, no invented <?xml?>, single-step Undo.
            shell.OpenRecentPathFromWelcomeOnUi(csprojPath);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == csprojPath);
            await ui.DrainUiAsync(host, shell);

            var csprojTab = shell.ActiveTabState.Peek()!;
            Assert.True(shell.SetActiveTabIndentationOnUi(insertSpaces: false, tabSize: 2));
            var formattedXmlOk = await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.True(formattedXmlOk);

            var formattedXml = csprojTab.Session.Buffer.GetText();
            Assert.DoesNotContain("<?xml", formattedXml, StringComparison.Ordinal);
            Assert.Contains("\t<PropertyGroup>\n\t\t<!-- target -->\n\t\t<TargetFramework>net11.0</TargetFramework>\n\t</PropertyGroup>\n", formattedXml, StringComparison.Ordinal);

            Assert.True(csprojTab.Session.Buffer.Undo());
            Assert.Equal(uglyCsproj, csprojTab.Session.Buffer.GetText());

            // 4) Unindented .cs with NO LSP running -> indents braces & switch/case, trims trailing whitespace, inserts final newline, preserves clamped cursor, single-step Undo.
            shell.OpenRecentPathFromWelcomeOnUi(csPath);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == csPath);
            await ui.DrainUiAsync(host, shell);

            var csTab = shell.ActiveTabState.Peek()!;
            Assert.True(shell.SetActiveTabIndentationOnUi(insertSpaces: true, tabSize: 4));
            csTab.ApplySelections([ExtensionSelection.Collapsed(8, 12)], source: "test");
            var formattedCsOk = await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync());
            await ui.DrainUiAsync(host, shell);
            Assert.True(formattedCsOk);

            var formattedCs = csTab.Session.Buffer.GetText();
            Assert.Contains("public class Demo\n{\n", formattedCs, StringComparison.Ordinal);
            Assert.Contains("    public void Run(int x)\n    {\n", formattedCs, StringComparison.Ordinal);
            Assert.Contains("            case 1:\n                Console.WriteLine(\"one\");\n                break;\n", formattedCs, StringComparison.Ordinal);
            Assert.EndsWith("\n", formattedCs, StringComparison.Ordinal);
            Assert.Equal(8, csTab.Selections[0].PositionLineNumber);

            Assert.True(csTab.Session.Buffer.Undo());
            Assert.Equal(uglyCSharp, csTab.Session.Buffer.GetText());
            Assert.False(csTab.Document.Dirty);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 4. Malformed XML / JSONC Never Corrupts Buffer & Reports Concise Non-Fatal Notification
    // -------------------------------------------------------------------------

    [Fact]
    public Task FormatActiveDocumentWithFallbackAsync_MalformedXmlAndJsonc_ReportsNotificationWithoutCorruptingBuffer() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-malformed-format-ws-").FullName;
            var brokenXml = "<Project><PropertyGroup><TargetFramework>net11.0</Project>";
            var brokenJsonc = "{\"broken\": [1, 2}";
            var xmlPath = WriteWorkspaceFile(wsDir, "Broken.csproj", brokenXml);
            var jsoncPath = WriteWorkspaceFile(wsDir, "settings.json", brokenJsonc);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(xmlPath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var xmlTab = shell.ActiveTabState.Peek()!;
            int xmlVersionBefore = xmlTab.Session.Buffer.Version;

            var xmlOk = await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync());
            await ui.DrainUiAsync(host, shell);

            Assert.False(xmlOk);
            Assert.Equal(brokenXml, xmlTab.Session.Buffer.GetText());
            Assert.Equal(xmlVersionBefore, xmlTab.Session.Buffer.Version);
            Assert.False(xmlTab.Document.Dirty);
            Assert.False(xmlTab.Session.Buffer.CanUndo);
            Assert.Contains(
                shell.NotificationsState.Peek(),
                n => n.Severity == NotificationSeverity.Warning &&
                     n.Message.StartsWith(shell.L("textTransform.formatFailed", string.Empty), StringComparison.Ordinal));

            // Malformed JSONC also returns false without mutating buffer and emits error message.
            shell.OpenRecentPathFromWelcomeOnUi(jsoncPath);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == jsoncPath);
            await ui.DrainUiAsync(host, shell);

            var jsoncTab = shell.ActiveTabState.Peek()!;
            int jsoncVersionBefore = jsoncTab.Session.Buffer.Version;

            Assert.False(shell.TryFormatTabLocallyOnUi(jsoncTab, out LocalFormatResult localResult));
            Assert.False(localResult.Changed);
            Assert.False(string.IsNullOrWhiteSpace(localResult.ErrorMessage));
            Assert.Equal(brokenJsonc, jsoncTab.Session.Buffer.GetText());
            Assert.Equal(jsoncVersionBefore, jsoncTab.Session.Buffer.Version);
            Assert.False(jsoncTab.Document.Dirty);
            Assert.False(jsoncTab.Session.Buffer.CanUndo);

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 5. Read-Only Tab Guard (Buffer Read-Only & Disk Read-Only Refuse All Mutations)
    // -------------------------------------------------------------------------

    [Fact]
    public Task ReadOnlyTabGuard_TextTransformsAndLocalFormatRefuseToMutateReadOnlyDocuments() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-readonly-ws-").FullName;
            var uglyJson = "{\"z\":1,\"a\":2}\n{\"b\":3}\n";
            var filePath = WriteWorkspaceFile(wsDir, "locked.json", uglyJson);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(filePath);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var tab = shell.ActiveTabState.Peek()!;
            var buffer = tab.Session.Buffer;
            buffer.IsReadOnly = true;
            int versionBefore = buffer.Version;

            // Every text transform kind must refuse to mutate a read-only tab.
            tab.ApplySelections([new ExtensionSelection(1, 1, 1, 8)], source: "test");
            foreach (var kind in Enum.GetValues<TextTransformKind>())
            {
                Assert.False(shell.ExecuteTextTransformOnUi(kind, out bool changed));
                Assert.False(changed);
                Assert.Equal(uglyJson, buffer.GetText());
                Assert.Equal(versionBefore, buffer.Version);
            }

            // Local format and fallback format must also refuse to mutate a read-only tab.
            Assert.False(shell.TryFormatTabLocallyOnUi(tab, out var localResult));
            Assert.False(localResult.Changed);
            Assert.False(shell.TryFormatActiveTabLocallyOnUi(out _));
            Assert.False(await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync()));
            Assert.Equal(uglyJson, buffer.GetText());
            Assert.Equal(versionBefore, buffer.Version);
            Assert.False(tab.Document.Dirty);

            // Also verify disk-level read-only file protection even when Buffer.IsReadOnly is false.
            buffer.IsReadOnly = false;
            var roFilePath = WriteWorkspaceFile(wsDir, "disk_ro.json", "{\"b\":2,\"a\":1}");
            try
            {
                if (OperatingSystem.IsWindows())
                    File.SetAttributes(roFilePath, File.GetAttributes(roFilePath) | FileAttributes.ReadOnly);
                else
                    File.SetUnixFileMode(roFilePath, UnixFileMode.UserRead);

                shell.OpenRecentPathFromWelcomeOnUi(roFilePath);
                await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == roFilePath);
                await ui.DrainUiAsync(host, shell);

                var roTab = shell.ActiveTabState.Peek()!;
                Assert.True(shell.IsTabReadOnlyOnUi(roTab));
                Assert.False(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToUppercase, out bool roChanged));
                Assert.False(roChanged);
                Assert.False(shell.TryFormatTabLocallyOnUi(roTab, out _));
                Assert.False(await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync()));
                Assert.Equal("{\"b\":2,\"a\":1}", roTab.Session.Buffer.GetText());
            }
            finally
            {
                try
                {
                    if (OperatingSystem.IsWindows())
                        File.SetAttributes(roFilePath, FileAttributes.Normal);
                    else
                        File.SetUnixFileMode(roFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                }
            }

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // 6. Explicit CommandTarget, Live CodeEditor Multi-Selection & Format Idempotency
    // -------------------------------------------------------------------------

    [Fact]
    public Task CommandTargetAndLiveEditorSelections_HonorsExplicitTargetStaleTargetAndFormatIdempotency() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave29-target-ws-").FullName;
            var fileA = WriteWorkspaceFile(wsDir, "alpha.json", "{\"b\":2,\"a\":1}\n");
            var fileB = WriteWorkspaceFile(wsDir, "beta.txt", "helloWorld fooBar\n");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(fileA);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var tabA = shell.ActiveTabState.Peek()!;
            var targetA = new AwA.Code.Core.Commands.CommandTarget(
                TargetKind: "editor",
                EditorId: tabA.EditorId,
                ViewId: tabA.EditorId,
                SessionId: tabA.Session.SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DocumentId: AwA.Code.Core.Editing.WorkspaceEditTransactionCoordinator.CanonicalUriKey(tabA.Session.CanonicalUri),
                ResourceUri: tabA.Session.CanonicalUri.AbsoluteUri,
                TargetEpoch: tabA.ViewGeneration,
                FocusEpoch: shell.CommandService.FocusEpoch);

            // Open second tab so tabB is active while targetA explicitly points at tabA.
            shell.OpenRecentPathFromWelcomeOnUi(fileB);
            await ui.WaitUntilAsync(host, () => shell.ActiveDocument?.Path == fileB);
            await ui.DrainUiAsync(host, shell);

            var tabB = shell.ActiveTabState.Peek()!;
            Assert.NotSame(tabA, tabB);

            // 1) Explicit targetA formats tabA even though tabB is currently active.
            var formattedA = await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync(targetA));
            await ui.DrainUiAsync(host, shell);
            Assert.True(formattedA);
            Assert.Contains("    \"b\": 2,\n", tabA.Session.Buffer.GetText(), StringComparison.Ordinal);
            Assert.EndsWith("\n", tabA.Session.Buffer.GetText(), StringComparison.Ordinal);
            Assert.Equal("helloWorld fooBar\n", tabB.Session.Buffer.GetText());

            // 2) Re-running local format on already-formatted tabA is an idempotent no-op (version unchanged).
            int versionAfterFirstFormat = tabA.Session.Buffer.Version;
            Assert.True(shell.TryFormatTabLocallyOnUi(tabA, out var secondFormatResult));
            Assert.False(secondFormatResult.Changed);
            Assert.Equal(versionAfterFirstFormat, tabA.Session.Buffer.Version);

            // 3) Stale CommandTarget with unknown EditorId safely returns false without mutating active tabB.
            var staleTarget = new AwA.Code.Core.Commands.CommandTarget(
                TargetKind: "editor",
                EditorId: "editor-nonexistent-999999");
            Assert.False(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToUppercase, out bool staleChanged, staleTarget));
            Assert.False(staleChanged);
            Assert.False(await ui.PumpWhileWaitingAsync(host, shell.FormatActiveDocumentWithFallbackAsync(staleTarget)));
            Assert.Equal("helloWorld fooBar\n", tabB.Session.Buffer.GetText());

            // 4) Live CodeEditor multi-selections set directly on ActiveEditor are read & transformed atomically.
            var liveEditor = shell.ActiveEditor!;
            liveEditor.SetSelections(
                [
                    new AwA.Arc.Editor.TextSelection(1, 1, 1, 11),  // "helloWorld"
                    new AwA.Arc.Editor.TextSelection(1, 12, 1, 18), // "fooBar"
                ],
                source: "test");
            Assert.True(shell.ExecuteTextTransformOnUi(TextTransformKind.TransformToSnakeCase, out bool multiChanged));
            Assert.True(multiChanged);
            Assert.Equal("hello_world foo_bar\n", tabB.Session.Buffer.GetText());
            Assert.True(liveEditor.Undo());
            Assert.Equal("helloWorld fooBar\n", tabB.Session.Buffer.GetText());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    // -------------------------------------------------------------------------
    // Test Harness Helpers
    // -------------------------------------------------------------------------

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

    private Workbench CreateTestWorkbench(string initialPath, string? profileDirOverride = null)
    {
        var profileDir = profileDirOverride ?? CreateTempDirectory("awacode-wave29-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = "files",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            ProfileDirectory = profileDir,
        });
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
            Name = "Wave29DesktopTransformsAndFormatTests-UI",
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
