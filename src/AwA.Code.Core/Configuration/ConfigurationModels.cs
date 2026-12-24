using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Configuration;

public enum ConfigurationLayer
{
    Default = 0,
    User = 1,
    Workspace = 2,
    WorkspaceFolder = 3,
    Session = 4,
    Policy = 5,
}

public readonly record struct ConfigurationValueSource(
    ConfigurationLayer Layer,
    bool IsLanguageOverride = false,
    string? MatchedLanguageId = null,
    Uri? FolderUri = null,
    bool IsUnknownKey = false);

/// <summary>
/// Detailed provenance result from <c>Inspect(key, resource, languageId)</c> showing effective value,
/// winning source, per-layer values, language overrides, and untrusted-workspace restriction state.
/// </summary>
public sealed record ConfigurationInspectionResult(
    string Key,
    Uri? ResourceUri,
    string? LanguageId,
    JsonElement? EffectiveValue,
    ConfigurationValueSource? Source,
    JsonElement? DefaultValue,
    JsonElement? UserValue,
    JsonElement? WorkspaceValue,
    JsonElement? WorkspaceFolderValue,
    JsonElement? DefaultLanguageValue,
    JsonElement? UserLanguageValue,
    JsonElement? WorkspaceLanguageValue,
    JsonElement? WorkspaceFolderLanguageValue,
    JsonElement? SessionValue,
    JsonElement? SessionLanguageValue,
    JsonElement? PolicyValue,
    JsonElement? PolicyLanguageValue,
    IReadOnlyList<string> LanguageIds,
    bool IsRestrictedByUntrustedWorkspace,
    SettingDefinition? Definition,
    Uri? MatchedFolderUri);

/// <summary>
/// Sanitized configuration diagnostic containing layer, anonymous source id, error code, and 1-based location.
/// Never embeds raw file paths or raw source text.
/// </summary>
public sealed record ConfigurationDiagnostic(
    ConfigurationLayer Layer,
    string AnonymousSourceId,
    ConfigurationDiagnosticCode Code,
    int Line,
    int Column,
    int Offset,
    int Length = 1,
    DiagnosticSeverity Severity = DiagnosticSeverity.Warning,
    string? SettingKey = null,
    string? AnonymousFolderId = null);

public sealed record WorkspaceFolderDescriptor(
    Uri Uri,
    string FullPath,
    string Name);

/// <summary>
/// C# 15 closed hierarchy describing the active workspace configuration source.
/// </summary>
public closed record class WorkspaceConfigurationTarget;

public sealed record class EmptyWorkspaceConfigurationTarget : WorkspaceConfigurationTarget
{
    public static EmptyWorkspaceConfigurationTarget Instance { get; } = new();
}

public sealed record class SingleFolderWorkspaceConfigurationTarget(string FolderPath)
    : WorkspaceConfigurationTarget;

public sealed record class MultiRootWorkspaceFileConfigurationTarget(string WorkspaceFilePath)
    : WorkspaceConfigurationTarget;

public sealed record class MultiRootFoldersConfigurationTarget(
    IReadOnlyList<WorkspaceFolderDescriptor> Folders,
    string? SourceWorkspaceFilePath = null)
    : WorkspaceConfigurationTarget;

