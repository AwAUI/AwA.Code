using System.Text.Json;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core;

public static class ExtensionHostConstants
{
    public const string LockedVersion = "1.150.0";
    public const string LockedCommit = "c1c08d4bc39acf595a956a93846b9cd257d466af";
    public const int ProtocolVersion = 2;
}

public static class ExtensionHostCapabilities
{
    public const string BidirectionalCallbacks = "bidirectionalCallbacks";
    public const string CommandLifecycleEvents = "commandLifecycleEvents";
    public const string DocumentsAndEditorsDelta = "documentsAndEditorsDelta";
    public const string ReverseWorkspaceEdit = "reverseWorkspaceEdit";
    public const string ReverseTextEditorEdit = "reverseTextEditorEdit";
    public const string ShowTextDocument = "showTextDocument";
    public const string RequestCancellation = "requestCancellation";
    public const string WorkbenchCommandCallback = "workbenchCommandCallback";
    public const string DocumentOpenCallback = "documentOpenCallback";
    public const string QuickPick = "quickPick";
    public const string WorkspaceTrust = "workspaceTrust";
    public const string LayeredConfiguration = "layeredConfiguration";
    public const string InputBox = "inputBox";
    public const string QuickInputSessions = "quickInputSessions";
    public const string StatusBar = "statusBar";
    public const string TreeViews = "treeViews";
    public const string Webviews = "webviews";
    public const string ExtensionLocalization = "extensionLocalization";
    public const string EditorTabs = "editorTabs";
    public const string Messages = "messages";
    public const string Progress = "progress";
    public const string OutputChannels = "outputChannels";
    public const string Diagnostics = "diagnostics";
    public const string LanguageFeatures = "languageFeatures";
    public const string Decorations = "decorations";
    public const string TerminalService = "terminalService";
    public const string Testing = "testing";
    public const string DebugService = "debugService";
    public const string SecretState = "secretState";
    public const string ActivateByEvent = "activateByEvent";
    /// <summary>Native hosts: AwA.Code evaluates activation events and sends <c>activate</c>.</summary>
    public const string ExplicitActivation = "explicitActivation";

    /// <summary>Capabilities a native extension host must support to be started (P1 minimum).</summary>
    public static readonly IReadOnlyList<string> NativeRequired =
    [
        BidirectionalCallbacks,
        CommandLifecycleEvents,
        RequestCancellation,
        ExplicitActivation,
    ];

    public static readonly IReadOnlyList<string> CoreV2 =
    [
        BidirectionalCallbacks,
        CommandLifecycleEvents,
        DocumentsAndEditorsDelta,
        ReverseWorkspaceEdit,
        ReverseTextEditorEdit,
        ShowTextDocument,
        RequestCancellation,
    ];
}

/// <summary>
/// 1-based editor column constants matching vscode.ViewColumn.
/// The TypeScript bridge converts once at the Code OSS RPC boundary to/from 0-based EditorGroupColumn.
/// </summary>
public static class ExtensionViewColumn
{
    public const int Active = -1;
    public const int Beside = -2;
    public const int One = 1;
    public const int Two = 2;
    public const int Three = 3;
}

public enum ExtensionEndOfLine
{
    LF = 1,
    CRLF = 2,
}

public enum ExtensionTextDocumentChangeReason
{
    None = 0,
    Undo = 1,
    Redo = 2,
}

public enum ExtensionTextEditorCursorStyle
{
    Line = 1,
    Block = 2,
    Underline = 3,
    LineThin = 4,
    BlockOutline = 5,
    UnderlineThin = 6,
}

public enum ExtensionTextEditorLineNumbersStyle
{
    Off = 0,
    On = 1,
    Relative = 2,
    Interval = 3,
}

/// <summary>
/// 1-based UTF-16 line and column range matching upstream IRange and Arc EditorDocument.
/// </summary>
public sealed record TextRange(int StartLineNumber, int StartColumn, int EndLineNumber, int EndColumn);

/// <summary>
/// 1-based UTF-16 selection anchor and active position matching upstream ISelection.
/// </summary>
public sealed record ExtensionSelection(
    int SelectionStartLineNumber,
    int SelectionStartColumn,
    int PositionLineNumber,
    int PositionColumn)
{
    public static ExtensionSelection Collapsed(int lineNumber, int column) =>
        new(lineNumber, column, lineNumber, column);
}

/// <summary>
/// Range is 1-based UTF-16; RangeOffset and RangeLength are 0-based UTF-16 code units.
/// </summary>
public sealed record TextDocumentContentChange(TextRange Range, int RangeOffset, int RangeLength, string Text);

public sealed record ExtensionTextEditorOptions(
    int TabSize = 4,
    int IndentSize = 4,
    bool InsertSpaces = true,
    ExtensionTextEditorCursorStyle CursorStyle = ExtensionTextEditorCursorStyle.Line,
    ExtensionTextEditorLineNumbersStyle LineNumbers = ExtensionTextEditorLineNumbersStyle.On);

public sealed record ExtensionDocumentOpenData(
    Uri Uri,
    string LanguageId,
    int VersionId,
    string Text,
    string Eol,
    bool IsDirty,
    string Encoding = "utf8",
    bool IsReadonly = false);

public sealed record ExtensionTextEditorAddData(
    string Id,
    Uri DocumentUri,
    IReadOnlyList<ExtensionSelection> Selections,
    IReadOnlyList<TextRange> VisibleRanges,
    int? ViewColumn = null,
    ExtensionTextEditorOptions? Options = null);

/// <summary>
/// Tri-state active editor update for IDocumentsAndEditorsDelta:
/// Unchanged omits newActiveEditor; Clear explicitly sends null; Set sends an existing published editor ID.
/// </summary>
public readonly record struct ExtensionActiveEditorChange
{
    public bool IsSpecified { get; }
    public string? EditorId { get; }

    private ExtensionActiveEditorChange(bool isSpecified, string? editorId)
    {
        IsSpecified = isSpecified;
        EditorId = editorId;
    }

    public static ExtensionActiveEditorChange Unchanged => default;
    public static ExtensionActiveEditorChange Clear => new(true, null);

    public static ExtensionActiveEditorChange Set(string editorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        return new(true, editorId);
    }
}

