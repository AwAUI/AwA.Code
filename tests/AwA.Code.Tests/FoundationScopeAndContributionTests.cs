using AwA.Code.Core.Foundation;

namespace AwA.Code.Tests;

public sealed class FoundationScopeAndContributionTests
{
    [Fact]
    public async Task ScopedLifetimes_DisposeInReverseOrder_AreIdempotent_AndRefCountSharedWorkspaceLeases()
    {
        var sink = new InMemoryDiagnosticSink();
        var events = new List<string>();
        var lockObj = new Lock();
        void Record(string step)
        {
            lock (lockObj)
                events.Add(step);
        }

        await using var app = new ApplicationScope(sink);
        var profile = app.GetOrCreateProfile(Path.Combine(Path.GetTempPath(), $"awacode-prof-{Guid.NewGuid():N}"));
        var sharedWorkspacePath = Path.Combine(Path.GetTempPath(), $"awacode-ws-{Guid.NewGuid():N}");

        var lease1 = app.AcquireWorkspaceLease(sharedWorkspacePath, "win-1");
        var lease2 = app.AcquireWorkspaceLease(sharedWorkspacePath, "win-2");
        Assert.Same(lease1.Workspace, lease2.Workspace);
        Assert.Equal(2, lease1.Workspace.ActiveLeaseCount);
        Assert.Equal(1, app.ActiveWorkspaceCount);

        var win1 = app.CreateWindowScope(profile, lease1);
        var win2 = app.CreateWindowScope(profile, lease2);
        Assert.Equal(2, app.ActiveWindowCount);

        var workspaceDisposed = false;
        lease1.Workspace.RegisterCleanup(() => workspaceDisposed = true, "ws_marker");

        win1.RegisterCleanup(() => Record("first-sync"), "r1");
        win1.RegisterAsyncCleanup(async () =>
        {
            await Task.Delay(10);
            Record("second-async");
        }, "r2");
        win1.RegisterCleanup(() => Record("third-sync"), "r3");

        // Closing window 1 must dispose its resources in strict reverse order, be idempotent,
        // and keep the shared WorkspaceScope alive while window 2 still holds a lease.
        await win1.DisposeAsync();
        await win1.DisposeAsync(); // duplicate dispose is idempotent

        Assert.Equal(["third-sync", "second-async", "first-sync"], events);
        Assert.Equal(LifetimeState.Disposed, win1.State);
        Assert.True(win1.LifetimeToken.IsCancellationRequested);
        Assert.Equal(1, app.ActiveWindowCount);
        Assert.True(lease2.Workspace.IsActive);
        Assert.False(workspaceDisposed);
        Assert.Equal(1, lease2.Workspace.ActiveLeaseCount);

        // Closing window 2 releases the final lease and disposes the shared WorkspaceScope.
        await win2.DisposeAsync();
        await lease2.Workspace.DisposalTask;

        Assert.True(workspaceDisposed);
        Assert.Equal(0, lease2.Workspace.ActiveLeaseCount);
        Assert.Equal(0, app.ActiveWorkspaceCount);
        Assert.Equal(0, app.ActiveWindowCount);
    }

    [Fact]
    public void ContributionRegistry_RejectsConflictNamingBothOwners_AndPreventsStaleGenerationRevocation()
    {
        var sink = new InMemoryDiagnosticSink();
        var registry = new ContributionRegistry<string>("win-1", sink);
        var key = new ContributionKey("command", "demo.sort");

        var handleA = registry.Register(key, "ext.alpha", generation: 1, "Alpha Sort");

        // Duplicate registration by another owner must fail naming both owners.
        var conflict = Assert.Throws<ContributionConflictException>(() =>
            registry.Register(key, "ext.beta", generation: 1, "Beta Sort"));
        Assert.Equal("ext.alpha", conflict.ExistingOwnerId);
        Assert.Equal("ext.beta", conflict.IncomingOwnerId);
        Assert.Contains("ext.alpha", conflict.Message, StringComparison.Ordinal);
        Assert.Contains("ext.beta", conflict.Message, StringComparison.Ordinal);

        // Revoke alpha gen 1, then register beta gen 2 under the same key.
        handleA.Dispose();
        Assert.True(handleA.IsRevoked);
        Assert.False(registry.TryGet(key, out _));

        var handleB = registry.Register(key, "ext.beta", generation: 2, "Beta Sort v2");

        // Duplicate dispose of alpha's old handle and mismatched generation revocations MUST NOT revoke beta gen 2.
        handleA.Dispose();
        Assert.Equal(0, registry.RevokeOwner("ext.alpha", generation: 1));
        Assert.Equal(0, registry.RevokeOwner("ext.beta", generation: 1));
        Assert.True(registry.TryGet(key, out var active));
        Assert.Equal("ext.beta", active!.OwnerId);
        Assert.Equal(2, active.Generation);

        // Exact generation revoke succeeds cleanly.
        Assert.Equal(1, registry.RevokeOwner("ext.beta", generation: 2));
        Assert.False(registry.TryGet(key, out _));
        handleB.Dispose(); // idempotent after owner revoke
    }

