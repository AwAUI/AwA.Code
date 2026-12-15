using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Desktop;

/// <summary>Live preview of an expandable Emmet abbreviation at the active editor caret.</summary>
public readonly record struct EmmetExpansionPreview(
    string Abbreviation,
    string ExpandedSnippet,
    string PlainPreview,
    EmmetSyntaxKind Syntax,
    int StartColumn1Based,
    int EndColumn1Based);

/// <summary>
/// Wave 30A desktop Emmet abbreviation expansion and selection wrapping on <see cref="Workbench"/>:
/// resolves language syntax, extracts abbreviations safely before the caret, expands via <see cref="EmmetExpander"/>
/// into live <see cref="CodeEditor.InsertSnippet"/> tabstops (with atomic <see cref="EditorDocumentEditBatch"/> fallback),
/// and provides interactive <c>Wrap with Abbreviation</c> InputBox support — all undoable in a single step.
/// </summary>
public sealed partial class Workbench
{
    private const string EmmetDiagnosticCategory = "workbench.emmet";
    private const string KeyEmmetTriggerExpansionOnTab = "emmet.triggerExpansionOnTab";
    private const string EmmetExpandEditSource = "editor.emmet.action.expandAbbreviation";
    private const string EmmetWrapEditSource = "editor.emmet.action.wrapWithAbbreviation";

    /// <summary>
    /// Computes an Emmet expansion preview at the primary caret of the resolved target (or active) editor tab,
    /// returning <see langword="null"/> when the document syntax is unsupported or no safe abbreviation precedes the caret.
    /// </summary>
    public EmmetExpansionPreview? GetEmmetPreviewAtActiveEditorOnUi(CommandTarget? target = null)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return null;

        var tab = ResolveEmmetTabOnUi(target, requireWritable: false);
        if (tab is null)
            return null;

