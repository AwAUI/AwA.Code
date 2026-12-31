using System.Globalization;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public enum NotificationSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

public sealed record WorkbenchNotificationAction(
    string Label,
    bool IsPrimary = false,
    Action? OnInvoke = null);

public sealed record WorkbenchNotificationItem(
    string Id,
    NotificationSeverity Severity,
    string Title,
    string Message,
    string? Source,
    IReadOnlyList<WorkbenchNotificationAction> Actions,
    DateTimeOffset CreatedAt,
    bool Dismissed = false,
    Action? OnDismiss = null);

public sealed partial class Workbench
{
    private const int MaxNotificationHistory = 50;
    private const int MaxVisibleToasts = 4;
    internal static readonly TimeSpan DefaultInfoToastAutoDismissDelay = TimeSpan.FromMilliseconds(4500);
    internal static readonly TimeSpan DefaultWarningToastAutoDismissDelay = TimeSpan.FromMilliseconds(7000);

    private sealed class NotificationAutoDismissState(string id, TimeSpan fullDelay)
    {
        public string Id { get; } = id;
        public TimeSpan FullDelay { get; } = fullDelay;
        public TimeSpan Remaining { get; set; } = fullDelay;
        public long StartedTickMs { get; set; }
        public bool IsPaused { get; set; }
        public CancellationTokenSource? TimerCts { get; set; }
    }

    private readonly State<IReadOnlyList<WorkbenchNotificationItem>> notifications = new(Array.Empty<WorkbenchNotificationItem>());
    private readonly State<bool> notificationDrawerOpen = new(false);
    private readonly State<int> unreadNotificationCount = new(0);
    private readonly Lock notificationTimerGate = new();
    private readonly Dictionary<string, NotificationAutoDismissState> notificationAutoDismissTimers = new(StringComparer.Ordinal);
    private long nextNotificationSeq;
    private bool settingsNotificationBridgeHooked;

    internal TimeSpan? InfoToastAutoDismissDelayOverrideForTesting { get; set; }
    internal TimeSpan? WarningToastAutoDismissDelayOverrideForTesting { get; set; }
    internal int ActiveNotificationAutoDismissTimerCount
    {
        get
        {
            lock (notificationTimerGate)
                return notificationAutoDismissTimers.Count;
        }
    }

    public IReadOnlyList<WorkbenchNotificationItem> Notifications => notifications.Peek();

    public IReadOnlyList<WorkbenchNotificationItem> ActiveToastNotifications
    {
        get
        {
            var all = notifications.Peek();
            if (all.Count == 0)
                return [];

            var list = new List<WorkbenchNotificationItem>(Math.Min(all.Count, MaxVisibleToasts));
            for (int i = 0; i < all.Count; i++)
            {
                if (!all[i].Dismissed)
                    list.Add(all[i]);
            }
            return list;
        }
    }

    public int UnreadNotificationCount => unreadNotificationCount.Peek();
    public bool IsNotificationDrawerOpen => notificationDrawerOpen.Peek();

    internal State<IReadOnlyList<WorkbenchNotificationItem>> NotificationsState => notifications;
    internal State<bool> NotificationDrawerOpenState => notificationDrawerOpen;
    internal State<int> UnreadNotificationCountState => unreadNotificationCount;

    public WorkbenchNotificationItem ShowNotificationOnUi(
        NotificationSeverity severity,
        string message,
        string? source = null,
        IReadOnlyList<WorkbenchNotificationAction>? actions = null,
        string? title = null,
        Action? onDismiss = null)
    {
        var id = $"notif-{Interlocked.Increment(ref nextNotificationSeq)}";
        var item = new WorkbenchNotificationItem(
            Id: id,
            Severity: severity,
            Title: title ?? string.Empty,
            Message: message ?? string.Empty,
            Source: string.IsNullOrWhiteSpace(source) ? null : source.Trim(),
            Actions: actions is { Count: > 0 } a ? a.ToArray() : Array.Empty<WorkbenchNotificationAction>(),
            CreatedAt: DateTimeOffset.UtcNow,
            Dismissed: false,
            OnDismiss: onDismiss);

        void Commit()
        {
            var existing = notifications.Peek();
            var next = new List<WorkbenchNotificationItem>(Math.Min(existing.Count + 1, MaxNotificationHistory)) { item };
            for (int i = 0; i < existing.Count && next.Count < MaxNotificationHistory; i++)
                next.Add(existing[i]);
            for (int i = MaxNotificationHistory - 1; i < existing.Count; i++)
                CancelNotificationAutoDismissTimer(existing[i].Id);
            notifications.Value = next;
            if (!notificationDrawerOpen.Peek())
                unreadNotificationCount.Value = unreadNotificationCount.Peek() + 1;
            ScheduleNotificationAutoDismissIfEligible(item);
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);

        return item;
    }

