using System.Globalization;
using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private sealed record ProbeSessionType(string Id, string Label);
    private sealed record ProbeSessionItem(string Uri, string Label);
    private readonly State<ProbeSessionType[]> chatProbeTypes = new([]);
    private readonly State<ProbeSessionItem[]> chatProbeItems = new([]);
    private readonly State<string?> chatProbeType = new((string?)null);
    private readonly State<string?> chatProbeError = new((string?)null);
    private readonly State<bool> chatProbeBusy = new(false);
    private ExtensionHostClient? chatProbeHost;
    private bool chatProbeDirty;
    private bool chatProbeRunning;
    private long? chatProbeRevision;
    private int chatProbeChangePosted;
    private long chatProbeRequest;
#if AWACODE_CHAT_STAGE_B_PROBE
    private readonly State<string?> chatFixtureState = new((string?)null);

    private void RunChatFixtureStepOnUi()
    {
        if (!IsWorkspaceTrusted || IsTeardownStarted || current.Peek() is not { } tab ||
            !TryGetNonTextTabPayloadOnUi(tab, out var payload) || payload.Value is not ExtensionWebview { CustomResource: not null } view)
        {
            chatFixtureState.Value = "Select the Codex fixture editor.";
            return;
        }
        Tasks.Track(DiagnosticCategories.ExtensionHost, "chat-stage-b.fixture", RunAsync(), WindowEpoch);
        async Task RunAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                string message = await view.RunCodexFixtureStepAsync(timeout.Token).ConfigureAwait(false);
                Post(() => chatFixtureState.Value = message);
            }
            catch (Exception ex) when (ex is OperationCanceledException or JsonException or InvalidOperationException)
            {
                Post(() => chatFixtureState.Value = "Fixture WebView is not ready.");
            }
        }
    }
#endif

    private bool HasChatStageBProbe => options.ChatStageBExtensions.Count > 0;

    private bool IsChatStageBShownOnUi => secondarySideBarVisible.Peek() && secondarySideBarView.Peek() == SecondarySideBarView.Sessions;

    private void LoadChatStageBOnShowOnUi()
    {
        if (chatProbeDirty || chatProbeType.Peek() is null)
            Post(() =>
            {
                if (!IsChatStageBShownOnUi || chatProbeRunning) return;
                if (chatProbeType.Peek() is null) RunChatStageBOnUi("refresh");
                else if (chatProbeDirty) RunChatStageBOnUi("list");
            });
    }

    private static bool ShowInternalSessionFixture => Environment.GetEnvironmentVariable("AWACODE_CHAT_STAGE_B_SHOW_FIXTURE") == "1";

    private Node BuildChatStageBOnUi()
    {
        var type = chatProbeType.Value;
        var types = chatProbeTypes.Value;
        var items = chatProbeItems.Value;
        var busy = chatProbeBusy.Value;
        NodeList rows = new();
        NodeList actions =
        [
            Tool("Refresh sessions", ArcIcons.RefreshCw, () => RunChatStageBOnUi("refresh")),
            Tool("New session", ArcIcons.Plus, () => RunChatStageBOnUi("new")),
        ];
#if AWACODE_CHAT_STAGE_B_PROBE
        if (ShowInternalSessionFixture && Environment.GetEnvironmentVariable("AWA_STAGE_B_MODEL_REPORT") is { Length: > 0 })
            actions.Add(Tool("Run Codex fixture step", ArcIcons.Play, RunChatFixtureStepOnUi));
#endif
        string providerLabel = types.FirstOrDefault(t => t.Id == type)?.Label ?? "Sessions";
        var toolbar = new Div
        {
            Class = "wb-section",
            Style = "display:flex;align-items:center;gap:4px;padding:0 6px 0 12px;border-bottom:1px solid var(--wb-border);",
            Children = [new Text(providerLabel) { Class = "wb-truncate" }, new Div { Class = "wb-fill" }, .. actions],
        };
        toolbar.Attributes["data-slot"] = "chat-stage-b-toolbar";
        rows.Add(toolbar);
#if AWACODE_CHAT_STAGE_B_PROBE
        if (ShowInternalSessionFixture && chatFixtureState.Value is { } stage) rows.Add(Hint(stage));
#endif
        if (ShowInternalSessionFixture && types.Length > 1)
        {
            foreach (var descriptor in types)
                rows.Add(SessionRow("Provider: " + descriptor.Label, descriptor.Label, descriptor.Id == type,
                    () => RunChatStageBOnUi("refresh", descriptor.Id)));
        }
        if (chatProbeError.Value is { } failure)
            rows.Add(Hint(failure));
        else if (busy)
            rows.Add(Hint("Loading sessions…"));
        else if (items.Length == 0)
            rows.Add(Hint(type is null ? "Refresh to discover sessions." : "No sessions yet."));
#if AWACODE_CHAT_STAGE_B_PROBE
        if (items.Length > 128)
            rows.Add(new ProbeSessionViewport(this));
        else
#endif
            rows.Add(new Div { Class = "wb-tree", Children = BuildProbeSessionRows(items, 0, items.Length) });
        var panel = new Div
        {
            Key = "secondary-content-sessions",
            Class = "wb-secondary-view wb-secondary-view-sessions",
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;",
            Children = rows,
        };
        panel.Attributes["data-slot"] = "secondary-sidebar-sessions";
        return panel;

        static Text Hint(string text) => new(text) { Class = "wb-hint", Style = "padding:10px 12px;font-size:12px;" };
    }

    private static Button SessionRow(string aria, string label, bool active, Action click)
    {
        var row = ActionButton(aria, active ? "wb-file wb-selected" : "wb-file", click,
            new Text(label) { Class = "wb-truncate" });
        row.Style = "min-width:0;flex-shrink:0;padding-left:8px;";
        return row;
    }

    private NodeList BuildProbeSessionRows(ProbeSessionItem[] items, int first, int end, bool windowed = false)
    {
        var activeResource = current.Value is { } tab && TryGetNonTextTabPayloadOnUi(tab, out var payload)
            ? (payload.Value as ExtensionWebview)?.CustomResource : null;
        NodeList list = new(end - first + (windowed ? 2 : 0));
        if (windowed && first > 0) list.Add(Spacer("sessions-before", first));
        for (int i = first; i < end; i++)
        {
            var item = items[i];
            var row = SessionRow("Open session: " + item.Label, item.Label, item.Uri == activeResource,
                () => RunChatStageBOnUi("open", uri: item.Uri));
            row.Key = item.Uri;
            if (windowed) row.Style = SessionWindowRowStyle;
            list.Add(row);
        }
        if (windowed && end < items.Length) list.Add(Spacer("sessions-after", items.Length - end));
        return list;

        static Div Spacer(string key, int count) => new()
        {
            Key = key,
            Style = string.Create(CultureInfo.InvariantCulture, $"height:{count * SessionWindowRowHeight}px;flex-shrink:0;"),
        };
    }

    private const int SessionWindowRowHeight = 22;
    private const string SessionWindowRowStyle = "min-width:0;flex-shrink:0;padding-left:8px;height:22px;";

