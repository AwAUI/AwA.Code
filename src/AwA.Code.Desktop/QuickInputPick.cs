using AwA.Arc;
using AwA.Code.Desktop.Commanding;
using AwAUI.Platform;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    internal sealed class ImperativeQuickPickController
    {
        private readonly Workbench owner;
        internal Workbench Owner => owner;
        private readonly QuickInputPickCallbacks callbacks;
        private readonly CancellationTokenSource lifetimeCts = new();
        private readonly Lock eventLock = new();

        private int[] lastNotifiedActive = [];
        private int[] lastNotifiedSelection = [];
        private Task eventTail = Task.CompletedTask;
        private int disposed;

        public ImperativeQuickPickController(
            Workbench owner,
            long generation,
            int id,
            QuickInputPickCallbacks callbacks)
        {
            this.owner = owner;
            Generation = generation;
            Id = id;
            this.callbacks = callbacks;

            Title = new((string?)null);
            Placeholder = new((string?)null);
            Prompt = new((string?)null);
            Value = new("");
            Step = new((int?)null);
            TotalSteps = new((int?)null);
            Busy = new(false);
            Enabled = new(true);
            IgnoreFocusOut = new(false);
            CanSelectMany = new(false);
            MatchOnDescription = new(false);
            MatchOnDetail = new(false);
            SortByLabel = new(true);
            KeepScrollPosition = new(false);
            Items = new([]);
            ActiveHandles = new([]);
            SelectedHandles = new([]);
            Buttons = new([]);
            Validation = new((QuickInputValidationMessage?)null);
            IsVisible = new(false);
        }

        public long Generation { get; }
        public int Id { get; }
        public Element? PreviousFocus { get; set; }

        public State<string?> Title { get; }
        public State<string?> Placeholder { get; }
        public State<string?> Prompt { get; }
        public State<string> Value { get; }
        public State<int?> Step { get; }
        public State<int?> TotalSteps { get; }
        public State<bool> Busy { get; }
        public State<bool> Enabled { get; }
        public State<bool> IgnoreFocusOut { get; }
        public State<bool> CanSelectMany { get; }
        public State<bool> MatchOnDescription { get; }
        public State<bool> MatchOnDetail { get; }
        public State<bool> SortByLabel { get; }
        public State<bool> KeepScrollPosition { get; }
        public State<IReadOnlyList<QuickInputPickItem>> Items { get; }
        public State<int[]> ActiveHandles { get; }
        public State<int[]> SelectedHandles { get; }
        public State<IReadOnlyList<QuickInputButton>> Buttons { get; }
        public State<QuickInputValidationMessage?> Validation { get; }
        public State<bool> IsVisible { get; }

        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        internal void ApplyPatchOnUi(QuickInputPickPatch patch)
        {
            if (IsDisposed)
                return;

            if (patch.Title.IsSpecified) Title.Value = patch.Title.Value;
            if (patch.Placeholder.IsSpecified) Placeholder.Value = patch.Placeholder.Value;
            if (patch.Prompt.IsSpecified) Prompt.Value = patch.Prompt.Value;
            if (patch.Value.IsSpecified) Value.Value = patch.Value.Value ?? "";
            if (patch.Step.IsSpecified) Step.Value = patch.Step.Value;
            if (patch.TotalSteps.IsSpecified) TotalSteps.Value = patch.TotalSteps.Value;
            if (patch.Busy.HasValue) Busy.Value = patch.Busy.Value;
            if (patch.Enabled.HasValue) Enabled.Value = patch.Enabled.Value;
            if (patch.IgnoreFocusOut.HasValue) IgnoreFocusOut.Value = patch.IgnoreFocusOut.Value;
            if (patch.CanSelectMany.HasValue) CanSelectMany.Value = patch.CanSelectMany.Value;
            if (patch.MatchOnDescription.HasValue) MatchOnDescription.Value = patch.MatchOnDescription.Value;
            if (patch.MatchOnDetail.HasValue) MatchOnDetail.Value = patch.MatchOnDetail.Value;
            if (patch.SortByLabel.HasValue) SortByLabel.Value = patch.SortByLabel.Value;
            if (patch.KeepScrollPosition.HasValue) KeepScrollPosition.Value = patch.KeepScrollPosition.Value;
            if (patch.Buttons.IsSpecified) Buttons.Value = patch.Buttons.Value ?? [];
            if (patch.ValidationMessage.IsSpecified)
            {
                var msg = patch.ValidationMessage.Value;
                Validation.Value = msg is not null && !string.IsNullOrEmpty(msg.Message) ? msg : null;
            }

            bool itemsChanged = false;
            if (patch.Items.IsSpecified)
            {
                Items.Value = patch.Items.Value ?? [];
                itemsChanged = true;
            }

            var currentItems = Items.Peek();
            var validHandles = CollectValidHandles(currentItems);

            if (patch.SelectedItemHandles.IsSpecified)
            {
                var explicitSelected = FilterOrderedHandles(patch.SelectedItemHandles.Value, validHandles);
                SelectedHandles.Value = explicitSelected;
                lock (eventLock) lastNotifiedSelection = explicitSelected;
            }
            else if (itemsChanged)
            {
                var preservedSelected = IntersectInItemOrder(SelectedHandles.Peek(), currentItems);
                if (!preservedSelected.SequenceEqual(SelectedHandles.Peek()))
                {
                    SelectedHandles.Value = preservedSelected;
                    NotifySelectionChanged(preservedSelected);
                }
            }

            if (patch.ActiveItemHandles.IsSpecified)
            {
                var explicitActive = FilterOrderedHandles(patch.ActiveItemHandles.Value, validHandles);
                ActiveHandles.Value = explicitActive;
                lock (eventLock) lastNotifiedActive = explicitActive;
            }
            else if (itemsChanged || patch.Value.IsSpecified || patch.MatchOnDescription.HasValue || patch.MatchOnDetail.HasValue || patch.SortByLabel.HasValue)
            {
                ReconcileActiveHandleOnUi(notifyHost: IsVisible.Peek() || patch.Visible == true);
            }

            if (patch.Visible is true)
            {
                ShowOnUi();
            }
            else if (patch.Visible is false)
            {
                HideOnUi(notifyHost: true, restoreFocus: true);
            }
        }

        internal void ShowOnUi()
        {
            if (IsDisposed)
                return;

            bool alreadyActive = owner.quickPick.Peek() is ImperativeQuickPickOverlayState s && ReferenceEquals(s.Controller, this);
            if (!alreadyActive)
            {
                PreviousFocus = owner.CaptureFocusBeforeQuickInputOnUi();
                owner.SupersedeActiveQuickInputOnUi(exceptController: this);
                IsVisible.Value = true;
                owner.quickPick.Value = new ImperativeQuickPickOverlayState(this);
                owner.NotifyQuickInputOverlayChangedOnUi(opened: true);
            }
            else
            {
                IsVisible.Value = true;
            }

            ReconcileActiveHandleOnUi(notifyHost: true);
        }

        internal void HideOnUi(bool notifyHost, bool restoreFocus)
        {
            bool wasVisible = IsVisible.Peek();
            bool wasActiveOverlay = owner.quickPick.Peek() is ImperativeQuickPickOverlayState s && ReferenceEquals(s.Controller, this);

            if (wasVisible)
                IsVisible.Value = false;

            if (wasActiveOverlay)
            {
                var prevFocus = PreviousFocus;
                PreviousFocus = null;
                owner.quickPick.Value = null;
                owner.NotifyQuickInputOverlayChangedOnUi(opened: false);
                if (restoreFocus)
                    owner.RestoreFocusAfterQuickInputOnUi(prevFocus);
            }

            if ((wasVisible || wasActiveOverlay) && notifyHost && !IsDisposed)
            {
                FireHideEvent();
            }
        }

        internal void DisposeOnUi(bool notifyHost, bool restoreFocus)
        {
            bool wasVisible = IsVisible.Peek() ||
                (owner.quickPick.Peek() is ImperativeQuickPickOverlayState s && ReferenceEquals(s.Controller, this));

            HideOnUi(notifyHost: false, restoreFocus: restoreFocus);

            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            if (wasVisible && notifyHost)
                FireHideEvent();

            try { lifetimeCts.Cancel(); } catch { }
            try { lifetimeCts.Dispose(); } catch { }
        }

        internal void DisposeFromHost()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            try { lifetimeCts.Cancel(); } catch { }
            try { lifetimeCts.Dispose(); } catch { }
        }

        internal (List<QuickInputPickItem> DisplayItems, List<QuickInputPickItem> SelectableItems) GetFilteredItems(string? termOverride = null)
        {
            var source = Items.Peek();
            var term = (termOverride ?? Value.Peek()).Trim();
            return FilterPickItems(
                source,
                term,
                MatchOnDescription.Peek(),
                MatchOnDetail.Peek(),
                SortByLabel.Peek());
        }

        internal void OnUserValueChangedOnUi(string nextValue)
        {
            if (IsDisposed || !Enabled.Peek())
                return;

            nextValue ??= "";
            if (string.Equals(Value.Peek(), nextValue, StringComparison.Ordinal))
                return;

            Value.Value = nextValue;
            ReconcileActiveHandleOnUi(notifyHost: true);
            FireValueChangedEvent(nextValue);
        }

        internal void MoveActiveOnUi(int delta)
        {
            if (IsDisposed || !Enabled.Peek())
                return;

            var (_, selectable) = GetFilteredItems();
            if (selectable.Count == 0)
                return;

            int currentIdx = FindActiveIndex(selectable, ActiveHandles.Peek());
            int nextIdx = currentIdx < 0
                ? (delta >= 0 ? 0 : selectable.Count - 1)
                : (currentIdx + delta + selectable.Count) % selectable.Count;

            if (selectable[nextIdx].Handle is { } handle)
            {
                SetActiveHandleOnUi(handle, notifyHost: true);
            }
        }

        internal void SetActiveHandleOnUi(int handle, bool notifyHost)
        {
            if (IsDisposed)
                return;

            var current = ActiveHandles.Peek();
            if (current.Length == 1 && current[0] == handle)
                return;

            int[] next = [handle];
            ActiveHandles.Value = next;
            if (notifyHost)
                NotifyActiveChanged(next);
        }

        internal void ToggleSelectedHandleOnUi(int handle)
        {
            if (IsDisposed || !Enabled.Peek() || !CanSelectMany.Peek())
                return;

            var set = new HashSet<int>(SelectedHandles.Peek());
            if (!set.Add(handle))
                set.Remove(handle);

            var ordered = IntersectInItemOrder(set, Items.Peek());
            SelectedHandles.Value = ordered;
            NotifySelectionChanged(ordered);
        }

        internal void ClickItemOnUi(int handle)
        {
            if (IsDisposed || !Enabled.Peek())
                return;

            SetActiveHandleOnUi(handle, notifyHost: true);
            if (CanSelectMany.Peek())
            {
                ToggleSelectedHandleOnUi(handle);
            }
            else
            {
                int[] nextSelection = [handle];
                if (!SelectedHandles.Peek().SequenceEqual(nextSelection))
                {
                    SelectedHandles.Value = nextSelection;
                }
                NotifySelectionChanged(nextSelection, force: true);
                FireAcceptEvent();
            }
        }

        internal void AcceptOnUi()
        {
            if (IsDisposed || !Enabled.Peek())
                return;

            if (CanSelectMany.Peek())
            {
                FireAcceptEvent();
                return;
            }

            var (_, selectable) = GetFilteredItems();
            if (selectable.Count == 0)
            {
                // VS Code still fires onDidAccept when user presses Enter on empty/custom-value QuickPick
                // (selectedItems remains empty), without hiding or disposing.
                if (SelectedHandles.Peek().Length > 0)
                {
                    SelectedHandles.Value = [];
                    NotifySelectionChanged([]);
                }
                FireAcceptEvent();
                return;
            }

            int idx = FindActiveIndex(selectable, ActiveHandles.Peek());
            if (idx < 0)
                idx = 0;

            if (selectable[idx].Handle is { } handle)
            {
                SetActiveHandleOnUi(handle, notifyHost: true);
                int[] nextSelection = [handle];
                SelectedHandles.Value = nextSelection;
                NotifySelectionChanged(nextSelection, force: true);
                FireAcceptEvent();
            }
        }

        internal void TriggerButtonOnUi(int buttonHandle)
        {
            if (IsDisposed || !Enabled.Peek() || callbacks.OnDidTriggerButtonAsync is null)
                return;

            var token = lifetimeCts.Token;
            EnqueueHostEvent(() => callbacks.OnDidTriggerButtonAsync(Id, buttonHandle, token));
        }

        internal void TriggerItemButtonOnUi(int itemHandle, int buttonHandle)
        {
            if (IsDisposed || !Enabled.Peek() || callbacks.OnDidTriggerItemButtonAsync is null)
                return;

            var token = lifetimeCts.Token;
            EnqueueHostEvent(() => callbacks.OnDidTriggerItemButtonAsync(Id, itemHandle, buttonHandle, token));
        }

        private void ReconcileActiveHandleOnUi(bool notifyHost)
        {
            var (_, selectable) = GetFilteredItems();
            if (selectable.Count == 0)
            {
                if (ActiveHandles.Peek().Length > 0)
                {
                    ActiveHandles.Value = [];
                    if (notifyHost)
                        NotifyActiveChanged([]);
                }
                return;
            }

            var visibleSet = new HashSet<int>();
            for (int i = 0; i < selectable.Count; i++)
            {
                if (selectable[i].Handle is { } h)
                    visibleSet.Add(h);
            }

            var currentActive = ActiveHandles.Peek();
            var preserved = new List<int>(currentActive.Length);
            for (int i = 0; i < currentActive.Length; i++)
            {
                if (visibleSet.Contains(currentActive[i]) && !preserved.Contains(currentActive[i]))
                    preserved.Add(currentActive[i]);
            }

            int[] nextActive = preserved.Count > 0
                ? [.. preserved]
                : selectable[0].Handle is { } firstHandle
                    ? [firstHandle]
                    : [];

            if (!currentActive.SequenceEqual(nextActive))
                ActiveHandles.Value = nextActive;

            if (notifyHost)
                NotifyActiveChanged(nextActive);
        }

        private void NotifyActiveChanged(int[] handles)
        {
            if (callbacks.OnDidChangeActiveAsync is null || IsDisposed)
                return;

            lock (eventLock)
            {
                if (lastNotifiedActive.SequenceEqual(handles))
                    return;
                lastNotifiedActive = [.. handles];
            }

            var copy = (int[])handles.Clone();
            var token = lifetimeCts.Token;
            EnqueueHostEvent(() => callbacks.OnDidChangeActiveAsync(Id, copy, token));
        }

        private void NotifySelectionChanged(int[] handles, bool force = false)
        {
            if (callbacks.OnDidChangeSelectionAsync is null || IsDisposed)
                return;

            lock (eventLock)
            {
                if (!force && lastNotifiedSelection.SequenceEqual(handles))
                    return;
                lastNotifiedSelection = [.. handles];
            }

            var copy = (int[])handles.Clone();
            var token = lifetimeCts.Token;
            EnqueueHostEvent(() => callbacks.OnDidChangeSelectionAsync(Id, copy, token));
        }

        private void FireValueChangedEvent(string value)
        {
            if (callbacks.OnDidChangeValueAsync is null || IsDisposed)
                return;

            var token = lifetimeCts.Token;
            EnqueueHostEvent(() => callbacks.OnDidChangeValueAsync(Id, value, token));
        }

        private void FireAcceptEvent()
        {
            if (callbacks.OnDidAcceptAsync is null || IsDisposed)
                return;

            var token = lifetimeCts.Token;
            EnqueueHostEvent(() => callbacks.OnDidAcceptAsync(Id, token));
        }

        private void FireHideEvent()
        {
            if (callbacks.OnDidHideAsync is null)
                return;

            EnqueueHostEvent(() => callbacks.OnDidHideAsync(Id, CancellationToken.None));
        }

        private void EnqueueHostEvent(Func<Task> action)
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
            try
            {
                await action().ConfigureAwait(false);
            }
            catch
            {
                // Ignore callback failures if host disconnected or session disposed.
            }
        }

        internal static int FindActiveIndex(List<QuickInputPickItem> selectable, int[] activeHandles)
        {
            if (activeHandles.Length == 0 || selectable.Count == 0)
                return -1;

            int primary = activeHandles[0];
            for (int i = 0; i < selectable.Count; i++)
            {
                if (selectable[i].Handle == primary)
                    return i;
            }
            return -1;
        }

        private static HashSet<int> CollectValidHandles(IReadOnlyList<QuickInputPickItem> items)
        {
            var set = new HashSet<int>();
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsSeparator && items[i].Handle is { } h)
                    set.Add(h);
            }
            return set;
        }

        private static int[] FilterOrderedHandles(IReadOnlyList<int>? handles, HashSet<int> validHandles)
        {
            if (handles is null || handles.Count == 0)
                return [];

            var list = new List<int>(handles.Count);
            var seen = new HashSet<int>();
            for (int i = 0; i < handles.Count; i++)
            {
                int h = handles[i];
                if (validHandles.Contains(h) && seen.Add(h))
                    list.Add(h);
            }
            return [.. list];
        }

        private static int[] IntersectInItemOrder(IEnumerable<int> handles, IReadOnlyList<QuickInputPickItem> items)
        {
            var set = handles as HashSet<int> ?? [.. handles];
            if (set.Count == 0 || items.Count == 0)
                return [];

            var ordered = new List<int>(Math.Min(set.Count, items.Count));
            var seen = new HashSet<int>();
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsSeparator && items[i].Handle is { } h && set.Contains(h) && seen.Add(h))
                    ordered.Add(h);
            }
            return [.. ordered];
        }

        private static bool Matches(QuickInputPickItem item, string term, bool matchOnDescription, bool matchOnDetail)
        {
            if (term.Length == 0 || item.AlwaysShow)
                return true;
            if (item.Label.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            if (matchOnDescription && !string.IsNullOrEmpty(item.Description) &&
                item.Description.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            if (matchOnDetail && !string.IsNullOrEmpty(item.Detail) &&
                item.Detail.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static int MatchScore(QuickInputPickItem item, string term)
        {
            if (item.Label.Equals(term, StringComparison.OrdinalIgnoreCase))
                return 0;
            if (item.Label.StartsWith(term, StringComparison.OrdinalIgnoreCase))
                return 1;
            if (item.Label.Contains(term, StringComparison.OrdinalIgnoreCase))
                return 2;
            return item.AlwaysShow ? 4 : 3;
        }

        internal static (List<QuickInputPickItem> DisplayItems, List<QuickInputPickItem> SelectableItems) FilterPickItems(
            IReadOnlyList<QuickInputPickItem> source,
            string term,
            bool matchOnDescription,
            bool matchOnDetail,
            bool sortByLabel)
        {
            if (term.Length > 0 && sortByLabel)
            {
                var matched = new List<(QuickInputPickItem Item, int Score, int Order)>(source.Count);
                for (int i = 0; i < source.Count; i++)
                {
                    var item = source[i];
                    if (item.IsSeparator || !item.Handle.HasValue)
                        continue;
                    if (!Matches(item, term, matchOnDescription, matchOnDetail))
                        continue;
                    matched.Add((item, MatchScore(item, term), i));
                }

                matched.Sort(static (a, b) =>
                {
                    int c = a.Score.CompareTo(b.Score);
                    return c != 0 ? c : a.Order.CompareTo(b.Order);
                });

                List<QuickInputPickItem> sorted = [with(capacity: matched.Count)];
                for (int i = 0; i < matched.Count; i++)
                    sorted.Add(matched[i].Item);
                return (sorted, sorted);
            }

            List<QuickInputPickItem> display = [with(capacity: source.Count)];
            List<QuickInputPickItem> selectable = [with(capacity: source.Count)];
            QuickInputPickItem? pendingSeparator = null;

            for (int i = 0; i < source.Count; i++)
            {
                var item = source[i];
                if (item.IsSeparator || !item.Handle.HasValue)
                {
                    pendingSeparator = item;
                    continue;
                }

                if (!Matches(item, term, matchOnDescription, matchOnDetail))
                    continue;

                if (pendingSeparator is not null)
                {
                    display.Add(pendingSeparator);
                    pendingSeparator = null;
                }
                display.Add(item);
                selectable.Add(item);
            }

            return (display, selectable);
        }
    }

    private sealed partial class ImperativeQuickPickOverlay(ImperativeQuickPickController controller) : Component
    {
        private readonly Ref<Element> input = new();

        protected override void OnMount()
        {
            if (controller.Enabled.Peek())
                input.Current?.Focus();
        }

        private void OnKeyDown(KeyEvent e, List<QuickInputPickItem> selectable)
        {
            if (DesktopKeyMapper.IsImeOrDeadKey(e) ||
                (input.Current is InputElement ie && ie.IsComposing))
            {
                return;
            }

            switch (e.PhysicalKey)
            {
                case PhysicalKey.Escape:
                    controller.HideOnUi(notifyHost: true, restoreFocus: true);
                    break;

                case PhysicalKey.ArrowDown:
                    controller.MoveActiveOnUi(+1);
                    break;

                case PhysicalKey.ArrowUp:
                    controller.MoveActiveOnUi(-1);
                    break;

                case PhysicalKey.Space when controller.CanSelectMany.Peek() &&
                    controller.Enabled.Peek() &&
                    (controller.Value.Peek().Length == 0 || e.Modifiers.HasFlag(KeyModifiers.Control)):
                    if (selectable.Count > 0)
                    {
                        int idx = ImperativeQuickPickController.FindActiveIndex(selectable, controller.ActiveHandles.Peek());
                        if (idx < 0) idx = 0;
                        if (selectable[idx].Handle is { } toggleHandle)
                            controller.ToggleSelectedHandleOnUi(toggleHandle);
                    }
                    break;

                case PhysicalKey.Enter:
                    if (!e.IsRepeat)
                        controller.AcceptOnUi();
                    break;

                default:
                    return;
            }

            e.PreventDefault();
            e.StopPropagation();
        }

        protected override Node Build()
        {
            var title = controller.Title.Value;
            var placeholder = controller.Placeholder.Value;
            var prompt = controller.Prompt.Value;
            var value = controller.Value.Value;
            var step = controller.Step.Value;
            var totalSteps = controller.TotalSteps.Value;
            var busy = controller.Busy.Value;
            var enabled = controller.Enabled.Value;
            var ignoreFocusOut = controller.IgnoreFocusOut.Value;
            var canSelectMany = controller.CanSelectMany.Value;
            var matchOnDescription = controller.MatchOnDescription.Value;
            var matchOnDetail = controller.MatchOnDetail.Value;
            var sortByLabel = controller.SortByLabel.Value;
            var allItems = controller.Items.Value;
            var activeHandles = controller.ActiveHandles.Value;
            var selectedHandles = controller.SelectedHandles.Value;
            var buttons = controller.Buttons.Value;
            var validation = controller.Validation.Value;

            var selectedSet = new HashSet<int>(selectedHandles);
            var (displayItems, selectableItems) = ImperativeQuickPickController.FilterPickItems(
                allItems,
                value.Trim(),
                matchOnDescription,
                matchOnDetail,
                sortByLabel);

            int activeIdx = ImperativeQuickPickController.FindActiveIndex(selectableItems, activeHandles);
            if (activeIdx < 0 && selectableItems.Count > 0)
                activeIdx = 0;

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
                        slot: "quickpick-button",
                        disabled: !enabled,
                        onClick: () => controller.TriggerButtonOnUi(backBtn.Handle)));
                }

                if (!string.IsNullOrWhiteSpace(title))
                {
                    var titleNode = new Text(title!) { Class = "wb-qp-title wb-truncate" };
                    titleNode.Attributes["data-slot"] = "quickpick-title";
                    headerChildren.Add(titleNode);
                }

                if (step.HasValue)
                {
                    var stepText = totalSteps.HasValue ? $"({step.Value}/{totalSteps.Value})" : $"({step.Value})";
                    var stepNode = new Text(stepText) { Class = "wb-qi-step" };
                    stepNode.Attributes["data-slot"] = "quickpick-step";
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
                        slot: "quickpick-button",
                        disabled: !enabled,
                        onClick: () => controller.TriggerButtonOnUi(btn.Handle)));
                }

                if (actionButtons.Count > 0)
                {
                    var btnGroup = new Div { Class = "wb-qi-buttons", Children = actionButtons };
                    btnGroup.Attributes["data-slot"] = "quickpick-buttons";
                    headerChildren.Add(btnGroup);
                }

                var header = new Div { Class = "wb-qi-header", Children = headerChildren };
                header.Attributes["data-slot"] = "quickpick-header";
                panelChildren.Add(header);
            }

            if (busy)
            {
                var busyBar = new Div { Class = "wb-qi-busy-bar" };
                busyBar.Attributes["data-slot"] = "quickpick-busy";
                panelChildren.Add(busyBar);
            }

            var effectivePlaceholder = !string.IsNullOrWhiteSpace(placeholder)
                ? placeholder!
                : !string.IsNullOrWhiteSpace(prompt)
                    ? prompt!
                    : canSelectMany ? controller.Owner.L("quickPick.filterMany") : controller.Owner.L("quickPick.filter");

            var inputAttrs = new AttributeDictionary
            {
                ["data-slot"] = "quickpick-input",
                ["aria-label"] = !string.IsNullOrWhiteSpace(title) ? title! : controller.Owner.L("quickPick.filterAria"),
            };

            var filterInput = new AwA.Arc.Input
            {
                Ref = input,
                Size = ControlSize.Small,
                Value = value,
                Placeholder = effectivePlaceholder,
                Disabled = !enabled,
                Invalid = validation is { IsBlocking: true },
                Leading = Glyph(ArcIcons.Search, 14),
                Trailing = busy ? Glyph(ArcIcons.LoaderCircle, 14, spin: true) : null,
                Rest = inputAttrs,
                ValueChanged = text => controller.OnUserValueChangedOnUi(text),
            };
            panelChildren.Add(filterInput);

            if (!string.IsNullOrWhiteSpace(prompt) && !string.IsNullOrWhiteSpace(placeholder))
            {
                panelChildren.Add(new Text(prompt!) { Class = "wb-qp-prompt" });
            }

            if (validation is not null && !string.IsNullOrEmpty(validation.Message))
            {
                var severityName = validation.Severity switch
                {
                    QuickInputValidationSeverity.Info => "info",
                    QuickInputValidationSeverity.Warning => "warning",
                    _ => "error",
                };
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
                valNode.Attributes["data-slot"] = "quickpick-validation";
                valNode.Attributes["role"] = "alert";
                valNode.Attributes["data-severity"] = severityName;
                panelChildren.Add(valNode);
            }

            var rows = new NodeList();
            if (selectableItems.Count == 0 && busy)
            {
                var loadingNode = new Div
                {
                    Class = "wb-qp-loading",
                    Children = [Glyph(ArcIcons.LoaderCircle, 14, spin: true), new Text(controller.Owner.L("quickPick.loading"))],
                };
                loadingNode.Attributes["data-slot"] = "quickpick-loading";
                rows.Add(loadingNode);
            }
            else if (selectableItems.Count == 0)
            {
                rows.Add(new Text(controller.Owner.L("quickPick.noMatches")) { Class = "wb-hint" });
            }
            else
            {
                int selectableOrdinal = 0;
                for (int i = 0; i < displayItems.Count; i++)
                {
                    var item = displayItems[i];
                    if (item.IsSeparator || !item.Handle.HasValue)
                    {
                        var sep = new Div
                        {
                            Key = $"sep-{i}-{item.Label}",
                            Class = "wb-qp-sep",
                            Children = [new Text(item.Label) { Class = "wb-truncate" }],
                        };
                        sep.Attributes["data-slot"] = "quickpick-separator";
                        sep.Attributes["role"] = "separator";
                        rows.Add(sep);
                        continue;
                    }

                    int handle = item.Handle.Value;
                    int ordinal = selectableOrdinal++;
                    bool isActive = ordinal == activeIdx;
                    bool isPicked = selectedSet.Contains(handle);

                    var primaryRow = new NodeList
                    {
                        new Text(item.Label) { Class = "wb-qp-label wb-truncate" },
                    };
                    if (!string.IsNullOrWhiteSpace(item.Description))
                    {
                        primaryRow.Add(new Text(item.Description!) { Class = "wb-qp-desc wb-truncate" });
                    }

                    var textCol = new NodeList
                    {
                        new Div { Class = "wb-qp-primary", Children = primaryRow },
                    };
                    if (!string.IsNullOrWhiteSpace(item.Detail))
                    {
                        textCol.Add(new Text(item.Detail!) { Class = "wb-qp-detail wb-truncate" });
                    }

                    var rowChildren = new NodeList();
                    if (canSelectMany)
                    {
                        rowChildren.Add(Glyph(isPicked ? ArcIcons.Check : ArcIcons.Square, 14));
                    }
                    rowChildren.Add(new Div { Class = "wb-qp-content", Children = textCol });

                    if (item.Buttons is { Count: > 0 } itemButtons)
                    {
                        var inlineBtns = new NodeList();
                        for (int b = 0; b < itemButtons.Count; b++)
                        {
                            var itemBtn = itemButtons[b];
                            inlineBtns.Add(RenderQuickInputButton(
                                controller.Owner,
                                itemBtn,
                                slot: "quickpick-item-button",
                                disabled: !enabled,
                                onClick: () => controller.TriggerItemButtonOnUi(handle, itemBtn.Handle),
                                itemHandle: handle));
                        }
                        rowChildren.Add(new Div { Class = "wb-qp-item-buttons", Children = inlineBtns });
                    }

                    var rowBtn = ActionButton(
                        item.Label,
                        "wb-qp-row" + (isActive ? " wb-chosen" : "") + (!enabled ? " wb-qi-row-disabled" : ""),
                        () => controller.ClickItemOnUi(handle),
                        [.. rowChildren]);

                    rowBtn.Disabled = !enabled;
                    rowBtn.Key = $"iqp-{controller.Id}-{handle}";
                    rowBtn.Attributes["data-slot"] = "quickpick-item";
                    rowBtn.Attributes["role"] = "option";
                    rowBtn.Attributes["data-handle"] = handle.ToString();
                    rowBtn.Attributes["data-active"] = isActive ? "true" : "false";
                    rowBtn.Attributes["data-picked"] = isPicked ? "true" : "false";
                    rowBtn.Attributes["aria-selected"] = (canSelectMany ? isPicked : isActive) ? "true" : "false";
                    rows.Add(rowBtn);
                }
            }

            var list = new Div { Class = "wb-command-list wb-qp-list", Children = rows };
            list.Attributes["data-slot"] = "quickpick-list";
            list.Attributes["role"] = "listbox";
            panelChildren.Add(list);

            if (canSelectMany)
            {
                var confirmBtn = ActionButton(
                    controller.Owner.L("quickPick.confirm"),
                    "wb-ext-btn wb-ext-btn-primary",
                    () => controller.AcceptOnUi(),
                    new Text(controller.Owner.L("quickPick.confirm")));
                confirmBtn.Disabled = !enabled;
                confirmBtn.Attributes["data-slot"] = "quickpick-confirm";

                var cancelBtn = ActionButton(
                    controller.Owner.L("quickPick.cancel"),
                    "wb-ext-btn",
                    () => controller.HideOnUi(notifyHost: true, restoreFocus: true),
                    new Text(controller.Owner.L("quickPick.cancelShort")));

                panelChildren.Add(new Div
                {
                    Class = "wb-qp-footer",
                    Children =
                    [
                        new Text(controller.Owner.L("quickPick.selectedCount", selectedSet.Count)) { Class = "wb-qp-count" },
                        new Div { Class = "wb-fill" },
                        cancelBtn,
                        confirmBtn,
                    ],
                });
            }

            var panel = new Div
            {
                Class = "wb-palette wb-quickpick" + (!enabled ? " wb-qi-disabled" : ""),
                OnClick = e => e.StopPropagation(),
                Children = panelChildren,
            };
            panel.Attributes["data-slot"] = "quickpick";
            panel.Attributes["role"] = "dialog";
            panel.Attributes["aria-label"] = !string.IsNullOrWhiteSpace(title) ? title! : controller.Owner.L("quickPick.aria");
            panel.Attributes["data-quickinput-mode"] = "imperative";
            panel.Attributes["data-quickinput-id"] = controller.Id.ToString();
            panel.Attributes["data-busy"] = busy ? "true" : "false";
            panel.Attributes["data-enabled"] = enabled ? "true" : "false";

            var shade = new Div
            {
                Class = "wb-command-shade wb-quickpick-shade",
                OnClick = _ =>
                {
                    if (!ignoreFocusOut)
                        controller.HideOnUi(notifyHost: true, restoreFocus: true);
                },
                OnKeyDownCapture = e => OnKeyDown(e, selectableItems),
                Children = [panel],
            };
            shade.Attributes["data-slot"] = "quickpick-backdrop";
            return shade;
        }
    }
}
