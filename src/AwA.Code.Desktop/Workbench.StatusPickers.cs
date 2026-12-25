using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Languages;
using AwA.Code.Desktop.Configuration;
using AwAUI;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Interactive VS Code Status Bar pickers (Go to Line, Indentation, Encoding, End of Line, Language Mode)
/// and clickable Breadcrumbs directory navigation pickers for <see cref="Workbench"/>.
/// </summary>
public sealed partial class Workbench
{
    private static IReadOnlyList<SupportedTextEncoding> SupportedEncodings => TextFileEncodings.All;

    internal readonly record struct PendingEncodingReopenSnapshot(
        string FilePath,
        string EncodingLabel,
        string EolLabel,
        string LanguageId,
        string IndentText,
        string CursorText);

    internal readonly record struct DiffChangeHunk(int OriginalStartLine, int ModifiedStartLine);

    private static readonly HashSet<string> BreadcrumbSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        "node_modules",
    };

    private const int IndentHandleUseSpaces = 1;
    private const int IndentHandleUseTabs = 2;
    private const int IndentHandleSize2 = 3;
    private const int IndentHandleSize4 = 4;
    private const int IndentHandleSize8 = 5;
    private const int IndentHandleConvertToSpaces = 6;
    private const int IndentHandleConvertToTabs = 7;
    private const int IndentHandleDetectFromContent = 8;

    private const int EncodingActionReopen = 1;
    private const int EncodingActionSave = 2;

    private const int EolHandleLf = 1;
    private const int EolHandleCrlf = 2;

    private readonly State<long> statusPickerRevision = new(0);
    private readonly State<PendingEncodingReopenSnapshot?> pendingEncodingReopen = new((PendingEncodingReopenSnapshot?)null);
    private readonly Dictionary<long, string> sessionPreferredEolOverrides = new();
    private readonly Dictionary<long, string> sessionEncodingLabelOverrides = new();

    // Diff editor header toolbar state (inline/side-by-side toggle, whitespace toggle, hunk navigation).
    private readonly State<bool?> diffSideBySideOverride = new((bool?)null);
    private readonly State<bool?> diffIgnoreTrimWhitespaceOverride = new((bool?)null);
    private readonly State<int> diffActiveHunkIndex = new(0);
    private readonly State<long> diffNavRevision = new(0);
    private string? lastDiffHunkSignature;
    private DiffEditor? activeMountedDiffEditor;
    private DiffEditor? lastAutoScrolledDiffEditor;
    private (string Original, string Modified, bool IgnoreTrimWs, IReadOnlyList<DiffChangeHunk> Hunks)? cachedDiffHunks;

    internal int AutoScrollToFirstDiffCount { get; private set; }

    internal State<long> StatusPickerRevisionState => statusPickerRevision;
    internal State<PendingEncodingReopenSnapshot?> PendingEncodingReopenState => pendingEncodingReopen;
    internal State<long> DiffNavRevisionState => diffNavRevision;

    internal bool EffectiveDiffRenderSideBySideOnUi => diffSideBySideOverride.Value ?? CurrentDiffRenderSideBySide;
    internal bool EffectiveDiffIgnoreTrimWhitespaceOnUi => diffIgnoreTrimWhitespaceOverride.Value ?? CurrentDiffIgnoreTrimWhitespace;

    internal void RegisterActiveDiffEditorOnUi(DiffEditor? editor)
    {
        activeMountedDiffEditor = editor;
        if (editor is null)
        {
            lastAutoScrolledDiffEditor = null;
            return;
        }

        if (ReferenceEquals(editor, lastAutoScrolledDiffEditor))
            return;

        lastAutoScrolledDiffEditor = editor;
        diffActiveHunkIndex.Value = 0;
        gitDiffCurrentHunkIndex.Value = 0;
        lastDiffHunkSignature = null;

        void ScrollToFirstDiff()
        {
            if (!ReferenceEquals(activeMountedDiffEditor, editor))
                return;

            try
            {
                bool moved = editor.GoToNextDiff();
                if (!moved)
                {
                    editor.ComputeDiffNow();
                    moved = editor.GoToNextDiff();
                }

                if (moved)
                    AutoScrollToFirstDiffCount++;
            }
            catch
            {
                // Best-effort initial scroll to first diff; diff view remains usable even if layout isn't ready.
            }
        }

        if (Root is { } root)
            root.RequestAfterLayout(ScrollToFirstDiff);
        else
            ScrollToFirstDiff();
    }

    internal void ToggleDiffRenderSideBySideOnUi()
    {
        diffSideBySideOverride.Value = !EffectiveDiffRenderSideBySideOnUi;
        diffNavRevision.Value = diffNavRevision.Peek() + 1;
    }

    internal void ToggleDiffIgnoreTrimWhitespaceOnUi()
    {
        diffIgnoreTrimWhitespaceOverride.Value = !EffectiveDiffIgnoreTrimWhitespaceOnUi;
        diffActiveHunkIndex.Value = 0;
        lastDiffHunkSignature = null;
        diffNavRevision.Value = diffNavRevision.Peek() + 1;
    }

    internal IReadOnlyList<DiffChangeHunk> GetOrComputeDiffHunksOnUi(
        string originalText,
        string modifiedText,
        bool ignoreTrimWhitespace)
    {
        var orig = originalText ?? string.Empty;
        var mod = modifiedText ?? string.Empty;
        if (cachedDiffHunks is { } cached &&
            cached.IgnoreTrimWs == ignoreTrimWhitespace &&
            string.Equals(cached.Original, orig, StringComparison.Ordinal) &&
            string.Equals(cached.Modified, mod, StringComparison.Ordinal))
        {
            return cached.Hunks;
        }

        var computed = SourceControlView.ComputeDiffHunks(orig, mod, ignoreTrimWhitespace);
        cachedDiffHunks = (orig, mod, ignoreTrimWhitespace, computed);
        return computed;
    }

    internal int GetActiveDiffHunkIndexOnUi(string signature, int hunkCount)
    {
        _ = diffNavRevision.Value;
        int raw = diffActiveHunkIndex.Value;
        if (hunkCount <= 0)
            return -1;

        if (!string.Equals(signature, lastDiffHunkSignature, StringComparison.Ordinal))
            return 0;

        return Math.Clamp(raw, 0, hunkCount - 1);
    }

    internal void NavigateDiffHunkOnUi(string signature, int delta, IReadOnlyList<DiffChangeHunk> hunks)
    {
        if (hunks.Count == 0)
            return;

        int next;
        if (!string.Equals(signature, lastDiffHunkSignature, StringComparison.Ordinal))
        {
            lastDiffHunkSignature = signature;
            next = delta >= 0 ? (hunks.Count > 1 ? 1 : 0) : hunks.Count - 1;
        }
        else
        {
            int cur = Math.Clamp(diffActiveHunkIndex.Peek(), 0, hunks.Count - 1);
            next = ((cur + delta) % hunks.Count + hunks.Count) % hunks.Count;
        }

        diffActiveHunkIndex.Value = next;
        diffNavRevision.Value = diffNavRevision.Peek() + 1;

        if (activeMountedDiffEditor is { } editor)
        {
            try
            {
                bool moved = delta >= 0 ? editor.GoToNextDiff() : editor.GoToPreviousDiff();
                if (!moved)
                {
                    editor.ComputeDiffNow();
                    _ = delta >= 0 ? editor.GoToNextDiff() : editor.GoToPreviousDiff();
                }
            }
            catch
            {
                // Best-effort live scroll sync; counter & state remain accurate even before editor finishes async diff.
            }
        }
    }

    internal void OpenQuickOpenOnUi(string initialInput = "") => OpenQuickOpen(initialInput);

    internal string GetEffectiveTabEolOnUi(EditorTab? tab)
    {
        if (tab is null || tab.Session.IsDisposed)
            return "\n";

        if (sessionPreferredEolOverrides.TryGetValue(tab.Session.SessionId, out var overrideEol))
            return overrideEol;

        return tab.Document.Saved.Eol == "\r\n" ? "\r\n" : "\n";
    }

    internal string GetEffectiveTabEncodingLabelOnUi(EditorTab? tab)
    {
        if (tab is null || tab.Session.IsDisposed)
            return "UTF-8";

        if (sessionEncodingLabelOverrides.TryGetValue(tab.Session.SessionId, out var overrideLabel))
            return overrideLabel;

        return tab.Document.Saved.EncodingLabel;
    }

    private void BumpStatusPickerRevisionOnUi()
    {
        statusPickerRevision.Value = statusPickerRevision.Peek() + 1;
    }

    private EditorTab? GetActiveEditableStatusTabOnUi()
    {
        var tab = current.Peek();
        if (tab is null || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return null;
        return tab;
    }

    // ---- 1. Indentation Picker & Operations ----

    internal void OpenIndentationPickerOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        var tab = GetActiveEditableStatusTabOnUi();
        if (tab is null)
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "statusbar.indentation_picker",
            async ct => await RunIndentationPickerAsync(tab, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private static (bool InsertSpaces, int TabSize) GetEffectiveTabIndentationOnUi(EditorTab tab)
    {
        var settings = tab.Settings.Peek();
        int size = settings.TabSize > 0 ? settings.TabSize : 4;
        bool insertSpaces = settings.InsertSpaces;
        if (settings.DetectIndentation && tab.TryGetDetectedIndentation(out var detectedInsertSpaces, out var detectedTabSize))
        {
            if (!settings.HasExplicitInsertSpacesOverride)
                insertSpaces = detectedInsertSpaces;
            if (!settings.HasExplicitTabSizeOverride && detectedInsertSpaces)
                size = detectedTabSize;
        }
        return (insertSpaces, size);
    }

    private async Task RunIndentationPickerAsync(EditorTab tab, CancellationToken ct)
    {
        try
        {
            var (currentSummary, currentTabSize, currentInsertSpaces, isReadOnly) = await InvokeOnUiAsync(() =>
            {
                if (tab.Session.IsDisposed)
                    return (string.Empty, 4, true, true);
                var (spaces, size) = GetEffectiveTabIndentationOnUi(tab);
                return (FormatStatusBarIndentation(tab), size, spaces, tab.IsReadOnly);
            }, ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(currentSummary))
                return;

            var items = new List<ExtensionQuickPickItem>(12)
            {
                new(IndentHandleUseSpaces, L("indent.useSpaces"), Description: currentInsertSpaces ? L("indent.current") : null),
                new(IndentHandleUseTabs, L("indent.useTabs"), Description: !currentInsertSpaces ? L("indent.current") : null),
                new(-1, L("indent.changeSize"), IsSeparator: true),
                new(IndentHandleSize2, L("indent.size", 2), Description: currentTabSize == 2 ? L("indent.current") : null),
                new(IndentHandleSize4, L("indent.size", 4), Description: currentTabSize == 4 ? L("indent.current") : null),
                new(IndentHandleSize8, L("indent.size", 8), Description: currentTabSize == 8 ? L("indent.current") : null),
                new(-2, L("indent.convertDetect"), IsSeparator: true),
                new(IndentHandleConvertToSpaces, L("indent.convertToSpaces"), Description: isReadOnly ? L("indent.readOnly") : $"1 Tab → {currentTabSize} spaces"),
                new(IndentHandleConvertToTabs, L("indent.convertToTabs"), Description: isReadOnly ? L("indent.readOnly") : $"{currentTabSize} spaces → 1 Tab"),
                new(IndentHandleDetectFromContent, L("indent.detect"), Description: L("indent.detectDescription")),
            };

            var pick = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: L("indent.title"),
                    PlaceHolder: L("indent.placeholder", currentSummary),
                    MatchOnDescription: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                ct).ConfigureAwait(false);

            if (!pick.Accepted || pick.SelectedHandle is not { } handle)
                return;

            await InvokeOnUiAsync(() =>
            {
                if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                    return true;

                switch (handle)
                {
                    case IndentHandleUseSpaces:
                        SetTabIndentationOnUi(tab, insertSpaces: true, tabSize: null);
                        break;
                    case IndentHandleUseTabs:
                        SetTabIndentationOnUi(tab, insertSpaces: false, tabSize: null);
                        break;
                    case IndentHandleSize2:
                        SetTabIndentationOnUi(tab, insertSpaces: null, tabSize: 2);
                        break;
                    case IndentHandleSize4:
                        SetTabIndentationOnUi(tab, insertSpaces: null, tabSize: 4);
                        break;
                    case IndentHandleSize8:
                        SetTabIndentationOnUi(tab, insertSpaces: null, tabSize: 8);
                        break;
                    case IndentHandleConvertToSpaces:
                        ConvertTabIndentationOnUi(tab, toSpaces: true);
                        break;
                    case IndentHandleConvertToTabs:
                        ConvertTabIndentationOnUi(tab, toSpaces: false);
                        break;
                    case IndentHandleDetectFromContent:
                        DetectTabIndentationFromContentOnUi(tab);
                        break;
                }

                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Window, "statusbar.indentation_picker.failed", ex, WindowId.Value, WorkspaceEpoch);
            UpdateOnUiOrInline(() => ShowNotificationOnUi(NotificationSeverity.Error, L("indent.failed", ex.Message), source: L("panel.problems")));
        }
    }

    internal bool SetActiveTabIndentationOnUi(bool? insertSpaces = null, int? tabSize = null)
    {
        var tab = GetActiveEditableStatusTabOnUi();
        return tab is not null && SetTabIndentationOnUi(tab, insertSpaces, tabSize);
    }

    private bool SetTabIndentationOnUi(EditorTab tab, bool? insertSpaces, int? tabSize)
    {
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var prev = tab.Settings.Peek();
        var (effectiveInsertSpaces, effectiveTabSize) = GetEffectiveTabIndentationOnUi(tab);
        bool nextInsertSpaces = insertSpaces ?? effectiveInsertSpaces;
        int nextTabSize = tabSize.HasValue ? Math.Clamp(tabSize.Value, 1, 32) : effectiveTabSize;

        var updated = prev with
        {
            InsertSpaces = nextInsertSpaces,
            TabSize = nextTabSize,
            HasExplicitInsertSpacesOverride = true,
            HasExplicitTabSizeOverride = true,
            DetectIndentation = false,
            ConfigurationGeneration = prev.ConfigurationGeneration + 1,
        };

        ApplySettingsToSessionTabsOnUi(tab.Session, updated);
        BumpStatusPickerRevisionOnUi();
        return true;
    }

    internal bool ConvertActiveTabIndentationToSpacesOnUi()
    {
        var tab = GetActiveEditableStatusTabOnUi();
        return tab is not null && ConvertTabIndentationOnUi(tab, toSpaces: true);
    }

    internal bool ConvertActiveTabIndentationToTabsOnUi()
    {
        var tab = GetActiveEditableStatusTabOnUi();
        return tab is not null && ConvertTabIndentationOnUi(tab, toSpaces: false);
    }

    private bool ConvertTabIndentationOnUi(EditorTab tab, bool toSpaces)
    {
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        if (tab.IsReadOnly)
        {
            ShowNotificationOnUi(NotificationSeverity.Warning, L("indent.readOnlyConvert"), source: L("panel.problems"));
            return false;
        }

        var buffer = tab.Session.Buffer;
        var prev = tab.Settings.Peek();
        int tabSize = Math.Clamp(prev.TabSize > 0 ? prev.TabSize : 4, 1, 32);
        var edits = new List<EditorDocumentEdit>();
        int lineCount = buffer.LineCount;

        for (int line = 1; line <= lineCount; line++)
        {
            var text = buffer.GetLineContent(line);
            if (text.Length == 0)
                continue;

            int prefixLen = 0;
            bool hasTabs = false;
            bool hasSpaces = false;
            while (prefixLen < text.Length)
            {
                char ch = text[prefixLen];
                if (ch == '\t')
                {
                    hasTabs = true;
                    prefixLen++;
                }
                else if (ch == ' ')
                {
                    hasSpaces = true;
                    prefixLen++;
                }
                else
                {
                    break;
                }
            }

            if (prefixLen == 0)
                continue;

            string replacement;
            if (toSpaces)
            {
                if (!hasTabs)
                    continue;

                var sb = new StringBuilder(prefixLen * tabSize);
                int col = 0;
                for (int i = 0; i < prefixLen; i++)
                {
                    if (text[i] == '\t')
                    {
                        int add = tabSize - (col % tabSize);
                        sb.Append(' ', add);
                        col += add;
                    }
                    else
                    {
                        sb.Append(' ');
                        col++;
                    }
                }
                replacement = sb.ToString();
            }
            else
            {
                if (!hasSpaces)
                    continue;

                int visualWidth = 0;
                for (int i = 0; i < prefixLen; i++)
                {
                    if (text[i] == '\t')
                        visualWidth += tabSize - (visualWidth % tabSize);
                    else
                        visualWidth++;
                }

                int tabCount = visualWidth / tabSize;
                int spaceCount = visualWidth % tabSize;
                if (tabCount == 0)
                    continue;

                var sb = new StringBuilder(tabCount + spaceCount);
                sb.Append('\t', tabCount);
                if (spaceCount > 0)
                    sb.Append(' ', spaceCount);
                replacement = sb.ToString();
            }

            var existingPrefix = text[..prefixLen];
            if (!string.Equals(existingPrefix, replacement, StringComparison.Ordinal))
            {
                edits.Add(new EditorDocumentEdit(line, 1, line, prefixLen + 1, replacement));
            }
        }

        if (edits.Count > 0)
        {
            var batch = new EditorDocumentEditBatch(buffer.Version, edits)
            {
                UndoStopBefore = true,
                UndoStopAfter = true,
                Source = toSpaces ? "editor.action.indentationToSpaces" : "editor.action.indentationToTabs",
            };
            var result = buffer.ApplyEdits(batch);
            if (!result.Applied)
                return false;
        }

        SetTabIndentationOnUi(tab, insertSpaces: toSpaces, tabSize: tabSize);
        return true;
    }

    internal bool DetectActiveTabIndentationFromContentOnUi()
    {
        var tab = GetActiveEditableStatusTabOnUi();
        return tab is not null && DetectTabIndentationFromContentOnUi(tab);
    }

    private bool DetectTabIndentationFromContentOnUi(EditorTab tab)
    {
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        if (!EditorSettingsResolver.TryDetectFileIndentation(
                tab.Session.Buffer.GetText(),
                out bool detectedInsertSpaces,
                out int detectedTabSize))
        {
            ShowNotificationOnUi(NotificationSeverity.Info, L("indent.detectFailed"), source: L("panel.problems"));
            return false;
        }

        var prev = tab.Settings.Peek();
        int nextTabSize = detectedInsertSpaces ? detectedTabSize : (prev.TabSize > 0 ? prev.TabSize : 4);
        SetTabIndentationOnUi(tab, insertSpaces: detectedInsertSpaces, tabSize: nextTabSize);
        return true;
    }

    private void ApplySettingsToSessionTabsOnUi(EditorSession session, EditorResolvedSettings updated)
    {
        var openTabs = tabs.Peek();
        for (int i = 0; i < openTabs.Length; i++)
        {
            if (ReferenceEquals(openTabs[i].Session, session))
                openTabs[i].Settings.Value = updated;
        }
    }

    // ---- 2. Encoding Picker & Operations ----

    internal void OpenEncodingPickerOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        var tab = GetActiveEditableStatusTabOnUi();
        if (tab is null)
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "statusbar.encoding_picker",
            async ct => await RunEncodingPickerAsync(tab, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private async Task RunEncodingPickerAsync(EditorTab tab, CancellationToken ct)
    {
        try
        {
            var currentLabel = await InvokeOnUiAsync(
                () => GetEffectiveTabEncodingLabelOnUi(tab),
                ct).ConfigureAwait(false);

            var actionItems = new List<ExtensionQuickPickItem>(2)
            {
                new(EncodingActionReopen, L("encoding.reopen"), Description: L("encoding.reopenDescription")),
                new(EncodingActionSave, L("encoding.save"), Description: L("encoding.saveDescription")),
            };

            var actionPick = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: L("encoding.title", currentLabel),
                    PlaceHolder: L("encoding.chooseAction"),
                    MatchOnDescription: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(actionItems),
                ct).ConfigureAwait(false);

            if (!actionPick.Accepted || actionPick.SelectedHandle is not { } actionHandle)
                return;

            bool isSave = actionHandle == EncodingActionSave;
            var allEncodings = SupportedEncodings;
            var encodingItems = new List<ExtensionQuickPickItem>(allEncodings.Count);
            for (int i = 0; i < allEncodings.Count; i++)
            {
                var enc = allEncodings[i];
                bool isCurrent = string.Equals(enc.Label, currentLabel, StringComparison.OrdinalIgnoreCase);
                encodingItems.Add(new ExtensionQuickPickItem(
                    Handle: i + 1,
                    Label: enc.Label,
                    Description: isCurrent ? L("encoding.currentSuffix", enc.Description) : enc.Description,
                    Detail: enc.Id));
            }

            var encPick = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: isSave ? L("encoding.save") : L("encoding.reopen"),
                    PlaceHolder: L("encoding.chooseTarget", currentLabel),
                    MatchOnDescription: true,
                    MatchOnDetail: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(encodingItems),
                ct).ConfigureAwait(false);

            if (!encPick.Accepted || encPick.SelectedHandle is not { } encHandle)
                return;

            int index = encHandle - 1;
            if ((uint)index >= (uint)allEncodings.Count)
                return;

            var chosen = allEncodings[index];
            if (isSave)
                await SaveTabWithEncodingCoreAsync(tab, chosen, ct).ConfigureAwait(false);
            else
                await ReopenTabWithEncodingCoreAsync(tab, chosen, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Window, "statusbar.encoding_picker.failed", ex, WindowId.Value, WorkspaceEpoch);
            UpdateOnUiOrInline(() => ShowNotificationOnUi(NotificationSeverity.Error, L("encoding.failed", ex.Message), source: L("panel.problems")));
        }
    }

    internal Task<bool> ReopenActiveTabWithEncodingAsync(string encodingId, CancellationToken ct = default)
    {
        if (!TryFindEncodingChoice(encodingId, out var choice))
            return Task.FromResult(false);

        var tab = GetActiveEditableStatusTabOnUi();
        return tab is null ? Task.FromResult(false) : ReopenTabWithEncodingCoreAsync(tab, choice, ct);
    }

    internal Task<bool> SaveActiveTabWithEncodingAsync(string encodingId, CancellationToken ct = default)
    {
        if (!TryFindEncodingChoice(encodingId, out var choice))
            return Task.FromResult(false);

        var tab = GetActiveEditableStatusTabOnUi();
        return tab is null ? Task.FromResult(false) : SaveTabWithEncodingCoreAsync(tab, choice, ct);
    }

    private static bool TryFindEncodingChoice(string encodingId, out SupportedTextEncoding choice)
    {
        if (TextFileEncodings.TryGetById(encodingId, out var matched) && matched is not null)
        {
            choice = matched;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(encodingId))
        {
            var trimmed = encodingId.Trim();
            var all = SupportedEncodings;
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].Label, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    choice = all[i];
                    return true;
                }
            }
        }

        choice = null!;
        return false;
    }

    private async Task<bool> ReopenTabWithEncodingCoreAsync(EditorTab tab, SupportedTextEncoding choice, CancellationToken ct)
    {
        var info = await InvokeOnUiAsync(() =>
        {
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                return (Valid: false, Path: string.Empty, ReadOnly: true, IsDirty: false, IsChunkedLarge: false);
            return (
                Valid: true,
                Path: tab.Document.Path,
                ReadOnly: tab.IsReadOnly,
                IsDirty: tab.Document.Dirty,
                IsChunkedLarge: TryGetLargeFileWindowStateForSessionOnUi(tab.Session.SessionId, out _));
        }, ct).ConfigureAwait(false);

        if (!info.Valid || string.IsNullOrWhiteSpace(info.Path) || !File.Exists(info.Path))
            return false;

        if (info.IsChunkedLarge)
            return await ReloadLargeFileTabWithEncodingAsync(tab, choice.Encoding, ct).ConfigureAwait(false);

        TextFile decodedFile;
        try
        {
            decodedFile = await localFileInspector.ReadWithEncodingAsync(info.Path, choice.Encoding, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Error,
                L("encoding.decodeFailed", choice.Label, ex.Message),
                source: L("panel.problems")));
            return false;
        }

        return await InvokeOnUiAsync(() =>
        {
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                return false;

            if (!info.ReadOnly)
            {
                if (!info.IsDirty)
                {
                    tab.Document.RevertToDisk(decodedFile);
                    ReplaceSessionBufferTextPreservingViewStateOnUi(
                        tab.Session,
                        decodedFile.Text,
                        decodedFile.Eol,
                        "workbench.action.editor.reopenWithEncoding");
                    tab.Session.Dirty.Value = tab.Document.Dirty;
                }
                else
                {
                    var buffer = tab.Session.Buffer;
                    var currentText = buffer.GetText().Replace("\r\n", "\n", StringComparison.Ordinal);
                    if (!string.Equals(currentText, decodedFile.Text, StringComparison.Ordinal))
                    {
                        int lastLine = Math.Max(1, buffer.LineCount);
                        int lastCol = buffer.GetLineContent(lastLine).Length + 1;
                        var batch = new EditorDocumentEditBatch(
                            buffer.Version,
                            [new EditorDocumentEdit(1, 1, lastLine, lastCol, decodedFile.Text)])
                        {
                            UndoStopBefore = true,
                            UndoStopAfter = true,
                            Source = "workbench.action.editor.reopenWithEncoding",
                        };
                        buffer.ApplyEdits(batch);
                    }
                }
            }

            sessionEncodingLabelOverrides[tab.Session.SessionId] = choice.Label;
            BumpStatusPickerRevisionOnUi();
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<bool> SaveTabWithEncodingCoreAsync(EditorTab tab, SupportedTextEncoding choice, CancellationToken ct)
    {
        var snapshot = await InvokeOnUiAsync(() =>
        {
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                return (
                    Valid: false,
                    ReadOnly: true,
                    Path: string.Empty,
                    Text: string.Empty,
                    Eol: "\n",
                    LanguageId: string.Empty,
                    IndentText: string.Empty,
                    CursorText: string.Empty,
                    Plans: (List<ReopenTabPlan>?)null,
                    TabsToClose: Array.Empty<EditorTab>());

            var fullPath = Path.GetFullPath(tab.Document.Path);
            var text = tab.Session.Buffer.GetText().Replace("\r\n", "\n", StringComparison.Ordinal);
            var eol = GetEffectiveTabEolOnUi(tab);
            var lang = tab.Language;
            var indentText = FormatStatusBarIndentation(tab);
            var cursorText = tab.Cursor.Peek();
            var currentActive = current.Peek();
            var sessionTabs = tabs.Peek().Where(t => ReferenceEquals(t.Session, tab.Session)).ToArray();
            var plans = new List<ReopenTabPlan>(sessionTabs.Length);
            for (int i = 0; i < sessionTabs.Length; i++)
            {
                var st = sessionTabs[i];
                plans.Add(new ReopenTabPlan(
                    Group: st.Group,
                    OldPath: fullPath,
                    NewPath: fullPath,
                    WasActive: ReferenceEquals(currentActive, st),
                    WasSelectedInGroup: ReferenceEquals(st.Group.Selected.Peek(), st),
                    ViewState: st.CaptureViewState()));
            }

            return (
                Valid: true,
                ReadOnly: tab.IsReadOnly,
                Path: fullPath,
                Text: text,
                Eol: eol,
                LanguageId: lang,
                IndentText: indentText,
                CursorText: cursorText,
                Plans: plans,
                TabsToClose: sessionTabs);
        }, ct).ConfigureAwait(false);

        if (!snapshot.Valid)
            return false;

        if (snapshot.ReadOnly)
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(NotificationSeverity.Warning, L("encoding.readOnlySave"), source: L("panel.problems")));
            return false;
        }

        try
        {
            RecordSelfSavedPathForWatcher(snapshot.Path);
            await Task.Run(() => WriteTextFileWithEncodingAtomic(snapshot.Path, snapshot.Text, snapshot.Eol, choice.Encoding), ct).ConfigureAwait(false);
            RecordSelfSavedPathForWatcher(snapshot.Path);
        }
        catch (Exception ex)
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(NotificationSeverity.Error, L("encoding.saveFailed", choice.Label, ex.Message), source: L("panel.problems")));
            return false;
        }

        // Reopen cleanly so WorkingCopy.Saved (Encoding, EncodingLabel, Eol, Fingerprint) stays 100% consistent,
        // while keeping status bar metadata populated across the brief close/reopen transition.
        bool isStandardUtf = choice.Encoding.CodePage is 65001 or 1200 or 1201;
        TextFile? preloadedCodePageFile = isStandardUtf
            ? null
            : await localFileInspector.ReadWithEncodingAsync(snapshot.Path, choice.Encoding, ct).ConfigureAwait(false);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(snapshot.Path));
        try
        {
            await InvokeOnUiAsync(() =>
            {
                if (IsTeardownStarted)
                    return false;

                pendingEncodingReopen.Value = new PendingEncodingReopenSnapshot(
                    FilePath: snapshot.Path,
                    EncodingLabel: choice.Label,
                    EolLabel: snapshot.Eol == "\r\n" ? "CRLF" : "LF",
                    LanguageId: snapshot.LanguageId,
                    IndentText: snapshot.IndentText,
                    CursorText: snapshot.CursorText);

                suppressClosedTabHistoryRecording = true;
                try
                {
                    for (int i = 0; i < snapshot.TabsToClose.Length; i++)
                    {
                        if (tabs.Peek().Contains(snapshot.TabsToClose[i]))
                            CloseTabCore(snapshot.TabsToClose[i], discard: true);
                    }
                }
                finally
                {
                    suppressClosedTabHistoryRecording = false;
                }

                EnsureDocumentSessionsInitialized().ReleaseBackgroundLease(uri);
                return true;
            }, ct).ConfigureAwait(false);

            var registry = EnsureDocumentSessionsInitialized();
            if (snapshot.Plans is { Count: > 0 })
            {
                EditorTab? tabToActivate = null;
                if (!isStandardUtf && preloadedCodePageFile is not null)
                {
                    tabToActivate = await InvokeOnUiAsync(() =>
                    {
                        EditorTab? firstAttached = null;
                        EditorTab? activeTarget = null;
                        for (int i = 0; i < snapshot.Plans.Count; i++)
                        {
                            var plan = snapshot.Plans[i];
                            var targetGroup = groups.Peek().Contains(plan.Group) ? plan.Group : groups.Peek()[0];
                            EditorTab attached;
                            if (firstAttached is null)
                            {
                                attached = AttachPreloadedFileSessionOnUi(
                                    snapshot.Path,
                                    preloadedCodePageFile,
                                    targetGroup,
                                    preserveFocus: !plan.WasActive,
                                    isLargeReadOnly: false,
                                    notice: null,
                                    openAsPreview: false,
                                    languageIdOverride: string.IsNullOrWhiteSpace(snapshot.LanguageId) ? null : snapshot.LanguageId);
                                firstAttached = attached;
                            }
                            else
                            {
                                attached = ShowSessionInGroupCore(firstAttached.Session, targetGroup, preserveFocus: !plan.WasActive);
                            }
                            attached.RestoreViewState(plan.ViewState);
                            sessionEncodingLabelOverrides.Remove(attached.Session.SessionId);
                            sessionPreferredEolOverrides.Remove(attached.Session.SessionId);
                            if (plan.WasActive)
                                activeTarget = attached;
                        }
                        return activeTarget ?? firstAttached;
                    }, ct).ConfigureAwait(false);
                }
                else
                {
                    for (int i = 0; i < snapshot.Plans.Count; i++)
                    {
                        var plan = snapshot.Plans[i];
                        var lease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View, ct).ConfigureAwait(false);
                        var reopened = await InvokeOnUiAsync(() =>
                        {
                            if (registry.IsShuttingDown || lease.Session.IsDisposed)
                            {
                                lease.Release(discard: false);
                                return null;
                            }

                            var targetGroup = groups.Peek().Contains(plan.Group) ? plan.Group : groups.Peek()[0];
                            var attached = AttachLeaseToGroup(lease, targetGroup, preserveFocus: !plan.WasActive);
                            if (!string.IsNullOrWhiteSpace(snapshot.LanguageId) &&
                                !string.Equals(attached.Language, snapshot.LanguageId, StringComparison.Ordinal))
                            {
                                attached.Session.Buffer.SetLanguage(snapshot.LanguageId);
                            }
                            attached.RestoreViewState(plan.ViewState);
                            sessionEncodingLabelOverrides.Remove(attached.Session.SessionId);
                            sessionPreferredEolOverrides.Remove(attached.Session.SessionId);
                            return attached;
                        }, ct).ConfigureAwait(false);

                        if (reopened is not null && plan.WasActive)
                            tabToActivate = reopened;
                    }
                }

                await InvokeOnUiAsync(() =>
                {
                    if (tabToActivate is not null && tabs.Peek().Contains(tabToActivate))
                        Activate(tabToActivate);
                    pendingEncodingReopen.Value = null;
                    BumpStatusPickerRevisionOnUi();
                    return true;
                }, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            UpdateOnUiOrInline(() =>
            {
                if (pendingEncodingReopen.Peek() is not null)
                    pendingEncodingReopen.Value = null;
            });
        }

        return true;
    }

    private void WriteTextFileWithEncodingAtomic(string fullPath, string lfText, string eol, Encoding encoding)
    {
        if (lfText.Contains('\0'))
            throw new InvalidDataException(L("encoding.nullChars"));

        var output = eol == "\r\n" ? lfText.Replace("\n", "\r\n", StringComparison.Ordinal) : lfText;
        var preamble = encoding.Preamble;
        int byteCount = checked(preamble.Length + encoding.GetByteCount(output));
        if (byteCount > LocalTextFiles.MaxBytes)
            throw new InvalidDataException(L("encoding.tooLarge"));

        var bytes = new byte[byteCount];
        preamble.CopyTo(bytes);
        encoding.GetBytes(output, bytes.AsSpan(preamble.Length));

        var dir = Path.GetDirectoryName(fullPath)!;
        var tempPath = Path.Combine(dir, $".awacode-enc-{Guid.NewGuid():N}.tmp");
        var fsOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            fsOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        bool created = false;
        try
        {
            using (var stream = new FileStream(tempPath, fsOptions))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
            {
                if ((File.GetAttributes(fullPath) & FileAttributes.ReadOnly) != 0)
                    throw new UnauthorizedAccessException(L("encoding.fileReadOnly"));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(tempPath, File.GetUnixFileMode(fullPath));
                File.Replace(tempPath, fullPath, null);
            }
            else
            {
                File.Move(tempPath, fullPath);
            }
            created = false;
        }
        finally
        {
            if (created && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    // ---- 3. End of Line Picker & Operations ----

    internal void OpenEndOfLinePickerOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        var tab = GetActiveEditableStatusTabOnUi();
        if (tab is null)
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "statusbar.eol_picker",
            async ct => await RunEndOfLinePickerAsync(tab, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private async Task RunEndOfLinePickerAsync(EditorTab tab, CancellationToken ct)
    {
        try
        {
            var currentEol = await InvokeOnUiAsync(() => GetEffectiveTabEolOnUi(tab), ct).ConfigureAwait(false);
            bool isCrlf = currentEol == "\r\n";

            var items = new List<ExtensionQuickPickItem>(2)
            {
                new(EolHandleLf, "LF", Description: !isCrlf ? $"Unix / macOS (\\n) · {L("indent.current")}" : "Unix / macOS (\\n)"),
                new(EolHandleCrlf, "CRLF", Description: isCrlf ? $"Windows (\\r\\n) · {L("indent.current")}" : "Windows (\\r\\n)"),
            };

            var pick = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: L("eol.title"),
                    PlaceHolder: L("eol.placeholder", isCrlf ? "CRLF (\\r\\n)" : "LF (\\n)"),
                    MatchOnDescription: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                ct).ConfigureAwait(false);

            if (!pick.Accepted || pick.SelectedHandle is not { } handle)
                return;

            var targetEol = handle == EolHandleCrlf ? "\r\n" : "\n";
            await InvokeOnUiAsync(() => SetTabEndOfLineOnUi(tab, targetEol), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Window, "statusbar.eol_picker.failed", ex, WindowId.Value, WorkspaceEpoch);
            UpdateOnUiOrInline(() => ShowNotificationOnUi(NotificationSeverity.Error, L("eol.failed", ex.Message), source: L("panel.problems")));
        }
    }

    internal bool SetActiveTabEndOfLineOnUi(string eol)
    {
        var tab = GetActiveEditableStatusTabOnUi();
        return tab is not null && SetTabEndOfLineOnUi(tab, eol);
    }

    private bool SetTabEndOfLineOnUi(EditorTab tab, string eol)
    {
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        if (eol is not ("\n" or "\r\n"))
            return false;

        if (tab.IsReadOnly)
        {
            ShowNotificationOnUi(NotificationSeverity.Warning, L("eol.readOnly"), source: L("panel.problems"));
            return false;
        }

        tab.Document.SetPreferredEol(eol);
        sessionPreferredEolOverrides[tab.Session.SessionId] = eol;

        var targetSeq = eol == "\r\n" ? EndOfLineSequence.CRLF : EndOfLineSequence.LF;
        var buffer = tab.Session.Buffer;
        if (buffer.EndOfLineSequence != targetSeq)
        {
            var batch = new EditorDocumentEditBatch(buffer.Version, [])
            {
                UndoStopBefore = true,
                UndoStopAfter = true,
                SetEndOfLine = targetSeq,
                Source = "workbench.action.editor.changeEOL",
            };
            buffer.ApplyEdits(batch);
        }

        BumpStatusPickerRevisionOnUi();
        return true;
    }

    // ---- 4. Language Mode Picker & Operations ----

    internal void OpenLanguageModePickerOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        var tab = GetActiveEditableStatusTabOnUi();
        if (tab is null)
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "statusbar.language_mode_picker",
            async ct => await RunLanguageModePickerAsync(tab, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private async Task RunLanguageModePickerAsync(EditorTab tab, CancellationToken ct)
    {
        try
        {
            var currentLang = await InvokeOnUiAsync(
                () => tab.Session.IsDisposed ? string.Empty : tab.Language,
                ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(currentLang))
                return;

            var descriptors = LanguageRegistry.All;
            var items = new List<ExtensionQuickPickItem>(descriptors.Count);
            var languageByHandle = new Dictionary<int, string>(descriptors.Count);
            int nextHandle = 1;

            // Show current language first for immediate visibility, followed by all remaining languages.
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < descriptors.Count; i++)
                {
                    var d = descriptors[i];
                    bool isCurrent = string.Equals(d.Id, currentLang, StringComparison.OrdinalIgnoreCase);
                    if ((pass == 0 && !isCurrent) || (pass == 1 && isCurrent))
                        continue;

                    int itemHandle = nextHandle++;
                    languageByHandle[itemHandle] = d.Id;
                    var extHint = d.Extensions.Count > 0 ? string.Join(" ", d.Extensions.Take(4)) : string.Empty;
                    var desc = isCurrent
                        ? (string.IsNullOrEmpty(extHint) ? L("language.current") : L("language.currentWithHint", extHint))
                        : extHint;
                    items.Add(new ExtensionQuickPickItem(
                        Handle: itemHandle,
                        Label: string.Equals(d.Id, LanguageRegistry.PlaintextId, StringComparison.Ordinal)
                            ? L("status.plainText")
                            : d.DisplayName,
                        Description: string.IsNullOrEmpty(desc) ? null : desc,
                        Detail: d.Id));
                }
            }

            var pick = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: L("language.title"),
                    PlaceHolder: L("language.placeholder", FormatStatusBarLanguage(currentLang), currentLang),
                    MatchOnDescription: true,
                    MatchOnDetail: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                ct).ConfigureAwait(false);

            if (!pick.Accepted || pick.SelectedHandle is not { } handle)
                return;

            if (!languageByHandle.TryGetValue(handle, out var selectedLang))
                return;

            await InvokeOnUiAsync(() => SetTabLanguageModeOnUi(tab, selectedLang), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Window, "statusbar.language_mode_picker.failed", ex, WindowId.Value, WorkspaceEpoch);
            UpdateOnUiOrInline(() => ShowNotificationOnUi(NotificationSeverity.Error, L("language.failed", ex.Message), source: L("panel.problems")));
        }
    }

    internal bool SetActiveTabLanguageModeOnUi(string languageId)
    {
        var tab = GetActiveEditableStatusTabOnUi();
        return tab is not null && SetTabLanguageModeOnUi(tab, languageId);
    }

    private bool SetTabLanguageModeOnUi(EditorTab tab, string languageId)
    {
        if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || string.IsNullOrWhiteSpace(languageId))
            return false;

        var normalized = LanguageRegistry.NormalizeLanguageId(languageId);
        tab.Session.Buffer.SetLanguage(normalized);

        var updatedSettings = ResolveEditorSettingsForTab(tab.Session.CanonicalUri, normalized);
        ApplySettingsToSessionTabsOnUi(tab.Session, updatedSettings);

        SyncConfigurationContextKeysForActiveTabOnUi();
        NotifyOutlineActiveTabChangedOnUi(tab);
        extensions.NotifyWorkbenchLayoutChanged();
        BumpStatusPickerRevisionOnUi();
        return true;
    }

    // ---- 5. Breadcrumbs Folder Navigation Picker ----

    internal void OpenBreadcrumbFolderPickerOnUi(string folderFullPath)
    {
        if (!WindowScope.IsActive || IsTeardownStarted || string.IsNullOrWhiteSpace(folderFullPath))
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "breadcrumbs.folder_picker",
            async ct => await RunBreadcrumbFolderPickerAsync(folderFullPath, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private async Task RunBreadcrumbFolderPickerAsync(string folderFullPath, CancellationToken ct)
    {
        try
        {
            string normalizedDir;
            try
            {
                normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderFullPath));
            }
            catch
            {
                return;
            }

            if (!Directory.Exists(normalizedDir))
                return;

            var workspaceRoot = await InvokeOnUiAsync(() => folder.Peek(), ct).ConfigureAwait(false);

            var entries = await Task.Run(() => EnumerateBreadcrumbDirectoryEntries(normalizedDir), ct).ConfigureAwait(false);

            var items = new List<ExtensionQuickPickItem>(entries.Count);
            var targetByHandle = new Dictionary<int, (string FullPath, bool IsDirectory)>(entries.Count);
            int nextHandle = 1;

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                int handle = nextHandle++;
                targetByHandle[handle] = entry;

                var name = Path.GetFileName(entry.FullPath);
                var label = entry.IsDirectory ? $"{name}/" : name;
                string? relDetail = null;
                if (!string.IsNullOrWhiteSpace(workspaceRoot))
                {
                    try { relDetail = Path.GetRelativePath(workspaceRoot, entry.FullPath); }
                    catch { relDetail = entry.FullPath; }
                }

                items.Add(new ExtensionQuickPickItem(
                    Handle: handle,
                    Label: label,
                    Description: entry.IsDirectory ? L("browse.folder") : null,
                    Detail: relDetail));
            }

            string displayFolderTitle;
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                try
                {
                    var rel = Path.GetRelativePath(workspaceRoot, normalizedDir);
                    displayFolderTitle = rel == "." ? Path.GetFileName(normalizedDir) : rel;
                }
                catch
                {
                    displayFolderTitle = Path.GetFileName(normalizedDir);
                }
            }
            else
            {
                displayFolderTitle = Path.GetFileName(normalizedDir);
            }

            var pick = await ShowQuickPickAsync(
                new ExtensionQuickPickOptions(
                    Title: L("browse.title", displayFolderTitle),
                    PlaceHolder: entries.Count > 0 ? L("browse.placeholder") : L("browse.empty"),
                    MatchOnDescription: true,
                    MatchOnDetail: true),
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                ct).ConfigureAwait(false);

            if (!pick.Accepted || pick.SelectedHandle is not { } selectedHandle)
                return;

            if (!targetByHandle.TryGetValue(selectedHandle, out var chosen))
                return;

            if (chosen.IsDirectory)
            {
                await RunBreadcrumbFolderPickerAsync(chosen.FullPath, ct).ConfigureAwait(false);
                return;
            }

            await InvokeOnUiAsync(() =>
            {
                if (!IsTeardownStarted && File.Exists(chosen.FullPath))
                    Open(chosen.FullPath);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Window, "breadcrumbs.folder_picker.failed", ex, WindowId.Value, WorkspaceEpoch);
            UpdateOnUiOrInline(() => ShowNotificationOnUi(NotificationSeverity.Error, L("browse.failed", ex.Message), source: L("workbench.recent")));
        }
    }

    private static List<(string FullPath, bool IsDirectory)> EnumerateBreadcrumbDirectoryEntries(string directoryPath)
    {
        var dirs = new List<string>();
        var files = new List<string>();

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(directoryPath))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || BreadcrumbSkippedDirectories.Contains(name))
                    continue;
                dirs.Add(dir);
            }

            foreach (var file in Directory.EnumerateFiles(directoryPath))
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name))
                    continue;
                files.Add(file);
            }
        }
        catch
        {
            // Return whatever entries were readable.
        }

        dirs.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));

        var result = new List<(string FullPath, bool IsDirectory)>(dirs.Count + files.Count);
        for (int i = 0; i < dirs.Count; i++)
            result.Add((dirs[i], true));
        for (int i = 0; i < files.Count; i++)
            result.Add((files[i], false));
        return result;
    }

    // ---- 6. Explorer Open Editors Helpers ----

    internal void CloseAllOpenEditorsOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            var snapshotGroups = groups.Peek();
            for (int i = snapshotGroups.Length - 1; i >= 0; i--)
            {
                var group = snapshotGroups[i];
                if (groups.Peek().Contains(group))
                    _ = CloseGroupNestedOnUi(group, discard: false);
            }
        });
    }
}
