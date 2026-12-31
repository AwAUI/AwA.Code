using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop.LanguageServices;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using CoreTextRange = AwA.Code.Core.TextRange;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Single resolved LSP reference entry rendered inside the bottom panel <c>引用</c> tab.
/// </summary>
public sealed record ReferenceLocationItem(
    Uri DocumentUri,
    string CanonicalUriKey,
    string FilePath,
    string FileName,
    string RelativePath,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string LinePreview,
    int PreviewHighlightStart,
    int PreviewHighlightLength);

/// <summary>
/// Per-file grouping of references rendered inside the bottom panel <c>引用</c> tab.
/// </summary>
public sealed record ReferencesFileGroup(
    Uri DocumentUri,
    string CanonicalUriKey,
    string FilePath,
    string FileName,
    string SecondaryPath,
    IReadOnlyList<ReferenceLocationItem> Items);

/// <summary>
/// Immutable snapshot of the active LSP References query displayed in the bottom panel <c>引用</c> tab.
/// </summary>
public sealed record ReferencesPanelResult(
    string? SymbolLabel,
    Uri? OriginUri,
    int OriginLineNumber,
    int OriginColumn,
    long WorkspaceEpoch,
    IReadOnlyList<ReferencesFileGroup> FileGroups,
    int TotalCount);

/// <summary>
/// P5-SHELL-WIRING multi-channel Output panel and LSP References panel integration for <see cref="Workbench"/>.
/// </summary>
public sealed partial class Workbench
{
    public const string LanguageServicesOutputChannel = "语言服务";
    public const string ExtensionHostOutputChannel = "扩展宿主";
    public const string GitOutputChannel = "Git";
    public const string WorkbenchOutputChannel = "工作台";
    public const int MaxOutputLinesPerChannel = 1000;

    private static readonly string[] BuiltInOutputChannels =
    [
        LanguageServicesOutputChannel,
        ExtensionHostOutputChannel,
        GitOutputChannel,
        WorkbenchOutputChannel,
    ];

    private sealed class OutputChannelRingBuffer(int capacity)
    {
        private readonly string[] buffer = new string[capacity];
        private int head;
        private int count;

        public void Append(string line)
        {
            if (count < buffer.Length)
            {
                buffer[(head + count) % buffer.Length] = line;
                count++;
            }
            else
            {
                buffer[head] = line;
                head = (head + 1) % buffer.Length;
            }
        }

        public void Clear()
        {
            Array.Clear(buffer, 0, buffer.Length);
            head = 0;
            count = 0;
        }

        public string[] Snapshot()
        {
            if (count == 0)
                return [];

            var result = new string[count];
            for (int i = 0; i < count; i++)
                result[i] = buffer[(head + i) % buffer.Length];
            return result;
        }
    }

    // ---- Output panel state ----
    private readonly Lock outputChannelsLock = new();
    private readonly List<string> outputChannelOrder = [.. BuiltInOutputChannels];
    private readonly Dictionary<string, OutputChannelRingBuffer> outputChannelBuffers = CreateInitialOutputBuffers();
    private readonly State<string> activeOutputChannel = new(LanguageServicesOutputChannel);
    private readonly State<long> outputRevision = new(0);
    private int outputUiSyncScheduled;
    private long outputMutationSequence;

    // ---- References panel state ----
    private readonly State<ReferencesPanelResult?> activeReferencesResult = new((ReferencesPanelResult?)null);
    private readonly State<HashSet<string>> collapsedReferenceFileGroups = new(new HashSet<string>(StringComparer.Ordinal));
    private readonly State<string?> selectedReferenceItemKey = new((string?)null);

    internal State<string> ActiveOutputChannelState => activeOutputChannel;
    internal State<long> OutputRevisionState => outputRevision;
    internal State<ReferencesPanelResult?> ActiveReferencesResultState => activeReferencesResult;
    internal State<HashSet<string>> CollapsedReferenceFileGroupsState => collapsedReferenceFileGroups;
    internal State<string?> SelectedReferenceItemKeyState => selectedReferenceItemKey;

    private static Dictionary<string, OutputChannelRingBuffer> CreateInitialOutputBuffers()
    {
        var map = new Dictionary<string, OutputChannelRingBuffer>(StringComparer.Ordinal);
        for (int i = 0; i < BuiltInOutputChannels.Length; i++)
            map[BuiltInOutputChannels[i]] = new OutputChannelRingBuffer(MaxOutputLinesPerChannel);
        return map;
    }

    // =========================================================================
    // Public Reflection-Free API — Multi-Channel Output Panel
    // =========================================================================

    public string ActiveOutputChannel => activeOutputChannel.Peek();

    /// <summary>
    /// Returns the localized display label for an Output channel. Built-in channel IDs stay stable
    /// (they are used as lookup keys and <c>data-channel</c> values); only their visible names are localized.
    /// </summary>
    internal string GetOutputChannelDisplayName(string channel) => channel switch
    {
        LanguageServicesOutputChannel => L("output.channel.languageServices"),
        ExtensionHostOutputChannel => L("output.channel.extensionHost"),
        WorkbenchOutputChannel => L("output.channel.workbench"),
        _ => channel,
    };

    public IReadOnlyList<string> OutputChannels
    {
        get
        {
            List<string> list;
            lock (outputChannelsLock)
                list = [.. outputChannelOrder];

            var extChannels = extensions.ExtensionOutputChannels.Peek();
            if (extChannels.Count > 0)
            {
                var seen = new HashSet<string>(list, StringComparer.Ordinal);
                foreach (var snap in extChannels.Values)
                {
                    var label = string.IsNullOrWhiteSpace(snap.Label) ? snap.ChannelId : snap.Label.Trim();
                    if (seen.Add(label))
                        list.Add(label);
                }
            }

            return list;
        }
    }

    public void SelectOutputChannel(string channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
            return;

        var normalized = channel.Trim();
        lock (outputChannelsLock)
            EnsureOutputChannelLocked(normalized);

        RunProblemsUiMutation(() =>
        {
            if (!string.Equals(activeOutputChannel.Peek(), normalized, StringComparison.Ordinal))
                activeOutputChannel.Value = normalized;
        });
    }

    public void AppendOutputLine(string channel, string message)
    {
        if (string.IsNullOrWhiteSpace(channel) || message is null)
            return;

        var normalizedChannel = channel.Trim();
        var timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var normalizedText = message.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalizedText.Split('\n');

        lock (outputChannelsLock)
        {
            var ring = EnsureOutputChannelLocked(normalizedChannel);
            for (int i = 0; i < rawLines.Length; i++)
            {
                var line = rawLines[i];
                if (rawLines.Length > 1 && i == rawLines.Length - 1 && line.Length == 0)
                    continue;
                ring.Append($"[{timestamp}] {line}");
            }
        }

        Interlocked.Increment(ref outputMutationSequence);
        ScheduleOutputUiSync();
    }

