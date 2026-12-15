using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Foundation;

public enum WindowClosePhase
{
    Idle = 0,
    Preparing = 1,
    Confirming = 2,
    Committing = 3,
    Disposed = 4,
}

public enum WindowCloseDecision
{
    Proceed = 0,
    Cancel = 1,
    NeedsConfirmation = 2,
}

public sealed record WindowCloseContext(
    WindowId WindowId,
    long WindowEpoch,
    bool Force,
    CancellationToken CancellationToken);

/// <summary>
/// Staged window-close participant hook (e.g., dirty documents, active save leases, or running host commands).
/// </summary>
public interface IWindowCloseParticipant
{
    string ParticipantId { get; }
    ValueTask<WindowCloseDecision> PrepareCloseAsync(WindowCloseContext context);
    void OnCloseCancelled(WindowCloseContext context);
    ValueTask OnCloseCommittedAsync(WindowCloseContext context);
}

/// <summary>
/// Explicit top-level application scope owning profiles, leased workspaces, and windows.
/// Replaces any implicit global singleton or service locator.
/// </summary>
public sealed class ApplicationScope : LifetimeScope
{
    private readonly Lock registryGate = new();
    private readonly Dictionary<string, ProfileScope> profiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkspaceScope> workspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<WindowId, WindowScope> windows = [];

    public ApplicationScope(IDiagnosticSink? diagnostics = null, ApplicationId? id = null, UiLocaleSnapshot? displayLocale = null, UiLocalizer? localizer = null)
        : base((id ?? ApplicationId.CreateNew()).Value, "application", parent: null, diagnostics ?? new InMemoryDiagnosticSink())
    {
        Id = new ApplicationId(ScopeId);
        Localizer = localizer;
        DisplayLocale = localizer?.Locale ?? displayLocale ?? new(UiLocaleResolver.Auto, null, UiLocaleResolver.English, UiLocaleSource.System, UiLocaleFallback.None);
        Activation = new ActivationCoordinator(Diagnostics);
        RegisterAsyncDisposable(Activation, "activation_coordinator");
    }

    public ApplicationId Id { get; }
    public ActivationCoordinator Activation { get; }
    public UiLocaleSnapshot DisplayLocale { get; }
    public UiLocalizer? Localizer { get; }

    public int ActiveWindowCount
    {
        get
        {
            lock (registryGate)
                return windows.Count;
        }
    }

    public int ActiveWorkspaceCount
    {
        get
        {
            lock (registryGate)
                return workspaces.Count;
        }
    }

    public ProfileScope GetOrCreateProfile(string profileDirectory, bool isEphemeral = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        ThrowIfNotActive();

        var fullPath = Path.GetFullPath(profileDirectory);
        var key = NormalizePathKey(fullPath);

        lock (registryGate)
        {
            ThrowIfNotActive();
            if (profiles.TryGetValue(key, out var existing) && existing.IsActive)
                return existing;

            var created = new ProfileScope(this, fullPath, isEphemeral);
            profiles[key] = created;
            created.RegisterCleanup(() =>
            {
                lock (registryGate)
                {
                    if (profiles.TryGetValue(key, out var current) && ReferenceEquals(current, created))
                        profiles.Remove(key);
                }
            }, "profile_registry_entry");
            return created;
        }
    }

    /// <summary>
    /// Acquires a reference-counted lease on a workspace scope. Multiple windows opening the same
    /// canonical workspace path share the same <see cref="WorkspaceScope"/> until the last lease is released.
    /// </summary>
    public WorkspaceLease AcquireWorkspaceLease(string? workspaceRootPath, string? ownerWindowId = null)
    {
        ThrowIfNotActive();

        var canonicalPath = string.IsNullOrWhiteSpace(workspaceRootPath)
            ? null
            : Path.GetFullPath(workspaceRootPath);
        var key = canonicalPath is null
            ? $"bare:{Guid.NewGuid():N}"
            : NormalizePathKey(canonicalPath);

        lock (registryGate)
        {
            ThrowIfNotActive();
            if (!workspaces.TryGetValue(key, out var workspace) || !workspace.IsActive)
            {
                workspace = new WorkspaceScope(this, canonicalPath, key, () =>
                {
                    lock (registryGate)
                    {
                        if (workspaces.TryGetValue(key, out var current) && ReferenceEquals(current, workspace))
                            workspaces.Remove(key);
                    }
                });
                workspaces[key] = workspace;
            }

            return workspace.AddLease(ownerWindowId);
        }
    }

