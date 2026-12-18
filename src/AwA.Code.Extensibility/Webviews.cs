using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

/// <summary>Editor column where a <see cref="WebviewPanel"/> opens (matches Code OSS EditorGroupColumn wire values).</summary>
public enum WebviewViewColumn
{
    Active = -1,
    Beside = -2,
    One = 0,
    Two = 1,
    Three = 2,
}

/// <summary>Creation options for <see cref="ExtensionWindow.CreateWebviewPanel"/>.</summary>
public sealed record WebviewPanelOptions
{
    public WebviewViewColumn ViewColumn { get; init; } = WebviewViewColumn.Beside;
    public bool PreserveFocus { get; init; } = true;
    public bool EnableScripts { get; init; }
    public bool RetainContextWhenHidden { get; init; }
    public IReadOnlyList<Uri>? LocalResourceRoots { get; init; }
}

/// <summary>Visibility/focus update sent by AwA.Code when a <see cref="WebviewPanel"/> tab is shown, hidden, or focused.</summary>
public readonly record struct WebviewViewStateEvent(bool Visible, bool Active, int Position);

/// <summary>
/// An editor-area Webview panel created by a native extension via Protocol v2 (<c>ui/webview</c> + <c>webview/action</c>).
/// Pages receive the standard <c>acquireVsCodeApi()</c> bridge (<c>postMessage</c>, <c>getState</c>, <c>setState</c>)
/// and theme CSS variables (<c>--vscode-*</c>).
/// </summary>
public sealed class WebviewPanel : IDisposable
{
    private readonly NativeHostRuntime runtime;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> pendingReceipts = new();
    private long nextSequence;
    private string title;
    private string html = "";
    private bool disposed;

    internal WebviewPanel(NativeHostRuntime runtime, string viewType, string title, WebviewPanelOptions options)
    {
        this.runtime = runtime;
        Handle = Guid.NewGuid().ToString("D");
        ViewType = viewType;
        this.title = title;
        Options = options;
    }

    public string Handle { get; }
    public string ViewType { get; }
    public WebviewPanelOptions Options { get; }
    public bool Visible { get; private set; }
    public bool Active { get; private set; }
    public bool IsDisposed => disposed;