    public IReadOnlyList<string> GetOutputLines(string channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
            return [];

        var normalized = channel.Trim();
        string[]? builtInLines = null;
        lock (outputChannelsLock)
        {
            if (outputChannelBuffers.TryGetValue(normalized, out var ring))
                builtInLines = ring.Snapshot();
        }

        if (builtInLines is { Length: > 0 })
            return builtInLines;

        var extChannels = extensions.ExtensionOutputChannels.Peek();
        foreach (var snap in extChannels.Values)
        {
            if (string.Equals(snap.Label?.Trim(), normalized, StringComparison.Ordinal) ||
                string.Equals(snap.ChannelId, normalized, StringComparison.Ordinal))
            {
                return snap.GetLines();
            }
        }

        return builtInLines ?? [];
    }

    public void ClearOutputChannel(string? channel = null)
    {
        var target = string.IsNullOrWhiteSpace(channel) ? activeOutputChannel.Peek() : channel.Trim();
        lock (outputChannelsLock)
        {
            if (outputChannelBuffers.TryGetValue(target, out var ring))
                ring.Clear();
        }

        Interlocked.Increment(ref outputMutationSequence);
        ScheduleOutputUiSync();
    }

    private OutputChannelRingBuffer EnsureOutputChannelLocked(string channel)
    {
        if (!outputChannelBuffers.TryGetValue(channel, out var ring))
        {
            ring = new OutputChannelRingBuffer(MaxOutputLinesPerChannel);
            outputChannelBuffers[channel] = ring;
            outputChannelOrder.Add(channel);
        }

        return ring;
    }

    private void ScheduleOutputUiSync()
    {
        if (IsTeardownStarted)
            return;

        if (uiDispatcher.CheckAccess())
        {
            SyncOutputRevisionOnUi();
            return;
        }

        if (!uiDispatcher.IsAlive)
            return;

        if (Interlocked.Exchange(ref outputUiSyncScheduled, 1) != 0)
            return;

        if (!uiDispatcher.TryPost(
            SyncOutputRevisionOnUi,
            expectedEpoch: null,
            category: DiagnosticCategories.Window,
            operationName: "output.sync"))
        {
            Interlocked.Exchange(ref outputUiSyncScheduled, 0);
        }
    }

    private void SyncOutputRevisionOnUi()
    {
        Interlocked.Exchange(ref outputUiSyncScheduled, 0);
        if (IsTeardownStarted)
            return;

        var rev = Volatile.Read(ref outputMutationSequence);
        if (outputRevision.Peek() != rev)
            outputRevision.Value = rev;
    }

    // =========================================================================
    // Public Reflection-Free API — LSP References Bottom Panel
    // =========================================================================

    public ReferencesPanelResult? ActiveReferencesResult
    {
        get
        {
            var currentResult = activeReferencesResult.Peek();
            return currentResult is not null && currentResult.WorkspaceEpoch == WorkspaceEpoch
                ? currentResult
                : null;
        }
    }

    public async Task<ReferencesPanelResult> ShowReferencesInPanelAsync(
        IReadOnlyList<LanguageClientLocation> locations,
        Uri? originUri = null,
        int originLineNumber = 0,
        int originColumn = 0,
        string? symbolLabel = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(locations);
        ct.ThrowIfCancellationRequested();

        var expectedEpoch = WorkspaceEpoch;
        var workspaceRoot = WorkspaceFolderPath ?? string.Empty;

        // Snapshot open documents on UI thread so preview lines reflect live unsaved buffers accurately.
        Dictionary<string, string[]> openDocLinesByKey;
        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
        {
            openDocLinesByKey = CaptureOpenSessionLinesOnUi();
        }
        else
        {
            openDocLinesByKey = await InvokeOnUiAsync(CaptureOpenSessionLinesOnUi, ct).ConfigureAwait(false);
        }

        var result = await Task.Run(
            () => BuildReferencesPanelResult(
                locations,
                openDocLinesByKey,
                workspaceRoot,
                originUri,
                originLineNumber,
                originColumn,
                symbolLabel,
                expectedEpoch,
                ct),
            ct).ConfigureAwait(false);

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || IsTeardownStarted)
            return result;

        void CommitOnUi()
        {
            if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || IsTeardownStarted)
                return;