    public void DismissNotificationOnUi(string id) =>
        DismissNotificationCoreOnUi(id, invokeDismissCallback: true);

    private void DismissNotificationCoreOnUi(string id, bool invokeDismissCallback)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        CancelNotificationAutoDismissTimer(id);

        void Commit()
        {
            var existing = notifications.Peek();
            if (existing.Count == 0)
                return;

            var changed = false;
            Action? dismissedCallback = null;
            var next = new WorkbenchNotificationItem[existing.Count];
            for (int i = 0; i < existing.Count; i++)
            {
                var item = existing[i];
                if (!item.Dismissed && string.Equals(item.Id, id, StringComparison.Ordinal))
                {
                    next[i] = item with { Dismissed = true, OnDismiss = null };
                    dismissedCallback = item.OnDismiss;
                    changed = true;
                }
                else
                {
                    next[i] = item;
                }
            }

            if (changed)
                notifications.Value = next;

            if (invokeDismissCallback && dismissedCallback is not null)
            {
                try { dismissedCallback(); } catch { }
            }
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);
    }

    public void RemoveNotificationFromHistoryOnUi(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        CancelNotificationAutoDismissTimer(id);

        void Commit()
        {
            var existing = notifications.Peek();
            if (existing.Count == 0)
                return;

            var next = new List<WorkbenchNotificationItem>(existing.Count);
            var removed = false;
            Action? dismissedCallback = null;
            for (int i = 0; i < existing.Count; i++)
            {
                if (string.Equals(existing[i].Id, id, StringComparison.Ordinal))
                {
                    removed = true;
                    if (!existing[i].Dismissed)
                        dismissedCallback = existing[i].OnDismiss;
                    continue;
                }
                next.Add(existing[i]);
            }

            if (removed)
            {
                notifications.Value = next;
                if (next.Count == 0 && unreadNotificationCount.Peek() != 0)
                    unreadNotificationCount.Value = 0;
            }

            if (dismissedCallback is not null)
            {
                try { dismissedCallback(); } catch { }
            }
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);
    }

    public void ClearAllNotificationsOnUi()
    {
        CancelAllNotificationAutoDismissTimers();

        void Commit()
        {
            var existing = notifications.Peek();
            List<Action>? callbacks = null;
            for (int i = 0; i < existing.Count; i++)
            {
                if (!existing[i].Dismissed && existing[i].OnDismiss is { } cb)
                {
                    callbacks ??= [];
                    callbacks.Add(cb);
                }
            }

            if (existing.Count > 0)
                notifications.Value = Array.Empty<WorkbenchNotificationItem>();
            if (unreadNotificationCount.Peek() != 0)
                unreadNotificationCount.Value = 0;

            if (callbacks is not null)
            {
                for (int i = 0; i < callbacks.Count; i++)
                {
                    try { callbacks[i](); } catch { }
                }
            }
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);
    }

    public void ToggleNotificationDrawerOnUi()
    {
        void Commit()
        {
            var next = !notificationDrawerOpen.Peek();
            if (next)
            {
                CloseManageMenuOnUi();
                unreadNotificationCount.Value = 0;
            }
            notificationDrawerOpen.Value = next;
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);
    }

    public void CloseNotificationDrawerOnUi()
    {
        void Commit()
        {
            if (notificationDrawerOpen.Peek())
                notificationDrawerOpen.Value = false;
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);
    }

    private TimeSpan? ResolveAutoDismissDelay(WorkbenchNotificationItem item)
    {
        if (item.Actions.Count > 0)
            return null;

        var delay = item.Severity switch
        {
            NotificationSeverity.Info => InfoToastAutoDismissDelayOverrideForTesting ?? DefaultInfoToastAutoDismissDelay,
            NotificationSeverity.Warning => WarningToastAutoDismissDelayOverrideForTesting ?? DefaultWarningToastAutoDismissDelay,
            _ => (TimeSpan?)null,
        };

        return delay is { } d && d > TimeSpan.Zero ? d : null;
    }

    private void ScheduleNotificationAutoDismissIfEligible(WorkbenchNotificationItem item)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (ResolveAutoDismissDelay(item) is not { } delay)
            return;

        CancellationTokenSource? previousCts = null;
        CancellationTokenSource? nextCts = null;
        var state = new NotificationAutoDismissState(item.Id, delay);

        lock (notificationTimerGate)
        {
            if (IsTeardownStarted || !WindowScope.IsActive)
                return;

            if (notificationAutoDismissTimers.TryGetValue(item.Id, out var existing))
            {
                previousCts = existing.TimerCts;
                existing.TimerCts = null;
            }

            notificationAutoDismissTimers[item.Id] = state;
            nextCts = StartNotificationAutoDismissCountdownLocked(state);
        }

        CancelAndDisposeTimerCts(previousCts);
        if (nextCts is not null)
            RunNotificationAutoDismissDelay(state, nextCts, delay);
    }

    internal void PauseNotificationAutoDismissOnUi(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        CancellationTokenSource? toCancel = null;
        lock (notificationTimerGate)
        {
            if (!notificationAutoDismissTimers.TryGetValue(id, out var state) || state.IsPaused)
                return;

            long elapsedMs = Math.Max(0L, Environment.TickCount64 - state.StartedTickMs);
            double minResumeMs = Math.Min(500.0, state.FullDelay.TotalMilliseconds * 0.5);
            double remainingMs = Math.Max(minResumeMs, state.Remaining.TotalMilliseconds - elapsedMs);
            state.Remaining = TimeSpan.FromMilliseconds(remainingMs);
            state.IsPaused = true;
            toCancel = state.TimerCts;
            state.TimerCts = null;
        }

        CancelAndDisposeTimerCts(toCancel);
    }

    internal void ResumeNotificationAutoDismissOnUi(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || IsTeardownStarted || !WindowScope.IsActive)
            return;

        CancellationTokenSource? nextCts = null;
        NotificationAutoDismissState? targetState = null;
        TimeSpan delay = TimeSpan.Zero;

        lock (notificationTimerGate)
        {
            if (IsTeardownStarted || !WindowScope.IsActive)
                return;

            if (!notificationAutoDismissTimers.TryGetValue(id, out var state) || !state.IsPaused)
                return;

            state.IsPaused = false;
            delay = state.Remaining;
            targetState = state;
            nextCts = StartNotificationAutoDismissCountdownLocked(state);
        }

        if (targetState is not null && nextCts is not null)
            RunNotificationAutoDismissDelay(targetState, nextCts, delay);
    }

    private CancellationTokenSource? StartNotificationAutoDismissCountdownLocked(NotificationAutoDismissState state)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return null;

        CancellationTokenSource cts;
        try
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        state.StartedTickMs = Environment.TickCount64;
        state.TimerCts = cts;
        return cts;
    }

    private void RunNotificationAutoDismissDelay(
        NotificationAutoDismissState state,
        CancellationTokenSource cts,
        TimeSpan delay)
    {
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            bool shouldDismiss = false;
            lock (notificationTimerGate)
            {
                if (!IsTeardownStarted &&
                    WindowScope.IsActive &&
                    notificationAutoDismissTimers.TryGetValue(state.Id, out var current) &&
                    ReferenceEquals(current, state) &&
                    ReferenceEquals(current.TimerCts, cts) &&
                    !current.IsPaused)
                {
                    notificationAutoDismissTimers.Remove(state.Id);
                    current.TimerCts = null;
                    shouldDismiss = true;
                }
            }

            if (shouldDismiss)
            {
                try { cts.Dispose(); } catch { }
                DismissNotificationCoreOnUi(state.Id, invokeDismissCallback: true);
            }
        });
    }

    private void CancelNotificationAutoDismissTimer(string id)
    {
        CancellationTokenSource? toCancel = null;
        lock (notificationTimerGate)
        {
            if (notificationAutoDismissTimers.Remove(id, out var state))
            {
                toCancel = state.TimerCts;
                state.TimerCts = null;
            }
        }

        CancelAndDisposeTimerCts(toCancel);
    }

    internal void CancelAllNotificationAutoDismissTimers()
    {
        List<CancellationTokenSource>? toCancel = null;
        lock (notificationTimerGate)
        {
            if (notificationAutoDismissTimers.Count > 0)
            {
                toCancel = [with(capacity: notificationAutoDismissTimers.Count)];
                foreach (var state in notificationAutoDismissTimers.Values)
                {
                    if (state.TimerCts is { } cts)
                    {
                        toCancel.Add(cts);
                        state.TimerCts = null;
                    }
                }
                notificationAutoDismissTimers.Clear();
            }
        }

        if (toCancel is not null)
        {
            for (int i = 0; i < toCancel.Count; i++)
                CancelAndDisposeTimerCts(toCancel[i]);
        }
    }

    private static void CancelAndDisposeTimerCts(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    internal void InvokeNotificationActionOnUi(string notificationId, WorkbenchNotificationAction action)
    {
        DismissNotificationCoreOnUi(notificationId, invokeDismissCallback: false);
        try
        {
            action.OnInvoke?.Invoke();
        }
        catch (Exception ex)
        {
            ShowNotificationOnUi(NotificationSeverity.Error, ex.Message, source: L("notifications.source"));
        }
    }

    internal void InitializeSettingsNotificationBridge()
    {
        NotifySettingsEventOnUi ??= HandleSettingsEventNotificationOnUi;
    }

    internal void EnsureSettingsNotificationBridgeOnMount()
    {
        if (settingsNotificationBridgeHooked)
            return;
        settingsNotificationBridgeHooked = true;

        var existing = NotifySettingsEventOnUi;
        if (existing is null)
        {
            NotifySettingsEventOnUi = HandleSettingsEventNotificationOnUi;
        }
        else if (existing != HandleSettingsEventNotificationOnUi)
        {
            NotifySettingsEventOnUi = (title, message, isError) =>
            {
                HandleSettingsEventNotificationOnUi(title, message, isError);
                existing(title, message, isError);
            };
        }
    }

    private void HandleSettingsEventNotificationOnUi(string title, string message, bool isError)
    {
        var severity = isError ? NotificationSeverity.Error : NotificationSeverity.Info;
        var text = string.IsNullOrWhiteSpace(message) ? title : message;
        ShowNotificationOnUi(
            severity,
            text,
            source: string.IsNullOrWhiteSpace(title) ? L("notifications.settingsSource") : title,
            actions: isError
                ? null
                : [new WorkbenchNotificationAction(L("notifications.openSettings"), IsPrimary: false, OnInvoke: OpenSettingsOnUi)],
            title: title);
    }

    internal Node BuildStatusBarNotificationBellOnUi()
    {
        var all = notifications.Value;
        var unread = unreadNotificationCount.Value;
        var drawerOpen = notificationDrawerOpen.Value;

        var bellChildren = new NodeList
        {
            Glyph(ArcIcons.Bell, 13),
        };

        if (unread > 0)
        {
            var dot = new Div { Class = "wb-status-bell-dot" };
            dot.Attributes["data-slot"] = "status-notification-dot";
            dot.Attributes["data-unread-count"] = unread.ToString(CultureInfo.InvariantCulture);
            bellChildren.Add(dot);
        }

        var tooltipText = all.Count == 0
            ? L("notifications.none")
            : unread > 0
                ? L("notifications.unreadCount", unread, all.Count)
                : L("notifications.totalCount", all.Count);

        var btn = ActionButton(
            L("notifications.source"),
            drawerOpen ? "wb-status-bell wb-status-bell-open" : "wb-status-bell",
            ToggleNotificationDrawerOnUi,
            [.. bellChildren]);
        btn.Attributes["data-slot"] = "status-notification-bell";
        btn.Attributes["data-unread"] = unread.ToString(CultureInfo.InvariantCulture);
        btn.Attributes["data-total"] = all.Count.ToString(CultureInfo.InvariantCulture);
        btn.Attributes["aria-expanded"] = drawerOpen ? "true" : "false";
        btn.Attributes["title"] = tooltipText;

        return new Tooltip
        {
            Key = "status-notification-bell",
            Content = tooltipText,
            Side = Side.Top,
            Children = [btn],
        };
    }

    internal Node? RenderNotificationCenterOverlayOnUi()
    {
        var drawerOpen = notificationDrawerOpen.Value;
        var all = notifications.Value;

        if (!drawerOpen)
        {
            bool hasActiveToast = false;
            for (int i = 0; i < all.Count; i++)
            {
                if (!all[i].Dismissed)
                {
                    hasActiveToast = true;
                    break;
                }
            }
            if (!hasActiveToast)
                return null;
        }

        return new NotificationCenter(this) { Key = "notification-center" };
    }
}

