using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

// Extension schemes (e.g. _claude_vscode_fs_right) aren't necessarily valid System.Uri schemes.
internal sealed record ExtensionDiffSide(string Uri, string Scheme, string Text);
internal sealed record ExtensionDiff(long Generation, string Label, ExtensionDiffSide Original, ExtensionDiffSide Modified);

public sealed partial class Workbench
{
    internal sealed record ExtensionTab(string Id, string Label, bool Active, bool Pinned, bool Preview,
        bool Dirty, string? Uri, string? ViewType, string? Original, string? Modified, string? CustomResource = null);
    internal sealed record ExtensionGroup(int Id, bool Active, List<ExtensionTab> Tabs);

    private ExtensionDiff? GetExtensionDiff(EditorTab tab) =>
        TryGetNonTextTabPayloadOnUi(tab, out var payload) ? payload.Value as ExtensionDiff : null;

    internal List<ExtensionGroup> CaptureExtensionTabs()
    {
        var all = groups.Peek();
        var active = current.Peek()?.Group ?? all.FirstOrDefault();
        List<ExtensionGroup> result = [with(capacity: all.Length)];
        foreach (var group in all)
        {
            List<ExtensionTab> items = [];
            foreach (var tab in tabs.Peek())
            {
                if (tab.Group != group || tab.Session.IsDisposed) continue;
                var value = TryGetNonTextTabPayloadOnUi(tab, out var payload) ? payload.Value : null;
                var web = value as ExtensionWebview;
                var diff = value as ExtensionDiff;
                items.Add(new(tab.EditorId, web?.Title.Peek() ?? diff?.Label ?? tab.Document.Name,
                    group.Selected.Peek() == tab, IsTabPinnedOnUi(tab), IsTabPreviewOnUi(tab), tab.Dirty.Peek(),
                    value is null || diff is not null ? tab.Session.CanonicalUri.AbsoluteUri : null, web?.ViewType, diff?.Original.Uri, diff?.Modified.Uri, web?.CustomResource));
            }
            result.Add(new(group.Id, group == active, items));
        }
        return result;
    }

