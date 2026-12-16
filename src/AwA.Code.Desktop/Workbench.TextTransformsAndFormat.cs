using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Formatting;

namespace AwA.Code.Desktop;

/// <summary>
/// Wave 29 desktop text/line transforms and built-in offline local document formatting fallback on <see cref="Workbench"/>:
/// bridges <see cref="TextTransformEngine"/> and <see cref="LocalDocumentFormatter"/> onto <see cref="EditorTab"/>
/// buffers via atomic, single-step undoable <see cref="EditorDocumentEditBatch"/> transactions while strictly
/// preserving LSP/extension formatting precedence and read-only/diff guards.
/// </summary>
public sealed partial class Workbench
{
    private readonly record struct NormalizedEditorSelection(
        int StartLine,
        int StartColumn,
        int EndLine,
        int EndColumn,
        bool IsReversed)
    {
        public bool IsEmpty => StartLine == EndLine && StartColumn == EndColumn;
    }

    private readonly record struct OffsetSelectionSpan(
        int StartOffset,
        int EndOffset,
        int PrimaryOrder,
        bool IsReversed);

    // -------------------------------------------------------------------------
    // 1. Text & Line Transforms (Single-Cursor, Multi-Cursor, Word Expansion)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Executes a built-in <see cref="TextTransformKind"/> transform on the resolved target (or active) editor tab
    /// inside a single undoable <see cref="EditorDocumentEditBatch"/>.
    /// Returns <see langword="false"/> when no writable text tab is available or the edit could not be applied.
    /// </summary>
    public bool ExecuteTextTransformOnUi(TextTransformKind kind, CommandTarget? target = null) =>
        ExecuteTextTransformOnUi(kind, out _, target);

    /// <summary>
    /// Executes a built-in <see cref="TextTransformKind"/> transform on the resolved target (or active) editor tab
    /// inside a single undoable <see cref="EditorDocumentEditBatch"/>, reporting via <paramref name="changed"/>
    /// whether the buffer text was modified.
    /// </summary>
    public bool ExecuteTextTransformOnUi(TextTransformKind kind, out bool changed, CommandTarget? target = null)
    {
        changed = false;
        if (!WindowScope.IsActive || IsTeardownStarted)
            return false;

        var tab = ResolveWritableTransformOrFormatTabOnUi(target);
        if (tab is null)
            return false;

        return IsCharacterTransform(kind)
            ? ExecuteCharacterTransformOnUi(tab, kind, out changed)
            : ExecuteLineTransformOnUi(tab, kind, out changed);
    }

    // -------------------------------------------------------------------------
    // 2. Local Document Formatter & LSP-First Formatting with Seamless Fallback
    // -------------------------------------------------------------------------

