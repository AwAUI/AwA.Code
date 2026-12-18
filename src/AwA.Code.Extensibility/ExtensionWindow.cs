using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

public enum MessageSeverity
{
    Info = 1,
    Warning = 2,
    Error = 3,
}

public enum StatusBarAlignment
{
    Left = 0,
    Right = 1,
}

public sealed record QuickPickItem(string Label)
{
    public string? Description { get; init; }
    public string? Detail { get; init; }
    public bool Picked { get; init; }
    public bool AlwaysShow { get; init; }
}

public sealed record QuickPickOptions
{
    public string? Title { get; init; }
    public string? PlaceHolder { get; init; }
    public bool MatchOnDescription { get; init; }
    public bool MatchOnDetail { get; init; }
    public bool IgnoreFocusLost { get; init; }
}

public sealed record InputBoxOptions
{
    public string? Title { get; init; }
    public string? Value { get; init; }
    public string? Prompt { get; init; }
    public string? PlaceHolder { get; init; }
    public bool Password { get; init; }
    public bool IgnoreFocusOut { get; init; }

    /// <summary>
    /// <c>validateInput</c>: returns an error message for an invalid value, or null when valid. Runs on the extension
    /// thread while the user types; AwA.Code blocks accepting an invalid value.
    /// </summary>
    public Func<string, Task<string?>>? ValidateInput { get; init; }
}

public sealed record ProgressOptions(string Title)
{
    /// <summary><c>notification</c> (default) or <c>window</c>.</summary>
    public string Location { get; init; } = "notification";
    public bool Cancellable { get; init; }
}

public readonly record struct ProgressStep(string? Message = null, double? Increment = null);

/// <summary>Window-level UI: messages, quick input, status bar, output channels and progress.</summary>
public sealed class ExtensionWindow
{
    private static int s_nextInstance;
    private readonly NativeHostRuntime runtime;

    internal ExtensionWindow(NativeHostRuntime runtime) => this.runtime = runtime;

    /// <summary>The focused text editor, when its document is mirrored into this extension.</summary>
    public TextEditor? ActiveTextEditor => runtime.Documents.ActiveEditor;

    public IReadOnlyList<TextEditor> VisibleTextEditors => runtime.Documents.Editors;

    public event Action<TextEditor?>? DidChangeActiveTextEditor
    {
        add => runtime.Documents.ActiveEditorChanged += value;
        remove => runtime.Documents.ActiveEditorChanged -= value;
    }

    public event Action<IReadOnlyList<TextEditor>>? DidChangeVisibleTextEditors
    {
        add => runtime.Documents.VisibleEditorsChanged += value;
        remove => runtime.Documents.VisibleEditorsChanged -= value;
    }

    public event Action<TextEditor>? DidChangeTextEditorSelection
    {
        add => runtime.Documents.SelectionChanged += value;
        remove => runtime.Documents.SelectionChanged -= value;
    }

