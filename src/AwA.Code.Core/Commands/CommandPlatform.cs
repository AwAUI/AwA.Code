using System.Diagnostics;

namespace AwA.Code.Core.Commands;

/// <summary>
/// Invocation origin recorded on every command execution for diagnostics and policy checks.
/// </summary>
public enum CommandOrigin
{
    Unknown = 0,
    Palette = 1,
    Keybinding = 2,
    Menu = 3,
    ContextMenu = 4,
    Toolbar = 5,
    Api = 6,
    Extension = 7,
    Internal = 8,
}

/// <summary>
/// Concurrency policy applied when multiple invocations target the same concurrency key.
/// </summary>
public enum CommandConcurrencyPolicy
{
    /// <summary>Multiple invocations may run concurrently.</summary>
    AllowConcurrent = 0,

    /// <summary>Invocations sharing the same concurrency key run sequentially in FIFO order.</summary>
    QueuePerKey = 1,

    /// <summary>If an invocation with the same concurrency key is already running, reject the newcomer immediately.</summary>
    DropIfRunning = 2,

    /// <summary>Cancel the currently running invocation for the same concurrency key and start the newer one.</summary>
    CancelPrevious = 3,
}

/// <summary>
/// Scope used to derive the concurrency key for a command invocation.
/// </summary>
public enum CommandConcurrencyScope
{
    Command = 0,
    Window = 1,
    Document = 2,
    View = 3,
    Group = 4,
    Custom = 5,
}

/// <summary>
/// Explicit invocation target snapshot captured at initiation time (e.g., right-click or palette open).
/// Holds only lightweight identifiers — never UI controls.
/// </summary>
public sealed record CommandTarget(
    string? TargetKind = null,
    string? EditorId = null,
    string? ViewId = null,
    string? SessionId = null,
    string? DocumentId = null,
    string? GroupId = null,
    string? ResourceUri = null,
    long? TargetEpoch = null,
    long? FocusEpoch = null);

/// <summary>
/// Immutable command metadata registered in a window's command platform.
/// </summary>
public sealed record CommandDescriptor
{
    public required string Id { get; init; }
    public required CommandOwner Owner { get; init; }
    public required string Title { get; init; }
    public string? Category { get; init; }
    public string? ShortTitle { get; init; }
    public string? TitleKey { get; init; }
    public string? Icon { get; init; }

    /// <summary>
    /// Independent command enablement expression (distinct from menu <c>when</c> visibility).
    /// </summary>
    public WhenExpression Enablement { get; init; } = WhenExpression.Always;

    public CommandConcurrencyPolicy Concurrency { get; init; } = CommandConcurrencyPolicy.AllowConcurrent;
    public CommandConcurrencyScope ConcurrencyScope { get; init; } = CommandConcurrencyScope.Command;
    public string? ConcurrencyGroupKey { get; init; }
    public bool RequiresWorkspaceTrust { get; init; }
    public bool RequiresWritePermission { get; init; }
    public bool RequiresActiveTarget { get; init; }
    public string? ArgumentSchema { get; init; }
    public bool IsDeclarativeOnly { get; init; }

    public string QualifiedTitle => string.IsNullOrWhiteSpace(Category)
        ? Title
        : $"{Category}: {Title}";

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id))
            throw new ArgumentException("Command Id cannot be empty.", nameof(Id));
        if (Owner is null)
            throw new ArgumentNullException(nameof(Owner));
        Owner.Validate();
        if (string.IsNullOrWhiteSpace(Title))
            throw new ArgumentException("Command Title cannot be empty.", nameof(Title));
    }
}

/// <summary>
/// Explicit invocation request carrying origin, window, workspace epoch, target snapshot, and optional owner pinning.
/// </summary>
public sealed record CommandInvocation
{
    public required string CommandId { get; init; }
    public CommandOrigin Origin { get; init; } = CommandOrigin.Unknown;
    public required string WindowId { get; init; }
    public required long WorkspaceEpoch { get; init; }
    public CommandTarget? Target { get; init; }
    public IReadOnlyList<object?>? Arguments { get; init; }
    public string? ExpectedOwnerId { get; init; }
    public long? ExpectedOwnerGeneration { get; init; }
    public IContextKeyLookup? ContextOverride { get; init; }

    /// <summary>
    /// Optional single-dispatch identifier (e.g., input event dispatch token).
    /// Submitting the same non-empty DispatchId twice rejects the duplicate without executing the handler again.
    /// </summary>
    public string? DispatchId { get; init; }

    /// <summary>
    /// Optional anonymous correlation ID. Generated automatically when omitted.
    /// </summary>
    public string? CorrelationId { get; init; }

    public CancellationToken CancellationToken { get; init; }
}

public enum CommandResultStatus
{
    Completed = 0,
    Cancelled = 1,
    Unknown = 2,
    Disabled = 3,
    Unauthorized = 4,
    Stale = 5,
    Rejected = 6,
    Failed = 7,
}