/// <summary>
/// Change notification carrying only keys whose effective values actually changed between snapshots.
/// </summary>
public sealed record ConfigurationChangeEvent(
    long Generation,
    long WorkspaceEpoch,
    IReadOnlySet<string> AffectedKeys,
    IReadOnlyDictionary<string, IReadOnlySet<string>> AffectedLanguageKeys,
    IReadOnlyDictionary<string, IReadOnlySet<string>> AffectedFolderKeys,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlySet<string>>> AffectedFolderLanguageKeys,
    ConfigurationSnapshot Snapshot,
    ConfigurationSnapshot? PreviousSnapshot = null)
{
    public bool HasChanges =>
        AffectedKeys.Count > 0 ||
        AffectedLanguageKeys.Count > 0 ||
        AffectedFolderKeys.Count > 0 ||
        AffectedFolderLanguageKeys.Count > 0;

    /// <summary>
    /// Returns true if <paramref name="section"/> (either an exact setting key or dot-prefix section)
    /// changed for the optional <paramref name="resource"/> and/or <paramref name="languageId"/>.
    /// Matches VS Code semantics:
    /// - Unscoped (<paramref name="resource"/> == null and <paramref name="languageId"/> == null):
    ///   true if any layer (including shadowed user/folder/language layers) changed for a matching key.
    /// - Scoped (<paramref name="resource"/> != null or <paramref name="languageId"/> != null):
    ///   true only if the effective resolved value of <paramref name="section"/> in that scope actually changed.
    /// </summary>
    public bool AffectsConfiguration(string section, Uri? resource = null, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);

        string? normalizedLang = string.IsNullOrWhiteSpace(languageId)
            ? null
            : ConfigurationKeyRules.NormalizeLanguageId(languageId);

        string? matchedFolderKey = resource is not null
            ? Snapshot.ResolveOwningFolderKey(resource)
            : null;

        bool candidateMatch = MatchesAnyAffectedKey(section, resource, matchedFolderKey, normalizedLang);
        if (!candidateMatch)
            return false;

        // Scoped check: when a resource or language scope is supplied and we have the previous snapshot,
        // return true only if the effective value in that scope actually changed (shadowed lower-layer edits return false).
        if ((resource is not null || normalizedLang is not null) && PreviousSnapshot is not null)
        {
            bool hadPrev = PreviousSnapshot.TryGetRaw(section, out var prevVal, resource, normalizedLang);
            bool hasCurr = Snapshot.TryGetRaw(section, out var currVal, resource, normalizedLang);
            if (hadPrev != hasCurr)
                return true;
            if (!hadPrev)
                return false;
            return !JsonElementEquality.AreEqual(prevVal, currVal);
        }

        return true;
    }

    private bool MatchesAnyAffectedKey(
        string section,
        Uri? resource,
        string? matchedFolderKey,
        string? normalizedLang)
    {
        foreach (var key in AffectedKeys)
        {
            if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                return true;
        }

        if (normalizedLang is not null)
        {
            if (AffectedLanguageKeys.TryGetValue(normalizedLang, out var langSet))
            {
                foreach (var key in langSet)
                {
                    if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                        return true;
                }
            }
        }
        else
        {
            foreach (var langSet in AffectedLanguageKeys.Values)
            {
                foreach (var key in langSet)
                {
                    if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                        return true;
                }
            }
        }

        if (resource is not null)
        {
            if (matchedFolderKey is not null)
            {
                if (AffectedFolderKeys.TryGetValue(matchedFolderKey, out var folderSet))
                {
                    foreach (var key in folderSet)
                    {
                        if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                            return true;
                    }
                }

                if (AffectedFolderLanguageKeys.TryGetValue(matchedFolderKey, out var folderLangs))
                {
                    if (normalizedLang is not null)
                    {
                        if (folderLangs.TryGetValue(normalizedLang, out var flSet))
                        {
                            foreach (var key in flSet)
                            {
                                if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                                    return true;
                            }
                        }
                    }
                    else
                    {
                        foreach (var flSet in folderLangs.Values)
                        {
                            foreach (var key in flSet)
                            {
                                if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                                    return true;
                            }
                        }
                    }
                }
            }
        }
        else
        {
            foreach (var folderSet in AffectedFolderKeys.Values)
            {
                foreach (var key in folderSet)
                {
                    if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                        return true;
                }
            }

            foreach (var folderLangs in AffectedFolderLanguageKeys.Values)
            {
                if (normalizedLang is not null)
                {
                    if (folderLangs.TryGetValue(normalizedLang, out var flSet))
                    {
                        foreach (var key in flSet)
                        {
                            if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                                return true;
                        }
                    }
                }
                else
                {
                    foreach (var flSet in folderLangs.Values)
                    {
                        foreach (var key in flSet)
                        {
                            if (ConfigurationKeyRules.MatchesSectionOrKey(section, key))
                                return true;
                        }
                    }
                }
            }
        }

        return false;
    }
}

/// <summary>
/// Projection matching VS Code's <c>IOverrides</c> inside <c>IConfigurationModel</c>.
/// </summary>
public sealed record ConfigurationOverrideProjection(
    IReadOnlyList<string> Identifiers,
    IReadOnlyList<string> Keys,
    JsonObject Contents);

/// <summary>
/// Projection matching VS Code's <c>IConfigurationModel</c> (<c>{ contents, keys, overrides }</c>).
/// </summary>
public sealed record ConfigurationModelProjection(
    JsonObject Contents,
    IReadOnlyList<string> Keys,
    IReadOnlyList<ConfigurationOverrideProjection> Overrides)
{
    public static ConfigurationModelProjection Empty() => new([], [], []);
}