#if AWACODE_CHAT_STAGE_B_PROBE
    private sealed class ProbeSessionViewport(Workbench owner) : Component
    {
        private const int OverscanRows = 8;
        private const int ScrollStride = 4;
        private readonly Workbench workbench = owner;
        // Changing spacers must not be interpreted as content moving under an anchor.
        private readonly ScrollController scroll = new() { ScrollAnchoring = false };
        private readonly State<(int BlockStart, int Visible)> window = new((0, 32));
        private UIRoot? mountedRoot;

        protected override bool CanAdoptProps(Component other) =>
            other is ProbeSessionViewport viewport && ReferenceEquals(workbench, viewport.workbench);

        protected override void OnMount()
        {
            mountedRoot = Root;
            if (mountedRoot is not null) mountedRoot.LayoutCompleted += OnLayoutCompleted;
        }

        protected override void OnUnmount()
        {
            if (mountedRoot is not null) mountedRoot.LayoutCompleted -= OnLayoutCompleted;
            mountedRoot = null;
        }

        private void OnLayoutCompleted(UIRoot _) => UpdateWindow();
        private void OnScroll(ScrollEvent _) => UpdateWindow();

        private void UpdateWindow()
        {
            double height = scroll.ViewportSize.Height;
            if (height <= 0) return;
            int block = (int)(Math.Max(0, scroll.OffsetY) / (SessionWindowRowHeight * ScrollStride)) * ScrollStride;
            var next = (block, (int)Math.Ceiling(height / SessionWindowRowHeight) + 1);
            if (next != window.Peek()) window.Value = next;
        }

        protected override Node Build()
        {
            var items = workbench.chatProbeItems.Value;
            var (block, visible) = window.Value;
            int first = Math.Min(Math.Max(0, block - OverscanRows), Math.Max(0, items.Length - visible));
            int end = Math.Min(items.Length, first + visible + 2 * OverscanRows + ScrollStride);
            return new Div
            {
                Class = "wb-tree",
                ScrollController = scroll,
                OnScroll = OnScroll,
                Children = workbench.BuildProbeSessionRows(items, first, end, windowed: true),
            };
        }
    }
