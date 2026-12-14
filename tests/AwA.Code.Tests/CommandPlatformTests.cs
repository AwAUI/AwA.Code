using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Tests;

public sealed class CommandPlatformTests
{
    private sealed class DelegateAuthGuard(Func<CommandAuthorizationRequest, CommandAuthorizationDecision> fn)
        : ICommandAuthorizationGuard
    {
        public int CallCount { get; private set; }

        public ValueTask<CommandAuthorizationDecision> AuthorizeAsync(
            CommandAuthorizationRequest request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return ValueTask.FromResult(fn(request));
        }
    }

    private sealed class DelegateTargetValidator(Func<CommandDescriptor, CommandInvocation, CommandTargetValidationResult> fn)
        : ICommandTargetValidator
    {
        public ValueTask<CommandTargetValidationResult> ValidateTargetAsync(
            CommandDescriptor descriptor,
            CommandInvocation invocation,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(fn(descriptor, invocation));
    }

    [Fact]
    public async Task Registration_OwnerGenerationGuard_OldHandleCannotRevokeNewerGeneration_AndConflictNamesBothOwners()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var platform = new WindowCommandPlatform(lifetime, context);

        var ownerA1 = CommandOwner.Extension("ext.alpha", generation: 1);
        var ownerA2 = CommandOwner.Extension("ext.alpha", generation: 2);
        var ownerB1 = CommandOwner.Extension("ext.beta", generation: 1);

        var regA1 = platform.Register(
            new CommandDescriptor { Id = "sample.run", Owner = ownerA1, Title = "Sample v1" },
            _ => ValueTask.FromResult<object?>("v1"));

        // Different owner conflict rejected and reports both existing and incoming owners.
        var conflict = platform.TryRegister(
            new CommandDescriptor { Id = "sample.run", Owner = ownerB1, Title = "Conflict" },
            _ => ValueTask.FromResult<object?>("beta"));

        Assert.False(conflict.Succeeded);
        Assert.Equal(CommandDiagnosticCode.OwnerConflict, conflict.Diagnostic?.Code);
        Assert.Equal(ownerA1, conflict.ConflictingOwner);
        Assert.Contains("ext.alpha", conflict.Diagnostic!.Message, StringComparison.Ordinal);
        Assert.Contains("ext.beta", conflict.Diagnostic.Message, StringComparison.Ordinal);

        // Same owner stale/duplicate generation rejected.
        var dupGen = platform.TryRegister(
            new CommandDescriptor { Id = "sample.run", Owner = ownerA1, Title = "Dup v1" },
            _ => ValueTask.FromResult<object?>("dup"));
        Assert.False(dupGen.Succeeded);
        Assert.Equal(CommandDiagnosticCode.StaleRegistration, dupGen.Diagnostic?.Code);

        // Same owner newer generation replaces cleanly.
        var regA2 = platform.Register(
            new CommandDescriptor { Id = "sample.run", Owner = ownerA2, Title = "Sample v2" },
            _ => ValueTask.FromResult<object?>("v2"));

        // Disposing old gen 1 handle must NOT revoke gen 2!
        regA1.Dispose();
        regA1.Dispose(); // idempotent
        Assert.True(regA1.IsRevoked);
        Assert.True(platform.TryGetDescriptor("sample.run", out var activeDesc));
        Assert.Equal(2, activeDesc.Owner.Generation);

        var res = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "sample.run",
            Origin = CommandOrigin.Palette,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
        });
        Assert.Equal(CommandResultStatus.Completed, res.Status);
        Assert.Equal("v2", res.Value);

        // Revoking maxGeneration=1 preserves gen 2; full RevokeOwner unloads gen 2.
        Assert.Equal(0, platform.RevokeOwner("ext.alpha", maxGeneration: 1));
        Assert.Equal(1, platform.RevokeOwner("ext.alpha"));
        Assert.False(platform.TryGetDescriptor("sample.run", out _));
        regA2.Dispose();
    }

    [Fact]
    public async Task LegacyCommandCompatibility_ExecutesAndDistinguishesUnknownFromDisabled()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var platform = new WindowCommandPlatform(lifetime, context);

        int ran = 0;
        platform.RegisterLegacy(
            "workbench.action.files.save",
            "文件: 保存",
            "workbench",
            () => ran++,
            enablement: WhenExpression.Parse("editorTextFocus && !editorReadonly"));

        // Unknown command -> Unknown (CommandNotFound)
        var unknown = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.doesNotExist",
            Origin = CommandOrigin.Api,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
        });
        Assert.Equal(CommandResultStatus.Unknown, unknown.Status);
        Assert.Equal(CommandDiagnosticCode.CommandNotFound, unknown.DiagnosticCode);

        // Registered command with unmet enablement -> Disabled (CommandDisabled)
        var disabled = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
        });
        Assert.Equal(CommandResultStatus.Disabled, disabled.Status);
        Assert.Equal(CommandDiagnosticCode.CommandDisabled, disabled.DiagnosticCode);
        Assert.Equal(0, ran);

        // Once context satisfies enablement -> Completed
        context.Set(ContextKeyNames.EditorTextFocus, true);
        var ok = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
        });
        Assert.Equal(CommandResultStatus.Completed, ok.Status);
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task ExplicitTargetAndFocus_RightClickViewA_ThenSwitchOrClose_NeverRedirectsToViewB()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);

        var openViews = new HashSet<string>(StringComparer.Ordinal) { "view-A", "view-B" };
        string activeView = "view-B"; // user switched focus to view-B after opening context menu on view-A

        var validator = new DelegateTargetValidator((_, inv) =>
        {
            var viewId = inv.Target?.ViewId;
            return viewId is not null && openViews.Contains(viewId)
                ? CommandTargetValidationResult.Valid
                : CommandTargetValidationResult.Stale(CommandDiagnosticCode.TargetStale, "Target view closed.");
        });

        using var platform = new WindowCommandPlatform(lifetime, context, targetValidator: validator);
        string? executedOnView = null;
        platform.Register(
            new CommandDescriptor
            {
                Id = "editor.sortLines",
                Owner = CommandOwner.Extension("ext.sort", 1),
                Title = "Sort Lines",
                RequiresActiveTarget = true,
            },
            ctx =>
            {
                executedOnView = ctx.Invocation.Target?.ViewId ?? activeView;
                return ValueTask.FromResult<object?>(executedOnView);
            });

        // Explicit target view-A executes on view-A even though activeView is view-B.
        var okOnA = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "editor.sortLines",
            Origin = CommandOrigin.ContextMenu,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            Target = new CommandTarget(TargetKind: "editor", ViewId: "view-A", EditorId: "view-A"),
        });
        Assert.Equal(CommandResultStatus.Completed, okOnA.Status);
        Assert.Equal("view-A", executedOnView);

        // Close view-A -> stale request targeting view-A MUST return Stale and NOT redirect to view-B.
        openViews.Remove("view-A");
        executedOnView = null;
        var stale = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "editor.sortLines",
            Origin = CommandOrigin.ContextMenu,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            Target = new CommandTarget(TargetKind: "editor", ViewId: "view-A", EditorId: "view-A"),
        });
        Assert.Equal(CommandResultStatus.Stale, stale.Status);
        Assert.Equal(CommandDiagnosticCode.TargetStale, stale.DiagnosticCode);
        Assert.Null(executedOnView);
    }

    [Fact]
    public async Task LateRequests_StaleWorkspaceEpoch_ReinstalledGeneration_AndWorkspaceSwitchDuringActivation()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1", initialWorkspaceEpoch: 1);
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var platform = new WindowCommandPlatform(lifetime, context);

        int handlerCalls = 0;
        var activationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeActivation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        platform.Register(
            new CommandDescriptor
            {
                Id = "ext.lazyCmd",
                Owner = CommandOwner.Extension("ext.lazy", generation: 1),
                Title = "Lazy Command",
                IsDeclarativeOnly = true,
            },
            _ =>
            {
                handlerCalls++;
                return ValueTask.FromResult<object?>("ran");
            },
            activateAsync: async _ =>
            {
                activationStarted.TrySetResult();
                await resumeActivation.Task.ConfigureAwait(false);
            });

        // Start execution in workspace epoch 1; switch workspace to epoch 2 during async activation.
        var inFlight = platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "ext.lazyCmd",
            Origin = CommandOrigin.Palette,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            ExpectedOwnerId = "ext.lazy",
            ExpectedOwnerGeneration = 1,
        }).AsTask();

        await activationStarted.Task;
        lifetime.AdvanceWorkspaceEpoch(); // now epoch 2
        resumeActivation.SetResult();

        var staleAfterActivation = await inFlight;
        Assert.Equal(CommandResultStatus.Stale, staleAfterActivation.Status);
        Assert.Equal(CommandDiagnosticCode.WorkspaceEpochMismatch, staleAfterActivation.DiagnosticCode);
        Assert.Equal(0, handlerCalls);

        // Uninstall + reinstall at gen 2 -> invocation pinned to gen 1 is rejected as Stale.
        platform.RevokeOwner("ext.lazy");
        platform.Register(
            new CommandDescriptor
            {
                Id = "ext.lazyCmd",
                Owner = CommandOwner.Extension("ext.lazy", generation: 2),
                Title = "Lazy Command v2",
            },
            _ =>
            {
                handlerCalls++;
                return ValueTask.FromResult<object?>("ran-v2");
            });

        var stalePinnedGen = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "ext.lazyCmd",
            Origin = CommandOrigin.ContextMenu,
            WindowId = "win-1",
            WorkspaceEpoch = lifetime.WorkspaceEpoch,
            ExpectedOwnerId = "ext.lazy",
            ExpectedOwnerGeneration = 1,
        });
        Assert.Equal(CommandResultStatus.Stale, stalePinnedGen.Status);
        Assert.Equal(CommandDiagnosticCode.RegistrationGenerationMismatch, stalePinnedGen.DiagnosticCode);
        Assert.Equal(0, handlerCalls);

        // Wrong window ID -> Stale (WindowMismatch).
        var wrongWindow = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "ext.lazyCmd",
            Origin = CommandOrigin.Api,
            WindowId = "win-other",
            WorkspaceEpoch = lifetime.WorkspaceEpoch,
        });
        Assert.Equal(CommandResultStatus.Stale, wrongWindow.Status);
        Assert.Equal(CommandDiagnosticCode.WindowMismatch, wrongWindow.DiagnosticCode);
    }

    [Fact]
    public async Task AuthorizationRecheck_ContextKeysCannotGrantTrust_AndRevocationDuringActivationBlocksHandler()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        // Even if a context key claims trust, service-side guard is authoritative.
        context.Set(ContextKeyNames.IsWorkspaceTrusted, true);

        bool allowExecution = false;
        var guard = new DelegateAuthGuard(req => allowExecution
            ? CommandAuthorizationDecision.Allow
            : CommandAuthorizationDecision.Deny(CommandDiagnosticCode.ExtensionUntrusted, "Extension is untrusted."));

        using var platform = new WindowCommandPlatform(lifetime, context, authorizationGuard: guard);
        int ran = 0;
        platform.Register(
            new CommandDescriptor
            {
                Id = "ext.transform",
                Owner = CommandOwner.Extension("ext.untrusted", 1),
                Title = "Transform",
                RequiresWorkspaceTrust = true,
            },
            _ =>
            {
                ran++;
                return ValueTask.FromResult<object?>("ok");
            },
            activateAsync: _ =>
            {
                // Trust revoked mid-activation!
                allowExecution = false;
                return ValueTask.CompletedTask;
            });

        // Denied before activation.
        var denied = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "ext.transform",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
        });
        Assert.Equal(CommandResultStatus.Unauthorized, denied.Status);
        Assert.Equal(CommandDiagnosticCode.ExtensionUntrusted, denied.DiagnosticCode);
        Assert.Equal(0, ran);

        // Initially allowed, then revoked during activation -> post-activation recheck blocks execution!
        allowExecution = true;
        var revokedMidFlight = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "ext.transform",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
        });
        Assert.Equal(CommandResultStatus.Unauthorized, revokedMidFlight.Status);
        Assert.Equal(CommandDiagnosticCode.ExtensionUntrusted, revokedMidFlight.DiagnosticCode);
        Assert.Equal(0, ran);
        Assert.True(guard.CallCount >= 3);

        // Without any authorization guard, RequiresWorkspaceTrust fails closed.
        using var noGuardPlatform = new WindowCommandPlatform(lifetime, context);
        noGuardPlatform.Register(
            new CommandDescriptor
            {
                Id = "ext.trustedOnly",
                Owner = CommandOwner.Extension("ext.a", 1),
                Title = "Trusted Only",
                RequiresWorkspaceTrust = true,
            },
            _ => ValueTask.FromResult<object?>("should-not-run"));

        var failClosed = await noGuardPlatform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "ext.trustedOnly",
            Origin = CommandOrigin.Palette,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
        });
        Assert.Equal(CommandResultStatus.Unauthorized, failClosed.Status);
        Assert.Equal(CommandDiagnosticCode.WorkspaceUntrusted, failClosed.DiagnosticCode);
    }

    [Fact]
    public async Task SingleDispatchProtection_DuplicateDispatchIdExecutesOnlyOnce()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var platform = new WindowCommandPlatform(lifetime, context);

        int count = 0;
        platform.RegisterLegacy("workbench.action.files.save", "Save", "workbench", () => count++);

        var first = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            DispatchId = "evt-42",
        });
        var duplicate = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Menu,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            DispatchId = "evt-42",
        });

        Assert.Equal(CommandResultStatus.Completed, first.Status);
        Assert.Equal(CommandResultStatus.Rejected, duplicate.Status);
        Assert.Equal(CommandDiagnosticCode.DuplicateDispatch, duplicate.DiagnosticCode);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ConcurrencyPolicies_DropIfRunning_QueuePerKey_AndCancelPrevious()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var platform = new WindowCommandPlatform(lifetime, context);

        // 1. DropIfRunning per View (e.g., closeActiveEditor)
        var closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        platform.Register(
            new CommandDescriptor
            {
                Id = "workbench.action.closeActiveEditor",
                Owner = CommandOwner.Builtin(),
                Title = "Close Editor",
                Concurrency = CommandConcurrencyPolicy.DropIfRunning,
                ConcurrencyScope = CommandConcurrencyScope.View,
            },
            async _ =>
            {
                closeEntered.TrySetResult();
                await closeGate.Task.ConfigureAwait(false);
                return "closed";
            });

        var close1 = platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.closeActiveEditor",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            Target = new CommandTarget(ViewId: "v1"),
        }).AsTask();
        await closeEntered.Task;

        var close2SameView = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.closeActiveEditor",
            Origin = CommandOrigin.Toolbar,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            Target = new CommandTarget(ViewId: "v1"),
        });
        Assert.Equal(CommandResultStatus.Rejected, close2SameView.Status);
        Assert.Equal(CommandDiagnosticCode.ConcurrencyRejected, close2SameView.DiagnosticCode);
        closeGate.SetResult();
        Assert.Equal(CommandResultStatus.Completed, (await close1).Status);

        // 2. QueuePerKey per Document (e.g., files.save)
        var order = new List<string>();
        var save1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var save1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        platform.Register(
            new CommandDescriptor
            {
                Id = "workbench.action.files.save",
                Owner = CommandOwner.Builtin(),
                Title = "Save",
                Concurrency = CommandConcurrencyPolicy.QueuePerKey,
                ConcurrencyScope = CommandConcurrencyScope.Document,
            },
            async ctx =>
            {
                var tag = (string)ctx.Invocation.Arguments![0]!;
                order.Add($"start:{tag}");
                if (tag == "first")
                {
                    save1Entered.TrySetResult();
                    await save1Release.Task.ConfigureAwait(false);
                }
                order.Add($"end:{tag}");
                return tag;
            });

        var save1 = platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            Target = new CommandTarget(DocumentId: "doc-1"),
            Arguments = ["first"],
        }).AsTask();
        await save1Entered.Task;

        var save2 = platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Toolbar,
            WindowId = "win-1",
            WorkspaceEpoch = 1,
            Target = new CommandTarget(DocumentId: "doc-1"),
            Arguments = ["second"],
        }).AsTask();

        // Give save2 a moment to queue on the semaphore, then release save1.
        await Task.Delay(25);
        Assert.Equal(["start:first"], order);
        save1Release.SetResult();

        Assert.Equal(CommandResultStatus.Completed, (await save1).Status);
        Assert.Equal(CommandResultStatus.Completed, (await save2).Status);
        Assert.Equal(["start:first", "end:first", "start:second", "end:second"], order);

        // 2b. Queued command becomes Stale if workspace switches while waiting in queue.
        var q1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var q1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int q2Calls = 0;
        platform.Register(
            new CommandDescriptor
            {
                Id = "workbench.action.files.saveQueuedStale",
                Owner = CommandOwner.Builtin(),
                Title = "Save Queued",
                Concurrency = CommandConcurrencyPolicy.QueuePerKey,
                ConcurrencyScope = CommandConcurrencyScope.Document,
            },
            async ctx =>
            {
                var tag = (string)ctx.Invocation.Arguments![0]!;
                if (tag == "q1")
                {
                    q1Entered.TrySetResult();
                    await q1Release.Task.ConfigureAwait(false);
                }
                else
                {
                    q2Calls++;
                }
                return tag;
            });

        var q1Task = platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.saveQueuedStale",
            Origin = CommandOrigin.Toolbar,
            WindowId = "win-1",
            WorkspaceEpoch = lifetime.WorkspaceEpoch,
            Target = new CommandTarget(DocumentId: "doc-q"),
            Arguments = ["q1"],
        }).AsTask();
        await q1Entered.Task;

        var q2Task = platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.saveQueuedStale",
            Origin = CommandOrigin.Keybinding,
            WindowId = "win-1",
            WorkspaceEpoch = lifetime.WorkspaceEpoch,
            Target = new CommandTarget(DocumentId: "doc-q"),
            Arguments = ["q2"],
        }).AsTask();

        await Task.Delay(25);
        lifetime.AdvanceWorkspaceEpoch();
        q1Release.SetResult();

        Assert.Equal(CommandResultStatus.Completed, (await q1Task).Status);
        var q2Res = await q2Task;
        Assert.Equal(CommandResultStatus.Stale, q2Res.Status);
        Assert.Equal(CommandDiagnosticCode.WorkspaceEpochMismatch, q2Res.DiagnosticCode);
        Assert.Equal(0, q2Calls);

        // 3. CancelPrevious (e.g., quickOpen)
        var search1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        platform.Register(
            new CommandDescriptor
            {
                Id = "workbench.action.quickOpen",
                Owner = CommandOwner.Builtin(),
                Title = "Quick Open",
                Concurrency = CommandConcurrencyPolicy.CancelPrevious,
                ConcurrencyScope = CommandConcurrencyScope.Window,
            },
            async ctx =>
            {
                var q = (string)ctx.Invocation.Arguments![0]!;
                if (q == "old")
                {
                    search1Started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ctx.CancellationToken).ConfigureAwait(false);
                }
                return q;
            });

        var searchOld = platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.quickOpen",
            Origin = CommandOrigin.Palette,
            WindowId = "win-1",
            WorkspaceEpoch = lifetime.WorkspaceEpoch,
            Arguments = ["old"],
        }).AsTask();
        await search1Started.Task;

        var searchNew = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.quickOpen",
            Origin = CommandOrigin.Palette,
            WindowId = "win-1",
            WorkspaceEpoch = lifetime.WorkspaceEpoch,
            Arguments = ["new"],
        });

        Assert.Equal(CommandResultStatus.Completed, searchNew.Status);
        Assert.Equal("new", searchNew.Value);
        Assert.Equal(CommandResultStatus.Cancelled, (await searchOld).Status);
    }

    [Fact]
    public async Task FoundationIntegration_WindowScopeDisposalRejectsLateRequests_AndDiagnosticsAreSanitized()
    {
        var diagnostics = new InMemoryDiagnosticSink();
        await using var app = new ApplicationScope(diagnostics);
        var profile = app.GetOrCreateProfile(Path.Combine(Path.GetTempPath(), $"awacode-cmd-test-{Guid.NewGuid():N}"), isEphemeral: true);
        var window = app.CreateWindowScope(profile);

        var cmdLifetime = new WindowScopeCommandLifetime(window);
        var sink = FoundationCommandDiagnosticSink.ForWindow(window);
        using var context = new ContextKeyScope(window.ScopeId, ContextScopeLayer.Window);
        using var platform = new WindowCommandPlatform(cmdLifetime, context, diagnosticSink: sink);
        window.RegisterDisposable(platform, "command_platform");

        platform.RegisterLegacy("workbench.action.files.save", "Save", "workbench", () => { });

        var ok = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Keybinding,
            WindowId = window.Id.Value,
            WorkspaceEpoch = window.WorkspaceEpoch,
            Target = new CommandTarget(ResourceUri: "file:///Users/secret/private-project/secret.txt"),
            Arguments = ["TOP_SECRET_DOCUMENT_CONTENT"],
        });
        Assert.Equal(CommandResultStatus.Completed, ok.Status);

        // Verify Foundation diagnostic log recorded the command without leaking path or args.
        var entries = diagnostics.Snapshot();
        var cmdEntry = entries.Last(e => e.Category == DiagnosticCategories.Commands);
        Assert.Equal("command.completed", cmdEntry.EventName);
        Assert.Equal("workbench.action.files.save", cmdEntry.AnonymousTargetId);
        foreach (var entry in entries)
        {
            var combined = $"{entry.Category}|{entry.EventName}|{entry.OperationId}|{entry.ScopeId}|{entry.ErrorKind}|{entry.AnonymousTargetId}";
            Assert.DoesNotContain("secret.txt", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("TOP_SECRET", combined, StringComparison.OrdinalIgnoreCase);
        }

        // Disposing WindowScope rejects late requests immediately as Stale (WindowDisposed).
        await window.DisposeAsync();
        var late = await platform.ExecuteAsync(new CommandInvocation
        {
            CommandId = "workbench.action.files.save",
            Origin = CommandOrigin.Keybinding,
            WindowId = window.Id.Value,
            WorkspaceEpoch = window.WorkspaceEpoch,
        });
        Assert.Equal(CommandResultStatus.Stale, late.Status);
        Assert.Equal(CommandDiagnosticCode.WindowDisposed, late.DiagnosticCode);
    }
}