    internal static void WriteExtensionTabs(Utf8JsonWriter writer, List<ExtensionGroup> model)
    {
        foreach (var group in model)
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", group.Id);
            writer.WriteBoolean("active", group.Active);
            writer.WriteStartArray("tabs");
            foreach (var tab in group.Tabs)
            {
                writer.WriteStartObject();
                writer.WriteString("id", tab.Id);
                writer.WriteString("label", tab.Label);
                writer.WriteBoolean("active", tab.Active);
                writer.WriteBoolean("pinned", tab.Pinned);
                writer.WriteBoolean("preview", tab.Preview);
                writer.WriteBoolean("dirty", tab.Dirty);
                writer.WriteString("uri", tab.Uri);
                writer.WriteString("viewType", tab.ViewType);
                writer.WriteString("customResource", tab.CustomResource);
                writer.WriteString("original", tab.Original);
                writer.WriteString("modified", tab.Modified);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }

    private async Task<ExtensionDiffSide> ReadDiffSideAsync(JsonElement side, CancellationToken ct)
    {
        var uri = side.GetProperty("uri").GetString()!;
        var scheme = side.GetProperty("scheme").GetString()!;
        if (scheme != "file") return new(uri, scheme, side.GetProperty("text").GetString()!);
        var local = new Uri(uri, UriKind.Absolute);
        if (!local.IsFile || local.IsUnc) throw new InvalidDataException("Expected a local document");
        var buffered = await InvokeOnUiAsync(() => tabs.Peek().FirstOrDefault(t => !t.Session.IsDisposed &&
            !TryGetNonTextTabPayloadOnUi(t, out _) && t.Session.CanonicalUri == local)?.Document.Text, ct).ConfigureAwait(false);
        if (buffered is null && new FileInfo(local.LocalPath) is { Exists: true, Length: > MaxExtensionDiffSideBytes })
            throw new InvalidDataException("The file is too large to compare.");
        var text = buffered ?? await File.ReadAllTextAsync(local.LocalPath, ct).ConfigureAwait(false);
        return new(uri, scheme, text);
    }

    // Both sides stay resident in the tab payload and the diff editor; match the working-tree diff cap.
    private const long MaxExtensionDiffSideBytes = MaxWorkingTreeDiffBytes;

    internal async Task<ExtensionWorkbenchCommandResult> ExecuteExtensionTabCommandAsync(
        ExtensionWorkbenchCommandRequest request, Func<bool> valid, CancellationToken ct)
    {
        var args = request.Arguments;
        ExtensionDiff? diff = null;
        if (request.Command == "vscode.diff")
        {
            if (args.Count < 2) return ExtensionWorkbenchCommandResult.Unhandled("Missing diff resources");
            var left = await ReadDiffSideAsync(args[0], ct).ConfigureAwait(false);
            var right = await ReadDiffSideAsync(args[1], ct).ConfigureAwait(false);
            var title = args.Count > 2 && args[2].ValueKind == JsonValueKind.String ? args[2].GetString() : null;
            diff = new(request.Generation, title ?? Path.GetFileName(right.Uri), left, right);
        }
        return await InvokeOnUiAsync(() =>
        {
            if (!valid()) return ExtensionWorkbenchCommandResult.Unhandled("Stale extension host generation");
            if (diff is not null)
            {
                int? column = null;
                bool preserve = false;
                if (args.Count > 3 && args[3].ValueKind == JsonValueKind.Array && args[3].GetArrayLength() > 0)
                {
                    var options = args[3];
                    if (options[0].ValueKind == JsonValueKind.Number && options[0].TryGetInt32(out int n)) column = n >= 0 ? n + 1 : n;
                    preserve = options.GetArrayLength() > 1 && options[1].ValueKind == JsonValueKind.Object && ExtensionWebview.Flag(options[1], "preserveFocus");
                }
                var group = ResolveTargetGroup(column);
                var path = Path.Combine(Path.GetTempPath(), "awacode-diffs", Guid.NewGuid().ToString("D"));
                AttachNonTextPreviewSessionOnUi(path, diff, group, openAsPreview: false, preserveFocus: preserve);
            }
            else if (request.Command == "awacode.closeExtensionTabs")
            {
                var ids = args[0].EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
                var targets = tabs.Peek().Where(t => ids.Contains(t.EditorId)).ToArray();
                if (targets.Length != ids.Count || targets.Any(t => t.Document.Dirty))
                    return ExtensionWorkbenchCommandResult.Unhandled("Missing or dirty tab");
                foreach (var tab in targets) CloseTab(tab);
            }
            else
            {
                var group = current.Peek()?.Group ?? groups.Peek()[0];
                group.LockedByExtensionHost = request.Command == "workbench.action.lockEditorGroup" ? request.Generation : null;
            }
            return ExtensionWorkbenchCommandResult.Ok();
        }, ct).ConfigureAwait(false);
    }

    private Node BuildExtensionDiffOnUi(EditorTab tab, ExtensionDiff diff)
    {
        _ = extensionContextRevision.Value;
        var context = CommandService.CaptureContextSnapshotOnUi(tab);
        var commands = GetTrustedAvailableCommands(extensionCatalog.Value);
        NodeList header = [new Text(diff.Label) { Class = "wb-truncate", Style = "flex:1;" }];
        foreach (var menu in GetTrustedAvailableMenus(extensionCatalog.Value).Where(m => m.MenuId == "editor/title" &&
                     m.GroupName == "navigation" && m.CommandId is not null).OrderBy(m => m.GroupOrder))
        {
            if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch) continue;
            var command = commands.FirstOrDefault(x => x.CommandId == menu.CommandId && x.ExtensionId == menu.ExtensionId);
            if (command is null) continue;
            var label = command.ShortTitle ?? command.Title;
            var button = ActionButton(label, "wb-button", () =>
            {
                if (GetExtensionDiff(tab) != diff) return;
                Activate(tab);
                DispatchUiCommand(command.CommandId, CommandOrigin.Toolbar, CaptureTabTarget(tab));
            }, new Text(label));
            button.Style = "padding:0 8px;height:24px;";
            button.Attributes["data-command"] = command.CommandId;
            header.Add(button);
        }
        _ = DiffNavRevisionState.Value;
        bool extSideBySide = EffectiveDiffRenderSideBySideOnUi;
        var isLightTheme = BuiltInColorThemeCatalog.ResolveDescriptor(ResolvedActiveColorThemeIdOnUi).IsLight;
        var overviewWidth = CurrentDiffOverviewRulerWidthPx;
        var extHunks = AwA.Code.Core.Git.GitHunkPatchBuilder.ComputeHunks(diff.Original.Text, diff.Modified.Text);
        var extHunkCount = extHunks.Count;
        var pane = new Div
        {
            Key = diff,
            Style = "height:100%;width:100%;min-height:0;display:flex;flex-direction:column;",
            Children = [
                new Div { Class = "wb-section", Style = "height:34px;gap:6px;padding:0 8px;", Children = header },
                new Div
                {
                    Key = ("ext-diff-body", diff),
                    Style = "display:flex;flex-direction:row;flex:1;min-height:0;min-width:0;width:100%;overflow:hidden;",
                    Children =
                    [
                        new DiffEditor
                        {
                            Key = diff, OriginalText = diff.Original.Text, ModifiedText = diff.Modified.Text,
                            LanguageId = EditorTab.LanguageFor(diff.Modified.Uri), IsReadOnly = true,
                            RenderSideBySide = extSideBySide,
                            IgnoreTrimWhitespace = EffectiveDiffIgnoreTrimWhitespaceOnUi,
                            OnReady = RegisterActiveDiffEditorOnUi,
                            InlineStyle = "flex:1;min-width:0;min-height:0;height:100%;border-width:0;border-radius:0",
                        },
                        new DiffOverviewRuler
                        {
                            Key = ("ext-diff-overview", diff),
                            OriginalText = diff.Original.Text,
                            ModifiedText = diff.Modified.Text,
                            PrecomputedHunks = extHunks,
                            ActiveHunkIndex = extHunkCount > 0 ? Math.Clamp(diffActiveHunkIndex.Peek(), 0, extHunkCount - 1) : -1,
                            WidthPx = overviewWidth,
                            IsLightTheme = isLightTheme,
                            RenderSideBySide = extSideBySide,
                            OnSelectHunk = idx => JumpToDiffOverviewHunkOnUi(idx, extHunkCount),
                            OnNavigate = (target, diffBody) => JumpToDiffOverviewTargetOnUi(target, extHunkCount, diffBody),
                        },
                    ],
                },
            ],
        };
        pane.Attributes["data-slot"] = "extension-diff-view";
        return pane;
    }
}