public sealed record ExtensionDocumentsAndEditorsDelta
{
    public IReadOnlyList<Uri>? RemovedDocuments { get; init; }
    public IReadOnlyList<ExtensionDocumentOpenData>? AddedDocuments { get; init; }
    public IReadOnlyList<string>? RemovedEditors { get; init; }
    public IReadOnlyList<ExtensionTextEditorAddData>? AddedEditors { get; init; }
    public ExtensionActiveEditorChange ActiveEditor { get; init; } = ExtensionActiveEditorChange.Unchanged;
}

public sealed record ExtensionEditorPropertiesChange
{
    public IReadOnlyList<ExtensionSelection>? Selections { get; init; }
    public string? SelectionSource { get; init; }
    public IReadOnlyList<TextRange>? VisibleRanges { get; init; }
    public ExtensionTextEditorOptions? Options { get; init; }
}

public sealed record ExtensionTextEditorState(
    string Id,
    Uri DocumentUri,
    int? ViewColumn,
    IReadOnlyList<ExtensionSelection> Selections,
    IReadOnlyList<TextRange> VisibleRanges,
    ExtensionTextEditorOptions Options);

public sealed record ExtensionWorkspaceTextEdit(
    Uri Uri,
    TextRange Range,
    string Text,
    int? VersionId,
    ExtensionEndOfLine? NewEol = null,
    bool ForceMoveMarkers = false,
    string? MetadataLabel = null,
    bool MetadataNeedsConfirmation = false);

public sealed record ExtensionUnsupportedEditOperation(string Kind, string Detail);

public sealed record ExtensionWorkspaceEditRequest(
    long Generation,
    IReadOnlyList<ExtensionWorkspaceTextEdit> TextEdits,
    IReadOnlyList<ExtensionUnsupportedEditOperation> UnsupportedOperations,
    int? UndoRedoGroupId = null,
    bool IsRefactoring = false,
    bool? UndoStopBefore = null,
    bool? UndoStopAfter = null,
    string? SourceEditorId = null,
    ExtensionEndOfLine? SetEndOfLine = null)
{
    public bool HasUnsupportedOperations => UnsupportedOperations.Count > 0;
}

public sealed record ExtensionSingleTextEdit(
    TextRange Range,
    string Text,
    bool ForceMoveMarkers = false);

public sealed record ExtensionTextEditorEditRequest(
    long Generation,
    string EditorId,
    Uri DocumentUri,
    int DocumentVersionId,
    IReadOnlyList<ExtensionSingleTextEdit> Edits,
    bool UndoStopBefore,
    bool UndoStopAfter,
    ExtensionEndOfLine? SetEndOfLine = null)
{
    public ExtensionWorkspaceEditRequest ToWorkspaceEditRequest() => new(
        Generation: Generation,
        TextEdits: Edits.Select(e => new ExtensionWorkspaceTextEdit(
            DocumentUri,
            e.Range,
            e.Text,
            DocumentVersionId,
            ForceMoveMarkers: e.ForceMoveMarkers)).ToArray(),
        UnsupportedOperations: [],
        UndoStopBefore: UndoStopBefore,
        UndoStopAfter: UndoStopAfter,
        SourceEditorId: EditorId,
        SetEndOfLine: SetEndOfLine);
}

public sealed record ExtensionEditApplyResult(bool Applied, string? RejectionReason = null)
{
    public static ExtensionEditApplyResult Succeeded { get; } = new(true);
    public static ExtensionEditApplyResult Rejected(string reason) => new(false, reason);
}

public sealed record ExtensionShowTextDocumentRequest(
    long Generation,
    Uri Uri,
    int? ViewColumn,
    bool PreserveFocus,
    bool? Pinned,
    TextRange? Selection);

public sealed record ExtensionShowTextDocumentResult(string? EditorId, string? RejectionReason = null)
{
    public static ExtensionShowTextDocumentResult Shown(string editorId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        return new(editorId);
    }

    public static ExtensionShowTextDocumentResult Rejected(string reason) => new(null, reason);
}

public sealed record ExtensionOpenDocumentRequest(long Generation, Uri Uri, string? Encoding = null);

public sealed record ExtensionOpenDocumentResult(Uri? Uri, string? RejectionReason = null)
{
    public static ExtensionOpenDocumentResult Opened(Uri uri) => new(uri);
    public static ExtensionOpenDocumentResult Rejected(string reason) => new(null, reason);
}

public sealed record ExtensionSetSelectionsRequest(
    long Generation,
    string EditorId,
    Uri DocumentUri,
    IReadOnlyList<ExtensionSelection> Selections);

public sealed record ExtensionWorkbenchCommandRequest(
    long Generation,
    string Command,
    IReadOnlyList<JsonElement> Arguments);

public sealed record ExtensionWorkbenchCommandResult(
    bool Handled,
    object? Result = null,
    string? RejectionReason = null)
{
    public static ExtensionWorkbenchCommandResult Ok(object? result = null) => new(true, result);
    public static ExtensionWorkbenchCommandResult Unhandled(string? reason = null) => new(false, null, reason);
}

public sealed record ExtensionQuickPickOptions(
    string? Title = null,
    string? PlaceHolder = null,
    string? Prompt = null,
    bool MatchOnDescription = false,
    bool MatchOnDetail = false,
    bool IgnoreFocusLost = false,
    bool CanPickMany = false);

public sealed record ExtensionQuickPickItem(
    int? Handle,
    string Label,
    bool IsSeparator = false,
    string? Description = null,
    string? Detail = null,
    bool Picked = false,
    bool AlwaysShow = false,
    Uri? ResourceUri = null,
    IReadOnlyList<ExtensionQuickInputButton>? Buttons = null);

public enum ExtensionConfigurationScope
{
    Application = 1,
    Machine = 2,
    ApplicationMachine = 3,
    Window = 4,
    Resource = 5,
    LanguageOverridable = 6,
    MachineOverridable = 7,
}

public sealed record ExtensionWorkspaceFolderData(
    Uri Uri,
    string Name,
    int Index);

public sealed record ExtensionConfigurationOverride(
    IReadOnlyList<string> Identifiers,
    IReadOnlyDictionary<string, JsonElement> Values);