    public WindowScope CreateWindowScope(
        ProfileScope profile,
        WorkspaceLease? workspaceLease = null,
        WindowId? windowId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ThrowIfNotActive();

        if (!ReferenceEquals(profile.Parent, this))
            throw new InvalidOperationException("ProfileScope does not belong to this ApplicationScope.");

        var window = new WindowScope(this, profile, workspaceLease, windowId);
        lock (registryGate)
        {
            ThrowIfNotActive();
            windows[window.Id] = window;
        }

        window.RegisterCleanup(() =>
        {
            lock (registryGate)
                windows.Remove(window.Id);
        }, "window_registry_entry");

        return window;
    }

    public bool TryGetWindow(WindowId id, out WindowScope? window)
    {
        lock (registryGate)
            return windows.TryGetValue(id, out window);
    }

    public IReadOnlyList<WindowScope> GetWindowsSnapshot()
    {
        lock (registryGate)
            return [.. windows.Values];
    }

    private void ThrowIfNotActive()
    {
        if (!IsActive)
            throw new ObjectDisposedException(nameof(ApplicationScope));
    }

    private static string NormalizePathKey(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            return trimmed.ToUpperInvariant();
        return trimmed;
    }
}

public sealed class ProfileScope : LifetimeScope
{
    internal ProfileScope(ApplicationScope application, string profileDirectory, bool isEphemeral)
        : base(ProfileId.FromKey(profileDirectory).Value, "profile", application, application.Diagnostics)
    {
        Id = new ProfileId(ScopeId);
        ProfileDirectory = profileDirectory;
        AnonymousProfileId = DiagnosticSanitizer.AnonymizePath(profileDirectory) ?? ScopeId;
        IsEphemeral = isEphemeral;
    }

    public ProfileId Id { get; }
    public string ProfileDirectory { get; }
    public string AnonymousProfileId { get; }
    public bool IsEphemeral { get; }
}

/// <summary>
/// Reference-counted workspace lifetime scope. Disposes automatically when the last window lease is released.
/// </summary>
public sealed class WorkspaceScope : LifetimeScope
{
    private readonly Lock leaseGate = new();
    private readonly Action onDetached;
    private int activeLeases;

    internal WorkspaceScope(ApplicationScope application, string? workspaceRootPath, string canonicalKey, Action onDetached)
        : base(WorkspaceId.FromCanonicalKey(canonicalKey).Value, "workspace", application, application.Diagnostics)
    {
        Id = new WorkspaceId(ScopeId);
        WorkspaceRootPath = workspaceRootPath;
        AnonymousWorkspaceId = workspaceRootPath is null
            ? $"bare:{DiagnosticSanitizer.ComputeShortHash(canonicalKey)}"
            : DiagnosticSanitizer.AnonymizePath(workspaceRootPath) ?? ScopeId;
        this.onDetached = onDetached;
    }

    public WorkspaceId Id { get; }
    public string? WorkspaceRootPath { get; }
    public string AnonymousWorkspaceId { get; }

    public int ActiveLeaseCount
    {
        get
        {
            lock (leaseGate)
                return activeLeases;
        }
    }

    internal WorkspaceLease AddLease(string? ownerWindowId)
    {
        lock (leaseGate)
        {
            if (!IsActive)
                throw new ObjectDisposedException(nameof(WorkspaceScope));
            activeLeases++;
            Diagnostics.RecordEvent(
                DiagnosticCategories.Workspace,
                "workspace.lease_acquired",
                DiagnosticSeverity.Debug,
                ScopeId,
                Epoch,
                anonymousTargetId: ownerWindowId ?? AnonymousWorkspaceId,
                count: activeLeases);
        }

        return new WorkspaceLease(this, ownerWindowId);
    }

