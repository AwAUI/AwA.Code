using System.Runtime.InteropServices;
using System.Text.Json;
using AwA.Code.Core;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using AwAUI.WebView;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>UI-thread state for one Code OSS handle. A tab can outlive its native surface.</summary>
internal sealed class ExtensionWebview(ExtensionHostClient client, string handle, string title, Func<string, string> localize, Action? onPointerDown = null) : IDisposable
{
    private const int MaxQueuedBytes = 4 * 1024 * 1024;
    private readonly Queue<(long Sequence, string Packet)> pending = new();
    private readonly HashSet<long> awaitingReceipt = [];
    private readonly State<int> revision = new(0);
    private readonly State<string?> failure = new((string?)null);
    private WebViewController? controller;
    private IDispatcher? uiDispatcher;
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
    public string? CustomResource { get; private set; }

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
            case "custom":
            case "view":
                sidebar = action == "view";
                ViewType = String(change, "viewType");
                CustomResource = action == "custom" ? String(change, "resource") : null;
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

    /// <param name="zoomScale">
    /// Window zoom (<c>window.zoomLevel</c>). The host scales the native view's bounds, but the page inside a native
    /// WebView keeps its own zoom, so apply the same factor to it (VS Code zooms webviews together with the workbench).
    /// </param>
    public Node Build(WebviewTheme currentTheme, double zoomScale = 1.0)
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
#if AWACODE_CHAT_STAGE_B_PROBE
            if (scripts && IsCodexFixtureEditor) surface.AddPreloadScript(ChatFixturePreload);
#endif
            surface.NavigationStarting += e => e.Cancel = e.Uri != resources.Document;
            surface.NewWindowRequested += e => e.Handled = true;
            surface.PermissionRequested += e => e.Decision = WebPermissionDecision.Deny;
            surface.InitializationFailed += _ => Fail(surface, localize("webview.initFailed"));
            surface.NavigationCompleted += e => { if (!e.IsSuccess) Fail(surface, localize("webview.loadFailed")); };
            surface.StateChanged += e =>
            {
                if (controller == surface && e.CurrentState == WebViewState.Ready && theme is { } t)
                    MacWebviewSurfaceOptimizer.ApplyOpaqueBackground(surface.CurrentHandle, sidebar ? t.SidebarBackground : t.EditorBackground);
            };
            surface.WebMessageReceived += e => { if (controller == surface) Receive(e.Message); };
            surface.Navigate(resources.Document);
        }
        else if (theme != currentTheme)
        {
            theme = currentTheme;
            var bg = sidebar ? theme.SidebarBackground : theme.EditorBackground;
            controller.SetBackgroundColor(bg);
            if (controller.State == WebViewState.Ready)
                MacWebviewSurfaceOptimizer.ApplyOpaqueBackground(controller.CurrentHandle, bg);
            if (ready) SendTheme();
        }
        return new AwAUI.WebView.WebView
        {
            Controller = controller,
            Key = controller,
            AutoFreezeOnOverlay = true,
            ZoomFactor = zoomScale,
            AriaLabel = Title.Value,
            Style = "flex:1;width:100%;height:100%;min-height:0;overflow:hidden;",
        };
    }