public sealed record ExtensionConfigurationModelData(
    IReadOnlyDictionary<string, JsonElement> Values,
    IReadOnlyList<ExtensionConfigurationOverride>? Overrides = null)
{
    public static ExtensionConfigurationModelData Empty { get; } =
        new(new Dictionary<string, JsonElement>(StringComparer.Ordinal), []);

    public IReadOnlyList<ExtensionConfigurationOverride> EffectiveOverrides => Overrides ?? [];
}

public sealed record ExtensionFolderConfigurationData(
    Uri FolderUri,
    ExtensionConfigurationModelData Model,
    string? FolderName = null);

public sealed record ExtensionConfigurationSnapshot(
    ExtensionConfigurationModelData? UserLocal = null,
    ExtensionConfigurationModelData? Workspace = null,
    IReadOnlyList<ExtensionFolderConfigurationData>? Folders = null,
    ExtensionConfigurationModelData? Application = null,
    ExtensionConfigurationModelData? Policy = null,
    IReadOnlyDictionary<string, ExtensionConfigurationScope>? Scopes = null,
    ExtensionConfigurationModelData? Defaults = null)
{
    public static ExtensionConfigurationSnapshot Empty { get; } = new();
}

public sealed record ExtensionConfigurationLanguageChange(
    string LanguageId,
    IReadOnlyList<string> Keys);

public sealed record ExtensionConfigurationChange(
    IReadOnlyList<string> Keys,
    IReadOnlyList<ExtensionConfigurationLanguageChange>? Overrides = null)
{
    public static ExtensionConfigurationChange Empty { get; } = new([], []);
    public IReadOnlyList<ExtensionConfigurationLanguageChange> EffectiveOverrides => Overrides ?? [];
}

/// <summary>
/// Matches upstream Code OSS Severity numeric enum (0=Ignore, 1=Info, 2=Warning, 3=Error).
/// </summary>
public enum ExtensionInputBoxValidationSeverity
{
    Ignore = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
}

public sealed record ExtensionInputBoxValidationMessage(
    string Message,
    ExtensionInputBoxValidationSeverity Severity = ExtensionInputBoxValidationSeverity.Error);

public sealed record ExtensionInputBoxOptions(
    string? Title = null,
    string? Value = null,
    int? ValueSelectionStart = null,
    int? ValueSelectionEnd = null,
    string? Prompt = null,
    string? PlaceHolder = null,
    bool Password = false,
    bool IgnoreFocusOut = false,
    bool HasValidator = false)
{
    public override string ToString() =>
        $"ExtensionInputBoxOptions {{ Title = {Title}, Prompt = {Prompt}, PlaceHolder = {PlaceHolder}, Password = {Password}, IgnoreFocusOut = {IgnoreFocusOut}, HasValidator = {HasValidator}, Value = {(Password ? "<redacted>" : Value)} }}";
}

public sealed record ExtensionInputBoxResult(
    bool Accepted,
    string? Value = null,
    bool IsPassword = false)
{
    public static ExtensionInputBoxResult Cancelled { get; } = new(false);

    public static ExtensionInputBoxResult AcceptedValue(string value, bool isPassword = false) =>
        new(true, value ?? string.Empty, isPassword);

    public override string ToString() =>
        $"ExtensionInputBoxResult {{ Accepted = {Accepted}, Value = {(IsPassword ? "<redacted>" : Value)} }}";
}

/// <summary>
/// Active InputBox session created on MainThreadQuickOpen.$input.
/// Supports race-safe async validation via ExtHostQuickOpen.$validateInput without leaking password values.
/// </summary>
public sealed class ExtensionInputBoxSession
{
    private readonly Func<string, CancellationToken, Task<ExtensionInputBoxValidationMessage?>> validateInput;
    private long latestValidationSequence;

    internal ExtensionInputBoxSession(
        long generation,
        int instance,
        ExtensionInputBoxOptions options,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<ExtensionInputBoxValidationMessage?>> validateInput)
    {
        Generation = generation;
        Instance = instance;
        Options = options;
        CancellationToken = cancellationToken;
        this.validateInput = validateInput;
    }

    public long Generation { get; }
    public int Instance { get; }
    public ExtensionInputBoxOptions Options { get; }
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Validates candidate input asynchronously against ExtHostQuickOpen.$validateInput.
    /// Returns (IsLatest, ValidationMessage) so callers can ignore stale responses from superseded concurrent calls.
    /// </summary>
    public async Task<(bool IsLatest, ExtensionInputBoxValidationMessage? Message)> ValidateInputLatestAsync(
        string value,
        CancellationToken cancellation = default)
    {
        var seq = Interlocked.Increment(ref latestValidationSequence);
        if (!Options.HasValidator)
            return (Volatile.Read(ref latestValidationSequence) == seq, null);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, cancellation);
        var message = await validateInput(value ?? string.Empty, linked.Token).ConfigureAwait(false);
        return (Volatile.Read(ref latestValidationSequence) == seq, message);
    }

    public Task<ExtensionInputBoxValidationMessage?> ValidateInputAsync(
        string value,
        CancellationToken cancellation = default)
    {
        if (!Options.HasValidator)
            return Task.FromResult<ExtensionInputBoxValidationMessage?>(null);

        Interlocked.Increment(ref latestValidationSequence);
        return validateInput(value ?? string.Empty, cancellation);
    }
}

public enum ExtensionQuickInputKind
{
    QuickPick = 0,
    InputBox = 1,
}

public sealed record ExtensionQuickInputButton(
    int Handle,
    string? Tooltip = null,
    string? IconId = null,
    string? IconLightPath = null,
    string? IconDarkPath = null,
    int? Location = null,
    bool? ToggleChecked = null);

public sealed record ExtensionQuickInputSessionState(
    long Generation,
    int SessionId,
    ExtensionQuickInputKind Kind,
    long UpdateSequence,
    bool Visible,
    bool Enabled,
    bool Busy,
    bool IgnoreFocusOut,
    string? Title,
    int? Step,
    int? TotalSteps,
    string? Value,
    int? ValueSelectionStart,
    int? ValueSelectionEnd,
    string? Placeholder,
    string? Prompt,
    bool Password,
    string? ValidationMessage,
    ExtensionInputBoxValidationSeverity ValidationSeverity,
    bool CanSelectMany,
    bool MatchOnDescription,
    bool MatchOnDetail,
    bool SortByLabel,
    bool KeepScrollPosition,
    IReadOnlyList<ExtensionQuickInputButton> Buttons,
    IReadOnlyList<ExtensionQuickPickItem> Items,
    IReadOnlyList<int> ActiveItemHandles,
    IReadOnlyList<int> SelectedItemHandles,
    IReadOnlySet<string> ChangedProperties)
{
    public override string ToString() =>
        $"ExtensionQuickInputSessionState {{ Generation = {Generation}, SessionId = {SessionId}, Kind = {Kind}, Seq = {UpdateSequence}, Visible = {Visible}, Busy = {Busy}, Password = {Password}, Value = {(Password ? "<redacted>" : Value)}, Items = {Items.Count} }}";
}

