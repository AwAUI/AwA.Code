using System.Text.Json;
using AwA.Code.Core;
using AwAUI;
using AwAUI.UI;
using AwAUI.WebView;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>UI-thread state for one Code OSS handle. A tab can outlive its native surface.</summary>
internal sealed class ExtensionWebview(ExtensionHostClient client, string handle, string title) : IDisposable
{
    private const int MaxQueuedBytes = 4 * 1024 * 1024;
    private readonly Queue<(long Sequence, string Packet)> pending = new();
    private readonly HashSet<long> awaitingReceipt = [];
    private readonly State<int> revision = new(0);
    private readonly State<string?> failure = new((string?)null);
    private WebViewController? controller;
    private string? html, state;
    private string[] roots = [];
    private bool scripts, binary, retain, ready, disposed;
    private bool sidebar, awaitingTheme;
    private WebviewTheme? theme;
    private int queuedBytes;
    private (bool Visible, bool Active, int Position)? visibility;

    public string Handle => handle;
    public string? ViewType { get; private set; }
    public long Generation => client.Generation;
    public State<string> Title { get; } = new(title);
    public EditorTab? Tab { get; set; }

    internal static string? String(JsonElement change, string field) =>
        change.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool Flag(JsonElement change, string field) =>
        change.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.True;

    public void Apply(string action, JsonElement change)
    {
        if (disposed) return;
        switch (action)
        {
            case "create":
            case "view":
                sidebar = action == "view";
                ViewType = String(change, "viewType");
                binary = Flag(change, "serializeBuffersForPostMessage");
                retain = Flag(change, "retainContextWhenHidden");
                goto case "options";
            case "options":
                scripts = Flag(change, "scripts");
                roots = change.TryGetProperty("roots", out var r) && r.ValueKind == JsonValueKind.Array
                    ? [.. r.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];
                if (html is not null) Reload();
                break;
            case "html":
                html = String(change, "html") ?? string.Empty;
                Reload();
                break;
            case "title":
                Title.Value = String(change, "title") ?? title;
                break;
            case "post":
                var sequence = change.GetProperty("sequence").GetInt64();
                var packet = change.GetRawText();
                var size = System.Text.Encoding.UTF8.GetByteCount(packet);
                if (!scripts || size > MaxQueuedBytes - queuedBytes || pending.Count + awaitingReceipt.Count >= 128 || visibility?.Visible == false && !retain)
                    Receipt(sequence, false);
                else if (ready && controller is not null)
                    Deliver(sequence, packet);
                else
                {
                    pending.Enqueue((sequence, packet));
                    queuedBytes += size;
                }
                break;
        }
    }

    private void Reload()
    {
        if (controller is not null) ReleaseSurface();
        failure.Value = null;
        revision.Value = revision.Peek() + 1;
    }

    public Node Build(WebviewTheme currentTheme)
    {
        _ = revision.Value;
        if (failure.Value is { } error) return new Text(error);
        if (disposed || html is null) return new Div();
        if (controller is null)
        {
            theme = currentTheme;
            var resources = new WebviewResources(handle, html, roots);
            var options = new WebViewCreationOptions
            {
                DefaultBackgroundColor = sidebar ? theme.SidebarBackground : theme.EditorBackground,
                AllowJavaScript = scripts,
                InjectBridgeScript = scripts,
                IsIncognito = true,
                DetachPolicy = WebViewDetachPolicy.KeepAlive,
            };
            options.CustomSchemes.Add(new CustomSchemeRegistration(resources.Document.Scheme));
            options.AllowedMessageOrigins.Add(resources.Document.GetLeftPart(UriPartial.Authority));
            var surface = controller = new WebViewController(options);
            surface.RegisterResourceHandler(resources.Document.Scheme, resources);
            if (scripts) surface.AddPreloadScript(WebviewBootstrap.Create(state, theme, binary, sidebar));
            surface.NavigationStarting += e => e.Cancel = e.Uri != resources.Document;
            surface.NewWindowRequested += e => e.Handled = true;
            surface.PermissionRequested += e => e.Decision = WebPermissionDecision.Deny;
            surface.InitializationFailed += _ => Fail(surface, "无法初始化扩展 WebView，请检查系统浏览器运行时。");
            surface.NavigationCompleted += e => { if (!e.IsSuccess) Fail(surface, "无法加载扩展视图。"); };
            surface.WebMessageReceived += e => { if (controller == surface) Receive(e.Message); };
            surface.Navigate(resources.Document);
        }
        else if (theme != currentTheme)
        {
            theme = currentTheme;
            controller.SetBackgroundColor(sidebar ? theme.SidebarBackground : theme.EditorBackground);
            if (ready) SendTheme();
        }
        return new AwAUI.WebView.WebView
        {
            Controller = controller,
            Key = controller,
            AutoFreezeOnOverlay = true,
            AriaLabel = Title.Value,
            Style = "flex:1;width:100%;height:100%;min-height:0;overflow:hidden;",
        };
    }

