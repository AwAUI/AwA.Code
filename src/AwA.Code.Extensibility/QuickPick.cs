using System.Text.Json;

namespace AwA.Code.Extensibility;

/// <summary>Request side of a quick input session (<c>quickInputDid*</c> notifications from AwA.Code).</summary>
internal interface IQuickInputEndpoint
{
    void OnDidChangeValue(string value);
    void OnDidAccept();
    void OnDidChangeActive(IReadOnlyList<int> handles);
    void OnDidChangeSelection(IReadOnlyList<int> handles);
    void OnDidHide();
}

/// <summary>
/// Imperative quick pick (<c>vscode.window.createQuickPick</c>): items, busy state and value can change while it is
/// shown. Property changes made in one extension-thread turn are coalesced into a single UI update.
/// Use it from the extension thread (commands, providers and events already run there).
/// </summary>
public sealed class QuickPick : IDisposable, IQuickInputEndpoint
{
    private static int s_nextSessionId;
    private readonly NativeHostRuntime runtime;
    private long updateSequence;
    private bool visible;
    private bool updateScheduled;
    private bool disposed;
    // Properties set since the last update; empty with fullUpdate means "apply the complete state".
    private readonly HashSet<string> changed = new(StringComparer.Ordinal);
    private bool fullUpdate = true;

    internal QuickPick(NativeHostRuntime runtime)
    {
        this.runtime = runtime;
        SessionId = Interlocked.Increment(ref s_nextSessionId);
        runtime.RegisterQuickInput(SessionId, this);
    }

    internal int SessionId { get; }

    public string? Title { get; set { field = value; Changed("title"); } }
    public string? Placeholder { get; set { field = value; Changed("placeholder"); } }
    public int? Step { get; set { field = value; Changed("step"); } }
    public int? TotalSteps { get; set { field = value; Changed("totalSteps"); } }
    public bool Busy { get; set { field = value; Changed("busy"); } }
    public bool Enabled { get; set { field = value; Changed("enabled"); } } = true;
    public bool IgnoreFocusOut { get; set { field = value; Changed("ignoreFocusOut"); } }
    public bool CanSelectMany { get; set { field = value; Changed("canSelectMany"); } }
    public bool MatchOnDescription { get; set { field = value; Changed("matchOnDescription"); } }
    public bool MatchOnDetail { get; set { field = value; Changed("matchOnDetail"); } }
    public bool SortByLabel { get; set { field = value; Changed("sortByLabel"); } } = true;
    public bool KeepScrollPosition { get; set { field = value; Changed("keepScrollPosition"); } }

    /// <summary>The filter text. Setting it updates the UI; typing raises <see cref="DidChangeValue"/>.</summary>
    public string Value { get; set { field = value ?? ""; Changed("value"); } } = "";

    public IReadOnlyList<QuickPickItem> Items
    {
        get;
        set
        {
            // Like VS Code, replacing the items keeps ActiveItems/SelectedItems: a selection the UI reported just
            // before an asynchronous refresh still reaches DidAccept. Entries no longer in Items send no handle.
            field = value ?? [];
            Changed("items");
        }
    } = [];

    public IReadOnlyList<QuickPickItem> ActiveItems { get; set { field = value ?? []; Changed("activeItems"); } } = [];
    public IReadOnlyList<QuickPickItem> SelectedItems { get; set { field = value ?? []; Changed("selectedItems"); } } = [];

    public event Action<string>? DidChangeValue;
    public event Action? DidAccept;
    public event Action<IReadOnlyList<QuickPickItem>>? DidChangeActive;
    public event Action<IReadOnlyList<QuickPickItem>>? DidChangeSelection;
    /// <summary>Raised when the quick pick closes (accepted, escaped, focus lost or <see cref="Hide"/>).</summary>
    public event Action? DidHide;

    public void Show()
    {
        if (disposed || visible)
            return;
        visible = true;
        fullUpdate = true;
        Flush();
    }

    public void Hide()
    {
        if (disposed || !visible)
            return;
        visible = false;
        changed.Add("visible");
        Flush();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        visible = false;
        runtime.UnregisterQuickInput(SessionId);
        _ = Observe(runtime.Connection.InvokeCallbackAsync("disposeQuickInput", w => w.WriteNumber("sessionId", SessionId), CancellationToken.None));
    }

    private void Changed(string property)
    {
        if (disposed || silent)
            return;
        changed.Add(property);
        if (!visible || updateScheduled)
            return;
        updateScheduled = true;
        // Coalesce every property set in the current turn into one createOrUpdateQuickInput.
        if (SynchronizationContext.Current is { } context)
            context.Post(static s => ((QuickPick)s!).Flush(), this);
        else
            ThreadPool.QueueUserWorkItem(static s => s.Flush(), this, preferLocal: false);
    }