/// <summary>
/// Live bidirectional handle for a createQuickPick / createInputBox session ($createOrUpdate / $dispose).
/// Safe for concurrent / re-entrant UI notifications and host disconnects.
/// </summary>
public sealed class ExtensionQuickInputSessionHandle
{
    private readonly Func<string, CancellationToken, Task> notifyDidChangeValue;
    private readonly Func<CancellationToken, Task> notifyDidAccept;
    private readonly Func<IReadOnlyList<int>, CancellationToken, Task> notifyDidChangeActive;
    private readonly Func<IReadOnlyList<int>, CancellationToken, Task> notifyDidChangeSelection;
    private readonly Func<int, bool?, CancellationToken, Task> notifyDidTriggerButton;
    private readonly Func<int, int, bool?, CancellationToken, Task> notifyDidTriggerItemButton;
    private readonly Func<CancellationToken, Task> notifyDidHide;
    private readonly Lock stateLock = new();
    private ExtensionQuickInputSessionState currentState;
    private volatile bool disposed;

    internal ExtensionQuickInputSessionHandle(
        ExtensionQuickInputSessionState initialState,
        Func<string, CancellationToken, Task> notifyDidChangeValue,
        Func<CancellationToken, Task> notifyDidAccept,
        Func<IReadOnlyList<int>, CancellationToken, Task> notifyDidChangeActive,
        Func<IReadOnlyList<int>, CancellationToken, Task> notifyDidChangeSelection,
        Func<int, bool?, CancellationToken, Task> notifyDidTriggerButton,
        Func<int, int, bool?, CancellationToken, Task> notifyDidTriggerItemButton,
        Func<CancellationToken, Task> notifyDidHide)
    {
        currentState = initialState;
        this.notifyDidChangeValue = notifyDidChangeValue;
        this.notifyDidAccept = notifyDidAccept;
        this.notifyDidChangeActive = notifyDidChangeActive;
        this.notifyDidChangeSelection = notifyDidChangeSelection;
        this.notifyDidTriggerButton = notifyDidTriggerButton;
        this.notifyDidTriggerItemButton = notifyDidTriggerItemButton;
        this.notifyDidHide = notifyDidHide;
    }

    public long Generation => currentState.Generation;
    public int SessionId => currentState.SessionId;
    public ExtensionQuickInputKind Kind => currentState.Kind;
    public bool IsDisposed => disposed;

    public ExtensionQuickInputSessionState CurrentState
    {
        get
        {
            lock (stateLock)
                return currentState;
        }
    }

    internal void UpdateState(ExtensionQuickInputSessionState nextState)
    {
        lock (stateLock)
            currentState = nextState;
    }

    internal void MarkDisposed() => disposed = true;

    public Task NotifyDidChangeValueAsync(string value, CancellationToken cancellation = default) =>
        disposed ? Task.CompletedTask : notifyDidChangeValue(value ?? string.Empty, cancellation);

    public Task NotifyDidAcceptAsync(CancellationToken cancellation = default) =>
        disposed ? Task.CompletedTask : notifyDidAccept(cancellation);

    public Task NotifyDidChangeActiveAsync(IReadOnlyList<int> handles, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(handles);
        return disposed ? Task.CompletedTask : notifyDidChangeActive(handles, cancellation);
    }

    public Task NotifyDidChangeSelectionAsync(IReadOnlyList<int> handles, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(handles);
        return disposed ? Task.CompletedTask : notifyDidChangeSelection(handles, cancellation);
    }

    public Task NotifyDidTriggerButtonAsync(int buttonHandle, bool? checkedState = null, CancellationToken cancellation = default) =>
        disposed ? Task.CompletedTask : notifyDidTriggerButton(buttonHandle, checkedState, cancellation);

    public Task NotifyDidTriggerItemButtonAsync(int itemHandle, int buttonHandle, bool? checkedState = null, CancellationToken cancellation = default) =>
        disposed ? Task.CompletedTask : notifyDidTriggerItemButton(itemHandle, buttonHandle, checkedState, cancellation);

    public Task NotifyDidHideAsync(CancellationToken cancellation = default) =>
        disposed ? Task.CompletedTask : notifyDidHide(cancellation);
}

public sealed record ExtensionQuickPickResult(
    bool Accepted,
    int? SelectedHandle = null,
    IReadOnlyList<int>? SelectedHandles = null)
{
    public static ExtensionQuickPickResult Cancelled { get; } = new(false);

    public static ExtensionQuickPickResult AcceptedSingle(int handle) =>
        new(true, SelectedHandle: handle, SelectedHandles: [handle]);

    public static ExtensionQuickPickResult AcceptedMany(IReadOnlyList<int> handles)
    {
        ArgumentNullException.ThrowIfNull(handles);
        return new(true, SelectedHandle: handles.Count > 0 ? handles[0] : null, SelectedHandles: [.. handles]);
    }
}

/// <summary>
/// Active QuickPick session created on MainThreadQuickOpen.$show.
/// Options are available immediately; ItemsTask resolves asynchronously when ExtHostQuickOpen.$setItems arrives,
/// faults on $setError, or cancels when the extension cancels its CancellationToken or the host disconnects.
/// </summary>
public sealed class ExtensionQuickPickSession
{
    private readonly Func<int, CancellationToken, Task> notifySelected;

    internal ExtensionQuickPickSession(
        long generation,
        int instance,
        ExtensionQuickPickOptions options,
        Task<IReadOnlyList<ExtensionQuickPickItem>> itemsTask,
        CancellationToken cancellationToken,
        Func<int, CancellationToken, Task> notifySelected)
    {
        Generation = generation;
        Instance = instance;
        Options = options;
        ItemsTask = itemsTask;
        CancellationToken = cancellationToken;
        this.notifySelected = notifySelected;
    }

