using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;

namespace AwA.Code.Desktop.Configuration;

/// <summary>
/// Projects S's immutable <see cref="ConfigurationSnapshot"/> and <see cref="ConfigurationChangeEvent"/>
/// into H's <see cref="ExtensionConfigurationSnapshot"/>, <see cref="ExtensionConfigurationChange"/>,
/// and <see cref="ExtensionWorkspaceFolderData"/> wire DTOs.
/// </summary>
internal static class ConfigurationHostProjector
{
    public static ExtensionConfigurationSnapshot ToExtensionHostSnapshot(
        ConfigurationSnapshot snapshot,
        bool isSingleFolderWorkspace = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var init = snapshot.ToHostInitData(mergeSessionIntoPolicy: true);
        var workspaceModel = ProjectModel(init.Workspace);

        var folders = new List<ExtensionFolderConfigurationData>(init.Folders.Count);
        for (int i = 0; i < init.Folders.Count; i++)
        {
            var folderProj = init.Folders[i];
            string? folderName = null;
            for (int j = 0; j < snapshot.WorkspaceFolders.Count; j++)
            {
                if (snapshot.WorkspaceFolders[j].Uri == folderProj.FolderUri)
                {
                    folderName = snapshot.WorkspaceFolders[j].Name;
                    break;
                }
            }

            // In real VS Code 1.150.0 single-root workspaces, <root>/.vscode/settings.json populates BOTH
            // workspace and the single folder model so URIs inside the folder observe both workspaceValue
            // and workspaceFolderValue, while no-URI and outside-folder URIs observe workspaceValue only.
            bool mirrorSingleRootIntoFolder =
                isSingleFolderWorkspace &&
                init.Folders.Count == 1 &&
                folderProj.Model.Keys.Count == 0 &&
                folderProj.Model.Overrides.Count == 0;

            var folderModel = mirrorSingleRootIntoFolder
                ? workspaceModel
                : ProjectModel(folderProj.Model);

            folders.Add(new ExtensionFolderConfigurationData(
                folderProj.FolderUri,
                folderModel,
                folderName));
        }

        var scopes = new Dictionary<string, ExtensionConfigurationScope>(StringComparer.Ordinal);
        foreach (var def in snapshot.Schema.Definitions.Values)
            scopes[def.Key] = MapScope(def.Scope);

        return new ExtensionConfigurationSnapshot(
            UserLocal: ProjectModel(init.UserLocal),
            Workspace: workspaceModel,
            Folders: folders,
            Application: ProjectModel(init.Application),
            Policy: ProjectModel(init.Policy),
            Scopes: scopes,
            Defaults: ProjectModel(init.Defaults));
    }

    public static ExtensionConfigurationChange ToExtensionHostChange(ConfigurationChangeEvent change)
    {
        ArgumentNullException.ThrowIfNull(change);

        var projected = ConfigurationSnapshot.ToHostChangeData(change);
        var overrides = new List<ExtensionConfigurationLanguageChange>(projected.Overrides.Count);
        for (int i = 0; i < projected.Overrides.Count; i++)
        {
            var kv = projected.Overrides[i];
            overrides.Add(new ExtensionConfigurationLanguageChange(kv.Key, kv.Value));
        }

        return new ExtensionConfigurationChange(projected.Keys, overrides);
    }

    public static IReadOnlyList<ExtensionWorkspaceFolderData> ToExtensionWorkspaceFolders(ConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.WorkspaceFolders.Count == 0)
            return [];

        var result = new ExtensionWorkspaceFolderData[snapshot.WorkspaceFolders.Count];
        for (int i = 0; i < snapshot.WorkspaceFolders.Count; i++)
        {
            var f = snapshot.WorkspaceFolders[i];
            result[i] = new ExtensionWorkspaceFolderData(f.Uri, f.Name, i);
        }
        return result;
    }

    private static ExtensionConfigurationModelData ProjectModel(ConfigurationModelProjection projection)
    {
        var values = ExtractFlatValues(projection.Contents, projection.Keys);
        List<ExtensionConfigurationOverride>? overrides = null;
        if (projection.Overrides.Count > 0)
        {
            overrides = new List<ExtensionConfigurationOverride>(projection.Overrides.Count);
            for (int i = 0; i < projection.Overrides.Count; i++)
            {
                var ov = projection.Overrides[i];
                var ovValues = ExtractFlatValues(ov.Contents, ov.Keys);
                if (ovValues.Count > 0 && ov.Identifiers.Count > 0)
                    overrides.Add(new ExtensionConfigurationOverride(ov.Identifiers, ovValues));
            }
        }

        return new ExtensionConfigurationModelData(values, overrides ?? []);
    }

    private static Dictionary<string, JsonElement> ExtractFlatValues(JsonObject contents, IReadOnlyList<string> keys)
    {
        var dict = new Dictionary<string, JsonElement>(keys.Count, StringComparer.Ordinal);
        for (int i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            if (TryReadDotPath(contents, key, out var node))
            {
                dict[key] = SerializeNodeToElement(node);
            }
        }
        return dict;
    }

    private static bool TryReadDotPath(JsonObject root, string dotPath, out JsonNode? value)
    {
        // Fast path: flat key directly on root object.
        if (root.TryGetPropertyValue(dotPath, out value))
            return true;

        var segments = dotPath.Split('.');
        JsonNode? current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            if (current is not JsonObject obj || !obj.TryGetPropertyValue(segments[i], out current))
            {
                value = null;
                return false;
            }
        }

        value = current;
        return true;
    }

    private static JsonElement SerializeNodeToElement(JsonNode? node)
    {
        if (node is null)
        {
            using var nullDoc = JsonDocument.Parse("null");
            return nullDoc.RootElement.Clone();
        }

        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static ExtensionConfigurationScope MapScope(ConfigurationScopeKind scope) => scope switch
    {
        ConfigurationScopeKind.Application => ExtensionConfigurationScope.Application,
        ConfigurationScopeKind.Machine => ExtensionConfigurationScope.Machine,
        ConfigurationScopeKind.Window => ExtensionConfigurationScope.Window,
        ConfigurationScopeKind.Resource => ExtensionConfigurationScope.Resource,
        ConfigurationScopeKind.LanguageOverridable => ExtensionConfigurationScope.LanguageOverridable,
        ConfigurationScopeKind.MachineOverridable => ExtensionConfigurationScope.MachineOverridable,
        _ => ExtensionConfigurationScope.Window,
    };
}