            activeReferencesResult.Value = result;
            collapsedReferenceFileGroups.Value = new HashSet<string>(StringComparer.Ordinal);
            selectedReferenceItemKey.Value = result.FileGroups.Count > 0 && result.FileGroups[0].Items.Count > 0
                ? BuildReferenceItemKey(result.FileGroups[0].Items[0])
                : null;
            OpenBottomPanelOnUi(ReferencesBottomPanelTabId);
        }

        if (uiDispatcher.CheckAccess() || !uiDispatcher.IsAlive)
            CommitOnUi();
        else
            await InvokeOnUiAsync(() => { CommitOnUi(); return true; }, ct).ConfigureAwait(false);

        return result;
    }

    public void ClearReferencesPanel() => RunProblemsUiMutation(() =>
    {
        activeReferencesResult.Value = null;
        if (collapsedReferenceFileGroups.Peek().Count > 0)
            collapsedReferenceFileGroups.Value = new HashSet<string>(StringComparer.Ordinal);
        selectedReferenceItemKey.Value = null;
    });

    public void ToggleReferenceFileGroupCollapsed(string canonicalUriKey)
    {
        if (string.IsNullOrWhiteSpace(canonicalUriKey))
            return;

        RunProblemsUiMutation(() =>
        {
            var next = new HashSet<string>(collapsedReferenceFileGroups.Peek(), StringComparer.Ordinal);
            if (!next.Remove(canonicalUriKey))
                next.Add(canonicalUriKey);
            collapsedReferenceFileGroups.Value = next;
        });
    }

    public void CollapseAllReferenceFileGroups() => RunProblemsUiMutation(() =>
    {
        if (activeReferencesResult.Peek() is not { } result)
            return;

        var next = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < result.FileGroups.Count; i++)
            next.Add(result.FileGroups[i].CanonicalUriKey);
        collapsedReferenceFileGroups.Value = next;
    });

    public void ExpandAllReferenceFileGroups() => RunProblemsUiMutation(() =>
    {
        if (collapsedReferenceFileGroups.Peek().Count > 0)
            collapsedReferenceFileGroups.Value = new HashSet<string>(StringComparer.Ordinal);
    });

    public async Task<bool> NavigateToReferenceAsync(ReferenceLocationItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted || ct.IsCancellationRequested)
            return false;

        if (!item.DocumentUri.IsFile)
            return false;

        var expectedEpoch = WorkspaceEpoch;
        Uri resolvedTargetUri;
        try
        {
            resolvedTargetUri = await InvokeOnUiAsync(
                () => FindOpenSessionByCanonicalOrRealUri(item.DocumentUri)?.CanonicalUri
                    ?? WorkspaceEditTransactionCoordinator.CanonicalizeUri(item.DocumentUri),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || ct.IsCancellationRequested)
            return false;

        int startLine = Math.Max(1, item.StartLineNumber);
        int startCol = Math.Max(1, item.StartColumn);
        int endLine = Math.Max(startLine, item.EndLineNumber);
        int endCol = endLine == startLine
            ? Math.Max(startCol, item.EndColumn)
            : Math.Max(1, item.EndColumn);

        var targetRange = new CoreTextRange(startLine, startCol, endLine, endCol);

        EditorTab shown;
        try
        {
            shown = await ShowDocumentFromExtensionCoreAsync(
                resolvedTargetUri,
                viewColumn: ExtensionViewColumn.Active,
                preserveFocus: false,
                selection: targetRange,
                cancellation: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch || shown.Session.IsDisposed)
            return false;

        try
        {
            await InvokeOnUiAsync(() =>
            {
                if (shown.Session.IsDisposed || WorkspaceEpoch != expectedEpoch)
                    return false;

                selectedReferenceItemKey.Value = BuildReferenceItemKey(item);
                ApplyClampedNavigationOnUi(
                    shown,
                    startLine,
                    startCol,
                    endLine,
                    endCol,
                    selectionSource: "references");
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        return shown.EditorId is not null;
    }

    internal async Task<IReadOnlyList<LanguageClientLocation>> GoToReferencesAndShowPanelFromCommandAsync(
        CommandTarget? target,
        CancellationToken cancellation)
    {
        var origin = await InvokeOnUiAsync(() =>
        {
            var tab = ResolveTabForTargetOnUi(target);
            if (tab is null || tab.Session.IsDisposed || comparison.Peek()?.Tab == tab)
                return ((EditorTab Tab, Uri Uri, int Line, int Column, string? SymbolLabel)?)null;

            var (line, col) = CaptureTabCursorPositionOnUi(tab);
            var symbol = TryExtractIdentifierAtPosition(tab.Session.Buffer, line, col);
            return (tab, tab.Session.CanonicalUri, line, col, symbol);
        }, cancellation).ConfigureAwait(false);

        var locations = await GoToReferencesFromCommandAsync(target, cancellation).ConfigureAwait(false);
        if (locations.Count == 0 && origin is { } fallbackOrigin && !fallbackOrigin.Tab.Session.IsDisposed && !fallbackOrigin.Tab.Session.Buffer.IsDisposed)
        {
            var refProvider = fallbackOrigin.Tab.HoverAndNavigation is { IsDisposed: false } reg
                ? reg.ReferenceProvider
                : new LanguageFeatures.WorkspaceReferenceProvider(this);
            locations = await refProvider.ProvideReferencesAsync(
                fallbackOrigin.Tab.Session.Buffer,
                new AwA.Arc.Editor.TextPosition(fallbackOrigin.Line, fallbackOrigin.Column),
                includeDeclaration: true,
                ct: cancellation).ConfigureAwait(false);
        }

        if (WindowScope.IsActive && uiDispatcher.IsAlive && !cancellation.IsCancellationRequested && origin is { } info)
        {
            await ShowReferencesInPanelAsync(
                locations,
                originUri: info.Uri,
                originLineNumber: info.Line,
                originColumn: info.Column,
                symbolLabel: info.SymbolLabel,
                ct: cancellation).ConfigureAwait(false);
        }

        return locations;
    }

    internal async Task<bool> TryExecuteReferenceCodeLensCommandAsync(
        EditorTab sourceTab,
        CodeEditorCommand command,
        CancellationToken cancellation = default)
    {
        if (string.Equals(
            command.Id,
            LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId,
            StringComparison.Ordinal))
        {
            await ShowCodeLensReferencesCoreAsync(
                command.Arguments,
                openBottomPanel: false,
                preferredSourceTab: sourceTab,
                cancellation: cancellation).ConfigureAwait(false);
            return true;
        }

        return await ExecuteArcLanguageCommandFromEditorAsync(sourceTab.Session.CanonicalUri, command, cancellation)
            .ConfigureAwait(false);
    }

    internal Task<IReadOnlyList<LanguageClientLocation>> ShowCodeLensReferencesFromCommandAsync(
        IReadOnlyList<object?>? arguments,
        CancellationToken cancellation) =>
        ShowCodeLensReferencesCoreAsync(
            arguments,
            openBottomPanel: true,
            preferredSourceTab: null,
            cancellation: cancellation);

    private async Task<IReadOnlyList<LanguageClientLocation>> ShowCodeLensReferencesCoreAsync(
        IReadOnlyList<object?>? arguments,
        bool openBottomPanel,
        EditorTab? preferredSourceTab,
        CancellationToken cancellation)
    {
        Uri? uri = null;
        int line = 1;
        int col = 1;
        string? symbolName = null;

        if (arguments is { Count: > 0 })
        {
            if (arguments[0] is Uri u)
                uri = u;
            else if (arguments[0] is string uriStr && Uri.TryCreate(uriStr, UriKind.Absolute, out var parsedUri))
                uri = parsedUri;
            else if (arguments[0] is System.Text.Json.JsonElement je0 && je0.ValueKind == System.Text.Json.JsonValueKind.String &&
                     Uri.TryCreate(je0.GetString(), UriKind.Absolute, out var jsonUri))
                uri = jsonUri;

            if (arguments.Count > 1)
                line = Math.Max(1, ParseIntCommandArg(arguments[1], 1));
            if (arguments.Count > 2)
                col = Math.Max(1, ParseIntCommandArg(arguments[2], 1));
            if (arguments.Count > 3)
                symbolName = ParseStringCommandArg(arguments[3]);
        }

        var targetInfo = await InvokeOnUiAsync(() =>
        {
            EditorSession? session = uri is not null
                ? FindOpenSessionByCanonicalOrRealUri(uri)
                : (preferredSourceTab is { Session.IsDisposed: false } ? preferredSourceTab.Session : current.Peek()?.Session);
            if (session is null || session.IsDisposed || session.Buffer.IsDisposed)
                return ((Uri Uri, string LanguageId, string? SymbolName)?)null;

            var resolvedSymbol = string.IsNullOrWhiteSpace(symbolName)
                ? TryExtractIdentifierAtPosition(session.Buffer, line, col)
                : symbolName;
            return (session.CanonicalUri, session.Buffer.LanguageId, resolvedSymbol);
        }, cancellation).ConfigureAwait(false);

        if (targetInfo is not { } info)
            return [];

        symbolName = info.SymbolName;

        IReadOnlyList<LanguageClientLocation> locations = [];
        try
        {
            locations = await RequestLspReferencesAsync(info.Uri, line, col, includeDeclaration: true, ct: cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            locations = [];
        }

        if (locations.Count == 0 && !string.IsNullOrWhiteSpace(symbolName))
        {
            var localFallback = await InvokeOnUiAsync(() =>
            {
                var session = FindOpenSessionByCanonicalOrRealUri(info.Uri);
                if (session is null || session.IsDisposed || session.Buffer.IsDisposed)
                    return ((string Text, string? WorkspaceRoot, Dictionary<string, (Uri CanonicalUri, string Text)> OpenDocs)?)null;

                var openSessions = GetAllOpenSessionsCore();
                var openMap = new Dictionary<string, (Uri CanonicalUri, string Text)>(openSessions.Count, StringComparer.Ordinal);
                for (int i = 0; i < openSessions.Count; i++)
                {
                    var s = openSessions[i];
                    if (s.IsDisposed || s.Buffer.IsDisposed || !s.CanonicalUri.IsFile || s.Document.IsLargeFileReadOnly)
                        continue;
                    openMap[LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.NormalizePathKey(s.CanonicalUri.LocalPath)] =
                        (s.CanonicalUri, s.Buffer.GetText());
                }

                return (session.Buffer.GetText(), WorkspaceFolderPath, openMap);
            }, cancellation).ConfigureAwait(false);

            if (localFallback is { } fallback)
            {
                locations = await Task.Run(
                    () => LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.FindReferenceLocations(
                        symbolName!,
                        fallback.Text,
                        info.Uri,
                        info.LanguageId,
                        fallback.WorkspaceRoot,
                        fallback.OpenDocs,
                        cancellation),
                    cancellation).ConfigureAwait(false);
            }
        }

        if (WindowScope.IsActive && uiDispatcher.IsAlive && !cancellation.IsCancellationRequested)
        {
            if (openBottomPanel || locations.Count == 0)
            {
                await ShowReferencesInPanelAsync(
                    locations,
                    originUri: info.Uri,
                    originLineNumber: line,
                    originColumn: col,
                    symbolLabel: symbolName,
                    ct: cancellation).ConfigureAwait(false);
            }

            if (locations.Count > 0)
            {
                await InvokeOnUiAsync(() =>
                {
                    var targetTab = ResolvePeekSourceTabOnUi(info.Uri, preferredSourceTab);
                    if (targetTab is null || targetTab.Session.IsDisposed)
                        return false;
                    OpenPeekViewOnUi(
                        targetTab,
                        new AwA.Arc.Editor.TextPosition(line, col),
                        L("output.references"),
                        string.IsNullOrWhiteSpace(symbolName) ? L("output.references") : symbolName!,
                        locations);
                    return true;
                }, cancellation).ConfigureAwait(false);
            }
        }

        return locations;

        static int ParseIntCommandArg(object? raw, int fallback) => raw switch
        {
            int i => i,
            long l => (int)l,
            double d when double.IsFinite(d) => (int)Math.Round(d),
            string s when int.TryParse(s, CultureInfo.InvariantCulture, out var parsed) => parsed,
            System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.Number && je.TryGetInt32(out var ji) => ji,
            _ => fallback,
        };

        static string? ParseStringCommandArg(object? raw) => raw switch
        {
            string s => s,
            System.Text.Json.JsonElement je when je.ValueKind == System.Text.Json.JsonValueKind.String => je.GetString(),
            _ => null,
        };
    }

    private EditorTab? ResolvePeekSourceTabOnUi(Uri targetUri, EditorTab? preferredTab)
    {
        if (preferredTab is { Session.IsDisposed: false })
            return preferredTab;

        var active = current.Peek();
        var targetKey = BuildPeekFileKey(targetUri, targetUri.OriginalString);
        if (active is { Session.IsDisposed: false } &&
            string.Equals(BuildPeekFileKey(active.Session.CanonicalUri, active.Document.Path), targetKey, StringComparison.Ordinal))
        {
            return active;
        }

        var openTabs = tabs.Peek();
        for (int i = 0; i < openTabs.Length; i++)
        {
            var candidate = openTabs[i];
            if (!candidate.Session.IsDisposed &&
                string.Equals(BuildPeekFileKey(candidate.Session.CanonicalUri, candidate.Document.Path), targetKey, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return active is { Session.IsDisposed: false } ? active : null;
    }

    internal void TriggerNavigateToReferenceFromUi(ReferenceLocationItem item)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        Tasks.Track(
            DiagnosticCategories.Window,
            "references.navigate",
            NavigateToReferenceSafeAsync(item),
            WorkspaceEpoch);
    }

    internal void OnOutputAndReferencesWorkspaceChanged(long workspaceEpoch)
    {
        AppendOutputLine(WorkbenchOutputChannel, L("output.workspaceSwitched", workspaceEpoch));
        RunProblemsUiMutation(() =>
        {
            ClosePeekViewOnUi(restoreEditorFocus: false);
            activeReferencesResult.Value = null;
            if (collapsedReferenceFileGroups.Peek().Count > 0)
                collapsedReferenceFileGroups.Value = new HashSet<string>(StringComparer.Ordinal);
            selectedReferenceItemKey.Value = null;
        });
    }

    // ---- Command wrappers that also log real Git outcomes to the Output ("Git") channel ----

    internal async Task<GitRepositorySnapshot> RefreshGitStatusFromCommandAsync(CancellationToken ct)
    {
        var snapshot = await RefreshGitStatusAsync(ct).ConfigureAwait(false);
        if (!snapshot.IsGitAvailable)
            AppendOutputLine(GitOutputChannel, L("output.gitUnavailable"));
        else if (!snapshot.IsRepository)
            AppendOutputLine(GitOutputChannel, L("output.notGitRepo"));
        else
            AppendOutputLine(
                GitOutputChannel,
                L("output.gitStatus", snapshot.BranchName ?? "(detached)", snapshot.StagedChanges.Count, snapshot.WorkingTreeChanges.Count + snapshot.UntrackedFiles.Count, snapshot.MergeConflicts.Count));
        return snapshot;
    }

    internal async Task<GitScmOperationResult> StageAllGitChangesFromCommandAsync(CancellationToken ct)
    {
        var result = await StageAllGitChangesAsync(ct).ConfigureAwait(false);
        AppendOutputLine(
            GitOutputChannel,
            result.Succeeded
                ? (string.IsNullOrWhiteSpace(result.Message) ? L("output.stageAllDone") : result.Message)
                : L("output.stageAllFailed", result.Message ?? L("output.unknownReason")));
        return result;
    }

    internal async Task<GitScmOperationResult> UnstageAllGitChangesFromCommandAsync(CancellationToken ct)
    {
        var result = await UnstageAllGitChangesAsync(ct).ConfigureAwait(false);
        AppendOutputLine(
            GitOutputChannel,
            result.Succeeded
                ? L("output.unstageAllDone")
                : L("output.unstageAllFailed", result.Message ?? L("output.unknownReason")));
        return result;
    }

    // ---- UI builder entries called by BottomPanelHost (ProblemsPanel.cs) ----

    internal Node BuildOutputPanelHeaderActionsOnUi() =>
        new OutputPanelHeaderActions(this);

    internal Node BuildOutputPanelBodyOnUi() =>
        new OutputPanel(this);

    internal Node BuildReferencesPanelHeaderActionsOnUi() =>
        new ReferencesPanelHeaderActions(this);

    internal Node BuildReferencesPanelBodyOnUi() =>
        new ReferencesPanel(this);

    internal static string BuildReferenceItemKey(ReferenceLocationItem item, int? ordinal = null) =>
        ordinal.HasValue
            ? $"{item.CanonicalUriKey}|{item.StartLineNumber}:{item.StartColumn}-{item.EndLineNumber}:{item.EndColumn}|#{ordinal.Value.ToString(CultureInfo.InvariantCulture)}"
            : $"{item.CanonicalUriKey}|{item.StartLineNumber}:{item.StartColumn}-{item.EndLineNumber}:{item.EndColumn}";

    // ---- Private helpers ----

    private async Task NavigateToReferenceSafeAsync(ReferenceLocationItem item)
    {
        try
        {
            await NavigateToReferenceAsync(item, WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Post(() => error.Value = ex.Message);
        }
    }

    private Dictionary<string, string[]> CaptureOpenSessionLinesOnUi()
    {
        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var openSessions = GetAllOpenSessionsCore();
        for (int i = 0; i < openSessions.Count; i++)
        {
            var session = openSessions[i];
            if (session.IsDisposed || session.Buffer.IsDisposed)
                continue;

            var key = WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(session.CanonicalUri);
            if (map.ContainsKey(key))
                continue;

            int lineCount = Math.Max(1, session.Buffer.LineCount);
            var lines = new string[lineCount];
            for (int ln = 1; ln <= lineCount; ln++)
                lines[ln - 1] = session.Buffer.GetLineContent(ln);
            map[key] = lines;
        }

        return map;
    }

    private static ReferencesPanelResult BuildReferencesPanelResult(
        IReadOnlyList<LanguageClientLocation> locations,
        Dictionary<string, string[]> openDocLinesByKey,
        string workspaceRoot,
        Uri? originUri,
        int originLineNumber,
        int originColumn,
        string? symbolLabel,
        long workspaceEpoch,
        CancellationToken ct)
    {
        var diskLineCache = new Dictionary<string, string[]?>(StringComparer.Ordinal);
        var grouped = new Dictionary<string, (Uri CanonicalUri, string FilePath, List<ReferenceLocationItem> Items)>(StringComparer.Ordinal);

        for (int i = 0; i < locations.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var loc = locations[i];
            if (loc.TargetUri is null || !loc.TargetUri.IsFile)
                continue;

            var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(loc.TargetUri);
            var uriKey = WorkspaceLanguageServiceManager.NormalizeDocumentUriKey(canonicalUri);
            var filePath = canonicalUri.LocalPath;
            var fileName = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(fileName))
                fileName = filePath;

            var relativePath = FormatReferenceRelativePath(filePath, workspaceRoot);

            int startLine = Math.Max(1, loc.StartLineNumber);
            int startCol = Math.Max(1, loc.StartColumn);
            int endLine = Math.Max(startLine, loc.EndLineNumber);
            int endCol = endLine == startLine
                ? Math.Max(startCol, loc.EndColumn)
                : Math.Max(1, loc.EndColumn);

            var rawLine = ResolvePreviewLine(uriKey, filePath, startLine, openDocLinesByKey, diskLineCache);
            var (previewText, hlStart, hlLen) = BuildTrimmedLinePreview(rawLine, startCol, endLine == startLine ? endCol : startCol + 1);

            if (!grouped.TryGetValue(uriKey, out var bucket))
            {
                bucket = (canonicalUri, filePath, []);
                grouped[uriKey] = bucket;
            }

            bucket.Items.Add(new ReferenceLocationItem(
                DocumentUri: canonicalUri,
                CanonicalUriKey: uriKey,
                FilePath: filePath,
                FileName: fileName,
                RelativePath: relativePath,
                StartLineNumber: startLine,
                StartColumn: startCol,
                EndLineNumber: endLine,
                EndColumn: endCol,
                LinePreview: previewText,
                PreviewHighlightStart: hlStart,
                PreviewHighlightLength: hlLen));
        }

        var fileGroups = new List<ReferencesFileGroup>(grouped.Count);
        int totalCount = 0;

        foreach (var (uriKey, bucket) in grouped)
        {
            bucket.Items.Sort(static (a, b) =>
            {
                int lineCmp = a.StartLineNumber.CompareTo(b.StartLineNumber);
                if (lineCmp != 0) return lineCmp;
                int colCmp = a.StartColumn.CompareTo(b.StartColumn);
                if (colCmp != 0) return colCmp;
                int endLineCmp = a.EndLineNumber.CompareTo(b.EndLineNumber);
                if (endLineCmp != 0) return endLineCmp;
                return a.EndColumn.CompareTo(b.EndColumn);
            });

            var (fileName, secondaryPath) = SplitReferenceFileLabel(bucket.FilePath, workspaceRoot);
            fileGroups.Add(new ReferencesFileGroup(
                DocumentUri: bucket.CanonicalUri,
                CanonicalUriKey: uriKey,
                FilePath: bucket.FilePath,
                FileName: fileName,
                SecondaryPath: secondaryPath,
                Items: bucket.Items));
            totalCount += bucket.Items.Count;
        }

        fileGroups.Sort(static (a, b) =>
        {
            int nameCmp = StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName);
            if (nameCmp != 0) return nameCmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.SecondaryPath, b.SecondaryPath);
        });

        return new ReferencesPanelResult(
            SymbolLabel: symbolLabel,
            OriginUri: originUri,
            OriginLineNumber: originLineNumber,
            OriginColumn: originColumn,
            WorkspaceEpoch: workspaceEpoch,
            FileGroups: fileGroups,
            TotalCount: totalCount);
    }

    private static string ResolvePreviewLine(
        string uriKey,
        string filePath,
        int oneBasedLine,
        Dictionary<string, string[]> openDocLinesByKey,
        Dictionary<string, string[]?> diskLineCache)
    {
        if (openDocLinesByKey.TryGetValue(uriKey, out var openLines))
        {
            int idx = oneBasedLine - 1;
            return idx >= 0 && idx < openLines.Length ? openLines[idx] : string.Empty;
        }

        if (!diskLineCache.TryGetValue(uriKey, out var diskLines))
        {
            diskLines = TryReadLinesFromDisk(filePath);
            diskLineCache[uriKey] = diskLines;
        }

        if (diskLines is null)
            return string.Empty;

        int diskIdx = oneBasedLine - 1;
        return diskIdx >= 0 && diskIdx < diskLines.Length ? diskLines[diskIdx] : string.Empty;
    }

    private static string[]? TryReadLinesFromDisk(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;
            var info = new FileInfo(filePath);
            if (info.Length > 4 * 1024 * 1024)
                return null;
            return File.ReadAllLines(filePath, Encoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    private static (string Preview, int HighlightStart, int HighlightLength) BuildTrimmedLinePreview(
        string rawLine,
        int startCol,
        int endCol)
    {
        if (string.IsNullOrEmpty(rawLine))
            return (string.Empty, 0, 0);

        int leadingTrim = 0;
        while (leadingTrim < rawLine.Length && char.IsWhiteSpace(rawLine[leadingTrim]))
            leadingTrim++;

        var trimmed = rawLine[leadingTrim..];
        int rawStartIdx = Math.Clamp(startCol - 1, 0, rawLine.Length);
        int rawEndIdx = Math.Clamp(Math.Max(endCol - 1, rawStartIdx), rawStartIdx, rawLine.Length);

        int hlStart = Math.Clamp(rawStartIdx - leadingTrim, 0, trimmed.Length);
        int hlEnd = Math.Clamp(rawEndIdx - leadingTrim, hlStart, trimmed.Length);
        int hlLen = Math.Max(0, hlEnd - hlStart);

        if (trimmed.Length > 200)
        {
            int windowStart = Math.Max(0, hlStart - 40);
            int windowLen = Math.Min(200, trimmed.Length - windowStart);
            var slice = trimmed.Substring(windowStart, windowLen);
            int adjStart = Math.Clamp(hlStart - windowStart, 0, slice.Length);
            int adjLen = Math.Clamp(hlLen, 0, slice.Length - adjStart);
            return (slice, adjStart, adjLen);
        }

        return (trimmed, hlStart, hlLen);
    }

    private static string FormatReferenceRelativePath(string filePath, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return filePath;

        var rel = Path.GetRelativePath(workspaceRoot, filePath).Replace('\\', '/');
        if (!rel.StartsWith("../", StringComparison.Ordinal) && rel != "..")
            return rel;

        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
        var realFile = LanguageServerConfigParser.NormalizePathWithRealTarget(filePath);
        var realRel = Path.GetRelativePath(realRoot, realFile).Replace('\\', '/');
        return !realRel.StartsWith("../", StringComparison.Ordinal) && realRel != ".."
            ? realRel
            : filePath;
    }

    private static (string FileName, string SecondaryPath) SplitReferenceFileLabel(string filePath, string workspaceRoot)
    {
        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
            fileName = filePath;

        var directory = Path.GetDirectoryName(filePath) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(directory))
            return (fileName, directory);

        var relDir = Path.GetRelativePath(workspaceRoot, directory).Replace('\\', '/');
        if (relDir == ".")
            return (fileName, string.Empty);

        if (relDir.StartsWith("..", StringComparison.Ordinal))
        {
            var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
            var realDir = LanguageServerConfigParser.NormalizePathWithRealTarget(directory);
            var realRel = Path.GetRelativePath(realRoot, realDir).Replace('\\', '/');
            if (realRel == ".")
                return (fileName, string.Empty);
            if (!realRel.StartsWith("..", StringComparison.Ordinal))
                return (fileName, realRel);
            return (fileName, directory);
        }

        return (fileName, relDir);
    }

    private static string? TryExtractIdentifierAtPosition(EditorDocument buffer, int line, int column)
    {
        if (buffer.IsDisposed || buffer.LineCount <= 0)
            return null;

        int clampedLine = Math.Clamp(line, 1, buffer.LineCount);
        var content = buffer.GetLineContent(clampedLine);
        if (content.Length == 0)
            return null;

        int idx = Math.Clamp(column - 1, 0, content.Length - 1);
        if (!IsIdentifierChar(content[idx]) && idx > 0 && IsIdentifierChar(content[idx - 1]))
            idx--;
        if (!IsIdentifierChar(content[idx]))
            return null;

        int start = idx;
        while (start > 0 && IsIdentifierChar(content[start - 1]))
            start--;
        int end = idx + 1;
        while (end < content.Length && IsIdentifierChar(content[end]))
            end++;

        return content[start..end];

        static bool IsIdentifierChar(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '$';
    }

    // ---- Output Panel UI Components ----

    private sealed partial class OutputPanelHeaderActions(Workbench owner) : Component
    {
        private Workbench owner = owner;

        protected override bool CanAdoptProps(Component other) =>
            other is OutputPanelHeaderActions h && ReferenceEquals(owner, h.owner);

        protected override void AdoptProps(Component other) =>
            owner = ((OutputPanelHeaderActions)other).owner;

        protected override Node Build()
        {
            _ = owner.OutputRevisionState.Value;
            _ = owner.ExtensionOutputChannelsState.Value;
            var activeChannel = owner.ActiveOutputChannelState.Value;
            var channels = owner.OutputChannels;

            var channelButtons = new NodeList();
            for (int i = 0; i < channels.Count; i++)
            {
                var channel = channels[i];
                bool isActive = string.Equals(activeChannel, channel, StringComparison.Ordinal);
                var captured = channel;
                var channelLabel = owner.GetOutputChannelDisplayName(channel);
                var btn = Workbench.ActionButton(
                    owner.L("output.switchChannel", channelLabel),
                    isActive ? "wb-output-channel-btn wb-output-channel-btn-active" : "wb-output-channel-btn",
                    () => owner.SelectOutputChannel(captured),
                    new Text(channelLabel));
                btn.Key = "out-ch:" + channel;
                btn.Attributes["data-slot"] = "output-channel-btn";
                btn.Attributes["data-channel"] = channel;
                btn.Attributes["aria-pressed"] = isActive ? "true" : "false";
                channelButtons.Add(btn);
            }

            var selector = new Div
            {
                Class = "wb-output-channels",
                Children = channelButtons,
            };
            selector.Attributes["data-slot"] = "output-channel-selector";

            var clearBtn = Workbench.ActionButton(
                owner.L("output.clear"),
                "wb-tool",
                () => owner.ClearOutputChannel(),
                Workbench.Glyph(ArcIcons.Eraser, 14));
            clearBtn.Attributes["data-slot"] = "output-clear";

            return new Div
            {
                Class = "wb-output-toolbar",
                Children =
                [
                    selector,
                    new Tooltip { Key = "output-clear", Content = owner.L("output.clearChannel"), Side = Side.Top, Children = [clearBtn] },
                ],
            };
        }
    }

    internal const int OutputVirtualizationThreshold = 200;

    private sealed partial class OutputPanel(Workbench owner) : Component
    {
        private const double EstimatedLineHeightPx = 18.0;
        private const double DefaultViewportHeightPx = 360.0;
        private const int OverscanRows = 16;

        private Workbench owner = owner;
        private readonly ScrollController scrollController = new();
        private readonly State<double> scrollTopPx = new(0.0);
        private string? lastTrackedChannel;

        protected override bool CanAdoptProps(Component other) =>
            other is OutputPanel p && ReferenceEquals(owner, p.owner);

        protected override void AdoptProps(Component other) =>
            owner = ((OutputPanel)other).owner;

        private void HandleScroll(ScrollEvent e)
        {
            double nextY = Math.Max(0.0, e.Offset.Y);
            double currentY = scrollTopPx.Peek();
            if (Math.Abs(nextY - currentY) >= EstimatedLineHeightPx * 2.0 ||
                (nextY <= 1.0 && currentY > 1.0))
            {
                scrollTopPx.Value = nextY;
            }
        }

        protected override Node Build()
        {
            var rev = owner.OutputRevisionState.Value;
            var extChannels = owner.ExtensionOutputChannelsState.Value;
            var activeChannel = owner.ActiveOutputChannelState.Value;
            var lines = owner.GetOutputLines(activeChannel);
            long extVersion = 0;
            foreach (var snap in extChannels.Values)
            {
                if (string.Equals(snap.Label?.Trim(), activeChannel, StringComparison.Ordinal) ||
                    string.Equals(snap.ChannelId, activeChannel, StringComparison.Ordinal))
                {
                    extVersion = snap.Version;
                    break;
                }
            }

            if (!string.Equals(lastTrackedChannel, activeChannel, StringComparison.Ordinal))
            {
                lastTrackedChannel = activeChannel;
                if (scrollTopPx.Peek() != 0.0)
                    scrollTopPx.Value = 0.0;
            }

            bool virtualize = lines.Count > OutputVirtualizationThreshold;
            double currentScrollTop = virtualize ? scrollTopPx.Value : 0.0;

            UseEffect(() =>
            {
                if (lines.Count > 0)
                {
                    double maxY = scrollController.MaxOffset.Y;
                    scrollController.JumpTo(0, maxY);
                    if (lines.Count > OutputVirtualizationThreshold && maxY > 0 && Math.Abs(scrollTopPx.Peek() - maxY) >= EstimatedLineHeightPx)
                        scrollTopPx.Value = maxY;
                }
                return null;
            }, activeChannel, rev, extVersion);

            if (lines.Count == 0)
            {
                var empty = new Div
                {
                    Class = "wb-output-empty wb-problems-empty",
                    Children = [new Text(owner.L("output.emptyChannel", owner.GetOutputChannelDisplayName(activeChannel)))],
                };
                empty.Attributes["data-slot"] = "output-empty";
                empty.Attributes["data-channel"] = activeChannel;
                return empty;
            }

            int firstLine = 0;
            int lastLine = lines.Count;
            if (virtualize)
            {
                double viewportH = scrollController.ViewportSize.Height > 1.0
                    ? scrollController.ViewportSize.Height
                    : DefaultViewportHeightPx;
                int visibleCount = Math.Max(1, (int)Math.Ceiling(viewportH / EstimatedLineHeightPx));
                int maxFirst = Math.Max(0, lines.Count - 1);
                firstLine = Math.Clamp((int)Math.Floor(currentScrollTop / EstimatedLineHeightPx) - OverscanRows, 0, maxFirst);
                lastLine = Math.Min(lines.Count, firstLine + visibleCount + OverscanRows * 2);
            }

            int capacity = (lastLine - firstLine) + (virtualize ? 2 : 0);
            NodeList rows = [with(capacity: Math.Max(1, capacity))];

            if (virtualize && firstLine > 0)
            {
                double topHeight = firstLine * EstimatedLineHeightPx;
                var topSpacer = new Div
                {
                    Key = "out-spacer-top",
                    Style = string.Create(CultureInfo.InvariantCulture, $"height:{topHeight:0}px;flex-shrink:0;"),
                };
                topSpacer.Attributes["data-slot"] = "output-spacer-top";
                rows.Add(topSpacer);
            }

            for (int i = firstLine; i < lastLine; i++)
            {
                var lineNode = new Div
                {
                    Key = i,
                    Class = "wb-output-line",
                    Children =
                    [
                        with(capacity: 1),
                        new Text(lines[i])
                        {
                            Style = "white-space:pre-wrap;overflow-wrap:anywhere;word-break:break-word;line-height:18px;",
                        },
                    ],
                };
                lineNode.Attributes["data-slot"] = "output-line";
                rows.Add(lineNode);
            }

            if (virtualize && lastLine < lines.Count)
            {
                double bottomHeight = (lines.Count - lastLine) * EstimatedLineHeightPx;
                var bottomSpacer = new Div
                {
                    Key = "out-spacer-bottom",
                    Style = string.Create(CultureInfo.InvariantCulture, $"height:{bottomHeight:0}px;flex-shrink:0;"),
                };
                bottomSpacer.Attributes["data-slot"] = "output-spacer-bottom";
                rows.Add(bottomSpacer);
            }

            var scroll = new Div
            {
                Class = "wb-output-scroll",
                ScrollController = scrollController,
                OnScroll = virtualize ? HandleScroll : null,
                Children = rows,
            };
            scroll.Attributes["data-slot"] = "output-panel";
            scroll.Attributes["data-channel"] = activeChannel;
            scroll.Attributes["data-line-count"] = lines.Count.ToString(CultureInfo.InvariantCulture);
            if (virtualize)
                scroll.Attributes["data-virtualized"] = "true";
            return scroll;
        }
    }

    // ---- References Panel UI Components ----

    private sealed partial class ReferencesPanelHeaderActions(Workbench owner) : Component
    {
        private Workbench owner = owner;

        protected override bool CanAdoptProps(Component other) =>
            other is ReferencesPanelHeaderActions h && ReferenceEquals(owner, h.owner);

        protected override void AdoptProps(Component other) =>
            owner = ((ReferencesPanelHeaderActions)other).owner;

        protected override Node Build()
        {
            var result = owner.ActiveReferencesResultState.Value;
            if (result is not null && result.WorkspaceEpoch != owner.WorkspaceEpoch)
                result = null;

            var children = new NodeList();
            if (result is not null)
            {
                var summaryText = string.IsNullOrWhiteSpace(result.SymbolLabel)
                    ? owner.L("refs.count", result.TotalCount, result.FileGroups.Count)
                    : owner.L("refs.symbolCount", result.SymbolLabel, result.TotalCount, result.FileGroups.Count);
                var summary = new Text(summaryText) { Class = "wb-refs-summary wb-truncate" };
                summary.Attributes["data-slot"] = "references-summary";
                children.Add(summary);

                var collapseBtn = Workbench.ActionButton(
                    owner.L("refs.collapseAll"),
                    "wb-tool",
                    owner.CollapseAllReferenceFileGroups,
                    Workbench.Glyph(ArcIcons.ChevronsDownUp, 14));
                collapseBtn.Attributes["data-slot"] = "references-collapse-all";
                children.Add(new Tooltip { Key = "refs-collapse", Content = owner.L("refs.collapseAll"), Side = Side.Top, Children = [collapseBtn] });

                var clearBtn = Workbench.ActionButton(
                    owner.L("refs.clear"),
                    "wb-tool",
                    owner.ClearReferencesPanel,
                    Workbench.Glyph(ArcIcons.Eraser, 14));
                clearBtn.Attributes["data-slot"] = "references-clear";
                children.Add(new Tooltip { Key = "refs-clear", Content = owner.L("refs.clear"), Side = Side.Top, Children = [clearBtn] });
            }

            return new Div
            {
                Class = "wb-refs-toolbar",
                Children = children,
            };
        }
    }

    private sealed partial class ReferencesPanel(Workbench owner) : Component
    {
        private Workbench owner = owner;

        protected override bool CanAdoptProps(Component other) =>
            other is ReferencesPanel p && ReferenceEquals(owner, p.owner);

        protected override void AdoptProps(Component other) =>
            owner = ((ReferencesPanel)other).owner;

        protected override Node Build()
        {
            var result = owner.ActiveReferencesResultState.Value;
            if (result is not null && result.WorkspaceEpoch != owner.WorkspaceEpoch)
                result = null;

            var collapsed = owner.CollapsedReferenceFileGroupsState.Value;
            var selectedKey = owner.SelectedReferenceItemKeyState.Value;

            if (result is null)
            {
                var empty = new Div
                {
                    Class = "wb-refs-empty wb-problems-empty",
                    Children = [new Text(owner.L("refs.empty"))],
                };
                empty.Attributes["data-slot"] = "references-empty";
                return empty;
            }

            if (result.TotalCount == 0 || result.FileGroups.Count == 0)
            {
                var emptyText = string.IsNullOrWhiteSpace(result.SymbolLabel)
                    ? owner.L("refs.none")
                    : owner.L("refs.noneForSymbol", result.SymbolLabel);
                var empty = new Div
                {
                    Class = "wb-refs-empty wb-problems-empty",
                    Children = [new Text(emptyText)],
                };
                empty.Attributes["data-slot"] = "references-empty";
                return empty;
            }

            var rows = new NodeList();
            for (int g = 0; g < result.FileGroups.Count; g++)
            {
                var group = result.FileGroups[g];
                bool isCollapsed = collapsed.Contains(group.CanonicalUriKey);

                var groupChildren = new NodeList
                {
                    Workbench.Glyph(isCollapsed ? ArcIcons.ChevronRight : ArcIcons.ChevronDown, 14),
                    Workbench.FileIcon(group.FileName),
                    new Text(group.FileName) { Class = "wb-problem-file-name" },
                };
                if (!string.IsNullOrEmpty(group.SecondaryPath))
                    groupChildren.Add(new Text(group.SecondaryPath) { Class = "wb-problem-file-path wb-truncate" });

                var countBadge = new Div
                {
                    Class = "wb-problem-count-badge",
                    Children = [new Text(group.Items.Count.ToString(CultureInfo.InvariantCulture))],
                };
                countBadge.Attributes["data-slot"] = "reference-group-count";
                groupChildren.Add(countBadge);

                var uriKey = group.CanonicalUriKey;
                var groupRow = new Button
                {
                    Key = "refgrp:" + uriKey,
                    Class = "wb-button wb-problem-group wb-refs-group",
                    OnClick = _ => owner.ToggleReferenceFileGroupCollapsed(uriKey),
                    Children = groupChildren,
                };
                groupRow.Attributes["type"] = "button";
                groupRow.Attributes["title"] = string.IsNullOrEmpty(group.SecondaryPath)
                    ? group.FileName
                    : $"{group.FileName} ({group.SecondaryPath})";
                groupRow.Attributes["aria-label"] = owner.L("refs.fileGroupAria", group.FileName, group.Items.Count);
                groupRow.Attributes["aria-expanded"] = isCollapsed ? "false" : "true";
                groupRow.Attributes["data-slot"] = "reference-file-group";
                groupRow.Attributes["data-uri-key"] = uriKey;
                rows.Add(groupRow);

                if (isCollapsed)
                    continue;

                for (int i = 0; i < group.Items.Count; i++)
                {
                    var item = group.Items[i];
                    var baseKey = Workbench.BuildReferenceItemKey(item);
                    bool isSelected = string.Equals(selectedKey, baseKey, StringComparison.Ordinal);

                    var previewNodes = BuildPreviewNodes(item);
                    var locationText = $"[Ln {item.StartLineNumber}, Col {item.StartColumn}]";

                    var itemChildren = new NodeList
                    {
                        new Div { Class = "wb-refs-preview wb-truncate", Children = previewNodes },
                        new Text(locationText) { Class = "wb-refs-location wb-problem-location" },
                    };

                    var capturedItem = item;
                    var itemRow = new Button
                    {
                        Key = Workbench.BuildReferenceItemKey(item, i),
                        Class = isSelected
                            ? "wb-button wb-problem-item wb-problem-item-selected wb-refs-item wb-refs-item-selected"
                            : "wb-button wb-problem-item wb-refs-item",
                        OnClick = _ => owner.TriggerNavigateToReferenceFromUi(capturedItem),
                        Children = itemChildren,
                    };
                    itemRow.Attributes["type"] = "button";
                    itemRow.Attributes["title"] = $"{item.RelativePath}:{item.StartLineNumber}:{item.StartColumn} — {item.LinePreview}";
                    itemRow.Attributes["aria-label"] = owner.L("refs.itemAria", item.FileName, item.StartLineNumber, item.StartColumn, item.LinePreview);
                    itemRow.Attributes["data-slot"] = "reference-item";
                    itemRow.Attributes["data-uri-key"] = item.CanonicalUriKey;
                    itemRow.Attributes["data-line"] = item.StartLineNumber.ToString(CultureInfo.InvariantCulture);
                    itemRow.Attributes["data-column"] = item.StartColumn.ToString(CultureInfo.InvariantCulture);
                    rows.Add(itemRow);
                }
            }

            var list = new Div
            {
                Class = "wb-problems-list wb-refs-list",
                Children = rows,
            };
            list.Attributes["data-slot"] = "references-list";
            return list;
        }

        private NodeList BuildPreviewNodes(ReferenceLocationItem item)
        {
            var nodes = new NodeList();
            var line = item.LinePreview;
            if (string.IsNullOrEmpty(line))
            {
                nodes.Add(new Text(owner.L("refs.line", item.StartLineNumber)) { Class = "wb-problem-source" });
                return nodes;
            }

            int hlStart = Math.Clamp(item.PreviewHighlightStart, 0, line.Length);
            int hlLen = Math.Clamp(item.PreviewHighlightLength, 0, line.Length - hlStart);

            if (hlLen == 0)
            {
                nodes.Add(new Text(line));
                return nodes;
            }

            if (hlStart > 0)
                nodes.Add(new Text(line[..hlStart]));
            nodes.Add(new Text(line.Substring(hlStart, hlLen)) { Class = "wb-refs-highlight" });
            if (hlStart + hlLen < line.Length)
                nodes.Add(new Text(line[(hlStart + hlLen)..]));
            return nodes;
        }
    }
}
