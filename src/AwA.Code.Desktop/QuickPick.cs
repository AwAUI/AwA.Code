using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Desktop.Commanding;
using AwAUI.Platform;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private readonly State<QuickInputOverlayState?> quickPick = new((QuickInputOverlayState?)null);

    public Task<ExtensionQuickPickResult> ShowQuickPickAsync(
        ExtensionQuickPickSession session,
        CancellationToken cancellation = default) =>
        ShowQuickPickAsync(
            session.Options,
            session.ItemsTask,
            cancellation,
            session.NotifyItemSelectedAsync,
            session.Generation,
            session.Instance);

    public async Task<ExtensionQuickPickResult> ShowQuickPickAsync(
        ExtensionQuickPickOptions options,
        Task<IReadOnlyList<ExtensionQuickPickItem>> itemsTask,
        CancellationToken cancellation = default,
        Func<int, CancellationToken, Task>? notifySelected = null,
        long generation = 0,
        int instance = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(itemsTask);

        if (cancellation.IsCancellationRequested)
            return ExtensionQuickPickResult.Cancelled;

        EnsureQuickInputCleanupRegistered();

        // Construct QuickPickController and its UI State<T> instances strictly on the UI thread.
        var controller = await InvokeOnUiAsync(() =>
        {
            if (!IsMounted || cancellation.IsCancellationRequested)
                return null;

            var previousFocus = CaptureFocusBeforeQuickInputOnUi();
            var created = new QuickPickController(
                this,
                generation,
                instance,
                options,
                itemsTask,
                notifySelected,
                previousFocus);

            // Re-entrancy: supersede any previously open QuickInput and close Command Palette.
            SupersedeActiveQuickInputOnUi(exceptController: created);

            quickPick.Value = new QuickPickSessionOverlay(created);
            NotifyQuickInputOverlayChangedOnUi(opened: true);
            created.BindItemsTask();
            return created;
        }, CancellationToken.None).ConfigureAwait(false);

        if (controller is null)
            return ExtensionQuickPickResult.Cancelled;

        using var cancelReg = cancellation.Register(() =>
        {
            Post(() => DismissQuickPick(controller, ExtensionQuickPickResult.Cancelled, restoreFocus: true));
        });

        return await controller.Completion.Task.ConfigureAwait(false);
    }

    private void DismissQuickPick(QuickPickController controller, ExtensionQuickPickResult result, bool restoreFocus)
    {
        controller.TryComplete(result);
        if (quickPick.Peek() is QuickPickSessionOverlay overlay && ReferenceEquals(overlay.Controller, controller))
        {
            quickPick.Value = null;
            NotifyQuickInputOverlayChangedOnUi(opened: false);
            if (restoreFocus)
                RestoreFocusAfterQuickInputOnUi(controller.PreviousFocus);
        }
    }

    internal sealed class QuickPickController
    {
        internal Workbench Owner => owner;
        private readonly Workbench owner;
        private readonly Task<IReadOnlyList<ExtensionQuickPickItem>> itemsTask;
        private readonly Func<int, CancellationToken, Task>? notifySelected;
        private readonly Lock notifyLock = new();
        private int? lastNotifiedHandle;
        private int completed;

        public QuickPickController(
            Workbench owner,
            long generation,
            int instance,
            ExtensionQuickPickOptions options,
            Task<IReadOnlyList<ExtensionQuickPickItem>> itemsTask,
            Func<int, CancellationToken, Task>? notifySelected,
            Element? previousFocus = null)
        {
            this.owner = owner;
            Generation = generation;
            Instance = instance;
            Options = options;
            this.itemsTask = itemsTask;
            this.notifySelected = notifySelected;
            PreviousFocus = previousFocus;

            Items = new([]);
            IsLoading = new(true);
            PickedHandles = new(new HashSet<int>());
            ErrorMessage = new((string?)null);
        }

        public long Generation { get; }
        public int Instance { get; }
        public ExtensionQuickPickOptions Options { get; }
        public Element? PreviousFocus { get; }
        public State<IReadOnlyList<ExtensionQuickPickItem>> Items { get; }
        public State<bool> IsLoading { get; }
        public State<string?> ErrorMessage { get; }
        public State<HashSet<int>> PickedHandles { get; }
        public TaskCompletionSource<ExtensionQuickPickResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsCompleted => Volatile.Read(ref completed) != 0;

        public void BindItemsTask()
        {
            // Single UI-thread receive path: handle already-settled tasks synchronously on UI thread,
            // or attach async continuation that funnels back through the exact same UI-thread handler.
            if (itemsTask.IsCompletedSuccessfully)
            {
                ApplyLoadedItemsOnUi(itemsTask.Result ?? []);
                return;
            }
            if (itemsTask.IsCanceled)
            {
                owner.DismissQuickPick(this, ExtensionQuickPickResult.Cancelled, restoreFocus: true);
                return;
            }
            if (itemsTask.IsFaulted)
            {
                ApplyLoadErrorOnUi(itemsTask.Exception?.GetBaseException().Message ?? "QuickPick items failed to load.");
                return;
            }

            _ = ObserveItemsAsync();
        }

        private async Task ObserveItemsAsync()
        {
            try
            {
                var loaded = await itemsTask.ConfigureAwait(false) ?? [];
                owner.Post(() => ApplyLoadedItemsOnUi(loaded));
            }
            catch (OperationCanceledException)
            {
                owner.Post(() => owner.DismissQuickPick(this, ExtensionQuickPickResult.Cancelled, restoreFocus: true));
            }
            catch (Exception ex)
            {
                owner.Post(() => ApplyLoadErrorOnUi(ex.Message));
            }
        }

        private bool IsActiveOverlayOnUi() =>
            owner.quickPick.Peek() is QuickPickSessionOverlay overlay && ReferenceEquals(overlay.Controller, this);

        private void ApplyLoadedItemsOnUi(IReadOnlyList<ExtensionQuickPickItem> loaded)
        {
            if (IsCompleted || !IsActiveOverlayOnUi())
                return;

            Items.Value = loaded;
            PickedHandles.Value = ExtractInitialPicked(loaded);
            IsLoading.Value = false;
            NotifyFirstSelectable(loaded);
        }

        private void ApplyLoadErrorOnUi(string message)
        {
            if (IsCompleted || !IsActiveOverlayOnUi())
                return;

            IsLoading.Value = false;
            ErrorMessage.Value = message;
            owner.DismissQuickPick(this, ExtensionQuickPickResult.Cancelled, restoreFocus: true);
        }

        private void NotifyFirstSelectable(IReadOnlyList<ExtensionQuickPickItem> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsSeparator && items[i].Handle is { } handle)
                {
                    NotifyActiveHandle(handle);
                    return;
                }
            }
        }

        public void NotifyActiveHandle(int handle)
        {
            if (IsCompleted || notifySelected is null)
                return;

            lock (notifyLock)
            {
                if (lastNotifiedHandle == handle)
                    return;
                lastNotifiedHandle = handle;
            }

            _ = NotifySafeAsync(handle);
        }

        private async Task NotifySafeAsync(int handle)
        {
            try
            {
                await notifySelected!(handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignore notification errors if host closed or session ended.
            }
        }

        public void TogglePicked(int handle)
        {
            if (IsCompleted || !Options.CanPickMany)
                return;

            var next = new HashSet<int>(PickedHandles.Peek());
            if (!next.Add(handle))
                next.Remove(handle);
            PickedHandles.Value = next;
        }

        public void AcceptSingle(int handle) =>
            owner.DismissQuickPick(this, ExtensionQuickPickResult.AcceptedSingle(handle), restoreFocus: true);

        public void AcceptMany()
        {
            var picked = PickedHandles.Peek();
            var items = Items.Peek();
            var ordered = new List<int>(picked.Count);
            var seen = new HashSet<int>();
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsSeparator && items[i].Handle is { } h && picked.Contains(h) && seen.Add(h))
                    ordered.Add(h);
            }
            owner.DismissQuickPick(this, ExtensionQuickPickResult.AcceptedMany(ordered), restoreFocus: true);
        }

        public void Cancel() =>
            owner.DismissQuickPick(this, ExtensionQuickPickResult.Cancelled, restoreFocus: true);

        public void CancelFromHost() => TryComplete(ExtensionQuickPickResult.Cancelled);

        public bool TryComplete(ExtensionQuickPickResult result)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
                return false;
            return Completion.TrySetResult(result);
        }

        private static HashSet<int> ExtractInitialPicked(IReadOnlyList<ExtensionQuickPickItem> items)
        {
            var set = new HashSet<int>();
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsSeparator && items[i].Handle is { } h && items[i].Picked)
                    set.Add(h);
            }
            return set;
        }
    }

    private sealed partial class QuickPickOverlay(QuickPickController controller) : Component
    {
        private readonly Ref<Element> input = new();
        private readonly State<string> filter = new("");
        private readonly State<int> activeIndex = new(0);

        protected override void OnMount() => input.Current?.Focus();

        private static bool Matches(ExtensionQuickPickItem item, string term, ExtensionQuickPickOptions opts)
        {
            if (term.Length == 0 || item.AlwaysShow)
                return true;
            if (item.Label.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            if (opts.MatchOnDescription && !string.IsNullOrEmpty(item.Description) &&
                item.Description.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            if (opts.MatchOnDetail && !string.IsNullOrEmpty(item.Detail) &&
                item.Detail.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static (List<ExtensionQuickPickItem> DisplayItems, List<ExtensionQuickPickItem> SelectableItems) FilterItems(
            IReadOnlyList<ExtensionQuickPickItem> source,
            string term,
            ExtensionQuickPickOptions opts)
        {
            var display = new List<ExtensionQuickPickItem>(source.Count);
            var selectable = new List<ExtensionQuickPickItem>(source.Count);
            ExtensionQuickPickItem? pendingSeparator = null;

            for (int i = 0; i < source.Count; i++)
            {
                var item = source[i];
                if (item.IsSeparator || !item.Handle.HasValue)
                {
                    pendingSeparator = item;
                    continue;
                }

                if (!Matches(item, term, opts))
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

        private void MoveActive(int delta, List<ExtensionQuickPickItem> selectable)
        {
            if (selectable.Count == 0)
                return;

            int currentIdx = Math.Clamp(activeIndex.Peek(), 0, selectable.Count - 1);
            int nextIdx = (currentIdx + delta + selectable.Count) % selectable.Count;
            activeIndex.Value = nextIdx;
            if (selectable[nextIdx].Handle is { } handle)
                controller.NotifyActiveHandle(handle);
        }

        private void Navigate(KeyEvent e, List<ExtensionQuickPickItem> selectable)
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
                    break;

                case PhysicalKey.ArrowDown:
                    MoveActive(+1, selectable);
                    break;

                case PhysicalKey.ArrowUp:
                    MoveActive(-1, selectable);
                    break;

                case PhysicalKey.Space when controller.Options.CanPickMany &&
                    (filter.Peek().Length == 0 || e.Modifiers.HasFlag(KeyModifiers.Control)):
                    if (!controller.IsLoading.Peek() &&
                        selectable.Count > 0 &&
                        selectable[Math.Clamp(activeIndex.Peek(), 0, selectable.Count - 1)].Handle is { } toggleHandle)
                    {
                        controller.TogglePicked(toggleHandle);
                    }
                    break;

                case PhysicalKey.Enter:
                    if (controller.IsLoading.Peek())
                        break;
                    if (controller.Options.CanPickMany)
                    {
                        controller.AcceptMany();
                    }
                    else if (selectable.Count > 0 &&
                             selectable[Math.Clamp(activeIndex.Peek(), 0, selectable.Count - 1)].Handle is { } acceptHandle)
                    {
                        controller.AcceptSingle(acceptHandle);
                    }
                    break;

                default:
                    return;
            }

            e.PreventDefault();
            e.StopPropagation();
        }

        protected override Node Build()
        {
            var opts = controller.Options;
            var loading = controller.IsLoading.Value;
            var errorMsg = controller.ErrorMessage.Value;
            var allItems = controller.Items.Value;
            var pickedSet = controller.PickedHandles.Value;
            var term = filter.Value.Trim();

            var (displayItems, selectableItems) = FilterItems(allItems, term, opts);
            int active = selectableItems.Count > 0
                ? Math.Clamp(activeIndex.Value, 0, selectableItems.Count - 1)
                : -1;
            int? activeHandle = active >= 0 ? selectableItems[active].Handle : null;

            var panelChildren = new NodeList();
            if (!string.IsNullOrWhiteSpace(opts.Title))
            {
                var titleNode = new Div { Class = "wb-qp-title", Children = [new Text(opts.Title!) { Class = "wb-truncate" }] };
                titleNode.Attributes["data-slot"] = "quickpick-title";
                panelChildren.Add(titleNode);
            }

            var placeholder = !string.IsNullOrWhiteSpace(opts.PlaceHolder)
                ? opts.PlaceHolder!
                : !string.IsNullOrWhiteSpace(opts.Prompt)
                    ? opts.Prompt!
                    : opts.CanPickMany ? controller.Owner.L("quickPick.multiFilter") : controller.Owner.L("quickPick.filterHint");

            var inputAttrs = new AttributeDictionary
            {
                ["data-slot"] = "quickpick-input",
                ["aria-label"] = controller.Owner.L("quickPick.filter"),
            };

            var filterInput = new AwA.Arc.Input
            {
                Ref = input,
                Size = ControlSize.Small,
                Value = filter.Value,
                Placeholder = placeholder,
                Leading = Glyph(ArcIcons.Search, 14),
                Rest = inputAttrs,
                ValueChanged = text =>
                {
                    filter.Value = text;
                    activeIndex.Value = 0;
                    var (_, nextSelectable) = FilterItems(controller.Items.Peek(), text.Trim(), opts);
                    if (nextSelectable.Count > 0 && nextSelectable[0].Handle is { } h)
                        controller.NotifyActiveHandle(h);
                },
            };
            panelChildren.Add(filterInput);

            if (!string.IsNullOrWhiteSpace(opts.Prompt) && !string.IsNullOrWhiteSpace(opts.PlaceHolder))
            {
                panelChildren.Add(new Text(opts.Prompt!) { Class = "wb-qp-prompt" });
            }

            var rows = new NodeList();
            if (loading)
            {
                var loadingNode = new Div
                {
                    Class = "wb-qp-loading",
                    Children = [Glyph(ArcIcons.LoaderCircle, 14, spin: true), new Text(controller.Owner.L("quickPick.loading"))],
                };
                loadingNode.Attributes["data-slot"] = "quickpick-loading";
                rows.Add(loadingNode);
            }
            else if (!string.IsNullOrWhiteSpace(errorMsg))
            {
                var errNode = new Div
                {
                    Class = "wb-qp-error",
                    Children = [Glyph(ArcIcons.CircleAlert, 14), new Text(errorMsg!)],
                };
                errNode.Attributes["data-slot"] = "quickpick-error";
                rows.Add(errNode);
            }
            else if (selectableItems.Count == 0)
            {
                rows.Add(new Text(controller.Owner.L("quickPick.noMatch")) { Class = "wb-hint" });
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
                    bool isActive = ordinal == active;
                    bool isPicked = opts.CanPickMany && pickedSet.Contains(handle);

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
                    if (opts.CanPickMany)
                    {
                        rowChildren.Add(Glyph(isPicked ? ArcIcons.Check : ArcIcons.Square, 14));
                    }
                    rowChildren.Add(new Div { Class = "wb-qp-content", Children = textCol });

                    var rowBtn = ActionButton(
                        item.Label,
                        "wb-qp-row" + (isActive ? " wb-chosen" : ""),
                        () =>
                        {
                            activeIndex.Value = ordinal;
                            controller.NotifyActiveHandle(handle);
                            if (opts.CanPickMany)
                                controller.TogglePicked(handle);
                            else
                                controller.AcceptSingle(handle);
                        },
                        [.. rowChildren]);

                    rowBtn.Key = $"qp-{handle}";
                    rowBtn.Attributes["data-slot"] = "quickpick-item";
                    rowBtn.Attributes["role"] = "option";
                    rowBtn.Attributes["data-handle"] = handle.ToString();
                    rowBtn.Attributes["data-active"] = isActive ? "true" : "false";
                    rowBtn.Attributes["data-picked"] = isPicked ? "true" : "false";
                    rowBtn.Attributes["aria-selected"] = (opts.CanPickMany ? isPicked : isActive) ? "true" : "false";
                    rows.Add(rowBtn);
                }
            }

            var list = new Div { Class = "wb-command-list wb-qp-list", Children = rows };
            list.Attributes["data-slot"] = "quickpick-list";
            list.Attributes["role"] = "listbox";
            panelChildren.Add(list);

            if (opts.CanPickMany)
            {
                var confirmBtn = ActionButton(
                    controller.Owner.L("quickPick.confirm"),
                    "wb-ext-btn wb-ext-btn-primary",
                    () => controller.AcceptMany(),
                    new Text(controller.Owner.L("quickPick.confirm")));
                confirmBtn.Attributes["data-slot"] = "quickpick-confirm";

                var cancelBtn = ActionButton(
                    controller.Owner.L("quickPick.cancel"),
                    "wb-ext-btn",
                    () => controller.Cancel(),
                    new Text(controller.Owner.L("quickPick.cancelLabel")));

                panelChildren.Add(new Div
                {
                    Class = "wb-qp-footer",
                    Children =
                    [
                        new Text(controller.Owner.L("quickPick.count", pickedSet.Count)) { Class = "wb-qp-count" },
                        new Div { Class = "wb-fill" },
                        cancelBtn,
                        confirmBtn,
                    ],
                });
            }

            var panel = new Div
            {
                Class = "wb-palette wb-quickpick",
                OnClick = e => e.StopPropagation(),
                Children = panelChildren,
            };
            panel.Attributes["data-slot"] = "quickpick";
            panel.Attributes["role"] = "dialog";
            panel.Attributes["aria-label"] = controller.Owner.L("quickPick.title");

            var shade = new Div
            {
                Class = "wb-command-shade wb-quickpick-shade",
                Style = controller.Owner.SettingsModalOpenState.Value ? "z-index:71;" : null,
                OnClick = _ =>
                {
                    if (!opts.IgnoreFocusLost)
                        controller.Cancel();
                },
                OnKeyDownCapture = e => Navigate(e, selectableItems),
                Children = [panel],
            };
            shade.Attributes["data-slot"] = "quickpick-backdrop";
            return shade;
        }
    }
}