    [Fact]
    public async Task ActivationCoordinator_CoalescesConcurrentCallers_IsolatesCallerCancel_AndGuardsReentrancy()
    {
        var sink = new InMemoryDiagnosticSink();
        await using var coordinator = new ActivationCoordinator(sink);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activatorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int activationRuns = 0;

        async Task Activator(ActivationContext ctx)
        {
            Interlocked.Increment(ref activationRuns);
            activatorEntered.TrySetResult();
            await gate.Task.WaitAsync(ctx.CancellationToken);
        }

        using var caller1Cts = new CancellationTokenSource();
        var task1 = coordinator.ActivateAsync("win-1", "ext.demo", Activator, caller1Cts.Token);
        await activatorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = coordinator.ActivateAsync("win-1", "ext.demo", Activator);
        var task3 = coordinator.ActivateAsync("win-1", "ext.demo", Activator);

        // Cancelling caller 1 must cancel ONLY caller 1 without aborting callers 2 & 3.
        caller1Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);

        Assert.Equal(ActivationState.Starting, coordinator.GetState("win-1", "ext.demo"));
        gate.TrySetResult();

        var res2 = await task2;
        var res3 = await task3;
        Assert.Equal(1, Volatile.Read(ref activationRuns));
        Assert.Equal(1, res2.Generation);
        Assert.Equal(res2.Generation, res3.Generation);
        Assert.Equal(ActivationState.Active, coordinator.GetState("win-1", "ext.demo"));

