using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Commanding;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    internal sealed class InputBoxController
    {
        private readonly Workbench owner;
        internal Workbench Owner => owner;
        private readonly Func<string, CancellationToken, Task<QuickInputValidationMessage?>>? validateInput;
        private readonly Func<int, CancellationToken, Task>? onTriggerButton;
        private readonly ExtensionQuickInputSessionHandle? imperativeHandle;
        private readonly CancellationTokenSource sessionCts = new();
        private readonly Lock validationLock = new();
        private readonly Lock eventLock = new();

        private CancellationTokenSource? activeValidationCts;
        private Task eventTail = Task.CompletedTask;
        private long validationSeq;
        private long? pendingAcceptSeq;
        private bool hasValidatedCurrentValue;
        private int completed;

        public InputBoxController(
            Workbench owner,
            long generation,
            int instance,
            QuickInputBoxOptions options,
            Func<string, CancellationToken, Task<QuickInputValidationMessage?>>? validateInput,
            Func<int, CancellationToken, Task>? onTriggerButton,
            Element? previousFocus,
            ExtensionQuickInputSessionHandle? imperativeHandle = null)
        {
            this.owner = owner;
            Generation = generation;
            Instance = instance;
            Options = options;
            this.validateInput = validateInput;
            this.onTriggerButton = onTriggerButton;
            this.imperativeHandle = imperativeHandle;
            PreviousFocus = previousFocus;

            Title = new(options.Title);
            Prompt = new(options.Prompt);
            PlaceHolder = new(options.PlaceHolder);
            Value = new(options.Value ?? "");
            Step = new(options.Step);
            TotalSteps = new(options.TotalSteps);
            Enabled = new(options.Enabled);
            Busy = new(options.Busy);
            Password = new(options.Password);
            IgnoreFocusOut = new(options.IgnoreFocusOut);
            Buttons = new(options.Buttons ?? []);
            Validation = new(options.ValidationMessage);
            IsValidating = new(false);
            IsVisible = new(imperativeHandle is null);
            SelectionRevision = new(0);
            ValueSelectionStart = options.ValueSelectionStart;
            ValueSelectionEnd = options.ValueSelectionEnd;
            hasValidatedCurrentValue = validateInput is null;
        }

        public long Generation { get; }
        public int Instance { get; }
        public bool IsImperative => imperativeHandle is not null;
        public QuickInputBoxOptions Options { get; }
        public Element? PreviousFocus { get; set; }
        public State<string?> Title { get; }
        public State<string?> Prompt { get; }
        public State<string?> PlaceHolder { get; }
        public State<string> Value { get; }
        public State<int?> Step { get; }
        public State<int?> TotalSteps { get; }
        public State<bool> Enabled { get; }
        public State<bool> Busy { get; }
        public State<bool> Password { get; }
        public State<bool> IgnoreFocusOut { get; }
        public State<IReadOnlyList<QuickInputButton>> Buttons { get; }
        public State<QuickInputValidationMessage?> Validation { get; }
        public State<bool> IsValidating { get; }
        public State<bool> IsVisible { get; }
        public State<int> SelectionRevision { get; }
        public int? ValueSelectionStart { get; private set; }
        public int? ValueSelectionEnd { get; private set; }

        public TaskCompletionSource<QuickInputBoxResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsCompleted => Volatile.Read(ref completed) != 0;

        internal void ApplyImperativeStateOnUi(ExtensionQuickInputSessionState state)
        {
            if (IsCompleted)
                return;

            bool applyAll = state.UpdateSequence <= 1 || state.ChangedProperties.Count == 0;
            bool Has(string prop) => applyAll || state.ChangedProperties.Contains(prop);

            if (Has("title")) Title.Value = state.Title;
            if (Has("prompt")) Prompt.Value = state.Prompt;
            if (Has("placeholder")) PlaceHolder.Value = state.Placeholder;
            if (Has("value")) Value.Value = state.Value ?? "";
            if (Has("valueSelection"))
            {
                ValueSelectionStart = state.ValueSelectionStart;
                ValueSelectionEnd = state.ValueSelectionEnd;
                SelectionRevision.Value = SelectionRevision.Peek() + 1;
            }
            if (Has("step")) Step.Value = state.Step;
            if (Has("totalSteps")) TotalSteps.Value = state.TotalSteps;
            if (Has("enabled")) Enabled.Value = state.Enabled;
            if (Has("busy")) Busy.Value = state.Busy;
            if (Has("password")) Password.Value = state.Password;
            if (Has("ignoreFocusOut")) IgnoreFocusOut.Value = state.IgnoreFocusOut;
            if (Has("buttons")) Buttons.Value = ConvertQuickInputButtons(state.Buttons);
            if (Has("validationMessage"))
            {
                Validation.Value = !string.IsNullOrEmpty(state.ValidationMessage)
                    ? new QuickInputValidationMessage(state.ValidationMessage, MapValidationSeverity(state.ValidationSeverity))
                    : null;
            }

            if (Has("visible"))
            {
                if (state.Visible) ShowImperativeOnUi();
                else HideImperativeOnUi(notifyHost: true, restoreFocus: true);
            }
        }

        internal void ShowImperativeOnUi()
        {
            if (IsCompleted)
                return;

            bool alreadyActive = IsActiveOverlayOnUi();
            if (!alreadyActive)
            {
                PreviousFocus = owner.CaptureFocusBeforeQuickInputOnUi();
                owner.SupersedeActiveQuickInputOnUi(exceptController: this);
                IsVisible.Value = true;
                owner.quickPick.Value = new InputBoxOverlayState(this);
                owner.NotifyQuickInputOverlayChangedOnUi(opened: true);
            }
            else
            {
                IsVisible.Value = true;
            }
        }

        internal void HideImperativeOnUi(bool notifyHost, bool restoreFocus)
        {
            bool wasVisible = IsVisible.Peek();
            bool wasActive = IsActiveOverlayOnUi();

            if (wasVisible)
                IsVisible.Value = false;

            if (wasActive)
            {
                var prev = PreviousFocus;
                PreviousFocus = null;
                owner.quickPick.Value = null;
                owner.NotifyQuickInputOverlayChangedOnUi(opened: false);
                if (restoreFocus)
                    owner.RestoreFocusAfterQuickInputOnUi(prev);
            }

            if ((wasVisible || wasActive) && notifyHost && !IsCompleted && imperativeHandle is not null)
            {
                EnqueueImperativeEvent(() => imperativeHandle.NotifyDidHideAsync(CancellationToken.None));
            }
        }

        internal void DisposeImperativeOnUi(bool notifyHost, bool restoreFocus)
        {
            bool wasVisible = IsVisible.Peek() || IsActiveOverlayOnUi();
            HideImperativeOnUi(notifyHost: false, restoreFocus: restoreFocus);

            if (Interlocked.Exchange(ref completed, 1) != 0)
                return;

            if (wasVisible && notifyHost && imperativeHandle is not null)
                EnqueueImperativeEvent(() => imperativeHandle.NotifyDidHideAsync(CancellationToken.None));

            CancelActiveValidation();
            try { sessionCts.Cancel(); } catch { }
            try { sessionCts.Dispose(); } catch { }
            Completion.TrySetResult(QuickInputBoxResult.Cancelled);
        }

        internal void OnOpenedOnUi()
        {
            if (validateInput is not null && Value.Peek().Length > 0)
            {
                StartValidationOnUi(Value.Peek(), acceptIfValid: false);
            }
        }

        internal void OnUserValueChangedOnUi(string nextValue)
        {
            if (IsCompleted || !Enabled.Peek())
                return;

            nextValue ??= "";
            if (string.Equals(Value.Peek(), nextValue, StringComparison.Ordinal))
                return;

            Value.Value = nextValue;
            hasValidatedCurrentValue = validateInput is null;

            lock (validationLock)
            {
                pendingAcceptSeq = null;
            }

            if (imperativeHandle is not null)
            {
                var token = sessionCts.Token;
                EnqueueImperativeEvent(() => imperativeHandle.NotifyDidChangeValueAsync(nextValue, token));
                return;
            }

            if (validateInput is not null)
            {
                StartValidationOnUi(nextValue, acceptIfValid: false);
            }
            else if (Validation.Peek() is not null)
            {
                Validation.Value = null;
            }
        }

        internal void RequestAcceptOnUi()
        {
            if (IsCompleted || !Enabled.Peek())
                return;

            if (imperativeHandle is not null)
            {
                if (Validation.Peek() is { IsBlocking: true })
                    return;

                var token = sessionCts.Token;
                EnqueueImperativeEvent(() => imperativeHandle.NotifyDidAcceptAsync(token));
                return;
            }

            if (validateInput is null)
            {
                if (Validation.Peek() is { IsBlocking: true })
                    return;

                owner.DismissInputBoxOnUi(this, QuickInputBoxResult.Accept(Value.Peek()), restoreFocus: true);
                return;
            }

            // When validation is in-flight for the current edited text, queue accept on this exact
            // validation sequence rather than letting a stale blocking error from prior text swallow Enter.
            if (IsValidating.Peek())
            {
                lock (validationLock)
                {
                    pendingAcceptSeq = validationSeq;
                }
                return;
            }

            if (!hasValidatedCurrentValue)
            {
                StartValidationOnUi(Value.Peek(), acceptIfValid: true);
                return;
            }

            if (Validation.Peek() is { IsBlocking: true })
                return;

            owner.DismissInputBoxOnUi(this, QuickInputBoxResult.Accept(Value.Peek()), restoreFocus: true);
        }

        internal void TriggerButtonOnUi(int buttonHandle)
        {
            if (IsCompleted || !Enabled.Peek())
                return;

            if (imperativeHandle is not null)
            {
                var token = sessionCts.Token;
                EnqueueImperativeEvent(() => imperativeHandle.NotifyDidTriggerButtonAsync(buttonHandle, checkedState: null, token));
                return;
            }

            if (onTriggerButton is null)
                return;

            var ct = sessionCts.Token;
            _ = TriggerButtonSafeAsync(buttonHandle, ct);
        }

        private void EnqueueImperativeEvent(Func<Task> action)
        {
            lock (eventLock)
            {
                var previous = eventTail;
                eventTail = RunSequentialSafeAsync(previous, action);
            }
        }

        private static async Task RunSequentialSafeAsync(Task previous, Func<Task> action)
        {
            try { await previous.ConfigureAwait(false); } catch { }
            try { await action().ConfigureAwait(false); } catch { }
        }

        private async Task TriggerButtonSafeAsync(int buttonHandle, CancellationToken token)
        {
            try
            {
                await onTriggerButton!(buttonHandle, token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore button callback errors if host closed or session ended.
            }
        }

        internal void Cancel()
        {
            if (imperativeHandle is not null)
                HideImperativeOnUi(notifyHost: true, restoreFocus: true);
            else
                owner.DismissInputBoxOnUi(this, QuickInputBoxResult.Cancelled, restoreFocus: true);
        }

        internal void CancelFromHost()
        {
            CancelActiveValidation();
            TryComplete(QuickInputBoxResult.Cancelled);
        }

        internal bool TryComplete(QuickInputBoxResult result)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
                return false;

            CancelActiveValidation();
            try { sessionCts.Cancel(); } catch { }
            try { sessionCts.Dispose(); } catch { }
            return Completion.TrySetResult(result);
        }

        private void StartValidationOnUi(string valueToValidate, bool acceptIfValid)
        {
            if (validateInput is null || IsCompleted)
                return;

            CancellationTokenSource? previous;
            CancellationTokenSource linked;
            long seq;

            lock (validationLock)
            {
                if (IsCompleted)
                    return;

                previous = activeValidationCts;
                seq = ++validationSeq;
                pendingAcceptSeq = acceptIfValid ? seq : null;
                linked = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
                activeValidationCts = linked;
            }

            DisposeCtsSafely(previous);
            IsValidating.Value = true;

            _ = RunValidationAsync(seq, valueToValidate, linked);
        }

        private async Task RunValidationAsync(long seq, string valueToValidate, CancellationTokenSource cts)
        {
            try
            {
                var result = await validateInput!(valueToValidate, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || IsCompleted)
                    return;

                owner.Post(() => ApplyValidationResultOnUi(seq, result, failed: false));
            }
            catch (OperationCanceledException)
            {
                owner.Post(() => ApplyValidationCancelledOnUi(seq));
            }
            catch (Exception ex)
            {
                // Security invariant: never include input value (especially password) in diagnostics.
                owner.Diagnostics.RecordException(
                    DiagnosticCategories.Commands,
                    "quickinput.validate_failed",
                    ex,
                    owner.WindowId.Value,
                    owner.WindowEpoch);
                owner.Post(() => ApplyValidationResultOnUi(
                    seq,
                    new QuickInputValidationMessage(owner.L("quickInput.validationFailed"), QuickInputValidationSeverity.Error),
                    failed: true));
            }
        }

        private void ApplyValidationCancelledOnUi(long seq)
        {
            if (IsCompleted || !IsActiveOverlayOnUi())
                return;

            bool isCurrent;
            lock (validationLock)
            {
                isCurrent = seq == validationSeq;
                if (isCurrent)
                    pendingAcceptSeq = null;
            }

            if (isCurrent)
                IsValidating.Value = false;
        }

        private void ApplyValidationResultOnUi(long seq, QuickInputValidationMessage? result, bool failed)
        {
            if (IsCompleted || !IsActiveOverlayOnUi())
                return;

            bool shouldAccept;
            lock (validationLock)
            {
                if (seq != validationSeq)
                    return;

                shouldAccept = pendingAcceptSeq == seq && !failed && (result is null || !result.IsBlocking);
                pendingAcceptSeq = null;
            }

            var normalized = result is not null && !string.IsNullOrEmpty(result.Message) ? result : null;
            Validation.Value = normalized;
            hasValidatedCurrentValue = true;
            IsValidating.Value = false;

            if (shouldAccept)
            {
                owner.DismissInputBoxOnUi(this, QuickInputBoxResult.Accept(Value.Peek()), restoreFocus: true);
            }
        }

        private bool IsActiveOverlayOnUi() =>
            owner.quickPick.Peek() is InputBoxOverlayState state && ReferenceEquals(state.Controller, this);

        private void CancelActiveValidation()
        {
            CancellationTokenSource? previous;
            lock (validationLock)
            {
                validationSeq++;
                pendingAcceptSeq = null;
                previous = activeValidationCts;
                activeValidationCts = null;
            }
            DisposeCtsSafely(previous);
        }

        private static void DisposeCtsSafely(CancellationTokenSource? cts)
        {
            if (cts is null)
                return;
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private sealed partial class InputBoxOverlay(InputBoxController controller) : Component
    {
        private readonly Ref<Element> input = new();
        private bool appliedInitialSelection;

        protected override void OnMount()
        {
            if (input.Current is InputElement inputEl)
            {
                if (controller.Enabled.Peek())
                    inputEl.Focus();
                ApplySelectionIfNeeded(inputEl);
            }
            else
            {
                input.Current?.Focus();
            }
        }

        private void ApplySelectionIfNeeded(InputElement inputEl)
        {
            if (appliedInitialSelection)
                return;

            appliedInitialSelection = true;
            int len = inputEl.Value.Length;
            if (controller.ValueSelectionStart.HasValue || controller.ValueSelectionEnd.HasValue)
            {
                int start = Math.Clamp(controller.ValueSelectionStart ?? 0, 0, len);
                int end = Math.Clamp(controller.ValueSelectionEnd ?? len, start, len);
                inputEl.SetSelectionRange(start, end);
            }
            else if (len > 0)
            {
                inputEl.SelectAll();
            }
        }

        private void OnKeyDown(KeyEvent e)
        {
            if (DesktopKeyMapper.IsImeOrDeadKey(e) ||
                (input.Current is InputElement ie && ie.IsComposing))
            {
                return;
            }

            switch (e.PhysicalKey)
            {
                case PhysicalKey.Escape:
                    controller.Cancel();
                    e.PreventDefault();
                    e.StopPropagation();
                    return;

                case PhysicalKey.Enter:
                    if (!e.IsRepeat)
                        controller.RequestAcceptOnUi();
                    e.PreventDefault();
                    e.StopPropagation();
                    return;
            }
        }

        protected override Node Build()
        {
            var title = controller.Title.Value;
            var prompt = controller.Prompt.Value;
            var placeholder = controller.PlaceHolder.Value;
            var value = controller.Value.Value;
            var step = controller.Step.Value;
            var totalSteps = controller.TotalSteps.Value;
            var enabled = controller.Enabled.Value;
            var busy = controller.Busy.Value;
            var password = controller.Password.Value;
            var ignoreFocusOut = controller.IgnoreFocusOut.Value;
            var buttons = controller.Buttons.Value;
            var validation = controller.Validation.Value;
            var isValidating = controller.IsValidating.Value;
            var selRev = controller.SelectionRevision.Value;

            UseEffect(() =>
            {
                if (selRev > 0 && input.Current is InputElement inputEl)
                {
                    int len = inputEl.Value.Length;
                    int start = Math.Clamp(controller.ValueSelectionStart ?? 0, 0, len);
                    int end = Math.Clamp(controller.ValueSelectionEnd ?? len, start, len);
                    inputEl.SetSelectionRange(start, end);
                }
                return null;
            }, selRev);

            var severityName = validation is not null && !string.IsNullOrEmpty(validation.Message)
                ? validation.Severity switch
                {
                    QuickInputValidationSeverity.Info => "info",
                    QuickInputValidationSeverity.Warning => "warning",
                    QuickInputValidationSeverity.Error => "error",
                    _ => "none",
                }
                : "none";

            var panelChildren = new NodeList();

            bool hasHeader = !string.IsNullOrWhiteSpace(title) || step.HasValue || buttons.Count > 0;
            if (hasHeader)
            {
                var headerChildren = new NodeList();
                var backBtn = buttons.FirstOrDefault(static b => b.EffectiveIsBack);
                if (backBtn is not null)
                {
                    headerChildren.Add(RenderQuickInputButton(
                        controller.Owner,
                        backBtn,
                        slot: "inputbox-button",
                        disabled: !enabled,
                        onClick: () => controller.TriggerButtonOnUi(backBtn.Handle)));
                }

                if (!string.IsNullOrWhiteSpace(title))
                {
                    var titleText = new Text(title!) { Class = "wb-qp-title wb-truncate" };
                    titleText.Attributes["data-slot"] = "inputbox-title";
                    headerChildren.Add(titleText);
                }

                if (step.HasValue)
                {
                    var stepText = totalSteps.HasValue ? $"({step.Value}/{totalSteps.Value})" : $"({step.Value})";
                    var stepNode = new Text(stepText) { Class = "wb-qi-step" };
                    stepNode.Attributes["data-slot"] = "inputbox-step";
                    headerChildren.Add(stepNode);
                }

                headerChildren.Add(new Div { Class = "wb-fill" });

                var actionButtons = new NodeList();
                for (int i = 0; i < buttons.Count; i++)
                {
                    var btn = buttons[i];
                    if (ReferenceEquals(btn, backBtn))
                        continue;
                    actionButtons.Add(RenderQuickInputButton(
                        controller.Owner,
                        btn,
                        slot: "inputbox-button",
                        disabled: !enabled,
                        onClick: () => controller.TriggerButtonOnUi(btn.Handle)));
                }

                if (actionButtons.Count > 0)
                {
                    var btnGroup = new Div { Class = "wb-qi-buttons", Children = actionButtons };
                    btnGroup.Attributes["data-slot"] = "inputbox-buttons";
                    headerChildren.Add(btnGroup);
                }

                var header = new Div { Class = "wb-qi-header", Children = headerChildren };
                header.Attributes["data-slot"] = "inputbox-header";
                panelChildren.Add(header);
            }

            if (busy || isValidating)
            {
                var busyBar = new Div { Class = "wb-qi-busy-bar" };
                busyBar.Attributes["data-slot"] = "inputbox-validating";
                panelChildren.Add(busyBar);
            }

            var inputAttrs = new AttributeDictionary
            {
                ["data-slot"] = "inputbox-input",
                ["aria-label"] = !string.IsNullOrWhiteSpace(title) ? title! : controller.Owner.L("quickInput.inputAria"),
            };
            if (password)
            {
                inputAttrs["autocorrect"] = "off";
                inputAttrs["autocapitalize"] = "off";
            }

            var inputControl = new AwA.Arc.Input
            {
                Ref = input,
                Size = ControlSize.Small,
                Value = value,
                Placeholder = placeholder ?? "",
                InputType = password ? "password" : "text",
                Disabled = !enabled,
                Invalid = validation is { IsBlocking: true },
                Leading = password ? Glyph(ArcIcons.Lock, 14) : null,
                Trailing = isValidating ? Glyph(ArcIcons.LoaderCircle, 14, spin: true) : null,
                Rest = inputAttrs,
                ValueChanged = text => controller.OnUserValueChangedOnUi(text),
            };
            panelChildren.Add(inputControl);

            if (!string.IsNullOrWhiteSpace(prompt))
            {
                var promptNode = new Div
                {
                    Class = "wb-qi-prompt",
                    Children = [new Text(prompt!) { Class = "wb-qi-prompt-text" }],
                };
                promptNode.Attributes["data-slot"] = "inputbox-prompt";
                panelChildren.Add(promptNode);
            }

            if (validation is not null && !string.IsNullOrEmpty(validation.Message))
            {
                var (cls, icon) = validation.Severity switch
                {
                    QuickInputValidationSeverity.Info => ("wb-qi-validation wb-qi-validation-info", ArcIcons.Info),
                    QuickInputValidationSeverity.Warning => ("wb-qi-validation wb-qi-validation-warning", ArcIcons.CircleAlert),
                    _ => ("wb-qi-validation wb-qi-validation-error", ArcIcons.CircleX),
                };
                var valNode = new Div
                {
                    Class = cls,
                    Children = [Glyph(icon, 13), new Text(validation.Message) { Class = "wb-qi-validation-text" }],
                };
                valNode.Attributes["data-slot"] = "inputbox-validation";
                valNode.Attributes["role"] = "alert";
                valNode.Attributes["data-severity"] = severityName;
                panelChildren.Add(valNode);
            }

            var panel = new Div
            {
                Class = "wb-palette wb-inputbox" + (!enabled ? " wb-qi-disabled" : ""),
                OnClick = e => e.StopPropagation(),
                Children = panelChildren,
            };
            panel.Attributes["data-slot"] = "inputbox";
            panel.Attributes["role"] = "dialog";
            panel.Attributes["aria-label"] = !string.IsNullOrWhiteSpace(title) ? title! : controller.Owner.L("quickInput.inputBoxAria");
            panel.Attributes["data-password"] = password ? "true" : "false";
            panel.Attributes["data-validating"] = isValidating ? "true" : "false";
            panel.Attributes["data-enabled"] = enabled ? "true" : "false";
            panel.Attributes["data-busy"] = (busy || isValidating) ? "true" : "false";
            panel.Attributes["data-validation-severity"] = severityName;

            var shade = new Div
            {
                Class = "wb-command-shade wb-quickpick-shade",
                OnClick = _ =>
                {
                    if (!ignoreFocusOut)
                        controller.Cancel();
                },
                OnKeyDownCapture = OnKeyDown,
                Children = [panel],
            };
            shade.Attributes["data-slot"] = "inputbox-backdrop";
            return shade;
        }
    }

    internal static AwAUI.UI.Button RenderQuickInputButton(
        Workbench owner,
        QuickInputButton button,
        string slot,
        bool disabled,
        Action onClick,
        int? itemHandle = null)
    {
        var label = !string.IsNullOrWhiteSpace(button.Tooltip)
            ? button.Tooltip!
            : button.EffectiveIsBack ? owner.L("quickInput.back") : owner.L("quickInput.buttonAction", button.Handle);
        var glyph = ResolveQuickInputButtonIcon(button);

        var btn = new AwAUI.UI.Button
        {
            Class = "wb-button " + (itemHandle.HasValue ? "wb-qp-item-btn" : "wb-qi-btn") + (disabled ? " wb-qi-btn-disabled" : ""),
            Disabled = disabled,
            OnClick = e =>
            {
                e.StopPropagation();
                if (!disabled)
                    onClick();
            },
            Children = [Glyph(glyph, 13)],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["data-button-handle"] = button.Handle.ToString();
        if (itemHandle.HasValue)
            btn.Attributes["data-item-handle"] = itemHandle.Value.ToString();
        return btn;
    }

    private static SvgDocument ResolveQuickInputButtonIcon(QuickInputButton button)
    {
        if (button.EffectiveIsBack)
            return ArcIcons.ArrowLeft;

        var id = button.IconId?.Trim().ToLowerInvariant();
        return id switch
        {
            "arrow-left" or "back" => ArcIcons.ArrowLeft,
            "add" or "plus" => ArcIcons.Plus,
            "refresh" or "sync" => ArcIcons.RefreshCw,
            "edit" or "pencil" => ArcIcons.Pencil,
            "close" or "x" or "remove" => ArcIcons.X,
            "check" => ArcIcons.Check,
            "search" => ArcIcons.Search,
            "lock" => ArcIcons.Lock,
            "info" => ArcIcons.Info,
            "gear" or "settings" or "settings-gear" => ArcIcons.Settings,
            _ => ArcIcons.ChevronRight,
        };
    }
}