    public long Generation { get; }
    public int Instance { get; }
    public ExtensionQuickPickOptions Options { get; }
    public Task<IReadOnlyList<ExtensionQuickPickItem>> ItemsTask { get; }
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Forwards active/focused item selection to ExtHostQuickOpen.$onItemSelected(handle).
    /// Safe to invoke concurrently while ShowQuickPickAsync is open (supports nested RPC).
    /// </summary>
    public Task NotifyItemSelectedAsync(int handle, CancellationToken cancellation = default) =>
        notifySelected(handle, cancellation);
}

public enum ExtensionStatusBarAlignment
{
    Left = 0,
    Right = 1,
}

public sealed record ExtensionStatusBarEntry(
    string EntryId,
    string Id,
    string Name,
    string Text,
    string? Tooltip,
    ExtensionStatusBarAlignment Alignment,
    double? Priority,
    string? CommandId,
    string? CommandArgumentsJson,
    string? Color,
    string? BackgroundColor,
    string? ExtensionId);

public sealed record ExtensionTreeViewRegistration(
    string TreeViewId,
    bool ShowCollapseAll = false,
    bool CanSelectMany = false,
    string? Title = null,
    string? Description = null,
    string? Message = null,
    int? BadgeValue = null,
    string? BadgeTooltip = null);

public sealed record ExtensionTreeViewRefreshEvent(
    string TreeViewId,
    IReadOnlyList<string> ItemHandles);

/// <summary>
/// Normalized Code OSS tree item DTO.
/// CollapsibleState values: 0 = None, 1 = Collapsed, 2 = Expanded.
/// </summary>
public sealed record ExtensionTreeItem(
    string Handle,
    string? ParentHandle,
    string Label,
    string? Description,
    string? Tooltip,
    int CollapsibleState,
    string? ContextValue,
    string? IconId,
    string? CommandId,
    string? CommandTitle,
    string? CommandArgumentsJson,
    string? ResourceUri);

public enum ExtensionMessageSeverity
{
    Info = 1,
    Warning = 2,
    Error = 3,
}

public sealed record ExtensionMessageAction(
    int Handle,
    string Title,
    bool IsCloseAffordance = false);

public sealed record ExtensionMessageRequest(
    ExtensionMessageSeverity Severity,
    string Message,
    string? Source,
    string? Detail,
    bool Modal,
    IReadOnlyList<ExtensionMessageAction> Actions);

public sealed record ExtensionProgressUpdate(
    int Handle,
    string? Title,
    string? Message,
    double? Increment,
    string? Location,
    bool Cancellable,
    bool Completed);

/// <summary>
/// Output channel lifecycle/content update.
/// Kind is one of: "register", "append", "clear", "dispose".
/// </summary>
public sealed record ExtensionOutputChannelUpdate(
    string ChannelId,
    string Label,
    string Kind,
    string? Content = null);

/// <summary>
/// Matches upstream Code OSS MarkerSeverity numeric values (Hint=1, Info=2, Warning=4, Error=8).
/// </summary>
public enum ExtensionDiagnosticSeverity
{
    Hint = 1,
    Info = 2,
    Warning = 4,
    Error = 8,
}

public sealed record ExtensionDiagnosticMarker(
    ExtensionDiagnosticSeverity Severity,
    string Message,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string? Code = null,
    string? Source = null,
    string? CodeTarget = null);

public sealed record ExtensionDocumentDiagnostics(
    Uri Uri,
    IReadOnlyList<ExtensionDiagnosticMarker> Markers);

public sealed record ExtensionDiagnosticsBatch(
    string Owner,
    IReadOnlyList<ExtensionDocumentDiagnostics> Entries);

public enum ExtensionLanguageFeatureKind
{
    Hover = 0,
    DocumentFormatting = 1,
    RangeFormatting = 2,
    CodeActions = 3,
    Completion = 4,
    Definition = 5,
    CodeLens = 6,
    InlayHints = 7,
    Other = 8,
    DocumentSemanticTokens = 9,
    DocumentRangeSemanticTokens = 10,
    References = 11,
    TypeDefinition = 12,
    Implementation = 13,
    Declaration = 14,
    DocumentSymbols = 15,
    SignatureHelp = 16,
    Rename = 17,
}

public sealed record ExtensionSemanticTokensLegend(
    IReadOnlyList<string> TokenTypes,
    IReadOnlyList<string> TokenModifiers);

public sealed record ExtensionSemanticTokensResult(
    ExtensionSemanticTokensLegend Legend,
    uint[] Data,
    string? ResultId = null);

public sealed record ExtensionDocumentSelectorFilter(
    string? Language = null,
    string? Scheme = null,
    string? Pattern = null);

public sealed record ExtensionLanguageFeatureRegistration(
    int Handle,
    ExtensionLanguageFeatureKind Kind,
    IReadOnlyList<ExtensionDocumentSelectorFilter> Selectors,
    IReadOnlyList<string> TriggerCharacters,
    string? DisplayName = null,
    bool SupportsResolve = false,
    ExtensionSemanticTokensLegend? SemanticTokensLegend = null);

public sealed record ExtensionHoverResult(
    IReadOnlyList<string> Contents,
    TextRange? Range = null);

public sealed record ExtensionTextEdit(
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string Text,
    Uri? Uri = null);

public sealed record ExtensionCodeActionItem(
    string Title,
    string? Kind = null,
    bool IsPreferred = false,
    string? CommandId = null,
    string? CommandTitle = null,
    string? CommandArgumentsJson = null,
    IReadOnlyList<ExtensionTextEdit>? Edits = null,
    string? DisabledReason = null);

public sealed record ExtensionCompletionItem(
    string Label,
    int Kind = 18,
    string? Detail = null,
    string? Documentation = null,
    string? InsertText = null,
    string? FilterText = null,
    string? SortText = null,
    bool Preselect = false);

public sealed record ExtensionLocationItem(
    Uri Uri,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn);

public sealed record ExtensionDocumentSymbolItem(
    string Name,
    string Detail,
    int Kind,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    int SelectionStartLineNumber,
    int SelectionStartColumn,
    int SelectionEndLineNumber,
    int SelectionEndColumn,
    IReadOnlyList<ExtensionDocumentSymbolItem> Children);

