using AwA.Code.Core.Foundation;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    public const int CommandPaletteMruCapacity = 16;

    private readonly Lock commandPaletteMruGate = new();
    private readonly List<string> commandPaletteMru = [with(capacity: CommandPaletteMruCapacity)];
    private readonly State<long> commandPaletteMruRevision = new(0);

    internal State<long> CommandPaletteMruRevisionState => commandPaletteMruRevision;

    /// <summary>
    /// Optional test seam supplying clipboard text deterministically for <see cref="CompareActiveFileWithClipboardAsync"/>
    /// in headless hosts without a native OS clipboard.
    /// </summary>
    internal Func<CancellationToken, Task<string?>>? ClipboardTextProviderOverrideForTesting { get; set; }

    // ---- Command Palette MRU ----

    /// <summary>
    /// Records a command ID as the most recently used entry (index 0), deduplicating existing entries
    /// and evicting the oldest entry beyond <see cref="CommandPaletteMruCapacity"/> (16).
    /// </summary>
    public void RecordCommandPaletteMruOnUi(string? commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return;

        var trimmed = commandId.Trim();
        bool changed = false;

        lock (commandPaletteMruGate)
        {
            int existingIndex = -1;
            for (int i = 0; i < commandPaletteMru.Count; i++)
            {
                if (string.Equals(commandPaletteMru[i], trimmed, StringComparison.Ordinal))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex == 0)
                return;

            if (existingIndex > 0)
            {
                commandPaletteMru.RemoveAt(existingIndex);
            }
            else if (commandPaletteMru.Count >= CommandPaletteMruCapacity)
            {
                commandPaletteMru.RemoveAt(commandPaletteMru.Count - 1);
            }

            commandPaletteMru.Insert(0, trimmed);
            changed = true;
        }

        if (changed)
            BumpCommandPaletteMruRevisionThreadSafe();
    }

    /// <summary>
    /// Returns the 0-based MRU rank (<c>0..15</c>, where <c>0</c> is most recent) for <paramref name="commandId"/>,
    /// or <c>-1</c> if the command is not in the MRU list.
    /// </summary>
    public int GetCommandPaletteMruIndex(string? commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return -1;

        var trimmed = commandId.Trim();
        lock (commandPaletteMruGate)
        {
            for (int i = 0; i < commandPaletteMru.Count; i++)
            {
                if (string.Equals(commandPaletteMru[i], trimmed, StringComparison.Ordinal))
                    return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Returns an immutable point-in-time snapshot of recorded command IDs ordered from most recent to oldest.
    /// </summary>
    public IReadOnlyList<string> GetCommandPaletteMruSnapshot()
    {
        lock (commandPaletteMruGate)
        {
            return commandPaletteMru.Count == 0
                ? Array.Empty<string>()
                : commandPaletteMru.ToArray();
        }
    }

    /// <summary>Clears all recorded Command Palette MRU entries.</summary>
    public void ClearCommandPaletteMruOnUi()
    {
        bool changed;
        lock (commandPaletteMruGate)
        {
            changed = commandPaletteMru.Count > 0;
            if (changed)
                commandPaletteMru.Clear();
        }

        if (changed)
            BumpCommandPaletteMruRevisionThreadSafe();
    }

    private void BumpCommandPaletteMruRevisionThreadSafe()
    {
        if (uiDispatcher.CheckAccess() || !IsMounted)
            commandPaletteMruRevision.Value = commandPaletteMruRevision.Peek() + 1;
        else if (uiDispatcher.IsAlive)
            Post(() => commandPaletteMruRevision.Value = commandPaletteMruRevision.Peek() + 1);
    }

    // ---- Compare Active File With Clipboard ----

    /// <summary>
    /// Triggers <see cref="CompareActiveFileWithClipboardAsync"/> from UI actions or commands.
    /// </summary>
    public void CompareActiveFileWithClipboardOnUi()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        Tasks.Run(
            DiagnosticCategories.Window,
            "workbench.compare_active_file_with_clipboard",
            async ct => { _ = await CompareActiveFileWithClipboardAsync(ct).ConfigureAwait(false); },
            epoch: WindowEpoch);
    }

    /// <summary>
    /// Compares the current clipboard text (left / original, titled <c>剪贴板</c>) against the active editor buffer
    /// (right / modified) in the workbench's native read-only diff view.
    /// </summary>
    public async Task<bool> CompareActiveFileWithClipboardAsync(CancellationToken ct = default)
    {
        if (!WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        var activeCapture = await RunOnUiOrInlineAsync(() =>
        {
            var tab = current.Peek();
            if (tab is null || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            {
                ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    L("compare.noActiveFile"),
                    source: L("compare.source"));
                return (Tab: (EditorTab?)null, IsNonText: false);
            }

            if (TryGetNonTextTabPayloadOnUi(tab, out _))
            {
                ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    L("compare.notTextFile"),
                    source: L("compare.source"));
                return (Tab: (EditorTab?)null, IsNonText: true);
            }

            return (Tab: (EditorTab?)tab, IsNonText: false);
        }, ct).ConfigureAwait(false);

        if (activeCapture.Tab is not { } targetTab)
            return false;

        string? clipboardText;
        try
        {
            clipboardText = await ReadClipboardTextForCompareAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Warning,
                L("compare.clipboardReadFailed", ex.Message),
                source: L("compare.source")));
            return false;
        }

        if (string.IsNullOrEmpty(clipboardText))
        {
            UpdateOnUiOrInline(() => ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("compare.clipboardEmpty"),
                source: L("compare.source")));
            return false;
        }

        return await RunOnUiOrInlineAsync(() =>
        {
            if (!WindowScope.IsActive || IsTeardownStarted || ct.IsCancellationRequested)
                return false;

            if (targetTab.Session.IsDisposed || targetTab.Session.Buffer.IsDisposed)
            {
                ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    L("compare.fileClosed"),
                    source: L("compare.source"));
                return false;
            }

            var fullPath = targetTab.Document.Path;
            var fileName = targetTab.Document.Name;
            var workspaceRoot = WorkspaceFolderPath ?? string.Empty;
            var rightLabel = ResolveClipboardCompareRightLabel(targetTab, workspaceRoot);
            var modifiedText = targetTab.Document.Text;

            var snapshot = new GitDiffSnapshot(
                Kind: GitDiffKind.Commit,
                RepositoryRoot: workspaceRoot,
                RelativePath: L("compare.clipboardVs", rightLabel),
                FullPath: fullPath,
                LanguageId: targetTab.Language,
                Title: L("compare.clipboardVs", fileName),
                LeftLabel: L("compare.clipboard"),
                RightLabel: rightLabel,
                LeftText: clipboardText,
                RightText: modifiedText,
                IsReadOnly: true,
                IsBinary: false,
                HasUnsavedBufferWarning: false,
                WarningMessage: null);

            if (settingsModalOpen.Peek())
                settingsModalOpen.Value = false;
            if (settingsEditorTabOpen.Peek())
                settingsEditorTabOpen.Value = false;
            if (KeybindingsEditorTabOpenState.Peek())
                CloseKeybindingsEditorTabOnUi();
            if (GitGraphOpenState.Peek())
                CloseGitGraphOnUi();

            comparison.Value = null;
            ResetGitDiffDraftStateOnUi(0);
            gitDiff.Value = snapshot;
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<string?> ReadClipboardTextForCompareAsync(CancellationToken ct)
    {
        if (ClipboardTextProviderOverrideForTesting is { } overrideProvider)
            return await overrideProvider(ct).ConfigureAwait(false);

        // AwAUI.Platform.Clipboard.GetTextAsync must be initiated on the UI thread.
        var clipboardTask = await RunOnUiOrInlineAsync(() =>
        {
            try
            {
                return Root?.Input.Clipboard?.GetTextAsync();
            }
            catch
            {
                return null;
            }
        }, ct).ConfigureAwait(false);

        if (clipboardTask is null)
            return null;

        return await clipboardTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private static string ResolveClipboardCompareRightLabel(EditorTab tab, string workspaceRoot)
    {
        if (tab.Document.IsUntitled || string.IsNullOrWhiteSpace(workspaceRoot))
            return tab.Document.Name;

        try
        {
            var rel = Path.GetRelativePath(workspaceRoot, tab.Document.Path);
            if (!string.IsNullOrWhiteSpace(rel) && !rel.StartsWith("..", StringComparison.Ordinal))
                return rel.Replace('\\', '/');
        }
        catch
        {
            // Fall back to display file name.
        }

        return tab.Document.Name;
    }
}