    /// <summary>Opens <paramref name="uri"/> in an editor and returns it once AwA.Code has published the editor.</summary>
    public async Task<TextEditor> ShowTextDocumentAsync(Uri uri, ShowTextDocumentOptions? options = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        options ??= new ShowTextDocumentOptions();
        var result = await runtime.Connection.InvokeCallbackAsync("showTextDocument", w =>
        {
            w.WriteString("uri", uri.AbsoluteUri);
            if (options.ViewColumn is { } column) w.WriteNumber("viewColumn", column);
            else w.WriteNull("viewColumn");
            w.WriteBoolean("preserveFocus", options.PreserveFocus);
            if (options.Preview is { } preview) w.WriteBoolean("pinned", !preview);
            else w.WriteNull("pinned");
            if (options.Selection is { } selection)
            {
                w.WritePropertyName("selection");
                selection.WriteWire(w);
            }
            else
            {
                w.WriteNull("selection");
            }
        }, cancellation).ConfigureAwait(false);

        if (result.TryGetProperty("rejectionReason", out var reason) && reason.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException(reason.GetString());

        string? editorId = result.TryGetProperty("editorId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        var editor = runtime.Documents.Editors.FirstOrDefault(e => e.Id == editorId)
            ?? runtime.Documents.Editors.FirstOrDefault(e => e.Document.Uri == uri);
        return editor ?? throw new InvalidOperationException($"AwA.Code did not publish an editor for {uri}.");
    }

    public Task<TextEditor> ShowTextDocumentAsync(TextDocument document, ShowTextDocumentOptions? options = null, CancellationToken cancellation = default) =>
        ShowTextDocumentAsync(document.Uri, options, cancellation);

    public Task<string?> ShowInformationMessageAsync(string message, params string[] actions) =>
        ShowMessageAsync(MessageSeverity.Info, message, modal: false, actions, CancellationToken.None);

    public Task<string?> ShowWarningMessageAsync(string message, params string[] actions) =>
        ShowMessageAsync(MessageSeverity.Warning, message, modal: false, actions, CancellationToken.None);

    public Task<string?> ShowErrorMessageAsync(string message, params string[] actions) =>
        ShowMessageAsync(MessageSeverity.Error, message, modal: false, actions, CancellationToken.None);

    /// <summary>Shows a message and returns the clicked action title, or <see langword="null"/> when dismissed.</summary>
    public async Task<string?> ShowMessageAsync(
        MessageSeverity severity,
        string message,
        bool modal,
        IReadOnlyList<string> actions,
        CancellationToken cancellation)
    {
        var result = await runtime.Connection.InvokeCallbackAsync("ui/showMessage", writer =>
        {
            writer.WriteNumber("severity", (int)severity);
            writer.WriteString("message", message);
            writer.WriteString("source", runtime.DisplayName);
            writer.WriteBoolean("modal", modal);
            writer.WriteStartArray("actions");
            for (int i = 0; i < actions.Count; i++)
            {
                writer.WriteStartObject();
                writer.WriteNumber("handle", i);
                writer.WriteString("title", actions[i]);
                writer.WriteBoolean("isCloseAffordance", false);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }, cancellation);

        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("selectedHandle", out var handle) &&
            handle.ValueKind == JsonValueKind.Number &&
            handle.GetInt32() is var index && index >= 0 && index < actions.Count)
        {
            return actions[index];
        }
        return null;
    }

    public async Task<string?> ShowQuickPickAsync(
        IReadOnlyList<string> items,
        QuickPickOptions? options = null,
        CancellationToken cancellation = default)
    {
        var picked = await ShowQuickPickAsync(items.Select(static i => new QuickPickItem(i)).ToArray(), options, cancellation);
        return picked?.Label;
    }

    /// <summary>Shows a single-selection quick pick; returns the chosen item or <see langword="null"/> when cancelled.</summary>
    public async Task<QuickPickItem?> ShowQuickPickAsync(
        IReadOnlyList<QuickPickItem> items,
        QuickPickOptions? options = null,
        CancellationToken cancellation = default)
    {
        var picked = await ShowQuickPickCoreAsync(items, options, canPickMany: false, cancellation);
        return picked is { Count: > 0 } ? picked[0] : null;
    }

    /// <summary>
    /// <c>showQuickPick(items, { canPickMany: true })</c>: returns the checked items (possibly empty), or
    /// <see langword="null"/> when cancelled. Items with <see cref="QuickPickItem.Picked"/> start checked.
    /// </summary>
    public Task<IReadOnlyList<QuickPickItem>?> ShowQuickPickManyAsync(
        IReadOnlyList<QuickPickItem> items,
        QuickPickOptions? options = null,
        CancellationToken cancellation = default) =>
        ShowQuickPickCoreAsync(items, options, canPickMany: true, cancellation);

    private async Task<IReadOnlyList<QuickPickItem>?> ShowQuickPickCoreAsync(
        IReadOnlyList<QuickPickItem> items,
        QuickPickOptions? options,
        bool canPickMany,
        CancellationToken cancellation)
    {
        options ??= new QuickPickOptions();
        int instance = Interlocked.Increment(ref s_nextInstance);

        // Protocol order: the showQuickPick callback must reach AwA.Code before its quickPickItems event.
        var pending = await runtime.Connection.SendCallbackAsync("showQuickPick", writer =>
        {
            writer.WriteNumber("instance", instance);
            writer.WriteStartObject("options");
            WriteNullable(writer, "title", options.Title);
            WriteNullable(writer, "placeHolder", options.PlaceHolder);
            writer.WriteNull("prompt");
            writer.WriteBoolean("matchOnDescription", options.MatchOnDescription);
            writer.WriteBoolean("matchOnDetail", options.MatchOnDetail);
            writer.WriteBoolean("ignoreFocusLost", options.IgnoreFocusLost);
            writer.WriteBoolean("canPickMany", canPickMany);
            writer.WriteEndObject();
        }, CancellationToken.None);

        await runtime.Connection.SendEventAsync("quickPickItems", writer =>
        {
            writer.WriteNumber("instance", instance);
            writer.WriteStartArray("items");
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                writer.WriteStartObject();
                writer.WriteNumber("handle", i);
                writer.WriteString("label", item.Label);
                WriteNullable(writer, "description", item.Description);
                WriteNullable(writer, "detail", item.Detail);
                writer.WriteBoolean("picked", item.Picked);
                writer.WriteBoolean("alwaysShow", item.AlwaysShow);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        });

        using var registration = cancellation.Register(() =>
            _ = runtime.Connection.SendEventAsync("quickPickCancelled", w => w.WriteNumber("instance", instance)));

        var result = await pending;
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("accepted", out var accepted) || accepted.ValueKind != JsonValueKind.True)
        {
            return null;
        }

        var chosen = new List<QuickPickItem>();
        if (canPickMany && result.TryGetProperty("selectedHandles", out var many) && many.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in many.EnumerateArray())
            {
                if (h.ValueKind == JsonValueKind.Number && h.GetInt32() is var i && i >= 0 && i < items.Count)
                    chosen.Add(items[i]);
            }
            return chosen;
        }
        if (result.TryGetProperty("selectedHandle", out var handle) &&
            handle.ValueKind == JsonValueKind.Number &&
            handle.GetInt32() is var index && index >= 0 && index < items.Count)
        {
            chosen.Add(items[index]);
        }
        return canPickMany || chosen.Count > 0 ? chosen : null;
    }

