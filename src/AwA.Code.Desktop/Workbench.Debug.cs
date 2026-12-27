using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Kind of entry rendered in the bottom Debug Console panel.
/// </summary>
public enum DebugConsoleEntryKind
{
    Console = 0,
    Stdout = 1,
    Stderr = 2,
    Input = 3,
    Result = 4,
    Error = 5,
}

/// <summary>
/// Immutable, reflection-free log/REPL entry displayed in <see cref="DebugConsolePanel"/>.
/// </summary>
public sealed record DebugConsoleEntry(
    long Sequence,
    DebugConsoleEntryKind Kind,
    string Text,
    DateTimeOffset Timestamp,
    string? SourcePath = null,
    int? LineNumber = null,
    string? TypeName = null);

/// <summary>
/// Result returned by <see cref="Workbench.ToggleBreakpoint"/> describing the resulting breakpoint intent.
/// When a breakpoint was toggled off, <see cref="IsActive"/> is <see langword="false"/>.
/// </summary>
public sealed record SourceBreakpointRecord(
    string Id,
    string FilePath,
    int LineNumber,
    bool IsActive,
    bool Enabled = true,
    bool? Verified = null,
    int? VerifiedLineNumber = null,
    string? Condition = null,
    string? HitCondition = null,
    string? LogMessage = null,
    string? Message = null);

/// <summary>
/// Resolved debug adapter launch specification returned by <see cref="Workbench.DebugAdapterResolver"/>
/// or built-in adapter discovery (e.g., local Python / Microsoft <c>debugpy</c>).
/// </summary>
public sealed record DebugAdapterLaunchSpec(
    string AdapterType,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string>? Environment = null,
    string? WorkingDirectory = null,
    IDapTransport? CustomTransport = null)
{
    public DapAdapterDescriptor ToDescriptor() =>
        new(AdapterType, Command, Args, Environment, WorkingDirectory);
}

/// <summary>
/// Snapshot of a single evaluated expression in the Run &amp; Debug Watch section.
/// </summary>
public sealed record DebugWatchEntry(
    string Expression,
    string? Value = null,
    string? Type = null,
    int VariablesReference = 0,
    string? ErrorMessage = null,
    bool IsEvaluating = false);

/// <summary>
/// Track P7-DEBUG-UI Workbench partial: owns the workspace <see cref="BreakpointStore"/>,
/// lazy <see cref="DebugSessionManager"/>, <c>.vscode/launch.json</c> parsing, reactive debug state,
/// multi-view <see cref="CodeEditor"/> breakpoint/frame decoration projection, and Wave 8 shell hooks.
/// </summary>
public sealed partial class Workbench
{
    internal const string DebugDiagnosticCategory = "debug.dap";
    private const int MaxDebugConsoleEntries = 2000;

    private static readonly StringComparison DebugPathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static readonly StringComparer DebugPathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly IReadOnlyDictionary<int, IReadOnlyList<DapVariable>> EmptyVariablesByRef =
        new ReadOnlyDictionary<int, IReadOnlyList<DapVariable>>(new Dictionary<int, IReadOnlyList<DapVariable>>(0));

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>> EmptyInlineValuesByFile =
        new ReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>(
            new Dictionary<string, IReadOnlyList<DebugInlineValueEntry>>(0, DebugPathComparer));

    private IReadOnlyList<DapExceptionBreakpointFilter> DefaultExceptionBreakpointFilters =>
    [
        new("raised", L("debug.exception.raised"), Default: false),
        new("uncaught", L("debug.exception.uncaught"), Default: false),
    ];

    private readonly BreakpointStore breakpointStore = new();
    private readonly Lock debugSync = new();
    private readonly SemaphoreSlim breakpointPersistenceLock = new(1, 1);

    private readonly State<IReadOnlyList<LaunchConfiguration>> debugLaunchConfigs =
        new(Array.Empty<LaunchConfiguration>());
    private readonly State<IReadOnlyList<LaunchCompoundConfiguration>> debugLaunchCompounds =
        new(Array.Empty<LaunchCompoundConfiguration>());
    private readonly State<IReadOnlyList<LaunchJsonDiagnostic>> debugLaunchDiagnostics =
        new(Array.Empty<LaunchJsonDiagnostic>());
    private readonly State<string?> debugSelectedLaunchConfigName = new((string?)null);
    private readonly State<bool> debugConfigDropdownOpen = new(false);
    private readonly State<string> debugConfigDropdownFilter = new(string.Empty);
    private readonly State<Core.Debug.DebugSessionState> debugSessionState = new(Core.Debug.DebugSessionState.Disconnected);
    private readonly State<IReadOnlyList<DapThread>> debugActiveThreads = new(Array.Empty<DapThread>());
    private readonly State<IReadOnlyList<DapStackFrame>> debugActiveStackFrames = new(Array.Empty<DapStackFrame>());
    private readonly State<int?> debugSelectedFrameId = new((int?)null);
    private readonly State<IReadOnlyList<DapScope>> debugActiveScopes = new(Array.Empty<DapScope>());
    private readonly State<IReadOnlyDictionary<int, IReadOnlyList<DapVariable>>> debugExpandedVariables =
        new(EmptyVariablesByRef);
    private readonly State<HashSet<int>> debugExpandedVariableRefs = new(new HashSet<int>());
    private readonly State<IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>> debugInlineValues =
        new(EmptyInlineValuesByFile);
    private readonly State<IReadOnlyList<string>> debugWatchExpressions = new(Array.Empty<string>());
    private readonly State<IReadOnlyList<DebugWatchEntry>> debugWatchValues = new(Array.Empty<DebugWatchEntry>());
    private readonly State<IReadOnlyList<DebugConsoleEntry>> debugConsoleLines = new(Array.Empty<DebugConsoleEntry>());
    private readonly State<string?> debugActivePausedSourcePath = new((string?)null);
    private readonly State<int?> debugActivePausedLineNumber = new((int?)null);
    private readonly State<bool> debugIsTopFrameSelected = new(true);
    private readonly State<long> debugBreakpointsRevision = new(0);
    private readonly State<long> debugCapabilitiesRevision = new(0);
    private readonly State<long> debugTemplatesRevision = new(0);
    private readonly State<bool> isInstallingNetCoreDbg = new(false);
    private readonly State<string?> netCoreDbgInstallProgress = new((string?)null);
    private readonly State<string?> debugFeedbackMessage = new((string?)null);
    private readonly State<string> debugConsoleInputText = new("");
    private readonly State<string> debugWatchInputText = new("");
    private readonly State<string?> debugActiveConfigDisplayName = new((string?)null);

    // Inline editing states for Breakpoints (condition / hitCondition / logMessage) and Variables (SetVariable)
    private readonly State<string?> debugEditingBreakpointId = new((string?)null);
    private readonly State<string> debugEditBpCondition = new("");
    private readonly State<string> debugEditBpHitCondition = new("");
    private readonly State<string> debugEditBpLogMessage = new("");
    private readonly State<(int VariablesReference, string Name)?> debugEditingVariable = new(((int, string)?)null);
    private readonly State<string> debugEditVariableInput = new("");

    // Sidebar collapsible section states
    private readonly State<bool> debugVariablesExpanded = new(true);
    private readonly State<bool> debugWatchExpanded = new(true);
    private readonly State<bool> debugCallStackExpanded = new(true);
    private readonly State<bool> debugBreakpointsExpanded = new(true);

    private WorkbenchRoutingDapTransport? debugRoutingTransport;
    private DebugSessionManager? debugSessionManager;
    private DebugSession? activeDebugSession;
    private readonly List<DebugSession> activeCompoundDebugSessions = [];
    private LaunchConfiguration? lastStartedLaunchConfig;
    private int? lastDebugAdapterProcessId;
    private CancellationTokenSource? debugServiceCts;
    private Task? debugTeardownTask;
    private int debugServiceInitialized;
    private int debugServiceDetached;
    private int netCoreDbgInstallInFlight;
    private int suppressBreakpointAutoSave;
    private long debugConsoleSequence;
    private long debugLaunchConfigSequence;
    private (long Epoch, string? WorkspaceRoot, string? ActiveFile, long Revision, IReadOnlyList<DebugLaunchTemplate> Templates)? cachedDetectedLaunchTemplates;

    // ---- Internal reactive State accessors for DebugPanel.cs & DebugConsolePanel.cs ----

    internal State<IReadOnlyList<LaunchConfiguration>> LaunchConfigs => debugLaunchConfigs;
    internal State<IReadOnlyList<LaunchCompoundConfiguration>> LaunchCompoundsState => debugLaunchCompounds;
    internal State<IReadOnlyList<LaunchJsonDiagnostic>> LaunchConfigDiagnostics => debugLaunchDiagnostics;
    internal State<string?> SelectedLaunchConfigName => debugSelectedLaunchConfigName;
    internal State<DebugSessionState> DebugSessionState => debugSessionState;
    internal State<IReadOnlyList<DapThread>> ActiveThreads => debugActiveThreads;
    internal State<IReadOnlyList<DapStackFrame>> ActiveStackFrames => debugActiveStackFrames;
    internal State<int?> SelectedFrameId => debugSelectedFrameId;
    internal State<IReadOnlyList<DapScope>> ActiveScopes => debugActiveScopes;
    internal State<IReadOnlyDictionary<int, IReadOnlyList<DapVariable>>> ExpandedVariables => debugExpandedVariables;
    internal State<HashSet<int>> ExpandedVariableRefs => debugExpandedVariableRefs;
    internal State<IReadOnlyList<string>> WatchExpressions => debugWatchExpressions;
    internal State<IReadOnlyList<DebugWatchEntry>> WatchValues => debugWatchValues;
    internal State<IReadOnlyList<DebugConsoleEntry>> DebugConsoleLines => debugConsoleLines;
    internal State<string?> ActivePausedSourcePath => debugActivePausedSourcePath;
    internal State<int?> ActivePausedLineNumber => debugActivePausedLineNumber;
    internal State<bool> IsTopFrameSelected => debugIsTopFrameSelected;
    internal State<long> DebugBreakpointsRevisionState => debugBreakpointsRevision;
    internal State<long> DebugCapabilitiesRevisionState => debugCapabilitiesRevision;
    internal State<long> DebugTemplatesRevisionState => debugTemplatesRevision;
    internal State<bool> IsInstallingNetCoreDbgState => isInstallingNetCoreDbg;
    internal State<string?> NetCoreDbgInstallProgressState => netCoreDbgInstallProgress;
    internal State<string?> DebugFeedbackMessageState => debugFeedbackMessage;
    internal State<string> DebugConsoleInputTextState => debugConsoleInputText;
    internal State<string> DebugWatchInputTextState => debugWatchInputText;
    internal State<string?> DebugActiveConfigDisplayNameState => debugActiveConfigDisplayName;
    internal State<string?> DebugEditingBreakpointIdState => debugEditingBreakpointId;
    internal State<string> DebugEditBpConditionState => debugEditBpCondition;
    internal State<string> DebugEditBpHitConditionState => debugEditBpHitCondition;
    internal State<string> DebugEditBpLogMessageState => debugEditBpLogMessage;
    internal State<(int VariablesReference, string Name)?> DebugEditingVariableState => debugEditingVariable;
    internal State<string> DebugEditVariableInputState => debugEditVariableInput;
    internal State<bool> DebugVariablesExpandedState => debugVariablesExpanded;
    internal State<bool> DebugWatchExpandedState => debugWatchExpanded;
    internal State<bool> DebugCallStackExpandedState => debugCallStackExpanded;
    internal State<bool> DebugBreakpointsExpandedState => debugBreakpointsExpanded;
    internal State<bool> DebugConfigDropdownOpenState => debugConfigDropdownOpen;
    internal State<string> DebugConfigDropdownFilterState => debugConfigDropdownFilter;

    internal void SetDebugConfigDropdownOpenOnUi(bool open) => RunDebugUiMutation(() =>
    {
        if (debugConfigDropdownOpen.Peek() != open)
            debugConfigDropdownOpen.Value = open;
        if (!open)
        {
            if (debugConfigDropdownFilter.Peek().Length > 0)
                debugConfigDropdownFilter.Value = string.Empty;
        }
        else
        {
            TriggerReloadLaunchConfigurationsFromUi();
        }
    });

    internal void SetDebugConfigDropdownFilterOnUi(string text) => RunDebugUiMutation(() =>
    {
        var next = text ?? string.Empty;
        if (!string.Equals(debugConfigDropdownFilter.Peek(), next, StringComparison.Ordinal))
            debugConfigDropdownFilter.Value = next;
    });

    internal event Action? DebugInlineValuesChanged;

    // ---- Public zero-reflection API ----

    public BreakpointStore BreakpointStore => breakpointStore;

    public DebugSessionState DebugState => debugSessionState.Peek();

    public State<IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>> DebugInlineValuesState => debugInlineValues;