    internal ValueTask ReleaseLeaseAsync(string? ownerWindowId)
    {
        bool shouldDispose = false;
        int remaining;
        lock (leaseGate)
        {
            if (activeLeases > 0)
                activeLeases--;
            remaining = activeLeases;
            shouldDispose = remaining == 0 && IsActive;
            if (shouldDispose)
                onDetached();
        }

        Diagnostics.RecordEvent(
            DiagnosticCategories.Workspace,
            "workspace.lease_released",
            DiagnosticSeverity.Debug,
            ScopeId,
            Epoch,
            anonymousTargetId: ownerWindowId ?? AnonymousWorkspaceId,
            count: remaining);

        return shouldDispose ? DisposeAsync() : ValueTask.CompletedTask;
    }

    protected override void OnStopping()
    {
        onDetached();
    }
}

public sealed class WorkspaceLease : IAsyncDisposable, IDisposable
{
    private readonly string? ownerWindowId;
    private int released;

    internal WorkspaceLease(WorkspaceScope workspace, string? ownerWindowId)
    {
        Workspace = workspace;
        this.ownerWindowId = ownerWindowId;
    }

    public WorkspaceScope Workspace { get; }
    public bool IsReleased => Volatile.Read(ref released) != 0;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
            return ValueTask.CompletedTask;
        return Workspace.ReleaseLeaseAsync(ownerWindowId);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) != 0)
            return;
        _ = Workspace.ReleaseLeaseAsync(ownerWindowId);
    }
}

/// <summary>
/// Window-scoped lifetime owning UI epoch, workspace epoch, staged close protocol,
/// observed tasks, and revocable window resources.
/// </summary>
public sealed class WindowScope : LifetimeScope
{
    private readonly Lock windowGate = new();
    private readonly List<IWindowCloseParticipant> closeParticipants = [];
    private WorkspaceLease? workspaceLease;
    private long workspaceEpoch = 1;
    private WindowClosePhase closePhase = WindowClosePhase.Idle;
    private Action? stoppingCallback;

    internal WindowScope(
        ApplicationScope application,
        ProfileScope profile,
        WorkspaceLease? initialWorkspaceLease,
        WindowId? windowId = null)
        : base((windowId ?? WindowId.CreateNew()).Value, "window", application, application.Diagnostics)
    {
        Application = application;
        Profile = profile;
        Id = new WindowId(ScopeId);
        workspaceLease = initialWorkspaceLease;
    }

    public ApplicationScope Application { get; }
    public ProfileScope Profile { get; }
    public WindowId Id { get; }
    public long WindowEpoch => Epoch;
    public long WorkspaceEpoch => Interlocked.Read(ref workspaceEpoch);

    public WorkspaceLease? WorkspaceLease
    {
        get
        {
            lock (windowGate)
                return workspaceLease;
        }
    }

    public WorkspaceScope? Workspace => WorkspaceLease?.Workspace;

    public WindowClosePhase ClosePhase
    {
        get
        {
            lock (windowGate)
                return closePhase;
        }
    }

    public IDisposable RegisterStoppingCallback(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (windowGate)
        {
            if (IsDisposingOrDisposed)
            {
                callback();
                return NoopDisposable.Instance;
            }
            stoppingCallback += callback;
        }

        return new ActionDisposable(() =>
        {
            lock (windowGate)
                stoppingCallback -= callback;
        });
    }

    public IDisposable RegisterCloseParticipant(IWindowCloseParticipant participant)
    {
        ArgumentNullException.ThrowIfNull(participant);
        lock (windowGate)
        {
            if (IsDisposingOrDisposed)
                return NoopDisposable.Instance;
            closeParticipants.Add(participant);
        }

        return new ActionDisposable(() =>
        {
            lock (windowGate)
                closeParticipants.Remove(participant);
        });
    }