    /// <summary>Shows an input box; returns the entered text or <see langword="null"/> when cancelled.</summary>
    public async Task<string?> ShowInputBoxAsync(InputBoxOptions? options = null, CancellationToken cancellation = default)
    {
        options ??= new InputBoxOptions();
        int instance = Interlocked.Increment(ref s_nextInstance);
        if (options.ValidateInput is { } validator)
            runtime.RegisterInputValidator(instance, validator);
        try
        {
            return await ShowInputBoxCoreAsync(instance, options, cancellation);
        }
        finally
        {
            runtime.UnregisterInputValidator(instance);
        }
    }

    private async Task<string?> ShowInputBoxCoreAsync(int instance, InputBoxOptions options, CancellationToken cancellation)
    {
        var pending = await runtime.Connection.SendCallbackAsync("showInputBox", writer =>
        {
            writer.WriteNumber("instance", instance);
            writer.WriteStartObject("options");
            WriteNullable(writer, "title", options.Title);
            WriteNullable(writer, "value", options.Value);
            WriteNullable(writer, "prompt", options.Prompt);
            WriteNullable(writer, "placeHolder", options.PlaceHolder);
            writer.WriteBoolean("password", options.Password);
            writer.WriteBoolean("ignoreFocusOut", options.IgnoreFocusOut);
            writer.WriteBoolean("hasValidator", options.ValidateInput is not null);
            writer.WriteEndObject();
        }, CancellationToken.None);

        using var registration = cancellation.Register(() =>
            _ = runtime.Connection.SendEventAsync("inputBoxCancelled", w => w.WriteNumber("instance", instance)));

        var result = await pending;
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("accepted", out var accepted) || accepted.ValueKind != JsonValueKind.True)
        {
            return null;
        }
        return result.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "";
    }

    /// <summary>
    /// Creates a tree view for a view declared in <c>contributes.views</c> (declare <c>onView:&lt;id&gt;</c> to activate
    /// lazily when the view is shown).
    /// </summary>
    public TreeView<T> CreateTreeView<T>(string viewId, TreeDataProvider<T> provider, TreeViewOptions? options = null) where T : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewId);
        ArgumentNullException.ThrowIfNull(provider);
        var view = new TreeView<T>(runtime, viewId, provider, options ?? new TreeViewOptions());
        runtime.RegisterTreeView(viewId, view);
        view.Announce();
        return view;
    }

    /// <summary><c>vscode.window.registerTreeDataProvider</c>: a tree view without a handle to its metadata.</summary>
    public IDisposable RegisterTreeDataProvider<T>(string viewId, TreeDataProvider<T> provider) where T : notnull =>
        CreateTreeView(viewId, provider);

    /// <summary>Creates an editor-area Webview panel (requires Workspace Trust).</summary>
    public WebviewPanel CreateWebviewPanel(string viewType, string title, WebviewPanelOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewType);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var panel = new WebviewPanel(runtime, viewType, title, options ?? new WebviewPanelOptions());
        runtime.RegisterWebview(panel);
        panel.Announce();
        return panel;
    }

    /// <summary>Creates an integrated terminal (shown with <see cref="Terminal.Show"/>).</summary>
    public Terminal CreateTerminal(TerminalOptions? options = null) => new(runtime, options ?? new TerminalOptions());

    public Terminal CreateTerminal(string name, string? shellPath = null, IReadOnlyList<string>? shellArgs = null) =>
        CreateTerminal(new TerminalOptions(name) { ShellPath = shellPath, ShellArgs = shellArgs });

    /// <summary>Creates an imperative quick pick; call <see cref="QuickPick.Show"/> to display it.</summary>
    public QuickPick CreateQuickPick() => new(runtime);

    /// <summary>Creates a status bar item. It stays hidden until <see cref="StatusBarItem.Show"/> is called.</summary>
    public StatusBarItem CreateStatusBarItem(string id, StatusBarAlignment alignment = StatusBarAlignment.Left, double? priority = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new StatusBarItem(runtime, id, alignment, priority);
    }

    /// <summary>Creates an output channel shown in the Output panel.</summary>
    public OutputChannel CreateOutputChannel(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new OutputChannel(runtime, name);
    }

    /// <summary>Runs <paramref name="work"/> while showing progress. The token is cancelled when the user cancels.</summary>
    public async Task<T> WithProgressAsync<T>(
        ProgressOptions options,
        Func<IProgress<ProgressStep>, CancellationToken, Task<T>> work,
        CancellationToken cancellation = default)
    {
        int handle = runtime.NextProgressHandle();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        runtime.RegisterProgress(handle, cts);
        try
        {
            await SendProgressAsync(handle, options, null, null, completed: false);
            var reporter = new ProgressReporter(this, handle, options);
            return await work(reporter, cts.Token);
        }
        finally
        {
            runtime.UnregisterProgress(handle);
            await SendProgressAsync(handle, options, null, null, completed: true);
        }
    }

    public Task WithProgressAsync(
        ProgressOptions options,
        Func<IProgress<ProgressStep>, CancellationToken, Task> work,
        CancellationToken cancellation = default) =>
        WithProgressAsync(options, async (p, ct) =>
        {
            await work(p, ct);
            return true;
        }, cancellation);

    private Task SendProgressAsync(int handle, ProgressOptions options, string? message, double? increment, bool completed) =>
        runtime.Connection.SendEventAsync("ui/progressUpdate", writer =>
        {
            writer.WriteNumber("handle", handle);
            writer.WriteString("title", options.Title);
            WriteNullable(writer, "message", message);
            if (increment is { } inc) writer.WriteNumber("increment", inc);
            else writer.WriteNull("increment");
            writer.WriteString("location", options.Location);
            writer.WriteBoolean("cancellable", options.Cancellable);
            writer.WriteBoolean("completed", completed);
        });

    private sealed class ProgressReporter(ExtensionWindow window, int handle, ProgressOptions options) : IProgress<ProgressStep>
    {
        public void Report(ProgressStep value) =>
            _ = window.SendProgressAsync(handle, options, value.Message, value.Increment, completed: false);
    }

    internal static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }
}

