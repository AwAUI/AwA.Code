using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Commands;

/// <summary>
/// Origin tier of a command, keybinding, menu, or context-key contribution.
/// Higher values take precedence where priority applies (User &gt; Extension &gt; Builtin).
/// </summary>
public enum CommandSourceKind
{
    Builtin = 0,
    Extension = 1,
    DynamicHost = 2,
    User = 3,
}

/// <summary>
/// Stable ownership identity combining owner identifier and monotonic generation.
/// Older registration handles cannot revoke or overwrite a newer generation.
/// </summary>
public sealed record CommandOwner(
    string OwnerId,
    long Generation = 1,
    CommandSourceKind Source = CommandSourceKind.Builtin)
{
    public static CommandOwner Builtin(string ownerId = "workbench", long generation = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        return new CommandOwner(ownerId.Trim(), generation, CommandSourceKind.Builtin);
    }

    public static CommandOwner Extension(string extensionId, long generation = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        return new CommandOwner(extensionId.Trim(), generation, CommandSourceKind.Extension);
    }

    public static CommandOwner DynamicHost(long hostGeneration)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hostGeneration);
        return new CommandOwner($"extHost:{hostGeneration}", hostGeneration, CommandSourceKind.DynamicHost);
    }

    public static CommandOwner User(string ownerId = "user", long generation = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        return new CommandOwner(ownerId.Trim(), generation, CommandSourceKind.User);
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(OwnerId))
            throw new ArgumentException("OwnerId must be a non-empty identifier.", nameof(OwnerId));
        if (Generation < 0)
            throw new ArgumentOutOfRangeException(nameof(Generation), Generation, "Generation cannot be negative.");
    }

    public bool HasSameOwnerId(CommandOwner other)
        => string.Equals(OwnerId, other.OwnerId, StringComparison.Ordinal);

    public bool HasSameOwnerId(string ownerId)
        => string.Equals(OwnerId, ownerId, StringComparison.Ordinal);
}

/// <summary>
/// Idempotent registration handle bound to a specific scope, owner, generation, and registration token.
/// Implements Foundation's <see cref="IRevocableHandle"/> and guarantees that disposing an older handle
/// never revokes a newer generation's registration.
/// </summary>
public interface ICommandRegistration : IRevocableHandle
{
    string RegistrationId { get; }
    CommandOwner Owner { get; }
    long Token { get; }
    bool IsDisposed { get; }
}

internal sealed class GuardedRegistration : ICommandRegistration
{
    private Action? onDispose;

    public GuardedRegistration(string scopeId, string registrationId, CommandOwner owner, long token, Action onDispose)
    {
        ScopeId = scopeId;
        RegistrationId = registrationId;
        Owner = owner;
        Token = token;
        this.onDispose = onDispose;
    }

    public string ScopeId { get; }
    public string OwnerId => Owner.OwnerId;
    public long Generation => Owner.Generation;
    public string RegistrationId { get; }
    public CommandOwner Owner { get; }
    public long Token { get; }
    public bool IsDisposed => Volatile.Read(ref onDispose) is null;
    public bool IsRevoked => IsDisposed;

    public void Dispose()
    {
        var callback = Interlocked.Exchange(ref onDispose, null);
        callback?.Invoke();
    }
}

public enum CommandDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

public enum CommandDiagnosticCode
{
    None = 0,
    CommandNotFound = 1,
    CommandDisabled = 2,
    EnablementExpressionInvalid = 3,
    Unauthorized = 4,
    WorkspaceUntrusted = 5,
    ExtensionUntrusted = 6,
    TargetReadOnly = 7,
    WindowDisposed = 8,
    WindowMismatch = 9,
    WorkspaceEpochMismatch = 10,
    RegistrationGenerationMismatch = 11,
    TargetStale = 12,
    DuplicateDispatch = 13,
    ConcurrencyRejected = 14,
    Cancelled = 15,
    ExecutionFailed = 16,
    OwnerConflict = 17,
    StaleRegistration = 18,
    InvalidWhenExpression = 19,
    WhenTypeError = 20,
    WhenUndeclaredCapability = 21,
    InvalidKeybinding = 22,
    UnmodifiedPrintablePrefixBlocked = 23,
    DuplicateMenuContribution = 24,
    MissingMenuCommand = 25,
    MissingSubmenu = 26,
    SubmenuCycleDetected = 27,
    InvalidDescriptor = 28,
    UserKeybindingsParseError = 29,
    KeybindingConflict = 30,
    UserKeybindingsIoError = 31,
}

/// <summary>
/// Safe diagnostic entry carrying code, severity, message, and optional source span.
/// Must never include file paths, document contents, or raw command arguments.
/// </summary>
public sealed record CommandDiagnostic(
    CommandDiagnosticCode Code,
    CommandDiagnosticSeverity Severity,
    string Message,
    int Position = -1,
    int Length = 0,
    string? SourceId = null);

/// <summary>
/// Result of attempting to register a command or submenu with conflict and generation checks.
/// </summary>
public sealed record CommandRegistrationResult(
    bool Succeeded,
    ICommandRegistration? Registration,
    CommandDiagnostic? Diagnostic = null,
    CommandOwner? ConflictingOwner = null);

public sealed class CommandRegistrationException : InvalidOperationException
{
    public CommandRegistrationException(CommandDiagnostic diagnostic, CommandOwner? conflictingOwner = null)
        : base(diagnostic.Message)
    {
        Diagnostic = diagnostic;
        ConflictingOwner = conflictingOwner;
    }

    public CommandDiagnostic Diagnostic { get; }
    public CommandOwner? ConflictingOwner { get; }
}