public sealed record ConfigurationFolderModelProjection(
    Uri FolderUri,
    ConfigurationModelProjection Model);

/// <summary>
/// Projection matching VS Code's <c>IConfigurationInitData</c> for Extension Host initialization and change updates.
/// Untrusted workspace filtering is already applied so the host never receives restricted workspace/folder values.
/// </summary>
public sealed record ConfigurationHostInitData(
    ConfigurationModelProjection Defaults,
    ConfigurationModelProjection Policy,
    ConfigurationModelProjection Application,
    ConfigurationModelProjection UserLocal,
    ConfigurationModelProjection UserRemote,
    ConfigurationModelProjection Workspace,
    IReadOnlyList<ConfigurationFolderModelProjection> Folders,
    IReadOnlyList<KeyValuePair<string, int>> ConfigurationScopes,
    ConfigurationModelProjection SessionOverrides);

/// <summary>
/// Projection matching VS Code's <c>IConfigurationChange</c> (<c>{ keys, overrides }</c>).
/// </summary>
public sealed record ConfigurationHostChangeData(
    IReadOnlyList<string> Keys,
    IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> Overrides);

/// <summary>
/// Internal parsed representation of a single JSONC configuration layer (flat keys + language blocks + preserved comments).
/// </summary>
public sealed record ConfigurationLayerData(
    IReadOnlyDictionary<string, JsonElement> Values,
    IReadOnlyList<ConfigurationLanguageBlock> LanguageBlocks,
    IReadOnlyList<JsoncCommentSpan> PreservedComments,
    string AnonymousSourceId,
    IReadOnlyDictionary<string, JsoncLocation>? KeyLocations = null)
{
    public IReadOnlyDictionary<string, JsoncLocation> KeyLocations { get; init; } =
        KeyLocations ?? JsoncParseResult.EmptyPropertyLocations;

    public static ConfigurationLayerData Empty(string anonymousSourceId = "layer:empty") =>
        new(
            new Dictionary<string, JsonElement>(0, StringComparer.Ordinal),
            [],
            [],
            anonymousSourceId,
            JsoncParseResult.EmptyPropertyLocations);
}

public sealed record ConfigurationLanguageBlock(
    IReadOnlyList<string> LanguageIds,
    IReadOnlyDictionary<string, JsonElement> Values);

public interface IConfigurationService : IAsyncDisposable
{
    ConfigurationSnapshot Snapshot { get; }
    ConfigurationSchemaRegistry SchemaRegistry { get; }
    IReadOnlyList<ConfigurationDiagnostic> Diagnostics { get; }
    bool IsWorkspaceTrusted { get; }
    long WorkspaceEpoch { get; }

    event Action<ConfigurationChangeEvent>? Changed;
    event Action<IReadOnlyList<ConfigurationDiagnostic>>? DiagnosticsChanged;

    T? Get<T>(string key, Uri? resource = null, string? languageId = null, T? fallback = default);
    bool TryGetRaw(string key, out JsonElement value, Uri? resource = null, string? languageId = null);
    ConfigurationInspectionResult Inspect(string key, Uri? resource = null, string? languageId = null);

    ValueTask<ConfigurationSnapshot> LoadAsync(bool startWatching = true, CancellationToken cancellation = default);
    ValueTask<ConfigurationSnapshot> ReloadAsync(CancellationToken cancellation = default);

    ValueTask<ConfigurationSnapshot> UpdateWorkspaceAsync(
        WorkspaceConfigurationTarget target,
        long workspaceEpoch,
        bool isWorkspaceTrusted,
        CancellationToken cancellation = default);

    ValueTask<ConfigurationSnapshot> SetWorkspaceTrustedAsync(
        bool isTrusted,
        CancellationToken cancellation = default);

    void SetSessionOverride(string key, JsonElement value, string? languageId = null);
    bool ClearSessionOverride(string key, string? languageId = null);
    void ClearAllSessionOverrides();

    void SetPolicyOverride(string key, JsonElement value, string? languageId = null);
    bool ClearPolicyOverride(string key, string? languageId = null);
    void ClearAllPolicyOverrides();

    IDisposable RegisterDefinitions(
        string ownerId,
        long ownerGeneration,
        IReadOnlyList<SettingDefinition> definitions,
        IReadOnlyList<ConfigurationDefaultOverride>? defaultOverrides = null);
}