    private void Flush()
    {
        updateScheduled = false;
        if (disposed)
            return;

        long sequence = ++updateSequence;
        string[] changedProperties = fullUpdate ? [] : [.. changed];
        fullUpdate = false;
        changed.Clear();
        var items = Items;
        var active = Handles(ActiveItems);
        var selected = Handles(SelectedItems);
        string value = Value;
        string? title = Title, placeholder = Placeholder;
        int? step = Step, totalSteps = TotalSteps;
        bool isVisible = visible, busy = Busy, enabled = Enabled, ignoreFocusOut = IgnoreFocusOut, canSelectMany = CanSelectMany;
        bool matchOnDescription = MatchOnDescription, matchOnDetail = MatchOnDetail, sortByLabel = SortByLabel, keepScroll = KeepScrollPosition;

        _ = Observe(runtime.Connection.InvokeCallbackAsync("createOrUpdateQuickInput", w =>
        {
            w.WriteStartObject("state");
            w.WriteNumber("sessionId", SessionId);
            w.WriteString("kind", "quickPick");
            w.WriteNumber("updateSequence", sequence);
            w.WriteBoolean("visible", isVisible);
            w.WriteBoolean("enabled", enabled);
            w.WriteBoolean("busy", busy);
            w.WriteBoolean("ignoreFocusOut", ignoreFocusOut);
            ExtensionWindow.WriteNullable(w, "title", title);
            if (step is { } s) w.WriteNumber("step", s); else w.WriteNull("step");
            if (totalSteps is { } t) w.WriteNumber("totalSteps", t); else w.WriteNull("totalSteps");
            w.WriteString("value", value);
            ExtensionWindow.WriteNullable(w, "placeholder", placeholder);
            w.WriteNull("prompt");
            w.WriteBoolean("password", false);
            w.WriteBoolean("canSelectMany", canSelectMany);
            w.WriteBoolean("matchOnDescription", matchOnDescription);
            w.WriteBoolean("matchOnDetail", matchOnDetail);
            w.WriteBoolean("sortByLabel", sortByLabel);
            w.WriteBoolean("keepScrollPosition", keepScroll);
            w.WriteStartArray("buttons");
            w.WriteEndArray();
            w.WriteStartArray("items");
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                w.WriteStartObject();
                w.WriteNumber("handle", i);
                w.WriteString("label", item.Label);
                ExtensionWindow.WriteNullable(w, "description", item.Description);
                ExtensionWindow.WriteNullable(w, "detail", item.Detail);
                w.WriteBoolean("picked", item.Picked);
                w.WriteBoolean("alwaysShow", item.AlwaysShow);
                w.WriteBoolean("isSeparator", false);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            WriteInts(w, "activeItemHandles", active);
            WriteInts(w, "selectedItemHandles", selected);
            w.WriteEndObject();
            // Empty: AwA.Code applies the complete state (first show); otherwise only the listed properties.
            w.WriteStartArray("changedProperties");
            foreach (var property in changedProperties) w.WriteStringValue(property);
            w.WriteEndArray();
        }, CancellationToken.None));
    }

    private int[] Handles(IReadOnlyList<QuickPickItem> subset)
    {
        if (subset.Count == 0)
            return [];
        var handles = new List<int>(subset.Count);
        foreach (var item in subset)
        {
            for (int i = 0; i < Items.Count; i++)
            {
                if (ReferenceEquals(Items[i], item))
                {
                    handles.Add(i);
                    break;
                }
            }
        }
        return [.. handles];
    }

    private IReadOnlyList<QuickPickItem> ItemsFor(IReadOnlyList<int> handles)
    {
        var list = new List<QuickPickItem>(handles.Count);
        foreach (var h in handles)
        {
            if (h >= 0 && h < Items.Count)
                list.Add(Items[h]);
        }
        return list;
    }

    private static void WriteInts(Utf8JsonWriter w, string name, int[] values)
    {
        w.WriteStartArray(name);
        foreach (var v in values) w.WriteNumberValue(v);
        w.WriteEndArray();
    }

    private static async Task Observe(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ExtensionProtocolException or IOException)
        {
            // Connection closing or the UI went away: the session is gone either way.
        }
    }

    // ---------------------------------------------------------------- notifications (extension thread)
    // UI-originated changes update the backing fields without echoing an update back.

    void IQuickInputEndpoint.OnDidChangeValue(string value)
    {
        if (disposed) return;
        SetSilently(() => Value = value);
        Raise(DidChangeValue, value);
    }

    void IQuickInputEndpoint.OnDidAccept()
    {
        if (disposed) return;
        Raise(DidAccept);
    }

    void IQuickInputEndpoint.OnDidChangeActive(IReadOnlyList<int> handles)
    {
        if (disposed) return;
        var items = ItemsFor(handles);
        SetSilently(() => ActiveItems = items);
        Raise(DidChangeActive, items);
    }

    void IQuickInputEndpoint.OnDidChangeSelection(IReadOnlyList<int> handles)
    {
        if (disposed) return;
        var items = ItemsFor(handles);
        SetSilently(() => SelectedItems = items);
        Raise(DidChangeSelection, items);
    }

    void IQuickInputEndpoint.OnDidHide()
    {
        if (disposed) return;
        visible = false;
        Raise(DidHide);
    }

    private bool silent;

    private void SetSilently(Action set)
    {
        silent = true; // The UI already has this value; don't echo it back.
        try { set(); }
        finally { silent = false; }
    }

    private static void Raise(Action? handler)
    {
        try { handler?.Invoke(); }
        catch (Exception ex) { HostConnection.Log($"QuickPick handler failed: {ex}"); }
    }

    private static void Raise<TArg>(Action<TArg>? handler, TArg arg)
    {
        try { handler?.Invoke(arg); }
        catch (Exception ex) { HostConnection.Log($"QuickPick handler failed: {ex}"); }
    }
}