public sealed record CommandResult(
    CommandResultStatus Status,
    string CommandId,
    CommandOrigin Origin,
    string CorrelationId,
    CommandDiagnosticCode DiagnosticCode = CommandDiagnosticCode.None,
    string? Message = null,
    object? Value = null,
    CommandOwner? Owner = null,
    TimeSpan Duration = default,
    IReadOnlyList<CommandDiagnostic>? Diagnostics = null,
    Exception? Exception = null)
{
    public bool Succeeded => Status == CommandResultStatus.Completed;
    public IReadOnlyList<CommandDiagnostic> EffectiveDiagnostics => Diagnostics ?? [];
}

public sealed record CommandAuthorizationRequest(
    CommandDescriptor Descriptor,
    CommandInvocation Invocation,
    IContextKeyLookup Context,
    bool IsPostActivationRecheck);

public sealed record CommandAuthorizationDecision(
    bool IsAllowed,
    CommandDiagnosticCode Code = CommandDiagnosticCode.None,
    string? Reason = null)
{
    public static CommandAuthorizationDecision Allow { get; } = new(true, CommandDiagnosticCode.None, null);

    public static CommandAuthorizationDecision Deny(
        CommandDiagnosticCode code = CommandDiagnosticCode.Unauthorized,
        string? reason = null)
        => new(false, code == CommandDiagnosticCode.None ? CommandDiagnosticCode.Unauthorized : code, reason);
}

/// <summary>
/// Service-side authorization guard re-checking workspace trust, extension trust, and write permissions.
/// Context keys can never grant authorization on their own.
/// </summary>
public interface ICommandAuthorizationGuard
{
    ValueTask<CommandAuthorizationDecision> AuthorizeAsync(
        CommandAuthorizationRequest request,
        CancellationToken cancellationToken);
}

public sealed record CommandTargetValidationResult(
    bool IsValid,
    CommandDiagnosticCode Code = CommandDiagnosticCode.None,
    string? Reason = null)
{
    public static CommandTargetValidationResult Valid { get; } = new(true, CommandDiagnosticCode.None, null);

    public static CommandTargetValidationResult Stale(
        CommandDiagnosticCode code = CommandDiagnosticCode.TargetStale,
        string? reason = null)
        => new(false, code == CommandDiagnosticCode.None ? CommandDiagnosticCode.TargetStale : code, reason);
}

/// <summary>
/// Validates that an invocation's explicit target (view/editor/document/group/epoch) is still live.
/// Prevents stale context-menu or palette actions from redirecting to a different tab or view.
/// </summary>
public interface ICommandTargetValidator
{
    ValueTask<CommandTargetValidationResult> ValidateTargetAsync(
        CommandDescriptor descriptor,
        CommandInvocation invocation,
        CancellationToken cancellationToken);
}

/// <summary>
/// Strictly anonymous execution trace for diagnostics. Never contains file paths, text contents, or arguments.
/// </summary>
public sealed record CommandExecutionTrace(
    string CorrelationId,
    string CommandId,
    CommandOrigin Origin,
    CommandResultStatus Status,
    CommandDiagnosticCode DiagnosticCode,
    string? OwnerId,
    long? OwnerGeneration,
    TimeSpan Duration,
    IReadOnlyList<CommandDiagnostic> Diagnostics);

public interface ICommandDiagnosticSink
{
    void RecordExecution(CommandExecutionTrace trace);
}

/// <summary>
/// Runtime context passed into a command's activation hook and handler.
/// </summary>
public sealed class CommandExecutionContext
{
    private readonly Func<CommandDiagnosticCode> validityChecker;

    internal CommandExecutionContext(
        CommandDescriptor descriptor,
        CommandInvocation invocation,
        IContextKeyLookup context,
        string correlationId,
        CancellationToken cancellationToken,
        Func<CommandDiagnosticCode> validityChecker)
    {
        Descriptor = descriptor;
        Invocation = invocation;
        Context = context;
        CorrelationId = correlationId;
        CancellationToken = cancellationToken;
        this.validityChecker = validityChecker;
    }

    public CommandDescriptor Descriptor { get; }
    public CommandInvocation Invocation { get; }
    public IContextKeyLookup Context { get; }
    public string CorrelationId { get; }
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Re-checks window liveness, workspace epoch, and registration generation before committing side effects.
    /// </summary>
    public bool IsStillValid(out CommandDiagnosticCode staleCode)
    {
        staleCode = validityChecker();
        return staleCode == CommandDiagnosticCode.None;
    }
}

public delegate ValueTask<object?> CommandHandler(CommandExecutionContext context);
public delegate ValueTask CommandActivationHook(CommandExecutionContext context);

/// <summary>
/// Read-only command catalog consumed by menus, command palette, and diagnostics without activating extensions.
/// </summary>
public interface ICommandCatalog
{
    long Version { get; }
    bool TryGetDescriptor(string commandId, out CommandDescriptor descriptor);
    IReadOnlyList<CommandDescriptor> Snapshot();
}

/// <summary>
/// UI-free, window-scoped command registry and execution engine.
/// Enforces owner+generation revocation, conflict detection, explicit target/epoch validation,
/// independent enablement and authorization re-checks, single-dispatch protection, and concurrency semantics.
/// </summary>
public sealed class WindowCommandPlatform : ICommandCatalog, IDisposable
{
    private const int MaxTrackedDispatchIds = 2048;