#if AWACODE_CHAT_STAGE_B_PROBE
    private TaskCompletionSource<string>? chatFixtureStep;
    private bool IsCodexFixtureEditor => client.IsChatStageBProbe && ViewType == "chatgpt.conversationEditor" &&
        Environment.GetEnvironmentVariable("AWA_STAGE_B_MODEL_REPORT") is { Length: > 0 };

    internal async Task<string> RunCodexFixtureStepAsync(CancellationToken cancellation)
    {
        if (!IsCodexFixtureEditor || !ready || controller is not { } surface || chatFixtureStep is not null)
            return "Fixture WebView is not ready.";
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chatFixtureStep = response;
        try
        {
            surface.PostWebMessage("""{"action":"awaChatFixtureStep","buffers":[],"message":"null"}""");
            return await response.Task.WaitAsync(cancellation);
        }
        finally { chatFixtureStep = null; }
    }

    // The fixed probe script is injected at document start. No eval or CSP relaxation.
    private const string ChatFixturePreload = """
        (() => {
          if (window !== window.top) return;
          const port = window.awaui;
          function step() {
            if (document.body?.textContent.includes('AWA_STAGE_B_SESSION_READY')) return 'fixture reply visible';
            const visible = e => !!e.getClientRects().length && !e.disabled;
            const buttons = [...document.querySelectorAll('button,[role=button]')];
            const labelOf = e => (e.getAttribute('aria-label') || e.textContent).replace(/\s+/g, ' ').trim();
            for (const [label, result] of [['Sign in with GitHub Copilot', 'fixture provider selected'], ['Continue', 'onboarding continued']]) {
              const button = buttons.find(e => labelOf(e) === label && visible(e));
              if (button) { button.click(); return result; }
            }
            const editor = [...document.querySelectorAll('[contenteditable=true].ProseMirror')].find(visible);
            if (!editor) {
              const more = buttons.find(e => labelOf(e) === 'More options' && visible(e));
              if (more && !window.__awaStageBMoreOptionsOpened) {
                window.__awaStageBMoreOptionsOpened = true;
                more.click();
                return 'fixture options opened';
              }
              if (buttons.some(e => labelOf(e) === 'Sign in with ChatGPT' && visible(e))) return 'Codex is asking for sign-in';
              return document.getElementById('root')?.childElementCount ? 'waiting for composer' : 'webview did not render';
            }
            if (window.__awaStageBFixtureSubmitted) return 'waiting for fixture response';
            const prompt = 'Reply with OK only';
            const view = editor.pmViewDesc?.view;
            if (editor.textContent.trim() && editor.textContent.trim() !== prompt) return 'composer contains non-fixture text';
            if (!editor.textContent.trim()) {
              if (view?.state?.tr) view.dispatch(view.state.tr.insertText(prompt));
              else {
                editor.focus();
                if (!document.execCommand('insertText', false, prompt)) return 'could not enter test prompt';
              }
            }
            window.__awaStageBFixtureSubmitted = true;
            setTimeout(() => {
              const send = [...document.querySelectorAll('button')].find(e => labelOf(e) === 'Send' && visible(e));
              if (send) send.click();
              else editor.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true, cancelable: true }));
            }, 50);
            return 'fixture prompt submitted';
          }
          port.addEventListener(raw => {
            if (JSON.parse(raw).action === 'awaChatFixtureStep')
              port.postMessage(JSON.stringify({ action: 'awaChatFixtureStepResult', status: step() }));
          });
        })();
        """;
