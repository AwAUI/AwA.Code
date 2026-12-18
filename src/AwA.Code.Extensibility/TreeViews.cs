using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

/// <summary>Same values as <c>vscode.TreeItemCollapsibleState</c>.</summary>
public enum TreeItemCollapsibleState
{
    None = 0,
    Collapsed = 1,
    Expanded = 2,
}

/// <summary>How an element is rendered in a tree view (<c>vscode.TreeItem</c> subset).</summary>
public sealed record TreeItem(string Label)
{
    /// <summary>Stable identity; keeps expansion state across refreshes. Defaults to the element's position.</summary>
    public string? Id { get; init; }
    public string? Description { get; init; }
    public string? Tooltip { get; init; }
    public TreeItemCollapsibleState CollapsibleState { get; init; }
    /// <summary>Matched by <c>viewItem == …</c> in <c>contributes.menus</c> when clauses.</summary>
    public string? ContextValue { get; init; }
    /// <summary>Codicon id, e.g. <c>file</c> or <c>symbol-class</c>.</summary>
    public string? IconId { get; init; }
    /// <summary>Executed when the item is clicked.</summary>
    public Command? Command { get; init; }
    public Uri? ResourceUri { get; init; }
}

/// <summary>Supplies the elements of a tree view. Methods run on the extension thread.</summary>
public abstract class TreeDataProvider<T> where T : notnull
{
    public abstract Task<IReadOnlyList<T>> GetRootsAsync(CancellationToken cancellation);

    public abstract Task<IReadOnlyList<T>> GetChildrenAsync(T element, CancellationToken cancellation);

    public abstract TreeItem GetTreeItem(T element);
}

public sealed record TreeViewOptions
{
    public bool ShowCollapseAll { get; init; }
    public bool CanSelectMany { get; init; }
}

/// <summary>Request side of a tree view, independent of its element type.</summary>
internal interface ITreeViewEndpoint
{
    Task<JsonObjectWriter> GetChildrenAsync(string? parentHandle, CancellationToken cancellation);
}

/// <summary>
/// A tree view contributed in <c>contributes.views</c> and backed by a <see cref="TreeDataProvider{T}"/>.
/// Dispose to remove it.
/// </summary>
public sealed class TreeView<T> : IDisposable, ITreeViewEndpoint where T : notnull
{
    private readonly NativeHostRuntime runtime;
    private readonly TreeDataProvider<T> provider;
    private readonly TreeViewOptions options;
    private readonly Dictionary<string, T> elementsByHandle = new(StringComparer.Ordinal);
    private readonly Dictionary<T, string> handlesByElement = new();
    private bool disposed;

    internal TreeView(NativeHostRuntime runtime, string viewId, TreeDataProvider<T> provider, TreeViewOptions options)
    {
        this.runtime = runtime;
        this.provider = provider;
        this.options = options;
        ViewId = viewId;
    }

    /// <summary>Sent once the view id is reserved in the runtime (a duplicate must not touch the existing view).</summary>
    internal void Announce() => SendRegistration("ui/treeViewRegister");

    public string ViewId { get; }

    public string? Title { get; set { field = value; SendRegistration("ui/treeViewMetadata"); } }
    public string? Description { get; set { field = value; SendRegistration("ui/treeViewMetadata"); } }
    /// <summary>Shown instead of the tree (e.g. "No solution loaded").</summary>
    public string? Message { get; set { field = value; SendRegistration("ui/treeViewMetadata"); } }
    public int? BadgeValue { get; set { field = value; SendRegistration("ui/treeViewMetadata"); } }
    public string? BadgeTooltip { get; set { field = value; SendRegistration("ui/treeViewMetadata"); } }

    /// <summary>Re-queries the whole tree (the <c>onDidChangeTreeData(undefined)</c> equivalent).</summary>
    public void Refresh() => SendRefresh([]);