    private sealed class CommandEntry(
        CommandDescriptor descriptor,
        CommandHandler handler,
        CommandActivationHook? activateAsync,
        long token)
    {
        public CommandDescriptor Descriptor { get; } = descriptor;
        public CommandHandler Handler { get; } = handler;
        public CommandActivationHook? ActivateAsync { get; } = activateAsync;
        public long Token { get; } = token;
        public CancellationTokenSource LifetimeCts { get; } = new();

        public void CancelLifetime()
        {
            try
            {
                LifetimeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed class QueueSlot
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, CommandEntry> entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> runningDropKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueueSlot> queueSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> cancelPreviousSlots = new(StringComparer.Ordinal);
    private readonly HashSet<string> dispatchIdSet = new(StringComparer.Ordinal);
    private readonly Queue<string> dispatchIdOrder = new();

    private readonly ICommandWindowLifetime lifetime;
    private readonly IContextKeyLookup contextKeys;
    private readonly ICommandAuthorizationGuard? authorizationGuard;
    private readonly ICommandTargetValidator? targetValidator;
    private readonly ICommandDiagnosticSink? diagnosticSink;
    private readonly WhenEvaluationOptions? whenOptions;
    private readonly TimeProvider timeProvider;

    private long nextToken;
    private long nextCorrelationId;
    private long catalogVersion;
    private bool disposed;

    public WindowCommandPlatform(
        ICommandWindowLifetime lifetime,
        IContextKeyLookup contextKeys,
        ICommandAuthorizationGuard? authorizationGuard = null,
        ICommandTargetValidator? targetValidator = null,
        ICommandDiagnosticSink? diagnosticSink = null,
        WhenEvaluationOptions? whenOptions = null,
        TimeProvider? timeProvider = null)
    {
        this.lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        this.contextKeys = contextKeys ?? throw new ArgumentNullException(nameof(contextKeys));
        this.authorizationGuard = authorizationGuard;
        this.targetValidator = targetValidator;
        this.diagnosticSink = diagnosticSink;
        this.whenOptions = whenOptions;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string WindowId => lifetime.WindowId;
    public long Version => Volatile.Read(ref catalogVersion);

    public event Action<long>? CatalogChanged;

    /// <summary>
    /// Attempts to register a command.
    /// Rejects conflicts from a different owner (reporting both owners) and rejects stale generations from the same owner.
    /// Atomically replaces an older generation from the same owner when <c>newGen &gt; oldGen</c>.
    /// </summary>
    public CommandRegistrationResult TryRegister(
        CommandDescriptor descriptor,
        CommandHandler handler,
        CommandActivationHook? activateAsync = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(handler);
        descriptor.Validate();

        var commandId = descriptor.Id.Trim();
        var normalizedDescriptor = string.Equals(commandId, descriptor.Id, StringComparison.Ordinal)
            ? descriptor
            : descriptor with { Id = commandId };

        CommandEntry? replaced = null;
        long token;
        long newVersion;

        lock (gate)
        {
            if (disposed || !lifetime.IsAlive)
            {
                return new CommandRegistrationResult(
                    Succeeded: false,
                    Registration: null,
                    Diagnostic: new CommandDiagnostic(
                        CommandDiagnosticCode.WindowDisposed,
                        CommandDiagnosticSeverity.Error,
                        $"Cannot register command '{commandId}' on a disposed window scope.",
                        SourceId: commandId));
            }

            if (entries.TryGetValue(commandId, out var existing))
            {
                if (!existing.Descriptor.Owner.HasSameOwnerId(normalizedDescriptor.Owner))
                {
                    var conflictDiag = new CommandDiagnostic(
                        CommandDiagnosticCode.OwnerConflict,
                        CommandDiagnosticSeverity.Error,
                        $"Command '{commandId}' is already registered by owner '{existing.Descriptor.Owner.OwnerId}' (gen {existing.Descriptor.Owner.Generation}); rejected conflicting owner '{normalizedDescriptor.Owner.OwnerId}' (gen {normalizedDescriptor.Owner.Generation}).",
                        SourceId: commandId);
                    return new CommandRegistrationResult(
                        Succeeded: false,
                        Registration: null,
                        Diagnostic: conflictDiag,
                        ConflictingOwner: existing.Descriptor.Owner);
                }

                if (normalizedDescriptor.Owner.Generation <= existing.Descriptor.Owner.Generation)
                {
                    var staleDiag = new CommandDiagnostic(
                        CommandDiagnosticCode.StaleRegistration,
                        CommandDiagnosticSeverity.Warning,
                        $"Rejected stale or duplicate registration for command '{commandId}' from owner '{normalizedDescriptor.Owner.OwnerId}' (incoming gen {normalizedDescriptor.Owner.Generation} <= active gen {existing.Descriptor.Owner.Generation}).",
                        SourceId: commandId);
                    return new CommandRegistrationResult(
                        Succeeded: false,
                        Registration: null,
                        Diagnostic: staleDiag,
                        ConflictingOwner: existing.Descriptor.Owner);
                }

                replaced = existing;
            }

            token = ++nextToken;
            entries[commandId] = new CommandEntry(normalizedDescriptor, handler, activateAsync, token);
            newVersion = Interlocked.Increment(ref catalogVersion);
        }

        replaced?.CancelLifetime();
        NotifyCatalogChanged(newVersion);

        var registration = new GuardedRegistration(
            lifetime.WindowId,
            commandId,
            normalizedDescriptor.Owner,
            token,
            () => RevokeByToken(commandId, token));

        return new CommandRegistrationResult(Succeeded: true, Registration: registration);
    }

    public ICommandRegistration Register(
        CommandDescriptor descriptor,
        CommandHandler handler,
        CommandActivationHook? activateAsync = null)
    {
        var result = TryRegister(descriptor, handler, activateAsync);
        if (!result.Succeeded || result.Registration is null)
        {
            throw new CommandRegistrationException(
                result.Diagnostic ?? new CommandDiagnostic(
                    CommandDiagnosticCode.InvalidDescriptor,
                    CommandDiagnosticSeverity.Error,
                    $"Failed to register command '{descriptor.Id}'."),
                result.ConflictingOwner);
        }

        return result.Registration;
    }

    /// <summary>
    /// Backward-compatibility helper for migrating existing synchronous or simple built-in/legacy commands.
    /// </summary>
    public ICommandRegistration RegisterLegacy(
        string commandId,
        string title,
        string ownerId,
        Action handler,
        long generation = 1,
        CommandSourceKind source = CommandSourceKind.Builtin,
        WhenExpression? enablement = null,
        CommandConcurrencyPolicy concurrency = CommandConcurrencyPolicy.AllowConcurrent,
        CommandConcurrencyScope concurrencyScope = CommandConcurrencyScope.Command)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var descriptor = new CommandDescriptor
        {
            Id = commandId,
            Owner = new CommandOwner(ownerId, generation, source),
            Title = title,
            Enablement = enablement ?? WhenExpression.Always,
            Concurrency = concurrency,
            ConcurrencyScope = concurrencyScope,
        };

        return Register(descriptor, _ =>
        {
            handler();
            return ValueTask.FromResult<object?>(null);
        });
    }

    /// <summary>
    /// Revokes all commands owned by <paramref name="ownerId"/> with generation &lt;= <paramref name="maxGeneration"/>.
    /// Never removes a newer generation of the same owner.
    /// </summary>
    public int RevokeOwner(string ownerId, long? maxGeneration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var normalizedOwner = ownerId.Trim();

        List<CommandEntry>? removed = null;
        long newVersion = 0;

        lock (gate)
        {
            List<string>? keysToRemove = null;
            foreach (var (id, entry) in entries)
            {
                if (!entry.Descriptor.Owner.HasSameOwnerId(normalizedOwner))
                    continue;
                if (maxGeneration.HasValue && entry.Descriptor.Owner.Generation > maxGeneration.Value)
                    continue;

                keysToRemove ??= [];
                keysToRemove.Add(id);
            }

            if (keysToRemove is { Count: > 0 })
            {
                removed = new List<CommandEntry>(keysToRemove.Count);
                foreach (var id in keysToRemove)
                {
                    if (entries.Remove(id, out var entry))
                        removed.Add(entry);
                }
                newVersion = Interlocked.Increment(ref catalogVersion);
            }
        }

        if (removed is null || removed.Count == 0)
            return 0;

        foreach (var entry in removed)
            entry.CancelLifetime();

        NotifyCatalogChanged(newVersion);
        return removed.Count;
    }

    public bool TryGetDescriptor(string commandId, out CommandDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(commandId))
        {
            descriptor = null!;
            return false;
        }

        lock (gate)
        {
            if (entries.TryGetValue(commandId.Trim(), out var entry))
            {
                descriptor = entry.Descriptor;
                return true;
            }
        }

        descriptor = null!;
        return false;
    }

    public IReadOnlyList<CommandDescriptor> Snapshot()
    {
        lock (gate)
        {
            if (entries.Count == 0)
                return [];

            var list = new CommandDescriptor[entries.Count];
            int i = 0;
            foreach (var entry in entries.Values)
                list[i++] = entry.Descriptor;
            Array.Sort(list, static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            return list;
        }
    }

    public WhenEvaluationResult EvaluateEnablement(string commandId, IContextKeyLookup? context = null)
    {
        if (!TryGetDescriptor(commandId, out var descriptor))
            return WhenEvaluationResult.NotMatched;

        return descriptor.Enablement.Evaluate(context ?? contextKeys, whenOptions);
    }

    /// <summary>
    /// Executes a command through the full validation, enablement, authorization, concurrency,
    /// optional lazy activation, and post-activation re-check pipeline.
    /// </summary>
    public async ValueTask<CommandResult> ExecuteAsync(CommandInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        var startTimestamp = timeProvider.GetTimestamp();
        var commandId = invocation.CommandId?.Trim() ?? string.Empty;
        var correlationId = string.IsNullOrWhiteSpace(invocation.CorrelationId)
            ? $"cmd-{Interlocked.Increment(ref nextCorrelationId)}"
            : invocation.CorrelationId.Trim();

        CommandResult FinalizeResult(CommandResult result)
        {
            var elapsed = timeProvider.GetElapsedTime(startTimestamp);
            var finalResult = result with { Duration = elapsed };
            RecordTrace(finalResult);
            return finalResult;
        }

        if (string.IsNullOrWhiteSpace(commandId))
        {
            return FinalizeResult(new CommandResult(
                CommandResultStatus.Unknown,
                commandId,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.CommandNotFound,
                "Command identifier cannot be empty."));
        }

        // Step 0: Single-dispatch guard.
        if (!TryClaimDispatchId(invocation.DispatchId))
        {
            return FinalizeResult(new CommandResult(
                CommandResultStatus.Rejected,
                commandId,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.DuplicateDispatch,
                $"Duplicate dispatch rejected for command '{commandId}'."));
        }

        // Step 1: Window liveness, window identity, and workspace epoch check.
        var scopeStaleCode = CheckWindowAndWorkspace(invocation);
        if (scopeStaleCode != CommandDiagnosticCode.None)
        {
            return FinalizeResult(new CommandResult(
                CommandResultStatus.Stale,
                commandId,
                invocation.Origin,
                correlationId,
                scopeStaleCode,
                DescribeStaleCode(scopeStaleCode, commandId)));
        }

        // Step 2: Lookup command registration & verify pinned owner/generation.
        CommandEntry? entry;
        lock (gate)
        {
            entries.TryGetValue(commandId, out entry);
        }

        if (entry is null)
        {
            return FinalizeResult(new CommandResult(
                CommandResultStatus.Unknown,
                commandId,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.CommandNotFound,
                $"Command '{commandId}' is not registered."));
        }

        var descriptor = entry.Descriptor;
        if (!MatchesExpectedOwner(descriptor.Owner, invocation))
        {
            return FinalizeResult(new CommandResult(
                CommandResultStatus.Stale,
                commandId,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.RegistrationGenerationMismatch,
                $"Command '{commandId}' registration owner or generation changed before execution.",
                Owner: descriptor.Owner));
        }

        if (invocation.CancellationToken.IsCancellationRequested)
        {
            return FinalizeResult(new CommandResult(
                CommandResultStatus.Cancelled,
                commandId,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.Cancelled,
                $"Command '{commandId}' was cancelled before execution.",
                Owner: descriptor.Owner));
        }

        // Step 3: Validate explicit target & enablement & authorization (pre-concurrency).
        var effectiveContext = invocation.ContextOverride ?? contextKeys;
        var preCheckFailure = await ValidateExecutionGatesAsync(
            entry,
            invocation,
            effectiveContext,
            correlationId,
            isPostActivationRecheck: false,
            invocation.CancellationToken).ConfigureAwait(false);

        if (preCheckFailure is not null)
            return FinalizeResult(preCheckFailure);

        // Step 4: Concurrency gate.
        var concurrencyKey = BuildConcurrencyKey(descriptor, invocation);
        QueueSlot? acquiredQueue = null;
        CancellationTokenSource? cancelPreviousCts = null;
        bool dropKeyAcquired = false;

        try
        {
            switch (descriptor.Concurrency)
            {
                case CommandConcurrencyPolicy.DropIfRunning:
                    lock (gate)
                    {
                        if (!runningDropKeys.Add(concurrencyKey))
                        {
                            return FinalizeResult(new CommandResult(
                                CommandResultStatus.Rejected,
                                commandId,
                                invocation.Origin,
                                correlationId,
                                CommandDiagnosticCode.ConcurrencyRejected,
                                $"Command '{commandId}' is already running for concurrency key '{concurrencyKey}'.",
                                Owner: descriptor.Owner));
                        }
                        dropKeyAcquired = true;
                    }
                    break;

                case CommandConcurrencyPolicy.QueuePerKey:
                {
                    acquiredQueue = AcquireQueueSlot(concurrencyKey);
                    using var queueWaitCts = CancellationTokenSource.CreateLinkedTokenSource(
                        invocation.CancellationToken,
                        lifetime.ShutdownToken,
                        entry.LifetimeCts.Token);
                    try
                    {
                        await acquiredQueue.Semaphore.WaitAsync(queueWaitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        ReleaseQueueSlot(concurrencyKey, acquiredQueue, releaseSemaphore: false);
                        acquiredQueue = null;
                        return FinalizeResult(ClassifyCancellation(entry, invocation, correlationId));
                    }
                    break;
                }

                case CommandConcurrencyPolicy.CancelPrevious:
                {
                    CancellationTokenSource? previousCts;
                    cancelPreviousCts = new CancellationTokenSource();
                    lock (gate)
                    {
                        cancelPreviousSlots.TryGetValue(concurrencyKey, out previousCts);
                        cancelPreviousSlots[concurrencyKey] = cancelPreviousCts;
                    }

                    if (previousCts is not null)
                    {
                        try
                        {
                            previousCts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                    break;
                }
            }

            // Build linked cancellation token covering caller, window shutdown, registration revocation, and CancelPrevious.
            using var linkedCts = cancelPreviousCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(
                    invocation.CancellationToken,
                    lifetime.ShutdownToken,
                    entry.LifetimeCts.Token,
                    cancelPreviousCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(
                    invocation.CancellationToken,
                    lifetime.ShutdownToken,
                    entry.LifetimeCts.Token);

            // Re-check after waiting in queue (if queued) before activating or invoking.
            if (descriptor.Concurrency == CommandConcurrencyPolicy.QueuePerKey)
            {
                var postQueueFailure = await ValidatePostWaitOrActivationAsync(
                    entry,
                    invocation,
                    effectiveContext,
                    correlationId,
                    linkedCts.Token).ConfigureAwait(false);
                if (postQueueFailure is not null)
                    return FinalizeResult(postQueueFailure);
            }

            var executionContext = new CommandExecutionContext(
                descriptor,
                invocation,
                effectiveContext,
                correlationId,
                linkedCts.Token,
                () => CheckEntryAndScopeValidity(entry, invocation));

            // Step 5: Optional lazy activation hook, followed by full re-check!
            if (entry.ActivateAsync is not null)
            {
                await entry.ActivateAsync(executionContext).ConfigureAwait(false);

                var postActivationFailure = await ValidatePostWaitOrActivationAsync(
                    entry,
                    invocation,
                    effectiveContext,
                    correlationId,
                    linkedCts.Token).ConfigureAwait(false);
                if (postActivationFailure is not null)
                    return FinalizeResult(postActivationFailure);
            }

            // Step 6: Execute command handler.
            var value = await entry.Handler(executionContext).ConfigureAwait(false);

            // If cancellation occurred cleanly inside handler without throwing, honor cancellation/staleness.
            if (linkedCts.IsCancellationRequested)
                return FinalizeResult(ClassifyCancellation(entry, invocation, correlationId, cancelPreviousCts));

            return FinalizeResult(new CommandResult(
                CommandResultStatus.Completed,
                commandId,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.None,
                Value: value,
                Owner: descriptor.Owner));
        }
        catch (OperationCanceledException)
        {
            return FinalizeResult(ClassifyCancellation(entry, invocation, correlationId, cancelPreviousCts));
        }
        catch (Exception ex)
        {
            return FinalizeResult(new CommandResult(
                CommandResultStatus.Failed,
                commandId,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.ExecutionFailed,
                $"Command '{commandId}' failed with {ex.GetType().Name}.",
                Owner: descriptor.Owner,
                Exception: ex));
        }
        finally
        {
            if (dropKeyAcquired)
            {
                lock (gate)
                {
                    runningDropKeys.Remove(concurrencyKey);
                }
            }

            if (acquiredQueue is not null)
                ReleaseQueueSlot(concurrencyKey, acquiredQueue, releaseSemaphore: true);

            if (cancelPreviousCts is not null)
            {
                lock (gate)
                {
                    if (cancelPreviousSlots.TryGetValue(concurrencyKey, out var current) &&
                        ReferenceEquals(current, cancelPreviousCts))
                    {
                        cancelPreviousSlots.Remove(concurrencyKey);
                    }
                }
                cancelPreviousCts.Dispose();
            }
        }
    }

    public void Dispose()
    {
        List<CommandEntry> toCancel;
        List<CancellationTokenSource> cancelSlots;
        long newVersion;

        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            toCancel = new List<CommandEntry>(entries.Values);
            entries.Clear();
            cancelSlots = new List<CancellationTokenSource>(cancelPreviousSlots.Values);
            cancelPreviousSlots.Clear();
            newVersion = Interlocked.Increment(ref catalogVersion);
        }

        foreach (var entry in toCancel)
            entry.CancelLifetime();

        foreach (var cts in cancelSlots)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        NotifyCatalogChanged(newVersion);
    }

    private async ValueTask<CommandResult?> ValidatePostWaitOrActivationAsync(
        CommandEntry entry,
        CommandInvocation invocation,
        IContextKeyLookup effectiveContext,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var staleCode = CheckEntryAndScopeValidity(entry, invocation);
        if (staleCode != CommandDiagnosticCode.None)
        {
            return new CommandResult(
                CommandResultStatus.Stale,
                entry.Descriptor.Id,
                invocation.Origin,
                correlationId,
                staleCode,
                DescribeStaleCode(staleCode, entry.Descriptor.Id),
                Owner: entry.Descriptor.Owner);
        }

        return await ValidateExecutionGatesAsync(
            entry,
            invocation,
            effectiveContext,
            correlationId,
            isPostActivationRecheck: true,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<CommandResult?> ValidateExecutionGatesAsync(
        CommandEntry entry,
        CommandInvocation invocation,
        IContextKeyLookup effectiveContext,
        string correlationId,
        bool isPostActivationRecheck,
        CancellationToken cancellationToken)
    {
        var descriptor = entry.Descriptor;

        // Target validation (explicit target must remain valid; never redirect silently).
        if (descriptor.RequiresActiveTarget && invocation.Target is null)
        {
            return new CommandResult(
                CommandResultStatus.Stale,
                descriptor.Id,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.TargetStale,
                $"Command '{descriptor.Id}' requires an active target.",
                Owner: descriptor.Owner);
        }

        if (targetValidator is not null && (invocation.Target is not null || descriptor.RequiresActiveTarget))
        {
            var targetResult = await targetValidator.ValidateTargetAsync(descriptor, invocation, cancellationToken).ConfigureAwait(false);
            if (!targetResult.IsValid)
            {
                return new CommandResult(
                    CommandResultStatus.Stale,
                    descriptor.Id,
                    invocation.Origin,
                    correlationId,
                    targetResult.Code == CommandDiagnosticCode.None ? CommandDiagnosticCode.TargetStale : targetResult.Code,
                    targetResult.Reason ?? $"Target for command '{descriptor.Id}' is stale or unavailable.",
                    Owner: descriptor.Owner);
            }
        }

        // Independent command enablement check (cannot be bypassed by menu visibility).
        var enablementResult = descriptor.Enablement.Evaluate(effectiveContext, whenOptions);
        if (enablementResult.HasErrors)
        {
            return new CommandResult(
                CommandResultStatus.Disabled,
                descriptor.Id,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.EnablementExpressionInvalid,
                $"Command '{descriptor.Id}' is disabled because its enablement expression is invalid.",
                Owner: descriptor.Owner,
                Diagnostics: enablementResult.Diagnostics);
        }

        if (!enablementResult.IsMatch)
        {
            return new CommandResult(
                CommandResultStatus.Disabled,
                descriptor.Id,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.CommandDisabled,
                $"Command '{descriptor.Id}' is currently disabled.",
                Owner: descriptor.Owner);
        }

        // Service-side authorization / trust / write-permission re-check.
        if (authorizationGuard is not null)
        {
            var authDecision = await authorizationGuard.AuthorizeAsync(
                new CommandAuthorizationRequest(descriptor, invocation, effectiveContext, isPostActivationRecheck),
                cancellationToken).ConfigureAwait(false);
            if (!authDecision.IsAllowed)
            {
                return new CommandResult(
                    CommandResultStatus.Unauthorized,
                    descriptor.Id,
                    invocation.Origin,
                    correlationId,
                    authDecision.Code == CommandDiagnosticCode.None ? CommandDiagnosticCode.Unauthorized : authDecision.Code,
                    authDecision.Reason ?? $"Command '{descriptor.Id}' is not authorized to execute.",
                    Owner: descriptor.Owner);
            }
        }
        else if (descriptor.RequiresWorkspaceTrust)
        {
            // Fail closed if workspace trust is required and no authorization guard was configured!
            return new CommandResult(
                CommandResultStatus.Unauthorized,
                descriptor.Id,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.WorkspaceUntrusted,
                $"Command '{descriptor.Id}' requires explicit authorization/workspace trust verification.",
                Owner: descriptor.Owner);
        }

        return null;
    }

    private CommandResult ClassifyCancellation(
        CommandEntry entry,
        CommandInvocation invocation,
        string correlationId,
        CancellationTokenSource? cancelPreviousCts = null)
    {
        if (invocation.CancellationToken.IsCancellationRequested ||
            (cancelPreviousCts is not null && cancelPreviousCts.IsCancellationRequested))
        {
            return new CommandResult(
                CommandResultStatus.Cancelled,
                entry.Descriptor.Id,
                invocation.Origin,
                correlationId,
                CommandDiagnosticCode.Cancelled,
                $"Command '{entry.Descriptor.Id}' was cancelled.",
                Owner: entry.Descriptor.Owner);
        }

        var staleCode = CheckEntryAndScopeValidity(entry, invocation);
        if (staleCode != CommandDiagnosticCode.None)
        {
            return new CommandResult(
                CommandResultStatus.Stale,
                entry.Descriptor.Id,
                invocation.Origin,
                correlationId,
                staleCode,
                DescribeStaleCode(staleCode, entry.Descriptor.Id),
                Owner: entry.Descriptor.Owner);
        }

        return new CommandResult(
            CommandResultStatus.Cancelled,
            entry.Descriptor.Id,
            invocation.Origin,
            correlationId,
            CommandDiagnosticCode.Cancelled,
            $"Command '{entry.Descriptor.Id}' was cancelled.",
            Owner: entry.Descriptor.Owner);
    }

    private CommandDiagnosticCode CheckWindowAndWorkspace(CommandInvocation invocation)
    {
        lock (gate)
        {
            if (disposed)
                return CommandDiagnosticCode.WindowDisposed;
        }

        if (!lifetime.IsAlive)
            return CommandDiagnosticCode.WindowDisposed;

        if (!string.Equals(invocation.WindowId, lifetime.WindowId, StringComparison.Ordinal))
            return CommandDiagnosticCode.WindowMismatch;

        if (invocation.WorkspaceEpoch != lifetime.WorkspaceEpoch)
            return CommandDiagnosticCode.WorkspaceEpochMismatch;

        return CommandDiagnosticCode.None;
    }

    private CommandDiagnosticCode CheckEntryAndScopeValidity(CommandEntry entry, CommandInvocation invocation)
    {
        var scopeCode = CheckWindowAndWorkspace(invocation);
        if (scopeCode != CommandDiagnosticCode.None)
            return scopeCode;

        lock (gate)
        {
            if (!entries.TryGetValue(entry.Descriptor.Id, out var current) || current.Token != entry.Token)
                return CommandDiagnosticCode.RegistrationGenerationMismatch;
        }

        return CommandDiagnosticCode.None;
    }

    private static bool MatchesExpectedOwner(CommandOwner actual, CommandInvocation invocation)
    {
        if (!string.IsNullOrWhiteSpace(invocation.ExpectedOwnerId) &&
            !actual.HasSameOwnerId(invocation.ExpectedOwnerId.Trim()))
        {
            return false;
        }

        if (invocation.ExpectedOwnerGeneration.HasValue &&
            actual.Generation != invocation.ExpectedOwnerGeneration.Value)
        {
            return false;
        }

        return true;
    }

    private string BuildConcurrencyKey(CommandDescriptor descriptor, CommandInvocation invocation)
    {
        var group = string.IsNullOrWhiteSpace(descriptor.ConcurrencyGroupKey)
            ? descriptor.Id
            : descriptor.ConcurrencyGroupKey.Trim();

        return descriptor.ConcurrencyScope switch
        {
            CommandConcurrencyScope.Window => $"win:{lifetime.WindowId}:{group}",
            CommandConcurrencyScope.Document => $"doc:{invocation.Target?.DocumentId ?? invocation.Target?.SessionId ?? invocation.Target?.ResourceUri ?? "active"}:{group}",
            CommandConcurrencyScope.View => $"view:{invocation.Target?.ViewId ?? invocation.Target?.EditorId ?? "active"}:{group}",
            CommandConcurrencyScope.Group => $"group:{invocation.Target?.GroupId ?? "active"}:{group}",
            CommandConcurrencyScope.Custom => $"custom:{group}",
            _ => $"cmd:{group}",
        };
    }

    private bool TryClaimDispatchId(string? dispatchId)
    {
        if (string.IsNullOrWhiteSpace(dispatchId))
            return true;

        var normalized = dispatchId.Trim();
        lock (gate)
        {
            if (!dispatchIdSet.Add(normalized))
                return false;

            dispatchIdOrder.Enqueue(normalized);
            while (dispatchIdOrder.Count > MaxTrackedDispatchIds)
            {
                var evicted = dispatchIdOrder.Dequeue();
                dispatchIdSet.Remove(evicted);
            }
            return true;
        }
    }

    private QueueSlot AcquireQueueSlot(string key)
    {
        lock (gate)
        {
            if (!queueSlots.TryGetValue(key, out var slot))
            {
                slot = new QueueSlot();
                queueSlots[key] = slot;
            }
            slot.RefCount++;
            return slot;
        }
    }

    private void ReleaseQueueSlot(string key, QueueSlot slot, bool releaseSemaphore)
    {
        if (releaseSemaphore)
            slot.Semaphore.Release();

        bool shouldDispose = false;
        lock (gate)
        {
            slot.RefCount--;
            if (slot.RefCount <= 0 &&
                queueSlots.TryGetValue(key, out var existing) &&
                ReferenceEquals(existing, slot))
            {
                queueSlots.Remove(key);
                shouldDispose = true;
            }
        }

        if (shouldDispose)
            slot.Semaphore.Dispose();
    }

    private void RevokeByToken(string commandId, long token)
    {
        CommandEntry? removed = null;
        long newVersion = 0;

        lock (gate)
        {
            if (entries.TryGetValue(commandId, out var existing) && existing.Token == token)
            {
                entries.Remove(commandId);
                removed = existing;
                newVersion = Interlocked.Increment(ref catalogVersion);
            }
        }

        if (removed is not null)
        {
            removed.CancelLifetime();
            NotifyCatalogChanged(newVersion);
        }
    }

    private void RecordTrace(CommandResult result)
    {
        var sink = diagnosticSink;
        if (sink is null)
            return;

        try
        {
            sink.RecordExecution(new CommandExecutionTrace(
                result.CorrelationId,
                result.CommandId,
                result.Origin,
                result.Status,
                result.DiagnosticCode,
                result.Owner?.OwnerId,
                result.Owner?.Generation,
                result.Duration,
                result.EffectiveDiagnostics));
        }
        catch
        {
            // Diagnostic sink failures must never affect command results.
        }
    }

    private void NotifyCatalogChanged(long version)
    {
        var handlers = CatalogChanged;
        if (handlers is null)
            return;

        foreach (Action<long> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(version);
            }
            catch
            {
                // Subscriber exceptions do not roll back committed registry changes.
            }
        }
    }

    private static string DescribeStaleCode(CommandDiagnosticCode code, string commandId) => code switch
    {
        CommandDiagnosticCode.WindowDisposed => $"Window scope is disposed; rejected late command '{commandId}'.",
        CommandDiagnosticCode.WindowMismatch => $"Invocation window mismatch for command '{commandId}'.",
        CommandDiagnosticCode.WorkspaceEpochMismatch => $"Workspace epoch changed; rejected stale command '{commandId}'.",
        CommandDiagnosticCode.RegistrationGenerationMismatch => $"Command '{commandId}' was unloaded or replaced by a newer generation.",
        _ => $"Command '{commandId}' is stale.",
    };
}