#endif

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

    public void AttachUiDispatcher(IDispatcher? dispatcher)
    {
        if (dispatcher is not null)
            Volatile.Write(ref uiDispatcher, dispatcher);
    }

    // A notification or picker can keep an old snapshot on screen across a theme change.
    // Capture the updated document once, then leave visibility under the overlay's control.
    private async Task RefreshOverlayAsync(WebViewController surface)
    {
        var dispatcher = Volatile.Read(ref uiDispatcher) ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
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
#if AWACODE_CHAT_STAGE_B_PROBE
                case "awaChatFixtureStepResult" when IsCodexFixtureEditor:
                    string? status = String(data, "status");
                    if (status is "fixture reply visible" or "fixture provider selected" or "onboarding continued" or
                        "waiting for composer" or "webview did not render" or "waiting for fixture response" or
                        "could not enter test prompt" or "fixture prompt submitted" or "fixture options opened" or "Codex is asking for sign-in" or "composer contains non-fixture text")
                        chatFixtureStep?.TrySetResult(status);

                    break;
#endif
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
                case "pointerDown":
                    onPointerDown?.Invoke();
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

internal sealed partial class WebviewPane(Workbench owner, ExtensionWebview view) : Component
{
    private readonly ExtensionWebview session = view;
    protected override bool CanAdoptProps(Component other) => other is WebviewPane p && session == p.session;

    protected override Node Build()
    {
        // Retained editors and sidebar views can skip parent renders. Track preview and settings changes here.
        _ = owner.AppearanceRevisionState.Value;
        session.AttachUiDispatcher(Root?.Host?.Dispatcher ?? owner.AttachedUiDispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher);
        return session.Build(WebviewTheme.Resolve(owner.EffectivePreviewOrConfiguredThemeIdOnUi), owner.EffectiveZoomScaleOnUi);
    }

    protected override void OnUnmount() => session.Unmount();
}

/// <summary>
/// On macOS 12+, switches opaque <c>WKWebView</c> surfaces from transparent <c>drawsBackground=NO</c>
/// to native <c>underPageBackgroundColor</c> + <c>drawsBackground=YES</c> so WebKit stays on its opaque
/// GPU compositing fast path during scrolling instead of alpha-blending the entire surface each frame.
/// </summary>
internal static unsafe partial class MacWebviewSurfaceOptimizer
{
    public static void ApplyOpaqueBackground(NativeViewHandle handle, Color color)
    {
#if AWAUI_WEBVIEW_MACOS
        if (!OperatingSystem.IsMacOS()
            || handle.IsEmpty
            || handle.Tag is not null
            || color.A < 0.999f
            || !string.Equals(WebViewRegistry.DefaultBackend?.Name, "macOS WKWebView", StringComparison.Ordinal))
            return;
        IntPtr wkWebView = handle.Handle;
        IntPtr pool = objc_autoreleasePoolPush();
        try
        {
            IntPtr selUnderPage = Sel("setUnderPageBackgroundColor:\0"u8);
            if (SendByte(wkWebView, Sel("respondsToSelector:\0"u8), selUnderPage) == 0)
                return;
            IntPtr nsColorCls = Class("NSColor\0"u8);
            if (nsColorCls != IntPtr.Zero)
            {
                IntPtr nsColor = SendRgba(nsColorCls, Sel("colorWithSRGBRed:green:blue:alpha:\0"u8), color.R, color.G, color.B, color.A);
                if (nsColor != IntPtr.Zero)
                    SendVoid(wkWebView, selUnderPage, nsColor);
            }
            IntPtr nsNumberCls = Class("NSNumber\0"u8);
            IntPtr nsStringCls = Class("NSString\0"u8);
            if (nsNumberCls != IntPtr.Zero && nsStringCls != IntPtr.Zero)
            {
                IntPtr yesNum = SendBoolObj(nsNumberCls, Sel("numberWithBool:\0"u8), 1);
                fixed (byte* keyBytes = "drawsBackground\0"u8)
                {
                    IntPtr key = SendUtf8(nsStringCls, Sel("stringWithUTF8String:\0"u8), keyBytes);
                    if (yesNum != IntPtr.Zero && key != IntPtr.Zero)
                        SendVoid2(wkWebView, Sel("setValue:forKey:\0"u8), yesNum, key);
                }
            }
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
#endif
    }

#if AWAUI_WEBVIEW_MACOS
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";

    [LibraryImport(LibObjC)] private static partial IntPtr objc_getClass(byte* name);
    [LibraryImport(LibObjC)] private static partial IntPtr sel_registerName(byte* name);
    [LibraryImport(LibObjC)] private static partial IntPtr objc_autoreleasePoolPush();
    [LibraryImport(LibObjC)] private static partial void objc_autoreleasePoolPop(IntPtr pool);
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")] private static partial byte SendByte(IntPtr self, IntPtr sel, IntPtr a);
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")] private static partial IntPtr SendBoolObj(IntPtr self, IntPtr sel, byte value);
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")] private static partial IntPtr SendUtf8(IntPtr self, IntPtr sel, byte* utf8);
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")] private static partial IntPtr SendRgba(IntPtr self, IntPtr sel, double r, double g, double b, double a);
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")] private static partial void SendVoid(IntPtr self, IntPtr sel, IntPtr a);
    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")] private static partial void SendVoid2(IntPtr self, IntPtr sel, IntPtr a, IntPtr b);

    private static IntPtr Class(ReadOnlySpan<byte> name)
    {
        fixed (byte* p = name) return objc_getClass(p);
    }

    private static IntPtr Sel(ReadOnlySpan<byte> name)
    {
        fixed (byte* p = name) return sel_registerName(p);
    }
#endif
}