public sealed record ExtensionSignatureInformationItem(
    string Label,
    string? Documentation,
    IReadOnlyList<string> Parameters);

public sealed record ExtensionSignatureHelpResult(
    IReadOnlyList<ExtensionSignatureInformationItem> Signatures,
    int ActiveSignature,
    int ActiveParameter);

public sealed record ExtensionPrepareRenameResult(
    bool CanRename,
    string? Placeholder = null,
    string? RejectReason = null,
    int StartLineNumber = 0,
    int StartColumn = 0,
    int EndLineNumber = 0,
    int EndColumn = 0);

public sealed record ExtensionRenameResult(
    IReadOnlyList<ExtensionTextEdit> Edits,
    string? RejectReason = null);

public sealed record ExtensionCodeLensItem(
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string? CommandId = null,
    string? CommandTitle = null,
    string? CommandArgumentsJson = null);

public enum ExtensionInlayHintKind
{
    Other = 0,
    Type = 1,
    Parameter = 2,
}

public sealed record ExtensionInlayHintItem(
    int LineNumber,
    int Column,
    string Label,
    ExtensionInlayHintKind Kind = ExtensionInlayHintKind.Other,
    string? Tooltip = null,
    bool PaddingLeft = false,
    bool PaddingRight = false);

public sealed record ExtensionDecorationAttachment(
    string? ContentText = null,
    string? Color = null,
    string? BackgroundColor = null,
    string? Margin = null);

public sealed record ExtensionDecorationTypeOptions(
    string Key,
    string? Color = null,
    string? BackgroundColor = null,
    bool IsWholeLine = false,
    ExtensionDecorationAttachment? Before = null,
    ExtensionDecorationAttachment? After = null,
    string? Border = null,
    string? OverviewRulerColor = null);

public sealed record ExtensionDecorationRange(
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    string? HoverMessage = null,
    ExtensionDecorationAttachment? Before = null,
    ExtensionDecorationAttachment? After = null);

public sealed record ExtensionEditorDecorationsEvent(
    string EditorId,
    Uri DocumentUri,
    string DecorationKey,
    IReadOnlyList<ExtensionDecorationRange> Ranges);

// ---- TerminalService (MainThreadTerminalService / ExtHostTerminalService) ----

public sealed record ExtensionTerminalCreatedEvent(
    string Id,
    string Name,
    string? Cwd = null,
    string? ShellPath = null,
    IReadOnlyList<string>? ShellArgs = null,
    IReadOnlyDictionary<string, string?>? Env = null);

public sealed record ExtensionTerminalSendTextEvent(
    string Id,
    string Text,
    bool AddNewLine = true);

public sealed record ExtensionTerminalShowEvent(
    string Id,
    bool PreserveFocus = false);

public sealed record ExtensionTerminalHideEvent(string Id);

public sealed record ExtensionTerminalDisposedEvent(string Id);

public sealed record ExtensionTerminalRenamedEvent(string Id, string Name);

// ---- Testing (MainThreadTesting / ExtHostTesting) ----

/// <summary>
/// Matches upstream Code OSS TestResultState numeric values.
/// </summary>
public enum ExtensionTestResultState
{
    Unset = 0,
    Queued = 1,
    Running = 2,
    Passed = 3,
    Failed = 4,
    Skipped = 5,
    Errored = 6,
}

/// <summary>
/// Matches vscode.TestRunProfileKind (Run = 1, Debug = 2, Coverage = 3).
/// </summary>
public enum ExtensionTestRunProfileKind
{
    Run = 1,
    Debug = 2,
    Coverage = 3,
}

public sealed record ExtensionTestControllerRegistration(
    string ControllerId,
    string Label,
    bool CanRefresh = false);

public sealed record ExtensionTestRunProfile(
    string ControllerId,
    int ProfileId,
    string Label,
    ExtensionTestRunProfileKind Kind = ExtensionTestRunProfileKind.Run,
    bool IsDefault = false,
    string? Tag = null,
    bool SupportsContinuousRun = false);

public sealed record ExtensionTestItemData(
    string Id,
    string ControllerId,
    string LocalId,
    string Label,
    string? ParentId = null,
    Uri? Uri = null,
    TextRange? Range = null,
    string? Description = null,
    bool Busy = false,
    string? Error = null,
    string? SortText = null,
    IReadOnlyList<string>? Tags = null);

public sealed record ExtensionTestItemsChangedEvent(
    string ControllerId,
    IReadOnlyList<ExtensionTestItemData> AddedOrUpdated,
    IReadOnlyList<string> RemovedIds);

public sealed record ExtensionTestRunStartedEvent(
    string RunId,
    string ControllerId,
    int? ProfileId,
    IReadOnlyList<string> IncludeIds,
    IReadOnlyList<string> ExcludeIds);

public sealed record ExtensionTestStateUpdatedEvent(
    string RunId,
    string TaskId,
    string TestId,
    ExtensionTestResultState State,
    double? DurationMs = null,
    string? Message = null);

public sealed record ExtensionTestRunOutputEvent(
    string RunId,
    string TaskId,
    string Output,
    string? TestId = null,
    Uri? LocationUri = null,
    TextRange? LocationRange = null);

public sealed record ExtensionTestRunFinishedEvent(
    string RunId,
    string? ControllerId = null,
    IReadOnlyList<string>? Errors = null);

public sealed record ExtensionTestRunResult(
    string RunId,
    string ControllerId,
    int ProfileId,
    IReadOnlyList<string> Errors);

// ---- DebugService (MainThreadDebugService / ExtHostDebugService) ----

public sealed record ExtensionDebugTypesRegisteredEvent(
    IReadOnlyList<string> DebugTypes);

public sealed record ExtensionDebugStartRequestedEvent(
    Uri? FolderUri,
    string? Name,
    string? ConfigJson);

public sealed record ExtensionDebugStopRequestedEvent(string? SessionId);

public sealed record ExtensionDebugConsoleAppendEvent(string Value);

/// <summary>
/// Single file change entry projected from a <see cref="AwA.Code.Core.Git.GitRepositorySnapshot"/>
/// for the built-in <c>vscode.git</c> compatibility extension.
/// </summary>
public sealed record ExtensionGitFileChange(
    string RelativePath,
    string FullPath,
    string? OriginalRelativePath,
    int Status,
    bool IsStaged,
    bool IsUntracked,
    bool IsConflict);

