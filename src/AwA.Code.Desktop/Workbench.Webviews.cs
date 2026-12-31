using System.Text.Json;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Commands;
using AwAUI;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal sealed partial class ExtensionRuntime
{
    internal async Task ResolveWebviewAsync(string handle, ResolvedExtensionViewDescriptor descriptor, CancellationToken ct)
    {
        var snapshot = manager.GetSnapshot();
        if (!GetTrustedActivatableNodeExtensions(snapshot).Any(e =>
            StringComparer.OrdinalIgnoreCase.Equals(e.ExtensionId, descriptor.ExtensionId) &&
            e.Manifest.Views.Any(v => v.Kind == ExtensionViewKind.Webview && v.Id == descriptor.ViewId)))
            throw new InvalidOperationException(owner.L("webview.extensionUnavailable"));
        var host = await EnsureHostStartedAsync(snapshot, ct).ConfigureAwait(false);
        await SyncWorkbenchStateAsync(host, ct).ConfigureAwait(false);
        await host.Client.SendWebviewActionAsync(handle, "resolve", writer =>
        {
            writer.WriteString("viewType", descriptor.ViewId);
            writer.WriteString("title", descriptor.Title);
        }, ct).ConfigureAwait(false);
    }
}

public sealed partial class Workbench
{
    // Extension keys are scoped to a host generation and cannot replace built-in trust/focus keys.
    private readonly Dictionary<string, (long Generation, ContextValue Value)> extensionContext = new(StringComparer.Ordinal);
    private readonly State<long> extensionContextRevision = new(0L);

    // Contributed `when` clauses come from installed manifests; the cap only guards against churn across reinstalls.
    private readonly Dictionary<string, WhenExpression> viewWhenCache = new(StringComparer.Ordinal);