/// <summary>A status bar entry owned by the extension. Property changes are pushed while it is visible.</summary>
public sealed class StatusBarItem : IDisposable
{
    private readonly NativeHostRuntime runtime;
    private bool visible;
    private bool disposed;

    internal StatusBarItem(NativeHostRuntime runtime, string id, StatusBarAlignment alignment, double? priority)
    {
        this.runtime = runtime;
        Id = id;
        Alignment = alignment;
        Priority = priority;
        EntryId = $"{runtime.ExtensionId}.{id}";
        Name = runtime.DisplayName;
    }

    public string Id { get; }
    public StatusBarAlignment Alignment { get; }
    public double? Priority { get; }
    internal string EntryId { get; }

    public string Name { get; set { field = value; Update(); } }
    public string Text { get; set { field = value; Update(); } } = "";
    public string? Tooltip { get; set { field = value; Update(); } }
    public string? Command { get; set { field = value; Update(); } }
    /// <summary>Arguments passed to <see cref="Command"/>.</summary>
    public IReadOnlyList<JsonNode?>? CommandArguments { get; set { field = value; Update(); } }
    /// <summary>Theme color id for the text (e.g. <c>statusBarItem.warningForeground</c>).</summary>
    public string? Color { get; set { field = value; Update(); } }
    /// <summary>Theme color id for the background: <c>statusBarItem.errorBackground</c> or <c>statusBarItem.warningBackground</c>.</summary>
    public string? BackgroundColor { get; set { field = value; Update(); } }

