using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.Layout;

/// <summary>
/// Versioned JSON serializer and defensive corruption-repair loader for <see cref="EditorGridState"/>.
/// </summary>
public static class LayoutTreeSerializer
{
    public const int CurrentSchemaVersion = 1;
    private const int JsonParseMaxDepth = 256;

    public static string Serialize(EditorGridState state, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(state);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
            writer.WriteNumber("revision", state.Revision);
            writer.WriteString("activeGroupId", state.ActiveGroupId);
            if (state.MaximizedGroupId is not null)
                writer.WriteString("maximizedGroupId", state.MaximizedGroupId);
            else
                writer.WriteNull("maximizedGroupId");

            writer.WritePropertyName("tree");
            WriteNode(writer, state.Root);

            writer.WritePropertyName("groups");
            writer.WriteStartArray();
            var leafOrder = state.GetLeafGroupIds();
            var writtenGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var groupId in leafOrder)
            {
                if (state.Groups.TryGetValue(groupId, out var group) && writtenGroups.Add(groupId))
                    WriteGroup(writer, group);
            }
            foreach (var (groupId, group) in state.Groups)
            {
                if (writtenGroups.Add(groupId))
                    WriteGroup(writer, group);
            }
            writer.WriteEndArray();

            writer.WritePropertyName("views");
            writer.WriteStartArray();
            foreach (var view in state.Views.Values.OrderBy(static v => v.ViewId, StringComparer.Ordinal))
            {
                WriteView(writer, view);
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static bool TryDeserialize(
        string? json,
        out EditorGridState state,
        out IReadOnlyList<string> warnings,
        int maxDepth = LayoutTreePlanner.DefaultMaxDepth)
    {
        if (maxDepth < 1)
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "MaxDepth must be at least 1.");

        var warningList = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            warningList.Add("Layout JSON is empty; fell back to single empty editor group.");
            state = EditorGridState.CreateInitial();
            warnings = warningList;
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = JsonParseMaxDepth,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException ex)
        {
            warningList.Add($"Layout JSON parse error ({ex.GetType().Name}); fell back to single empty editor group.");
            state = EditorGridState.CreateInitial();
            warnings = warningList;
            return false;
        }

