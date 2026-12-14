using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchQuickInputTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-wb-qi-");
    private readonly IDispatcher? previousDispatcher = Reactive.CurrentThreadDispatcher;
    private readonly TestDispatcher queue = new();

    private string WorkspaceDir => Path.Combine(tempRoot.FullName, "workspace");
    private string ProfileDir => Path.Combine(tempRoot.FullName, "profile");
    private string PackagesDir => Path.Combine(tempRoot.FullName, "vsix");

    public WorkbenchQuickInputTests()
    {
        Reactive.CurrentThreadDispatcher = queue;
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(ProfileDir);
        Directory.CreateDirectory(PackagesDir);
    }

    [Fact]
    public void InputBoxTitlePromptPlaceholderValueSelectionButtonsFocusRestoreAndShortcutBlocking()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "inputbox.txt");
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

        var triggeredButtons = new List<int>();
        var inputTask = Task.Run(() => shell.ShowInputBoxAsync(
            new QuickInputBoxOptions(
                Title: "Rename Symbol",
                Prompt: "Enter a new identifier",
                PlaceHolder: "New name...",
                Value: "myOldValue",
                ValueSelectionStart: 2,
                ValueSelectionEnd: 5,
                IgnoreFocusOut: true,
                Step: 1,
                TotalSteps: 2,
                Buttons:
                [
                    new(QuickInputButton.BackButtonHandle, Tooltip: "Back", IsBack: true),
                    new(42, Tooltip: "Suggest", IconId: "plus"),
                ]),
            validateInput: null,
            cancellation: CancellationToken.None,
            onTriggerButton: (h, _) => { lock (triggeredButtons) triggeredButtons.Add(h); return Task.CompletedTask; }));

        WaitUntil(host, () => shell.IsInputBoxOpen);
        Assert.True(shell.IsQuickInputOpen);
        Assert.Equal("Rename Symbol", shell.ActiveQuickInputTitle);

        var dialog = host.FindBySlot("inputbox");
        Assert.NotNull(dialog);
        Assert.Equal("dialog", dialog.GetAttribute("role"));
        Assert.Equal("false", dialog.GetAttribute("data-password"));
        Assert.NotNull(host.FindBySlot("inputbox-title"));
        Assert.NotNull(host.FindBySlot("inputbox-step"));
        Assert.NotNull(host.FindBySlot("inputbox-prompt"));

        // Verify valueSelection applied accurately on mount (range [2, 5) = "Old").
        var inputEl = Assert.IsType<InputElement>(host.FindBySlot("inputbox-input"));
        Assert.Equal("myOldValue", inputEl.Value);
        Assert.Equal(2, inputEl.SelectionStart);
        Assert.Equal(5, inputEl.SelectionEnd);
        Assert.Same(inputEl, host.Focused);

        // Verify workbench shortcuts (Shift+F10 context menu, F1 palette) do NOT leak through while InputBox is open.
        host.KeyDown(host.Focused, PhysicalKey.F10, mods: KeyModifiers.Shift);
        host.Frame();
        Assert.False(shell.IsEditorContextMenuOpen);
        host.KeyDown(host.Focused, PhysicalKey.F1);
        host.Frame();
        Assert.True(shell.IsInputBoxOpen);

        // Clicking backdrop with IgnoreFocusOut=true must NOT cancel.
        var backdrop = host.FindBySlot("inputbox-backdrop");
        Assert.NotNull(backdrop);
        host.ClickAt(new Point(8, 8));
        host.Frame();
        Assert.True(shell.IsInputBoxOpen);
        Assert.False(inputTask.IsCompleted);

        // Clicking header buttons triggers callback without closing InputBox.
        var suggestBtn = host.FindAllBySlot("inputbox-button")
            .Single(b => b.GetAttribute("data-button-handle") == "42");
        host.Click(suggestBtn);
        host.Frame();
        Assert.True(shell.IsInputBoxOpen);
        lock (triggeredButtons)
        {
            Assert.Equal([42], triggeredButtons);
        }

        // Refocus input (selection was [2,5) = "Old"), type "New" -> replaces ONLY selected range -> "myNewValue".
        inputEl.Focus();
        inputEl.SetSelectionRange(2, 5);
        host.Frame();
        host.TypeText("New");
        host.Frame();
        Assert.Equal("myNewValue", inputEl.Value);

        // Enter accepts and restores focus to editor.
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var result = WaitTask(host, inputTask);
        Assert.True(result.Accepted);
        Assert.Equal("myNewValue", result.Value);
        Assert.False(shell.IsInputBoxOpen);
        Assert.False(shell.IsQuickInputOpen);

        host.TypeText("!");
        Assert.Equal("!hello\n", shell.ActiveDocument!.Text);

        // Backdrop click cancels when IgnoreFocusOut=false.
        var cancelTask = Task.Run(() => shell.ShowInputBoxAsync(
            new QuickInputBoxOptions(Title: "Cancelable", IgnoreFocusOut: false),
            cancellation: CancellationToken.None));
        WaitUntil(host, () => shell.IsInputBoxOpen);
        host.ClickAt(new Point(8, 8));
        host.Frame();
        var cancelResult = WaitTask(host, cancelTask);
        Assert.False(cancelResult.Accepted);
        Assert.Null(cancelResult.Value);
        Assert.False(shell.IsInputBoxOpen);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void InputBoxPasswordMasksInputDisablesCopyAndNeverLeaksSecretToDiagnostics()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "secret.txt");
        File.WriteAllText(sampleFile, "doc\n");

        var diagnostics = new InMemoryDiagnosticSink();
        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
            Diagnostics = diagnostics,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        const string secret = "TopSecret#987654!";
        var inputTask = Task.Run(() => shell.ShowInputBoxAsync(
            new QuickInputBoxOptions(
                Title: "Enter Token",
                Prompt: "API secret",
                Password: true),
            validateInput: (val, _) =>
            {
                if (val.Contains("boom", StringComparison.Ordinal))
                    throw new InvalidOperationException("validator faulted");
                return Task.FromResult<QuickInputValidationMessage?>(null);
            },
            cancellation: CancellationToken.None));

        WaitUntil(host, () => shell.IsInputBoxOpen);
        var dialog = host.FindBySlot("inputbox");
        Assert.NotNull(dialog);
        Assert.Equal("true", dialog.GetAttribute("data-password"));

        var inputEl = Assert.IsType<InputElement>(host.FindBySlot("inputbox-input"));
        Assert.True(inputEl.IsPassword);
        Assert.Equal("password", inputEl.GetAttribute("type"));

        host.TypeText(secret);
        host.Frame();
        inputEl.SelectAll();
        // Password input must NEVER expose selected text to clipboard copy.
        Assert.Equal("", inputEl.SelectedText);

        // Even when validator throws, secret value must never appear in diagnostics or LastError.
        host.TypeText("boom");
        WaitUntil(host, () => host.FindBySlot("inputbox-validation") is not null);
        foreach (var evt in diagnostics.Snapshot())
        {
            Assert.DoesNotContain(secret, evt.Category ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain(secret, evt.EventName ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain(secret, evt.ErrorKind ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain(secret, evt.AnonymousTargetId ?? "", StringComparison.Ordinal);
        }
        Assert.DoesNotContain(secret, shell.LastError ?? "", StringComparison.Ordinal);

        // Escape cancels cleanly.
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        var res = WaitTask(host, inputTask);
        Assert.False(res.Accepted);
        Assert.Null(res.Value);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void InputBoxAsyncValidationDropsOutOfOrderCancelsDeterministicallyAndGatesAccept()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "validate.txt");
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

        var calls = new ConcurrentQueue<(string Value, CancellationToken Token, TaskCompletionSource<QuickInputValidationMessage?> Tcs)>();
        var inputTask = Task.Run(() => shell.ShowInputBoxAsync(
            new QuickInputBoxOptions(Title: "Validated Input"),
            validateInput: (val, ct) =>
            {
                var tcs = new TaskCompletionSource<QuickInputValidationMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                calls.Enqueue((val, ct, tcs));
                return tcs.Task;
            },
            cancellation: CancellationToken.None));

        WaitUntil(host, () => shell.IsInputBoxOpen);

        // 1. Type "a" -> starts V1.
        host.TypeText("a");
        WaitUntil(host, () => calls.Count == 1);
        Assert.True(calls.TryDequeue(out var v1));
        Assert.Equal("a", v1.Value);
        Assert.False(v1.Token.IsCancellationRequested);
        Assert.True(shell.IsQuickInputBusy);

        // 2. Type "b" -> immediately cancels V1 deterministically and starts V2 ("ab").
        host.TypeText("b");
        WaitUntil(host, () => calls.Count == 1);
        Assert.True(calls.TryDequeue(out var v2));
        Assert.Equal("ab", v2.Value);
        Assert.True(v1.Token.IsCancellationRequested);
        Assert.False(v2.Token.IsCancellationRequested);

        // 3. Complete V2 (valid) first, THEN complete stale V1 with an Error -> stale V1 MUST be dropped!
        v2.Tcs.SetResult(null);
        WaitUntil(host, () => !shell.IsQuickInputBusy);
        v1.Tcs.SetResult(new QuickInputValidationMessage("Stale error from V1", QuickInputValidationSeverity.Error));
        DrainUi(host, shell);
        Assert.Null(host.FindBySlot("inputbox-validation"));
        Assert.Equal("none", host.FindBySlot("inputbox")!.GetAttribute("data-validation-severity"));

        // 4. Type "!" -> V3 returns Error -> Enter MUST be blocked!
        host.TypeText("!");
        WaitUntil(host, () => calls.Count == 1);
        Assert.True(calls.TryDequeue(out var v3));
        v3.Tcs.SetResult(new QuickInputValidationMessage("Invalid character", QuickInputValidationSeverity.Error));
        WaitUntil(host, () => host.FindBySlot("inputbox-validation") is not null);
        Assert.Equal("error", host.FindBySlot("inputbox-validation")!.GetAttribute("data-severity"));

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.True(shell.IsInputBoxOpen);
        Assert.False(inputTask.IsCompleted);

        // 5. Press Backspace -> "ab", press Enter WHILE V4 is still in-flight -> resolves Warning -> auto-accepts!
        host.KeyDown(host.Focused, PhysicalKey.Backspace);
        WaitUntil(host, () => calls.Count == 1);
        Assert.True(calls.TryDequeue(out var v4));
        Assert.Equal("ab", v4.Value);

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.False(inputTask.IsCompleted);

        v4.Tcs.SetResult(new QuickInputValidationMessage("Short name warning", QuickInputValidationSeverity.Warning));
        var accepted = WaitTask(host, inputTask);
        Assert.True(accepted.Accepted);
        Assert.Equal("ab", accepted.Value);
        Assert.False(shell.IsInputBoxOpen);

        // 6. Escape while validating deterministically cancels in-flight validation token.
        var cancelDuringValTask = Task.Run(() => shell.ShowInputBoxAsync(
            new QuickInputBoxOptions(Title: "Cancel While Validating"),
            validateInput: (val, ct) =>
            {
                var tcs = new TaskCompletionSource<QuickInputValidationMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
                calls.Enqueue((val, ct, tcs));
                return tcs.Task;
            },
            cancellation: CancellationToken.None));
        WaitUntil(host, () => shell.IsInputBoxOpen);
        host.TypeText("x");
        WaitUntil(host, () => calls.Count == 1);
        Assert.True(calls.TryDequeue(out var v5));
        Assert.False(v5.Token.IsCancellationRequested);

        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        Assert.True(v5.Token.IsCancellationRequested);
        var cancelled = WaitTask(host, cancelDuringValTask);
        Assert.False(cancelled.Accepted);
        Assert.False(shell.IsInputBoxOpen);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void InputBoxAndImperativeQuickPickRespectImeCompositionWithoutPrematureSubmit()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "ime.txt");
        File.WriteAllText(sampleFile, "ime\n");

        using var host = new ArcTestHost(1360, 814);
        var ime = new TestTextInputMethod();
        host.Root.Input.TextInputMethod = ime;

        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        // 1. InputBox during IME composition: Enter and Escape must NOT submit or cancel.
        var inputTask = Task.Run(() => shell.ShowInputBoxAsync(
            new QuickInputBoxOptions(Title: "IME Input"),
            cancellation: CancellationToken.None));
        WaitUntil(host, () => shell.IsInputBoxOpen && ime.Client is not null);

        ime.Client!.SetComposition("nihao", new TextInputRange(0, 5));
        host.Frame();
        var inputEl = Assert.IsType<InputElement>(host.FindBySlot("inputbox-input"));
        Assert.True(inputEl.IsComposing);

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.True(shell.IsInputBoxOpen);
        Assert.False(inputTask.IsCompleted);

        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        Assert.True(shell.IsInputBoxOpen);
        Assert.False(inputTask.IsCompleted);

        // Commit composition -> now Enter submits committed text.
        ime.Client.Commit("你好");
        host.Frame();
        Assert.False(inputEl.IsComposing);
        Assert.Equal("你好", inputEl.Value);

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        var inputRes = WaitTask(host, inputTask);
        Assert.True(inputRes.Accepted);
        Assert.Equal("你好", inputRes.Value);

        // 2. Imperative QuickPick during IME composition: Enter must NOT fire onDidAccept prematurely.
        int acceptCount = 0;
        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch
            {
                Id = 7,
                Visible = true,
                Title = "IME Pick",
                Items = new QuickInputPickItem[] { new(1, "你好世界"), new(2, "其他") },
            },
            new QuickInputPickCallbacks
            {
                OnDidAcceptAsync = (_, _) => { Interlocked.Increment(ref acceptCount); return Task.CompletedTask; },
            })));

        WaitUntil(host, () => shell.IsQuickPickOpen && ime.Client is not null);
        ime.Client!.SetComposition("ni", new TextInputRange(0, 2));
        host.Frame();

        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.Equal(0, Volatile.Read(ref acceptCount));

        ime.Client.Commit("你好");
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.Equal(1, Volatile.Read(ref acceptCount));

        WaitTask(host, Task.Run(() => shell.DisposeQuickPickAsync(7)));
        Assert.False(shell.IsQuickPickOpen);
        Assert.Empty(host.Diagnostics);
    }

    [Fact]
    public void CreateQuickPickIncrementalUpdatesStableHandlesButtonsBusyEnabledAcceptNoAutoDisposeHideShowReuseAndCleanup()
    {
        var sampleFile = Path.Combine(WorkspaceDir, "iqp.txt");
        File.WriteAllText(sampleFile, "editor\n");

        using var host = new ArcTestHost(1360, 814);
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = sampleFile,
            ProfileDirectory = ProfileDir,
            DisableExtensionHost = true,
        });
        host.Mount(shell);
        DrainUi(host, shell);

        var values = new List<string>();
        var activeEvents = new List<int[]>();
        var selectionEvents = new List<int[]>();
        var buttonEvents = new List<int>();
        var itemButtonEvents = new List<(int ItemHandle, int ButtonHandle)>();
        int acceptCount = 0;
        int hideCount = 0;

        var callbacks = new QuickInputPickCallbacks
        {
            OnDidChangeValueAsync = (_, v, _) => { lock (values) values.Add(v); return Task.CompletedTask; },
            OnDidChangeActiveAsync = (_, handles, _) => { lock (activeEvents) activeEvents.Add([.. handles]); return Task.CompletedTask; },
            OnDidChangeSelectionAsync = (_, handles, _) => { lock (selectionEvents) selectionEvents.Add([.. handles]); return Task.CompletedTask; },
            OnDidTriggerButtonAsync = (_, btn, _) => { lock (buttonEvents) buttonEvents.Add(btn); return Task.CompletedTask; },
            OnDidTriggerItemButtonAsync = (_, item, btn, _) => { lock (itemButtonEvents) itemButtonEvents.Add((item, btn)); return Task.CompletedTask; },
            OnDidAcceptAsync = (_, _) => { Interlocked.Increment(ref acceptCount); return Task.CompletedTask; },
            OnDidHideAsync = (_, _) => { Interlocked.Increment(ref hideCount); return Task.CompletedTask; },
        };

        // 1. Create & show with separators, header buttons, and item inline button.
        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch
            {
                Id = 10,
                Generation = 5,
                Visible = true,
                Title = "Step 1",
                Step = 1,
                TotalSteps = 2,
                Placeholder = "Pick item",
                MatchOnDescription = true,
                Buttons = new QuickInputButton[]
                {
                    new(QuickInputButton.BackButtonHandle, Tooltip: "Back", IsBack: true),
                    new(9, Tooltip: "Refresh", IconId: "refresh"),
                },
                Items = new QuickInputPickItem[]
                {
                    new(100, "Alpha", Description: "first"),
                    new(null, "Primary", IsSeparator: true),
                    new(200, "Beta", Description: "second", Buttons: [new(77, Tooltip: "Edit Beta", IconId: "pencil")]),
                    new(300, "Gamma", Description: "third"),
                },
            },
            callbacks)));

        WaitUntil(host, () => shell.IsQuickPickOpen && host.FindAllBySlot("quickpick-item").Count == 3);
        Assert.Equal("imperative", host.FindBySlot("quickpick")!.GetAttribute("data-quickinput-mode"));
        Assert.Equal("10", host.FindBySlot("quickpick")!.GetAttribute("data-quickinput-id"));
        Assert.Equal(1, shell.ImperativeQuickPickCount);

        // Move active to handle 200 ("Beta").
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        var activeRow = host.FindAllBySlot("quickpick-item").Single(r => r.GetAttribute("data-active") == "true");
        Assert.Equal("200", activeRow.GetAttribute("data-handle"));

        // 2. Incremental item update inserting handle 50 ABOVE handle 200 -> active stays on stable handle 200!
        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch
            {
                Id = 10,
                Generation = 5,
                Busy = true,
                Items = new QuickInputPickItem[]
                {
                    new(50, "Zero", Description: "inserted"),
                    new(100, "Alpha", Description: "first"),
                    new(200, "Beta", Description: "second", Buttons: [new(77, Tooltip: "Edit Beta", IconId: "pencil")]),
                    new(300, "Gamma", Description: "third"),
                },
            })));
        host.Frame();
        Assert.True(shell.IsQuickInputBusy);
        Assert.NotNull(host.FindBySlot("quickpick-busy"));
        Assert.Equal(4, host.FindAllBySlot("quickpick-item").Count);
        activeRow = host.FindAllBySlot("quickpick-item").Single(r => r.GetAttribute("data-active") == "true");
        Assert.Equal("200", activeRow.GetAttribute("data-handle"));

        // 3. Enabled=false blocks Enter/button triggers until re-enabled.
        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch { Id = 10, Generation = 5, Busy = false, Enabled = false })));
        host.Frame();
        Assert.Equal("false", host.FindBySlot("quickpick")!.GetAttribute("data-enabled"));
        host.KeyDown(host.FindBySlot("quickpick")!, PhysicalKey.Enter);
        host.Frame();
        Assert.Equal(0, Volatile.Read(ref acceptCount));

        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch { Id = 10, Generation = 5, Enabled = true })));
        host.Frame();

        // 4. Header button & item inline button trigger without accepting row or hiding.
        var headerBtn = host.FindAllBySlot("quickpick-button").Single(b => b.GetAttribute("data-button-handle") == "9");
        host.Click(headerBtn);
        host.Frame();
        var inlineBtn = host.FindAllBySlot("quickpick-item-button")
            .Single(b => b.GetAttribute("data-item-handle") == "200" && b.GetAttribute("data-button-handle") == "77");
        host.Click(inlineBtn);
        host.Frame();
        Assert.Equal(0, Volatile.Read(ref acceptCount));
        Assert.True(shell.IsQuickPickOpen);
        lock (buttonEvents) Assert.Equal([9], buttonEvents);
        lock (itemButtonEvents) Assert.Equal([(200, 77)], itemButtonEvents);

        // 5. Filtering fires OnDidChangeValue and keeps stable handle.
        var qpInput = host.FindBySlot("quickpick-input")!;
        qpInput.Focus();
        host.Frame();
        host.TypeText("second");
        host.Frame();
        var filteredHandles = host.FindAllBySlot("quickpick-item").Select(e => e.GetAttribute("data-handle") ?? "").ToArray();
        Assert.Equal(["200"], filteredHandles);
        lock (values) Assert.Contains("second", values);

        // 6. Enter fires OnDidChangeSelection([200]) + OnDidAccept, and DOES NOT auto-hide or auto-dispose!
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.Equal(1, Volatile.Read(ref acceptCount));
        Assert.Equal(0, Volatile.Read(ref hideCount));
        Assert.True(shell.IsQuickPickOpen);
        Assert.Equal(1, shell.ImperativeQuickPickCount);
        lock (selectionEvents) Assert.Contains(selectionEvents, s => s.SequenceEqual([200]));

        // 7. Multi-step update in place (CanSelectMany=true, Step 2/2) + Space/Click selection + Enter without hiding.
        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch
            {
                Id = 10,
                Generation = 5,
                Title = "Step 2",
                Step = 2,
                Value = "",
                CanSelectMany = true,
                Items = new QuickInputPickItem[]
                {
                    new(401, "Option One"),
                    new(402, "Option Two"),
                },
                SelectedItemHandles = new[] { 401 },
            })));
        host.Frame();
        Assert.Equal("Step 2", shell.ActiveQuickPickTitle);
        var optTwo = host.FindAllBySlot("quickpick-item").Single(e => e.GetAttribute("data-handle") == "402");
        host.Click(optTwo);
        host.Frame();
        lock (selectionEvents) Assert.Contains(selectionEvents, s => s.SequenceEqual([401, 402]));
        host.Click(host.FindBySlot("quickpick-confirm")!);
        host.Frame();
        Assert.Equal(2, Volatile.Read(ref acceptCount));
        Assert.True(shell.IsQuickPickOpen);

        // 8. Reusable Hide -> Show preserves instance & restores focus on Hide.
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();
        Assert.False(shell.IsQuickPickOpen);
        Assert.Equal(1, Volatile.Read(ref hideCount));
        Assert.Equal(1, shell.ImperativeQuickPickCount);

        // Focus restored to editor while hidden.
        host.TypeText("H");
        Assert.Equal("Heditor\n", shell.ActiveDocument!.Text);

        // Re-show the SAME id=10!
        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch { Id = 10, Generation = 5, Visible = true })));
        WaitUntil(host, () => shell.IsQuickPickOpen);
        Assert.Equal("Step 2", shell.ActiveQuickPickTitle);
        Assert.Equal(2, host.FindAllBySlot("quickpick-item").Count);

        // 9. Create a second hidden instance on same generation (id=11), then host disconnect tears down BOTH!
        WaitTask(host, Task.Run(() => shell.CreateOrUpdateQuickPickAsync(
            new QuickInputPickPatch
            {
                Id = 11,
                Generation = 5,
                Visible = false,
                Title = "Hidden Second",
            },
            callbacks)));
        Assert.Equal(2, shell.ImperativeQuickPickCount);

        shell.CancelQuickPicksForGeneration(5);
        WaitUntil(host, () => !shell.IsQuickPickOpen && shell.ImperativeQuickPickCount == 0);

        // Focus restored to editor cleanly after host disconnect teardown.
        host.TypeText("D");
        Assert.Equal("HDeditor\n", shell.ActiveDocument.Text);
        Assert.Empty(host.Diagnostics);
    }

    [RealExtensionHostFact]
    [Trait("Category", "RealExtensionHost")]
    public void RealHostShowInputBoxAndCreateQuickPickEndToEndWorkflow()
    {
        if (!ExtensionHostLocator.TryLocate(out var bundle) || bundle is null)
        {
            Assert.Fail(
                "Real Extension Host test was invoked, but no built Code OSS Extension Host bundle was found. " +
                "Build it with: node src/AwA.Code.ExtensionHost/build.mjs");
            return;
        }

        var sampleFile = Path.Combine(WorkspaceDir, "real-qi.txt");
        File.WriteAllText(sampleFile, "hello\n", new UTF8Encoding(false));
        var vsixPath = CreateRealQuickInputVsix("awacode.qi.e2e-1.0.0.vsix");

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

        // 1. Real showInputBox with valueSelection + async validateInput blocking error + Enter accept.
        var inputCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qi.inputBoxFlow", []));
        WaitUntil(host, () => shell.IsInputBoxOpen);

        var inputEl = Assert.IsType<InputElement>(host.FindBySlot("inputbox-input"));
        Assert.Equal("prefix_mid_suffix", inputEl.Value);
        Assert.Equal(7, inputEl.SelectionStart);
        Assert.Equal(10, inputEl.SelectionEnd);

        // Replace selected "mid" with "bad" -> validator returns error -> Enter blocked!
        host.TypeText("bad");
        WaitUntil(host, () => host.FindBySlot("inputbox-validation") is not null);
        Assert.Equal("error", host.FindBySlot("inputbox-validation")!.GetAttribute("data-severity"));
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();
        Assert.True(shell.IsInputBoxOpen);
        Assert.False(inputCmd.IsCompleted);

        // Replace "bad" with "ok" -> validator clears -> Enter accepts!
        inputEl.SetSelectionRange(7, 10);
        host.Frame();
        host.TypeText("ok");
        WaitUntil(host, () => host.FindBySlot("inputbox-validation") is null && !shell.IsQuickInputBusy);
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        var inputRes = WaitTask(host, inputCmd);
        Assert.Equal("prefix_ok_suffix", inputRes.Result.GetProperty("value").GetString());
        Assert.False(shell.IsInputBoxOpen);

        // 2. Real createQuickPick multi-step wizard: Back button, incremental items, FIFO selection->accept without auto-hide, hide/show reuse, dispose!
        var wizardCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qi.createQuickPickWizard", []));
        WaitUntil(host, () => shell.IsQuickPickOpen && shell.ActiveQuickPickTitle == "Wizard Step 1" && host.FindAllBySlot("quickpick-item").Count == 2);

        // Click Back button (-1) -> recorded without closing.
        var backBtn = host.FindAllBySlot("quickpick-button").Single(b => b.GetAttribute("data-button-handle") == "-1");
        host.Click(backBtn);
        host.Frame();
        Assert.True(shell.IsQuickPickOpen);

        // ArrowDown to second item ("Second"), Enter -> transitions to Step 2 WITHOUT closing!
        var qpInput = host.FindBySlot("quickpick-input")!;
        qpInput.Focus();
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        WaitUntil(host, () => shell.IsQuickPickOpen && shell.ActiveQuickPickTitle == "Wizard Step 2" && host.FindAllBySlot("quickpick-item").Count == 2);

        // Multi-select item 1 + item 2 and press Enter -> extension hides then re-shows as "Wizard Step 3" (reuse!)
        host.KeyDown(host.Focused, PhysicalKey.Space);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Space);
        host.Frame();
        host.KeyDown(host.Focused, PhysicalKey.Enter);
        host.Frame();

        WaitUntil(host, () => shell.IsQuickPickOpen && shell.ActiveQuickPickTitle == "Wizard Step 3");
        host.KeyDown(host.Focused, PhysicalKey.Escape);
        host.Frame();

        var wizardRes = WaitTask(host, wizardCmd);
        Assert.Equal("second", wizardRes.Result.GetProperty("step1").GetString());
        var step2Ids = wizardRes.Result.GetProperty("step2").EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
        Assert.Equal(["optA", "optB"], step2Ids);
        Assert.True(wizardRes.Result.GetProperty("backClicked").GetBoolean());
        Assert.True(wizardRes.Result.GetProperty("reusedAfterHide").GetBoolean());
        WaitUntil(host, () => !shell.IsQuickPickOpen && shell.ImperativeQuickPickCount == 0);

        // 3. Disabling extension while createQuickPick is open tears down overlay cleanly.
        var openCmd = Task.Run(() => shell.ExecuteExtensionCommandAsync("awacode.qi.openAndStay", []));
        WaitUntil(host, () => shell.IsQuickPickOpen && shell.ActiveQuickPickTitle == "Stay Open");

        var disabled = WaitTask(host, Task.Run(() => shell.DisableExtensionAsync(extId)));
        Assert.True(disabled.Succeeded, disabled.FailureMessage);
        WaitUntil(host, () => !shell.IsQuickPickOpen && shell.ImperativeQuickPickCount == 0 && !shell.IsExtensionHostRunning);

        var settleDeadline = DateTime.UtcNow.AddSeconds(5);
        while (!openCmd.IsCompleted && DateTime.UtcNow < settleDeadline)
        {
            if (queue.Actions.TryTake(out var act, TimeSpan.FromMilliseconds(20)))
            {
                act();
                host.Frame();
            }
        }

        // Editor stays responsive after host teardown.
        shell.ActiveEditor!.FocusEditor();
        host.TypeText("OK:");
        Assert.Equal("OK:hello\n", shell.ActiveDocument!.Text);
        Assert.Empty(host.Diagnostics);
    }

    private string CreateRealQuickInputVsix(string fileName)
    {
        var vsixPath = Path.Combine(PackagesDir, fileName);
        if (File.Exists(vsixPath)) File.Delete(vsixPath);

        var packageJson = """
            {
              "name": "qi-e2e",
              "publisher": "awacode",
              "version": "1.0.0",
              "displayName": "AwA.Code QuickInput E2E",
              "description": "Self-owned MIT VSIX for native showInputBox and createQuickPick verification.",
              "engines": { "vscode": "^1.150.0" },
              "main": "./extension.cjs",
              "contributes": {
                "commands": [
                  { "command": "awacode.qi.inputBoxFlow", "title": "QI E2E: InputBox" },
                  { "command": "awacode.qi.createQuickPickWizard", "title": "QI E2E: CreateQuickPick Wizard" },
                  { "command": "awacode.qi.openAndStay", "title": "QI E2E: Open And Stay" }
                ]
              }
            }
            """;

        var extensionJs = """
            const vscode = require('vscode');

            exports.activate = function (context) {
              context.subscriptions.push(
                vscode.commands.registerCommand('awacode.qi.inputBoxFlow', async () => {
                  const value = await vscode.window.showInputBox({
                    title: 'Input Flow',
                    prompt: 'Replace mid segment',
                    placeHolder: 'Enter text',
                    value: 'prefix_mid_suffix',
                    valueSelection: [7, 10],
                    validateInput: async (text) => {
                      if (text.includes('bad')) {
                        return { message: 'Value cannot contain bad', severity: vscode.InputBoxValidationSeverity.Error };
                      }
                      return undefined;
                    }
                  });
                  return { cancelled: value === undefined, value: value ?? null };
                }),

                vscode.commands.registerCommand('awacode.qi.createQuickPickWizard', () => {
                  return new Promise((resolve) => {
                    const qp = vscode.window.createQuickPick();
                    let stage = 1;
                    let step1 = null;
                    let step2 = [];
                    let backClicked = false;
                    let reusedAfterHide = false;

                    qp.title = 'Wizard Step 1';
                    qp.step = 1;
                    qp.totalSteps = 3;
                    qp.buttons = [vscode.QuickInputButtons.Back];
                    qp.items = [
                      { label: 'First', id: 'first' },
                      { label: 'Second', id: 'second' },
                    ];

                    qp.onDidTriggerButton((btn) => {
                      if (btn === vscode.QuickInputButtons.Back) {
                        backClicked = true;
                      }
                    });

                    qp.onDidAccept(() => {
                      if (stage === 1) {
                        step1 = qp.selectedItems[0] ? qp.selectedItems[0].id : null;
                        stage = 2;
                        qp.title = 'Wizard Step 2';
                        qp.step = 2;
                        qp.canSelectMany = true;
                        qp.items = [
                          { label: 'Option A', id: 'optA' },
                          { label: 'Option B', id: 'optB' },
                        ];
                        qp.selectedItems = [];
                      } else if (stage === 2) {
                        step2 = qp.selectedItems.map(i => i.id);
                        stage = 3;
                        qp.hide();
                      }
                    });

                    qp.onDidHide(() => {
                      if (stage === 3 && !reusedAfterHide) {
                        reusedAfterHide = true;
                        qp.title = 'Wizard Step 3';
                        qp.step = 3;
                        qp.canSelectMany = false;
                        qp.items = [{ label: 'Done', id: 'done' }];
                        qp.show();
                        return;
                      }
                      qp.dispose();
                      resolve({ step1, step2, backClicked, reusedAfterHide });
                    });

                    qp.show();
                  });
                }),

                vscode.commands.registerCommand('awacode.qi.openAndStay', () => {
                  return new Promise((resolve) => {
                    const qp = vscode.window.createQuickPick();
                    qp.title = 'Stay Open';
                    qp.items = [{ label: 'Item 1' }];
                    qp.onDidHide(() => {
                      qp.dispose();
                      resolve({ closed: true });
                    });
                    qp.show();
                  });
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

    private T WaitTask<T>(ArcTestHost host, Task<T> task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!task.IsCompleted)
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out waiting for async QuickInput task.");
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

    private void WaitTask(ArcTestHost host, Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!task.IsCompleted)
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out waiting for async QuickInput task.");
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
        task.GetAwaiter().GetResult();
    }

    private void WaitUntil(ArcTestHost host, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            var remaining = deadline - DateTime.UtcNow;
            Assert.True(remaining > TimeSpan.Zero, "Timed out waiting for QuickInput UI state.");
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

    private sealed class TestTextInputMethod : TextInputMethod
    {
        protected override void OnClientChanged(ITextInputClient? oldClient, ITextInputClient? newClient) { }
    }
}