    public string Title
    {
        get => title;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (disposed || string.Equals(title, value, StringComparison.Ordinal))
                return;
            title = value;
            _ = runtime.Connection.SendEventAsync("ui/webview", w =>
            {
                w.WriteString("handle", Handle);
                w.WriteString("action", "title");
                w.WriteString("title", title);
            });
        }
    }

    public string Html
    {
        get => html;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (disposed)
                return;
            html = value;
            _ = runtime.Connection.SendEventAsync("ui/webview", w =>
            {
                w.WriteString("handle", Handle);
                w.WriteString("action", "html");
                w.WriteString("html", html);
            });
        }
    }

    /// <summary>Raised on the extension thread when the page calls <c>vscode.postMessage(...)</c>.</summary>
    public event Action<JsonElement>? DidReceiveMessage;

    /// <summary>Raised on the extension thread when visibility or focus changes.</summary>
    public event Action<WebviewViewStateEvent>? DidChangeViewState;

    /// <summary>Raised on the extension thread when the panel is closed (by the user or <see cref="Dispose"/>).</summary>
    public event Action? DidDispose;

    internal void Announce()
    {
        _ = runtime.Connection.SendEventAsync("ui/webview", w =>
        {
            w.WriteString("handle", Handle);
            w.WriteString("action", "create");
            w.WriteString("viewType", ViewType);
            w.WriteString("title", title);
            w.WriteNumber("viewColumn", (int)Options.ViewColumn);
            w.WriteBoolean("preserveFocus", Options.PreserveFocus);
            w.WriteBoolean("scripts", Options.EnableScripts);
            w.WriteBoolean("retainContextWhenHidden", Options.RetainContextWhenHidden);
            w.WriteBoolean("serializeBuffersForPostMessage", false);
            w.WriteStartArray("roots");
            if (Options.LocalResourceRoots is { Count: > 0 } roots)
            {
                foreach (var root in roots)
                    w.WriteStringValue(root.IsFile ? root.LocalPath : root.AbsoluteUri);
            }
            w.WriteEndArray();
        });
    }

    /// <summary>Brings the panel tab to the front.</summary>
    public void Reveal(bool preserveFocus = false)
    {
        if (disposed)
            return;
        _ = runtime.Connection.SendEventAsync("ui/webview", w =>
        {
            w.WriteString("handle", Handle);
            w.WriteString("action", "reveal");
            w.WriteBoolean("preserveFocus", preserveFocus);
        });
    }

    /// <summary>Posts a JSON payload to the page (<c>window.addEventListener('message', e =&gt; e.data)</c>).</summary>
    public Task<bool> PostMessageAsync(JsonNode message, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return PostMessageJsonAsync(message.ToJsonString(), cancellation);
    }

    /// <summary>Posts a raw JSON string to the page. Returns true once the WebView acknowledges delivery.</summary>
    public async Task<bool> PostMessageJsonAsync(string messageJson, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(messageJson);
        if (disposed || !Options.EnableScripts)
            return false;

        long seq = Interlocked.Increment(ref nextSequence);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingReceipts[seq] = tcs;

        using var reg = cancellation.Register(() =>
        {
            if (pendingReceipts.TryRemove(seq, out var pending))
                pending.TrySetCanceled(cancellation);
        });

        try
        {
            await runtime.Connection.SendEventAsync("ui/webview", w =>
            {
                w.WriteString("handle", Handle);
                w.WriteString("action", "post");
                w.WriteNumber("sequence", seq);
                w.WriteString("message", messageJson);
                w.WriteStartArray("buffers");
                w.WriteEndArray();
            }).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            pendingReceipts.TryRemove(seq, out _);
            return false;
        }
    }

    internal void HandleInboundAction(string action, JsonElement parameters)
    {
        switch (action)
        {
            case "message":
                if (parameters.TryGetProperty("message", out var raw) && raw.ValueKind == JsonValueKind.String &&
                    raw.GetString() is { Length: > 0 } json)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        DidReceiveMessage?.Invoke(doc.RootElement.Clone());
                    }
                    catch (JsonException)
                    {
                    }
                }
                break;

            case "visibility":
            {
                bool visible = parameters.TryGetProperty("visible", out var v) && v.ValueKind == JsonValueKind.True;
                bool active = parameters.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
                int position = parameters.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                Visible = visible;
                Active = active;
                DidChangeViewState?.Invoke(new WebviewViewStateEvent(visible, active, position));
                break;
            }

            case "receipt":
                if (parameters.TryGetProperty("sequence", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number &&
                    seqEl.TryGetInt64(out long seq) && pendingReceipts.TryRemove(seq, out var tcs))
                {
                    bool delivered = parameters.TryGetProperty("delivered", out var del) && del.ValueKind == JsonValueKind.True;
                    tcs.TrySetResult(delivered);
                }
                break;

            case "dispose":
                DisposeInternal(notifyHost: false);
                break;
        }
    }

    public void Dispose() => DisposeInternal(notifyHost: true);

    private void DisposeInternal(bool notifyHost)
    {
        if (disposed)
            return;
        disposed = true;
        runtime.UnregisterWebview(Handle, this);
        foreach (var kv in pendingReceipts)
        {
            if (pendingReceipts.TryRemove(kv.Key, out var tcs))
                tcs.TrySetResult(false);
        }
        if (notifyHost)
        {
            _ = runtime.Connection.SendEventAsync("ui/webview", w =>
            {
                w.WriteString("handle", Handle);
                w.WriteString("action", "dispose");
            });
        }
        DidDispose?.Invoke();
    }
}