        return TryComputeEmmetPreviewForTabOnUi(tab, out var preview, out _, out _, out _)
            ? preview
            : null;
    }

    /// <summary>
    /// Attempts to expand the Emmet abbreviation immediately before the primary caret of the resolved target (or active)
    /// editor tab in a single undoable step. When <paramref name="fromTabKey"/> is <see langword="true"/>, respects
    /// <c>emmet.triggerExpansionOnTab</c>, yields to active snippet tabstop navigation, and requires a single empty caret
    /// selection so multi-line Tab indentation is never swallowed.
    /// </summary>
    public bool TryExpandEmmetAtActiveEditorOnUi(CommandTarget? target = null, bool fromTabKey = false)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return false;

        var tab = ResolveEmmetTabOnUi(target, requireWritable: true);
        if (tab is null)
            return false;

        if (fromTabKey)
        {
            var buffer = tab.Session.Buffer;
            if (!ConfigurationSnapshot.Get<bool>(
                    KeyEmmetTriggerExpansionOnTab,
                    tab.Session.CanonicalUri,
                    buffer.LanguageId,
                    fallback: true))
            {
                return false;
            }

            if (tab.View?.IsInSnippetMode == true)
                return false;

            var selections = CaptureAllNormalizedSelectionsOnUi(tab);
            if (selections.Count != 1 || !selections[0].IsEmpty)
                return false;
        }

        if (!TryComputeEmmetPreviewForTabOnUi(
                tab,
                out var preview,
                out int caretLine,
                out var indentUnit,
                out var effectiveEol))
        {
            return false;
        }

        // Preferred live-editor path: select the abbreviation span and replace via CodeEditor.InsertSnippet so
        // tabstops ($1, $2, $0) become interactive AND the entire abbreviation->expansion edit is 1 single Undo step.
        if (tab.View is { } editor)
        {
            // CodeEditorSnippetController automatically prepends the line's leading whitespace after every newline,
            // so pass LineIndent = "" here to avoid double-indenting subsequent lines.
            var snippetResult = EmmetExpander.Expand(
                preview.Abbreviation,
                new EmmetExpandOptions(
                    Syntax: preview.Syntax,
                    IndentUnit: indentUnit,
                    Eol: effectiveEol,
                    LineIndent: string.Empty,
                    EmitSnippetTabstops: true));

            if (snippetResult.Succeeded)
            {
                var abbrevSelection = new TextSelection(
                    caretLine,
                    preview.StartColumn1Based,
                    caretLine,
                    preview.EndColumn1Based);
                editor.SetSelection(abbrevSelection, source: EmmetExpandEditSource);

                if (editor.InsertSnippet(snippetResult.ExpandedSnippet))
                {
                    editor.PushUndoStop();
                    return true;
                }
            }
        }

        // Headless / detached-view fallback: apply PlainPreview in one atomic undoable EditorDocumentEditBatch.
        return ApplyEmmetReplacementBatchOnUi(
            tab,
            caretLine,
            preview.StartColumn1Based,
            caretLine,
            preview.EndColumn1Based,
            preview.PlainPreview,
            EmmetExpandEditSource);
    }

    /// <summary>
    /// Wraps the active selection (or the current line when the selection is empty) of the resolved target (or active)
    /// editor tab using <see cref="EmmetExpander.WrapWithAbbreviation"/> in a single atomic, undoable
    /// <see cref="EditorDocumentEditBatch"/>.
    /// </summary>
    public bool WrapSelectionWithEmmetOnUi(string abbreviation, CommandTarget? target = null)
    {
        if (!WindowScope.IsActive || IsTeardownStarted || string.IsNullOrWhiteSpace(abbreviation))
            return false;

        var tab = ResolveEmmetTabOnUi(target, requireWritable: true);
        if (tab is null)
            return false;

        return WrapSelectionWithEmmetOnTabOnUi(tab, abbreviation.Trim());
    }

    /// <summary>
    /// Opens an interactive InputBox prompting for an Emmet abbreviation with live validation and wraps the active
    /// selection (or current line) on confirm.
    /// </summary>
    public void OpenEmmetWrapWithAbbreviationPromptOnUi(CommandTarget? target = null)
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        var tab = ResolveEmmetTabOnUi(target, requireWritable: true);
        if (tab is null)
            return;

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            EmmetDiagnosticCategory,
            "editor.emmet.wrap_with_abbreviation_prompt",
            OpenEmmetWrapWithAbbreviationPromptCoreAsync(tab, WindowScope.LifetimeToken),
            epoch);
    }

    // -------------------------------------------------------------------------
    // Internal Implementation Helpers
    // -------------------------------------------------------------------------

    private EditorTab? ResolveEmmetTabOnUi(CommandTarget? target, bool requireWritable)
    {
        var tab = target is { EditorId.Length: > 0 }
            ? ResolveTabForTargetOnUi(target)
            : ResolveTabForTargetOnUi(target) ?? current.Peek();

        if (tab is null ||
            tab.Session.IsDisposed ||
            tab.Session.Buffer.IsDisposed ||
            comparison.Peek()?.Tab == tab ||
            TryGetNonTextTabPayloadOnUi(tab, out _))
        {
            return null;
        }

        if (requireWritable && IsTabReadOnlyOnUi(tab))
            return null;

        return tab;
    }

    private bool TryComputeEmmetPreviewForTabOnUi(
        EditorTab tab,
        out EmmetExpansionPreview preview,
        out int caretLine,
        out string indentUnit,
        out string effectiveEol)
    {
        preview = default;
        caretLine = 1;
        indentUnit = "  ";
        effectiveEol = "\n";

        var buffer = tab.Session.Buffer;
        if (!EmmetExpander.TryResolveSyntax(buffer.LanguageId, tab.Document.Path, out var syntax))
            return false;

        var caret = CapturePrimaryActiveCaretOnUi(tab);
        caretLine = caret.LineNumber;

        var lineText = buffer.GetLineContent(caretLine);
        if (!EmmetExpander.TryExtractAbbreviation(lineText, caret.Column, syntax, out var extraction))
            return false;

        var (insertSpaces, tabSize) = GetEffectiveTabIndentationOnUi(tab);
        indentUnit = insertSpaces ? new string(' ', Math.Clamp(tabSize, 1, 16)) : "\t";
        effectiveEol = ResolveEffectiveTabEolForFormatOnUi(tab);
        var lineIndent = ExtractLineLeadingWhitespace(lineText, extraction.StartColumn1Based - 1);

        var expanded = EmmetExpander.Expand(
            extraction.Abbreviation,
            new EmmetExpandOptions(
                Syntax: syntax,
                IndentUnit: indentUnit,
                Eol: effectiveEol,
                LineIndent: lineIndent,
                EmitSnippetTabstops: true));

        if (!expanded.Succeeded)
            return false;

        preview = new EmmetExpansionPreview(
            Abbreviation: extraction.Abbreviation,
            ExpandedSnippet: expanded.ExpandedSnippet,
            PlainPreview: expanded.PlainPreview,
            Syntax: expanded.Syntax,
            StartColumn1Based: extraction.StartColumn1Based,
            EndColumn1Based: extraction.EndColumn1Based);
        return true;
    }

    private bool WrapSelectionWithEmmetOnTabOnUi(EditorTab tab, string abbreviation)
    {
        if (tab.Session.IsDisposed ||
            tab.Session.Buffer.IsDisposed ||
            comparison.Peek()?.Tab == tab ||
            IsTabReadOnlyOnUi(tab))
        {
            return false;
        }

        var buffer = tab.Session.Buffer;
        var syntax = ResolveWrapSyntaxForTab(buffer.LanguageId, tab.Document.Path);
        if (syntax is null)
            return false;

        var primary = CaptureAllNormalizedSelectionsOnUi(tab)[0];
        var (insertSpaces, tabSize) = GetEffectiveTabIndentationOnUi(tab);
        var indentUnit = insertSpaces ? new string(' ', Math.Clamp(tabSize, 1, 16)) : "\t";
        var effectiveEol = ResolveEffectiveTabEolForFormatOnUi(tab);

        int replaceStartLine;
        int replaceStartCol;
        int replaceEndLine;
        int replaceEndCol;
        string selectedText;
        string lineIndent;
        string firstLinePrefix = string.Empty;

        if (primary.IsEmpty)
        {
            // Wrap current line (preserving its leading indentation outside the replacement span).
            replaceStartLine = primary.StartLine;
            replaceEndLine = primary.StartLine;
            var lineText = buffer.GetLineContent(replaceStartLine);
            int indentLen = CountLeadingWhitespace(lineText);
            lineIndent = indentLen > 0 ? lineText[..indentLen] : string.Empty;
            replaceStartCol = indentLen + 1;
            replaceEndCol = lineText.Length + 1;
            selectedText = lineText[indentLen..];
        }
        else
        {
            replaceStartLine = primary.StartLine;
            replaceStartCol = primary.StartColumn;
            replaceEndLine = primary.EndLine;
            replaceEndCol = primary.EndColumn;

            // Match VS Code full-line selection convention: exclude trailing phantom line when ending at col 1.
            if (replaceEndLine > replaceStartLine && replaceEndCol == 1)
            {
                replaceEndLine--;
                replaceEndCol = buffer.GetLineContent(replaceEndLine).Length + 1;
            }

            selectedText = ExtractBufferRangeText(buffer, replaceStartLine, replaceStartCol, replaceEndLine, replaceEndCol);

            if (replaceStartCol == 1)
            {
                var commonIndent = ComputeCommonLineIndent(selectedText);
                lineIndent = commonIndent;
                firstLinePrefix = commonIndent;
            }
            else
            {
                var startLineText = buffer.GetLineContent(replaceStartLine);
                lineIndent = ExtractLineLeadingWhitespace(startLineText, replaceStartCol - 1);
            }
        }

        var wrapResult = EmmetExpander.WrapWithAbbreviation(
            abbreviation,
            selectedText,
            new EmmetExpandOptions(
                Syntax: syntax.Value,
                IndentUnit: indentUnit,
                Eol: effectiveEol,
                LineIndent: lineIndent,
                EmitSnippetTabstops: false));

        if (!wrapResult.Succeeded)
            return false;

        var replacement = firstLinePrefix.Length > 0
            ? firstLinePrefix + wrapResult.PlainPreview
            : wrapResult.PlainPreview;

        return ApplyEmmetReplacementBatchOnUi(
            tab,
            replaceStartLine,
            replaceStartCol,
            replaceEndLine,
            replaceEndCol,
            replacement,
            EmmetWrapEditSource);
    }

    private async Task OpenEmmetWrapWithAbbreviationPromptCoreAsync(EditorTab tab, CancellationToken ct)
    {
        try
        {
            var capturedSyntax = await InvokeOnUiAsync(() =>
            {
                if (!WindowScope.IsActive ||
                    IsTeardownStarted ||
                    tab.Session.IsDisposed ||
                    tab.Session.Buffer.IsDisposed ||
                    IsTabReadOnlyOnUi(tab))
                {
                    return (EmmetSyntaxKind?)null;
                }

                return ResolveWrapSyntaxForTab(tab.Session.Buffer.LanguageId, tab.Document.Path);
            }, ct).ConfigureAwait(false);

            if (capturedSyntax is not { } syntax)
            {
                Post(() => ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    "当前语言不支持 Emmet 缩写包装。",
                    source: "Emmet"));
                return;
            }

            var input = await ShowInputBoxAsync(
                new QuickInputBoxOptions(
                    Title: "Emmet: 使用缩写包装",
                    Prompt: "输入 Emmet 缩写以包装当前选区或当前行（支持 div.box>section、ul>li* 等）",
                    PlaceHolder: "例如 div.box>section 或 ul>li*"),
                validateInput: (candidate, _) =>
                {
                    if (string.IsNullOrWhiteSpace(candidate))
                        return Task.FromResult<QuickInputValidationMessage?>(null);

                    var probe = EmmetExpander.WrapWithAbbreviation(
                        candidate.Trim(),
                        "sample",
                        new EmmetExpandOptions(Syntax: syntax, EmitSnippetTabstops: false));
                    if (!probe.Succeeded)
                    {
                        return Task.FromResult<QuickInputValidationMessage?>(
                            new QuickInputValidationMessage("无效的 Emmet 缩写。", QuickInputValidationSeverity.Error));
                    }

                    return Task.FromResult<QuickInputValidationMessage?>(null);
                },
                cancellation: ct).ConfigureAwait(false);

            if (!input.Accepted || string.IsNullOrWhiteSpace(input.Value))
                return;

            var abbr = input.Value.Trim();
            await InvokeOnUiAsync(() =>
            {
                if (!WindowScope.IsActive ||
                    IsTeardownStarted ||
                    tab.Session.IsDisposed ||
                    tab.Session.Buffer.IsDisposed ||
                    IsTabReadOnlyOnUi(tab))
                {
                    return false;
                }

                bool wrapped = WrapSelectionWithEmmetOnTabOnUi(tab, abbr);
                tab.View?.FocusEditor();
                return wrapped;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                EmmetDiagnosticCategory,
                "emmet.wrap_prompt_failed",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
        }
    }

    private static bool ApplyEmmetReplacementBatchOnUi(
        EditorTab tab,
        int startLine,
        int startCol,
        int endLine,
        int endCol,
        string rawReplacement,
        string source)
    {
        var buffer = tab.Session.Buffer;
        var replacement = NormalizeTextForBufferEol(rawReplacement, buffer.EndOfLine);
        var startPos = new TextPosition(startLine, startCol);
        int startOffset = buffer.TryGetOffsetAt(startPos, out int off) ? off : 0;

        var batch = new EditorDocumentEditBatch(
            buffer.Version,
            [new EditorDocumentEdit(startLine, startCol, endLine, endCol, replacement)])
        {
            UndoStopBefore = true,
            UndoStopAfter = true,
            Source = source,
        };

        var result = buffer.ApplyEdits(batch);
        if (!result.Applied)
            return false;

        var endPos = ResolveSafePositionAtOffset(buffer, startOffset + replacement.Length);
        tab.ApplySelections([ExtensionSelection.Collapsed(endPos.LineNumber, endPos.Column)], source: source);
        return true;
    }

    private static EmmetSyntaxKind? ResolveWrapSyntaxForTab(string? languageId, string? filePath)
    {
        if (EmmetExpander.TryResolveSyntax(languageId, filePath, out var resolved))
            return resolved == EmmetSyntaxKind.Css ? null : resolved;

        // Allow explicit Wrap with Abbreviation in untitled/plaintext markup buffers as HTML.
        return EmmetSyntaxKind.Html;
    }

    private static TextPosition CapturePrimaryActiveCaretOnUi(EditorTab tab)
    {
        var buffer = tab.Session.Buffer;
        var liveSelections = tab.View?.GetSelections();
        if (liveSelections is { Count: > 0 })
        {
            var primary = liveSelections[0];
            return ClampBufferPosition(buffer, primary.PositionLineNumber, primary.PositionColumn);
        }

        if (tab.Selections.Count > 0)
        {
            var primary = tab.Selections[0];
            return ClampBufferPosition(buffer, primary.PositionLineNumber, primary.PositionColumn);
        }

        return new TextPosition(1, 1);
    }

    private static string ExtractBufferRangeText(
        EditorDocument buffer,
        int startLine,
        int startCol,
        int endLine,
        int endCol)
    {
        if (startLine == endLine)
        {
            var line = buffer.GetLineContent(startLine);
            int s = Math.Clamp(startCol - 1, 0, line.Length);
            int e = Math.Clamp(endCol - 1, s, line.Length);
            return line.Substring(s, e - s);
        }

        var sb = new StringBuilder();
        for (int ln = startLine; ln <= endLine; ln++)
        {
            var line = buffer.GetLineContent(ln);
            if (ln == startLine)
            {
                int s = Math.Clamp(startCol - 1, 0, line.Length);
                sb.Append(line, s, line.Length - s);
            }
            else if (ln == endLine)
            {
                sb.Append('\n');
                int e = Math.Clamp(endCol - 1, 0, line.Length);
                sb.Append(line, 0, e);
            }
            else
            {
                sb.Append('\n');
                sb.Append(line);
            }
        }
        return sb.ToString();
    }

    private static int CountLeadingWhitespace(string line)
    {
        int i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
            i++;
        return i;
    }

    private static string ExtractLineLeadingWhitespace(string line, int maxChars)
    {
        int limit = Math.Min(line.Length, Math.Max(0, maxChars));
        int len = 0;
        while (len < limit && (line[len] == ' ' || line[len] == '\t'))
            len++;
        return len > 0 ? line[..len] : string.Empty;
    }

    private static string ComputeCommonLineIndent(string text)
    {
        string? shortest = null;
        int lineStart = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            bool atEnd = i == text.Length;
            if (!atEnd && text[i] is not '\r' and not '\n')
                continue;

            int lineLen = i - lineStart;
            int ws = 0;
            while (ws < lineLen && (text[lineStart + ws] == ' ' || text[lineStart + ws] == '\t'))
                ws++;

            if (ws < lineLen)
            {
                var indent = ws > 0 ? text.Substring(lineStart, ws) : string.Empty;
                if (shortest is null || indent.Length < shortest.Length)
                    shortest = indent;
                if (shortest.Length == 0)
                    return string.Empty;
            }

            if (!atEnd && text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                i++;
            lineStart = i + 1;
        }

        return shortest ?? string.Empty;
    }
}