        using (doc)
        {
            var rootElem = doc.RootElement;
            if (rootElem.ValueKind != JsonValueKind.Object)
            {
                warningList.Add("Layout JSON root must be an object; fell back to single empty editor group.");
                state = EditorGridState.CreateInitial();
                warnings = warningList;
                return false;
            }

            if (!rootElem.TryGetProperty("schemaVersion", out var versionProp) ||
                versionProp.ValueKind != JsonValueKind.Number ||
                !versionProp.TryGetInt32(out int schemaVersion))
            {
                warningList.Add("Missing or invalid 'schemaVersion'; fell back to single empty editor group.");
                state = EditorGridState.CreateInitial();
                warnings = warningList;
                return false;
            }

            if (schemaVersion != CurrentSchemaVersion)
            {
                warningList.Add($"Unsupported layout schemaVersion {schemaVersion} (expected {CurrentSchemaVersion}); fell back to single empty editor group.");
                state = EditorGridState.CreateInitial();
                warnings = warningList;
                return false;
            }

            long revision = 0;
            if (rootElem.TryGetProperty("revision", out var revProp) &&
                revProp.ValueKind == JsonValueKind.Number &&
                revProp.TryGetInt64(out long parsedRev))
            {
                if (parsedRev < 0)
                {
                    warningList.Add($"Negative revision {parsedRev} clamped to 0.");
                    revision = 0;
                }
                else
                {
                    revision = parsedRev;
                }
            }
            else
            {
                warningList.Add("Missing or invalid 'revision'; defaulted to 0.");
            }

            string? rawActiveGroupId = ReadOptionalString(rootElem, "activeGroupId");
            string? rawMaximizedGroupId = ReadOptionalString(rootElem, "maximizedGroupId");

            var parsedViews = ParseViews(rootElem, warningList);
            var parsedGroups = ParseGroups(rootElem, warningList);

            var usedSplitIds = new HashSet<string>(StringComparer.Ordinal);
            var usedGroupIds = new HashSet<string>(StringComparer.Ordinal);
            var foldTargets = new Dictionary<string, string>(StringComparer.Ordinal);

            LayoutNode? treeRoot = null;
            if (rootElem.TryGetProperty("tree", out var treeElem))
            {
                treeRoot = ParseNode(
                    treeElem,
                    depth: 1,
                    maxDepth,
                    usedSplitIds,
                    usedGroupIds,
                    foldTargets,
                    warningList);
            }
            else
            {
                warningList.Add("Missing 'tree' property in layout JSON.");
            }

            bool fellBackCompletely = false;
            if (treeRoot is null)
            {
                if (parsedViews.Count == 0)
                {
                    warningList.Add("Layout tree is completely corrupted and contains no recoverable views; fell back to single empty editor group.");
                    state = EditorGridState.CreateInitial();
                    warnings = warningList;
                    return false;
                }

                string salvagedGroupId = parsedGroups.Keys.FirstOrDefault() ?? EditorGridState.DefaultInitialGroupId;
                treeRoot = new LeafLayoutNode(salvagedGroupId);
                usedGroupIds.Clear();
                usedGroupIds.Add(salvagedGroupId);
                foreach (var oldGroupId in parsedGroups.Keys)
                {
                    if (!string.Equals(oldGroupId, salvagedGroupId, StringComparison.Ordinal))
                        foldTargets[oldGroupId] = salvagedGroupId;
                }

                warningList.Add($"Layout tree was corrupted; salvaged {parsedViews.Count} view(s) into single group '{salvagedGroupId}'.");
                fellBackCompletely = false;
            }

            state = ReconcileAndRepair(
                revision,
                treeRoot,
                rawActiveGroupId,
                rawMaximizedGroupId,
                parsedGroups,
                parsedViews,
                foldTargets,
                warningList);

            warnings = warningList;
            return !fellBackCompletely;
        }
    }

    private static void WriteNode(Utf8JsonWriter writer, LayoutNode node)
    {
        writer.WriteStartObject();
        switch (node)
        {
            case LeafLayoutNode leaf:
                writer.WriteString("group", leaf.GroupId);
                break;

            case SplitLayoutNode split:
                writer.WriteString("split", split.SplitId);
                writer.WriteString("axis", split.Axis == SplitAxis.Horizontal ? "x" : "y");
                writer.WriteNumber("firstShare", split.FirstShare);
                writer.WritePropertyName("first");
                WriteNode(writer, split.First);
                writer.WritePropertyName("second");
                WriteNode(writer, split.Second);
                break;
        }
        writer.WriteEndObject();
    }

    private static void WriteGroup(Utf8JsonWriter writer, EditorGroupRecord group)
    {
        writer.WriteStartObject();
        writer.WriteString("groupId", group.GroupId);

        writer.WritePropertyName("orderedViewIds");
        writer.WriteStartArray();
        foreach (var id in group.OrderedViewIds)
            writer.WriteStringValue(id);
        writer.WriteEndArray();

        if (group.SelectedViewId is not null)
            writer.WriteString("selectedViewId", group.SelectedViewId);
        else
            writer.WriteNull("selectedViewId");

        if (group.PreviewViewId is not null)
            writer.WriteString("previewViewId", group.PreviewViewId);
        else
            writer.WriteNull("previewViewId");

        writer.WritePropertyName("mruViewIds");
        writer.WriteStartArray();
        foreach (var id in group.MruViewIds)
            writer.WriteStringValue(id);
        writer.WriteEndArray();

        writer.WriteEndObject();
    }

    private static void WriteView(Utf8JsonWriter writer, EditorViewRecord view)
    {
        writer.WriteStartObject();
        writer.WriteString("viewId", view.ViewId);
        writer.WriteBoolean("isPinned", view.IsPinned);

        writer.WritePropertyName("input");
        writer.WriteStartObject();
        writer.WriteString("kind", view.Input.Kind switch
        {
            EditorInputKind.Text => "text",
            EditorInputKind.Diff => "diff",
            EditorInputKind.Custom => "custom",
            _ => "text",
        });
        WriteNullableString(writer, "documentId", view.Input.DocumentId);
        WriteNullableString(writer, "resourceUri", view.Input.ResourceUri);
        WriteNullableString(writer, "originalResourceUri", view.Input.OriginalResourceUri);
        WriteNullableString(writer, "customTypeId", view.Input.CustomTypeId);
        writer.WriteBoolean("isSplittable", view.Input.IsSplittable);
        writer.WriteEndObject();

        if (view.ViewState is not null)
        {
            writer.WritePropertyName("viewState");
            writer.WriteStartObject();
            writer.WriteNumber("lineNumber", view.ViewState.LineNumber);
            writer.WriteNumber("column", view.ViewState.Column);
            if (view.ViewState.TopLineNumber.HasValue)
                writer.WriteNumber("topLineNumber", view.ViewState.TopLineNumber.Value);
            else
                writer.WriteNull("topLineNumber");
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("viewState");
        }

        writer.WriteEndObject();
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
        else
            writer.WriteNull(name);
    }

    private static Dictionary<string, EditorViewRecord> ParseViews(JsonElement root, List<string> warnings)
    {
        var result = new Dictionary<string, EditorViewRecord>(StringComparer.Ordinal);
        if (!root.TryGetProperty("views", out var viewsElem))
            return result;

        if (viewsElem.ValueKind != JsonValueKind.Array)
        {
            warnings.Add("'views' must be an array; ignored invalid value.");
            return result;
        }

        int index = 0;
        foreach (var item in viewsElem.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"Skipped malformed view entry #{index}.");
                continue;
            }

            var viewId = ReadOptionalString(item, "viewId");
            if (string.IsNullOrWhiteSpace(viewId))
            {
                warnings.Add($"Skipped view entry #{index} with missing viewId.");
                continue;
            }

            if (result.ContainsKey(viewId))
            {
                warnings.Add($"Skipped duplicate viewId '{viewId}'.");
                continue;
            }

            if (!item.TryGetProperty("input", out var inputElem) || inputElem.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"Skipped view '{viewId}' with missing or invalid input.");
                continue;
            }

            var kindRaw = ReadOptionalString(inputElem, "kind");
            if (!TryParseInputKind(kindRaw, out var kind))
            {
                warnings.Add($"Skipped view '{viewId}' with unsupported input kind '{kindRaw}'.");
                continue;
            }

            bool isSplittable = true;
            if (inputElem.TryGetProperty("isSplittable", out var splitProp) &&
                splitProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                isSplittable = splitProp.GetBoolean();
            }

            var input = new EditorInputRef(
                Kind: kind,
                DocumentId: ReadOptionalString(inputElem, "documentId"),
                ResourceUri: ReadOptionalString(inputElem, "resourceUri"),
                OriginalResourceUri: ReadOptionalString(inputElem, "originalResourceUri"),
                CustomTypeId: ReadOptionalString(inputElem, "customTypeId"))
            {
                IsSplittable = isSplittable,
            };

            if (!input.HasIdentity)
            {
                warnings.Add($"Skipped view '{viewId}' because its input has no valid identity.");
                continue;
            }

            bool isPinned = true;
            if (item.TryGetProperty("isPinned", out var pinProp) &&
                pinProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                isPinned = pinProp.GetBoolean();
            }

            EditorViewSnapshot? viewState = null;
            if (item.TryGetProperty("viewState", out var vsProp) && vsProp.ValueKind == JsonValueKind.Object)
            {
                int line = ReadIntOrDefault(vsProp, "lineNumber", 1);
                int col = ReadIntOrDefault(vsProp, "column", 1);
                int? top = ReadOptionalInt(vsProp, "topLineNumber");

                if (line < 1 || col < 1 || (top.HasValue && top.Value < 1))
                {
                    warnings.Add($"Sanitized out-of-range viewState coordinates on view '{viewId}'.");
                    line = Math.Max(1, line);
                    col = Math.Max(1, col);
                    if (top.HasValue)
                        top = Math.Max(1, top.Value);
                }

                viewState = new EditorViewSnapshot(line, col, top);
            }

            result[viewId] = new EditorViewRecord(viewId, input, isPinned, viewState);
        }

        return result;
    }

    private sealed class MutableParsedGroup
    {
        public required string GroupId { get; init; }
        public List<string> OrderedViewIds { get; } = [];
        public string? SelectedViewId { get; set; }
        public string? PreviewViewId { get; set; }
        public List<string> MruViewIds { get; } = [];
    }

    private static Dictionary<string, MutableParsedGroup> ParseGroups(JsonElement root, List<string> warnings)
    {
        var result = new Dictionary<string, MutableParsedGroup>(StringComparer.Ordinal);
        if (!root.TryGetProperty("groups", out var groupsElem))
            return result;

        if (groupsElem.ValueKind != JsonValueKind.Array)
        {
            warnings.Add("'groups' must be an array; ignored invalid value.");
            return result;
        }

        int index = 0;
        foreach (var item in groupsElem.EnumerateArray())
        {
            index++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"Skipped malformed group entry #{index}.");
                continue;
            }

            var groupId = ReadOptionalString(item, "groupId");
            if (string.IsNullOrWhiteSpace(groupId))
            {
                warnings.Add($"Skipped group entry #{index} with missing groupId.");
                continue;
            }

            if (result.ContainsKey(groupId))
            {
                warnings.Add($"Skipped duplicate group record '{groupId}'.");
                continue;
            }

            var group = new MutableParsedGroup
            {
                GroupId = groupId,
                SelectedViewId = ReadOptionalString(item, "selectedViewId"),
                PreviewViewId = ReadOptionalString(item, "previewViewId"),
            };

            ReadStringArray(item, "orderedViewIds", group.OrderedViewIds);
            ReadStringArray(item, "mruViewIds", group.MruViewIds);
            result[groupId] = group;
        }

        return result;
    }

    private static LayoutNode? ParseNode(
        JsonElement elem,
        int depth,
        int maxDepth,
        HashSet<string> usedSplitIds,
        HashSet<string> usedGroupIds,
        Dictionary<string, string> foldTargets,
        List<string> warnings)
    {
        if (elem.ValueKind != JsonValueKind.Object)
        {
            warnings.Add($"Invalid tree node kind '{elem.ValueKind}' at depth {depth}.");
            return null;
        }

        bool hasGroup = elem.TryGetProperty("group", out var groupProp);
        bool hasSplit = elem.TryGetProperty("split", out var splitProp);

        if (hasGroup && !hasSplit)
        {
            var groupId = groupProp.ValueKind == JsonValueKind.String ? groupProp.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(groupId))
            {
                warnings.Add($"Leaf node at depth {depth} has missing or blank group ID.");
                return null;
            }

            if (!usedGroupIds.Add(groupId))
            {
                warnings.Add($"Duplicate leaf group '{groupId}' in layout tree; collapsed duplicate branch.");
                return null;
            }

            return new LeafLayoutNode(groupId);
        }

        if (hasSplit)
        {
            // Enforce maximum depth: collapse any split starting at depth >= maxDepth into its nearest valid leaf group.
            if (depth >= maxDepth)
            {
                var nestedGroups = new List<string>();
                CollectRawGroupIds(elem, nestedGroups, maxVisits: 2048);

                string? chosen = null;
                foreach (var gid in nestedGroups)
                {
                    if (usedGroupIds.Add(gid))
                    {
                        chosen = gid;
                        break;
                    }
                }

                if (chosen is null)
                {
                    warnings.Add($"Split branch at depth {depth} exceeded maximum depth {maxDepth} and had no unused leaf group; dropped branch.");
                    return null;
                }

                foreach (var gid in nestedGroups)
                {
                    if (!string.Equals(gid, chosen, StringComparison.Ordinal))
                        foldTargets[gid] = chosen;
                }

                warnings.Add($"Layout tree exceeded maximum depth {maxDepth}; collapsed over-deep subtree into group '{chosen}'.");
                return new LeafLayoutNode(chosen);
            }

            var splitId = splitProp.ValueKind == JsonValueKind.String ? splitProp.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(splitId))
            {
                splitId = AllocateUniqueSplitId(usedSplitIds);
                warnings.Add($"Split node at depth {depth} had blank split ID; repaired to '{splitId}'.");
            }
            else if (!usedSplitIds.Add(splitId))
            {
                var replacementId = AllocateUniqueSplitId(usedSplitIds);
                warnings.Add($"Duplicate split ID '{splitId}' at depth {depth}; repaired to '{replacementId}'.");
                splitId = replacementId;
            }

            var axisRaw = ReadOptionalString(elem, "axis");
            bool validAxis = TryParseAxis(axisRaw, out var axis);

            double firstShare = 0.5;
            if (!elem.TryGetProperty("firstShare", out var shareProp) ||
                shareProp.ValueKind != JsonValueKind.Number ||
                !shareProp.TryGetDouble(out double parsedShare) ||
                !double.IsFinite(parsedShare) ||
                parsedShare <= 0.0 ||
                parsedShare >= 1.0)
            {
                warnings.Add($"Split '{splitId}' has invalid firstShare; reset to 0.5.");
                firstShare = 0.5;
            }
            else
            {
                firstShare = parsedShare;
            }

            var firstRawGroups = new List<string>();
            var secondRawGroups = new List<string>();
            LayoutNode? firstNode = null;
            LayoutNode? secondNode = null;

            if (elem.TryGetProperty("first", out var firstElem))
            {
                CollectRawGroupIds(firstElem, firstRawGroups, maxVisits: 2048);
                firstNode = ParseNode(firstElem, depth + 1, maxDepth, usedSplitIds, usedGroupIds, foldTargets, warnings);
            }
            else
            {
                warnings.Add($"Split '{splitId}' is missing 'first' child.");
            }

            if (elem.TryGetProperty("second", out var secondElem))
            {
                CollectRawGroupIds(secondElem, secondRawGroups, maxVisits: 2048);
                secondNode = ParseNode(secondElem, depth + 1, maxDepth, usedSplitIds, usedGroupIds, foldTargets, warnings);
            }
            else
            {
                warnings.Add($"Split '{splitId}' is missing 'second' child.");
            }

            if (!validAxis)
            {
                warnings.Add($"Split '{splitId}' has invalid axis '{axisRaw}'; collapsed branch into nearest valid group.");
                if (firstNode is not null)
                {
                    var target = firstNode.GetFirstLeafGroupId();
                    if (secondNode is not null)
                    {
                        var discardedLeaves = new List<string>();
                        secondNode.CollectLeafGroupIds(discardedLeaves);
                        foreach (var g in discardedLeaves)
                            foldTargets[g] = target;
                    }
                    foreach (var g in secondRawGroups)
                        if (!string.Equals(g, target, StringComparison.Ordinal))
                            foldTargets[g] = target;
                    return firstNode;
                }
                if (secondNode is not null)
                {
                    var target = secondNode.GetFirstLeafGroupId();
                    foreach (var g in firstRawGroups)
                        if (!string.Equals(g, target, StringComparison.Ordinal))
                            foldTargets[g] = target;
                    return secondNode;
                }
                return null;
            }

            if (firstNode is not null && secondNode is not null)
                return new SplitLayoutNode(splitId, axis, firstShare, firstNode, secondNode);

            if (firstNode is not null)
            {
                var nearest = firstNode.GetFirstLeafGroupId();
                foreach (var g in secondRawGroups)
                {
                    if (!string.Equals(g, nearest, StringComparison.Ordinal) && !usedGroupIds.Contains(g))
                        foldTargets[g] = nearest;
                }
                warnings.Add($"Split '{splitId}' had an invalid second branch; collapsed into nearest valid group '{nearest}'.");
                return firstNode;
            }

            if (secondNode is not null)
            {
                var nearest = secondNode.GetFirstLeafGroupId();
                foreach (var g in firstRawGroups)
                {
                    if (!string.Equals(g, nearest, StringComparison.Ordinal) && !usedGroupIds.Contains(g))
                        foldTargets[g] = nearest;
                }
                warnings.Add($"Split '{splitId}' had an invalid first branch; collapsed into nearest valid group '{nearest}'.");
                return secondNode;
            }

            warnings.Add($"Split '{splitId}' had no valid children; dropped branch.");
            return null;
        }

        warnings.Add($"Tree node at depth {depth} has neither 'group' nor 'split'.");
        return null;
    }

    private static EditorGridState ReconcileAndRepair(
        long revision,
        LayoutNode root,
        string? rawActiveGroupId,
        string? rawMaximizedGroupId,
        Dictionary<string, MutableParsedGroup> parsedGroups,
        Dictionary<string, EditorViewRecord> parsedViews,
        Dictionary<string, string> foldTargets,
        List<string> warnings)
    {
        var leafGroupIds = new List<string>();
        root.CollectLeafGroupIds(leafGroupIds);
        var leafSet = new HashSet<string>(leafGroupIds, StringComparer.Ordinal);

        var workingGroups = new Dictionary<string, MutableParsedGroup>(StringComparer.Ordinal);
        foreach (var leafId in leafGroupIds)
        {
            if (parsedGroups.TryGetValue(leafId, out var existing))
            {
                workingGroups[leafId] = existing;
            }
            else
            {
                warnings.Add($"Leaf '{leafId}' had no matching entry in 'groups'; created empty group record.");
                workingGroups[leafId] = new MutableParsedGroup { GroupId = leafId };
            }
        }

        string defaultFallbackGroupId = rawActiveGroupId is not null && leafSet.Contains(rawActiveGroupId)
            ? rawActiveGroupId
            : leafGroupIds[0];

        // Fold views from groups that were collapsed or absent from the tree into their nearest surviving leaf group.
        foreach (var (groupId, group) in parsedGroups)
        {
            if (leafSet.Contains(groupId))
                continue;

            var destinationId = ResolveFoldTarget(groupId, foldTargets, leafSet, defaultFallbackGroupId);
            var destination = workingGroups[destinationId];
            if (group.OrderedViewIds.Count > 0)
            {
                destination.OrderedViewIds.AddRange(group.OrderedViewIds);
                warnings.Add($"Folded {group.OrderedViewIds.Count} view(s) from unreferenced/collapsed group '{groupId}' into group '{destinationId}'.");
            }
            else
            {
                warnings.Add($"Dropped empty unreferenced group '{groupId}'.");
            }
        }

        // Enforce view ownership uniqueness, remove dangling references, and enforce same-group Text deduplication.
        var assignedViewIds = new HashSet<string>(StringComparer.Ordinal);
        var survivingViews = ImmutableDictionary.CreateBuilder<string, EditorViewRecord>(StringComparer.Ordinal);
        foreach (var pair in parsedViews)
            survivingViews[pair.Key] = pair.Value;

        var groupTextInputs = new Dictionary<string, Dictionary<EditorInputRef, string>>(StringComparer.Ordinal);

        foreach (var leafId in leafGroupIds)
        {
            var group = workingGroups[leafId];
            var textMap = new Dictionary<EditorInputRef, string>();
            groupTextInputs[leafId] = textMap;

            var cleanedOrdered = new List<string>(group.OrderedViewIds.Count);
            foreach (var vid in group.OrderedViewIds)
            {
                if (!survivingViews.TryGetValue(vid, out var view))
                {
                    warnings.Add($"Removed dangling view reference '{vid}' from group '{leafId}'.");
                    continue;
                }

                if (!assignedViewIds.Add(vid))
                {
                    warnings.Add($"Removed duplicate view ownership '{vid}' from group '{leafId}'.");
                    continue;
                }

                if (view.Input.Kind == EditorInputKind.Text)
                {
                    if (textMap.TryGetValue(view.Input, out var keptViewId))
                    {
                        // Keep first occurrence; promote to pinned if duplicate was pinned.
                        if (view.IsPinned && survivingViews.TryGetValue(keptViewId, out var keptView) && !keptView.IsPinned)
                            survivingViews[keptViewId] = keptView with { IsPinned = true };

                        survivingViews.Remove(vid);
                        warnings.Add($"Deduplicated text view '{vid}' in group '{leafId}' (kept '{keptViewId}').");
                        continue;
                    }
                    textMap[view.Input] = vid;
                }

                cleanedOrdered.Add(vid);
            }

            group.OrderedViewIds.Clear();
            group.OrderedViewIds.AddRange(cleanedOrdered);
        }

        // Fold any orphan views present in "views" but not referenced by any group.
        var orphanViewIds = survivingViews.Keys
            .Where(vid => !assignedViewIds.Contains(vid))
            .OrderBy(static vid => vid, StringComparer.Ordinal)
            .ToList();

        if (orphanViewIds.Count > 0)
        {
            var dest = workingGroups[defaultFallbackGroupId];
            var destTextMap = groupTextInputs[defaultFallbackGroupId];
            foreach (var vid in orphanViewIds)
            {
                var view = survivingViews[vid];
                if (view.Input.Kind == EditorInputKind.Text && destTextMap.ContainsKey(view.Input))
                {
                    survivingViews.Remove(vid);
                    warnings.Add($"Dropped duplicate orphan text view '{vid}'.");
                    continue;
                }

                dest.OrderedViewIds.Add(vid);
                assignedViewIds.Add(vid);
                if (view.Input.Kind == EditorInputKind.Text)
                    destTextMap[view.Input] = vid;
                warnings.Add($"Assigned unreferenced view '{vid}' to group '{defaultFallbackGroupId}'.");
            }
        }

        // Collapse empty non-root groups so the "only sole root leaf may be empty" invariant always holds.
        var currentRoot = root;
        while (workingGroups.Count > 1)
        {
            string? emptyGroupId = null;
            var currentLeaves = new List<string>();
            currentRoot.CollectLeafGroupIds(currentLeaves);
            foreach (var gid in currentLeaves)
            {
                if (workingGroups[gid].OrderedViewIds.Count == 0)
                {
                    emptyGroupId = gid;
                    break;
                }
            }

            if (emptyGroupId is null)
                break;

            if (LayoutTreePlanner.CollapseLeaf(currentRoot, emptyGroupId, out var collapsed, out _) && collapsed is not null)
            {
                currentRoot = collapsed;
                workingGroups.Remove(emptyGroupId);
                warnings.Add($"Collapsed empty non-root group '{emptyGroupId}'.");
            }
            else
            {
                break;
            }
        }

        // Build final immutable groups & normalize selection/preview/MRU invariants.
        var finalGroups = ImmutableDictionary.CreateBuilder<string, EditorGroupRecord>(StringComparer.Ordinal);
        foreach (var (gid, group) in workingGroups)
        {
            var ordered = group.OrderedViewIds.ToImmutableArray();
            if (ordered.Length == 0)
            {
                finalGroups[gid] = new EditorGroupRecord(
                    gid,
                    ImmutableArray<string>.Empty,
                    SelectedViewId: null,
                    PreviewViewId: null,
                    MruViewIds: ImmutableArray<string>.Empty);
                continue;
            }

            string? previewId = group.PreviewViewId;
            if (previewId is not null)
            {
                if (!ordered.Contains(previewId, StringComparer.Ordinal))
                {
                    warnings.Add($"Cleared invalid previewViewId '{previewId}' in group '{gid}'.");
                    previewId = null;
                }
                else if (survivingViews.TryGetValue(previewId, out var pv) && pv.IsPinned)
                {
                    warnings.Add($"Cleared previewViewId '{previewId}' in group '{gid}' because view is pinned.");
                    previewId = null;
                }
            }

            // Ensure at most one unpinned preview view per group matching PreviewViewId.
            foreach (var vid in ordered)
            {
                if (!survivingViews.TryGetValue(vid, out var v) || v.IsPinned)
                    continue;
                if (previewId is null)
                {
                    previewId = vid;
                }
                else if (!string.Equals(previewId, vid, StringComparison.Ordinal))
                {
                    survivingViews[vid] = v with { IsPinned = true };
                    warnings.Add($"Pinned extra unpinned view '{vid}' in group '{gid}'.");
                }
            }

            var filteredMru = group.MruViewIds
                .Where(id => ordered.Contains(id, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            string? selectedId = group.SelectedViewId;
            if (selectedId is null || !ordered.Contains(selectedId, StringComparer.Ordinal))
            {
                if (selectedId is not null)
                    warnings.Add($"Repaired invalid selectedViewId '{selectedId}' in group '{gid}'.");
                selectedId = filteredMru.Count > 0 ? filteredMru[0] : ordered[0];
            }

            var finalMru = LayoutTreePlanner.MoveToFrontOfMru(filteredMru, selectedId, ordered);

            finalGroups[gid] = new EditorGroupRecord(
                GroupId: gid,
                OrderedViewIds: ordered,
                SelectedViewId: selectedId,
                PreviewViewId: previewId,
                MruViewIds: finalMru);
        }

        // Remove any view that did not end up in a surviving group.
        var finalAssigned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in finalGroups.Values)
            foreach (var vid in g.OrderedViewIds)
                finalAssigned.Add(vid);

        foreach (var vid in survivingViews.Keys.ToList())
        {
            if (!finalAssigned.Contains(vid))
                survivingViews.Remove(vid);
        }

        string activeGroupId = rawActiveGroupId is not null && finalGroups.ContainsKey(rawActiveGroupId)
            ? rawActiveGroupId
            : currentRoot.GetFirstLeafGroupId();
        if (rawActiveGroupId is not null && !string.Equals(activeGroupId, rawActiveGroupId, StringComparison.Ordinal))
            warnings.Add($"Repaired dangling activeGroupId '{rawActiveGroupId}' to '{activeGroupId}'.");

        string? maximizedGroupId = rawMaximizedGroupId;
        if (maximizedGroupId is not null && !finalGroups.ContainsKey(maximizedGroupId))
        {
            warnings.Add($"Cleared dangling maximizedGroupId '{maximizedGroupId}'.");
            maximizedGroupId = null;
        }

        return new EditorGridState(
            Revision: revision,
            Root: currentRoot,
            ActiveGroupId: activeGroupId,
            MaximizedGroupId: maximizedGroupId,
            Groups: finalGroups.ToImmutable(),
            Views: survivingViews.ToImmutable());
    }

    private static string ResolveFoldTarget(
        string groupId,
        Dictionary<string, string> foldTargets,
        HashSet<string> survivingLeaves,
        string fallbackGroupId)
    {
        var current = groupId;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (foldTargets.TryGetValue(current, out var next) && visited.Add(current))
        {
            if (survivingLeaves.Contains(next))
                return next;
            current = next;
        }
        return fallbackGroupId;
    }

    private static void CollectRawGroupIds(JsonElement elem, List<string> target, int maxVisits)
    {
        var stack = new Stack<JsonElement>();
        stack.Push(elem);
        int visits = 0;

        while (stack.Count > 0 && visits < maxVisits)
        {
            visits++;
            var current = stack.Pop();
            if (current.ValueKind != JsonValueKind.Object)
                continue;

            if (current.TryGetProperty("group", out var gProp) && gProp.ValueKind == JsonValueKind.String)
            {
                var gid = gProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(gid))
                    target.Add(gid);
                continue;
            }

            if (current.TryGetProperty("second", out var secondProp))
                stack.Push(secondProp);
            if (current.TryGetProperty("first", out var firstProp))
                stack.Push(firstProp);
        }
    }

    private static string AllocateUniqueSplitId(HashSet<string> usedSplitIds)
    {
        int i = 1;
        while (true)
        {
            var candidate = $"s{i}";
            if (usedSplitIds.Add(candidate))
                return candidate;
            i++;
        }
    }

    private static bool TryParseAxis(string? raw, out SplitAxis axis)
    {
        if (string.Equals(raw, "x", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "horizontal", StringComparison.OrdinalIgnoreCase))
        {
            axis = SplitAxis.Horizontal;
            return true;
        }
        if (string.Equals(raw, "y", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "vertical", StringComparison.OrdinalIgnoreCase))
        {
            axis = SplitAxis.Vertical;
            return true;
        }

        axis = SplitAxis.Horizontal;
        return false;
    }

    private static bool TryParseInputKind(string? raw, out EditorInputKind kind)
    {
        if (string.Equals(raw, "text", StringComparison.OrdinalIgnoreCase))
        {
            kind = EditorInputKind.Text;
            return true;
        }
        if (string.Equals(raw, "diff", StringComparison.OrdinalIgnoreCase))
        {
            kind = EditorInputKind.Diff;
            return true;
        }
        if (string.Equals(raw, "custom", StringComparison.OrdinalIgnoreCase))
        {
            kind = EditorInputKind.Custom;
            return true;
        }

        kind = EditorInputKind.Text;
        return false;
    }

    private static string? ReadOptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        return prop.GetString();
    }

    private static int ReadIntOrDefault(JsonElement obj, string name, int fallback)
    {
        if (obj.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out int val))
        {
            return val;
        }
        return fallback;
    }

    private static int? ReadOptionalInt(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out int val))
        {
            return val;
        }
        return null;
    }

    private static void ReadStringArray(JsonElement obj, string name, List<string> target)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var value = item.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    target.Add(value);
            }
        }
    }
}