    /// <summary>
    /// Formats the specified <see cref="EditorTab"/> locally using <see cref="LocalDocumentFormatter"/>,
    /// honoring tab indentation, EOL, and file whitespace configuration, and commits changes in a single
    /// undoable <see cref="EditorDocumentEditBatch"/> preserving the clamped cursor position.
    /// </summary>
    internal bool TryFormatTabLocallyOnUi(EditorTab tab, out LocalFormatResult formatResult)
    {
        formatResult = default;
        if (tab is null ||
            tab.Session.IsDisposed ||
            tab.Session.Buffer.IsDisposed ||
            comparison.Peek()?.Tab == tab ||
            IsTabReadOnlyOnUi(tab) ||
            TryGetNonTextTabPayloadOnUi(tab, out _))
        {
            return false;
        }

        var buffer = tab.Session.Buffer;
        var bufferText = buffer.GetText();
        var (insertSpaces, tabSize) = GetEffectiveTabIndentationOnUi(tab);
        var effectiveEol = ResolveEffectiveTabEolForFormatOnUi(tab);

        var snapshot = ConfigurationSnapshot;
        var resourceUri = tab.Session.CanonicalUri;
        var languageId = buffer.LanguageId;
        bool trimTrailingWhitespace = snapshot.Get<bool>(
            "files.trimTrailingWhitespace",
            resourceUri,
            languageId,
            fallback: false);
        bool insertFinalNewlineSetting = snapshot.Get<bool>(
            "files.insertFinalNewline",
            resourceUri,
            languageId,
            fallback: false);
        bool effectiveInsertFinalNewline = insertFinalNewlineSetting || EndsWithLineBreak(bufferText);

        var options = new LocalFormatOptions(
            TabSize: tabSize,
            InsertSpaces: insertSpaces,
            Eol: effectiveEol,
            TrimTrailingWhitespace: trimTrailingWhitespace,
            InsertFinalNewline: effectiveInsertFinalNewline);

        formatResult = LocalDocumentFormatter.Format(bufferText, languageId, options, tab.Document.Path);
        if (formatResult.ErrorMessage is not null)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Warning,
                L("textTransform.formatFailed", formatResult.ErrorMessage),
                source: L("textTransform.formatSource"));
            return false;
        }

        if (!formatResult.Changed)
            return true;

        var bufferReplacement = NormalizeTextForBufferEol(formatResult.FormattedText, buffer.EndOfLine);
        if (string.Equals(bufferReplacement, bufferText, StringComparison.Ordinal))
        {
            formatResult = formatResult with { Changed = false };
            return true;
        }

        return ApplyUndoableFullBufferReplacementPreservingCursorOnUi(
            tab,
            bufferReplacement,
            "editor.action.formatDocument.local");
    }

    /// <summary>
    /// Public wrapper resolving the target (or active) writable editor tab and formatting it locally on the UI thread.
    /// </summary>
    public bool TryFormatActiveTabLocallyOnUi(out LocalFormatResult formatResult, CommandTarget? target = null)
    {
        formatResult = default;
        if (!WindowScope.IsActive || IsTeardownStarted)
            return false;

        var tab = ResolveWritableTransformOrFormatTabOnUi(target);
        return tab is not null && TryFormatTabLocallyOnUi(tab, out formatResult);
    }

    /// <summary>
    /// Formats the target (or active) document by first attempting existing LSP and extension formatting providers
    /// via <see cref="FormatDocumentWithLspAsync"/>, then seamlessly falling back to built-in offline formatting
    /// (<see cref="TryFormatTabLocallyOnUi"/>) on the UI thread whenever no LSP/extension edits were returned.
    /// </summary>
    public async Task<bool> FormatActiveDocumentWithFallbackAsync(
        CommandTarget? target = null,
        CancellationToken ct = default)
    {
        if (!WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        var captured = await RunOnUiOrInlineAsync(() =>
        {
            var tab = ResolveWritableTransformOrFormatTabOnUi(target);
            if (tab is null)
                return ((EditorTab Tab, Uri Uri)?)null;
            return (tab, tab.Session.CanonicalUri);
        }, ct).ConfigureAwait(false);

        if (captured is not { } info)
            return false;

        if (uiDispatcher.IsAlive)
        {
            LspWorkspaceEditApplyResult lspResult;
            try
            {
                lspResult = await FormatDocumentWithLspAsync(info.Uri, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            if (lspResult.Applied && lspResult.TotalEditCount > 0)
                return true;

            if (!lspResult.Applied)
            {
                if (!string.IsNullOrWhiteSpace(lspResult.FailureReason) && WindowScope.IsActive && uiDispatcher.IsAlive)
                    UpdateOnUiOrInline(() => error.Value = lspResult.FailureReason);
                return false;
            }
        }

        if (!WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        return await RunOnUiOrInlineAsync(() =>
        {
            if (!WindowScope.IsActive || IsTeardownStarted)
                return false;
            if (info.Tab.Session.IsDisposed || info.Tab.Session.Buffer.IsDisposed || IsTabReadOnlyOnUi(info.Tab))
                return false;

            return TryFormatTabLocallyOnUi(info.Tab, out _);
        }, ct).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------------
    // Internal Implementation Helpers
    // -------------------------------------------------------------------------

    private EditorTab? ResolveWritableTransformOrFormatTabOnUi(CommandTarget? target)
    {
        var tab = target is { EditorId.Length: > 0 }
            ? ResolveTabForTargetOnUi(target)
            : ResolveTabForTargetOnUi(target) ?? current.Peek();

        if (tab is null ||
            tab.Session.IsDisposed ||
            tab.Session.Buffer.IsDisposed ||
            comparison.Peek()?.Tab == tab ||
            IsTabReadOnlyOnUi(tab) ||
            TryGetNonTextTabPayloadOnUi(tab, out _))
        {
            return null;
        }

        return tab;
    }

    private bool ExecuteCharacterTransformOnUi(EditorTab tab, TextTransformKind kind, out bool changed)
    {
        changed = false;
        var buffer = tab.Session.Buffer;
        var selections = CaptureAllNormalizedSelectionsOnUi(tab);
        var source = GetTransformEditSource(kind);

        List<OffsetSelectionSpan>? nonEmptySpans = null;
        for (int i = 0; i < selections.Count; i++)
        {
            var sel = selections[i];
            if (sel.IsEmpty)
                continue;

            var startPos = new TextPosition(sel.StartLine, sel.StartColumn);
            var endPos = new TextPosition(sel.EndLine, sel.EndColumn);
            if (!buffer.TryGetOffsetAt(startPos, out int startOffset) ||
                !buffer.TryGetOffsetAt(endPos, out int endOffset) ||
                endOffset <= startOffset)
            {
                continue;
            }

            nonEmptySpans ??= [with(capacity: selections.Count)];
            nonEmptySpans.Add(new OffsetSelectionSpan(startOffset, endOffset, i, sel.IsReversed));
        }

        if (nonEmptySpans is { Count: > 0 })
            return ExecuteMultiSelectionCharacterTransformOnUi(tab, kind, nonEmptySpans, source, out changed);

        // Caret-only path: expand to the word under the primary caret, or the entire current line if not on a word.
        var primary = selections[0];
        var lineContent = buffer.GetLineContent(primary.StartLine);
        if (lineContent.Length == 0)
            return true;

        bool includeInternalHyphens = kind is TextTransformKind.TransformToSnakeCase or TextTransformKind.TransformToCamelCase;
        int startIdx;
        int endIdx;
        if (!TryFindWordBoundsAtCaret(lineContent.AsSpan(), primary.StartColumn - 1, includeInternalHyphens, out startIdx, out endIdx))
        {
            startIdx = 0;
            endIdx = lineContent.Length;
        }

        var slice = lineContent.Substring(startIdx, endIdx - startIdx);
        var transformed = TextTransformEngine.TransformText(slice, kind);
        if (!transformed.Changed)
            return true;

        var edit = new EditorDocumentEdit(primary.StartLine, startIdx + 1, primary.StartLine, endIdx + 1, transformed.Text);
        var batch = new EditorDocumentEditBatch(buffer.Version, [edit])
        {
            UndoStopBefore = true,
            UndoStopAfter = true,
            Source = source,
        };

        var result = buffer.ApplyEdits(batch);
        if (!result.Applied)
            return false;

        int updatedLineLen = buffer.GetLineContent(primary.StartLine).Length;
        int clampedCol = Math.Clamp(primary.StartColumn, 1, updatedLineLen + 1);
        tab.ApplySelections([ExtensionSelection.Collapsed(primary.StartLine, clampedCol)], source: source);
        changed = true;
        return true;
    }

    private static bool ExecuteMultiSelectionCharacterTransformOnUi(
        EditorTab tab,
        TextTransformKind kind,
        List<OffsetSelectionSpan> rawSpans,
        string source,
        out bool changed)
    {
        changed = false;
        var buffer = tab.Session.Buffer;

        // Sort ascending to merge overlapping/duplicate selections before editing in reverse offset order.
        rawSpans.Sort(static (a, b) =>
        {
            int cmp = a.StartOffset.CompareTo(b.StartOffset);
            return cmp != 0 ? cmp : a.EndOffset.CompareTo(b.EndOffset);
        });

        List<OffsetSelectionSpan> merged = [with(capacity: rawSpans.Count)];
        for (int i = 0; i < rawSpans.Count; i++)
        {
            var cur = rawSpans[i];
            if (merged.Count == 0)
            {
                merged.Add(cur);
                continue;
            }

            var prev = merged[^1];
            if (cur.StartOffset < prev.EndOffset ||
                (cur.StartOffset == prev.StartOffset && cur.EndOffset == prev.EndOffset))
            {
                int mergedEnd = Math.Max(prev.EndOffset, cur.EndOffset);
                bool takeCurMeta = cur.PrimaryOrder < prev.PrimaryOrder;
                merged[^1] = new OffsetSelectionSpan(
                    prev.StartOffset,
                    mergedEnd,
                    Math.Min(prev.PrimaryOrder, cur.PrimaryOrder),
                    takeCurMeta ? cur.IsReversed : prev.IsReversed);
            }
            else
            {
                merged.Add(cur);
            }
        }

        var fullText = buffer.GetText();
        var replacementLengths = new int[merged.Count];
        List<EditorDocumentEdit> edits = [with(capacity: merged.Count)];

        // Process selected spans in reverse offset order so pre-edit offsets stay strictly ordered and valid.
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var span = merged[i];
            int origLen = span.EndOffset - span.StartOffset;
            var slice = fullText.Substring(span.StartOffset, origLen);
            var transformed = TextTransformEngine.TransformText(slice, kind);
            replacementLengths[i] = transformed.Changed ? transformed.Text.Length : origLen;

            if (!transformed.Changed)
                continue;

            var startPos = buffer.GetPositionAt(span.StartOffset);
            var endPos = buffer.GetPositionAt(span.EndOffset);
            edits.Add(new EditorDocumentEdit(startPos, endPos, transformed.Text));
        }

        if (edits.Count == 0)
            return true;

        var batch = new EditorDocumentEditBatch(buffer.Version, edits)
        {
            UndoStopBefore = true,
            UndoStopAfter = true,
            Source = source,
        };

        var applyResult = buffer.ApplyEdits(batch);
        if (!applyResult.Applied)
            return false;

        // Recompute post-edit selection ranges preserving primary selection order and direction.
        var postSelections = new (int PrimaryOrder, ExtensionSelection Selection)[merged.Count];
        int cumulativeDelta = 0;
        for (int i = 0; i < merged.Count; i++)
        {
            var span = merged[i];
            int origLen = span.EndOffset - span.StartOffset;
            int newLen = replacementLengths[i];
            int newStartOffset = span.StartOffset + cumulativeDelta;
            int newEndOffset = newStartOffset + newLen;
            cumulativeDelta += newLen - origLen;

            var pStart = ResolveSafePositionAtOffset(buffer, newStartOffset);
            var pEnd = ResolveSafePositionAtOffset(buffer, newEndOffset);
            var selection = span.IsReversed
                ? new ExtensionSelection(pEnd.LineNumber, pEnd.Column, pStart.LineNumber, pStart.Column)
                : new ExtensionSelection(pStart.LineNumber, pStart.Column, pEnd.LineNumber, pEnd.Column);
            postSelections[i] = (span.PrimaryOrder, selection);
        }

        Array.Sort(postSelections, static (a, b) => a.PrimaryOrder.CompareTo(b.PrimaryOrder));
        var orderedSelections = new ExtensionSelection[postSelections.Length];
        for (int i = 0; i < postSelections.Length; i++)
            orderedSelections[i] = postSelections[i].Selection;

        tab.ApplySelections(orderedSelections, source: source);
        changed = true;
        return true;
    }

    private bool ExecuteLineTransformOnUi(EditorTab tab, TextTransformKind kind, out bool changed)
    {
        changed = false;
        var buffer = tab.Session.Buffer;
        var fullText = buffer.GetText();
        if (fullText.Length == 0)
            return true;

        int lineCount = Math.Max(1, buffer.LineCount);
        var primary = CaptureAllNormalizedSelectionsOnUi(tab)[0];

        int startLine = Math.Clamp(primary.StartLine, 1, lineCount);
        int endLine = Math.Clamp(primary.EndLine, 1, lineCount);
        if (endLine > startLine && primary.EndColumn == 1)
            endLine--;

        TextTransformResult result;
        if (startLine != endLine)
        {
            result = TextTransformEngine.TransformLineRange(fullText, startLine, endLine, kind);
        }
        else if (kind == TextTransformKind.JoinLines)
        {
            int joinEndLine = Math.Min(lineCount, startLine + 1);
            if (joinEndLine <= startLine)
                return true;

            result = TextTransformEngine.TransformLineRange(fullText, startLine, joinEndLine, kind);
        }
        else
        {
            result = TextTransformEngine.TransformText(fullText, kind);
        }

        if (!result.Changed || string.Equals(result.Text, fullText, StringComparison.Ordinal))
            return true;

        var applied = ApplyUndoableFullBufferReplacementPreservingCursorOnUi(
            tab,
            result.Text,
            GetTransformEditSource(kind));
        changed = applied;
        return applied;
    }

    private bool ApplyUndoableFullBufferReplacementPreservingCursorOnUi(
        EditorTab tab,
        string nextText,
        string source)
    {
        var buffer = tab.Session.Buffer;
        var currentText = buffer.GetText();
        if (string.Equals(currentText, nextText, StringComparison.Ordinal))
            return false;

        var (cursorLine, cursorCol) = CaptureTabCursorPositionOnUi(tab);
        int lastLine = Math.Max(1, buffer.LineCount);
        int lastCol = buffer.GetLineContent(lastLine).Length + 1;

        var batch = new EditorDocumentEditBatch(
            buffer.Version,
            [new EditorDocumentEdit(1, 1, lastLine, lastCol, nextText)])
        {
            UndoStopBefore = true,
            UndoStopAfter = true,
            Source = source,
        };

        var result = buffer.ApplyEdits(batch);
        if (!result.Applied)
            return false;

        int newLine = Math.Clamp(cursorLine, 1, Math.Max(1, buffer.LineCount));
        int newCol = Math.Clamp(cursorCol, 1, buffer.GetLineContent(newLine).Length + 1);
        tab.ApplySelections([ExtensionSelection.Collapsed(newLine, newCol)], source: source);
        return true;
    }

    private string ResolveEffectiveTabEolForFormatOnUi(EditorTab tab)
    {
        if (sessionPreferredEolOverrides.TryGetValue(tab.Session.SessionId, out var overrideEol))
            return overrideEol == "\r\n" ? "\r\n" : "\n";

        if (tab.Session.Buffer.EndOfLineSequence == EndOfLineSequence.CRLF)
            return "\r\n";

        return tab.Document.Saved.Eol == "\r\n" ? "\r\n" : "\n";
    }

    private static List<NormalizedEditorSelection> CaptureAllNormalizedSelectionsOnUi(EditorTab tab)
    {
        var buffer = tab.Session.Buffer;
        var liveSelections = tab.View?.GetSelections();
        if (liveSelections is { Count: > 0 })
        {
            List<NormalizedEditorSelection> list = [with(capacity: liveSelections.Count)];
            for (int i = 0; i < liveSelections.Count; i++)
            {
                var s = liveSelections[i];
                list.Add(NormalizeAndClampSelection(
                    buffer,
                    s.SelectionStartLineNumber,
                    s.SelectionStartColumn,
                    s.PositionLineNumber,
                    s.PositionColumn));
            }
            return list;
        }

        if (tab.Selections.Count > 0)
        {
            List<NormalizedEditorSelection> list = [with(capacity: tab.Selections.Count)];
            for (int i = 0; i < tab.Selections.Count; i++)
            {
                var s = tab.Selections[i];
                list.Add(NormalizeAndClampSelection(
                    buffer,
                    s.SelectionStartLineNumber,
                    s.SelectionStartColumn,
                    s.PositionLineNumber,
                    s.PositionColumn));
            }
            return list;
        }

        return [new NormalizedEditorSelection(1, 1, 1, 1, IsReversed: false)];
    }

    private static NormalizedEditorSelection NormalizeAndClampSelection(
        EditorDocument buffer,
        int anchorLine,
        int anchorCol,
        int activeLine,
        int activeCol)
    {
        var anchor = ClampBufferPosition(buffer, anchorLine, anchorCol);
        var active = ClampBufferPosition(buffer, activeLine, activeCol);

        bool reversed = anchor.LineNumber > active.LineNumber ||
                        (anchor.LineNumber == active.LineNumber && anchor.Column > active.Column);
        return reversed
            ? new NormalizedEditorSelection(active.LineNumber, active.Column, anchor.LineNumber, anchor.Column, IsReversed: true)
            : new NormalizedEditorSelection(anchor.LineNumber, anchor.Column, active.LineNumber, active.Column, IsReversed: false);
    }

    private static TextPosition ClampBufferPosition(EditorDocument buffer, int lineNumber, int column)
    {
        int line = Math.Clamp(lineNumber, 1, Math.Max(1, buffer.LineCount));
        var content = buffer.GetLineContent(line);
        int col = Math.Clamp(column, 1, content.Length + 1);
        int idx = col - 1;
        if (idx > 0 && idx < content.Length &&
            char.IsHighSurrogate(content[idx - 1]) &&
            char.IsLowSurrogate(content[idx]))
        {
            col++;
        }

        return new TextPosition(line, col);
    }

    private static TextPosition ResolveSafePositionAtOffset(EditorDocument buffer, int offset)
    {
        int clamped = Math.Clamp(offset, 0, Math.Max(0, buffer.Length));
        if (buffer.TryGetPositionAt(clamped, out var pos))
            return pos;
        if (clamped > 0 && buffer.TryGetPositionAt(clamped - 1, out pos))
            return pos;
        if (clamped + 1 <= buffer.Length && buffer.TryGetPositionAt(clamped + 1, out pos))
            return pos;

        int lastLine = Math.Max(1, buffer.LineCount);
        return new TextPosition(lastLine, buffer.GetLineContent(lastLine).Length + 1);
    }

    private static bool TryFindWordBoundsAtCaret(
        ReadOnlySpan<char> line,
        int caretIndex,
        bool includeInternalHyphens,
        out int wordStart,
        out int wordEnd)
    {
        wordStart = 0;
        wordEnd = 0;
        if (line.Length == 0)
            return false;

        int idx = Math.Clamp(caretIndex, 0, line.Length);
        int anchor;
        if (idx < line.Length && IsWordCoreChar(line[idx]))
        {
            anchor = idx;
        }
        else if (idx > 0 && IsWordCoreChar(line[idx - 1]))
        {
            anchor = idx - 1;
        }
        else if (includeInternalHyphens &&
                 idx < line.Length &&
                 line[idx] == '-' &&
                 idx > 0 &&
                 idx + 1 < line.Length &&
                 IsWordCoreChar(line[idx - 1]) &&
                 IsWordCoreChar(line[idx + 1]))
        {
            anchor = idx;
        }
        else
        {
            return false;
        }

        int start = anchor;
        while (start > 0)
        {
            if (IsWordCoreChar(line[start - 1]))
            {
                start--;
                continue;
            }

            if (includeInternalHyphens &&
                line[start - 1] == '-' &&
                start - 2 >= 0 &&
                IsWordCoreChar(line[start - 2]))
            {
                start--;
                continue;
            }

            break;
        }

        int end = anchor + 1;
        while (end < line.Length)
        {
            if (IsWordCoreChar(line[end]))
            {
                end++;
                continue;
            }

            if (includeInternalHyphens &&
                line[end] == '-' &&
                end + 1 < line.Length &&
                IsWordCoreChar(line[end + 1]))
            {
                end++;
                continue;
            }

            break;
        }

        if (end <= start)
            return false;

        wordStart = start;
        wordEnd = end;
        return true;
    }

    private static bool IsWordCoreChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool EndsWithLineBreak(string text) =>
        text.Length > 0 && text[^1] is '\n' or '\r';

    private static string NormalizeTextForBufferEol(string text, string bufferEol)
    {
        if (text.Length == 0)
            return text;

        if (bufferEol == "\r\n")
        {
            var lf = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            return lf.Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static bool IsCharacterTransform(TextTransformKind kind) => kind switch
    {
        TextTransformKind.TransformToUppercase => true,
        TextTransformKind.TransformToLowercase => true,
        TextTransformKind.TransformToTitleCase => true,
        TextTransformKind.TransformToSnakeCase => true,
        TextTransformKind.TransformToCamelCase => true,
        TextTransformKind.SortLinesAscending => false,
        TextTransformKind.SortLinesDescending => false,
        TextTransformKind.DeleteDuplicateLines => false,
        TextTransformKind.ReverseLines => false,
        TextTransformKind.JoinLines => false,
        TextTransformKind.TrimTrailingWhitespace => false,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported text transform kind."),
    };

    private static string GetTransformEditSource(TextTransformKind kind) => kind switch
    {
        TextTransformKind.SortLinesAscending => "editor.action.sortLinesAscending",
        TextTransformKind.SortLinesDescending => "editor.action.sortLinesDescending",
        TextTransformKind.DeleteDuplicateLines => "editor.action.deleteDuplicateLines",
        TextTransformKind.ReverseLines => "editor.action.reverseLines",
        TextTransformKind.JoinLines => "editor.action.joinLines",
        TextTransformKind.TrimTrailingWhitespace => "editor.action.trimTrailingWhitespace",
        TextTransformKind.TransformToUppercase => "editor.action.transformToUppercase",
        TextTransformKind.TransformToLowercase => "editor.action.transformToLowercase",
        TextTransformKind.TransformToTitleCase => "editor.action.transformToTitleCase",
        TextTransformKind.TransformToSnakeCase => "editor.action.transformToSnakeCase",
        TextTransformKind.TransformToCamelCase => "editor.action.transformToCamelCase",
        _ => "editor.action.textTransform",
    };
}