/// <summary>
/// Immutable per-repository SCM state synced to the built-in <c>vscode.git</c> extension.
/// </summary>
public sealed record ExtensionGitRepositoryState(
    string RootPath,
    string? BranchName,
    string? HeadOid,
    string? UpstreamBranch,
    int AheadCount,
    int BehindCount,
    bool IsDetachedHead,
    string InputBoxValue,
    IReadOnlyList<ExtensionGitFileChange> IndexChanges,
    IReadOnlyList<ExtensionGitFileChange> WorkingTreeChanges,
    IReadOnlyList<ExtensionGitFileChange> UntrackedChanges,
    IReadOnlyList<ExtensionGitFileChange> MergeChanges);

/// <summary>
/// Full Git workspace snapshot synced from the desktop workbench to the Extension Host.
/// </summary>
public sealed record ExtensionGitStateSnapshot(
    string? GitExecutablePath,
    string? ActiveRepositoryRoot,
    IReadOnlyList<ExtensionGitRepositoryState> Repositories);

/// <summary>
/// Reverse callback sent when an extension writes <c>repository.inputBox.value</c>.
/// </summary>
public sealed record ExtensionGitSetInputBoxRequest(
    long Generation,
    string RootPath,
    string Value);

/// <summary>
/// Reverse callback sent when an extension invokes a Git repository action (<c>stage</c>, <c>unstage</c>,
/// <c>commit</c>, <c>push</c>, <c>pull</c>, <c>fetch</c>, <c>status</c>, <c>revert</c>, etc.).
/// </summary>
public sealed record ExtensionGitActionRequest(
    long Generation,
    string RootPath,
    string Action,
    IReadOnlyList<string> Paths,
    string? Message = null,
    string? RefName = null,
    bool Flag = false);

public sealed record ExtensionGitActionResult(
    bool Handled,
    bool Succeeded,
    string? ErrorMessage = null,
    ExtensionGitStateSnapshot? UpdatedState = null)
{
    public static ExtensionGitActionResult Unhandled() => new(false, false, null, null);
    public static ExtensionGitActionResult Ok(ExtensionGitStateSnapshot? updatedState = null) => new(true, true, null, updatedState);
    public static ExtensionGitActionResult Fail(string errorMessage, ExtensionGitStateSnapshot? updatedState = null) => new(true, false, errorMessage, updatedState);
}

/// <summary>
/// Reverse callback handlers invoked asynchronously on background thread-pool threads (never blocking the bridge read loop).
/// </summary>
public sealed class ExtensionHostCallbackHandlers
{
    public Func<ExtensionWorkspaceEditRequest, CancellationToken, Task<ExtensionEditApplyResult>>? ApplyWorkspaceEditAsync { get; init; }
    public Func<ExtensionTextEditorEditRequest, CancellationToken, Task<ExtensionEditApplyResult>>? ApplyTextEditorEditsAsync { get; init; }
    public Func<ExtensionShowTextDocumentRequest, CancellationToken, Task<ExtensionShowTextDocumentResult>>? ShowTextDocumentAsync { get; init; }
    public Func<ExtensionOpenDocumentRequest, CancellationToken, Task<ExtensionOpenDocumentResult>>? OpenDocumentAsync { get; init; }
    public Func<Uri, CancellationToken, Task<bool>>? SaveDocumentAsync { get; init; }
    public Func<ExtensionSetSelectionsRequest, CancellationToken, Task>? SetSelectionsAsync { get; init; }
    public Func<ExtensionWorkbenchCommandRequest, CancellationToken, Task<ExtensionWorkbenchCommandResult>>? ExecuteWorkbenchCommandAsync { get; init; }
    public Func<ExtensionQuickPickSession, CancellationToken, Task<ExtensionQuickPickResult>>? ShowQuickPickAsync { get; init; }
    public Func<ExtensionInputBoxSession, CancellationToken, Task<ExtensionInputBoxResult>>? ShowInputBoxAsync { get; init; }
    public Func<ExtensionQuickInputSessionHandle, ExtensionQuickInputSessionState, CancellationToken, Task>? CreateOrUpdateQuickInputAsync { get; init; }
    public Func<long, int, CancellationToken, Task>? DisposeQuickInputAsync { get; init; }
    public Func<ExtensionMessageRequest, CancellationToken, Task<int?>>? ShowMessageAsync { get; init; }
    public Func<ExtensionGitSetInputBoxRequest, CancellationToken, Task>? GitSetInputBoxAsync { get; init; }
    public Func<ExtensionGitActionRequest, CancellationToken, Task<ExtensionGitActionResult>>? ExecuteGitActionAsync { get; init; }

    /// <summary>Registers a language server resolved by a (native) extension. Returns null on success, otherwise the rejection reason.</summary>
    public Func<ExtensionLanguageServerRequest, CancellationToken, Task<string?>>? RegisterLanguageServerAsync { get; init; }

    /// <summary>Removes a language server registered by the same extension (no-op when unknown).</summary>
    public Func<string, CancellationToken, Task>? UnregisterLanguageServerAsync { get; init; }
}

/// <summary>
/// A stdio language server an extension resolved at runtime (for example a server bundled in its package).
/// The id must match a <c>contributes.awacode.languageServers</c> entry of the same extension; the command is
/// validated like user-configured servers (absolute path, outside the workspace, never a shell).
/// </summary>
public sealed record ExtensionLanguageServerRequest(
    string Id,
    IReadOnlyList<string> Languages,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string>? Environment,
    string? InitializationOptionsJson,
    IReadOnlyList<string>? RootMarkers);

public sealed record ExtensionCommandRegistrationEvent(long Generation, string Command);

public sealed record ExtensionHostDisconnectedEvent(
    long Generation,
    string Reason,
    int? ExitCode,
    string? Signal,
    IReadOnlyList<string> ClearedCommands);

/// <summary>Kind of extension host process behind an <see cref="ExtensionHostClient"/>.</summary>
public enum ExtensionHostKind
{
    /// <summary><c>node bridge.mjs</c> + locked Code OSS ExtHost; hosts every Node extension of the window.</summary>
    Node = 0,
    /// <summary>NativeAOT executable built on AwA.Code.Extensibility; hosts exactly one extension.</summary>
    Native = 1,
}