    // Callers share one lazily captured snapshot per pass. Capturing copies every config key and checks the
    // active file's read-only state, so doing it once per clause made sidebar renders O(views × context).
    private bool ViewMatchesOnUi(string? expression, ref ContextKeySnapshot? context)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;
        _ = extensionContextRevision.Value;
        var result = GetCachedWhenOnUi(expression).Evaluate(context ??= CommandService.CaptureContextSnapshotOnUi());
        return !result.HasErrors && result.IsMatch;
    }

    private WhenExpression GetCachedWhenOnUi(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return WhenExpression.Always;
        if (!viewWhenCache.TryGetValue(expression, out var when))
        {
            if (viewWhenCache.Count >= 1024) viewWhenCache.Clear();
            viewWhenCache[expression] = when = WhenExpression.Parse(expression);
        }
        return when;
    }

    internal bool SetExtensionContextOnUi(long generation, IReadOnlyList<JsonElement> args)
    {
        if (args.Count < 2 || args[0].ValueKind != JsonValueKind.String || args[0].GetString() is not { Length: > 0 } key)
            return false;
        var value = args[1];
        ContextValue context = value.ValueKind switch
        {
            JsonValueKind.String => new ContextValue(value.GetString()),
            JsonValueKind.True or JsonValueKind.False => new ContextValue(value.GetBoolean()),
            JsonValueKind.Number when value.TryGetDouble(out double number) && double.IsFinite(number) => new ContextValue(number),
            JsonValueKind.Array => ContextValue.FromCollection(ExtractContextCollection(value)),
            JsonValueKind.Object => ContextValue.FromCollection(ExtractContextObjectKeys(value)),
            _ => ContextValue.Unset,
        };
        if (context.IsSet) extensionContext[key] = (generation, context);
        else extensionContext.Remove(key);
        extensionContextRevision.Value = extensionContextRevision.Peek() + 1;
        return true;

        static IEnumerable<string> ExtractContextCollection(JsonElement array)
        {
            var items = new List<string>(array.GetArrayLength());
            foreach (var elem in array.EnumerateArray())
            {
                switch (elem.ValueKind)
                {
                    case JsonValueKind.String when elem.GetString() is { } s:
                        items.Add(s);
                        break;
                    case JsonValueKind.True:
                        items.Add("true");
                        break;
                    case JsonValueKind.False:
                        items.Add("false");
                        break;
                    case JsonValueKind.Number:
                        items.Add(elem.GetRawText());
                        break;
                }
            }
            return items;
        }

        static IEnumerable<string> ExtractContextObjectKeys(JsonElement obj)
        {
            var keys = new List<string>();
            foreach (var prop in obj.EnumerateObject())
            {
                bool truthy = prop.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.String => !string.IsNullOrEmpty(prop.Value.GetString()),
                    JsonValueKind.Number => prop.Value.TryGetDouble(out var n) && n != 0 && double.IsFinite(n),
                    JsonValueKind.Array => prop.Value.GetArrayLength() > 0,
                    JsonValueKind.Object => true,
                    _ => false,
                };
                if (truthy)
                    keys.Add(prop.Name);
            }
            return keys;
        }
    }

    private bool FocusExtensionViewOnUi(string id)
    {
        foreach (var location in new[] { "secondarySidebar", "activitybar" })
        {
            foreach (var container in GetContributedContainersOnUi(location))
            {
                if (!GetContributedViewsForContainerOnUi(container.Id).Any(v => v.ViewId == id)) continue;
                SetExtensionViewExpandedOnUi(id, true);
                if (location == "secondarySidebar")
                {
                    SelectSecondarySideBarViewOnUi(SecondarySideBarView.Extensions);
                    SetSecondarySideBarVisibleOnUi(true);
                }
                else if (ActiveCustomActivityContainerId != container.Id)
                    OpenCustomActivityContainerOnUi(container.Id);
                return true;
            }
        }
        return false;
    }

    private readonly Dictionary<string, ExtensionWebview> webviews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SidebarWebview> sidebarRequests = new(StringComparer.Ordinal);
    internal IReadOnlyList<ExtensionWebview> OpenWebviewsForTests => [.. webviews.Values];

    internal void ApplyWebviewChangeOnUi(ExtensionHostClient client, JsonElement change)
    {
        if (ExtensionWebview.String(change, "handle") is not { } handle || !Guid.TryParse(handle, out _) ||
            ExtensionWebview.String(change, "action") is not { } action) return;
        bool preserveFocus = ExtensionWebview.Flag(change, "preserveFocus");
        if (action == "custom" && (!client.IsChatStageBProbe || ExtensionWebview.String(change, "resource") is not { Length: > 0 })) return;
        if (action is "create" or "view" or "custom")
        {
            if (webviews.ContainsKey(handle)) return;
            var title = ExtensionWebview.String(change, "title") ?? ExtensionWebview.String(change, "viewType") ?? "Webview";
            var created = new ExtensionWebview(client, handle, title, key => L(key), () => DismissTransientPopupMenusOnUi(restoreFocus: false));
            if (!IsWorkspaceTrusted || (action == "view" && !sidebarRequests.ContainsKey(handle)))
            {
                created.Dispose();
                return;
            }
            webviews.Add(handle, created);
            created.Apply(action, change);
            if (action == "view")
            {
                sidebarRequests[handle].Attach(created);
                return;
            }
            // Code OSS EditorGroupColumn is zero-based, whereas ResolveTargetGroup takes a VS Code ViewColumn.
            int? column = change.TryGetProperty("viewColumn", out var vc) && vc.TryGetInt32(out int value)
                ? value >= 0 ? value + 1 : value : null;
            var group = ResolveTargetGroup(column);
            var path = Path.Combine(Path.GetTempPath(), "awacode-webviews", handle);
            created.Tab = AttachNonTextPreviewSessionOnUi(path, created, group, openAsPreview: false, preserveFocus);
            return;
        }
        if (!webviews.TryGetValue(handle, out var view) || view.Generation != client.Generation) return;
        switch (action)
        {
            case "dispose": CloseWebviewOnUi(view); break;
            case "reveal" when view.Tab is { } tab: FocusOrSelectTab(tab, tab.Group, preserveFocus); break;
            case "reveal" when sidebarRequests.TryGetValue(handle, out var sidebar): FocusExtensionViewOnUi(sidebar.ViewId); break;
            default: view.Apply(action, change); break;
        }
    }

    private Node WebviewEditorOnUi(ExtensionWebview view, EditorTab tab, EditorTab? active, int position)
    {
        view.SetVisibility(tab == active, tab == current.Value, position);
        return new WebviewPane(this, view) { Key = view.Handle };
    }

    internal void ResetWebviewsOnUi(long generation)
    {
        ResetChatStageBOnUi(generation);
        foreach (var group in groups.Peek())
            if (group.LockedByExtensionHost == generation) group.LockedByExtensionHost = null;
        foreach (var tab in tabs.Peek())
            if (GetExtensionDiff(tab)?.Generation == generation) CloseTab(tab, discard: true);
        foreach (var key in extensionContext.Where(x => x.Value.Generation == generation).Select(x => x.Key).ToArray())
            extensionContext.Remove(key);
        extensionContextRevision.Value = extensionContextRevision.Peek() + 1;
        foreach (var view in webviews.Values.Where(v => v.Generation == generation).ToArray())
            CloseWebviewOnUi(view);
    }

    private void CloseWebviewOnUi(ExtensionWebview view)
    {
        if (view.Tab is { } tab && !tab.Session.IsDisposed) CloseTab(tab, discard: true);
        else ReleaseWebviewOnUi(view);
    }

    private void ReleaseWebviewOnUi(ExtensionWebview view)
    {
        if (view.Tab is { } tab && tab.Group.LockedByExtensionHost == view.Generation &&
            !webviews.Values.Any(other => other != view && other.Tab?.Group == tab.Group))
            tab.Group.LockedByExtensionHost = null;
        webviews.Remove(view.Handle);
        if (sidebarRequests.Remove(view.Handle, out var sidebar)) sidebar.Detach();
        view.Dispose();
    }

    internal sealed partial class SidebarWebview(Workbench owner, ResolvedExtensionViewDescriptor descriptor) : Component
    {
        private readonly State<ExtensionWebview?> currentView = new((ExtensionWebview?)null);
        private readonly State<string> status = new(owner.L("webview.loading"));
        private readonly string handle = Guid.NewGuid().ToString("D");
        private readonly CancellationTokenSource lifetime = new();
        internal string ViewId { get; } = descriptor.ViewId;

        protected override bool CanAdoptProps(Component other) => other is SidebarWebview v && v.ViewId == ViewId;
        protected override void AdoptProps(Component other) { }
        protected override void OnMount()
        {
            owner.sidebarRequests.Add(handle, this);
            _ = ResolveAsync(lifetime.Token);
        }

        private async Task ResolveAsync(CancellationToken ct)
        {
            try
            {
                if (!owner.IsWorkspaceTrusted) throw new InvalidOperationException(owner.L("webview.trustWorkspaceFirst"));
                await owner.extensions.ResolveWebviewAsync(handle, descriptor, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                owner.Post(() => { if (!ct.IsCancellationRequested) status.Value = ex.Message; });
            }
        }

        internal void Attach(ExtensionWebview view)
        {
            currentView.Value = view;
            view.SetVisibility(true, false, 0);
        }

        internal void Detach()
        {
            currentView.Value = null;
            status.Value = owner.L("webview.closed");
        }

        protected override void OnUnmount()
        {
            lifetime.Cancel();
            lifetime.Dispose();
            owner.sidebarRequests.Remove(handle);
            if (currentView.Peek() is { } view) owner.ReleaseWebviewOnUi(view);
        }

        protected override Node Build() => currentView.Value is { } view
            ? new WebviewPane(owner, view) { Key = handle }
            : new Text(status.Value);
    }
}