#endif

    private void RunChatStageBOnUi(string action, string? requestedType = null, string? uri = null)
    {
        if (chatProbeRunning || !IsWorkspaceTrusted || IsTeardownStarted) return;
        chatProbeRunning = true;
        chatProbeDirty = false;
        bool interactive = action != "list";
        if (interactive)
        {
            chatProbeBusy.Value = true;
            chatProbeError.Value = null;
        }
        var knownHost = chatProbeHost;
        var knownTypes = chatProbeTypes.Peek();
        var knownType = chatProbeType.Peek();
        var knownRevision = chatProbeRevision;
        var type = requestedType ?? knownType;
        var epoch = uiDispatcher.CurrentEpoch;
        var request = ++chatProbeRequest;
        Tasks.Track(DiagnosticCategories.ExtensionHost, "chat-stage-b.request", RunAsync(), WindowEpoch);

        async Task RunAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var host = await extensions.GetChatStageBHostAsync(timeout.Token).ConfigureAwait(false);
                bool sameHost = ReferenceEquals(host, knownHost);
                var types = knownTypes;
                if (!sameHost || types.Length == 0)
                {
                    var catalog = await host.RequestChatStageBAsync("types", null, null, timeout.Token).ConfigureAwait(false);
                    var rows = catalog.GetProperty("types");
                    types = new ProbeSessionType[rows.GetArrayLength()];
                    int index = 0;
                    foreach (var item in rows.EnumerateArray())
                        types[index++] = new(item.GetProperty("type").GetString()!, item.GetProperty("label").GetString()!);
                }
                string? selected = type ?? types.FirstOrDefault(static t => t.Id == "openai-codex")?.Id ?? types.FirstOrDefault()?.Id;
                if (selected is null) throw new InvalidOperationException("No Sessions contribution is available.");
                if (!sameHost)
                {
                    await InvokeOnUiForEpochAsync(epoch, () =>
                    {
                        if (chatProbeHost is not null) chatProbeHost.ChatStageBChanged -= OnChatStageBChanged;
                        chatProbeHost = host;
                        host.ChatStageBChanged += OnChatStageBChanged;
                        chatProbeRevision = null;
                        return true;
                    }, timeout.Token).ConfigureAwait(false);
                }
                if (action == "open")
                {
                    await host.RequestChatStageBAsync("resolve", selected, uri, timeout.Token).ConfigureAwait(false);
                    await host.RequestChatStageBAsync("open", selected, uri, timeout.Token).ConfigureAwait(false);
                    return; // Mutations caused by opening already notify the list.
                }
                if (action == "new")
                    await host.RequestChatStageBAsync("new", selected, uri, timeout.Token).ConfigureAwait(false);
                var response = await host.RequestChatStageBAsync(action is "refresh" or "new" ? "refresh" : "list", selected,
                    null, timeout.Token, sameHost && selected == knownType ? knownRevision : null).ConfigureAwait(false);
                if (!response.TryGetProperty("items", out var rowsResult)) return;
                var items = new ProbeSessionItem[rowsResult.GetArrayLength()];
                int row = 0;
                foreach (var item in rowsResult.EnumerateArray())
                    items[row++] = new(item.GetProperty("uri").GetString()!,
                        item.GetProperty("item").GetProperty("label").GetString()!);
                long revision = response.GetProperty("revision").GetInt64();
                PostForEpoch(epoch, () =>
                {
                    if (!IsWorkspaceTrusted || !ReferenceEquals(chatProbeHost, host)) return;
                    if (!ReferenceEquals(chatProbeTypes.Peek(), types)) chatProbeTypes.Value = types;
                    if (chatProbeType.Peek() != selected) chatProbeType.Value = selected;
                    chatProbeRevision = revision;
                    chatProbeItems.Value = items;
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // No raw extension payloads, resource IDs, or provider errors in the native sidebar.
                PostForEpoch(epoch, () => chatProbeError.Value = "The Sessions probe could not complete this operation.");
                if (Environment.GetEnvironmentVariable("AWACODE_CHAT_STAGE_B_TRACE") == "1")
                    Console.Error.WriteLine($"[chat-stage-b] {action}: {ex.GetType().Name}");
            }
            finally
            {
                // Always release the operation latch, even if a workspace epoch
                // change dropped its result. Do not clear a newer request's latch.
                Post(() =>
                {
                    if (chatProbeRequest != request) return;
                    chatProbeRunning = false;
                    if (interactive) chatProbeBusy.Value = false;
                    if (!IsChatStageBShownOnUi) return;
                    if (uiDispatcher.CurrentEpoch != epoch) RunChatStageBOnUi("refresh");
                    else if (chatProbeDirty) RunChatStageBOnUi("list");
                });
            }
        }
    }

    private void OnChatStageBChanged()
    {
        if (Interlocked.Exchange(ref chatProbeChangePosted, 1) == 0 && !uiDispatcher.TryPost(ApplyChatStageBChangeOnUi))
            Volatile.Write(ref chatProbeChangePosted, 0);
    }

    private void ApplyChatStageBChangeOnUi()
    {
        Volatile.Write(ref chatProbeChangePosted, 0);
        if (!IsWorkspaceTrusted || chatProbeHost is not { IsConnected: true }) return;
        if (chatProbeRunning || !IsChatStageBShownOnUi) chatProbeDirty = true;
        else RunChatStageBOnUi("list");
    }

    private void ResetChatStageBOnUi(long generation)
    {
        if (chatProbeHost?.Generation != generation) return;
        chatProbeHost.ChatStageBChanged -= OnChatStageBChanged;
        chatProbeHost = null;
        chatProbeRevision = null;
        chatProbeTypes.Value = [];
        chatProbeItems.Value = [];
        chatProbeRunning = false;
        ++chatProbeRequest;
        Volatile.Write(ref chatProbeChangePosted, 0);
        chatProbeBusy.Value = false;
        chatProbeDirty = false;
    }
}