    internal IReadOnlyList<DebugInlineValueEntry> GetDebugInlineValuesForUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || !uri.IsFile || !IsDebugPaused || !IsDebugInlineValuesEnabled)
            return Array.Empty<DebugInlineValueEntry>();

        var localPath = uri.LocalPath;
        if (string.IsNullOrWhiteSpace(localPath))
            return Array.Empty<DebugInlineValueEntry>();

        var allInline = debugInlineValues.Peek();
        if (allInline.Count == 0)
            return Array.Empty<DebugInlineValueEntry>();

        string normalizedKey;
        try
        {
            normalizedKey = BreakpointStore.NormalizeSourceKey(localPath);
        }
        catch
        {
            return Array.Empty<DebugInlineValueEntry>();
        }

        return allInline.TryGetValue(normalizedKey, out var entries) && entries.Count > 0
            ? entries
            : Array.Empty<DebugInlineValueEntry>();
    }

    public bool IsDebugPaused =>
        debugSessionState.Peek() == Core.Debug.DebugSessionState.Stopped &&
        GetActiveDebugSession()?.IsPaused == true;

    public bool SupportsDebugSetVariable =>
        GetActiveDebugSession()?.Capabilities.SupportsSetVariable == true;

    public bool IsDebugSessionActive
    {
        get
        {
            var s = debugSessionState.Peek();
            return s is Core.Debug.DebugSessionState.Initializing
                or Core.Debug.DebugSessionState.Running
                or Core.Debug.DebugSessionState.Stopped;
        }
    }

    public IReadOnlyList<LaunchConfiguration> LaunchConfigurations => debugLaunchConfigs.Peek();

    public IReadOnlyList<LaunchCompoundConfiguration> LaunchCompounds => debugLaunchCompounds.Peek();

    public IReadOnlyList<DapStackFrame> ActiveDebugCallStack => debugActiveStackFrames.Peek();

    public IReadOnlyList<DapScope> ActiveDebugScopes => debugActiveScopes.Peek();

    public IReadOnlyList<DebugConsoleEntry> DebugConsoleEntries => debugConsoleLines.Peek();

    public IReadOnlyList<DapExceptionBreakpointFilter> GetAvailableExceptionBreakpointFilters()
    {
        var session = GetActiveDebugSession();
        if (session is { Capabilities.ExceptionBreakpointFilters.Count: > 0 })
            return session.Capabilities.ExceptionBreakpointFilters;
        return DefaultExceptionBreakpointFilters;
    }

    internal int GetActiveDebugSessionCount()
    {
        lock (debugSync)
        {
            int count = 0;
            if (activeCompoundDebugSessions.Count > 0)
            {
                for (int i = 0; i < activeCompoundDebugSessions.Count; i++)
                {
                    if (activeCompoundDebugSessions[i].State is Core.Debug.DebugSessionState.Initializing
                        or Core.Debug.DebugSessionState.Running
                        or Core.Debug.DebugSessionState.Stopped)
                    {
                        count++;
                    }
                }
                return count;
            }

            if (activeDebugSession is { State: Core.Debug.DebugSessionState.Initializing or Core.Debug.DebugSessionState.Running or Core.Debug.DebugSessionState.Stopped })
                return 1;
            return 0;
        }
    }

    /// <summary>
    /// Optional injectable resolver mapping a <see cref="LaunchConfiguration"/> to a <see cref="DebugAdapterLaunchSpec"/>.
    /// When null or returning null, built-in resolution handles explicit <c>adapterCommand</c> and local Python/<c>debugpy</c>.
    /// </summary>
    public Func<LaunchConfiguration, DebugAdapterLaunchSpec?>? DebugAdapterResolver { get; set; }

    /// <summary>
    /// Optional default pre-launch task runner hook (e.g., wired by Wave 8 Tasks integration when caller omits explicit runner).
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? DefaultPreLaunchTaskRunner { get; set; }

    /// <summary>
    /// Optional default post-debug task runner hook.
    /// </summary>
    public Func<string, CancellationToken, Task>? DefaultPostDebugTaskRunner { get; set; }

    public IReadOnlyList<DapVariable> GetDebugVariables(int variablesReference)
    {
        if (variablesReference <= 0)
            return [];

        if (debugExpandedVariables.Peek().TryGetValue(variablesReference, out var cached))
            return cached;

        DebugSession? session;
        lock (debugSync)
            session = activeDebugSession;

        return session is not null ? session.GetCachedVariables(variablesReference) : [];
    }

    private async Task SaveDirtyEditorsBeforeDebugStartIfEnabledAsync(CancellationToken ct)
    {
        var saveMode = ConfigurationSnapshot.Get<string>("debug.saveBeforeStart", fallback: "allEditorsInActiveGroup")
            ?? "allEditorsInActiveGroup";
        if (string.Equals(saveMode, "none", StringComparison.OrdinalIgnoreCase))
            return;

        bool nonUntitledOnly = string.Equals(saveMode, "nonUntitledEditorsInActiveGroup", StringComparison.OrdinalIgnoreCase);

        EditorTab[] dirtyTargets = await InvokeOnUiAsync(() =>
        {
            var activeGroup = current.Peek()?.Group ?? groups.Peek()[0];
            return tabs.Peek()
                .Where(t => ReferenceEquals(t.Group, activeGroup) &&
                            !t.Session.IsDisposed &&
                            t.Document.Dirty &&
                            (!nonUntitledOnly || !string.IsNullOrWhiteSpace(t.Document.Path)))
                .DistinctBy(static t => t.Session)
                .ToArray();
        }, ct).ConfigureAwait(false);

        if (dirtyTargets.Length == 0)
            return;

        var registry = EnsureDocumentSessionsInitialized();
        for (int i = 0; i < dirtyTargets.Length; i++)
        {
            var tab = dirtyTargets[i];
            if (tab.Session.IsDisposed)
                continue;

            try
            {
                await FormatTabBeforeSaveIfEnabledAsync(tab, ct).ConfigureAwait(false);
                await ApplyFileSaveTransformationsAsync(tab.Session, ct).ConfigureAwait(false);
                var outcome = registry.FindByUri(tab.Session.CanonicalUri) == tab.Session
                    ? await registry.SaveSessionAsync(tab.Session, ct).ConfigureAwait(false)
                    : await SaveLegacySessionAsync(tab.Session).ConfigureAwait(false);
                if (outcome.Saved && !tab.Session.IsDisposed)
                {
                    CancelAutoSaveForSession(tab.Session.SessionId);
                    NotifyRecoveryDocumentSaved(tab.Session);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Best-effort save before debug start; never abort debugging on non-fatal save errors.
            }
        }

        await InvokeOnUiAsync(() =>
        {
            for (int i = 0; i < dirtyTargets.Length; i++)
            {
                var tab = dirtyTargets[i];
                if (!tab.Session.IsDisposed)
                    tab.Dirty.Value = tab.Document.Dirty;
            }
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads and parses <c>.vscode/launch.json</c> under the active workspace folder (supporting JSONC and variable expansion).
    /// </summary>
    public async Task<IReadOnlyList<LaunchConfiguration>> ReloadLaunchConfigurationsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDebugServiceInitialized();

        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return debugLaunchConfigs.Peek();

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var seq = Interlocked.Increment(ref debugLaunchConfigSequence);

        string? workspaceDir = ResolveDebugWorkspaceFolder();
        string? activeFile = ResolveActiveDocumentPathForDebug();

        IReadOnlyList<LaunchConfiguration> parsedConfigs = Array.Empty<LaunchConfiguration>();
        IReadOnlyList<LaunchCompoundConfiguration> parsedCompounds = Array.Empty<LaunchCompoundConfiguration>();
        IReadOnlyList<LaunchJsonDiagnostic> parsedDiagnostics = Array.Empty<LaunchJsonDiagnostic>();

        if (!string.IsNullOrWhiteSpace(workspaceDir))
        {
            var launchJsonPath = Path.Combine(workspaceDir, ".vscode", "launch.json");
            if (File.Exists(launchJsonPath))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(launchJsonPath, ct).ConfigureAwait(false);
                    var variableContext = new LaunchJsonVariableContext(
                        WorkspaceFolder: workspaceDir,
                        ActiveFilePath: activeFile);
                    var result = LaunchJsonParser.Parse(text, variableContext, DiagnosticSanitizer.AnonymizePath(launchJsonPath));
                    parsedConfigs = result.Configurations;
                    parsedCompounds = result.Compounds;
                    parsedDiagnostics = result.Diagnostics;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(DebugDiagnosticCategory, "debug.launch_json_read_failed", ex, WindowId.Value, capturedEpoch);
                    parsedDiagnostics =
                    [
                        new LaunchJsonDiagnostic(
                            LaunchJsonDiagnosticCode.JsonSyntaxError,
                            LaunchJsonDiagnosticSeverity.Error,
                            L("debug.launchJsonReadFailed", ex.Message)),
                    ];
                }
            }
        }

        if (Volatile.Read(ref debugServiceDetached) != 0 ||
            !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch) ||
            Volatile.Read(ref debugLaunchConfigSequence) != seq)
        {
            return debugLaunchConfigs.Peek();
        }

        await InvokeDebugOnUiAsync(() =>
        {
            if (!IsDebugEpochValid(capturedWorkspaceId, capturedEpoch) ||
                Volatile.Read(ref debugLaunchConfigSequence) != seq)
            {
                return;
            }

            debugLaunchConfigs.Value = parsedConfigs;
            debugLaunchCompounds.Value = parsedCompounds;
            debugLaunchDiagnostics.Value = parsedDiagnostics;
            cachedDetectedLaunchTemplates = null;
            debugTemplatesRevision.Value = debugTemplatesRevision.Peek() + 1;

            var currentSelected = debugSelectedLaunchConfigName.Peek();
            bool hasCurrentSelection = !string.IsNullOrWhiteSpace(currentSelected) &&
                (parsedConfigs.Any(c => string.Equals(c.Name, currentSelected, StringComparison.Ordinal)) ||
                 parsedCompounds.Any(c => string.Equals(c.Name, currentSelected, StringComparison.Ordinal)));

            if (parsedConfigs.Count == 0 && parsedCompounds.Count == 0)
            {
                debugSelectedLaunchConfigName.Value = null;
            }
            else if (!hasCurrentSelection)
            {
                debugSelectedLaunchConfigName.Value = parsedConfigs.Count > 0
                    ? parsedConfigs[0].Name
                    : parsedCompounds[0].Name;
            }
        }, ct).ConfigureAwait(false);

        return parsedConfigs;
    }

    /// <summary>
    /// Toggles a line breakpoint in the workspace <see cref="BreakpointStore"/> and immediately synchronizes
    /// breakpoint decorations across every open <see cref="EditorTab"/> showing that document.
    /// </summary>
    public SourceBreakpointRecord ToggleBreakpoint(string filePath, int lineNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (lineNumber < 1)
            throw new ArgumentOutOfRangeException(nameof(lineNumber), lineNumber, "Line number must be >= 1.");

        EnsureDebugServiceInitialized();

        var normalizedKey = BreakpointStore.NormalizeSourceKey(filePath);
        var before = breakpointStore.GetBreakpointsForFile(normalizedKey)
            .FirstOrDefault(b => b.Line == lineNumber);

        var toggled = breakpointStore.ToggleBreakpoint(normalizedKey, lineNumber);

        RunDebugUiMutation(() =>
        {
            debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
            SyncAllEditorsDebugDecorationsOnUi();
        });

        if (toggled is not null)
        {
            return new SourceBreakpointRecord(
                Id: toggled.Id,
                FilePath: toggled.FilePath,
                LineNumber: toggled.Line,
                IsActive: true,
                Enabled: toggled.Enabled,
                Condition: toggled.Condition,
                HitCondition: toggled.HitCondition,
                LogMessage: toggled.LogMessage);
        }

        return new SourceBreakpointRecord(
            Id: before?.Id ?? string.Empty,
            FilePath: normalizedKey,
            LineNumber: lineNumber,
            IsActive: false,
            Enabled: false);
    }

    /// <summary>
    /// Starts a real DAP debug session. Strictly rejects untrusted workspaces before executing any
    /// <c>preLaunchTask</c> or spawning any debug adapter process.
    /// </summary>
    public async Task<bool> StartDebuggingAsync(
        LaunchConfiguration? config = null,
        Func<string, CancellationToken, Task<bool>>? preLaunchTaskRunner = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDebugServiceInitialized();

        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return false;

        // Fail-closed workspace trust gate: reject BEFORE any preLaunchTask or adapter resolution/launch.
        if (!IsWorkspaceTrusted)
        {
            var untrustedMessage = L("debug.untrustedBlocked");
            Diagnostics.RecordEvent(
                DebugDiagnosticCategory,
                "debug.untrusted_workspace_blocked",
                AwA.Code.Core.Foundation.DiagnosticSeverity.Warning,
                WindowId.Value,
                WorkspaceEpoch);
            RunDebugUiMutation(() =>
            {
                debugFeedbackMessage.Value = untrustedMessage;
                AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, untrustedMessage);
            });
            return false;
        }

        // Stop any existing active session cleanly before launching a new one.
        if (GetActiveDebugSession() is not null)
            await StopDebugAsync(ct).ConfigureAwait(false);

        if (config is null)
        {
            var selectedCompound = await TryResolveSelectedCompoundAsync(ct).ConfigureAwait(false);
            if (selectedCompound is not null)
                return await StartCompoundDebuggingAsync(selectedCompound, preLaunchTaskRunner, ct).ConfigureAwait(false);
        }

        var resolvedConfig = config ?? await ResolveSelectedOrDefaultLaunchConfigAsync(ct).ConfigureAwait(false);
        if (resolvedConfig is null)
        {
            var noConfigMessage = L("debug.noConfigFound");
            RunDebugUiMutation(() =>
            {
                debugFeedbackMessage.Value = noConfigMessage;
                AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, noConfigMessage);
            });
            return false;
        }

        var adapterSpec = ResolveDebugAdapterSpecWithDiagnostics(
            resolvedConfig,
            out var normalizedLaunchConfig,
            out var missingAdapterMessage);
        if (adapterSpec is null)
        {
            var effectiveError = !string.IsNullOrWhiteSpace(missingAdapterMessage)
                ? missingAdapterMessage!
                : L("debug.adapterNotFound", resolvedConfig.Type);
            RunDebugUiMutation(() =>
            {
                debugFeedbackMessage.Value = effectiveError;
                AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, effectiveError);
            });
            return false;
        }

        if (normalizedLaunchConfig is not null)
            resolvedConfig = normalizedLaunchConfig;

        var workspaceRoot = ResolveDebugWorkspaceFolder();
        var workspaceRoots = ResolveDebugWorkspaceRoots();
        var effectivePreLaunch = preLaunchTaskRunner ?? DefaultPreLaunchTaskRunner;
        var effectivePostDebug = DefaultPostDebugTaskRunner;

        await SaveDirtyEditorsBeforeDebugStartIfEnabledAsync(ct).ConfigureAwait(false);

        var manager = EnsureDebugSessionManager();
        debugRoutingTransport!.SetPendingCustomTransport(adapterSpec.CustomTransport);

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        lock (debugSync)
            lastStartedLaunchConfig = resolvedConfig;

        await InvokeDebugOnUiAsync(() =>
        {
            debugFeedbackMessage.Value = null;
            debugActiveConfigDisplayName.Value = resolvedConfig.Name;
            debugSessionState.Value = Core.Debug.DebugSessionState.Initializing;
            ClearPauseVisualStateOnUi();
            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Console, L("debug.starting", resolvedConfig.Name, resolvedConfig.Type));
        }, ct).ConfigureAwait(false);

        DebugSession startedSession;
        try
        {
            startedSession = await manager.StartSessionAsync(
                new DebugSessionStartOptions
                {
                    Configuration = resolvedConfig,
                    Adapter = adapterSpec.ToDescriptor(),
                    IsWorkspaceTrusted = IsWorkspaceTrusted,
                    WorkspaceRoot = workspaceRoot,
                    WorkspaceRoots = workspaceRoots,
                    RunPreLaunchTaskAsync = effectivePreLaunch,
                    RunPostDebugTaskAsync = effectivePostDebug,
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ResetAfterFailedDebugStartAsync(L("debug.startCancelled"), capturedWorkspaceId, capturedEpoch).ConfigureAwait(false);
            throw;
        }
        catch (DebugSecurityException ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.security_rejected", ex, WindowId.Value, capturedEpoch);
            await ResetAfterFailedDebugStartAsync(ex.Message, capturedWorkspaceId, capturedEpoch).ConfigureAwait(false);
            return false;
        }
        catch (DebugSessionStartException ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.start_failed", ex, WindowId.Value, capturedEpoch);
            await ResetAfterFailedDebugStartAsync(ex.Message, capturedWorkspaceId, capturedEpoch).ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.start_exception", ex, WindowId.Value, capturedEpoch);
            await ResetAfterFailedDebugStartAsync(L("debug.startFailed", ex.Message), capturedWorkspaceId, capturedEpoch).ConfigureAwait(false);
            return false;
        }
        finally
        {
            debugRoutingTransport?.SetPendingCustomTransport(null);
        }

        if (Volatile.Read(ref debugServiceDetached) != 0 || !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
        {
            await manager.StopSessionAsync(startedSession.Id).ConfigureAwait(false);
            return false;
        }

        AttachActiveDebugSession(startedSession, capturedWorkspaceId, capturedEpoch);

        // Reconcile state in case `stopped`, `output`, or `terminated` arrived during initialization.
        var currentState = startedSession.State;
        await InvokeDebugOnUiAsync(() =>
        {
            if (!IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            debugSessionState.Value = currentState;
            ReplayEarlySessionOutputsOnUi(startedSession);
            SyncAllEditorsDebugDecorationsOnUi();
        }, ct).ConfigureAwait(false);

        if (startedSession.IsPaused && startedSession.CurrentStoppedEvent is { } earlyStop)
        {
            SchedulePauseStateFetch(startedSession, earlyStop, capturedWorkspaceId, capturedEpoch);
        }

        return true;
    }

    public async Task<bool> ContinueDebugAsync(CancellationToken ct = default)
    {
        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused)
            return false;

        try
        {
            var threadId = session.ActiveThreadId ?? debugActiveThreads.Peek().FirstOrDefault()?.Id;
            await session.ContinueAsync(threadId, cancellationToken: ct).ConfigureAwait(false);
            await InvokeDebugOnUiAsync(() =>
            {
                if (!ReferenceEquals(GetActiveDebugSession(), session))
                    return;
                if (!session.IsPaused && debugSessionState.Peek() == Core.Debug.DebugSessionState.Stopped)
                {
                    debugSessionState.Value = session.State;
                    ClearPauseVisualStateOnUi();
                }
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.continue_failed", ex, WindowId.Value, WorkspaceEpoch);
            RecordDebugRuntimeError(ex.Message);
            return false;
        }
    }

    public async Task<bool> StepOverDebugAsync(CancellationToken ct = default)
    {
        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused)
            return false;

        try
        {
            var threadId = session.ActiveThreadId ?? debugActiveThreads.Peek().FirstOrDefault()?.Id;
            await session.NextAsync(threadId, cancellationToken: ct).ConfigureAwait(false);
            await InvokeDebugOnUiAsync(() =>
            {
                if (!ReferenceEquals(GetActiveDebugSession(), session))
                    return;
                if (!session.IsPaused && debugSessionState.Peek() == Core.Debug.DebugSessionState.Stopped)
                {
                    debugSessionState.Value = session.State;
                    ClearPauseVisualStateOnUi();
                }
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.step_over_failed", ex, WindowId.Value, WorkspaceEpoch);
            RecordDebugRuntimeError(ex.Message);
            return false;
        }
    }

    public async Task<bool> StepIntoDebugAsync(CancellationToken ct = default)
    {
        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused)
            return false;

        try
        {
            var threadId = session.ActiveThreadId ?? debugActiveThreads.Peek().FirstOrDefault()?.Id;
            await session.StepInAsync(threadId, cancellationToken: ct).ConfigureAwait(false);
            await InvokeDebugOnUiAsync(() =>
            {
                if (!ReferenceEquals(GetActiveDebugSession(), session))
                    return;
                if (!session.IsPaused && debugSessionState.Peek() == Core.Debug.DebugSessionState.Stopped)
                {
                    debugSessionState.Value = session.State;
                    ClearPauseVisualStateOnUi();
                }
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.step_into_failed", ex, WindowId.Value, WorkspaceEpoch);
            RecordDebugRuntimeError(ex.Message);
            return false;
        }
    }

    public async Task<bool> StepOutDebugAsync(CancellationToken ct = default)
    {
        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused)
            return false;

        try
        {
            var threadId = session.ActiveThreadId ?? debugActiveThreads.Peek().FirstOrDefault()?.Id;
            await session.StepOutAsync(threadId, cancellationToken: ct).ConfigureAwait(false);
            await InvokeDebugOnUiAsync(() =>
            {
                if (!ReferenceEquals(GetActiveDebugSession(), session))
                    return;
                if (!session.IsPaused && debugSessionState.Peek() == Core.Debug.DebugSessionState.Stopped)
                {
                    debugSessionState.Value = session.State;
                    ClearPauseVisualStateOnUi();
                }
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.step_out_failed", ex, WindowId.Value, WorkspaceEpoch);
            RecordDebugRuntimeError(ex.Message);
            return false;
        }
    }

    public async Task<bool> PauseDebugAsync(CancellationToken ct = default)
    {
        var session = GetActiveDebugSession();
        if (session is null || session.State != Core.Debug.DebugSessionState.Running)
            return false;

        try
        {
            var threadId = session.ActiveThreadId ?? debugActiveThreads.Peek().FirstOrDefault()?.Id ?? 1;
            await session.PauseAsync(threadId, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.pause_failed", ex, WindowId.Value, WorkspaceEpoch);
            RecordDebugRuntimeError(ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Starts all member launch configurations listed in a <see cref="LaunchCompoundConfiguration"/>
    /// via <see cref="DebugSessionManager.StartCompoundAsync"/>.
    /// </summary>
    public async Task<bool> StartCompoundDebuggingAsync(
        LaunchCompoundConfiguration compound,
        Func<string, CancellationToken, Task<bool>>? preLaunchTaskRunner = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(compound);
        ct.ThrowIfCancellationRequested();
        EnsureDebugServiceInitialized();

        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return false;

        if (!IsWorkspaceTrusted)
        {
            var untrustedMessage = L("debug.compoundUntrusted");
            RunDebugUiMutation(() =>
            {
                debugFeedbackMessage.Value = untrustedMessage;
                AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, untrustedMessage);
            });
            return false;
        }

        if (GetActiveDebugSession() is not null)
            await StopDebugAsync(ct).ConfigureAwait(false);

        var configs = debugLaunchConfigs.Peek();
        if (configs.Count == 0)
            configs = await ReloadLaunchConfigurationsAsync(ct).ConfigureAwait(false);

        var workspaceRoot = ResolveDebugWorkspaceFolder();
        var workspaceRoots = ResolveDebugWorkspaceRoots();
        var effectivePreLaunch = preLaunchTaskRunner ?? DefaultPreLaunchTaskRunner;
        var effectivePostDebug = DefaultPostDebugTaskRunner;

        await SaveDirtyEditorsBeforeDebugStartIfEnabledAsync(ct).ConfigureAwait(false);

        var manager = EnsureDebugSessionManager();
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        await InvokeDebugOnUiAsync(() =>
        {
            debugFeedbackMessage.Value = null;
            debugActiveConfigDisplayName.Value = compound.Name;
            debugSessionState.Value = Core.Debug.DebugSessionState.Initializing;
            ClearPauseVisualStateOnUi();
            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Console, L("debug.compoundStarting", compound.Name, compound.Configurations.Count.ToString(CultureInfo.InvariantCulture)));
        }, ct).ConfigureAwait(false);

        IReadOnlyList<DebugSession> started;
        try
        {
            started = await manager.StartCompoundAsync(
                compound,
                configs,
                memberCfg =>
                {
                    var spec = ResolveDebugAdapterSpec(memberCfg);
                    debugRoutingTransport?.SetPendingCustomTransport(spec?.CustomTransport);
                    return new DebugSessionStartOptions
                    {
                        Configuration = memberCfg,
                        Adapter = spec?.ToDescriptor(),
                        IsWorkspaceTrusted = IsWorkspaceTrusted,
                        WorkspaceRoot = workspaceRoot,
                        WorkspaceRoots = workspaceRoots,
                        RunPreLaunchTaskAsync = effectivePreLaunch,
                        RunPostDebugTaskAsync = effectivePostDebug,
                    };
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ResetAfterFailedDebugStartAsync(L("debug.compoundStartCancelled"), capturedWorkspaceId, capturedEpoch).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.compound_start_failed", ex, WindowId.Value, capturedEpoch);
            await ResetAfterFailedDebugStartAsync(L("debug.compoundStartFailed", ex.Message), capturedWorkspaceId, capturedEpoch).ConfigureAwait(false);
            return false;
        }
        finally
        {
            debugRoutingTransport?.SetPendingCustomTransport(null);
        }

        if (started.Count == 0)
            return false;

        if (Volatile.Read(ref debugServiceDetached) != 0 || !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
        {
            for (int i = 0; i < started.Count; i++)
                await manager.StopSessionAsync(started[i].Id).ConfigureAwait(false);
            return false;
        }

        lock (debugSync)
        {
            activeCompoundDebugSessions.Clear();
            activeCompoundDebugSessions.AddRange(started);
            lastStartedLaunchConfig = started[0].Configuration;
        }

        var primary = started[0];
        AttachActiveDebugSession(primary, capturedWorkspaceId, capturedEpoch);

        var currentState = primary.State;
        await InvokeDebugOnUiAsync(() =>
        {
            if (!IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            debugSessionState.Value = currentState;
            ReplayEarlySessionOutputsOnUi(primary);
            SyncAllEditorsDebugDecorationsOnUi();
        }, ct).ConfigureAwait(false);

        if (primary.IsPaused && primary.CurrentStoppedEvent is { } earlyStop)
            SchedulePauseStateFetch(primary, earlyStop, capturedWorkspaceId, capturedEpoch);

        return true;
    }

    /// <summary>
    /// Restarts the active debug session via <see cref="DebugSessionManager.RestartSessionAsync"/>
    /// (using native DAP <c>restart</c> when advertised or clean stop+relaunch with the exact same configuration).
    /// </summary>
    public async Task<bool> RestartDebugSessionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDebugServiceInitialized();

        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return false;

        if (!IsWorkspaceTrusted)
            return false;

        DebugSession? session;
        DebugSessionManager? manager;
        LaunchConfiguration? fallbackConfig;
        lock (debugSync)
        {
            session = activeDebugSession;
            manager = debugSessionManager;
            fallbackConfig = lastStartedLaunchConfig;
        }

        if (session is null || manager is null)
            return fallbackConfig is not null && await StartDebuggingAsync(fallbackConfig, ct: ct).ConfigureAwait(false);

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        var configName = session.Configuration.Name;

        // Re-seed custom transport if a custom adapter spec was supplied by resolver.
        var adapterSpec = ResolveDebugAdapterSpec(session.Configuration);
        debugRoutingTransport?.SetPendingCustomTransport(adapterSpec?.CustomTransport);

        await InvokeDebugOnUiAsync(() =>
        {
            debugFeedbackMessage.Value = null;
            debugActiveConfigDisplayName.Value = configName;
            debugSessionState.Value = Core.Debug.DebugSessionState.Initializing;
            ClearPauseVisualStateOnUi();
            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Console, L("debug.restarting", configName));
        }, ct).ConfigureAwait(false);

        DebugSession restarted;
        try
        {
            restarted = await manager.RestartSessionAsync(session.Id, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.restart_failed", ex, WindowId.Value, capturedEpoch);
            await ResetAfterFailedDebugStartAsync(L("debug.restartFailed", ex.Message), capturedWorkspaceId, capturedEpoch).ConfigureAwait(false);
            return false;
        }
        finally
        {
            debugRoutingTransport?.SetPendingCustomTransport(null);
        }

        if (Volatile.Read(ref debugServiceDetached) != 0 || !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
        {
            await manager.StopSessionAsync(restarted.Id).ConfigureAwait(false);
            return false;
        }

        if (!ReferenceEquals(restarted, session))
        {
            DetachActiveDebugSession(session);
            AttachActiveDebugSession(restarted, capturedWorkspaceId, capturedEpoch);
        }

        var nextState = restarted.State;
        await InvokeDebugOnUiAsync(() =>
        {
            if (!IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            debugSessionState.Value = nextState;
            debugActiveConfigDisplayName.Value = restarted.Configuration.Name;
            debugCapabilitiesRevision.Value = debugCapabilitiesRevision.Peek() + 1;
            ReplayEarlySessionOutputsOnUi(restarted);
            SyncAllEditorsDebugDecorationsOnUi();
        }, ct).ConfigureAwait(false);

        if (restarted.IsPaused && restarted.CurrentStoppedEvent is { } earlyStop)
            SchedulePauseStateFetch(restarted, earlyStop, capturedWorkspaceId, capturedEpoch);

        return true;
    }

    public async Task StopDebugAsync(CancellationToken ct = default)
    {
        DebugSession? session;
        DebugSession[] compoundSnapshot;
        DebugSessionManager? manager;
        lock (debugSync)
        {
            session = activeDebugSession;
            compoundSnapshot = activeCompoundDebugSessions.Count == 0 ? [] : activeCompoundDebugSessions.ToArray();
            activeCompoundDebugSessions.Clear();
            manager = debugSessionManager;
        }

        if (session is null && compoundSnapshot.Length == 0)
        {
            await InvokeDebugOnUiAsync(() =>
            {
                debugSessionState.Value = Core.Debug.DebugSessionState.Disconnected;
                debugActiveConfigDisplayName.Value = null;
                ClearPauseVisualStateOnUi();
            }, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            if (compoundSnapshot.Length > 0 && manager is not null)
            {
                for (int i = 0; i < compoundSnapshot.Length; i++)
                {
                    await manager.StopSessionAsync(compoundSnapshot[i].Id, cancellationToken: ct).ConfigureAwait(false);
                    await compoundSnapshot[i].WaitForCompletionAsync(ct).ConfigureAwait(false);
                }
            }
            else if (session is not null)
            {
                if (manager is not null)
                    await manager.StopSessionAsync(session.Id, cancellationToken: ct).ConfigureAwait(false);
                await session.WaitForCompletionAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.stop_failed", ex, WindowId.Value, WorkspaceEpoch);
        }
        finally
        {
            if (session is not null)
                DetachActiveDebugSession(session);
            await InvokeDebugOnUiAsync(() =>
            {
                debugSessionState.Value = session?.State ?? Core.Debug.DebugSessionState.Disconnected;
                debugActiveConfigDisplayName.Value = null;
                debugActiveThreads.Value = Array.Empty<DapThread>();
                ClearPauseVisualStateOnUi();
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Selects a stack frame in the paused debug session, fetches its scopes/variables and watch evaluations,
    /// navigates/opens the frame's source file, and updates <see cref="CodeEditorDebugFrameMarker"/> on all split views.
    /// </summary>
    public async Task<bool> SelectDebugStackFrameAsync(int frameId, CancellationToken ct = default)
    {
        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused)
            return false;

        var pauseGen = session.ActivePauseGeneration;
        if (pauseGen <= 0)
            return false;

        var frames = debugActiveStackFrames.Peek();
        int frameIndex = -1;
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].Id == frameId)
            {
                frameIndex = i;
                break;
            }
        }

        if (frameIndex < 0)
            return false;

        var frame = frames[frameIndex];
        bool isTopFrame = frameIndex == 0;
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        session.SelectActiveFrame(frameId);

        var scopesResult = await session.GetScopesAsync(frameId, expectedPauseGeneration: pauseGen, ct)
            .ConfigureAwait(false);
        if (scopesResult.IsStale || scopesResult.Value is null)
            return false;

        var scopes = scopesResult.Value;
        var varsByRef = new Dictionary<int, IReadOnlyList<DapVariable>>();
        for (int i = 0; i < scopes.Count; i++)
        {
            var scope = scopes[i];
            if (scope.VariablesReference <= 0 || scope.Expensive)
                continue;

            var varsResult = await session.GetVariablesAsync(scope.VariablesReference, expectedPauseGeneration: pauseGen, cancellationToken: ct)
                .ConfigureAwait(false);
            if (varsResult.IsStale)
                return false;
            if (varsResult.Value is not null)
                varsByRef[scope.VariablesReference] = varsResult.Value;
        }

        var watches = await EvaluateWatchesCoreAsync(session, frameId, pauseGen, ct).ConfigureAwait(false);
        if (!session.IsPaused || session.ActivePauseGeneration != pauseGen || !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
            return false;

        var sourcePath = frame.Source?.Path;
        var lineNumber = frame.Line >= 1 ? frame.Line : (int?)null;
        var inlineValues = await CollectInlineValuesForPausedFrameAsync(
            session,
            sourcePath,
            lineNumber,
            frameId,
            pauseGen,
            ct).ConfigureAwait(false);
        if (!session.IsPaused || session.ActivePauseGeneration != pauseGen || !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
            return false;

        bool hadOpenTabForSource = false;
        await InvokeDebugOnUiAsync(() =>
        {
            if (!ReferenceEquals(GetActiveDebugSession(), session) ||
                !session.IsPaused ||
                session.ActivePauseGeneration != pauseGen ||
                !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
            {
                return;
            }

            debugSelectedFrameId.Value = frameId;
            debugActiveScopes.Value = scopes;
            debugExpandedVariables.Value = new ReadOnlyDictionary<int, IReadOnlyList<DapVariable>>(varsByRef);
            debugExpandedVariableRefs.Value = new HashSet<int>();
            debugEditingVariable.Value = null;
            if (watches is not null)
                debugWatchValues.Value = watches;
            debugActivePausedSourcePath.Value = sourcePath;
            debugActivePausedLineNumber.Value = lineNumber;
            debugIsTopFrameSelected.Value = isTopFrame;
            SyncAllEditorsDebugDecorationsOnUi();
            if (inlineValues is not null)
                SetDebugInlineValuesOnUi(inlineValues);
            if (!string.IsNullOrWhiteSpace(sourcePath))
                hadOpenTabForSource = HasAttachedEditorTabForSourcePathOnUi(sourcePath);
        }, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath) && lineNumber is >= 1)
        {
            await NavigateToDebugSourceLocationAsync(
                sourcePath,
                lineNumber.Value,
                Math.Max(1, frame.Column),
                selectionSource: "debug.stackFrame",
                preserveVisibleSplits: false,
                ct).ConfigureAwait(false);

            await InvokeDebugOnUiAsync(() =>
            {
                SyncAllEditorsDebugDecorationsOnUi();
                if (!hadOpenTabForSource && debugInlineValues.Peek().Count > 0)
                    RefreshOpenTabsInlayHintsForDebugInlineValuesOnUi(null, debugInlineValues.Peek(), refreshAllOpenTabs: false);
            }, ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Evaluates an expression in the current debug frame context and records both input and result/error
    /// into <see cref="DebugConsoleEntries"/>.
    /// </summary>
    public async Task<DapEvaluateResult?> EvaluateDebugExpressionAsync(string expression, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return null;

        EnsureDebugServiceInitialized();
        var trimmed = expression.Trim();

        await InvokeDebugOnUiAsync(() =>
            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Input, trimmed), ct).ConfigureAwait(false);

        var session = GetActiveDebugSession();
        if (session is null || !IsDebugSessionActive)
        {
            await InvokeDebugOnUiAsync(() =>
                AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, L("debug.evalNoSession")), ct).ConfigureAwait(false);
            return null;
        }

        int? frameId = debugSelectedFrameId.Peek() ?? session.ActiveFrameId;
        try
        {
            var evalResult = await session.EvaluateAsync(trimmed, frameId: frameId, context: "repl", cancellationToken: ct)
                .ConfigureAwait(false);

            if (evalResult.IsStale || evalResult.Value is null)
            {
                await InvokeDebugOnUiAsync(() =>
                    AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, L("debug.evalStale")), ct).ConfigureAwait(false);
                return null;
            }

            var value = evalResult.Value;
            await InvokeDebugOnUiAsync(() =>
                AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Result, value.Result, typeName: value.Type), ct).ConfigureAwait(false);
            return value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await InvokeDebugOnUiAsync(() =>
                AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, ex.Message), ct).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// Expands a structured DAP variable container (<paramref name="variablesReference"/> &gt; 0) within the current
    /// pause generation and merges its child variables into reactive UI state.
    /// </summary>
    public async Task<IReadOnlyList<DapVariable>> ExpandDebugVariablesAsync(int variablesReference, CancellationToken ct = default)
    {
        if (variablesReference <= 0)
            return [];

        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused)
            return [];

        var pauseGen = session.ActivePauseGeneration;
        if (pauseGen <= 0)
            return [];

        try
        {
            var result = await session.GetVariablesAsync(variablesReference, expectedPauseGeneration: pauseGen, cancellationToken: ct)
                .ConfigureAwait(false);
            if (result.IsStale || result.Value is null)
                return [];

            var children = result.Value;
            await InvokeDebugOnUiAsync(() =>
            {
                if (!ReferenceEquals(GetActiveDebugSession(), session) ||
                    !session.IsPaused ||
                    session.ActivePauseGeneration != pauseGen)
                {
                    return;
                }

                var nextDict = new Dictionary<int, IReadOnlyList<DapVariable>>(debugExpandedVariables.Peek())
                {
                    [variablesReference] = children,
                };
                debugExpandedVariables.Value = new ReadOnlyDictionary<int, IReadOnlyList<DapVariable>>(nextDict);

                var nextExpanded = new HashSet<int>(debugExpandedVariableRefs.Peek()) { variablesReference };
                debugExpandedVariableRefs.Value = nextExpanded;
            }, ct).ConfigureAwait(false);

            return children;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.expand_variables_failed", ex, WindowId.Value, WorkspaceEpoch);
            return [];
        }
    }

    public void AddDebugWatchExpression(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return;

        EnsureDebugServiceInitialized();
        var trimmed = expression.Trim();

        RunDebugUiMutation(() =>
        {
            var currentList = debugWatchExpressions.Peek();
            if (currentList.Any(e => string.Equals(e, trimmed, StringComparison.Ordinal)))
                return;

            var nextExprs = new List<string>(currentList.Count + 1);
            nextExprs.AddRange(currentList);
            nextExprs.Add(trimmed);
            debugWatchExpressions.Value = nextExprs.ToArray();

            var nextValues = new List<DebugWatchEntry>(debugWatchValues.Peek().Count + 1);
            nextValues.AddRange(debugWatchValues.Peek());
            nextValues.Add(new DebugWatchEntry(trimmed, Value: null, ErrorMessage: IsDebugSessionActive ? null : L("debug.notRunning"), IsEvaluating: IsDebugSessionActive));
            debugWatchValues.Value = nextValues.ToArray();
        });

        ScheduleWatchRefresh();
    }

    public void RemoveDebugWatchExpression(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return;

        var trimmed = expression.Trim();
        RunDebugUiMutation(() =>
        {
            var currentList = debugWatchExpressions.Peek();
            var nextExprs = currentList.Where(e => !string.Equals(e, trimmed, StringComparison.Ordinal)).ToArray();
            if (nextExprs.Length == currentList.Count)
                return;

            debugWatchExpressions.Value = nextExprs;
            debugWatchValues.Value = debugWatchValues.Peek()
                .Where(w => !string.Equals(w.Expression, trimmed, StringComparison.Ordinal))
                .ToArray();
        });
    }

    public void ClearDebugConsole() => RunDebugUiMutation(() =>
    {
        if (debugConsoleLines.Peek().Count > 0)
            debugConsoleLines.Value = Array.Empty<DebugConsoleEntry>();
    });

    /// <summary>
    /// Safely evaluates a hovered expression while the debug session is paused:
    /// 1) DAP <c>evaluate</c> with <c>context: "hover"</c>,
    /// 2) fallback to DAP <c>evaluate</c> with <c>context: "watch"</c> (bounded 700ms timeout) when an adapter
    ///    like <c>netcoredbg</c> rejects <c>"hover"</c> on a valid local/member expression,
    /// 3) fallback to cached paused-frame scope variables (<see cref="LookupCachedDebugVariable"/>).
    /// Never throws; returns <see langword="null"/> when not paused or when the expression cannot be evaluated.
    /// </summary>
    public async Task<DapEvaluateResult?> EvaluateDebugHoverAsync(
        string expression,
        int? frameId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return null;

        var trimmed = expression.Trim();
        DebugSession? session;
        DebugSessionManager? manager;
        lock (debugSync)
        {
            session = activeDebugSession;
            manager = debugSessionManager;
        }

        if (session is null || !session.IsPaused)
            return null;

        var pauseGen = session.ActivePauseGeneration;
        var effectiveFrameId = frameId ?? debugSelectedFrameId.Peek() ?? session.ActiveFrameId;

        // 1. Standard DAP hover evaluation.
        try
        {
            var hoverRes = manager is not null
                ? await manager.EvaluateHoverAsync(session.Id, trimmed, effectiveFrameId, ct).ConfigureAwait(false)
                : await session.EvaluateHoverAsync(trimmed, effectiveFrameId, ct).ConfigureAwait(false);
            if (hoverRes is not null &&
                (!string.IsNullOrWhiteSpace(hoverRes.Result) || hoverRes.VariablesReference > 0))
            {
                return hoverRes;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        // 2. Bounded "watch" retry for adapters (e.g. netcoredbg) that reject context:"hover" on valid locals/chains.
        if (session.IsPaused &&
            pauseGen > 0 &&
            session.ActivePauseGeneration == pauseGen &&
            IsSafeDebugHoverWatchExpression(trimmed))
        {
            try
            {
                using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                watchCts.CancelAfter(700);
                var watchRes = await session.EvaluateAsync(
                    trimmed,
                    frameId: effectiveFrameId,
                    context: "watch",
                    expectedPauseGeneration: pauseGen,
                    cancellationToken: watchCts.Token).ConfigureAwait(false);
                if (!watchRes.IsStale &&
                    watchRes.Value is { } watchVal &&
                    (!string.IsNullOrWhiteSpace(watchVal.Result) || watchVal.VariablesReference > 0))
                {
                    return watchVal;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        // 3. Instant fallback to cached active-frame variables (Locals / Arguments / Globals / nested expanded fields).
        return LookupCachedDebugVariable(trimmed);
    }

    /// <summary>
    /// Synchronously resolves a simple variable identifier or cached dotted member chain against the
    /// currently paused frame's cached scopes and expanded variables. Never throws.
    /// </summary>
    internal DapEvaluateResult? LookupCachedDebugVariable(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return null;

        DebugSession? session;
        lock (debugSync)
            session = activeDebugSession;

        if (session is null || !session.IsPaused)
            return null;

        var trimmed = expression.Trim();
        var segments = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0 || segments.Length > 6)
            return null;

        IReadOnlyList<DapScope> scopes;
        IReadOnlyDictionary<int, IReadOnlyList<DapVariable>> expanded;
        try
        {
            scopes = debugActiveScopes.Peek();
            if (scopes.Count == 0)
                scopes = session.ActiveScopes;
            expanded = debugExpandedVariables.Peek();
        }
        catch
        {
            return null;
        }

        if (scopes.Count == 0)
            return null;

        DapVariable? current = null;
        for (int s = 0; s < scopes.Count; s++)
        {
            var scopeRef = scopes[s].VariablesReference;
            if (scopeRef <= 0)
                continue;

            var scopeVars = ResolveCachedVariablesForHover(scopeRef, expanded, session);
            for (int i = 0; i < scopeVars.Count; i++)
            {
                if (string.Equals(scopeVars[i].Name, segments[0], StringComparison.Ordinal))
                {
                    current = scopeVars[i];
                    break;
                }
            }

            if (current is not null)
                break;
        }

        if (current is null)
            return null;

        for (int segIdx = 1; segIdx < segments.Length; segIdx++)
        {
            if (current.VariablesReference <= 0)
                return null;

            var children = ResolveCachedVariablesForHover(current.VariablesReference, expanded, session);
            DapVariable? next = null;
            for (int i = 0; i < children.Count; i++)
            {
                if (string.Equals(children[i].Name, segments[segIdx], StringComparison.Ordinal))
                {
                    next = children[i];
                    break;
                }
            }

            if (next is null)
                return null;
            current = next;
        }

        return new DapEvaluateResult(
            Result: current.Value,
            Type: current.Type,
            VariablesReference: current.VariablesReference,
            NamedVariables: current.NamedVariables,
            IndexedVariables: current.IndexedVariables);
    }

    /// <summary>
    /// Fetches up to 10 child variables of an evaluated debug hover object under a bounded 600ms timeout.
    /// Never throws; returns an empty list on timeout, cancellation, stale pause generation, or adapter error.
    /// </summary>
    internal async Task<IReadOnlyList<DapVariable>> GetDebugVariablesForHoverAsync(
        int variablesReference,
        CancellationToken ct = default)
    {
        const int maxHoverVariables = 10;
        if (variablesReference <= 0 || ct.IsCancellationRequested)
            return [];

        DebugSession? session;
        lock (debugSync)
            session = activeDebugSession;

        if (session is null || !session.IsPaused)
            return [];

        var pauseGen = session.ActivePauseGeneration;
        if (pauseGen <= 0)
            return [];

        try
        {
            var cached = ResolveCachedVariablesForHover(variablesReference, debugExpandedVariables.Peek(), session);
            if (cached.Count > 0)
                return LimitHoverVariables(cached, maxHoverVariables);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(600);
            var varsRes = await session.GetVariablesAsync(
                variablesReference,
                expectedPauseGeneration: pauseGen,
                cancellationToken: timeoutCts.Token).ConfigureAwait(false);
            if (varsRes.IsStale || varsRes.Value is null || varsRes.Value.Count == 0)
                return [];

            return LimitHoverVariables(varsRes.Value, maxHoverVariables);
        }
        catch
        {
            return [];
        }
    }

    private static IReadOnlyList<DapVariable> ResolveCachedVariablesForHover(
        int variablesReference,
        IReadOnlyDictionary<int, IReadOnlyList<DapVariable>> expanded,
        DebugSession session)
    {
        if (expanded.TryGetValue(variablesReference, out var uiCached) && uiCached.Count > 0)
            return uiCached;

        var sessionCached = session.GetCachedVariables(variablesReference);
        return sessionCached.Count > 0 ? sessionCached : [];
    }

    private static IReadOnlyList<DapVariable> LimitHoverVariables(IReadOnlyList<DapVariable> vars, int limit)
    {
        if (vars.Count <= limit)
            return vars;

        var slice = new DapVariable[limit];
        for (int i = 0; i < limit; i++)
            slice[i] = vars[i];
        return slice;
    }

    private static bool IsSafeDebugHoverWatchExpression(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression) || expression.Length > 256)
            return false;

        if (expression.IndexOfAny(['\0', '\r', '\n', ';', '(', ')', '=']) >= 0)
            return false;

        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '$' or '@'))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Mutates a live variable inside the currently paused frame via <see cref="DebugSessionManager.SetVariableAsync"/>
    /// and immediately refreshes the Variables tree, Watch expressions, and inline variable values.
    /// </summary>
    public async Task<DapSetVariableResult?> SetDebugVariableValueAsync(
        int variablesReference,
        string name,
        string newValue,
        CancellationToken ct = default)
    {
        if (variablesReference <= 0 || string.IsNullOrWhiteSpace(name))
            return null;

        DebugSession? session;
        DebugSessionManager? manager;
        lock (debugSync)
        {
            session = activeDebugSession;
            manager = debugSessionManager;
        }

        if (session is null || !session.IsPaused)
            return null;

        var pauseGen = session.ActivePauseGeneration;
        if (pauseGen <= 0)
            return null;

        try
        {
            var result = manager is not null
                ? await manager.SetVariableAsync(session.Id, variablesReference, name.Trim(), newValue ?? string.Empty, ct).ConfigureAwait(false)
                : await session.SetVariableAsync(variablesReference, name.Trim(), newValue ?? string.Empty, ct).ConfigureAwait(false);

            // Re-fetch container variables to guarantee full freshness alongside Watch & Inline Values.
            IReadOnlyList<DapVariable> refreshedVars = session.GetCachedVariables(variablesReference);
            var varsRes = await session.GetVariablesAsync(
                variablesReference,
                expectedPauseGeneration: pauseGen,
                cancellationToken: ct).ConfigureAwait(false);
            if (!varsRes.IsStale && varsRes.Value is not null)
                refreshedVars = varsRes.Value;

            var frameId = debugSelectedFrameId.Peek() ?? session.ActiveFrameId;
            var watches = await EvaluateWatchesCoreAsync(session, frameId, pauseGen, ct).ConfigureAwait(false);
            IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>? inlineValues = null;
            if (frameId is { } fid)
            {
                inlineValues = await CollectInlineValuesForPausedFrameAsync(
                    session,
                    debugActivePausedSourcePath.Peek(),
                    debugActivePausedLineNumber.Peek(),
                    fid,
                    pauseGen,
                    ct).ConfigureAwait(false);
            }

            await InvokeDebugOnUiAsync(() =>
            {
                if (!ReferenceEquals(GetActiveDebugSession(), session) ||
                    !session.IsPaused ||
                    session.ActivePauseGeneration != pauseGen)
                {
                    return;
                }

                var nextVars = new Dictionary<int, IReadOnlyList<DapVariable>>(debugExpandedVariables.Peek())
                {
                    [variablesReference] = refreshedVars,
                };
                debugExpandedVariables.Value = new ReadOnlyDictionary<int, IReadOnlyList<DapVariable>>(nextVars);
                debugEditingVariable.Value = null;
                debugEditVariableInput.Value = string.Empty;
                if (watches is not null)
                    debugWatchValues.Value = watches;
                if (inlineValues is not null)
                    SetDebugInlineValuesOnUi(inlineValues);
            }, ct).ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.set_variable_failed", ex, WindowId.Value, WorkspaceEpoch);
            RecordDebugRuntimeError(L("debug.setVariableFailed", name, ex.Message));
            return null;
        }
    }

    /// <summary>
    /// Queries Debug Console REPL completions via <see cref="DebugSessionManager.GetCompletionsAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<DapCompletionItem>> GetDebugConsoleCompletionsAsync(
        string text,
        int? column = null,
        CancellationToken ct = default)
    {
        if (text is null)
            return [];

        DebugSession? session;
        DebugSessionManager? manager;
        lock (debugSync)
        {
            session = activeDebugSession;
            manager = debugSessionManager;
        }

        if (session is null || !IsDebugSessionActive)
            return [];

        var effectiveColumn = Math.Max(1, column ?? (text.Length + 1));
        var frameId = debugSelectedFrameId.Peek() ?? session.ActiveFrameId;
        try
        {
            return manager is not null
                ? await manager.GetCompletionsAsync(session.Id, text, effectiveColumn, frameId, ct).ConfigureAwait(false)
                : await session.GetCompletionsAsync(text, effectiveColumn, frameId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Requests DAP REPL completions for the current Debug Console input text and applies the top match.
    /// </summary>
    public async Task<string?> CompleteDebugConsoleInputAsync(CancellationToken ct = default)
    {
        var currentText = debugConsoleInputText.Peek();
        if (string.IsNullOrWhiteSpace(currentText))
            return null;

        var items = await GetDebugConsoleCompletionsAsync(currentText, currentText.Length + 1, ct).ConfigureAwait(false);
        if (items.Count == 0)
            return null;

        var trailingToken = ExtractTrailingIdentifierToken(currentText, out int tokenStart);
        DapCompletionItem? chosen = null;
        if (!string.IsNullOrEmpty(trailingToken))
        {
            for (int i = 0; i < items.Count; i++)
            {
                var candidate = items[i].Text ?? items[i].Label;
                if (candidate.StartsWith(trailingToken, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = items[i];
                    break;
                }
            }
        }
        chosen ??= items[0];

        var replacement = !string.IsNullOrEmpty(chosen.Text) ? chosen.Text : chosen.Label;
        if (string.IsNullOrEmpty(replacement))
            return null;

        string completed;
        if (chosen.Start is >= 1 && chosen.Length is >= 0)
        {
            int startIdx = Math.Clamp(chosen.Start.Value - 1, 0, currentText.Length);
            int replaceLen = Math.Clamp(chosen.Length.Value, 0, currentText.Length - startIdx);
            completed = string.Concat(currentText.AsSpan(0, startIdx), replacement, currentText.AsSpan(startIdx + replaceLen));
        }
        else
        {
            completed = string.Concat(currentText.AsSpan(0, tokenStart), replacement);
        }

        await InvokeDebugOnUiAsync(() =>
        {
            if (string.Equals(debugConsoleInputText.Peek(), currentText, StringComparison.Ordinal))
                debugConsoleInputText.Value = completed;
        }, ct).ConfigureAwait(false);

        return completed;
    }

    /// <summary>
    /// Updates condition, hit-count condition, logpoint message, and/or enabled state on an existing breakpoint
    /// via <see cref="BreakpointStore.SetBreakpointDetails"/> (syncing live to active sessions and persisting).
    /// </summary>
    public WorkspaceBreakpoint? SetDebugBreakpointDetailsOnUi(
        string filePath,
        int line,
        string? condition,
        string? hitCondition,
        string? logMessage,
        bool? enabled = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (line < 1)
            throw new ArgumentOutOfRangeException(nameof(line), line, "Line number must be >= 1.");

        EnsureDebugServiceInitialized();
        var updated = breakpointStore.SetBreakpointDetails(filePath, line, condition, hitCondition, logMessage, enabled);
        if (updated is not null)
        {
            RunDebugUiMutation(() =>
            {
                debugEditingBreakpointId.Value = null;
                debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
                SyncAllEditorsDebugDecorationsOnUi();
            });
        }

        return updated;
    }

    /// <summary>
    /// Enables or disables a DAP exception breakpoint filter ID (e.g., <c>raised</c>, <c>uncaught</c>),
    /// live-syncing to active debug sessions via <c>setExceptionBreakpoints</c> and persisting to the workspace store.
    /// </summary>
    public bool SetDebugExceptionFilterEnabledOnUi(string filterId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        EnsureDebugServiceInitialized();

        var changed = breakpointStore.SetExceptionFilterEnabled(filterId, enabled);
        RunDebugUiMutation(() =>
        {
            debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
        });

        // Proactively call SetExceptionBreakpointsAsync on active session when invoked directly.
        DebugSession? session;
        DebugSessionManager? manager;
        lock (debugSync)
        {
            session = activeDebugSession;
            manager = debugSessionManager;
        }

        if (changed && session is not null && manager is not null && IsDebugSessionActive)
        {
            var filters = breakpointStore.GetEnabledExceptionFilters();
            TrackDebugAction("debug.sync_exception_filters", SyncExceptionFiltersSafeAsync(manager, session.Id, filters));
        }

        return changed;
    }

    /// <summary>
    /// Enables or disables all breakpoints in the workspace <see cref="BreakpointStore"/>.
    /// </summary>
    public void SetAllDebugBreakpointsEnabledOnUi(bool enabled)
    {
        EnsureDebugServiceInitialized();
        var affected = breakpointStore.SetAllBreakpointsEnabled(enabled);
        if (affected.Count > 0)
        {
            RunDebugUiMutation(() =>
            {
                debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
                SyncAllEditorsDebugDecorationsOnUi();
            });
        }
    }

    /// <summary>
    /// Computes the profile-scoped atomic persistence path <c>&lt;ProfileDirectory&gt;/breakpoints/&lt;workspaceHash&gt;.json</c>.
    /// </summary>
    public string? GetWorkspaceBreakpointsPersistencePath()
    {
        var profileDir = ProfileDirectory;
        var workspaceDir = ResolveDebugWorkspaceFolder();
        if (string.IsNullOrWhiteSpace(profileDir) || string.IsNullOrWhiteSpace(workspaceDir))
            return null;

        var canonicalRoot = BreakpointStore.NormalizeSourceKey(workspaceDir);
        var hashKey = OperatingSystem.IsLinux() ? canonicalRoot : canonicalRoot.ToLowerInvariant();
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(hashKey));
        var workspaceHash = Convert.ToHexString(hashBytes[..12]).ToLowerInvariant();
        return Path.Combine(profileDir, "breakpoints", $"{workspaceHash}.json");
    }

    public async Task SaveWorkspaceBreakpointsAsync(CancellationToken ct = default)
    {
        var path = GetWorkspaceBreakpointsPersistencePath();
        if (string.IsNullOrWhiteSpace(path))
            return;

        await breakpointPersistenceLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await breakpointStore.SaveToFileAsync(path, ct).ConfigureAwait(false);
        }
        finally
        {
            breakpointPersistenceLock.Release();
        }
    }

    public async Task<bool> LoadWorkspaceBreakpointsAsync(CancellationToken ct = default)
    {
        var path = GetWorkspaceBreakpointsPersistencePath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        await breakpointPersistenceLock.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref suppressBreakpointAutoSave);
        try
        {
            return await breakpointStore.LoadFromFileAsync(path, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref suppressBreakpointAutoSave);
            breakpointPersistenceLock.Release();
        }
    }

    // ---- Exact Wave 8 shell wiring hooks (internal) ----

    internal int DebugBreakpointCount
    {
        get
        {
            int total = 0;
            foreach (var list in breakpointStore.GetAllBreakpoints().Values)
                total += list.Count;
            return total;
        }
    }

    internal void InitializeDebugService()
    {
        if (Interlocked.Exchange(ref debugServiceInitialized, 1) != 0)
            return;

        lock (debugSync)
        {
            debugServiceCts ??= new CancellationTokenSource();
        }

        breakpointStore.BreakpointsChanged += OnBreakpointStoreUpdatedForUi;
        breakpointStore.VerificationChanged += OnBreakpointStoreUpdatedForUi;
        breakpointStore.ExceptionFiltersChanged += OnExceptionFiltersUpdatedForUi;

        WindowScope.RegisterCleanup(DetachDebugServiceOnTeardown, "debug_service_detach");
        WindowScope.RegisterAsyncDisposable(new DebugServiceTeardownDisposable(this), "debug_service_async");

        if (uiDispatcher.IsAlive && WindowScope.IsActive)
        {
            var epoch = WorkspaceEpoch;
            DispatchBackgroundUiWork(
                DebugDiagnosticCategory,
                "debug.initial_launch_json_load",
                _ => ReloadLaunchConfigurationsSafeBackgroundAsync(epoch),
                epoch: epoch);
            DispatchBackgroundUiWork(
                DebugDiagnosticCategory,
                "debug.initial_breakpoints_load",
                _ => LoadWorkspaceBreakpointsSafeBackgroundAsync(epoch),
                epoch: epoch);
        }
    }

    internal void DetachDebugServiceOnTeardown()
    {
        if (Interlocked.Exchange(ref debugServiceDetached, 1) != 0)
            return;

        breakpointStore.BreakpointsChanged -= OnBreakpointStoreUpdatedForUi;
        breakpointStore.VerificationChanged -= OnBreakpointStoreUpdatedForUi;
        breakpointStore.ExceptionFiltersChanged -= OnExceptionFiltersUpdatedForUi;

        CancellationTokenSource? ctsToDispose;
        DebugSession? sessionToDetach;
        lock (debugSync)
        {
            ctsToDispose = debugServiceCts;
            debugServiceCts = null;
            sessionToDetach = activeDebugSession;
            activeDebugSession = null;
        }

        if (sessionToDetach is not null)
            UnsubscribeDebugSessionEvents(sessionToDetach);

        if (ctsToDispose is not null)
        {
            try { ctsToDispose.Cancel(); } catch { }
            try { ctsToDispose.Dispose(); } catch { }
        }

        // Kick off idempotent off-UI async teardown of DebugSessionManager and any active adapter process.
        _ = EnsureDebugManagerDisposedAsync();

        if (uiDispatcher.CheckAccess())
        {
            ClearPauseVisualStateOnUi();
        }
    }

    internal void OnDebugWorkspaceChanged()
    {
        if (Volatile.Read(ref debugServiceDetached) != 0)
            return;

        EnsureDebugServiceInitialized();
        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;
        Interlocked.Increment(ref debugLaunchConfigSequence);

        // Stop any running session belonging to the previous workspace asynchronously.
        if (GetActiveDebugSession() is not null)
        {
            Tasks.Track(
                DebugDiagnosticCategory,
                "debug.workspace_switch_stop",
                StopDebugSafeBackgroundAsync(),
                capturedEpoch);
        }

        RunDebugUiMutation(() =>
        {
            if (!IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            debugLaunchConfigs.Value = Array.Empty<LaunchConfiguration>();
            debugLaunchCompounds.Value = Array.Empty<LaunchCompoundConfiguration>();
            debugLaunchDiagnostics.Value = Array.Empty<LaunchJsonDiagnostic>();
            debugSelectedLaunchConfigName.Value = null;
            debugFeedbackMessage.Value = null;
            debugEditingBreakpointId.Value = null;
            debugEditingVariable.Value = null;
            cachedDetectedLaunchTemplates = null;
            debugTemplatesRevision.Value = debugTemplatesRevision.Peek() + 1;
            ClearPauseVisualStateOnUi();
        });

        if (uiDispatcher.IsAlive && WindowScope.IsActive)
        {
            Tasks.Track(
                DebugDiagnosticCategory,
                "debug.workspace_launch_json_reload",
                ReloadLaunchConfigurationsSafeBackgroundAsync(capturedEpoch),
                capturedEpoch);
            Tasks.Track(
                DebugDiagnosticCategory,
                "debug.workspace_breakpoints_reload",
                LoadWorkspaceBreakpointsSafeBackgroundAsync(capturedEpoch),
                capturedEpoch);
        }
    }

    internal void RenderDebugSidebarOnUi(NodeList heading, NodeList body) =>
        DebugPanel.RenderSidebar(this, heading, body);

    internal Node? RenderFloatingDebugToolbarOnUi() =>
        DebugPanel.RenderFloatingToolbar(this);

    internal Node BuildDebugConsolePanelBodyOnUi() =>
        new DebugConsolePanel(this);

    internal Node? BuildDebugConsoleHeaderActionsOnUi() =>
        new DebugConsoleHeaderActions(this);

    internal Node BuildStatusBarDebugIndicator() =>
        new StatusBarDebugIndicator(this);

    internal void SyncEditorDebugDecorationsOnUi(EditorTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (tab.Session.IsDisposed || tab.View is not { } editor)
            return;

        var filePath = tab.Document.Path;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            editor.SetBreakpointMarkers([]);
            editor.SetDebugFrameMarker(null);
            return;
        }

        var tabKey = BreakpointStore.NormalizeSourceKey(filePath);
        DebugSessionId? activeSessionId = GetActiveDebugSession()?.Id;
        var projections = breakpointStore.GetProjectedBreakpointsForFile(tabKey, activeSessionId);

        if (projections.Count == 0)
        {
            editor.SetBreakpointMarkers([]);
        }
        else
        {
            var markers = new CodeEditorBreakpointMarker[projections.Count];
            for (int i = 0; i < projections.Count; i++)
            {
                var proj = projections[i];
                int line = proj.VerifiedLine is >= 1 ? proj.VerifiedLine.Value : proj.Intent.Line;
                var visualState = ResolveBreakpointVisualState(proj, activeSessionId.HasValue);
                var tooltip = BuildBreakpointTooltip(proj, line);
                markers[i] = new CodeEditorBreakpointMarker(line, visualState, tooltip);
            }
            editor.SetBreakpointMarkers(markers);
        }

        var pausedSourcePath = debugActivePausedSourcePath.Peek();
        var pausedLine = debugActivePausedLineNumber.Peek();
        if (!string.IsNullOrWhiteSpace(pausedSourcePath) &&
            pausedLine is >= 1 &&
            string.Equals(BreakpointStore.NormalizeSourceKey(pausedSourcePath), tabKey, DebugPathComparison))
        {
            editor.SetDebugFrameMarker(new CodeEditorDebugFrameMarker(pausedLine.Value, debugIsTopFrameSelected.Peek()));
        }
        else
        {
            editor.SetDebugFrameMarker(null);
        }
    }

    internal void SyncAllEditorsDebugDecorationsOnUi()
    {
        var allTabs = tabs.Peek();
        for (int i = 0; i < allTabs.Length; i++)
        {
            var tab = allTabs[i];
            if (!tab.Session.IsDisposed && tab.View is not null)
                SyncEditorDebugDecorationsOnUi(tab);
        }
    }

    internal void HandleEditorGutterClickOnUi(EditorTab tab, CodeEditorGutterClickEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(e);

        if (e.Button != PointerButtons.Left || e.LineNumber < 1 || tab.Session.IsDisposed)
            return;

        var filePath = tab.Document.Path;
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        ToggleBreakpoint(filePath, e.LineNumber);
        e.Handled = true;
    }

    // ---- Internal UI interaction helpers used by DebugPanel.cs & DebugConsolePanel.cs ----

    internal DebugSessionId? ActiveDebugSessionId => GetActiveDebugSession()?.Id;

    internal int? LastDebugAdapterProcessId
    {
        get
        {
            lock (debugSync)
                return lastDebugAdapterProcessId;
        }
    }

    internal void SelectLaunchConfigurationNameOnUi(string configName) => RunDebugUiMutation(() =>
    {
        if (!string.Equals(debugSelectedLaunchConfigName.Peek(), configName, StringComparison.Ordinal))
            debugSelectedLaunchConfigName.Value = configName;
    });

    internal void CycleSelectedLaunchConfigurationOnUi() => RunDebugUiMutation(() =>
    {
        var configs = debugLaunchConfigs.Peek();
        var compounds = debugLaunchCompounds.Peek();
        int totalCount = configs.Count + compounds.Count;
        if (totalCount <= 1)
            return;

        var allNames = new List<string>(totalCount);
        for (int i = 0; i < configs.Count; i++)
            allNames.Add(configs[i].Name);
        for (int i = 0; i < compounds.Count; i++)
            allNames.Add(compounds[i].Name);

        var current = debugSelectedLaunchConfigName.Peek();
        int idx = 0;
        for (int i = 0; i < allNames.Count; i++)
        {
            if (string.Equals(allNames[i], current, StringComparison.Ordinal))
            {
                idx = (i + 1) % allNames.Count;
                break;
            }
        }
        debugSelectedLaunchConfigName.Value = allNames[idx];
    });

    internal void BeginEditBreakpointOnUi(WorkspaceBreakpoint bp) => RunDebugUiMutation(() =>
    {
        if (string.Equals(debugEditingBreakpointId.Peek(), bp.Id, StringComparison.Ordinal))
        {
            debugEditingBreakpointId.Value = null;
            return;
        }
        debugEditingBreakpointId.Value = bp.Id;
        debugEditBpCondition.Value = bp.Condition ?? string.Empty;
        debugEditBpHitCondition.Value = bp.HitCondition ?? string.Empty;
        debugEditBpLogMessage.Value = bp.LogMessage ?? string.Empty;
    });

    internal void CancelEditBreakpointOnUi() => RunDebugUiMutation(() =>
    {
        debugEditingBreakpointId.Value = null;
    });

    internal void SetDebugEditBpConditionOnUi(string text) => RunDebugUiMutation(() =>
        debugEditBpCondition.Value = text ?? string.Empty);

    internal void SetDebugEditBpHitConditionOnUi(string text) => RunDebugUiMutation(() =>
        debugEditBpHitCondition.Value = text ?? string.Empty);

    internal void SetDebugEditBpLogMessageOnUi(string text) => RunDebugUiMutation(() =>
        debugEditBpLogMessage.Value = text ?? string.Empty);

    internal void CommitEditBreakpointOnUi(string filePath, int line)
    {
        SetDebugBreakpointDetailsOnUi(
            filePath,
            line,
            debugEditBpCondition.Peek(),
            debugEditBpHitCondition.Peek(),
            debugEditBpLogMessage.Peek());
    }

    internal void BeginEditDebugVariableOnUi(int parentVariablesReference, DapVariable variable) => RunDebugUiMutation(() =>
    {
        if (parentVariablesReference <= 0 || string.IsNullOrWhiteSpace(variable.Name))
            return;
        debugEditingVariable.Value = (parentVariablesReference, variable.Name);
        debugEditVariableInput.Value = variable.Value ?? string.Empty;
    });

    internal void CancelEditDebugVariableOnUi() => RunDebugUiMutation(() =>
    {
        debugEditingVariable.Value = null;
        debugEditVariableInput.Value = string.Empty;
    });

    internal void SetDebugEditVariableInputOnUi(string text) => RunDebugUiMutation(() =>
        debugEditVariableInput.Value = text ?? string.Empty);

    internal void CommitEditDebugVariableFromUi()
    {
        var target = debugEditingVariable.Peek();
        if (target is not { } t)
            return;
        var nextValue = debugEditVariableInput.Peek();
        TrackDebugAction("debug.ui_set_variable", SetDebugVariableValueAsync(t.VariablesReference, t.Name, nextValue));
    }

    internal void TriggerRestartDebugFromUi() => TrackDebugAction("debug.ui_restart", RestartDebugSessionAsync());

    internal void TriggerDebugConsoleAutocompleteFromUi() =>
        TrackDebugAction("debug.ui_console_complete", CompleteDebugConsoleInputAsync());

    internal void OnDebugInlineValuesSettingChangedOnUi()
    {
        if (!IsDebugInlineValuesEnabled)
        {
            RunDebugUiMutation(ClearDebugInlineValuesOnUi);
            return;
        }

        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused)
            return;

        var pauseGen = session.ActivePauseGeneration;
        var frameId = debugSelectedFrameId.Peek() ?? session.ActiveFrameId;
        var sourcePath = debugActivePausedSourcePath.Peek();
        var lineNumber = debugActivePausedLineNumber.Peek();
        if (pauseGen <= 0 || frameId is not { } fid || string.IsNullOrWhiteSpace(sourcePath) || lineNumber is not >= 1)
            return;

        TrackDebugAction("debug.refresh_inline_values", RefreshInlineValuesBackgroundAsync(session, sourcePath, lineNumber.Value, fid, pauseGen));
    }

    internal void ToggleDebugSectionExpandedOnUi(string sectionId) => RunDebugUiMutation(() =>
    {
        switch (sectionId)
        {
            case "variables":
                debugVariablesExpanded.Value = !debugVariablesExpanded.Peek();
                break;
            case "watch":
                debugWatchExpanded.Value = !debugWatchExpanded.Peek();
                break;
            case "callstack":
                debugCallStackExpanded.Value = !debugCallStackExpanded.Peek();
                break;
            case "breakpoints":
                debugBreakpointsExpanded.Value = !debugBreakpointsExpanded.Peek();
                break;
        }
    });

    internal void SetDebugConsoleInputTextOnUi(string text) => RunDebugUiMutation(() =>
    {
        var normalized = text ?? string.Empty;
        if (!string.Equals(debugConsoleInputText.Peek(), normalized, StringComparison.Ordinal))
            debugConsoleInputText.Value = normalized;
    });

    internal void SetDebugWatchInputTextOnUi(string text) => RunDebugUiMutation(() =>
    {
        var normalized = text ?? string.Empty;
        if (!string.Equals(debugWatchInputText.Peek(), normalized, StringComparison.Ordinal))
            debugWatchInputText.Value = normalized;
    });

    internal void ClearDebugFeedbackOnUi() => RunDebugUiMutation(() =>
    {
        if (debugFeedbackMessage.Peek() is not null)
            debugFeedbackMessage.Value = null;
    });

    internal void TriggerStartDebuggingFromUi()
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        if (!IsWorkspaceTrusted)
        {
            var untrustedReason = L("debug.trustReason");
            var untrustedBanner = L("debug.untrustedBlocked");
            OpenWorkspaceTrustPromptOnUi(
                actionReason: untrustedReason,
                onTrustedAction: TriggerStartDebuggingFromUi,
                onDismissedAction: () =>
                {
                    debugFeedbackMessage.Value = untrustedBanner;
                    AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, untrustedBanner);
                });
            return;
        }

        var epoch = WorkspaceEpoch;
        Tasks.Track(DebugDiagnosticCategory, "debug.ui_start", StartDebuggingAsync(), epoch);
    }

    /// <summary>
    /// Creates or appends a debug configuration from <paramref name="template"/> into <c>.vscode/launch.json</c>
    /// (and creates/merges any companion <c>preLaunchTask</c> in <c>.vscode/tasks.json</c>), reloads configurations,
    /// selects the newly added configuration, and optionally opens <c>.vscode/launch.json</c> in the editor.
    /// </summary>
    public async Task<DebugScaffoldResult> CreateOrAddLaunchConfigurationAsync(
        DebugLaunchTemplate template,
        bool openFile = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        ct.ThrowIfCancellationRequested();
        EnsureDebugServiceInitialized();

        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
        {
            return new DebugScaffoldResult(
                Succeeded: false,
                LaunchJsonPath: null,
                TasksJsonPath: null,
                AddedConfigurationName: null,
                CreatedNewLaunchJson: false,
                ErrorMessage: L("debug.scaffoldCancelledClosing"));
        }

        var workspaceRoot = ResolveDebugWorkspaceFolder();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            var noWorkspaceMsg = L("debug.noWorkspaceFolderForLaunch");
            RunDebugUiMutation(() => debugFeedbackMessage.Value = noWorkspaceMsg);
            return new DebugScaffoldResult(
                Succeeded: false,
                LaunchJsonPath: null,
                TasksJsonPath: null,
                AddedConfigurationName: null,
                CreatedNewLaunchJson: false,
                ErrorMessage: noWorkspaceMsg);
        }

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        var result = await LaunchConfigurationScaffolder.ScaffoldAsync(workspaceRoot, template, ct, Localizer).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                RunDebugUiMutation(() => debugFeedbackMessage.Value = result.ErrorMessage);
            return result;
        }

        if (Volatile.Read(ref debugServiceDetached) != 0 || !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
            return result;

        await ReloadLaunchConfigurationsAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.TasksJsonPath))
        {
            try
            {
                await ReloadTasksAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best-effort tasks catalog refresh after writing .vscode/tasks.json.
            }
        }

        if (Volatile.Read(ref debugServiceDetached) != 0 || !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
            return result;

        await InvokeDebugOnUiAsync(() =>
        {
            if (!IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
                return;

            debugFeedbackMessage.Value = null;
            if (!string.IsNullOrWhiteSpace(result.AddedConfigurationName))
                debugSelectedLaunchConfigName.Value = result.AddedConfigurationName;

            if (openFile && !string.IsNullOrWhiteSpace(result.LaunchJsonPath) && File.Exists(result.LaunchJsonPath))
                OpenFilePathSafelyOnUi(result.LaunchJsonPath);
        }, ct).ConfigureAwait(false);

        return result;
    }

    internal bool HasWorkspaceLaunchJsonFile
    {
        get
        {
            var root = ResolveDebugWorkspaceFolder();
            return !string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, ".vscode", "launch.json"));
        }
    }

    internal IReadOnlyList<DebugLaunchTemplate> GetDetectedLaunchTemplatesOnUi()
    {
        _ = folder.Value;
        _ = current.Value;
        var revision = debugTemplatesRevision.Value;
        var workspaceRoot = ResolveDebugWorkspaceFolder();
        var activeFile = ResolveActiveDocumentPathForDebug();
        var epoch = WorkspaceEpoch;

        if (cachedDetectedLaunchTemplates is { } cached &&
            cached.Epoch == epoch &&
            cached.Revision == revision &&
            string.Equals(cached.WorkspaceRoot, workspaceRoot, DebugPathComparison) &&
            string.Equals(cached.ActiveFile, activeFile, DebugPathComparison))
        {
            return cached.Templates;
        }

        var detected = LaunchConfigurationScaffolder.DetectTemplates(workspaceRoot, activeFile, Localizer);
        cachedDetectedLaunchTemplates = (epoch, workspaceRoot, activeFile, revision, detected);
        return detected;
    }

    internal DebugLaunchTemplate? GetRecommendedLaunchTemplateOnUi()
    {
        var templates = GetDetectedLaunchTemplatesOnUi();
        return LaunchConfigurationScaffolder.TryGetRecommendedTemplate(
            ResolveDebugWorkspaceFolder(),
            ResolveActiveDocumentPathForDebug(),
            templates,
            Localizer);
    }

    internal void TriggerOpenExistingLaunchJsonFromUi()
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        var root = ResolveDebugWorkspaceFolder();
        if (string.IsNullOrWhiteSpace(root))
            return;

        var launchPath = Path.Combine(root, ".vscode", "launch.json");
        if (File.Exists(launchPath))
            OpenFilePathSafelyOnUi(launchPath);
    }

    internal void TriggerOpenOrCreateLaunchJsonFromUi()
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        var root = ResolveDebugWorkspaceFolder();
        if (!string.IsNullOrWhiteSpace(root))
        {
            var launchPath = Path.Combine(root, ".vscode", "launch.json");
            if (File.Exists(launchPath))
            {
                OpenFilePathSafelyOnUi(launchPath);
                return;
            }
        }

        TriggerCreateOrAddLaunchConfigFromUi();
    }

    internal void TriggerCreateOrAddLaunchConfigFromUi()
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        ShowCreateLaunchConfigQuickPickOnUi();
    }

    internal void ShowCreateLaunchConfigQuickPickOnUi()
    {
        EnsureDebugServiceInitialized();
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var workspaceRoot = ResolveDebugWorkspaceFolder();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
        {
            debugFeedbackMessage.Value = L("debug.noWorkspaceFolderForLaunch");
            return;
        }

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            DebugDiagnosticCategory,
            "debug.create_launch_config_quickpick",
            ShowCreateLaunchConfigQuickPickCoreAsync(workspaceRoot),
            epoch);
    }

    private async Task ShowCreateLaunchConfigQuickPickCoreAsync(string workspaceRoot)
    {
        try
        {
            var activeFile = ResolveActiveDocumentPathForDebug();
            var templates = LaunchConfigurationScaffolder.DetectTemplates(workspaceRoot, activeFile, Localizer);
            if (templates.Count == 0)
                return;

            var items = new ExtensionQuickPickItem[templates.Count];
            for (int i = 0; i < templates.Count; i++)
            {
                var t = templates[i];
                items[i] = new ExtensionQuickPickItem(
                    Handle: i,
                    Label: t.Label,
                    Description: t.Description,
                    Detail: t.Detail);
            }

            bool hasExisting = File.Exists(Path.Combine(workspaceRoot, ".vscode", "launch.json"));
            var qpOptions = new ExtensionQuickPickOptions(
                Title: hasExisting ? L("debug.addConfigTitle") : L("debug.createConfigTitle"),
                PlaceHolder: L("debug.selectTemplatePlaceholder"),
                MatchOnDescription: true,
                MatchOnDetail: true);

            var pickResult = await ShowQuickPickAsync(
                qpOptions,
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                WindowScope.LifetimeToken).ConfigureAwait(false);

            if (!pickResult.Accepted || pickResult.SelectedHandle is not { } handle ||
                handle < 0 || handle >= templates.Count)
            {
                return;
            }

            await CreateOrAddLaunchConfigurationAsync(
                templates[handle],
                openFile: true,
                WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.create_launch_config_quickpick_failed", ex, WindowId.Value, WorkspaceEpoch);
            RunDebugUiMutation(() => debugFeedbackMessage.Value = L("debug.createConfigFailed", ex.Message));
        }
    }

    internal void TriggerQuickGenerateTopLaunchConfigFromUi()
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        var topTemplate = GetRecommendedLaunchTemplateOnUi();
        if (topTemplate is null)
        {
            TriggerCreateOrAddLaunchConfigFromUi();
            return;
        }

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            DebugDiagnosticCategory,
            "debug.quick_generate_launch_json",
            CreateOrAddLaunchConfigurationAsync(topTemplate, openFile: true, WindowScope.LifetimeToken),
            epoch);
    }

    internal void TriggerInstallNetCoreDbgFromUi(bool autoStartDebugAfterInstall = true)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        if (Interlocked.CompareExchange(ref netCoreDbgInstallInFlight, 1, 0) != 0)
            return;

        var capturedEpoch = WorkspaceEpoch;
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;

        RunDebugUiMutation(() =>
        {
            isInstallingNetCoreDbg.Value = true;
            netCoreDbgInstallProgress.Value = L("debug.netcoredbgPreparing");
            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Console, L("debug.netcoredbgDownloading"));
        });

        Tasks.Run(
            DebugDiagnosticCategory,
            "debug.install_netcoredbg",
            async ct =>
            {
                NetCoreDbgInstallResult result;
                try
                {
                    var progress = new Progress<string>(status =>
                    {
                        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
                            return;

                        RunDebugUiMutation(() =>
                        {
                            netCoreDbgInstallProgress.Value = status;
                            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Console, status);
                        });
                    });

                    result = await NetCoreDbgInstaller.InstallAsync(
                        installDirectory: null,
                        archiveDownloadUriOverride: null,
                        httpHandler: null,
                        progress: progress,
                        ct: ct,
                        localizer: Localizer).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref netCoreDbgInstallInFlight, 0);
                    RunDebugUiMutation(() =>
                    {
                        isInstallingNetCoreDbg.Value = false;
                        netCoreDbgInstallProgress.Value = null;
                    });
                    return;
                }
                catch (Exception ex)
                {
                    result = new NetCoreDbgInstallResult(
                        Succeeded: false,
                        ExecutablePath: null,
                        VersionTag: null,
                        ErrorMessage: L("debug.netcoredbgInstallFailedDetail", ex.Message));
                }

                Interlocked.Exchange(ref netCoreDbgInstallInFlight, 0);

                if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
                    return;

                PostForEpoch(
                    capturedUiEpoch,
                    () =>
                    {
                        isInstallingNetCoreDbg.Value = false;
                        netCoreDbgInstallProgress.Value = null;

                        if (result.Succeeded)
                        {
                            var versionText = string.IsNullOrWhiteSpace(result.VersionTag)
                                ? string.Empty
                                : $" ({result.VersionTag})";
                            var msg = L("debug.netcoredbgInstalled", versionText, result.ExecutablePath);
                            debugFeedbackMessage.Value = null;
                            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Console, msg);
                            ShowNotificationOnUi(NotificationSeverity.Info, msg, source: L("debug.notificationSource"));

                            if (autoStartDebugAfterInstall && WorkspaceEpoch == capturedEpoch)
                                TriggerStartDebuggingFromUi();
                        }
                        else
                        {
                            var errMsg = result.ErrorMessage ?? L("debug.netcoredbgInstallFailed");
                            debugFeedbackMessage.Value = errMsg;
                            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, errMsg);
                            ShowNotificationOnUi(NotificationSeverity.Error, errMsg, source: L("debug.notificationSource"));
                        }
                    },
                    DebugDiagnosticCategory,
                    "debug.install_netcoredbg_done");
            },
            epoch: capturedEpoch);
    }

    internal void TriggerReloadLaunchConfigurationsFromUi()
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;
        var epoch = WorkspaceEpoch;
        Tasks.Track(DebugDiagnosticCategory, "debug.ui_reload_launch_json", ReloadLaunchConfigurationsSafeBackgroundAsync(epoch), epoch);
    }

    internal void TriggerContinueDebugFromUi() => TrackDebugAction("debug.ui_continue", ContinueDebugAsync());
    internal void TriggerStepOverDebugFromUi() => TrackDebugAction("debug.ui_step_over", StepOverDebugAsync());
    internal void TriggerStepIntoDebugFromUi() => TrackDebugAction("debug.ui_step_into", StepIntoDebugAsync());
    internal void TriggerStepOutDebugFromUi() => TrackDebugAction("debug.ui_step_out", StepOutDebugAsync());
    internal void TriggerPauseDebugFromUi() => TrackDebugAction("debug.ui_pause", PauseDebugAsync());
    internal void TriggerStopDebugFromUi() => TrackDebugAction("debug.ui_stop", StopDebugAsync());

    internal void TriggerSelectDebugStackFrameFromUi(int frameId) =>
        TrackDebugAction("debug.ui_select_frame", SelectDebugStackFrameAsync(frameId));

    internal void TriggerToggleVariableExpandedFromUi(int variablesReference)
    {
        if (variablesReference <= 0)
            return;

        bool shouldExpand = false;
        RunDebugUiMutation(() =>
        {
            var next = new HashSet<int>(debugExpandedVariableRefs.Peek());
            if (!next.Remove(variablesReference))
            {
                next.Add(variablesReference);
                shouldExpand = true;
            }
            debugExpandedVariableRefs.Value = next;
        });

        if (shouldExpand && !debugExpandedVariables.Peek().ContainsKey(variablesReference))
        {
            TrackDebugAction("debug.ui_expand_var", ExpandDebugVariablesAsync(variablesReference));
        }
    }

    internal void TriggerSubmitWatchInputFromUi(string? explicitValue = null)
    {
        var expr = (explicitValue ?? debugWatchInputText.Peek()).Trim();
        if (string.IsNullOrEmpty(expr))
            return;

        RunDebugUiMutation(() => debugWatchInputText.Value = string.Empty);
        AddDebugWatchExpression(expr);
    }

    internal void TriggerSubmitConsoleInputFromUi(string? explicitValue = null)
    {
        var expr = (explicitValue ?? debugConsoleInputText.Peek()).Trim();
        if (string.IsNullOrEmpty(expr))
            return;

        RunDebugUiMutation(() => debugConsoleInputText.Value = string.Empty);
        TrackDebugAction("debug.ui_console_eval", EvaluateDebugExpressionAsync(expr));
    }

    internal void TriggerToggleBreakpointEnabledFromUi(string filePath, int lineNumber)
    {
        EnsureDebugServiceInitialized();
        var existing = breakpointStore.GetBreakpointsForFile(filePath).FirstOrDefault(b => b.Line == lineNumber);
        if (existing is null)
            return;

        breakpointStore.SetBreakpointEnabled(filePath, lineNumber, !existing.Enabled);
        RunDebugUiMutation(() =>
        {
            debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
            SyncAllEditorsDebugDecorationsOnUi();
        });
    }

    internal void TriggerRemoveBreakpointFromUi(string filePath, int lineNumber)
    {
        EnsureDebugServiceInitialized();
        if (breakpointStore.RemoveBreakpoint(filePath, lineNumber))
        {
            RunDebugUiMutation(() =>
            {
                debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
                SyncAllEditorsDebugDecorationsOnUi();
            });
        }
    }

    internal void TriggerClearAllBreakpointsFromUi()
    {
        EnsureDebugServiceInitialized();
        var cleared = breakpointStore.ClearAll();
        if (cleared.Count > 0)
        {
            RunDebugUiMutation(() =>
            {
                debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
                SyncAllEditorsDebugDecorationsOnUi();
            });
        }
    }

    internal void TriggerJumpToBreakpointFromUi(string filePath, int lineNumber)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            DebugDiagnosticCategory,
            "debug.ui_jump_breakpoint",
            NavigateToDebugSourceLocationAsync(filePath, Math.Max(1, lineNumber), 1, "debug.breakpoint", preserveVisibleSplits: false, CancellationToken.None),
            epoch);
    }

    // ---- Internal / Private Core Engine Integration ----

    private void EnsureDebugServiceInitialized()
    {
        if (Volatile.Read(ref debugServiceInitialized) == 0 && Volatile.Read(ref debugServiceDetached) == 0)
            InitializeDebugService();
    }

    private DebugSessionManager EnsureDebugSessionManager()
    {
        lock (debugSync)
        {
            if (debugSessionManager is not null)
                return debugSessionManager;

            debugRoutingTransport = new WorkbenchRoutingDapTransport(
                resolveWorkspaceRoots: ResolveDebugWorkspaceRoots,
                diagnostics: Diagnostics);
            debugSessionManager = new DebugSessionManager(breakpointStore, debugRoutingTransport, Diagnostics);
            return debugSessionManager;
        }
    }

    private DebugSession? GetActiveDebugSession()
    {
        lock (debugSync)
            return activeDebugSession;
    }

    private void AttachActiveDebugSession(DebugSession session, WorkspaceId? workspaceId, long workspaceEpoch)
    {
        DebugSession? previous;
        lock (debugSync)
        {
            previous = activeDebugSession;
            activeDebugSession = session;
            if (session.AdapterProcessId is { } pid)
                lastDebugAdapterProcessId = pid;
        }

        if (previous is not null && !ReferenceEquals(previous, session))
            UnsubscribeDebugSessionEvents(previous);

        session.StateChanged += OnDebugSessionStateChanged;
        session.Stopped += OnDebugSessionStopped;
        session.Continued += OnDebugSessionContinued;
        session.OutputReceived += OnDebugSessionOutputReceived;
        session.Exited += OnDebugSessionExited;
        session.Terminated += OnDebugSessionTerminated;
        session.CapabilitiesUpdated += OnDebugSessionCapabilitiesUpdated;
        session.Disconnected += OnDebugSessionDisconnected;

        RunDebugUiMutation(() =>
        {
            debugCapabilitiesRevision.Value = debugCapabilitiesRevision.Peek() + 1;
        });

        _ = workspaceId;
        _ = workspaceEpoch;
    }

    private void DetachActiveDebugSession(DebugSession session)
    {
        lock (debugSync)
        {
            if (ReferenceEquals(activeDebugSession, session))
                activeDebugSession = null;
        }
        UnsubscribeDebugSessionEvents(session);
    }

    private void UnsubscribeDebugSessionEvents(DebugSession session)
    {
        session.StateChanged -= OnDebugSessionStateChanged;
        session.Stopped -= OnDebugSessionStopped;
        session.Continued -= OnDebugSessionContinued;
        session.OutputReceived -= OnDebugSessionOutputReceived;
        session.Exited -= OnDebugSessionExited;
        session.Terminated -= OnDebugSessionTerminated;
        session.CapabilitiesUpdated -= OnDebugSessionCapabilitiesUpdated;
        session.Disconnected -= OnDebugSessionDisconnected;
    }

    private void OnDebugSessionCapabilitiesUpdated(DebugSession session, DapCapabilities _)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        RunDebugUiMutation(() =>
        {
            debugCapabilitiesRevision.Value = debugCapabilitiesRevision.Peek() + 1;
        });
    }

    private void OnBreakpointStoreUpdatedForUi(BreakpointStoreChangedEventArgs args)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0)
            return;

        if (args.Kind is BreakpointChangeKind.IntentsChanged or BreakpointChangeKind.Cleared)
            ScheduleSaveWorkspaceBreakpoints();

        RunDebugUiMutation(() =>
        {
            debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
            SyncAllEditorsDebugDecorationsOnUi();
        });
    }

    private void OnExceptionFiltersUpdatedForUi(IReadOnlyList<string> _)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0)
            return;

        ScheduleSaveWorkspaceBreakpoints();

        RunDebugUiMutation(() =>
        {
            debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
        });
    }

    private void OnDebugSessionStateChanged(DebugSession session, DebugSessionState nextState)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        RunDebugUiMutation(() =>
        {
            if (!ReferenceEquals(GetActiveDebugSession(), session))
                return;
            debugSessionState.Value = nextState;
            if (nextState is Core.Debug.DebugSessionState.Running
                or Core.Debug.DebugSessionState.Exited
                or Core.Debug.DebugSessionState.Terminated
                or Core.Debug.DebugSessionState.Disconnected
                or Core.Debug.DebugSessionState.Failed)
            {
                ClearPauseVisualStateOnUi();
            }
        });
    }

    private void OnDebugSessionStopped(DebugSession session, DapStoppedEvent stoppedEvent)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        var capturedEpoch = WorkspaceEpoch;
        var capturedWorkspaceId = WorkspaceScope?.Id;

        RunDebugUiMutation(() =>
        {
            if (!ReferenceEquals(GetActiveDebugSession(), session))
                return;
            debugSessionState.Value = Core.Debug.DebugSessionState.Stopped;
        });

        SchedulePauseStateFetch(session, stoppedEvent, capturedWorkspaceId, capturedEpoch);
    }

    private void OnDebugSessionContinued(DebugSession session, DapContinuedEvent _)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        RunDebugUiMutation(() =>
        {
            if (!ReferenceEquals(GetActiveDebugSession(), session))
                return;
            debugSessionState.Value = Core.Debug.DebugSessionState.Running;
            ClearPauseVisualStateOnUi();
        });
    }

    private void OnDebugSessionOutputReceived(DebugSession session, DapOutputEvent outputEvent)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        if (string.Equals(outputEvent.Category, "telemetry", StringComparison.OrdinalIgnoreCase))
            return;

        var kind = MapOutputCategory(outputEvent.Category);
        RunDebugUiMutation(() =>
        {
            AppendDebugConsoleEntryLockedOnUi(
                kind,
                outputEvent.Output,
                sourcePath: outputEvent.SourcePath,
                lineNumber: outputEvent.Line);
        });
    }

    private void OnDebugSessionExited(DebugSession session, DapExitedEvent exitedEvent)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        RunDebugUiMutation(() =>
        {
            if (!ReferenceEquals(GetActiveDebugSession(), session))
                return;
            AppendDebugConsoleEntryLockedOnUi(
                DebugConsoleEntryKind.Console,
                L("debug.targetExited", exitedEvent.ExitCode.ToString(CultureInfo.InvariantCulture)));
            ClearPauseVisualStateOnUi();
        });
    }

    private void OnDebugSessionTerminated(DebugSession session, DapTerminatedEvent _)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        RunDebugUiMutation(() =>
        {
            if (!ReferenceEquals(GetActiveDebugSession(), session))
                return;
            debugSessionState.Value = Core.Debug.DebugSessionState.Terminated;
            debugActiveConfigDisplayName.Value = null;
            debugActiveThreads.Value = Array.Empty<DapThread>();
            ClearPauseVisualStateOnUi();
        });
    }

    private void OnDebugSessionDisconnected(DebugSession session, Exception? _)
    {
        if (!ReferenceEquals(GetActiveDebugSession(), session) || Volatile.Read(ref debugServiceDetached) != 0)
            return;

        var finalState = session.State;
        RunDebugUiMutation(() =>
        {
            if (!ReferenceEquals(GetActiveDebugSession(), session))
                return;
            debugSessionState.Value = finalState;
            debugActiveConfigDisplayName.Value = null;
            debugActiveThreads.Value = Array.Empty<DapThread>();
            ClearPauseVisualStateOnUi();
        });
    }

    private void SchedulePauseStateFetch(
        DebugSession session,
        DapStoppedEvent stoppedEvent,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        Tasks.Track(
            DebugDiagnosticCategory,
            "debug.fetch_pause_state",
            FetchAndApplyPauseStateAsync(session, stoppedEvent, capturedWorkspaceId, capturedEpoch),
            capturedEpoch);
    }

    private async Task FetchAndApplyPauseStateAsync(
        DebugSession session,
        DapStoppedEvent stoppedEvent,
        WorkspaceId? capturedWorkspaceId,
        long capturedEpoch)
    {
        var pauseGen = stoppedEvent.PauseGeneration;
        if (pauseGen <= 0 || !session.IsPaused || session.ActivePauseGeneration != pauseGen)
            return;

        var ct = GetDebugServiceCancellationToken();
        try
        {
            var threadsResult = await session.GetThreadsAsync(expectedPauseGeneration: pauseGen, ct).ConfigureAwait(false);
            if (threadsResult.IsStale || !ReferenceEquals(GetActiveDebugSession(), session))
                return;

            var threadList = threadsResult.Value ?? [];
            int targetThreadId = stoppedEvent.ThreadId ?? (threadList.Count > 0 ? threadList[0].Id : 1);

            var stackResult = await session.GetStackTraceAsync(targetThreadId, expectedPauseGeneration: pauseGen, cancellationToken: ct)
                .ConfigureAwait(false);
            if (stackResult.IsStale || stackResult.Value is null || !ReferenceEquals(GetActiveDebugSession(), session))
                return;

            var frames = stackResult.Value.StackFrames;
            var topFrame = frames.Count > 0 ? frames[0] : null;
            IReadOnlyList<DapScope> scopes = [];
            var varsByRef = new Dictionary<int, IReadOnlyList<DapVariable>>();
            IReadOnlyList<DebugWatchEntry>? watches = null;

            if (topFrame is not null)
            {
                var scopesResult = await session.GetScopesAsync(topFrame.Id, expectedPauseGeneration: pauseGen, ct)
                    .ConfigureAwait(false);
                if (scopesResult.IsStale || !ReferenceEquals(GetActiveDebugSession(), session))
                    return;

                scopes = scopesResult.Value ?? [];
                for (int i = 0; i < scopes.Count; i++)
                {
                    var scope = scopes[i];
                    if (scope.VariablesReference <= 0 || scope.Expensive)
                        continue;

                    var varsResult = await session.GetVariablesAsync(
                        scope.VariablesReference,
                        expectedPauseGeneration: pauseGen,
                        cancellationToken: ct).ConfigureAwait(false);
                    if (varsResult.IsStale || !ReferenceEquals(GetActiveDebugSession(), session))
                        return;
                    if (varsResult.Value is not null)
                        varsByRef[scope.VariablesReference] = varsResult.Value;
                }

                watches = await EvaluateWatchesCoreAsync(session, topFrame.Id, pauseGen, ct).ConfigureAwait(false);
            }

            if (!session.IsPaused ||
                session.ActivePauseGeneration != pauseGen ||
                !ReferenceEquals(GetActiveDebugSession(), session) ||
                !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
            {
                return;
            }

            var sourcePath = topFrame?.Source?.Path;
            var lineNumber = topFrame is { Line: >= 1 } ? topFrame.Line : (int?)null;
            IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>? inlineValues = null;
            if (topFrame is not null)
            {
                inlineValues = await CollectInlineValuesForPausedFrameAsync(
                    session,
                    sourcePath,
                    lineNumber,
                    topFrame.Id,
                    pauseGen,
                    ct).ConfigureAwait(false);
            }

            if (!session.IsPaused ||
                session.ActivePauseGeneration != pauseGen ||
                !ReferenceEquals(GetActiveDebugSession(), session) ||
                !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
            {
                return;
            }

            bool hadOpenTabForSource = false;
            await InvokeDebugOnUiAsync(() =>
            {
                if (!ReferenceEquals(GetActiveDebugSession(), session) ||
                    !session.IsPaused ||
                    session.ActivePauseGeneration != pauseGen ||
                    !IsDebugEpochValid(capturedWorkspaceId, capturedEpoch))
                {
                    return;
                }

                debugSessionState.Value = Core.Debug.DebugSessionState.Stopped;
                debugActiveThreads.Value = threadList;
                debugActiveStackFrames.Value = frames;
                debugSelectedFrameId.Value = topFrame?.Id;
                debugActiveScopes.Value = scopes;
                debugExpandedVariables.Value = new ReadOnlyDictionary<int, IReadOnlyList<DapVariable>>(varsByRef);
                debugExpandedVariableRefs.Value = new HashSet<int>();
                debugEditingVariable.Value = null;
                if (watches is not null)
                    debugWatchValues.Value = watches;
                debugActivePausedSourcePath.Value = sourcePath;
                debugActivePausedLineNumber.Value = lineNumber;
                debugIsTopFrameSelected.Value = true;
                SyncAllEditorsDebugDecorationsOnUi();
                if (inlineValues is not null)
                    SetDebugInlineValuesOnUi(inlineValues);
                else if (topFrame is null)
                    ClearDebugInlineValuesOnUi();
                if (!string.IsNullOrWhiteSpace(sourcePath))
                    hadOpenTabForSource = HasAttachedEditorTabForSourcePathOnUi(sourcePath);
            }, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath) && lineNumber is >= 1)
            {
                await NavigateToDebugSourceLocationAsync(
                    sourcePath,
                    lineNumber.Value,
                    Math.Max(1, topFrame!.Column),
                    selectionSource: "debug.stopped",
                    preserveVisibleSplits: true,
                    ct).ConfigureAwait(false);

                await InvokeDebugOnUiAsync(() =>
                {
                    SyncAllEditorsDebugDecorationsOnUi();
                    if (!hadOpenTabForSource && debugInlineValues.Peek().Count > 0)
                        RefreshOpenTabsInlayHintsForDebugInlineValuesOnUi(null, debugInlineValues.Peek(), refreshAllOpenTabs: false);
                }, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (DapDisconnectedException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.fetch_pause_state_failed", ex, WindowId.Value, capturedEpoch);
        }
    }

    private async Task<IReadOnlyList<DebugWatchEntry>?> EvaluateWatchesCoreAsync(
        DebugSession session,
        int? frameId,
        long pauseGen,
        CancellationToken ct)
    {
        var expressions = debugWatchExpressions.Peek();
        if (expressions.Count == 0)
            return Array.Empty<DebugWatchEntry>();

        var evaluated = new List<DebugWatchEntry>(expressions.Count);
        for (int i = 0; i < expressions.Count; i++)
        {
            var expr = expressions[i];
            if (!session.IsPaused || session.ActivePauseGeneration != pauseGen)
                return null;

            try
            {
                var res = await session.EvaluateAsync(expr, frameId: frameId, context: "watch", expectedPauseGeneration: pauseGen, ct)
                    .ConfigureAwait(false);
                if (res.IsStale)
                    return null;

                if (res.Value is { } val)
                {
                    evaluated.Add(new DebugWatchEntry(
                        Expression: expr,
                        Value: val.Result,
                        Type: val.Type,
                        VariablesReference: val.VariablesReference));
                }
                else
                {
                    evaluated.Add(new DebugWatchEntry(expr, ErrorMessage: L("debug.unavailable")));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                evaluated.Add(new DebugWatchEntry(expr, ErrorMessage: ex.Message));
            }
        }

        return evaluated;
    }

    private void ScheduleWatchRefresh()
    {
        var session = GetActiveDebugSession();
        if (session is null || !session.IsPaused || Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;

        var pauseGen = session.ActivePauseGeneration;
        var frameId = debugSelectedFrameId.Peek() ?? session.ActiveFrameId;
        var capturedEpoch = WorkspaceEpoch;

        Tasks.Track(
            DebugDiagnosticCategory,
            "debug.refresh_watches",
            RefreshWatchesBackgroundAsync(session, frameId, pauseGen),
            capturedEpoch);
    }

    private async Task RefreshWatchesBackgroundAsync(DebugSession session, int? frameId, long pauseGen)
    {
        var ct = GetDebugServiceCancellationToken();
        var watches = await EvaluateWatchesCoreAsync(session, frameId, pauseGen, ct).ConfigureAwait(false);
        if (watches is null)
            return;
        await InvokeDebugOnUiAsync(() =>
        {
            if (ReferenceEquals(GetActiveDebugSession(), session) &&
                session.IsPaused &&
                session.ActivePauseGeneration == pauseGen)
            {
                debugWatchValues.Value = watches;
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task NavigateToDebugSourceLocationAsync(
        string filePath,
        int lineNumber,
        int column,
        string selectionSource,
        bool preserveVisibleSplits,
        CancellationToken ct)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var targetKey = BreakpointStore.NormalizeSourceKey(filePath);
        bool revealedExistingSplit = false;

        if (preserveVisibleSplits)
        {
            await InvokeDebugOnUiAsync(() =>
            {
                var visible = GetVisibleTabsWithColumns();
                for (int i = 0; i < visible.Count; i++)
                {
                    var tab = visible[i].Tab;
                    if (tab.Session.IsDisposed || tab.View is not { } editor)
                        continue;
                    if (!string.Equals(BreakpointStore.NormalizeSourceKey(tab.Document.Path), targetKey, DebugPathComparison))
                        continue;

                    int clampedLine = Math.Clamp(lineNumber, 1, Math.Max(1, tab.Session.Buffer.LineCount));
                    editor.RevealLineInCenterIfOutsideViewport(clampedLine);
                    revealedExistingSplit = true;
                }
            }, ct).ConfigureAwait(false);

            if (revealedExistingSplit)
                return;
        }

        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            return;

        await NavigateToFileRangeAsync(
            new Uri(fullPath),
            startLineNumber: lineNumber,
            startColumn: column,
            endLineNumber: lineNumber,
            endColumn: column,
            selectionSource: selectionSource,
            ct: ct).ConfigureAwait(false);
    }

    private async Task<LaunchConfiguration?> ResolveSelectedOrDefaultLaunchConfigAsync(CancellationToken ct)
    {
        var configs = debugLaunchConfigs.Peek();
        if (configs.Count == 0)
            configs = await ReloadLaunchConfigurationsAsync(ct).ConfigureAwait(false);

        if (configs.Count > 0)
        {
            var selectedName = debugSelectedLaunchConfigName.Peek();
            if (!string.IsNullOrWhiteSpace(selectedName))
            {
                for (int i = 0; i < configs.Count; i++)
                {
                    if (string.Equals(configs[i].Name, selectedName, StringComparison.Ordinal))
                        return configs[i];
                }
            }
            return configs[0];
        }

        // Zero-config fallback: synthesize a ready launch configuration for Python (.py),
        // C#/.NET (coreclr executable .csproj), or Node.js (.js/.mjs/.cjs) when no launch.json exists.
        return LaunchConfigurationScaffolder.TryBuildZeroConfigLaunch(
            ResolveDebugWorkspaceFolder(),
            ResolveActiveDocumentPathForDebug(),
            Localizer);
    }

    private DebugAdapterLaunchSpec? ResolveDebugAdapterSpec(LaunchConfiguration config) =>
        ResolveDebugAdapterSpecWithDiagnostics(config, out _, out _);

    private DebugAdapterLaunchSpec? ResolveDebugAdapterSpecWithDiagnostics(
        LaunchConfiguration config,
        out LaunchConfiguration? normalizedConfig,
        out string? errorMessage)
    {
        normalizedConfig = null;
        errorMessage = null;

        if (DebugAdapterResolver is { } resolver && resolver(config) is { } resolved)
            return resolved;

        // 1) Explicit `adapterCommand` in launch configuration RawArguments.
        if (config.RawArguments is { } raw &&
            raw["adapterCommand"] is JsonValue cmdVal &&
            cmdVal.TryGetValue<string>(out var explicitCommand) &&
            !string.IsNullOrWhiteSpace(explicitCommand))
        {
            var args = new List<string>();
            if (raw["adapterArgs"] is JsonArray argArray)
            {
                for (int i = 0; i < argArray.Count; i++)
                {
                    if (argArray[i] is JsonValue av && av.TryGetValue<string>(out var s))
                        args.Add(s);
                }
            }

            Dictionary<string, string>? adapterEnv = null;
            if (raw["adapterEnv"] is JsonObject envObj)
            {
                adapterEnv = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in envObj)
                {
                    if (kv.Value is JsonValue ev && ev.TryGetValue<string>(out var s))
                        adapterEnv[kv.Key] = s;
                }
            }

            return new DebugAdapterLaunchSpec(
                AdapterType: config.Type,
                Command: explicitCommand.Trim(),
                Args: args,
                Environment: adapterEnv,
                WorkingDirectory: config.Cwd ?? ResolveDebugWorkspaceFolder());
        }

        // 2) Built-in auto-discovery for Python / debugpy (`python` / `debugpy` / `awa-debugpy`).
        if (DebugSessionManager.IsPythonAdapterType(config.Type))
        {
            return TryBuildPythonDebugpyAdapterSpec(config);
        }

        // 3) Built-in C# / .NET, Node.js, Go (Delve) and Rust/Native (LLDB DAP).
        bool isCoreClr = DebugSessionManager.IsCoreClrAdapterType(config.Type);
        bool isNode = DebugSessionManager.IsNodeAdapterType(config.Type);
        bool isGoDelve = DebugSessionManager.IsGoDelveAdapterType(config.Type);
        bool isLldb = DebugSessionManager.IsLldbAdapterType(config.Type);

        if (isCoreClr || isNode || isGoDelve || isLldb)
        {
            var resolution = DebugSessionManager.TryResolveAdapter(config, ResolveDebugWorkspaceFolder());
            if (resolution.Succeeded && resolution.Adapter is { } adapter)
            {
                normalizedConfig = resolution.NormalizedConfiguration;
                return new DebugAdapterLaunchSpec(
                    AdapterType: adapter.AdapterType,
                    Command: adapter.Command,
                    Args: adapter.Args,
                    Environment: adapter.Environment,
                    WorkingDirectory: adapter.WorkingDirectory);
            }

            if (isCoreClr)
            {
                errorMessage =
                    L("debug.netcoredbgNotFound");
            }
            else if (isNode && !string.IsNullOrWhiteSpace(resolution.ErrorMessage))
            {
                errorMessage = L("debug.nodeAdapterNotFound", resolution.ErrorMessage);
            }
            else if (!string.IsNullOrWhiteSpace(resolution.ErrorMessage))
            {
                errorMessage = resolution.ErrorMessage;
            }

            return null;
        }

        return null;
    }

    private DebugAdapterLaunchSpec? TryBuildPythonDebugpyAdapterSpec(LaunchConfiguration config)
    {
        string? pythonExe = null;
        if (config.RawArguments?["python"] is JsonValue pyVal &&
            pyVal.TryGetValue<string>(out var configuredPython) &&
            !string.IsNullOrWhiteSpace(configuredPython) &&
            File.Exists(configuredPython))
        {
            pythonExe = configuredPython;
        }
        else if (config.RawArguments?["pythonPath"] is JsonValue pyPathVal &&
                 pyPathVal.TryGetValue<string>(out var legacyPython) &&
                 !string.IsNullOrWhiteSpace(legacyPython) &&
                 File.Exists(legacyPython))
        {
            pythonExe = legacyPython;
        }

        pythonExe ??= DiscoverLocalPythonExecutable();
        if (string.IsNullOrWhiteSpace(pythonExe))
            return null;

        var debugpyLibs = DiscoverLocalDebugpyLibsDirectory();
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PYTHONUTF8"] = "1",
        };
        if (!string.IsNullOrWhiteSpace(debugpyLibs))
        {
            var existingPythonPath = Environment.GetEnvironmentVariable("PYTHONPATH");
            env["PYTHONPATH"] = string.IsNullOrWhiteSpace(existingPythonPath)
                ? debugpyLibs
                : $"{debugpyLibs}{Path.PathSeparator}{existingPythonPath}";
        }

        return new DebugAdapterLaunchSpec(
            AdapterType: config.Type,
            Command: pythonExe,
            Args: ["-m", "debugpy.adapter"],
            Environment: env,
            WorkingDirectory: config.Cwd ?? ResolveDebugWorkspaceFolder());
    }

    internal static string? DiscoverLocalPythonExecutable()
    {
        string[] knownPaths = OperatingSystem.IsWindows()
            ? []
            : ["/usr/local/bin/python3", "/opt/homebrew/bin/python3", "/usr/bin/python3"];

        for (int i = 0; i < knownPaths.Length; i++)
        {
            if (File.Exists(knownPaths[i]))
                return knownPaths[i];
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        string[] exeNames = OperatingSystem.IsWindows() ? ["python.exe", "python3.exe"] : ["python3", "python"];
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            for (int j = 0; j < exeNames.Length; j++)
            {
                var candidate = Path.Combine(dir, exeNames[j]);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    internal static string? DiscoverLocalDebugpyLibsDirectory()
    {
        var envOverride = Environment.GetEnvironmentVariable("AWA_DEBUGPY_LIBS");
        if (!string.IsNullOrWhiteSpace(envOverride) &&
            Directory.Exists(Path.Combine(envOverride, "debugpy", "adapter")))
        {
            return envOverride;
        }

        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            var vscodeExtensionsDir = Path.Combine(homeDir, ".vscode", "extensions");
            if (Directory.Exists(vscodeExtensionsDir))
            {
                try
                {
                    var dirs = Directory.GetDirectories(vscodeExtensionsDir, "ms-python.debugpy-*");
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = dirs.Length - 1; i >= 0; i--)
                    {
                        var libs = Path.Combine(dirs[i], "bundled", "libs");
                        if (Directory.Exists(Path.Combine(libs, "debugpy", "adapter")))
                            return libs;
                    }
                }
                catch
                {
                }
            }
        }

        return null;
    }

    private bool IsDebugInlineValuesEnabled
    {
        get
        {
            var mode = ConfigurationSnapshot.Get<string>("debug.inlineValues", fallback: "auto") ?? "auto";
            return !string.Equals(mode.Trim(), "off", StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>?> CollectInlineValuesForPausedFrameAsync(
        DebugSession session,
        string? sourcePath,
        int? stoppedLine,
        int frameId,
        long pauseGen,
        CancellationToken ct)
    {
        if (!IsDebugInlineValuesEnabled || string.IsNullOrWhiteSpace(sourcePath) || stoppedLine is not >= 1)
            return EmptyInlineValuesByFile;

        var normalizedKey = BreakpointStore.NormalizeSourceKey(sourcePath);
        string[]? sourceLines = await ReadSourceLinesForInlineValuesAsync(normalizedKey, ct).ConfigureAwait(false);
        if (sourceLines is null || sourceLines.Length == 0)
            return EmptyInlineValuesByFile;

        if (!session.IsPaused || session.ActivePauseGeneration != pauseGen)
            return null;

        DebugSessionManager? manager;
        lock (debugSync)
            manager = debugSessionManager;

        IReadOnlyList<DebugInlineValueEntry> entries;
        try
        {
            entries = manager is not null
                ? await manager.CollectInlineValuesAsync(session.Id, normalizedKey, stoppedLine.Value, frameId, sourceLines, ct).ConfigureAwait(false)
                : await session.CollectInlineValuesAsync(normalizedKey, stoppedLine.Value, frameId, sourceLines, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return EmptyInlineValuesByFile;
        }

        if (!session.IsPaused || session.ActivePauseGeneration != pauseGen)
            return null;

        if (entries.Count == 0)
            return EmptyInlineValuesByFile;

        var dict = new Dictionary<string, IReadOnlyList<DebugInlineValueEntry>>(1, DebugPathComparer)
        {
            [normalizedKey] = entries,
        };
        return new ReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>(dict);
    }

    private async Task<string[]?> ReadSourceLinesForInlineValuesAsync(string normalizedSourceKey, CancellationToken ct)
    {
        // Prefer open in-memory document lines so unsaved edits match accurately.
        try
        {
            var fromBuffer = await InvokeOnUiAsync(() =>
            {
                var openSessions = GetAllOpenSessionsCore();
                for (int i = 0; i < openSessions.Count; i++)
                {
                    var s = openSessions[i];
                    if (s.IsDisposed || s.Buffer.IsDisposed || string.IsNullOrWhiteSpace(s.Document.Path))
                        continue;
                    if (string.Equals(BreakpointStore.NormalizeSourceKey(s.Document.Path), normalizedSourceKey, DebugPathComparison))
                    {
                        int count = s.Buffer.LineCount;
                        var lines = new string[count];
                        for (int ln = 1; ln <= count; ln++)
                            lines[ln - 1] = s.Buffer.GetLineContent(ln);
                        return lines;
                    }
                }
                return null;
            }, ct).ConfigureAwait(false);

            if (fromBuffer is { Length: > 0 })
                return fromBuffer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall through to disk read.
        }

        if (!File.Exists(normalizedSourceKey))
            return null;

        try
        {
            return await File.ReadAllLinesAsync(normalizedSourceKey, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task RefreshInlineValuesBackgroundAsync(
        DebugSession session,
        string sourcePath,
        int stoppedLine,
        int frameId,
        long pauseGen)
    {
        var ct = GetDebugServiceCancellationToken();
        var inlineValues = await CollectInlineValuesForPausedFrameAsync(
            session,
            sourcePath,
            stoppedLine,
            frameId,
            pauseGen,
            ct).ConfigureAwait(false);
        if (inlineValues is null)
            return;

        await InvokeDebugOnUiAsync(() =>
        {
            if (ReferenceEquals(GetActiveDebugSession(), session) &&
                session.IsPaused &&
                session.ActivePauseGeneration == pauseGen)
            {
                SetDebugInlineValuesOnUi(inlineValues);
            }
        }, ct).ConfigureAwait(false);
    }

    internal void SetDebugInlineValuesOnUi(IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>> nextValues)
    {
        var previous = debugInlineValues.Peek();
        var effectiveNext = nextValues ?? EmptyInlineValuesByFile;
        debugInlineValues.Value = effectiveNext;

        bool isClearing = effectiveNext.Count == 0;
        NotifyDebugInlineValuesChangedOnUi(previous, effectiveNext, refreshAllOpenTabs: isClearing);
    }

    internal void ClearDebugInlineValuesOnUi()
    {
        var previous = debugInlineValues.Peek();
        debugInlineValues.Value = EmptyInlineValuesByFile;
        if (Volatile.Read(ref debugServiceDetached) != 0)
            return;

        NotifyDebugInlineValuesChangedOnUi(previous, EmptyInlineValuesByFile, refreshAllOpenTabs: true);
    }

    private void NotifyDebugInlineValuesChangedOnUi(
        IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>? previousValues,
        IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>? currentValues,
        bool refreshAllOpenTabs)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0)
            return;

        try
        {
            DebugInlineValuesChanged?.Invoke();
        }
        catch
        {
            // Never let a subscriber exception disrupt debug state transitions.
        }

        if (!WindowScope.IsActive)
            return;

        RefreshOpenTabsInlayHintsForDebugInlineValuesOnUi(previousValues, currentValues, refreshAllOpenTabs);
    }

    private void RefreshOpenTabsInlayHintsForDebugInlineValuesOnUi(
        IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>? previousValues,
        IReadOnlyDictionary<string, IReadOnlyList<DebugInlineValueEntry>>? currentValues,
        bool refreshAllOpenTabs)
    {
        var allTabs = tabs.Peek();
        for (int i = 0; i < allTabs.Length; i++)
        {
            var tab = allTabs[i];
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.View is not { } editor)
                continue;

            bool shouldRefresh = refreshAllOpenTabs;
            if (!shouldRefresh)
            {
                var tabKey = TryGetNormalizedTabSourceKey(tab);
                if (tabKey is not null)
                {
                    shouldRefresh =
                        (currentValues is not null && currentValues.ContainsKey(tabKey)) ||
                        (previousValues is not null && previousValues.ContainsKey(tabKey));
                }
            }

            if (shouldRefresh)
                RefreshEditorInlayHintsSafely(editor);
        }
    }

    private bool HasAttachedEditorTabForSourcePathOnUi(string sourcePath)
    {
        string targetKey;
        try
        {
            targetKey = BreakpointStore.NormalizeSourceKey(sourcePath);
        }
        catch
        {
            return false;
        }

        var allTabs = tabs.Peek();
        for (int i = 0; i < allTabs.Length; i++)
        {
            var tab = allTabs[i];
            if (tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || tab.View is null)
                continue;

            var tabKey = TryGetNormalizedTabSourceKey(tab);
            if (tabKey is not null && string.Equals(tabKey, targetKey, DebugPathComparison))
                return true;
        }

        return false;
    }

    private static string? TryGetNormalizedTabSourceKey(EditorTab tab)
    {
        var filePath = tab.Document.Path;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            var uri = tab.Session.CanonicalUri;
            if (uri.IsAbsoluteUri && uri.IsFile)
                filePath = uri.LocalPath;
        }

        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        try
        {
            return BreakpointStore.NormalizeSourceKey(filePath);
        }
        catch
        {
            return null;
        }
    }

    private static void RefreshEditorInlayHintsSafely(CodeEditor editor)
    {
        try
        {
            var task = editor.RefreshInlayHintsAsync();
            if (!task.IsCompletedSuccessfully)
            {
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch
        {
            // Safely ignore disposed/detached editors.
        }
    }

    private async Task<LaunchCompoundConfiguration?> TryResolveSelectedCompoundAsync(CancellationToken ct)
    {
        var selectedName = debugSelectedLaunchConfigName.Peek();
        if (string.IsNullOrWhiteSpace(selectedName))
            return null;

        var compounds = debugLaunchCompounds.Peek();
        if (compounds.Count == 0 && debugLaunchConfigs.Peek().Count == 0)
        {
            await ReloadLaunchConfigurationsAsync(ct).ConfigureAwait(false);
            compounds = debugLaunchCompounds.Peek();
        }

        var configs = debugLaunchConfigs.Peek();
        for (int i = 0; i < configs.Count; i++)
        {
            if (string.Equals(configs[i].Name, selectedName, StringComparison.Ordinal))
                return null;
        }

        for (int i = 0; i < compounds.Count; i++)
        {
            if (string.Equals(compounds[i].Name, selectedName, StringComparison.Ordinal))
                return compounds[i];
        }

        return null;
    }

    private void ScheduleSaveWorkspaceBreakpoints()
    {
        if (Volatile.Read(ref suppressBreakpointAutoSave) > 0 ||
            Volatile.Read(ref debugServiceDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return;
        }

        var path = GetWorkspaceBreakpointsPersistencePath();
        if (string.IsNullOrWhiteSpace(path))
            return;

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            DebugDiagnosticCategory,
            "debug.save_workspace_breakpoints",
            SaveWorkspaceBreakpointsSafeBackgroundAsync(),
            epoch);
    }

    private async Task SaveWorkspaceBreakpointsSafeBackgroundAsync()
    {
        try
        {
            await SaveWorkspaceBreakpointsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort persistence: never disrupt editing or debugging UI on transient I/O errors.
        }
    }

    private async Task LoadWorkspaceBreakpointsSafeBackgroundAsync(long expectedEpoch)
    {
        try
        {
            if (WorkspaceEpoch != expectedEpoch || Volatile.Read(ref debugServiceDetached) != 0)
                return;
            var loaded = await LoadWorkspaceBreakpointsAsync(GetDebugServiceCancellationToken()).ConfigureAwait(false);
            if (loaded && WorkspaceEpoch == expectedEpoch && Volatile.Read(ref debugServiceDetached) == 0)
            {
                RunDebugUiMutation(() =>
                {
                    debugBreakpointsRevision.Value = debugBreakpointsRevision.Peek() + 1;
                    SyncAllEditorsDebugDecorationsOnUi();
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Ignore corrupt/missing persisted breakpoint file cleanly.
        }
    }

    private static async Task SyncExceptionFiltersSafeAsync(
        DebugSessionManager manager,
        DebugSessionId sessionId,
        IReadOnlyList<string> filters)
    {
        try
        {
            await manager.SetExceptionBreakpointsAsync(sessionId, filters, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string ExtractTrailingIdentifierToken(string text, out int tokenStart)
    {
        int i = text.Length;
        while (i > 0)
        {
            char c = text[i - 1];
            if (char.IsLetterOrDigit(c) || c == '_')
                i--;
            else
                break;
        }
        tokenStart = i;
        return text[i..];
    }

    private void ClearPauseVisualStateOnUi()
    {
        debugActiveStackFrames.Value = Array.Empty<DapStackFrame>();
        debugSelectedFrameId.Value = null;
        debugActiveScopes.Value = Array.Empty<DapScope>();
        debugExpandedVariables.Value = EmptyVariablesByRef;
        debugExpandedVariableRefs.Value = new HashSet<int>();
        debugEditingVariable.Value = null;
        debugEditVariableInput.Value = string.Empty;
        debugActivePausedSourcePath.Value = null;
        debugActivePausedLineNumber.Value = null;
        debugIsTopFrameSelected.Value = true;
        SyncAllEditorsDebugDecorationsOnUi();
        ClearDebugInlineValuesOnUi();
    }

    private void ReplayEarlySessionOutputsOnUi(DebugSession session)
    {
        var log = session.OutputLog;
        if (log.Count == 0)
            return;

        var existing = debugConsoleLines.Peek();
        for (int i = 0; i < log.Count; i++)
        {
            var item = log[i];
            if (string.Equals(item.Category, "telemetry", StringComparison.OrdinalIgnoreCase))
                continue;
            // Avoid duplicating output already delivered via live event subscription.
            if (existing.Any(e => string.Equals(e.Text, item.Output, StringComparison.Ordinal)))
                continue;
            AppendDebugConsoleEntryLockedOnUi(
                MapOutputCategory(item.Category),
                item.Output,
                sourcePath: item.SourcePath,
                lineNumber: item.Line);
        }
    }

    private void AppendDebugConsoleEntryLockedOnUi(
        DebugConsoleEntryKind kind,
        string text,
        string? sourcePath = null,
        int? lineNumber = null,
        string? typeName = null)
    {
        if (text is null)
            return;

        var seq = Interlocked.Increment(ref debugConsoleSequence);
        var entry = new DebugConsoleEntry(
            Sequence: seq,
            Kind: kind,
            Text: text,
            Timestamp: DateTimeOffset.UtcNow,
            SourcePath: sourcePath,
            LineNumber: lineNumber,
            TypeName: typeName);

        var currentEntries = debugConsoleLines.Peek();
        int keepCount = Math.Min(currentEntries.Count, MaxDebugConsoleEntries - 1);
        int startIndex = currentEntries.Count - keepCount;
        var next = new DebugConsoleEntry[keepCount + 1];
        for (int i = 0; i < keepCount; i++)
            next[i] = currentEntries[startIndex + i];
        next[keepCount] = entry;
        debugConsoleLines.Value = next;
    }

    private async Task ResetAfterFailedDebugStartAsync(string message, WorkspaceId? workspaceId, long workspaceEpoch)
    {
        await InvokeDebugOnUiAsync(() =>
        {
            if (!IsDebugEpochValid(workspaceId, workspaceEpoch))
                return;

            debugSessionState.Value = Core.Debug.DebugSessionState.Failed;
            debugActiveConfigDisplayName.Value = null;
            debugFeedbackMessage.Value = message;
            ClearPauseVisualStateOnUi();
            AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, message);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private void RecordDebugRuntimeError(string message) => RunDebugUiMutation(() =>
    {
        debugFeedbackMessage.Value = message;
        AppendDebugConsoleEntryLockedOnUi(DebugConsoleEntryKind.Error, message);
    });

    private async Task ReloadLaunchConfigurationsSafeBackgroundAsync(long expectedEpoch)
    {
        try
        {
            if (WorkspaceEpoch != expectedEpoch || Volatile.Read(ref debugServiceDetached) != 0)
                return;
            await ReloadLaunchConfigurationsAsync(GetDebugServiceCancellationToken()).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DebugDiagnosticCategory, "debug.background_launch_reload_failed", ex, WindowId.Value, expectedEpoch);
        }
    }

    private async Task StopDebugSafeBackgroundAsync()
    {
        try
        {
            await StopDebugAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void TrackDebugAction(string operationName, Task task)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !WindowScope.IsActive)
            return;
        Tasks.Track(DebugDiagnosticCategory, operationName, task, WorkspaceEpoch);
    }

    private Task EnsureDebugManagerDisposedAsync()
    {
        lock (debugSync)
        {
            if (debugTeardownTask is not null)
                return debugTeardownTask;

            var manager = debugSessionManager;
            debugSessionManager = null;
            if (manager is null)
            {
                debugTeardownTask = Task.CompletedTask;
                return debugTeardownTask;
            }

            debugTeardownTask = Task.Run(async () =>
            {
                try
                {
                    await manager.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            });
            return debugTeardownTask;
        }
    }

    private CancellationToken GetDebugServiceCancellationToken()
    {
        lock (debugSync)
            return debugServiceCts?.Token ?? CancellationToken.None;
    }

    private string? ResolveDebugWorkspaceFolder()
    {
        var active = current.Peek();
        if (active is not null &&
            !active.Session.IsDisposed &&
            !string.IsNullOrWhiteSpace(active.Document.Path) &&
            TryFindOwningWorkspaceRoot(active.Document.Path, out var activeOwningRoot) &&
            !string.IsNullOrWhiteSpace(activeOwningRoot) &&
            Directory.Exists(activeOwningRoot))
        {
            return activeOwningRoot;
        }

        if (WorkspaceFolderPath is { Length: > 0 } ws && Directory.Exists(ws))
            return ws;

        if (IsWorkspaceExplicitlyClosed)
            return null;

        if (!string.IsNullOrWhiteSpace(initialPath))
        {
            if (Directory.Exists(initialPath))
                return Path.GetFullPath(initialPath);
            var parent = Path.GetDirectoryName(Path.GetFullPath(initialPath));
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                return parent;
        }

        return null;
    }

    private IReadOnlyList<string>? ResolveDebugWorkspaceRoots()
    {
        List<string> roots = [with(capacity: 4)];
        HashSet<string> seen = [with(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)];

        void TryAdd(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
                return;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                var real = LanguageServerConfigParser.NormalizePathWithRealTarget(full);
                if (seen.Add(real))
                    roots.Add(full);
            }
            catch
            {
            }
        }

        TryAdd(ResolveDebugWorkspaceFolder());

        var mounted = workspaceRoots.Peek();
        for (int i = 0; i < mounted.Count; i++)
            TryAdd(mounted[i].FullPath);

        var configFolders = ConfigurationSnapshot.WorkspaceFolders;
        for (int i = 0; i < configFolders.Count; i++)
            TryAdd(configFolders[i].FullPath);

        return roots.Count == 0 ? null : roots;
    }

    private string? ResolveActiveDocumentPathForDebug()
    {
        var active = current.Peek();
        if (active is not null && !active.Session.IsDisposed && !string.IsNullOrWhiteSpace(active.Document.Path))
            return active.Document.Path;
        if (IsWorkspaceExplicitlyClosed)
            return null;
        return !string.IsNullOrWhiteSpace(initialPath) && File.Exists(initialPath)
            ? Path.GetFullPath(initialPath)
            : null;
    }

    private bool IsDebugEpochValid(WorkspaceId? expectedWorkspaceId, long expectedEpoch) =>
        WindowScope.IsActive &&
        WorkspaceEpoch == expectedEpoch &&
        WorkspaceScope?.Id == expectedWorkspaceId;

    private void RunDebugUiMutation(Action mutation)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0)
            return;

        if (uiDispatcher.CheckAccess())
        {
            mutation();
            return;
        }

        if (uiDispatcher.IsAlive)
            Post(mutation);
    }

    private async Task InvokeDebugOnUiAsync(Action action, CancellationToken ct)
    {
        if (Volatile.Read(ref debugServiceDetached) != 0 || !uiDispatcher.IsAlive)
            return;

        if (uiDispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            await InvokeOnUiAsync(() =>
            {
                action();
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
    }

    private static DebugConsoleEntryKind MapOutputCategory(string? category) =>
        category?.ToLowerInvariant() switch
        {
            "stdout" => DebugConsoleEntryKind.Stdout,
            "stderr" => DebugConsoleEntryKind.Stderr,
            _ => DebugConsoleEntryKind.Console,
        };

    private static CodeEditorBreakpointVisualState ResolveBreakpointVisualState(
        BreakpointProjection projection,
        bool hasActiveSession)
    {
        if (!projection.Intent.Enabled)
            return CodeEditorBreakpointVisualState.Disabled;
        if (projection.IsVerified == false)
            return CodeEditorBreakpointVisualState.Unverified;
        if (!string.IsNullOrWhiteSpace(projection.Intent.LogMessage))
            return CodeEditorBreakpointVisualState.Logpoint;
        if (!string.IsNullOrWhiteSpace(projection.Intent.Condition) ||
            !string.IsNullOrWhiteSpace(projection.Intent.HitCondition))
            return CodeEditorBreakpointVisualState.Conditional;
        if (hasActiveSession && projection.IsVerified is null)
            return CodeEditorBreakpointVisualState.Unverified;
        return CodeEditorBreakpointVisualState.Verified;
    }

    private string BuildBreakpointTooltip(BreakpointProjection projection, int line)
    {
        if (!string.IsNullOrWhiteSpace(projection.VerificationMessage))
            return projection.VerificationMessage!;
        if (!projection.Intent.Enabled)
            return L("debug.tooltip.disabledBp", line);
        if (!string.IsNullOrWhiteSpace(projection.Intent.LogMessage))
            return L("debug.tooltip.logpoint", projection.Intent.LogMessage);
        if (!string.IsNullOrWhiteSpace(projection.Intent.Condition))
            return L("debug.tooltip.conditionalBp", projection.Intent.Condition);
        return L("debug.tooltip.breakpoint", line);
    }

    private sealed class DebugServiceTeardownDisposable(Workbench owner) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            owner.DetachDebugServiceOnTeardown();
            await owner.EnsureDebugManagerDisposedAsync().ConfigureAwait(false);
        }
    }

    private sealed class WorkbenchRoutingDapTransport(
        Func<IReadOnlyList<string>?> resolveWorkspaceRoots,
        IDiagnosticSink diagnostics) : IDapTransport
    {
        private IDapTransport? pendingCustomTransport;

        public void SetPendingCustomTransport(IDapTransport? custom) =>
            Volatile.Write(ref pendingCustomTransport, custom);

        public Task<DapTransportConnection> StartAsync(
            DapAdapterDescriptor adapter,
            string workingDirectory,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref pendingCustomTransport) is { } custom)
                return custom.StartAsync(adapter, workingDirectory, cancellationToken);

            var stdio = new StdioProcessDapTransport(
                workspaceRoots: resolveWorkspaceRoots(),
                diagnostics: diagnostics);
            return stdio.StartAsync(adapter, workingDirectory, cancellationToken);
        }
    }
}
