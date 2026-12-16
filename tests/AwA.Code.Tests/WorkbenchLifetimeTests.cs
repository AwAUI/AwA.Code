using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchLifetimeTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-life-");

    [Fact]
    public Task UnmountWithHangingUiCallback_DoesNotBlockOrDeadlock_AndCompletesTeardownCleanly() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-hang");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-hang");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(profileDir);
            var file = Path.Combine(workspaceDir, "main.txt");
            File.WriteAllText(file, "hello\n");

            var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = file,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var asyncCleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAsyncCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var asyncCleanupCompleted = false;

            // Simulate a host/service async teardown step that takes time off the UI thread.
            shell.WindowScope.RegisterAsyncCleanup(async () =>
            {
                asyncCleanupStarted.TrySetResult();
                await releaseAsyncCleanup.Task.ConfigureAwait(false);
                asyncCleanupCompleted = true;
            }, "simulated_host_shutdown");

            // Simulate a background extension callback waiting on the UI thread right as the window unmounts.
            var targetEnqueues = ui.EnqueuedCount + 1;
            var hangingCallback = Task.Run(() => shell.UiDispatcher.InvokeAsync(() => shell.ActiveDocument?.Text ?? ""));

            // Deterministically wait until the callback has actually posted to the UI queue (which we do NOT pump).
            await ui.WaitForDispatcherEnqueueAsync(targetEnqueues, TimeSpan.FromSeconds(5));
            Assert.False(hangingCallback.IsCompleted);

            // Unmount synchronously on UI thread WITHOUT pumping queue: MUST NOT block or hit a 5-second timeout!
            var sw = Stopwatch.StartNew();
            host.Dispose();
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"OnUnmount blocked UI thread for {sw.Elapsed.TotalMilliseconds:F0}ms.");
            Assert.False(shell.UiDispatcher.IsAlive);
            Assert.True(shell.IsTeardownStarted);

            // The hanging callback must unblock immediately with cancellation instead of deadlocking.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hangingCallback.WaitAsync(TimeSpan.FromSeconds(2)));

            // Off-UI async teardown is observable and completes cleanly once released.
            await asyncCleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(asyncCleanupCompleted);
            releaseAsyncCleanup.TrySetResult();

            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(asyncCleanupCompleted);
            Assert.Equal(LifetimeState.Disposed, shell.WindowScope.State);

            // Duplicate disposal is idempotent.
            await shell.DisposeAsync();
        });

    [Fact]
    public Task LateAsyncCallbacksAndStaleUiEpoch_AreDroppedWithoutMutatingState() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-epoch");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-epoch");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(profileDir);
            var file = Path.Combine(workspaceDir, "epoch.txt");
            File.WriteAllText(file, "initial\n");

            var sink = new InMemoryDiagnosticSink();
            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = file,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                Diagnostics = sink,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var epochBefore = shell.UiDispatcher.CurrentEpoch;
            var staleCallbackRan = false;
            // Wait for these exact submissions. Unrelated workbench messages can also
            // increment the dispatcher's queue count before either producer runs.
            var queuedInvoke = await Task.Factory.StartNew(() => shell.UiDispatcher.InvokeAsync(() =>
            {
                staleCallbackRan = true;
                return 42;
            }, expectedEpoch: epochBefore), CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

            var queuedPostEnqueued = await Task.Run(() => shell.UiDispatcher.TryPost(() =>
            {
                staleCallbackRan = true;
            }, expectedEpoch: epochBefore, category: DiagnosticCategories.Window, operationName: "late.result"));

            Assert.True(queuedPostEnqueued);
            Assert.False(queuedInvoke.IsCompleted);

            // Advance UI epoch before pumping the queued callbacks.
            var epochAfter = shell.AdvanceUiEpoch();
            Assert.True(epochAfter > epochBefore);

            ui.FlushReadyDispatcherActions();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedInvoke.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(staleCallbackRan);
            Assert.Contains(sink.Snapshot(), e => e.EventName == "ui.dropped_stale_epoch");

            // Unmount and verify post-close callbacks are also rejected cleanly.
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(shell.UiDispatcher.TryPost(() => staleCallbackRan = true));
            Assert.False(staleCallbackRan);
        });

    [Fact]
    public Task CancellableDirtyClose_PreservesWindowResourcesAndSubscriptions_UntilConfirmed() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-dirty");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-dirty");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(profileDir);
            var file = Path.Combine(workspaceDir, "dirty.txt");
            File.WriteAllText(file, "base\n");

            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = file,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            host.TypeText("unsaved-");
            Assert.True(shell.ActiveDocument!.Dirty);

            bool windowResourceDisposed = false;
            shell.WindowScope.RegisterCleanup(() => windowResourceDisposed = true, "custom_sub");
            int commandsBefore = shell.GetRegisteredCommands().Count;

            // First close request is cancelled during dirty confirmation -> everything remains intact.
            var cancelTask = shell.RequestCloseAsync(_ => ValueTask.FromResult(false));
            await ui.PumpWhileWaitingAsync(host, cancelTask);
            Assert.False(await cancelTask);
            Assert.Equal(WindowClosePhase.Idle, shell.ClosePhase);
            Assert.True(shell.WindowScope.IsActive);
            Assert.True(shell.UiDispatcher.IsAlive);
            Assert.False(windowResourceDisposed);
            Assert.True(shell.ActiveDocument!.Dirty);
            Assert.Equal(commandsBefore, shell.GetRegisteredCommands().Count);

            // Editing continues to work normally after cancelling close.
            host.TypeText("more");
            Assert.Contains("unsaved-more", shell.ActiveDocument.Text, StringComparison.Ordinal);

            // Confirmed close commits and tears down cleanly.
            var confirmTask = shell.RequestCloseAsync(_ => ValueTask.FromResult(true));
            await ui.PumpWhileWaitingAsync(host, confirmTask);
            Assert.True(await confirmTask);
            Assert.Equal(WindowClosePhase.Disposed, shell.ClosePhase);
            Assert.False(shell.WindowScope.IsActive);
            Assert.False(shell.UiDispatcher.IsAlive);
            Assert.True(windowResourceDisposed);

            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task MultiWindowIsolation_SharesWorkspaceLeaseSafely_AndIsolatesDisposals() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-multi");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-multi");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(profileDir);
            var fileA = Path.Combine(workspaceDir, "A.txt");
            var fileB = Path.Combine(workspaceDir, "B.txt");
            File.WriteAllText(fileA, "alpha\n");
            File.WriteAllText(fileB, "beta\n");

            var sink = new InMemoryDiagnosticSink();
            await using var app = new ApplicationScope(sink);

            var host1 = new ArcTestHost(1280, 760);
            var shell1 = new Workbench(new WorkbenchOptions
            {
                ApplicationScope = app,
                InitialPath = fileA,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
            });
            host1.Mount(shell1);
            await ui.DrainUiAsync(host1, shell1);

            using var host2 = new ArcTestHost(1280, 760);
            var shell2 = new Workbench(new WorkbenchOptions
            {
                ApplicationScope = app,
                InitialPath = fileB,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
            });
            host2.Mount(shell2);
            await ui.DrainUiAsync(host2, shell2);

            Assert.NotEqual(shell1.WindowId, shell2.WindowId);
            Assert.NotSame(shell1.WindowScope, shell2.WindowScope);
            Assert.Same(shell1.WorkspaceScope, shell2.WorkspaceScope);
            Assert.Equal(2, shell1.WorkspaceScope!.ActiveLeaseCount);
            Assert.Equal(fileA, shell1.ActiveDocument?.Path);
            Assert.Equal(fileB, shell2.ActiveDocument?.Path);

            // Closing window 1 must not dispose shared WorkspaceScope or disrupt window 2.
            host1.Dispose();
            await shell1.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(LifetimeState.Disposed, shell1.WindowScope.State);
            Assert.True(shell2.WindowScope.IsActive);
            Assert.True(shell2.UiDispatcher.IsAlive);
            Assert.True(shell2.WorkspaceScope!.IsActive);
            Assert.Equal(1, shell2.WorkspaceScope.ActiveLeaseCount);

            // Window 2 can still edit and receive UI posts cleanly.
            bool postRanOnWindow2 = false;
            Assert.True(shell2.UiDispatcher.TryPost(() => postRanOnWindow2 = true));
            Assert.True(postRanOnWindow2);
            host2.TypeText("ok-");
            Assert.StartsWith("ok-", shell2.ActiveDocument!.Text, StringComparison.Ordinal);

            // Closing window 2 releases the final lease and disposes WorkspaceScope.
            var sharedWs = shell2.WorkspaceScope;
            host2.Dispose();
            await shell2.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await sharedWs.DisposalTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, sharedWs.ActiveLeaseCount);
            Assert.Equal(LifetimeState.Disposed, sharedWs.State);
        });

    [Fact]
    public Task AnonymousDiagnostics_NeverContainRawFilePathsOrDocumentContents() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var secretFolder = Path.Combine(tempRoot.FullName, "SecretProjectFolder_9981");
            var profileDir = Path.Combine(tempRoot.FullName, "SecretProfileDir_5544");
            Directory.CreateDirectory(secretFolder);
            Directory.CreateDirectory(profileDir);
            var secretFile = Path.Combine(secretFolder, "ConfidentialFile_7742.txt");
            const string secretContent = "SECRET_BODY_ALPHA_12345\n";
            File.WriteAllText(secretFile, secretContent);

            var sink = new InMemoryDiagnosticSink();
            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = secretFile,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                Diagnostics = sink,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            host.TypeText("SECRET_EDIT_BETA_67890");
            await shell.Tasks.Run(
                DiagnosticCategories.ExtensionHost,
                "ext.command",
                _ => throw new InvalidOperationException($"Command failed on {secretFile} with arg SECRET_ARG_GAMMA_333"),
                epoch: shell.WindowEpoch,
                anonymousTargetId: DiagnosticSanitizer.AnonymizePath(secretFile))
                .WaitAsync(TimeSpan.FromSeconds(5));

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var snapshot = sink.Snapshot();
            Assert.NotEmpty(snapshot);
            Assert.Contains(snapshot, e => e.EventName == "window.composed");
            Assert.Contains(snapshot, e => e.EventName == "window.mounted");
            Assert.Contains(snapshot, e => e.EventName == "window.teardown");
            Assert.Contains(snapshot, e => e.EventName == "ext.command.faulted" && e.ErrorKind == nameof(InvalidOperationException));

            foreach (var entry in snapshot)
            {
                var payload = $"{entry.Category}|{entry.EventName}|{entry.OperationId}|{entry.ScopeId}|{entry.ErrorKind}|{entry.AnonymousTargetId}";
                Assert.DoesNotContain("SecretProjectFolder_9981", payload, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SecretProfileDir_5544", payload, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("ConfidentialFile_7742", payload, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SECRET_BODY_ALPHA_12345", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("SECRET_EDIT_BETA_67890", payload, StringComparison.Ordinal);
                Assert.DoesNotContain("SECRET_ARG_GAMMA_333", payload, StringComparison.Ordinal);
            }
        });

    [Fact]
    public Task SwitchWorkspace_ABC_LateLeaseReleaseFromB_CannotOverwriteC_AndInvalidatesOldQueries() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var dirA = Path.Combine(tempRoot.FullName, "ws-a");
            var dirB = Path.Combine(tempRoot.FullName, "ws-b");
            var dirC = Path.Combine(tempRoot.FullName, "ws-c");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-abc");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            Directory.CreateDirectory(dirC);
            Directory.CreateDirectory(profileDir);
            File.WriteAllText(Path.Combine(dirA, "a.txt"), "from A\n");
            File.WriteAllText(Path.Combine(dirB, "b.txt"), "from B\n");
            File.WriteAllText(Path.Combine(dirC, "c.txt"), "from C\n");

            var sink = new InMemoryDiagnosticSink();
            using var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = dirA,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
                Diagnostics = sink,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(dirA, shell.WorkspaceFolderPath);
            Assert.Equal(dirA, shell.WorkspaceScope?.WorkspaceRootPath);

            // Deterministic barrier pausing workspace A's async lease disposal during switch A -> B.
            var leaseADisposingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLeaseADisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            shell.WorkspaceScope!.RegisterAsyncCleanup(async () =>
            {
                leaseADisposingStarted.TrySetResult();
                await releaseLeaseADisposal.Task.ConfigureAwait(false);
            }, "ws_a_barrier");

            // Enqueue a query invoke + post bound to workspace A's UI epoch (kept queued until after A->B->C).
            var epochA = shell.UiDispatcher.CurrentEpoch;
            var staleQueryFromARan = false;
            var targetEnqueues = ui.EnqueuedCount + 2;
            var staleInvokeFromA = Task.Run(() => shell.UiDispatcher.InvokeAsync(() =>
            {
                staleQueryFromARan = true;
                return "stale-A";
            }, expectedEpoch: epochA));
            var stalePostQueued = await Task.Run(() => shell.UiDispatcher.TryPost(() => staleQueryFromARan = true, expectedEpoch: epochA));
            Assert.True(stalePostQueued);
            await ui.WaitForDispatcherEnqueueAsync(targetEnqueues, TimeSpan.FromSeconds(5));

            // Start switch A -> B: swaps lease to B atomically, invalidates epochA, then pauses awaiting A's lease release.
            var switchBTask = shell.SwitchWorkspaceAsync(dirB);
            await leaseADisposingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(switchBTask.IsCompleted);

            // While B is paused awaiting A's old lease release, switch B -> C completes first!
            var switchCTask = shell.SwitchWorkspaceAsync(dirC);
            await ui.PumpWhileWaitingAsync(host, switchCTask);
            await switchCTask;
            await ui.DrainUiAsync(host, shell);

            var epochC = shell.WorkspaceEpoch;
            var workspaceIdC = shell.WorkspaceScope!.Id;
            Assert.Equal(dirC, shell.WorkspaceScope.WorkspaceRootPath);
            Assert.Equal(dirC, shell.WorkspaceFolderPath);

            // Stale query from A must have been dropped by the epoch transition without executing.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staleInvokeFromA.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(staleQueryFromARan);

            // Now release A's old lease disposal so switchB resumes late.
            releaseLeaseADisposal.TrySetResult();
            await ui.PumpWhileWaitingAsync(host, switchBTask);
            await switchBTask;
            await ui.DrainUiAsync(host, shell);

            // Late switchB completion MUST NOT overwrite C's workspace scope, epoch, or explorer folder!
            Assert.Equal(epochC, shell.WorkspaceEpoch);
            Assert.Equal(workspaceIdC, shell.WorkspaceScope.Id);
            Assert.Equal(dirC, shell.WorkspaceScope.WorkspaceRootPath);
            Assert.Equal(dirC, shell.WorkspaceFolderPath);
            Assert.Contains(sink.Snapshot(), e => e.EventName == "workspace.switch_dropped_stale");

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task DisposeAsyncFromNonUiThread_DetachesSubscriptionsQuickPicksAndDocuments_WithoutLeaksOrExceptions() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var workspaceDir = Path.Combine(tempRoot.FullName, "ws-nonui");
            var profileDir = Path.Combine(tempRoot.FullName, "prof-nonui");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(profileDir);
            var file = Path.Combine(workspaceDir, "doc.txt");
            File.WriteAllText(file, "content\n");

            var host = new ArcTestHost(1280, 760);
            var shell = new Workbench(new WorkbenchOptions
            {
                InitialPath = file,
                ProfileDirectory = profileDir,
                DisableExtensionHost = true,
            });
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var openSessions = shell.GetAllOpenSessions();
            var session = Assert.Single(openSessions);
            Assert.False(session.IsDisposed);

            // Open a live QuickPick awaiting items so we verify non-UI DisposeAsync unblocks it too.
            var pendingItems = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var quickPickTask = shell.ShowQuickPickAsync(new ExtensionQuickPickOptions { Title = "Pending Pick" }, pendingItems.Task);
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.IsQuickPickOpen);
            Assert.False(quickPickTask.IsCompleted);

            // Trigger DisposeAsync strictly from a non-UI thread WITHOUT pumping the UI queue.
            await Task.Run(async () => await shell.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(5));

            // Verify ALL subscriptions, sessions/documents, and active QuickPicks were detached and disposed cleanly.
            Assert.False(shell.UiDispatcher.IsAlive);
            Assert.Equal(LifetimeState.Disposed, shell.WindowScope.State);
            Assert.True(session.IsDisposed);
            Assert.Empty(shell.GetAllOpenSessions());

            var pickResult = await quickPickTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(pickResult.Accepted);

            // Subsequent UI host unmount is completely idempotent.
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public async Task CodeApplication_DrainShutdownOnExit_RecordsSanitizedDiagnosticOnTimeout()
    {
        var sink = new InMemoryDiagnosticSink();
        var appScope = new ApplicationScope(sink);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        appScope.RegisterAsyncCleanup(async () =>
        {
            started.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }, "hanging_exit_resource");

        var codeApp = new CodeApplication();
        codeApp.AttachForTesting(appScope);

        var completedInTime = codeApp.DrainShutdownOnExit(TimeSpan.FromMilliseconds(25));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(completedInTime);
        var entries = sink.Snapshot();
        Assert.Contains(entries, e =>
            e.Category == DiagnosticCategories.Lifetime &&
            e.EventName == "app.exit_shutdown_timeout" &&
            e.Severity == AwA.Code.Core.Foundation.DiagnosticSeverity.Warning &&
            e.ErrorKind == nameof(TimeoutException) &&
            e.ScopeId == appScope.ScopeId);

        // Release hanging cleanup so the scope finishes cleanly with zero leaks.
        release.TrySetResult();
        await appScope.DisposalTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LifetimeState.Disposed, appScope.State);
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); } catch { }
    }

    /// <summary>
    /// Executes an async UI test body on one dedicated UI thread whose <see cref="SynchronizationContext"/>
    /// marshals every <c>await</c> continuation back onto that exact thread, keeping all AwAUI <c>State&lt;T&gt;</c>
    /// and <see cref="ArcTestHost"/> interactions single-threaded with zero blocking task waits (0 xUnit1031).
    /// </summary>
    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var previousDispatcher = Reactive.CurrentThreadDispatcher;
            var previousSyncContext = SynchronizationContext.Current;
            using var ui = new UiTestContext();
            Reactive.CurrentThreadDispatcher = ui;
            SynchronizationContext.SetSynchronizationContext(ui.SyncContext);
            try
            {
                ui.PumpContinuationsUntilDone(body(ui));
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                Reactive.CurrentThreadDispatcher = previousDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "WorkbenchLifetimeTests.UiThread",
        };
        thread.Start();
        return completion.Task;
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> continuationQueue = new();
        private readonly Channel<Action> dispatcherChannel = Channel.CreateUnbounded<Action>();
        private readonly Lock enqueueLock = new();
        private readonly List<(int Target, TaskCompletionSource Waiter)> enqueueWaiters = [];
        private int enqueuedCount;

        public UiTestContext()
        {
            SyncContext = new UiContinuationSyncContext(continuationQueue);
        }

        public SynchronizationContext SyncContext { get; }
        public int EnqueuedCount => Volatile.Read(ref enqueuedCount);

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action)
        {
            dispatcherChannel.Writer.TryWrite(action);
            List<TaskCompletionSource>? satisfied = null;
            lock (enqueueLock)
            {
                int current = Interlocked.Increment(ref enqueuedCount);
                for (int i = enqueueWaiters.Count - 1; i >= 0; i--)
                {
                    if (current >= enqueueWaiters[i].Target)
                    {
                        satisfied ??= [];
                        satisfied.Add(enqueueWaiters[i].Waiter);
                        enqueueWaiters.RemoveAt(i);
                    }
                }
            }

            if (satisfied is not null)
            {
                for (int i = 0; i < satisfied.Count; i++)
                    satisfied[i].TrySetResult();
            }
        }

        public Task WaitForDispatcherEnqueueAsync(int target, TimeSpan timeout)
        {
            TaskCompletionSource waiter;
            lock (enqueueLock)
            {
                if (Volatile.Read(ref enqueuedCount) >= target)
                    return Task.CompletedTask;
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                enqueueWaiters.Add((target, waiter));
            }

            return waiter.Task.WaitAsync(timeout);
        }

        public void FlushReadyDispatcherActions()
        {
            while (dispatcherChannel.Reader.TryRead(out var action))
                action();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (shell.IsBusy)
            {
                var action = await dispatcherChannel.Reader.ReadAsync(timeoutCts.Token);
                action();
                host.Frame();
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
            host.AdvanceClock(50);
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
            while (!task.IsCompleted)
            {
                var readReady = dispatcherChannel.Reader.WaitToReadAsync(timeoutCts.Token).AsTask();
                await Task.WhenAny(task, readReady);
                if (timeoutCts.IsCancellationRequested && !task.IsCompleted)
                    throw new TimeoutException("Timed out waiting for async operation while pumping UI.");
                while (dispatcherChannel.Reader.TryRead(out var action))
                {
                    action();
                    host.Frame();
                }
            }
            while (dispatcherChannel.Reader.TryRead(out var extra))
            {
                extra();
                host.Frame();
            }
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            _ = bodyTask.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                continuationQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in continuationQueue.GetConsumingEnumerable())
                work();

            if (bodyTask.IsFaulted)
            {
                var ex = bodyTask.Exception!.InnerExceptions.Count == 1
                    ? bodyTask.Exception.InnerExceptions[0]
                    : bodyTask.Exception;
                ExceptionDispatchInfo.Capture(ex).Throw();
            }
            if (bodyTask.IsCanceled)
                throw new TaskCanceledException(bodyTask);
        }

        public void Dispose()
        {
            dispatcherChannel.Writer.TryComplete();
            continuationQueue.Dispose();
        }

        private sealed class UiContinuationSyncContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                    // Queue completed after body finished.
                }
            }
        }
    }
}