    public void Show()
    {
        if (disposed) return;
        visible = true;
        Update();
    }

    public void Hide()
    {
        if (!visible || disposed) return;
        visible = false;
        _ = runtime.Connection.SendEventAsync("ui/statusBarDispose", w => w.WriteString("entryId", EntryId));
    }

    public void Dispose()
    {
        Hide();
        disposed = true;
    }

    private void Update()
    {
        if (!visible || disposed || runtime is null) return;
        _ = runtime.Connection.SendEventAsync("ui/statusBarSet", writer =>
        {
            writer.WriteString("entryId", EntryId);
            writer.WriteString("id", Id);
            writer.WriteString("name", Name);
            writer.WriteString("text", Text);
            ExtensionWindow.WriteNullable(writer, "tooltip", Tooltip);
            writer.WriteNumber("alignment", (int)Alignment);
            if (Priority is { } p) writer.WriteNumber("priority", p);
            else writer.WriteNull("priority");
            ExtensionWindow.WriteNullable(writer, "commandId", Command);
            ExtensionWindow.WriteNullable(writer, "commandArgumentsJson", CommandArguments is { } args ? ExtensionLanguages.SerializeArguments(args) : null);
            ExtensionWindow.WriteNullable(writer, "color", Color);
            ExtensionWindow.WriteNullable(writer, "backgroundColor", BackgroundColor);
            writer.WriteString("extensionId", runtime.ExtensionId);
        });
    }
}

/// <summary>An output channel owned by the extension.</summary>
public sealed class OutputChannel : IDisposable
{
    private static int s_counter;
    private readonly NativeHostRuntime runtime;
    private bool disposed;

    internal OutputChannel(NativeHostRuntime runtime, string name)
    {
        this.runtime = runtime;
        Name = name;
        ChannelId = $"extension-output-{runtime.ExtensionId}-#{Interlocked.Increment(ref s_counter)}-{name}";
        Send("register", "");
    }

    public string Name { get; }
    internal string ChannelId { get; }

    public void Append(string value) => Send("append", value);

    public void AppendLine(string value) => Send("append", value + "\n");

    public void Clear() => Send("clear", "");

    public void Dispose()
    {
        if (disposed) return;
        Send("dispose", null);
        disposed = true;
    }

    private void Send(string kind, string? content)
    {
        if (disposed) return;
        _ = runtime.Connection.SendEventAsync("ui/outputChannelUpdate", writer =>
        {
            writer.WriteString("channelId", ChannelId);
            writer.WriteString("label", Name);
            writer.WriteString("kind", kind);
            ExtensionWindow.WriteNullable(writer, "content", content);
        });
    }
}