        // Re-entrant self-activation must throw immediately instead of deadlocking.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ActivateAsync("win-1", "ext.reentrant", async _ =>
            {
                await coordinator.ActivateAsync("win-1", "ext.reentrant", _ => Task.CompletedTask);
            }));
    }

    [Fact]
    public async Task ActivationCoordinator_RollsBackStagedResourcesInReverseOrderOnFailure_AndSupportsRetry()
    {
        var sink = new InMemoryDiagnosticSink();
        await using var coordinator = new ActivationCoordinator(sink);

        var disposedOrder = new List<string>();
        var lockObj = new Lock();
        void AddDisposed(string id)
        {
            lock (lockObj)
                disposedOrder.Add(id);
        }

        // First attempt stages 3 handles and faults midway.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ActivateAsync("win-1", "ext.flaky", async ctx =>
            {
                ctx.Stage(new CallbackDisposable(() => AddDisposed("h1")));
                ctx.Stage(new AsyncCallbackDisposable(async () =>
                {
                    await Task.Delay(5);
                    AddDisposed("h2");
                }));
                ctx.Stage(new CallbackDisposable(() => AddDisposed("h3")));
                await Task.Yield();
                throw new InvalidOperationException("Simulated mid-activation error");
            }));

        Assert.Equal(["h3", "h2", "h1"], disposedOrder);
        Assert.Equal(ActivationState.Faulted, coordinator.GetState("win-1", "ext.flaky"));

        // Retry succeeds with a new generation and commits handles cleanly.
        disposedOrder.Clear();
        var handle = await coordinator.ActivateAsync("win-1", "ext.flaky", ctx =>
        {
            ctx.Stage(new CallbackDisposable(() => AddDisposed("commit-1")));
            ctx.Stage(new CallbackDisposable(() => AddDisposed("commit-2")));
            return Task.CompletedTask;
        });

        Assert.Equal(2, handle.Generation);
        Assert.Equal(ActivationState.Active, coordinator.GetState("win-1", "ext.flaky"));

        // Stale generation deactivation is ignored.
        await coordinator.DeactivateAsync("win-1", "ext.flaky", expectedGeneration: 1);
        Assert.Equal(ActivationState.Active, coordinator.GetState("win-1", "ext.flaky"));
        Assert.Empty(disposedOrder);

        // Matching generation deactivation disposes committed resources in reverse order.
        await coordinator.DeactivateAsync("win-1", "ext.flaky", expectedGeneration: 2);
        Assert.Equal(["commit-2", "commit-1"], disposedOrder);
        Assert.Equal(ActivationState.Stopped, coordinator.GetState("win-1", "ext.flaky"));
    }

    [Fact]
    public async Task ObservedTaskRunner_AndDiagnosticSink_CaptureFaultsWithoutLeakingPathsTextOrArgs()
    {
        var sink = new InMemoryDiagnosticSink();
        using var cts = new CancellationTokenSource();
        var runner = new ObservedTaskRunner("win-anon-1", cts.Token, sink);

        const string secretPath = "/Users/alice/private-repo/passwords.env";
        const string secretBody = "SUPER_SECRET_DOCUMENT_CONTENT_99182";
        const string secretArg = "--api-token=sk-live-secret-998877";

        var observedFaults = 0;
        var task = runner.Run(
            DiagnosticCategories.Document,
            "document.load",
            _ => throw new InvalidOperationException($"Failed reading {secretPath} containing {secretBody} with {secretArg}"),
            anonymousTargetId: DiagnosticSanitizer.AnonymizePath(secretPath),
            onFault: _ => Interlocked.Increment(ref observedFaults));

        await task;
        await runner.DrainAsync();

        Assert.Equal(1, observedFaults);
        Assert.Equal(1, runner.FaultCount);
        Assert.Equal(0, runner.ActiveCount);

        var entries = sink.Snapshot();
        Assert.NotEmpty(entries);
        Assert.Contains(entries, e =>
            e.Category == DiagnosticCategories.Document &&
            e.EventName == "document.load.faulted" &&
            e.ErrorKind == nameof(InvalidOperationException));

        foreach (var entry in entries)
        {
            var combined = $"{entry.Category}|{entry.EventName}|{entry.OperationId}|{entry.ScopeId}|{entry.ErrorKind}|{entry.AnonymousTargetId}";
            Assert.DoesNotContain("private-repo", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("passwords.env", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secretBody, combined, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-live-secret", combined, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task WindowScope_StagedClose_CancelPreservesResources_ConfirmCommitsAndDisposes()
    {
        var sink = new InMemoryDiagnosticSink();
        await using var app = new ApplicationScope(sink);
        var profile = app.GetOrCreateProfile(Path.Combine(Path.GetTempPath(), $"awacode-close-{Guid.NewGuid():N}"));
        var win = app.CreateWindowScope(profile);

        bool resourceDisposed = false;
        win.RegisterCleanup(() => resourceDisposed = true, "window_resource");

        var participant = new TestCloseParticipant(WindowCloseDecision.NeedsConfirmation);
        win.RegisterCloseParticipant(participant);

        // Cancel during confirmation -> zero resources revoked.
        var cancelledResult = await win.RequestCloseAsync(_ => ValueTask.FromResult(false));
        Assert.False(cancelledResult);
        Assert.Equal(WindowClosePhase.Idle, win.ClosePhase);
        Assert.True(win.IsActive);
        Assert.False(resourceDisposed);
        Assert.Equal(1, participant.CancelCount);
        Assert.Equal(0, participant.CommitCount);

        // Confirm close -> commits and disposes cleanly.
        var confirmedResult = await win.RequestCloseAsync(_ => ValueTask.FromResult(true));
        Assert.True(confirmedResult);
        Assert.Equal(WindowClosePhase.Disposed, win.ClosePhase);
        Assert.False(win.IsActive);
        Assert.True(resourceDisposed);
        Assert.Equal(1, participant.CommitCount);
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private sealed class AsyncCallbackDisposable(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => onDispose();
    }

    private sealed class TestCloseParticipant(WindowCloseDecision decision) : IWindowCloseParticipant
    {
        public string ParticipantId => "test.participant";
        public int CancelCount { get; private set; }
        public int CommitCount { get; private set; }

        public ValueTask<WindowCloseDecision> PrepareCloseAsync(WindowCloseContext context) =>
            ValueTask.FromResult(decision);

        public void OnCloseCancelled(WindowCloseContext context) => CancelCount++;

        public ValueTask OnCloseCommittedAsync(WindowCloseContext context)
        {
            CommitCount++;
            return ValueTask.CompletedTask;
        }
    }
}