    /// <summary>Re-queries <paramref name="element"/> and its children.</summary>
    public void Refresh(T element)
    {
        string? handle;
        lock (elementsByHandle)
            handlesByElement.TryGetValue(element, out handle);
        SendRefresh(handle is null ? [] : [handle]);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        runtime.UnregisterTreeView(ViewId, this);
        _ = runtime.Connection.SendEventAsync("ui/treeViewDispose", w => w.WriteString("treeViewId", ViewId));
    }

    async Task<JsonObjectWriter> ITreeViewEndpoint.GetChildrenAsync(string? parentHandle, CancellationToken cancellation)
    {
        IReadOnlyList<T> children;
        if (parentHandle is null)
        {
            lock (elementsByHandle)
            {
                // A root query starts a new generation of handles; deterministic handles keep expansion state.
                elementsByHandle.Clear();
                handlesByElement.Clear();
            }
            children = await provider.GetRootsAsync(cancellation).ConfigureAwait(true) ?? [];
        }
        else
        {
            T? parent;
            bool known;
            lock (elementsByHandle)
                known = elementsByHandle.TryGetValue(parentHandle, out parent);
            children = known ? await provider.GetChildrenAsync(parent!, cancellation).ConfigureAwait(true) ?? [] : [];
        }

        var rows = new List<(string Handle, TreeItem Item)>(children.Count);
        lock (elementsByHandle)
        {
            for (int i = 0; i < children.Count; i++)
            {
                var element = children[i];
                var item = provider.GetTreeItem(element);
                string handle = item.Id is { Length: > 0 } id ? "id:" + id : $"{parentHandle}/{i}:{item.Label}";
                elementsByHandle[handle] = element;
                handlesByElement[element] = handle;
                rows.Add((handle, item));
            }
        }

        return w =>
        {
            w.WriteStartArray("items");
            foreach (var (handle, item) in rows)
            {
                w.WriteStartObject();
                w.WriteString("handle", handle);
                ExtensionWindow.WriteNullable(w, "parentHandle", parentHandle);
                w.WriteString("label", item.Label);
                ExtensionWindow.WriteNullable(w, "description", item.Description);
                ExtensionWindow.WriteNullable(w, "tooltip", item.Tooltip);
                w.WriteNumber("collapsibleState", (int)item.CollapsibleState);
                ExtensionWindow.WriteNullable(w, "contextValue", item.ContextValue);
                ExtensionWindow.WriteNullable(w, "iconId", item.IconId);
                ExtensionWindow.WriteNullable(w, "commandId", item.Command?.Id);
                ExtensionWindow.WriteNullable(w, "commandTitle", item.Command?.Title);
                ExtensionWindow.WriteNullable(w, "commandArgumentsJson",
                    item.Command?.Arguments is { Count: > 0 } args ? ExtensionLanguages.SerializeArguments(args) : null);
                ExtensionWindow.WriteNullable(w, "resourceUri", item.ResourceUri?.AbsoluteUri);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        };
    }

    private void SendRefresh(string[] handles)
    {
        if (disposed)
            return;
        _ = runtime.Connection.SendEventAsync("ui/treeViewRefresh", w =>
        {
            w.WriteString("treeViewId", ViewId);
            w.WriteStartArray("itemHandles");
            foreach (var h in handles) w.WriteStringValue(h);
            w.WriteEndArray();
        });
    }

    private void SendRegistration(string eventName)
    {
        if (disposed)
            return;
        string? title = Title, description = Description, message = Message, badgeTooltip = BadgeTooltip;
        int? badge = BadgeValue;
        _ = runtime.Connection.SendEventAsync(eventName, w =>
        {
            w.WriteString("treeViewId", ViewId);
            w.WriteBoolean("showCollapseAll", options.ShowCollapseAll);
            w.WriteBoolean("canSelectMany", options.CanSelectMany);
            ExtensionWindow.WriteNullable(w, "title", title);
            ExtensionWindow.WriteNullable(w, "description", description);
            ExtensionWindow.WriteNullable(w, "message", message);
            if (badge is { } b) w.WriteNumber("badgeValue", b);
            else w.WriteNull("badgeValue");
            ExtensionWindow.WriteNullable(w, "badgeTooltip", badgeTooltip);
        });
    }
}