    private void Fail(WebViewController surface, string message)
    {
        if (surface != controller || disposed) return;
        failure.Value = message;
        RejectPending();
    }

    private void SendTheme()
    {
        if (theme is null || controller is null) return;
        awaitingTheme = true;
        controller.PostWebMessage(theme.Packet);
    }

    // A notification or picker can keep an old snapshot on screen across a theme change.
    // Capture the updated document once, then leave visibility under the overlay's control.
    private static async Task RefreshOverlayAsync(WebViewController surface)
    {
        var dispatcher = Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        if (dispatcher is null) return;
        try
        {
            if (await surface.SuspendToSnapshotAsync().ConfigureAwait(false))
                dispatcher.Post(surface.ResumeFromSnapshot);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Webview theme snapshot: {0}", ex.Message); }
    }

    private void Deliver(long sequence, string packet)
    {
        awaitingReceipt.Add(sequence);
        controller!.PostWebMessage(packet);
    }

    private void Receive(string packet)
    {
        if (disposed || !scripts) return;
        try
        {
            using var doc = JsonDocument.Parse(packet);
            var data = doc.RootElement;
            if (data.ValueKind != JsonValueKind.Object) return;
            switch (String(data, "action"))
            {
                case "themeApplied" when awaitingTheme && String(data, "id") == theme?.Id:
                    awaitingTheme = false;
                    if (controller is { IsAutoFrozenByOverlay: true } frozen)
                        _ = RefreshOverlayAsync(frozen);
                    break;
                case "ready" when !ready:
                    ready = true;
                    SendTheme();
                    while (pending.TryDequeue(out var item)) Deliver(item.Sequence, item.Packet);
                    queuedBytes = 0;
                    break;
                case "state":
                    state = data.TryGetProperty("value", out var value) ? value.GetRawText() : null;
                    break;
                case "receipt" when data.TryGetProperty("sequence", out var seq) && seq.ValueKind == JsonValueKind.Number
                    && seq.TryGetInt64(out long id) && awaitingReceipt.Remove(id):
                    Receipt(id, true);
                    break;
                case "message" when String(data, "message") is { } message:
                    var buffers = data.TryGetProperty("buffers", out var array) && array.ValueKind == JsonValueKind.Array
                        ? array.Clone() : default;
                    if (buffers.ValueKind == JsonValueKind.Array && buffers.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)) return;
                    Send("message", writer =>
                    {
                        writer.WriteString("message", message);
                        if (buffers.ValueKind == JsonValueKind.Array)
                        {
                            writer.WritePropertyName("buffers");
                            buffers.WriteTo(writer);
                        }
                    });
                    break;
            }
        }
        catch (JsonException) { /* Ignore malformed messages from the embedded page. */ }
    }

    public void SetVisibility(bool visible, bool active, int position)
    {
        if (disposed || visibility == (visible, active, position)) return;
        visibility = (visible, active, position);
        Send("visibility", writer =>
        {
            writer.WriteBoolean("visible", visible);
            writer.WriteBoolean("active", active);
            writer.WriteNumber("position", position);
        });
    }

    private void Receipt(long sequence, bool delivered) => Send("receipt", writer =>
    {
        writer.WriteNumber("sequence", sequence);
        writer.WriteBoolean("delivered", delivered);
    });

    private void Send(string action, Action<Utf8JsonWriter>? fields = null) => _ = SendAsync(action, fields);

    private async Task SendAsync(string action, Action<Utf8JsonWriter>? fields)
    {
        try
        {
            if (client.IsConnected) await client.SendWebviewActionAsync(handle, action, fields).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException || !client.IsConnected) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Webview {0}: {1}", action, ex.Message); }
    }

    public void Unmount()
    {
        if (disposed) return;
        SetVisibility(false, false, visibility?.Position ?? 0);
        if (!retain) ReleaseSurface();
    }

    private void RejectPending()
    {
        while (pending.TryDequeue(out var item)) Receipt(item.Sequence, false);
        queuedBytes = 0;
        foreach (var sequence in awaitingReceipt) Receipt(sequence, false);
        awaitingReceipt.Clear();
    }

    private void ReleaseSurface()
    {
        ready = false;
        awaitingTheme = false;
        RejectPending();
        var old = controller;
        controller = null;
        old?.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ReleaseSurface();
        Send("dispose");
        Tab = null;
    }
}

internal sealed class WebviewPane(Workbench owner, ExtensionWebview view) : Component
{
    private readonly ExtensionWebview session = view;
    protected override bool CanAdoptProps(Component other) => other is WebviewPane p && session == p.session;

    protected override Node Build()
    {
        // Retained editors and sidebar views can skip parent renders. Track preview and settings changes here.
        _ = owner.AppearanceRevisionState.Value;
        return session.Build(WebviewTheme.Resolve(owner.EffectivePreviewOrConfiguredThemeIdOnUi));
    }

    protected override void OnUnmount() => session.Unmount();
}