    /// <summary>
    /// Attaches a new workspace lease, advances <see cref="WorkspaceEpoch"/>, and returns the previous lease
    /// so the caller can release it cleanly.
    /// </summary>
    public WorkspaceLease? SwapWorkspaceLease(WorkspaceLease? nextLease) =>
        SwapWorkspaceLeaseAtomic(nextLease).PreviousLease;

    /// <summary>
    /// Atomically attaches a new workspace lease and advances <see cref="WorkspaceEpoch"/> under the window lock,
    /// returning the exact epoch and workspace identity assigned to this transition.
    /// </summary>
    public (WorkspaceLease? PreviousLease, long WorkspaceEpoch, WorkspaceId? WorkspaceId) SwapWorkspaceLeaseAtomic(
        WorkspaceLease? nextLease)
    {
        WorkspaceLease? previous;
        long nextEpoch;
        WorkspaceId? activeId;

        lock (windowGate)
        {
            if (IsDisposingOrDisposed)
            {
                nextLease?.Dispose();
                return (null, Interlocked.Read(ref workspaceEpoch), null);
            }

            previous = workspaceLease;
            workspaceLease = nextLease;
            nextEpoch = Interlocked.Increment(ref workspaceEpoch);
            activeId = nextLease?.Workspace.Id;
        }

        Diagnostics.RecordEvent(
            DiagnosticCategories.Window,
            "window.workspace_switched",
            DiagnosticSeverity.Info,
            ScopeId,
            nextEpoch,
            anonymousTargetId: nextLease?.Workspace.AnonymousWorkspaceId);
        return (previous, nextEpoch, activeId);
    }

    public bool TryBeginClosePrepare()
    {
        lock (windowGate)
        {
            if (IsDisposingOrDisposed || closePhase != WindowClosePhase.Idle)
                return false;
            closePhase = WindowClosePhase.Preparing;
        }

        Diagnostics.RecordEvent(DiagnosticCategories.Close, "close.preparing", DiagnosticSeverity.Debug, ScopeId, WindowEpoch);
        return true;
    }

    public bool TryEnterCloseConfirmation()
    {
        lock (windowGate)
        {
            if (IsDisposingOrDisposed || closePhase != WindowClosePhase.Preparing)
                return false;
            closePhase = WindowClosePhase.Confirming;
        }

        Diagnostics.RecordEvent(DiagnosticCategories.Close, "close.confirming", DiagnosticSeverity.Debug, ScopeId, WindowEpoch);
        return true;
    }

    /// <summary>
    /// Cancels an in-progress close request without revoking any window resources, commands, or subscriptions.
    /// </summary>
    public bool CancelPendingClose()
    {
        IWindowCloseParticipant[] participants;
        lock (windowGate)
        {
            if (closePhase is not (WindowClosePhase.Preparing or WindowClosePhase.Confirming))
                return false;
            closePhase = WindowClosePhase.Idle;
            participants = [.. closeParticipants];
        }

        var context = new WindowCloseContext(Id, WindowEpoch, Force: false, CancellationToken.None);
        for (int i = 0; i < participants.Length; i++)
        {
            try
            {
                participants[i].OnCloseCancelled(context);
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.Close,
                    "close.cancel_hook_failed",
                    ex,
                    ScopeId,
                    WindowEpoch,
                    anonymousTargetId: participants[i].ParticipantId);
            }
        }

