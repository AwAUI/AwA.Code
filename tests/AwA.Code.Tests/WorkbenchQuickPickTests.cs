using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Desktop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchQuickPickTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-qp-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    public WorkbenchQuickPickTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    [Fact]
    public void QuickPickSingleSelectFiltersSkipsSeparatorsMapsByHandleAndRestoresFocus()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "sample.txt");
        File.WriteAllText(sampleFile, "hello\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var notifiedHandles = new List<int>();
        IReadOnlyList<ExtensionQuickPickItem> items =
        [
            new(null, "Transformations", IsSeparator: true),
            new(10, "Duplicate", Description: "first option"),
            new(null, "More", IsSeparator: true),
            new(20, "Duplicate", Description: "second option", Detail: "extra detail"),
            new(30, "Pinned", Description: "always", AlwaysShow: true),
        ];

        var pickTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(
                Title: "Choose Action",
                PlaceHolder: "Filter actions",
                MatchOnDescription: true),
            Task.FromResult(items),
            CancellationToken.None,
            (h, _) => { lock (notifiedHandles) notifiedHandles.Add(h); return Task.CompletedTask; }));

        WaitUntil(host, () => shell.IsQuickPickOpen);
        Assert.Equal("Choose Action", shell.ActiveQuickPickTitle);
        Assert.NotNull(host.FindAllBySlot("quickpick").SingleOrDefault());
        Assert.NotNull(host.FindAllBySlot("quickpick-title").SingleOrDefault());
        Assert.Equal(2, host.FindAllBySlot("quickpick-separator").Count);
        Assert.Equal(3, host.FindAllBySlot("quickpick-item").Count);

        // ArrowDown skips separators: 10 -> 20 -> 30, then ArrowUp -> 20.
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.ArrowUp);
        host.Frame();
        lock (notifiedHandles)
        {
            Assert.Contains(10, notifiedHandles);
            Assert.Contains(20, notifiedHandles);
            Assert.Contains(30, notifiedHandles);
        }

        // Filter on description ("second") -> matches handle 20 + AlwaysShow handle 30.
        host.TypeText("second");
        host.Frame();
        var visibleHandles = host.FindAllBySlot("quickpick-item")
            .Select(e => e.GetAttribute("data-handle") ?? "")
            .ToArray();
        Assert.Equal(["20", "30"], visibleHandles);

        // Enter selects exact handle 20 (NOT handle 10 despite identical label "Duplicate").
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var result = WaitTask(host, pickTask);
        Assert.True(result.Accepted);
        Assert.Equal(20, result.SelectedHandle);
        Assert.False(shell.IsQuickPickOpen);

        // Focus is restored to the active editor.
        host.TypeText("X");
        Assert.Equal("Xhello\n", shell.ActiveDocument!.Text);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void QuickPickAsyncItemsLoadingMultiPickAndEscapeCancel()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "multi.txt");
        File.WriteAllText(sampleFile, "base\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var itemsSource = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pickTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "Pick Many", CanPickMany: true),
            itemsSource.Task,
            CancellationToken.None));

        WaitUntil(host, () => shell.IsQuickPickOpen && shell.IsQuickPickLoading);
        Assert.NotNull(host.FindAllBySlot("quickpick-loading").SingleOrDefault());

        // Pressing Enter while still loading must NOT resolve or fake a selection.
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.False(pickTask.IsCompleted);

        // Resolve async items with handle 101 pre-picked.
        itemsSource.SetResult(
        [
            new(101, "Alpha", Picked: true),
            new(102, "Beta"),
            new(null, "Group", IsSeparator: true),
            new(103, "Gamma"),
        ]);

        WaitUntil(host, () => !shell.IsQuickPickLoading && host.FindAllBySlot("quickpick-item").Count == 3);

        // ArrowDown to Beta (102) and toggle with Space.
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Space);
        host.Frame();

        // Filter to Gamma (103), click it to pick while preserving off-filter picked 101 & 102.
        host.TypeText("Gamma");
        host.Frame();
        var gamma = host.FindAllBySlot("quickpick-item").Single();
        Assert.Equal("103", gamma.GetAttribute("data-handle"));
        host.Click(gamma);
        host.Frame();

        // Submit multi-pick with Enter.
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var multiResult = WaitTask(host, pickTask);
        Assert.True(multiResult.Accepted);
        Assert.Equal([101, 102, 103], multiResult.SelectedHandles);
        Assert.False(shell.IsQuickPickOpen);

        // Open another QuickPick and cancel with Escape -> restores editor focus.
        var cancelTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(PlaceHolder: "Cancel me"),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(1, "One")]),
            CancellationToken.None));

        WaitUntil(host, () => shell.IsQuickPickOpen);
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        var cancelled = WaitTask(host, cancelTask);
        Assert.False(cancelled.Accepted);
        Assert.Null(cancelled.SelectedHandle);
        Assert.False(shell.IsQuickPickOpen);

        host.TypeText("Z");
        Assert.Equal("Zbase\n", shell.ActiveDocument!.Text);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void QuickPickReentrancyCancellationAsyncErrorAndGenerationTeardown()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "edge.txt");
        File.WriteAllText(sampleFile, "edge\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // 1. Re-entrancy: second QuickPick cancels first cleanly.
        var first = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "First"),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(1, "One")]),
            CancellationToken.None));
        WaitUntil(host, () => shell.ActiveQuickPickTitle == "First");

        var second = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "Second"),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(2, "Two")]),
            CancellationToken.None));
        WaitUntil(host, () => shell.ActiveQuickPickTitle == "Second");

        var firstResult = WaitTask(host, first);
        Assert.False(firstResult.Accepted);

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        var secondResult = WaitTask(host, second);
        Assert.True(secondResult.Accepted);
        Assert.Equal(2, secondResult.SelectedHandle);

        // 2. External CancellationToken cancels cleanly and closes UI.
        using var cts = new CancellationTokenSource();
        var externalCancel = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "CancelByToken"),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(5, "Five")]),
            cts.Token));
        WaitUntil(host, () => shell.IsQuickPickOpen);
        cts.Cancel();
        var extCancelResult = WaitTask(host, externalCancel);
        Assert.False(extCancelResult.Accepted);
        WaitUntil(host, () => !shell.IsQuickPickOpen);

        // 3. Async ItemsTask error dismisses cleanly without crashing Workbench.
        var errorItems = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorPick = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "ErrorItems"),
            errorItems.Task,
            CancellationToken.None));
        WaitUntil(host, () => shell.IsQuickPickOpen && shell.IsQuickPickLoading);
        errorItems.SetException(new ExtensionHostBridgeException("QUICK_PICK_ITEMS_ERROR", "upstream failed"));
        var errorResult = WaitTask(host, errorPick);
        Assert.False(errorResult.Accepted);
        WaitUntil(host, () => !shell.IsQuickPickOpen);

        // 4. Host generation teardown revokes active QuickPick and restores focus.
        var genPick = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "HostGen42"),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(9, "Nine")]),
            CancellationToken.None,
            generation: 42));
        WaitUntil(host, () => shell.IsQuickPickOpen);
        shell.CancelQuickPicksForGeneration(42);
        var genResult = WaitTask(host, genPick);
        Assert.False(genResult.Accepted);
        WaitUntil(host, () => !shell.IsQuickPickOpen);

        host.TypeText("!");
        Assert.Equal("!edge\n", shell.ActiveDocument!.Text);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void QuickPickEmptyMultiPickDistinguishedFromCancelAndLateAsyncItemsAfterEscape()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "late.txt");
        File.WriteAllText(sampleFile, "late\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // 1. Empty multi-pick (0 items picked, Enter) -> Accepted == true with empty SelectedHandles [].
        var emptyMultiTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "Empty Multi", CanPickMany: true),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(1, "Alpha"), new(2, "Beta")]),
            CancellationToken.None));
        WaitUntil(host, () => shell.IsQuickPickOpen && !shell.IsQuickPickLoading);
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var emptyMultiResult = WaitTask(host, emptyMultiTask);
        Assert.True(emptyMultiResult.Accepted);
        Assert.NotNull(emptyMultiResult.SelectedHandles);
        Assert.Empty(emptyMultiResult.SelectedHandles);
        Assert.False(shell.IsQuickPickOpen);

        // 2. Cancelled multi-pick (Escape) -> Accepted == false (distinct from empty []).
        var cancelMultiTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "Cancel Multi", CanPickMany: true),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(1, "Alpha", Picked: true)]),
            CancellationToken.None));
        WaitUntil(host, () => shell.IsQuickPickOpen && !shell.IsQuickPickLoading);
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        var cancelMultiResult = WaitTask(host, cancelMultiTask);
        Assert.False(cancelMultiResult.Accepted);
        Assert.Null(cancelMultiResult.SelectedHandles);
        Assert.False(shell.IsQuickPickOpen);

        // 3. Async items arriving AFTER Escape closes QuickPick must be ignored cleanly without reopening.
        var lateItemsSource = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "Late Async"),
            lateItemsSource.Task,
            CancellationToken.None));
        WaitUntil(host, () => shell.IsQuickPickOpen && shell.IsQuickPickLoading);

        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        var lateCancelled = WaitTask(host, lateTask);
        Assert.False(lateCancelled.Accepted);
        Assert.False(shell.IsQuickPickOpen);

        // Now deliver the late async items after QuickPick was already dismissed.
        lateItemsSource.SetResult([new(77, "Late Item")]);
        DrainUi(host, shell);
        Assert.False(shell.IsQuickPickOpen);

        host.TypeText("L");
        Assert.Equal("Llate\n", shell.ActiveDocument!.Text);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void QuickPickTcsCompletedBeforeDispatcherDrainDeliversItemsOnceAndOldSessionCannotOverwriteNew()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "race.txt");
        File.WriteAllText(sampleFile, "race\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // 1. Complete TCS between ShowQuickPickAsync start and UI dispatcher drain -> must NOT get stuck loading or duplicate notify!
        var preDrainTcs = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new List<int>();
        var preDrainTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "PreDrain", CanPickMany: true),
            preDrainTcs.Task,
            CancellationToken.None,
            (h, _) => { lock (notified) notified.Add(h); return Task.CompletedTask; }));

        // Wait until InvokeOnUiAsync has enqueued the mount action, BEFORE draining UI queue.
        var waitQueueDeadline = DateTime.UtcNow.AddSeconds(5);
        while (queue.Actions.Count == 0 && DateTime.UtcNow < waitQueueDeadline)
            Thread.Sleep(5);
        Assert.True(queue.Actions.Count > 0, "Expected ShowQuickPickAsync to enqueue UI mount action.");

        // Complete TCS right before the UI thread drains the mount action.
        preDrainTcs.SetResult(
        [
            new(11, "PreDrainedFirst", Picked: true),
            new(12, "PreDrainedSecond"),
        ]);

        WaitUntil(host, () => shell.IsQuickPickOpen && !shell.IsQuickPickLoading && host.FindAllBySlot("quickpick-item").Count == 2);
        var firstRow = host.FindAllBySlot("quickpick-item").First();
        Assert.Equal("11", firstRow.GetAttribute("data-handle"));
        Assert.Equal("true", firstRow.GetAttribute("data-picked"));
        lock (notified)
        {
            Assert.Equal([11], notified);
        }

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        var preDrainResult = WaitTask(host, preDrainTask);
        Assert.True(preDrainResult.Accepted);
        Assert.Equal([11], preDrainResult.SelectedHandles);

        // 2. Old superseded session's late items/error cannot overwrite or dismiss a newer active session.
        var oldTcs = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldNotified = new List<int>();
        var oldTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "OldSession"),
            oldTcs.Task,
            CancellationToken.None,
            (h, _) => { lock (oldNotified) oldNotified.Add(h); return Task.CompletedTask; }));
        WaitUntil(host, () => shell.ActiveQuickPickTitle == "OldSession");

        var newTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(Title: "NewSession"),
            Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>([new(200, "FreshItem")]),
            CancellationToken.None));
        WaitUntil(host, () => shell.ActiveQuickPickTitle == "NewSession" && !shell.IsQuickPickLoading);
        Assert.False(WaitTask(host, oldTask).Accepted);

        // Resolve the old superseded session's TCS now -> NewSession must stay open with FreshItem untouched!
        oldTcs.SetResult([new(999, "StaleItem")]);
        DrainUi(host, shell);
        Assert.True(shell.IsQuickPickOpen);
        Assert.Equal("NewSession", shell.ActiveQuickPickTitle);
        Assert.Equal("200", host.FindAllBySlot("quickpick-item").Single().GetAttribute("data-handle"));
        lock (oldNotified)
        {
            Assert.Empty(oldNotified);
        }

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        var newResult = WaitTask(host, newTask);
        Assert.True(newResult.Accepted);
        Assert.Equal(200, newResult.SelectedHandle);

        // 3. Reopen cleanly right after completion (both pre-drain and async) without sticking in IsLoading=true.
        for (int round = 1; round <= 3; round++)
        {
            var reopenTcs = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reopenTask = Task.Run(() => shell.ShowQuickPickAsync(
                new ExtensionQuickPickOptions(Title: $"Reopen-{round}"),
                reopenTcs.Task,
                CancellationToken.None));

            if (round % 2 == 1)
            {
                var qDeadline = DateTime.UtcNow.AddSeconds(5);
                while (queue.Actions.Count == 0 && DateTime.UtcNow < qDeadline)
                    Thread.Sleep(2);
                reopenTcs.SetResult([new(300 + round, $"Item-{round}")]);
            }
            else
            {
                WaitUntil(host, () => shell.IsQuickPickOpen && shell.IsQuickPickLoading);
                reopenTcs.SetResult([new(300 + round, $"Item-{round}")]);
            }

            WaitUntil(host, () => shell.IsQuickPickOpen && !shell.IsQuickPickLoading && host.FindAllBySlot("quickpick-item").Count == 1);
            Assert.Equal($"Reopen-{round}", shell.ActiveQuickPickTitle);
            host.KeyDown(host.Focused, PhysicalKey.Enter);
            host.Frame();
            var reopenResult = WaitTask(host, reopenTask);
            Assert.True(reopenResult.Accepted);
            Assert.Equal(300 + round, reopenResult.SelectedHandle);
        }

        Assert.False(shell.IsQuickPickOpen);
        Assert.Empty(host.Diagnostics);
    }

    [RealExtensionHostFact]
    [Trait("Category", "RealExtensionHost")]
    public void RealHostQuickPickDuplicateLabelsAsyncMultiPickCancelAndDisableTeardown()
    {
        if (!ExtensionHostLocator.TryLocate(out var bundle) || bundle is null)
        {
            Assert.Fail(
                "Real Extension Host test was invoked, but no built Code OSS Extension Host bundle was found. " +
                "Build it with: node src/AwA.Code.ExtensionHost/build.mjs");
            return;
        }

        var sampleFile = Path.Combine(WorkspaceDir, "transform.txt");
        File.WriteAllText(sampleFile, "Hello World\n", new UTF8Encoding(false));

        var vsixPath = CreateRealQuickPickVsix("awacode.qp.e2e-1.0.0.vsix");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            ExtensionHostDirectory = bundle.Directory,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var installed = WaitTask(host, Task.Run(() => shell.InstallVsixAsync(vsixPath)));
        Assert.True(installed.Succeeded, installed.FailureMessage);
        var extId = installed.Extension!.ExtensionId;
        var enabled = WaitTask(host, Task.Run(() => shell.TrustAndEnableExtensionAsync(extId)));
        Assert.True(enabled.Succeeded, enabled.FailureMessage);

        // 1. Single-pick with duplicate labels + separator + onDidSelectItem + real editor edit.
        var singleCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qp.transformWithDuplicateLabels", []));
        WaitUntil(host, () => shell.IsQuickPickOpen && !shell.IsQuickPickLoading && host.FindAllBySlot("quickpick-item").Count == 2);

        // Move past first "Transform" (upper) to second "Transform" (lower), then press Enter.
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var singleResult = WaitTask(host, singleCmd);
        Assert.Equal("lower", singleResult.Result.GetProperty("chosenMode").GetString());
        Assert.True(singleResult.Result.GetProperty("applied").GetBoolean());
        Assert.Equal("hello world\n", shell.ActiveDocument!.Text);
        Assert.True(shell.ActiveEditor!.Undo());
        host.Frame();
        Assert.Equal("Hello World\n", shell.ActiveDocument.Text);

        // 2. Async Promise items + CanPickMany + keyboard selection + Enter.
        var asyncMultiCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qp.asyncMultiPick", []));
        WaitUntil(host, () => shell.IsQuickPickOpen);
        WaitUntil(host, () => !shell.IsQuickPickLoading && host.FindAllBySlot("quickpick-item").Count == 3);

        // Item 0 (alpha) is pre-picked; ArrowDown to item 1 (beta) and toggle with Space, then Enter.
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Space);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var asyncMultiResult = WaitTask(host, asyncMultiCmd);
        var pickedIds = asyncMultiResult.Result.GetProperty("picked")
            .EnumerateArray()
            .Select(e => e.GetString() ?? "")
            .ToArray();
        Assert.Equal(["alpha", "beta"], pickedIds);

        // 2b. Empty multi-pick (toggle off pre-picked alpha, Enter) -> returns empty array [] (NOT cancelled/undefined!).
        var emptyMultiCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qp.asyncMultiPick", []));
        WaitUntil(host, () => shell.IsQuickPickOpen && !shell.IsQuickPickLoading && host.FindAllBySlot("quickpick-item").Count == 3);
        host.KeyDown(host.Focused, PhysicalKey.Space); // uncheck pre-picked alpha
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var emptyMultiReal = WaitTask(host, emptyMultiCmd);
        Assert.False(emptyMultiReal.Result.GetProperty("cancelled").GetBoolean());
        Assert.Empty(emptyMultiReal.Result.GetProperty("picked").EnumerateArray().ToArray());

        // 3. Escape cancels QuickPick cleanly and restores focus.
        var cancelCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qp.transformWithDuplicateLabels", []));
        WaitUntil(host, () => shell.IsQuickPickOpen && !shell.IsQuickPickLoading);
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        var cancelResult = WaitTask(host, cancelCmd);
        Assert.True(cancelResult.Result.GetProperty("cancelled").GetBoolean());
        Assert.False(shell.IsQuickPickOpen);

        // 4. Disabling extension while QuickPick is open dismisses QuickPick and stops host cleanly.
        var teardownCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qp.transformWithDuplicateLabels", []));
        WaitUntil(host, () => shell.IsQuickPickOpen);
        var disabled = WaitTask(host, Task.Run(() => shell.DisableExtensionAsync(extId)));
        Assert.True(disabled.Succeeded, disabled.FailureMessage);
        WaitUntil(host, () => !shell.IsQuickPickOpen && !shell.IsExtensionHostRunning);

        // Wait for aborted command to settle (cancelled/disconnected).
        var settleDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!teardownCmd.IsCompleted && DateTime.UtcNow < settleDeadline)
        {
            if (queue.Actions.TryTake(out var act, TimeSpan.FromMilliseconds(20)))
            {
                act();
                host.Frame();
            }
        }

        // Editor remains fully usable after host teardown.
        shell.ActiveEditor!.FocusEditor();
        host.TypeText("OK:");
        Assert.Equal("OK:Hello World\n", shell.ActiveDocument.Text);
        Assert.Empty(host.Diagnostics);
    }

    private string CreateRealQuickPickVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = """
            {
              "name": "qp-e2e",
              "publisher": "awacode",
              "version": "1.0.0",
              "displayName": "AwA.Code QuickPick E2E",
              "description": "Self-owned MIT VSIX for native QuickPick verification.",
              "engines": { "vscode": "^1.150.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "awacode.qp.transformWithDuplicateLabels", "title": "QP E2E: Transform" },
                  { "command": "awacode.qp.asyncMultiPick", "title": "QP E2E: Async Multi Pick" }
                ]
              }
            }
            """;

        var extensionJs = """
            const vscode = require('vscode');

            exports.activate = function (context) {
              context.subscriptions.push(
                vscode.commands.registerCommand('awacode.qp.transformWithDuplicateLabels', async () => {
                  const selectedTrail = [];
                  const items = [
                    { label: 'Case Actions', kind: vscode.QuickPickItemKind.Separator },
                    { label: 'Transform', description: 'upper', mode: 'upper' },
                    { label: 'Transform', description: 'lower', mode: 'lower' },
                  ];
                  const picked = await vscode.window.showQuickPick(items, {
                    title: 'Select Case Transform',
                    placeHolder: 'Pick transform',
                    matchOnDescription: true,
                    onDidSelectItem: item => {
                      if (item && item.mode) selectedTrail.push(item.mode);
                    },
                  });
                  if (!picked) {
                    return { cancelled: true, selectedTrail };
                  }
                  const editor = vscode.window.activeTextEditor;
                  if (!editor) {
                    return { cancelled: false, chosenMode: picked.mode, applied: false, selectedTrail };
                  }
                  const doc = editor.document;
                  const fullRange = new vscode.Range(
                    new vscode.Position(0, 0),
                    doc.positionAt(doc.getText().length)
                  );
                  const current = doc.getText();
                  const next = picked.mode === 'upper' ? current.toUpperCase() : current.toLowerCase();
                  const applied = await editor.edit(b => b.replace(fullRange, next));
                  return { cancelled: false, chosenMode: picked.mode, applied, selectedTrail };
                }),

                vscode.commands.registerCommand('awacode.qp.asyncMultiPick', async () => {
                  const asyncItems = new Promise(resolve => {
                    setTimeout(() => {
                      resolve([
                        { label: 'Alpha', id: 'alpha', picked: true },
                        { label: 'Beta', id: 'beta' },
                        { label: 'Separator', kind: vscode.QuickPickItemKind.Separator },
                        { label: 'Gamma', id: 'gamma' },
                      ]);
                    }, 60);
                  });
                  const picked = await vscode.window.showQuickPick(asyncItems, {
                    title: 'Async Multi Pick',
                    canPickMany: true,
                  });
                  return {
                    cancelled: picked === undefined,
                    picked: Array.isArray(picked) ? picked.map(i => i.id) : [],
                  };
                })
              );
            };
            """;

        using var archive = ZipFile.Open(vsixPath, ZipArchiveMode.Create);
        WriteEntry(archive, "extension/package.json", packageJson);
        WriteEntry(archive, "extension/extension.cjs", extensionJs);
        return vsixPath;
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private void DrainUi(ArcTestHost host, Workbench shell)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (shell.IsBusy || queue.Actions.Count > 0)
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out draining Workbench UI queue.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(50)))
            {
                action();
                host.Frame();
            }
        }
        host.AdvanceClock(50);
    }

    [Fact]
    public void QuickPickStacksAboveEditorStickyScrollAndMainWorkspace()
    {
        var sb = new StringBuilder();
        sb.AppendLine("[data-sonner-toast] [data-icon] {");
        for (int i = 0; i < 120; i++)
            sb.AppendLine($"  --prop-{i}: {i}px;");
        sb.AppendLine("}");
        var cssFile = Path.Combine(WorkspaceDir, "globals.css");
        File.WriteAllText(cssFile, sb.ToString());

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = cssFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // Scroll down inside the CSS rule so editor sticky scroll activates at the top of the editor viewport.
        var activeEditor = shell.ActiveEditor;
        Assert.NotNull(activeEditor);
        activeEditor!.RevealLine(90);
        host.AdvanceClock(250);
        host.Frame();
        DrainUi(host, shell);

        var sticky = host.FindBySlot("arc-sticky-scroll");
        Assert.NotNull(sticky);
        var stickyRect = sticky!.GetBoundingClientRect();
        Assert.True(stickyRect.Height > 0f, "Expected editor sticky scroll header to be visible.");

        IReadOnlyList<ExtensionQuickPickItem> items =
        [
            new(1, "创建新分支...", Description: "从当前 HEAD 创建并切换"),
            new(null, "本地分支", IsSeparator: true),
            new(2, "master", Description: "当前 · origin/master", Picked: true),
            new(null, "远程分支", IsSeparator: true),
            new(3, "origin/master", Description: "远程跟踪分支"),
        ];

        var pickTask = Task.Run(() => shell.ShowQuickPickAsync(
            new ExtensionQuickPickOptions(
                Title: "切换或创建 Git 分支",
                PlaceHolder: "选择要切换的分支，或创建新分支"),
            Task.FromResult(items),
            CancellationToken.None));

        WaitUntil(host, () => shell.IsQuickPickOpen);
        host.Frame();

        var mainEl = host.FindAll(e => e.Classes.Contains("wb-main")).Single();
        Assert.NotNull(mainEl.ComputedStyle);
        Assert.False(mainEl.ComputedStyle!.ZIndex.IsAuto);
        Assert.Equal(0, mainEl.ComputedStyle.ZIndex.Value);

        var shade = host.FindBySlot("quickpick-backdrop");
        Assert.NotNull(shade);
        Assert.NotNull(shade!.ComputedStyle);
        Assert.False(shade.ComputedStyle!.ZIndex.IsAuto);
        Assert.True(shade.ComputedStyle.ZIndex.Value >= 65);

        var panel = host.FindBySlot("quickpick");
        Assert.NotNull(panel);
        var panelRect = panel!.GetBoundingClientRect();

        float overlapLeft = Math.Max(stickyRect.Left, panelRect.Left);
        float overlapRight = Math.Min(stickyRect.Right, panelRect.Right);
        float overlapTop = Math.Max(stickyRect.Top, panelRect.Top);
        float overlapBottom = Math.Min(stickyRect.Bottom, panelRect.Bottom);
        Assert.True(
            overlapRight > overlapLeft && overlapBottom > overlapTop,
            $"Expected sticky scroll ({stickyRect}) and QuickPick panel ({panelRect}) to overlap.");

        var overlapPoint = new AwAUI.Point(
            (overlapLeft + overlapRight) * 0.5f,
            (overlapTop + overlapBottom) * 0.5f);
        var hit = host.Pipeline.HitTest(overlapPoint);
        Assert.NotNull(hit);

        bool hitInsideQuickPick = false;
        bool hitInsideSticky = false;
        for (var cursor = hit; cursor is not null; cursor = cursor.Parent)
        {
            if (ReferenceEquals(cursor, panel))
                hitInsideQuickPick = true;
            if (ReferenceEquals(cursor, sticky))
                hitInsideSticky = true;
        }

        Assert.True(hitInsideQuickPick, $"Expected hit at {overlapPoint} to land inside QuickPick panel, got '{hit!.GetAttribute("data-slot") ?? hit.Tag}'.");
        Assert.False(hitInsideSticky, "Editor sticky scroll must never paint or capture hits above QuickPick.");

        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        var result = WaitTask(host, pickTask);
        Assert.False(result.Accepted);
        Assert.Empty(host.Diagnostics);
    }

    private T WaitTask<T>(ArcTestHost host, Task<T> task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!task.IsCompleted)
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out waiting for async QuickPick task.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
        return task.GetAwaiter().GetResult();
    }

    private void WaitUntil(ArcTestHost host, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out waiting for QuickPick UI state.");
            if (queue.Actions.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
            {
                action();
                host.Frame();
            }
        }
        while (queue.Actions.TryTake(out var action))
        {
            action();
            host.Frame();
        }
    }

    public void Dispose()
    {
        Reactive.CurrentThreadDispatcher = previousDispatcher;
        queue.Actions.Dispose();
        try { tempRoot.Delete(true); } catch { }
    }

    private sealed class TestDispatcher : IDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public readonly BlockingCollection<Action> Actions = new();
        public bool CheckAccess() => Environment.CurrentManagedThreadId == owner;
        public void Post(Action action) => Actions.Add(action);
    }
}
