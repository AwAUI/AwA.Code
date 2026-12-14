using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench : IExtensionQuickInputUiAdapter
{
    private readonly Lock imperativeQuickPickLock = new();
    private readonly Dictionary<int, ImperativeQuickPickController> imperativeQuickPicks = new();
    private readonly Dictionary<int, InputBoxController> imperativeInputBoxes = new();
    private int quickInputCleanupRegistered;

    public bool IsQuickInputOpen => quickPick.Peek() is not null;
    internal bool IsAnyQuickInputOpenOnUi => quickPick.Peek() is not null;
    public bool IsInputBoxOpen => quickPick.Peek() is InputBoxOverlayState;
    public bool IsQuickPickOpen => quickPick.Peek() is QuickPickSessionOverlay or ImperativeQuickPickOverlayState;
    public string? ActiveQuickInputTitle => quickPick.Peek()?.Title;
    public string? ActiveQuickPickTitle => quickPick.Peek() switch
    {
        QuickPickSessionOverlay q => q.Controller.Options.Title,
        ImperativeQuickPickOverlayState i => i.Controller.Title.Peek(),
        _ => null,
    };
    public bool IsQuickInputBusy => quickPick.Peek()?.IsBusy == true;
    public bool IsQuickPickLoading => quickPick.Peek() switch
    {
        QuickPickSessionOverlay q => q.Controller.IsLoading.Peek(),
        ImperativeQuickPickOverlayState i => i.Controller.Busy.Peek(),
        _ => false,
    };
    public int ImperativeQuickPickCount
    {
        get
        {
            lock (imperativeQuickPickLock)
                return imperativeQuickPicks.Count;
        }
    }

    // ---- IExtensionQuickInputUiAdapter (wired to ExtensionRuntime / Code OSS MainThreadQuickOpen) ----

    public async Task<ExtensionInputBoxResult> ShowInputBoxAsync(
        ExtensionInputBoxSession session,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.CancellationToken, cancellation);
        var opts = session.Options;
        var desktopOptions = new QuickInputBoxOptions(
            Title: opts.Title,
            Prompt: opts.Prompt,
            PlaceHolder: opts.PlaceHolder,
            Value: opts.Value,
            ValueSelectionStart: opts.ValueSelectionStart,
            ValueSelectionEnd: opts.ValueSelectionEnd,
            Password: opts.Password,
            IgnoreFocusOut: opts.IgnoreFocusOut);

        Func<string, CancellationToken, Task<QuickInputValidationMessage?>>? validator = opts.HasValidator
            ? async (candidate, ct) =>
            {
                var msg = await session.ValidateInputAsync(candidate, ct).ConfigureAwait(false);
                if (msg is null || string.IsNullOrEmpty(msg.Message))
                    return null;
                return new QuickInputValidationMessage(msg.Message, MapValidationSeverity(msg.Severity));
            }
            : null;

        var result = await ShowInputBoxAsync(
            desktopOptions,
            validator,
            linked.Token,
            onTriggerButton: null,
            generation: session.Generation,
            instance: session.Instance).ConfigureAwait(false);

        return result.Accepted
            ? ExtensionInputBoxResult.AcceptedValue(result.Value ?? "", opts.Password)
            : ExtensionInputBoxResult.Cancelled;
    }

    public async Task CreateOrUpdateQuickInputAsync(
        ExtensionQuickInputSessionHandle handle,
        ExtensionQuickInputSessionState state,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(state);

        if (state.Kind == ExtensionQuickInputKind.InputBox)
        {
            await CreateOrUpdateImperativeInputBoxAsync(handle, state, cancellation).ConfigureAwait(false);
            return;
        }

        bool applyAll = state.UpdateSequence <= 1 || state.ChangedProperties.Count == 0;
        bool Has(string prop) => applyAll || state.ChangedProperties.Contains(prop);

        var patch = new QuickInputPickPatch
        {
            Id = state.SessionId,
            Generation = state.Generation,
            Visible = Has("visible") ? state.Visible : null,
            Title = Has("title") ? QuickInputOptional<string?>.Set(state.Title) : QuickInputOptional<string?>.Unchanged,
            Placeholder = Has("placeholder") ? QuickInputOptional<string?>.Set(state.Placeholder) : QuickInputOptional<string?>.Unchanged,
            Prompt = Has("prompt") ? QuickInputOptional<string?>.Set(state.Prompt) : QuickInputOptional<string?>.Unchanged,
            Value = Has("value") ? QuickInputOptional<string>.Set(state.Value ?? "") : QuickInputOptional<string>.Unchanged,
            Step = Has("step") ? QuickInputOptional<int?>.Set(state.Step) : QuickInputOptional<int?>.Unchanged,
            TotalSteps = Has("totalSteps") ? QuickInputOptional<int?>.Set(state.TotalSteps) : QuickInputOptional<int?>.Unchanged,
            Busy = Has("busy") ? state.Busy : null,
            Enabled = Has("enabled") ? state.Enabled : null,
            IgnoreFocusOut = Has("ignoreFocusOut") ? state.IgnoreFocusOut : null,
            CanSelectMany = Has("canSelectMany") ? state.CanSelectMany : null,
            MatchOnDescription = Has("matchOnDescription") ? state.MatchOnDescription : null,
            MatchOnDetail = Has("matchOnDetail") ? state.MatchOnDetail : null,
            SortByLabel = Has("sortByLabel") ? state.SortByLabel : null,
            KeepScrollPosition = Has("keepScrollPosition") ? state.KeepScrollPosition : null,
            Buttons = Has("buttons") ? QuickInputOptional<IReadOnlyList<QuickInputButton>>.Set(ConvertQuickInputButtons(state.Buttons)) : QuickInputOptional<IReadOnlyList<QuickInputButton>>.Unchanged,
            Items = Has("items") ? QuickInputOptional<IReadOnlyList<QuickInputPickItem>>.Set(ConvertQuickPickItems(state.Items)) : QuickInputOptional<IReadOnlyList<QuickInputPickItem>>.Unchanged,
            ActiveItemHandles = Has("activeItems") ? QuickInputOptional<IReadOnlyList<int>>.Set(state.ActiveItemHandles) : QuickInputOptional<IReadOnlyList<int>>.Unchanged,
            SelectedItemHandles = Has("selectedItems") ? QuickInputOptional<IReadOnlyList<int>>.Set(state.SelectedItemHandles) : QuickInputOptional<IReadOnlyList<int>>.Unchanged,
            ValidationMessage = Has("validationMessage")
                ? QuickInputOptional<QuickInputValidationMessage?>.Set(
                    !string.IsNullOrEmpty(state.ValidationMessage)
                        ? new QuickInputValidationMessage(state.ValidationMessage, MapValidationSeverity(state.ValidationSeverity))
                        : null)
                : QuickInputOptional<QuickInputValidationMessage?>.Unchanged,
        };

        var callbacks = new QuickInputPickCallbacks
        {
            OnDidChangeValueAsync = (_, val, ct) => handle.NotifyDidChangeValueAsync(val, ct),
            OnDidAcceptAsync = (_, ct) => handle.NotifyDidAcceptAsync(ct),
            OnDidChangeActiveAsync = (_, handles, ct) => handle.NotifyDidChangeActiveAsync(handles, ct),
            OnDidChangeSelectionAsync = (_, handles, ct) => handle.NotifyDidChangeSelectionAsync(handles, ct),
            OnDidTriggerButtonAsync = (_, btnHandle, ct) => handle.NotifyDidTriggerButtonAsync(btnHandle, checkedState: null, ct),
            OnDidTriggerItemButtonAsync = (_, itemHandle, btnHandle, ct) => handle.NotifyDidTriggerItemButtonAsync(itemHandle, btnHandle, checkedState: null, ct),
            OnDidHideAsync = (_, ct) => handle.NotifyDidHideAsync(ct),
        };

        await CreateOrUpdateQuickPickAsync(patch, callbacks, cancellation).ConfigureAwait(false);
    }

    public async Task DisposeQuickInputAsync(long generation, int sessionId, CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested)
            return;

        await InvokeOnUiAsync(() =>
        {
            ImperativeQuickPickController? targetPick = null;
            InputBoxController? targetInput = null;
            lock (imperativeQuickPickLock)
            {
                if (imperativeQuickPicks.TryGetValue(sessionId, out var pick) &&
                    (generation <= 0 || pick.Generation <= 0 || pick.Generation == generation))
                {
                    imperativeQuickPicks.Remove(sessionId);
                    targetPick = pick;
                }
                if (imperativeInputBoxes.TryGetValue(sessionId, out var box) &&
                    (generation <= 0 || box.Generation <= 0 || box.Generation == generation))
                {
                    imperativeInputBoxes.Remove(sessionId);
                    targetInput = box;
                }
            }

            targetPick?.DisposeOnUi(notifyHost: true, restoreFocus: true);
            targetInput?.DisposeImperativeOnUi(notifyHost: true, restoreFocus: true);
            return targetPick is not null || targetInput is not null;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task CreateOrUpdateImperativeInputBoxAsync(
        ExtensionQuickInputSessionHandle handle,
        ExtensionQuickInputSessionState state,
        CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
            return;

        EnsureQuickInputCleanupRegistered();

        await InvokeOnUiAsync(() =>
        {
            if (!IsMounted || cancellation.IsCancellationRequested)
                return false;

            InputBoxController controller;
            lock (imperativeQuickPickLock)
            {
                if (!imperativeInputBoxes.TryGetValue(state.SessionId, out var existing) || existing.IsCompleted)
                {
                    controller = new InputBoxController(
                        this,
                        state.Generation,
                        state.SessionId,
                        new QuickInputBoxOptions(),
                        validateInput: null,
                        onTriggerButton: null,
                        previousFocus: null,
                        imperativeHandle: handle);
                    imperativeInputBoxes[state.SessionId] = controller;
                }
                else if (state.Generation > 0 && existing.Generation > 0 && existing.Generation != state.Generation)
                {
                    existing.DisposeImperativeOnUi(notifyHost: false, restoreFocus: false);
                    controller = new InputBoxController(
                        this,
                        state.Generation,
                        state.SessionId,
                        new QuickInputBoxOptions(),
                        validateInput: null,
                        onTriggerButton: null,
                        previousFocus: null,
                        imperativeHandle: handle);
                    imperativeInputBoxes[state.SessionId] = controller;
                }
                else
                {
                    controller = existing;
                }
            }

            controller.ApplyImperativeStateOnUi(state);
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    internal static QuickInputValidationSeverity MapValidationSeverity(ExtensionInputBoxValidationSeverity severity) =>
        severity switch
        {
            ExtensionInputBoxValidationSeverity.Ignore => QuickInputValidationSeverity.None,
            ExtensionInputBoxValidationSeverity.Info => QuickInputValidationSeverity.Info,
            ExtensionInputBoxValidationSeverity.Warning => QuickInputValidationSeverity.Warning,
            _ => QuickInputValidationSeverity.Error,
        };

    internal static IReadOnlyList<QuickInputButton> ConvertQuickInputButtons(IReadOnlyList<ExtensionQuickInputButton>? buttons)
    {
        if (buttons is null || buttons.Count == 0)
            return [];

        List<QuickInputButton> list = [with(capacity: buttons.Count)];
        for (int i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            list.Add(new QuickInputButton(
                Handle: b.Handle,
                Tooltip: b.Tooltip,
                IconId: b.IconId,
                IsBack: b.Handle == QuickInputButton.BackButtonHandle));
        }
        return list;
    }

    internal static IReadOnlyList<QuickInputPickItem> ConvertQuickPickItems(IReadOnlyList<ExtensionQuickPickItem>? items)
    {
        if (items is null || items.Count == 0)
            return [];

        List<QuickInputPickItem> list = [with(capacity: items.Count)];
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            list.Add(new QuickInputPickItem(
                Handle: item.Handle,
                Label: item.Label,
                IsSeparator: item.IsSeparator,
                Description: item.Description,
                Detail: item.Detail,
                Picked: item.Picked,
                AlwaysShow: item.AlwaysShow,
                ResourceUri: item.ResourceUri,
                Buttons: ConvertQuickInputButtons(item.Buttons)));
        }
        return list;
    }

    // ---- Direct Desktop QuickInput APIs ----

    public async Task<QuickInputBoxResult> ShowInputBoxAsync(
        QuickInputBoxOptions options,
        Func<string, CancellationToken, Task<QuickInputValidationMessage?>>? validateInput = null,
        CancellationToken cancellation = default,
        Func<int, CancellationToken, Task>? onTriggerButton = null,
        long generation = 0,
        int instance = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (cancellation.IsCancellationRequested)
            return QuickInputBoxResult.Cancelled;

        EnsureQuickInputCleanupRegistered();

        var controller = await InvokeOnUiAsync(() =>
        {
            if (!IsMounted || cancellation.IsCancellationRequested)
                return null;

            var previousFocus = CaptureFocusBeforeQuickInputOnUi();
            var created = new InputBoxController(
                this,
                generation,
                instance,
                options,
                validateInput,
                onTriggerButton,
                previousFocus);

            SupersedeActiveQuickInputOnUi(exceptController: created);
            quickPick.Value = new InputBoxOverlayState(created);
            NotifyQuickInputOverlayChangedOnUi(opened: true);
            created.OnOpenedOnUi();
            return created;
        }, CancellationToken.None).ConfigureAwait(false);

        if (controller is null)
            return QuickInputBoxResult.Cancelled;

        using var cancelReg = cancellation.Register(() =>
        {
            Post(() => DismissInputBoxOnUi(controller, QuickInputBoxResult.Cancelled, restoreFocus: true));
        });

        return await controller.Completion.Task.ConfigureAwait(false);
    }

    public async Task CreateOrUpdateQuickPickAsync(
        QuickInputPickPatch patch,
        QuickInputPickCallbacks? callbacks = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (cancellation.IsCancellationRequested)
            return;

        EnsureQuickInputCleanupRegistered();

        await InvokeOnUiAsync(() =>
        {
            if (!IsMounted || cancellation.IsCancellationRequested)
                return false;

            ImperativeQuickPickController controller;
            lock (imperativeQuickPickLock)
            {
                if (!imperativeQuickPicks.TryGetValue(patch.Id, out var existing) || existing.IsDisposed)
                {
                    controller = new ImperativeQuickPickController(
                        this,
                        patch.Generation,
                        patch.Id,
                        callbacks ?? new QuickInputPickCallbacks());
                    imperativeQuickPicks[patch.Id] = controller;
                }
                else
                {
                    if (patch.Generation > 0 && existing.Generation > 0 && existing.Generation != patch.Generation)
                    {
                        existing.DisposeOnUi(notifyHost: false, restoreFocus: false);
                        controller = new ImperativeQuickPickController(
                            this,
                            patch.Generation,
                            patch.Id,
                            callbacks ?? new QuickInputPickCallbacks());
                        imperativeQuickPicks[patch.Id] = controller;
                    }
                    else
                    {
                        controller = existing;
                    }
                }
            }

            controller.ApplyPatchOnUi(patch);
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public Task DisposeQuickPickAsync(int id, long generation = 0, CancellationToken cancellation = default) =>
        DisposeQuickInputAsync(generation, id, cancellation);

    public void CancelQuickInputsForGeneration(long generation) =>
        CancelQuickPicksForGeneration(generation);

    public void CancelQuickPicksForGeneration(long generation)
    {
        // Also cancel off-UI if the UI dispatcher is already shutting down.
        if (!uiDispatcher.IsAlive)
        {
            CancelQuickInputsForGenerationThreadSafe(generation);
            return;
        }

        Post(() =>
        {
            List<ImperativeQuickPickController> picksToDispose = [];
            List<InputBoxController> boxesToDispose = [];
            lock (imperativeQuickPickLock)
            {
                List<int> removePickKeys = [];
                foreach (var (key, ctrl) in imperativeQuickPicks)
                {
                    if (generation <= 0 || ctrl.Generation == generation)
                    {
                        removePickKeys.Add(key);
                        picksToDispose.Add(ctrl);
                    }
                }
                for (int i = 0; i < removePickKeys.Count; i++)
                    imperativeQuickPicks.Remove(removePickKeys[i]);

                List<int> removeBoxKeys = [];
                foreach (var (key, box) in imperativeInputBoxes)
                {
                    if (generation <= 0 || box.Generation == generation)
                    {
                        removeBoxKeys.Add(key);
                        boxesToDispose.Add(box);
                    }
                }
                for (int i = 0; i < removeBoxKeys.Count; i++)
                    imperativeInputBoxes.Remove(removeBoxKeys[i]);
            }

            for (int i = 0; i < picksToDispose.Count; i++)
                picksToDispose[i].DisposeOnUi(notifyHost: false, restoreFocus: true);
            for (int i = 0; i < boxesToDispose.Count; i++)
                boxesToDispose[i].DisposeImperativeOnUi(notifyHost: false, restoreFocus: true);

            if (quickPick.Peek() is { } currentOverlay &&
                (generation <= 0 || currentOverlay.Generation == generation))
            {
                switch (currentOverlay)
                {
                    case QuickPickSessionOverlay q:
                        DismissQuickPick(q.Controller, ExtensionQuickPickResult.Cancelled, restoreFocus: true);
                        break;
                    case InputBoxOverlayState ib:
                        if (ib.Controller.IsImperative)
                            ib.Controller.DisposeImperativeOnUi(notifyHost: false, restoreFocus: true);
                        else
                            DismissInputBoxOnUi(ib.Controller, QuickInputBoxResult.Cancelled, restoreFocus: true);
                        break;
                    case ImperativeQuickPickOverlayState imp:
                        imp.Controller.DisposeOnUi(notifyHost: false, restoreFocus: true);
                        break;
                }
            }
        });
    }

    internal void CancelAllQuickPicks()
    {
        List<ImperativeQuickPickController> picksToDispose;
        List<InputBoxController> boxesToDispose;
        lock (imperativeQuickPickLock)
        {
            picksToDispose = [with(capacity: imperativeQuickPicks.Count), .. imperativeQuickPicks.Values];
            imperativeQuickPicks.Clear();
            boxesToDispose = [with(capacity: imperativeInputBoxes.Count), .. imperativeInputBoxes.Values];
            imperativeInputBoxes.Clear();
        }

        for (int i = 0; i < picksToDispose.Count; i++)
            picksToDispose[i].DisposeOnUi(notifyHost: false, restoreFocus: false);
        for (int i = 0; i < boxesToDispose.Count; i++)
            boxesToDispose[i].DisposeImperativeOnUi(notifyHost: false, restoreFocus: false);

        if (quickPick.Peek() is { } currentOverlay)
        {
            quickPick.Value = null;
            currentOverlay.CancelFromHost();
        }
    }

    private void CancelQuickInputsForGenerationThreadSafe(long generation)
    {
        List<ImperativeQuickPickController> picksToDispose = [];
        List<InputBoxController> boxesToDispose = [];
        lock (imperativeQuickPickLock)
        {
            List<int> removePickKeys = [];
            foreach (var (key, ctrl) in imperativeQuickPicks)
            {
                if (generation <= 0 || ctrl.Generation == generation)
                {
                    removePickKeys.Add(key);
                    picksToDispose.Add(ctrl);
                }
            }
            for (int i = 0; i < removePickKeys.Count; i++)
                imperativeQuickPicks.Remove(removePickKeys[i]);

            List<int> removeBoxKeys = [];
            foreach (var (key, box) in imperativeInputBoxes)
            {
                if (generation <= 0 || box.Generation == generation)
                {
                    removeBoxKeys.Add(key);
                    boxesToDispose.Add(box);
                }
            }
            for (int i = 0; i < removeBoxKeys.Count; i++)
                imperativeInputBoxes.Remove(removeBoxKeys[i]);
        }

        for (int i = 0; i < picksToDispose.Count; i++)
            picksToDispose[i].DisposeFromHost();
        for (int i = 0; i < boxesToDispose.Count; i++)
            boxesToDispose[i].CancelFromHost();

        if (quickPick.Peek() is { } currentOverlay &&
            (generation <= 0 || currentOverlay.Generation == generation))
        {
            currentOverlay.CancelFromHost();
        }
    }

    private void CancelAllQuickInputsThreadSafe() =>
        CancelQuickInputsForGenerationThreadSafe(generation: 0);

    private void EnsureQuickInputCleanupRegistered()
    {
        if (Interlocked.Exchange(ref quickInputCleanupRegistered, 1) == 0)
        {
            WindowScope.RegisterCleanup(CancelAllQuickInputsThreadSafe, "quick_input");
        }
    }

    internal void DismissInputBoxOnUi(InputBoxController controller, QuickInputBoxResult result, bool restoreFocus)
    {
        controller.TryComplete(result);
        if (quickPick.Peek() is InputBoxOverlayState state && ReferenceEquals(state.Controller, controller))
        {
            quickPick.Value = null;
            NotifyQuickInputOverlayChangedOnUi(opened: false);
            if (restoreFocus)
                RestoreFocusAfterQuickInputOnUi(controller.PreviousFocus);
        }
    }

    internal Element? CaptureFocusBeforeQuickInputOnUi()
    {
        // Preserve the original focus target when one QuickInput supersedes another (multi-step flows).
        var existing = quickPick.Peek() switch
        {
            QuickPickSessionOverlay q => q.Controller.PreviousFocus,
            InputBoxOverlayState ib => ib.Controller.PreviousFocus,
            ImperativeQuickPickOverlayState imp => imp.Controller.PreviousFocus,
            null => null,
        };
        if (existing is not null)
            return existing;

        return Root?.FocusManager.FocusedElement;
    }

    internal void SupersedeActiveQuickInputOnUi(object exceptController)
    {
        if (palette.Peek())
            palette.Value = false;
        CloseEditorContextMenu(restoreFocus: false);

        if (quickPick.Peek() is { } previous)
        {
            switch (previous)
            {
                case QuickPickSessionOverlay q when !ReferenceEquals(q.Controller, exceptController):
                    q.Controller.CancelFromHost();
                    break;
                case InputBoxOverlayState ib when !ReferenceEquals(ib.Controller, exceptController):
                    if (ib.Controller.IsImperative)
                        ib.Controller.HideImperativeOnUi(notifyHost: true, restoreFocus: false);
                    else
                        ib.Controller.CancelFromHost();
                    break;
                case ImperativeQuickPickOverlayState imp when !ReferenceEquals(imp.Controller, exceptController):
                    imp.Controller.HideOnUi(notifyHost: true, restoreFocus: false);
                    break;
            }
        }
    }

    internal void NotifyQuickInputOverlayChangedOnUi(bool opened)
    {
        if (opened)
        {
            CommandService.Keybindings.ClearPendingChord(ChordClearReason.FocusChanged);
            UpdatePendingChordHint(null);
        }
        CommandService.NotifyFocusChanged();
    }

    internal void RestoreFocusAfterQuickInputOnUi(Element? previousFocus)
    {
        if (prompt.Peek() is not null ||
            trustPrompt.Peek() is not null ||
            IsWorkspaceTrustPromptOpenOnUi ||
            palette.Peek() ||
            quickPick.Peek() is not null ||
            contextMenu.Peek() is not null)
        {
            return;
        }

        if (previousFocus is not null && ReferenceEquals(previousFocus.Root, Root) && previousFocus.IsFocusable)
        {
            previousFocus.Focus();
            CommandService.NotifyFocusChanged();
            return;
        }

        ActiveEditor?.FocusEditor();
        CommandService.NotifyFocusChanged();
    }
}