        Diagnostics.RecordEvent(DiagnosticCategories.Close, "close.cancelled", DiagnosticSeverity.Info, ScopeId, WindowEpoch);
        return true;
    }

    /// <summary>
    /// Commits a close decision and starts observable asynchronous teardown.
    /// </summary>
    public Task CommitCloseAsync(bool force = false)
    {
        IWindowCloseParticipant[] participants;
        lock (windowGate)
        {
            if (closePhase is WindowClosePhase.Committing or WindowClosePhase.Disposed)
                return DisposalTask;
            closePhase = WindowClosePhase.Committing;
            participants = [.. closeParticipants];
        }

        Diagnostics.RecordEvent(DiagnosticCategories.Close, "close.committed", DiagnosticSeverity.Info, ScopeId, WindowEpoch);
        return CommitCloseInternalAsync(participants, force);
    }

    /// <summary>
    /// Executes the full staged close protocol:
    /// RequestClose -> Prepare -> (optional Confirm) -> Commit -> Dispose.
    /// Cancelling never disposes or revokes any window resources.
    /// </summary>
    public async Task<bool> RequestCloseAsync(
        Func<WindowCloseContext, ValueTask<bool>>? confirmAsync = null,
        bool force = false,
        CancellationToken cancellation = default)
    {
        if (!TryBeginClosePrepare())
            return ClosePhase is WindowClosePhase.Committing or WindowClosePhase.Disposed;

        var context = new WindowCloseContext(Id, WindowEpoch, force, cancellation);
        IWindowCloseParticipant[] participants;
        lock (windowGate)
            participants = [.. closeParticipants];

        bool needsConfirmation = false;
        try
        {
            for (int i = 0; i < participants.Length; i++)
            {
                var decision = await participants[i].PrepareCloseAsync(context).ConfigureAwait(false);
                if (!force && decision == WindowCloseDecision.Cancel)
                {
                    CancelPendingClose();
                    return false;
                }
                if (!force && decision == WindowCloseDecision.NeedsConfirmation)
                {
                    needsConfirmation = true;
                }
            }

            if (needsConfirmation && !force)
            {
                if (!TryEnterCloseConfirmation())
                {
                    CancelPendingClose();
                    return false;
                }

                bool confirmed = confirmAsync is not null && await confirmAsync(context).ConfigureAwait(false);
                if (!confirmed)
                {
                    CancelPendingClose();
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(DiagnosticCategories.Close, "close.prepare_failed", ex, ScopeId, WindowEpoch);
            CancelPendingClose();
            return false;
        }

        await CommitCloseAsync(force).ConfigureAwait(false);
        return true;
    }

    protected override void OnStopping()
    {
        Action? callbacks;
        lock (windowGate)
        {
            if (closePhase != WindowClosePhase.Disposed)
                closePhase = WindowClosePhase.Committing;
            callbacks = stoppingCallback;
            stoppingCallback = null;
        }

        // Advance epoch so any late async work targeting the previous epoch is rejected.
        AdvanceEpoch();

        if (callbacks is not null)
        {
            foreach (var handler in callbacks.GetInvocationList())
            {
                try
                {
                    ((Action)handler)();
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(DiagnosticCategories.Window, "window.stopping_callback_failed", ex, ScopeId, WindowEpoch);
                }
            }
        }
    }

    protected override async ValueTask OnDisposingAsync()
    {
        WorkspaceLease? leaseToRelease;
        lock (windowGate)
        {
            leaseToRelease = workspaceLease;
            workspaceLease = null;
            closeParticipants.Clear();
        }

        await Application.Activation.DeactivateScopeAsync(ScopeId).ConfigureAwait(false);

        if (leaseToRelease is not null)
            await leaseToRelease.DisposeAsync().ConfigureAwait(false);

        lock (windowGate)
            closePhase = WindowClosePhase.Disposed;
    }

    private async Task CommitCloseInternalAsync(IWindowCloseParticipant[] participants, bool force)
    {
        var context = new WindowCloseContext(Id, WindowEpoch, force, CancellationToken.None);
        for (int i = participants.Length - 1; i >= 0; i--)
        {
            try
            {
                await participants[i].OnCloseCommittedAsync(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.Close,
                    "close.commit_hook_failed",
                    ex,
                    ScopeId,
                    WindowEpoch,
                    anonymousTargetId: participants[i].ParticipantId);
            }
        }

        await DisposeAsync().ConfigureAwait(false);
    }
}