/// <summary>
/// Narrow lifetime and epoch contract supplied by the owning window scope.
/// Keeps Core/Commands completely independent of UI frameworks and global containers.
/// </summary>
public interface ICommandWindowLifetime
{
    string WindowId { get; }
    long WorkspaceEpoch { get; }
    long FocusEpoch { get; }
    bool IsAlive { get; }
    CancellationToken ShutdownToken { get; }
}

/// <summary>
/// Thread-safe default implementation of <see cref="ICommandWindowLifetime"/> for standalone use,
/// desktop adapters, and deterministic tests.
/// </summary>
public sealed class MutableCommandWindowLifetime : ICommandWindowLifetime, IDisposable
{
    private readonly CancellationTokenSource shutdownCts = new();
    private long workspaceEpoch;
    private long focusEpoch;
    private int disposed;

    public MutableCommandWindowLifetime(string windowId, long initialWorkspaceEpoch = 1, long initialFocusEpoch = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentOutOfRangeException.ThrowIfNegative(initialWorkspaceEpoch);
        ArgumentOutOfRangeException.ThrowIfNegative(initialFocusEpoch);

        WindowId = windowId.Trim();
        workspaceEpoch = initialWorkspaceEpoch;
        focusEpoch = initialFocusEpoch;
    }

    public string WindowId { get; }
    public long WorkspaceEpoch => Volatile.Read(ref workspaceEpoch);
    public long FocusEpoch => Volatile.Read(ref focusEpoch);
    public bool IsAlive => Volatile.Read(ref disposed) == 0 && !shutdownCts.IsCancellationRequested;
    public CancellationToken ShutdownToken => shutdownCts.Token;

    public long AdvanceWorkspaceEpoch() => Interlocked.Increment(ref workspaceEpoch);
    public long AdvanceFocusEpoch() => Interlocked.Increment(ref focusEpoch);

    public void Invalidate()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            try
            {
                shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        Invalidate();
        shutdownCts.Dispose();
    }
}

/// <summary>
/// Adapts Foundation's <see cref="WindowScope"/> to <see cref="ICommandWindowLifetime"/> so command
/// execution shares the window's real lifecycle, cancellation token, and workspace epoch directly.
/// </summary>
public sealed class WindowScopeCommandLifetime : ICommandWindowLifetime
{
    private readonly WindowScope windowScope;
    private readonly Func<long>? focusEpochProvider;
    private long focusEpoch;

    public WindowScopeCommandLifetime(
        WindowScope windowScope,
        Func<long>? focusEpochProvider = null,
        long initialFocusEpoch = 1)
    {
        this.windowScope = windowScope ?? throw new ArgumentNullException(nameof(windowScope));
        this.focusEpochProvider = focusEpochProvider;
        focusEpoch = initialFocusEpoch;
    }

    public WindowScope WindowScope => windowScope;
    public string WindowId => windowScope.Id.Value;
    public long WorkspaceEpoch => windowScope.WorkspaceEpoch;
    public long FocusEpoch => focusEpochProvider?.Invoke() ?? Volatile.Read(ref focusEpoch);
    public bool IsAlive => windowScope.IsActive;
    public CancellationToken ShutdownToken => windowScope.LifetimeToken;

    public long AdvanceFocusEpoch() => Interlocked.Increment(ref focusEpoch);
}

/// <summary>
/// Bridges command execution traces into Foundation's sanitized <see cref="IDiagnosticSink"/>
/// under <see cref="DiagnosticCategories.Commands"/> without recording paths, text, or arguments.
/// </summary>
public sealed class FoundationCommandDiagnosticSink : ICommandDiagnosticSink
{
    private readonly IDiagnosticSink sink;
    private readonly string scopeId;
    private readonly Func<long>? epochProvider;

    public FoundationCommandDiagnosticSink(
        IDiagnosticSink sink,
        string scopeId,
        Func<long>? epochProvider = null)
    {
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        this.scopeId = scopeId;
        this.epochProvider = epochProvider;
    }

    public static FoundationCommandDiagnosticSink ForWindow(WindowScope windowScope)
    {
        ArgumentNullException.ThrowIfNull(windowScope);
        return new FoundationCommandDiagnosticSink(
            windowScope.Diagnostics,
            windowScope.ScopeId,
            () => windowScope.WorkspaceEpoch);
    }

    public void RecordExecution(CommandExecutionTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var severity = trace.Status switch
        {
            CommandResultStatus.Failed => DiagnosticSeverity.Error,
            CommandResultStatus.Unauthorized or CommandResultStatus.Stale or CommandResultStatus.Rejected => DiagnosticSeverity.Warning,
            CommandResultStatus.Disabled or CommandResultStatus.Unknown or CommandResultStatus.Cancelled => DiagnosticSeverity.Info,
            _ => DiagnosticSeverity.Debug,
        };

        var errorKind = trace.DiagnosticCode == CommandDiagnosticCode.None
            ? null
            : trace.DiagnosticCode.ToString();

        sink.RecordEvent(
            category: DiagnosticCategories.Commands,
            eventName: $"command.{trace.Status.ToString().ToLowerInvariant()}",
            severity: severity,
            scopeId: scopeId,
            epoch: epochProvider?.Invoke(),
            duration: trace.Duration,
            errorKind: errorKind,
            anonymousTargetId: DiagnosticSanitizer.SanitizeToken(trace.CommandId),
            count: trace.Diagnostics.Count > 0 ? trace.Diagnostics.Count : null,
            operationId: DiagnosticSanitizer.SanitizeToken(trace.CorrelationId));
    }
}