/// <summary>
/// VS Code 1.150.0 bottom-right notification toast stack (#图3) and expandable Notification History Drawer.
/// </summary>
internal sealed partial class NotificationCenter(Workbench owner) : Component
{
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is NotificationCenter nc && ReferenceEquals(owner, nc.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((NotificationCenter)other).owner;

    private void OnDrawerKeyDownCapture(KeyEvent e)
    {
        if (!e.IsRepeat && e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            owner.CloseNotificationDrawerOnUi();
        }
    }

    protected override Node Build()
    {
        var all = owner.NotificationsState.Value;
        var drawerOpen = owner.NotificationDrawerOpenState.Value;

        if (drawerOpen)
            return BuildHistoryDrawer(all);

        var cards = new NodeList();
        int shown = 0;
        for (int i = 0; i < all.Count && shown < 4; i++)
        {
            var item = all[i];
            if (item.Dismissed)
                continue;
            cards.Add(BuildNotificationCard(item, inDrawer: false));
            shown++;
        }

        if (cards.Count == 0)
            return new Fragment();

        var stack = new Div
        {
            Class = "wb-toast-stack",
            Children = cards,
        };
        stack.Attributes["data-slot"] = "notification-toast-stack";
        stack.Attributes["role"] = "region";
        stack.Attributes["aria-label"] = owner.L("notifications.source");
        return stack;
    }

    private Node BuildHistoryDrawer(IReadOnlyList<WorkbenchNotificationItem> all)
    {
        var clearBtn = Workbench.ActionButton(
            owner.L("notifications.clearAll"),
            "wb-tool wb-notif-clear-btn",
            owner.ClearAllNotificationsOnUi,
            new Text(owner.L("notifications.clearAll")));
        clearBtn.Attributes["data-slot"] = "notification-drawer-clear";

        var closeBtn = Workbench.ActionButton(
            owner.L("notifications.hide"),
            "wb-tool",
            owner.CloseNotificationDrawerOnUi,
            Workbench.Glyph(ArcIcons.ChevronDown, 14));
        closeBtn.Attributes["data-slot"] = "notification-drawer-close";

        var headerText = all.Count == 0 ? owner.L("notifications.noNew") : owner.L("notifications.count", all.Count);
        var header = new Div
        {
            Class = "wb-notif-drawer-header",
            Children =
            [
                new Text(headerText) { Class = "wb-notif-drawer-title" },
                new Div { Class = "wb-fill" },
                all.Count > 0 ? clearBtn : null,
                closeBtn,
            ],
        };
        header.Attributes["data-slot"] = "notification-drawer-header";

        var bodyChildren = new NodeList();
        if (all.Count == 0)
        {
            var empty = new Div
            {
                Class = "wb-notif-drawer-empty",
                Children = [new Text(owner.L("notifications.empty"))],
            };
            empty.Attributes["data-slot"] = "notification-drawer-empty";
            bodyChildren.Add(empty);
        }
        else
        {
            for (int i = 0; i < all.Count; i++)
                bodyChildren.Add(BuildNotificationCard(all[i], inDrawer: true));
        }

        var body = new Div
        {
            Class = "wb-notif-drawer-body",
            Children = bodyChildren,
        };
        body.Attributes["data-slot"] = "notification-drawer-list";

        var drawer = new Div
        {
            Class = "wb-notification-drawer wb-toast-enter",
            OnKeyDownCapture = OnDrawerKeyDownCapture,
            Children = [header, body],
        };
        drawer.Attributes["data-slot"] = "notification-drawer";
        drawer.Attributes["role"] = "dialog";
        drawer.Attributes["aria-label"] = owner.L("notifications.center");
        return drawer;
    }

    private Node BuildNotificationCard(WorkbenchNotificationItem item, bool inDrawer)
    {
        var capturedId = item.Id;
        var (iconDoc, iconColor) = ResolveSeverityIcon(item.Severity);

        var sevIcon = Workbench.Glyph(iconDoc, 15);
        sevIcon.Style = $"width:15px;height:15px;flex-shrink:0;pointer-events:none;color:{iconColor};margin-top:2px;";

        var settingsBtn = Workbench.ActionButton(
            owner.L("notifications.openSettings"),
            "wb-tool wb-toast-icon-btn",
            () =>
            {
                owner.CloseNotificationDrawerOnUi();
                owner.OpenSettingsOnUi();
            },
            Workbench.Glyph(ArcIcons.Settings, 13));
        settingsBtn.Attributes["data-slot"] = "notification-settings-btn";

        var closeBtn = Workbench.ActionButton(
            inDrawer ? owner.L("notifications.remove") : owner.L("notifications.dismiss"),
            "wb-tool wb-toast-icon-btn",
            () =>
            {
                if (inDrawer)
                    owner.RemoveNotificationFromHistoryOnUi(capturedId);
                else
                    owner.DismissNotificationOnUi(capturedId);
            },
            Workbench.Glyph(ArcIcons.X, 13));
        closeBtn.Attributes["data-slot"] = "notification-dismiss-btn";
        closeBtn.Attributes["data-notification-id"] = capturedId;

        var messageNode = new Text(item.Message)
        {
            Class = "wb-toast-message",
        };
        messageNode.Attributes["data-slot"] = "notification-message";

        var topRow = new Div
        {
            Class = "wb-toast-row",
            Children =
            [
                sevIcon,
                messageNode,
                new Div
                {
                    Class = "wb-toast-tools",
                    Children = [settingsBtn, closeBtn],
                },
            ],
        };

        var cardChildren = new NodeList { topRow };

        if (!string.IsNullOrWhiteSpace(item.Source) || item.Actions.Count > 0)
        {
            var footerChildren = new NodeList();
            if (!string.IsNullOrWhiteSpace(item.Source))
            {
                var sourceText = new Text(owner.L("notifications.fromSource", item.Source)) { Class = "wb-toast-source wb-truncate" };
                sourceText.Attributes["data-slot"] = "notification-source";
                footerChildren.Add(sourceText);
            }
            footerChildren.Add(new Div { Class = "wb-fill" });

            if (item.Actions.Count > 0)
            {
                var actionBtns = new NodeList();
                for (int i = 0; i < item.Actions.Count; i++)
                {
                    var action = item.Actions[i];
                    var actionIdx = i;
                    var btn = new Button
                    {
                        Key = $"act:{capturedId}:{actionIdx}",
                        Class = action.IsPrimary
                            ? "wb-button wb-toast-action wb-toast-action-primary"
                            : "wb-button wb-toast-action wb-toast-action-secondary",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            owner.InvokeNotificationActionOnUi(capturedId, action);
                        },
                        Children = [new Text(action.Label)],
                    };
                    btn.Attributes["type"] = "button";
                    btn.Attributes["data-slot"] = "notification-action-btn";
                    btn.Attributes["data-notification-id"] = capturedId;
                    btn.Attributes["data-action-index"] = actionIdx.ToString(CultureInfo.InvariantCulture);
                    btn.Attributes["data-primary"] = action.IsPrimary ? "true" : "false";
                    btn.Attributes["aria-label"] = action.Label;
                    actionBtns.Add(btn);
                }

                footerChildren.Add(new Div
                {
                    Class = "wb-toast-actions",
                    Children = actionBtns,
                });
            }

            cardChildren.Add(new Div
            {
                Class = "wb-toast-footer",
                Children = footerChildren,
            });
        }

        var card = new Div
        {
            Key = (inDrawer ? "drawer:" : "toast:") + capturedId,
            Class = inDrawer ? "wb-toast-card wb-notif-drawer-item" : "wb-toast-card wb-toast-enter",
            OnPointerEnter = inDrawer ? null : _ => owner.PauseNotificationAutoDismissOnUi(capturedId),
            OnPointerLeave = inDrawer ? null : _ => owner.ResumeNotificationAutoDismissOnUi(capturedId),
            Children = cardChildren,
        };
        card.Attributes["data-slot"] = inDrawer ? "notification-drawer-item" : "notification-toast";
        card.Attributes["data-notification-id"] = capturedId;
        card.Attributes["data-severity"] = item.Severity.ToString().ToLowerInvariant();
        card.Attributes["data-auto-dismiss"] = (item.Actions.Count == 0 && item.Severity is NotificationSeverity.Info or NotificationSeverity.Warning)
            ? "true"
            : "false";
        return card;
    }

    private static (SvgDocument Icon, string Color) ResolveSeverityIcon(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Warning => (ArcIcons.TriangleAlert, "#cca700"),
        NotificationSeverity.Error => (ArcIcons.CircleX, "#f14c4c"),
        _ => (ArcIcons.Info, "#3794ff"),
    };
}
