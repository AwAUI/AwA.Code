namespace AwA.Code.Core.LanguageServices;

public enum LanguageServerSessionState
{
    Idle = 0,
    Starting = 1,
    Initializing = 2,
    Ready = 3,
    Reconnecting = 4,
    Failed = 5,
    Paused = 6,
    Stopping = 7,
    Stopped = 8,
}

public sealed record LanguageServerSessionKey(
    string WorkspaceKey,
    string ServerId,
    string RootSetKey,
    string ConfigurationHash);

/// <summary>
/// Public, reflection-free observability snapshot for a workspace language server session.
/// </summary>
public sealed record LanguageServerSessionStatus(
    string ServerId,
    LanguageServerSessionState State,
    long Generation,
    long WorkspaceEpoch,
    Uri? RootUri,
    IReadOnlyList<string> Languages,
    int OpenDocumentCount,
    int? ProcessId = null,
    string? ServerName = null,
    string? ServerVersion = null,
    bool SupportsCompletion = false,
    bool SupportsHover = false,
    bool SupportsSignatureHelp = false,
    bool SupportsDefinition = false,
    bool SupportsDidSave = false,
    bool SupportsDidSaveIncludeText = false,
    bool SupportsWorkspaceFolders = false,
    string NegotiatedPositionEncoding = "utf-16",
    int RestartAttempt = 0,
    string? LastFailureKind = null,
    string? BlockedReason = null,
    bool SupportsCodeAction = false,
    bool SupportsCodeActionResolve = false,
    bool SupportsRename = false,
    bool SupportsRenamePrepare = false,
    bool SupportsReferences = false,
    bool SupportsDocumentSymbol = false,
    bool SupportsFormatting = false,
    bool SupportsPullDiagnostics = false);

/// <summary>
/// Per-document protocol notification counters recorded from actual LSP traffic (zero reflection).
/// </summary>
public sealed record LanguageServerDocumentCounters(
    Uri DocumentUri,
    string ServerId,
    long SessionGeneration,
    int DidOpenCount,
    int DidChangeCount,
    int DidSaveCount,
    int DidCloseCount,
    int PublishedDiagnosticsCount,
    int? LastSentVersion,
    bool IsCurrentlyOpen);

/// <summary>
/// Reconnect policy after unexpected server exit/disconnect (default 1s, 2s, 4s then Paused per design/08).
/// </summary>
public sealed record LanguageServerRestartPolicy
{
    public IReadOnlyList<TimeSpan> BackoffDelays { get; init; } =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
    ];

    public int MaxConsecutiveFailures => BackoffDelays.Count;

    public TimeSpan? GetDelayForAttempt(int attemptIndexZeroBased) =>
        attemptIndexZeroBased >= 0 && attemptIndexZeroBased < BackoffDelays.Count
            ? BackoffDelays[attemptIndexZeroBased]
            : null;
}