/// <summary>Native extension host process to launch instead of the Node bridge.</summary>
/// <param name="ExtensionId">Canonical <c>publisher.name</c> of the single hosted extension.</param>
/// <param name="ExecutablePath">Absolute path of the native executable (or the development command).</param>
/// <param name="Arguments">Command-line arguments (empty for installed extensions).</param>
/// <param name="ExtensionDirectory">Absolute extension directory containing <c>package.json</c>.</param>
/// <param name="IsDevelopment">True when launched from <c>awa.nativeMain.dev</c> via <c>--native-extension-dev</c>.</param>
public sealed record NativeExtensionHostLaunch(
    string ExtensionId,
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string ExtensionDirectory,
    bool IsDevelopment);

public sealed record ExtensionHostLaunchOptions
{
    /// <summary>Node bridge script. Required unless <see cref="Native"/> is set.</summary>
    public string BridgeScriptPath { get; init; } = "";
    /// <summary>When set, the client launches this native extension host instead of the Node bridge.</summary>
    public NativeExtensionHostLaunch? Native { get; init; }
    public ExtensionHostKind HostKind => Native is null ? ExtensionHostKind.Node : ExtensionHostKind.Native;
    /// <summary>
    /// Installed/production extension directories (loaded with ExtensionMode.Production, isUnderDevelopment = false).
    /// </summary>
    public IReadOnlyList<string> ExtensionPaths { get; init; } = [];
    /// <summary>
    /// Explicit development extension directories (loaded with ExtensionMode.Development, isUnderDevelopment = true).
    /// </summary>
    public IReadOnlyList<string> DevelopmentExtensionPaths { get; init; } = [];
    public bool IsWorkspaceTrusted { get; init; }
    public bool ChatStageBProbe { get; init; }
    public string? WorkspaceFolder { get; init; }
    public IReadOnlyList<ExtensionWorkspaceFolderData>? WorkspaceFolders { get; init; }
    public ExtensionConfigurationSnapshot? InitialConfiguration { get; init; }
    public ExtensionGitStateSnapshot? InitialGitState { get; init; }
    public string? DataDirectory { get; init; }
    /// <summary>Effective workbench locale, independent of OS regional formatting and terminal environment.</summary>
    public string UiLocale { get; init; } = UiLocaleResolver.English;
    /// <summary>Optional workbench localizer for user-visible launch errors; <see langword="null"/> yields English.</summary>
    public UiLocalizer? Localizer { get; init; }
    /// <summary>Optional presentation projections keyed by absolute extension directory, shared with the workbench.</summary>
    public IReadOnlyDictionary<string, ExtensionManifestLocalization>? ManifestLocalizations { get; init; }
    public string NodeExecutable { get; init; } = "node";
    public string? ExtHostScriptPath { get; init; }
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public long? Generation { get; init; }
    public int MinimumProtocolVersion { get; init; } = ExtensionHostConstants.ProtocolVersion;
    public IReadOnlyCollection<string>? RequiredCapabilities { get; init; }
    public ExtensionHostCallbackHandlers? Callbacks { get; init; }
}

public sealed record ExtensionHostInfo(
    int ProtocolVersion,
    int HostPid,
    int BridgePid,
    string Commit,
    string Version,
    string NodeVersion,
    string NodeModulesAbi,
    int ProxyIdentifierCount,
    IReadOnlyList<string> ObservedMainThreadCalls,
    IReadOnlyList<string> UnsupportedMainThreadCalls,
    long Generation = 0,
    IReadOnlyList<string>? Capabilities = null)
{
    public IReadOnlyList<string> EffectiveCapabilities => Capabilities ?? [];

    /// <summary>Host kind reported by <c>initialize</c> (<c>hostKind</c>); absent means <see cref="ExtensionHostKind.Node"/>.</summary>
    public ExtensionHostKind HostKind { get; init; }

    /// <summary>SDK version reported by native hosts (<c>sdkVersion</c>); <see langword="null"/> for the Node bridge.</summary>
    public string? SdkVersion { get; init; }

    /// <summary>
    /// Native hosts: which documents AwA.Code mirrors — <c>none</c>, <c>selector</c> (languages the extension declares)
    /// or <c>all</c>. Node hosts always receive every document.
    /// </summary>
    public string DocumentSync { get; init; } = "all";

    public bool SupportsCapability(string capability) =>
        EffectiveCapabilities.Contains(capability, StringComparer.Ordinal);
}

public sealed record ExtensionCommandResult(
    string Command,
    JsonElement Result,
    IReadOnlyList<string> RegisteredCommands);

public sealed record ExtensionHostShutdownResult(
    int? ExtHostExitCode,
    string? ExtHostSignal,
    IReadOnlyList<string> UnsupportedMainThreadCalls,
    IReadOnlyList<string> ObservedMainThreadCalls);

public class ExtensionHostBridgeException(string code, string message) : Exception($"{code}: {message}")
{
    public string ErrorCode { get; } = code;
}

public sealed class ExtensionHostDisconnectedException(
    long generation,
    string reason,
    int? exitCode = null,
    string? signal = null)
    : ExtensionHostBridgeException("HOST_DISCONNECTED", $"Extension host generation {generation} disconnected: {reason}")
{
    public long Generation { get; } = generation;
    public string Reason { get; } = reason;
    public int? ExitCode { get; } = exitCode;
    public string? Signal { get; } = signal;
}

public interface IExtensionHostDocumentBridge
{
    Task SyncDocumentOpenAsync(
        Uri uri,
        string languageId,
        int versionId,
        string text,
        string eol,
        bool isDirty,
        string encoding = "utf8",
        CancellationToken cancellation = default);

    Task SyncDocumentChangeAsync(
        Uri uri,
        int versionId,
        IReadOnlyList<TextDocumentContentChange> changes,
        string eol,
        bool isDirty,
        bool isUndoing = false,
        bool isRedoing = false,
        CancellationToken cancellation = default);

    Task SyncDocumentSavedAsync(Uri uri, bool isDirty = false, CancellationToken cancellation = default);

    Task SyncDocumentCloseAsync(Uri uri, CancellationToken cancellation = default);
}
