using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Configuration;

/// <summary>
/// Immutable, lock-free snapshot of all resolved configuration layers, schema definitions,
/// workspace roots, trust state, and sanitized diagnostics. Safe to query concurrently from UI and background threads.
/// </summary>
public sealed class ConfigurationSnapshot
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private readonly ConfigurationLayerData userLayer;
    private readonly ConfigurationLayerData workspaceLayer;
    private readonly IReadOnlyDictionary<string, ConfigurationLayerData> folderLayers;
    private readonly ConfigurationLayerData sessionLayer;
    private readonly ConfigurationLayerData policyLayer;
    private readonly IReadOnlyList<WorkspaceFolderDescriptor> orderedFoldersByLongestPath;
    private readonly IReadOnlySet<string> allKnownKeys;
    private readonly IReadOnlySet<string> allKnownLanguages;

    internal ConfigurationSnapshot(
        long generation,
        long workspaceEpoch,
        bool isWorkspaceTrusted,
        ConfigurationSchemaSnapshot schema,
        ConfigurationLayerData userLayer,
        ConfigurationLayerData workspaceLayer,
        IReadOnlyDictionary<string, ConfigurationLayerData> folderLayers,
        IReadOnlyList<WorkspaceFolderDescriptor> workspaceFolders,
        ConfigurationLayerData sessionLayer,
        ConfigurationLayerData policyLayer,
        IReadOnlyList<ConfigurationDiagnostic> diagnostics)
    {
        Generation = generation;
        WorkspaceEpoch = workspaceEpoch;
        IsWorkspaceTrusted = isWorkspaceTrusted;
        Schema = schema;
        this.userLayer = userLayer;
        this.workspaceLayer = workspaceLayer;
        this.folderLayers = folderLayers;
        WorkspaceFolders = workspaceFolders;
        this.sessionLayer = sessionLayer;
        this.policyLayer = policyLayer;
        Diagnostics = diagnostics;

        orderedFoldersByLongestPath = workspaceFolders
            .OrderByDescending(static f => NormalizeFolderPrefix(f.FullPath).Length)
            .ThenBy(static f => f.FullPath, StringComparer.Ordinal)
            .ToArray();

        allKnownKeys = CollectAllKeys(schema, userLayer, workspaceLayer, folderLayers, sessionLayer, policyLayer);
        allKnownLanguages = CollectAllLanguages(schema, userLayer, workspaceLayer, folderLayers, sessionLayer, policyLayer);
    }

    public long Generation { get; }
    public long WorkspaceEpoch { get; }
    public bool IsWorkspaceTrusted { get; }
    public ConfigurationSchemaSnapshot Schema { get; }
    public IReadOnlyList<WorkspaceFolderDescriptor> WorkspaceFolders { get; }
    public IReadOnlyList<ConfigurationDiagnostic> Diagnostics { get; }

    public IReadOnlyList<JsoncCommentSpan> UserPreservedComments => userLayer.PreservedComments;
    public IReadOnlyList<JsoncCommentSpan> WorkspacePreservedComments => workspaceLayer.PreservedComments;

    public static ConfigurationSnapshot CreateEmpty(
        ConfigurationSchemaSnapshot schema,
        long generation = 0,
        long workspaceEpoch = 0,
        bool isWorkspaceTrusted = false) =>
        new(
            generation,
            workspaceEpoch,
            isWorkspaceTrusted,
            schema,
            ConfigurationLayerData.Empty("layer:user"),
            ConfigurationLayerData.Empty("layer:workspace"),
            new Dictionary<string, ConfigurationLayerData>(0, StringComparer.Ordinal),
            [],
            ConfigurationLayerData.Empty("layer:session"),
            ConfigurationLayerData.Empty("layer:policy"),
            []);

    public WorkspaceFolderDescriptor? ResolveOwningFolder(Uri? resource)
    {
        if (resource is null || orderedFoldersByLongestPath.Count == 0)
            return null;

        if (!resource.IsFile)
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(resource.LocalPath);
        }
        catch
        {
            return null;
        }

        string normalizedFile = NormalizePathForComparison(fullPath);

        foreach (var folder in orderedFoldersByLongestPath)
        {
            var folderPrefix = NormalizeFolderPrefix(folder.FullPath);
            if (string.Equals(normalizedFile, folderPrefix.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), PathComparison) ||
                normalizedFile.StartsWith(folderPrefix, PathComparison))
            {
                return folder;
            }
        }

        return null;
    }

    public string? ResolveOwningFolderKey(Uri? resource) =>
        ResolveOwningFolder(resource) is { } folder ? CanonicalFolderKey(folder.FullPath) : null;

    public T? Get<T>(string key, Uri? resource = null, string? languageId = null, T? fallback = default)
    {
        if (!TryGetRaw(key, out var raw, resource, languageId))
            return fallback;

        try
        {
            var deserialized = raw.Deserialize<T>();
            return deserialized is null ? fallback : deserialized;
        }
        catch (JsonException)
        {
            return fallback;
        }
        catch (NotSupportedException)
        {
            return fallback;
        }
    }

    public bool TryGetRaw(string key, out JsonElement value, Uri? resource = null, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var inspected = Inspect(key, resource, languageId);
        if (inspected.EffectiveValue is { } direct)
        {
            value = direct;
            return true;
        }

        // Support VS Code section lookup (e.g. GetSection("editor") -> nested object of all "editor.*" keys).
        var prefix = key + ".";
        JsonObject? sectionObj = null;
        foreach (var candidateKey in allKnownKeys)
        {
            if (!candidateKey.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var candidateInspect = Inspect(candidateKey, resource, languageId);
            if (candidateInspect.EffectiveValue is not { } leaf)
                continue;

            sectionObj ??= [];
            InsertDotPath(sectionObj, candidateKey.AsSpan(prefix.Length), leaf);
        }

        if (sectionObj is not null)
        {
            value = JsonSerializer.SerializeToElement(sectionObj);
            return true;
        }

        value = default;
        return false;
    }

    public ConfigurationInspectionResult Inspect(string key, Uri? resource = null, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var def = Schema.FindDefinition(key);
        bool isUnknown = def is null;
        string? normalizedLang = string.IsNullOrWhiteSpace(languageId)
            ? null
            : ConfigurationKeyRules.NormalizeLanguageId(languageId);

        var matchedFolder = ResolveOwningFolder(resource);
        ConfigurationLayerData? folderData = matchedFolder is not null &&
            folderLayers.TryGetValue(CanonicalFolderKey(matchedFolder.FullPath), out var fd)
            ? fd
            : null;

        bool allowWorkspace = def is null || def.AllowsWorkspaceOverride;
        bool allowFolder = def is null || def.AllowsFolderOverride;
        bool allowLanguage = def is null || def.AllowsLanguageOverride;
        bool trustBlocked = !IsWorkspaceTrusted && def is { RequiresTrust: true };

        JsonElement? defaultValue = def?.DefaultValue;
        JsonElement? userValue = TryGetValidatedBase(userLayer, key, def);

        JsonElement? rawWorkspaceValue = TryGetValidatedBase(workspaceLayer, key, def);
        JsonElement? rawFolderValue = folderData is not null ? TryGetValidatedBase(folderData, key, def) : null;

        bool restrictedHit = false;
        JsonElement? workspaceValue = null;
        if (rawWorkspaceValue is not null && allowWorkspace)
        {
            if (trustBlocked)
                restrictedHit = true;
            else
                workspaceValue = rawWorkspaceValue;
        }

        JsonElement? folderValue = null;
        if (rawFolderValue is not null && allowFolder)
        {
            if (trustBlocked)
                restrictedHit = true;
            else
                folderValue = rawFolderValue;
        }

        JsonElement? defaultLangValue = null;
        JsonElement? userLangValue = null;
        JsonElement? workspaceLangValue = null;
        JsonElement? folderLangValue = null;

        if (normalizedLang is not null && allowLanguage)
        {
            defaultLangValue = TryGetValidatedDefaultLanguage(key, normalizedLang, def);
            userLangValue = TryGetValidatedLanguage(userLayer, key, normalizedLang, def);

            var rawWsLang = TryGetValidatedLanguage(workspaceLayer, key, normalizedLang, def);
            if (rawWsLang is not null && allowWorkspace)
            {
                if (trustBlocked)
                    restrictedHit = true;
                else
                    workspaceLangValue = rawWsLang;
            }

            if (folderData is not null)
            {
                var rawFolderLang = TryGetValidatedLanguage(folderData, key, normalizedLang, def);
                if (rawFolderLang is not null && allowFolder)
                {
                    if (trustBlocked)
                        restrictedHit = true;
                    else
                        folderLangValue = rawFolderLang;
                }
            }
        }

        JsonElement? sessionValue = TryGetValidatedBase(sessionLayer, key, def);
        JsonElement? sessionLangValue = normalizedLang is not null && allowLanguage
            ? TryGetValidatedLanguage(sessionLayer, key, normalizedLang, def)
            : null;

        JsonElement? policyValue = TryGetValidatedBase(policyLayer, key, def);
        JsonElement? policyLangValue = normalizedLang is not null && allowLanguage
            ? TryGetValidatedLanguage(policyLayer, key, normalizedLang, def)
            : null;

        // Compute effective value in strict layer order:
        // Base: Default -> User -> Workspace -> WorkspaceFolder
        // Language: Default[lang] -> User[lang] -> Workspace[lang] -> WorkspaceFolder[lang]
        // Runtime: Session -> Session[lang] -> Policy -> Policy[lang]
        JsonElement? effective = null;
        ConfigurationValueSource? source = null;

        ApplyCandidate(defaultValue, ConfigurationLayer.Default, false, null, null, def, isUnknown, ref effective, ref source);
        ApplyCandidate(userValue, ConfigurationLayer.User, false, null, null, def, isUnknown, ref effective, ref source);
        ApplyCandidate(workspaceValue, ConfigurationLayer.Workspace, false, null, null, def, isUnknown, ref effective, ref source);
        ApplyCandidate(folderValue, ConfigurationLayer.WorkspaceFolder, false, null, matchedFolder?.Uri, def, isUnknown, ref effective, ref source);

        if (normalizedLang is not null && allowLanguage)
        {
            ApplyCandidate(defaultLangValue, ConfigurationLayer.Default, true, normalizedLang, null, def, isUnknown, ref effective, ref source);
            ApplyCandidate(userLangValue, ConfigurationLayer.User, true, normalizedLang, null, def, isUnknown, ref effective, ref source);
            ApplyCandidate(workspaceLangValue, ConfigurationLayer.Workspace, true, normalizedLang, null, def, isUnknown, ref effective, ref source);
            ApplyCandidate(folderLangValue, ConfigurationLayer.WorkspaceFolder, true, normalizedLang, matchedFolder?.Uri, def, isUnknown, ref effective, ref source);
        }

        ApplyCandidate(sessionValue, ConfigurationLayer.Session, false, null, null, def, isUnknown, ref effective, ref source);
        if (normalizedLang is not null && allowLanguage)
            ApplyCandidate(sessionLangValue, ConfigurationLayer.Session, true, normalizedLang, null, def, isUnknown, ref effective, ref source);

        ApplyCandidate(policyValue, ConfigurationLayer.Policy, false, null, null, def, isUnknown, ref effective, ref source);
        if (normalizedLang is not null && allowLanguage)
            ApplyCandidate(policyLangValue, ConfigurationLayer.Policy, true, normalizedLang, null, def, isUnknown, ref effective, ref source);

        var languagesForKey = CollectLanguagesForKey(key, folderData);

        return new ConfigurationInspectionResult(
            Key: key,
            ResourceUri: resource,
            LanguageId: normalizedLang,
            EffectiveValue: effective,
            Source: source,
            DefaultValue: defaultValue,
            UserValue: userValue,
            WorkspaceValue: workspaceValue,
            WorkspaceFolderValue: folderValue,
            DefaultLanguageValue: defaultLangValue,
            UserLanguageValue: userLangValue,
            WorkspaceLanguageValue: workspaceLangValue,
            WorkspaceFolderLanguageValue: folderLangValue,
            SessionValue: sessionValue,
            SessionLanguageValue: sessionLangValue,
            PolicyValue: policyValue,
            PolicyLanguageValue: policyLangValue,
            LanguageIds: languagesForKey,
            IsRestrictedByUntrustedWorkspace: restrictedHit,
            Definition: def,
            MatchedFolderUri: matchedFolder?.Uri);
    }

    /// <summary>
    /// Computes the exact diff between <paramref name="previous"/> and <paramref name="current"/>,
    /// containing only keys whose effective values actually changed.
    /// </summary>
    public static ConfigurationChangeEvent ComputeChangeEvent(
        ConfigurationSnapshot previous,
        ConfigurationSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);

        HashSet<string> candidateKeys = [with(StringComparer.Ordinal), .. previous.allKnownKeys, .. current.allKnownKeys];
        HashSet<string> candidateLangs = [with(StringComparer.Ordinal), .. previous.allKnownLanguages, .. current.allKnownLanguages];

        HashSet<string> affectedBase = [with(StringComparer.Ordinal)];
        var affectedLangs = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var affectedFolders = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var affectedFolderLangs = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlySet<string>>>(StringComparer.Ordinal);

        // 1. Base (no folder, no language) diff — detects both effective changes AND shadowed layer value changes
        //    (so inspect().globalValue / workspaceValue stay synchronized and unscoped affectsConfiguration returns true).
        foreach (var key in candidateKeys)
        {
            var prev = previous.Inspect(key);
            var curr = current.Inspect(key);
            if (HasBaseLayerDifference(prev, curr))
                affectedBase.Add(key);
        }

        // 2. Language-specific (no folder) diff — detects effective and per-layer language override changes.
        foreach (var lang in candidateLangs)
        {
            HashSet<string>? changedForLang = null;
            foreach (var key in candidateKeys)
            {
                var prev = previous.Inspect(key, resource: null, languageId: lang);
                var curr = current.Inspect(key, resource: null, languageId: lang);
                if (HasLanguageLayerDifference(prev, curr))
                {
                    changedForLang ??= [with(StringComparer.Ordinal)];
                    changedForLang.Add(key);
                }
            }

            if (changedForLang is { Count: > 0 })
                affectedLangs[lang] = changedForLang;
        }

        // 3. Per-folder (base + language) diff.
        var allFolders = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var f in previous.WorkspaceFolders)
            allFolders[CanonicalFolderKey(f.FullPath)] = f.Uri;
        foreach (var f in current.WorkspaceFolders)
            allFolders[CanonicalFolderKey(f.FullPath)] = f.Uri;

        foreach (var (folderKey, folderUri) in allFolders)
        {
            HashSet<string>? changedForFolder = null;
            foreach (var key in candidateKeys)
            {
                var prev = previous.Inspect(key, folderUri);
                var curr = current.Inspect(key, folderUri);
                if (!JsonElementEquality.AreEqual(prev.EffectiveValue, curr.EffectiveValue) ||
                    !JsonElementEquality.AreEqual(prev.WorkspaceFolderValue, curr.WorkspaceFolderValue))
                {
                    changedForFolder ??= [with(StringComparer.Ordinal)];
                    changedForFolder.Add(key);
                }
            }

            if (changedForFolder is { Count: > 0 })
                affectedFolders[folderKey] = changedForFolder;

            Dictionary<string, IReadOnlySet<string>>? folderLangMap = null;
            foreach (var lang in candidateLangs)
            {
                HashSet<string>? changedForFolderLang = null;
                foreach (var key in candidateKeys)
                {
                    var prev = previous.Inspect(key, folderUri, lang);
                    var curr = current.Inspect(key, folderUri, lang);
                    if (!JsonElementEquality.AreEqual(prev.EffectiveValue, curr.EffectiveValue) ||
                        !JsonElementEquality.AreEqual(prev.WorkspaceFolderLanguageValue, curr.WorkspaceFolderLanguageValue))
                    {
                        changedForFolderLang ??= [with(StringComparer.Ordinal)];
                        changedForFolderLang.Add(key);
                    }
                }

                if (changedForFolderLang is { Count: > 0 })
                {
                    folderLangMap ??= new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
                    folderLangMap[lang] = changedForFolderLang;
                }
            }

            if (folderLangMap is { Count: > 0 })
                affectedFolderLangs[folderKey] = folderLangMap;
        }

        return new ConfigurationChangeEvent(
            Generation: current.Generation,
            WorkspaceEpoch: current.WorkspaceEpoch,
            AffectedKeys: affectedBase,
            AffectedLanguageKeys: affectedLangs,
            AffectedFolderKeys: affectedFolders,
            AffectedFolderLanguageKeys: affectedFolderLangs,
            Snapshot: current,
            PreviousSnapshot: previous);
    }

    private static bool HasBaseLayerDifference(ConfigurationInspectionResult prev, ConfigurationInspectionResult curr) =>
        !JsonElementEquality.AreEqual(prev.EffectiveValue, curr.EffectiveValue) ||
        !JsonElementEquality.AreEqual(prev.DefaultValue, curr.DefaultValue) ||
        !JsonElementEquality.AreEqual(prev.UserValue, curr.UserValue) ||
        !JsonElementEquality.AreEqual(prev.WorkspaceValue, curr.WorkspaceValue) ||
        !JsonElementEquality.AreEqual(prev.SessionValue, curr.SessionValue) ||
        !JsonElementEquality.AreEqual(prev.PolicyValue, curr.PolicyValue);

    private static bool HasLanguageLayerDifference(ConfigurationInspectionResult prev, ConfigurationInspectionResult curr) =>
        !JsonElementEquality.AreEqual(prev.EffectiveValue, curr.EffectiveValue) ||
        !JsonElementEquality.AreEqual(prev.DefaultLanguageValue, curr.DefaultLanguageValue) ||
        !JsonElementEquality.AreEqual(prev.UserLanguageValue, curr.UserLanguageValue) ||
        !JsonElementEquality.AreEqual(prev.WorkspaceLanguageValue, curr.WorkspaceLanguageValue) ||
        !JsonElementEquality.AreEqual(prev.SessionLanguageValue, curr.SessionLanguageValue) ||
        !JsonElementEquality.AreEqual(prev.PolicyLanguageValue, curr.PolicyLanguageValue);

    /// <summary>
    /// Projects this immutable snapshot to VS Code Extension Host <c>IConfigurationInitData</c> shape.
    /// Untrusted workspace/folder values for restricted keys are already stripped.
    /// </summary>
    public ConfigurationHostInitData ToHostInitData(bool mergeSessionIntoPolicy = false)
    {
        var defaultsModel = BuildDefaultsProjection();
        var userModel = BuildLayerProjection(userLayer, ConfigurationLayer.User);
        var workspaceModel = BuildLayerProjection(workspaceLayer, ConfigurationLayer.Workspace);
        var sessionModel = BuildLayerProjection(sessionLayer, ConfigurationLayer.Session);
        var policyModel = mergeSessionIntoPolicy
            ? BuildMergedSessionAndPolicyProjection()
            : BuildLayerProjection(policyLayer, ConfigurationLayer.Policy);

        var folderProjections = new List<ConfigurationFolderModelProjection>(WorkspaceFolders.Count);
        foreach (var folder in WorkspaceFolders)
        {
            var key = CanonicalFolderKey(folder.FullPath);
            var layer = folderLayers.TryGetValue(key, out var fd) ? fd : ConfigurationLayerData.Empty();
            folderProjections.Add(new ConfigurationFolderModelProjection(
                folder.Uri,
                BuildLayerProjection(layer, ConfigurationLayer.WorkspaceFolder)));
        }

        var scopes = Schema.Definitions.Values
            .OrderBy(static d => d.Key, StringComparer.Ordinal)
            .Select(static d => new KeyValuePair<string, int>(d.Key, (int)d.Scope))
            .ToArray();

        return new ConfigurationHostInitData(
            Defaults: defaultsModel,
            Policy: policyModel,
            Application: ConfigurationModelProjection.Empty(),
            UserLocal: userModel,
            UserRemote: ConfigurationModelProjection.Empty(),
            Workspace: workspaceModel,
            Folders: folderProjections,
            ConfigurationScopes: scopes,
            SessionOverrides: sessionModel);
    }

    /// <summary>
    /// Projects a <see cref="ConfigurationChangeEvent"/> into VS Code Extension Host <c>IConfigurationChange</c> shape.
    /// </summary>
    public static ConfigurationHostChangeData ToHostChangeData(ConfigurationChangeEvent change)
    {
        ArgumentNullException.ThrowIfNull(change);

        HashSet<string> allKeys = [with(StringComparer.Ordinal), .. change.AffectedKeys];
        foreach (var folderSet in change.AffectedFolderKeys.Values)
            allKeys.UnionWith(folderSet);

        var langMap = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (lang, set) in change.AffectedLanguageKeys)
        {
            if (!langMap.TryGetValue(lang, out var target))
                langMap[lang] = target = [with(StringComparer.Ordinal)];
            target.UnionWith(set);
        }

        foreach (var folderLangs in change.AffectedFolderLanguageKeys.Values)
        {
            foreach (var (lang, set) in folderLangs)
            {
                if (!langMap.TryGetValue(lang, out var target))
                    langMap[lang] = target = [with(StringComparer.Ordinal)];
                target.UnionWith(set);
            }
        }

        var sortedKeys = allKeys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        var sortedOverrides = langMap
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => new KeyValuePair<string, IReadOnlyList<string>>(
                kv.Key,
                kv.Value.OrderBy(static k => k, StringComparer.Ordinal).ToArray()))
            .ToArray();

        return new ConfigurationHostChangeData(sortedKeys, sortedOverrides);
    }

    /// <summary>
    /// Projects this immutable snapshot directly into <see cref="ExtensionConfigurationSnapshot"/>
    /// (defined in <c>ExtensionHostProtocol.cs</c>) for Extension Host initialization and live sync.
    /// Untrusted workspace/folder values for restricted keys are already stripped.
    /// </summary>
    public ExtensionConfigurationSnapshot ToExtensionConfigurationSnapshot(bool mergeSessionIntoPolicy = true)
    {
        var userModel = BuildExtensionLayerModel(userLayer, ConfigurationLayer.User);
        var workspaceModel = BuildExtensionLayerModel(workspaceLayer, ConfigurationLayer.Workspace);

        var policySource = mergeSessionIntoPolicy
            ? MergeSessionAndPolicyLayers()
            : policyLayer;
        var policyModel = BuildExtensionLayerModel(policySource, ConfigurationLayer.Policy);

        var folders = new List<ExtensionFolderConfigurationData>(WorkspaceFolders.Count);
        foreach (var folder in WorkspaceFolders)
        {
            var key = CanonicalFolderKey(folder.FullPath);
            var layer = folderLayers.TryGetValue(key, out var fd) ? fd : ConfigurationLayerData.Empty();
            folders.Add(new ExtensionFolderConfigurationData(
                folder.Uri,
                BuildExtensionLayerModel(layer, ConfigurationLayer.WorkspaceFolder),
                folder.Name));
        }

        var scopes = new Dictionary<string, ExtensionConfigurationScope>(Schema.Definitions.Count, StringComparer.Ordinal);
        foreach (var def in Schema.Definitions.Values)
            scopes[def.Key] = (ExtensionConfigurationScope)(int)def.Scope;

        return new ExtensionConfigurationSnapshot(
            UserLocal: userModel,
            Workspace: workspaceModel,
            Folders: folders,
            Application: ExtensionConfigurationModelData.Empty,
            Policy: policyModel,
            Scopes: scopes);
    }

    /// <summary>
    /// Projects workspace folders into <see cref="ExtensionWorkspaceFolderData"/> with stable 0-based indices.
    /// </summary>
    public IReadOnlyList<ExtensionWorkspaceFolderData> ToExtensionWorkspaceFolders()
    {
        if (WorkspaceFolders.Count == 0)
            return [];

        var result = new ExtensionWorkspaceFolderData[WorkspaceFolders.Count];
        for (int i = 0; i < WorkspaceFolders.Count; i++)
        {
            var f = WorkspaceFolders[i];
            result[i] = new ExtensionWorkspaceFolderData(f.Uri, f.Name, i);
        }
        return result;
    }

    /// <summary>
    /// Projects a <see cref="ConfigurationChangeEvent"/> directly into <see cref="ExtensionConfigurationChange"/>
    /// containing only keys whose effective values changed.
    /// </summary>
    public static ExtensionConfigurationChange ToExtensionConfigurationChange(ConfigurationChangeEvent change)
    {
        var hostChange = ToHostChangeData(change);
        var overrides = hostChange.Overrides
            .Select(static kv => new ExtensionConfigurationLanguageChange(kv.Key, kv.Value))
            .ToArray();
        return new ExtensionConfigurationChange(hostChange.Keys, overrides);
    }

    private ExtensionConfigurationModelData BuildExtensionLayerModel(ConfigurationLayerData layer, ConfigurationLayer kind)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in layer.Values)
        {
            if (IsPermittedInLayer(k, v, kind, isLanguageOverride: false))
                values[k] = v.Clone();
        }

        List<ExtensionConfigurationOverride>? overrides = null;
        foreach (var block in layer.LanguageBlocks)
        {
            var ovValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (k, v) in block.Values)
            {
                if (IsPermittedInLayer(k, v, kind, isLanguageOverride: true))
                    ovValues[k] = v.Clone();
            }

            if (ovValues.Count > 0)
            {
                overrides ??= [];
                overrides.Add(new ExtensionConfigurationOverride(block.LanguageIds, ovValues));
            }
        }

        return new ExtensionConfigurationModelData(values, overrides ?? []);
    }

    private ConfigurationLayerData MergeSessionAndPolicyLayers()
    {
        var mergedValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in sessionLayer.Values)
            mergedValues[k] = v;
        foreach (var (k, v) in policyLayer.Values)
            mergedValues[k] = v;

        var mergedBlocks = new List<ConfigurationLanguageBlock>(sessionLayer.LanguageBlocks.Count + policyLayer.LanguageBlocks.Count);
        mergedBlocks.AddRange(sessionLayer.LanguageBlocks);
        mergedBlocks.AddRange(policyLayer.LanguageBlocks);

        return new ConfigurationLayerData(mergedValues, mergedBlocks, [], "layer:policy+session");
    }

    private ConfigurationModelProjection BuildDefaultsProjection()
    {
        var contents = new JsonObject();
        var keys = new List<string>();
        foreach (var def in Schema.Definitions.Values.OrderBy(static d => d.Key, StringComparer.Ordinal))
        {
            if (def.DefaultValue is not { } val)
                continue;
            if (InsertDotPath(contents, def.Key.AsSpan(), val))
                keys.Add(def.Key);
        }

        var overrides = new List<ConfigurationOverrideProjection>();
        foreach (var defOverride in Schema.DefaultOverrides)
        {
            var ovContents = new JsonObject();
            var ovKeys = new List<string>();
            foreach (var (k, v) in defOverride.Values.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                var def = Schema.FindDefinition(k);
                if (def is not null && (!def.AllowsLanguageOverride || !def.TryValidate(v, out _)))
                    continue;
                if (InsertDotPath(ovContents, k.AsSpan(), v))
                    ovKeys.Add(k);
            }

            if (ovKeys.Count > 0)
                overrides.Add(new ConfigurationOverrideProjection(defOverride.LanguageIds, ovKeys, ovContents));
        }

        return new ConfigurationModelProjection(contents, keys, overrides);
    }

    private ConfigurationModelProjection BuildLayerProjection(ConfigurationLayerData layer, ConfigurationLayer kind)
    {
        var contents = new JsonObject();
        var keys = new List<string>();

        foreach (var (k, v) in layer.Values.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!IsPermittedInLayer(k, v, kind, isLanguageOverride: false))
                continue;
            if (InsertDotPath(contents, k.AsSpan(), v))
                keys.Add(k);
        }

        var overrides = new List<ConfigurationOverrideProjection>();
        foreach (var block in layer.LanguageBlocks)
        {
            var ovContents = new JsonObject();
            var ovKeys = new List<string>();
            foreach (var (k, v) in block.Values.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (!IsPermittedInLayer(k, v, kind, isLanguageOverride: true))
                    continue;
                if (InsertDotPath(ovContents, k.AsSpan(), v))
                    ovKeys.Add(k);
            }

            if (ovKeys.Count > 0)
                overrides.Add(new ConfigurationOverrideProjection(block.LanguageIds, ovKeys, ovContents));
        }

        return new ConfigurationModelProjection(contents, keys, overrides);
    }

    private ConfigurationModelProjection BuildMergedSessionAndPolicyProjection()
    {
        var mergedValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (k, v) in sessionLayer.Values)
            mergedValues[k] = v;
        foreach (var (k, v) in policyLayer.Values)
            mergedValues[k] = v;

        var mergedBlocks = new List<ConfigurationLanguageBlock>(sessionLayer.LanguageBlocks.Count + policyLayer.LanguageBlocks.Count);
        mergedBlocks.AddRange(sessionLayer.LanguageBlocks);
        mergedBlocks.AddRange(policyLayer.LanguageBlocks);

        return BuildLayerProjection(
            new ConfigurationLayerData(mergedValues, mergedBlocks, [], "layer:policy+session"),
            ConfigurationLayer.Policy);
    }

    private bool IsPermittedInLayer(string key, JsonElement value, ConfigurationLayer layer, bool isLanguageOverride)
    {
        var def = Schema.FindDefinition(key);
        if (def is not null)
        {
            if (!def.TryValidate(value, out _))
                return false;
            if (isLanguageOverride && !def.AllowsLanguageOverride)
                return false;
            if (layer == ConfigurationLayer.Workspace && (!def.AllowsWorkspaceOverride || (!IsWorkspaceTrusted && def.RequiresTrust)))
                return false;
            if (layer == ConfigurationLayer.WorkspaceFolder && (!def.AllowsFolderOverride || (!IsWorkspaceTrusted && def.RequiresTrust)))
                return false;
        }
        return true;
    }

    private JsonElement? TryGetValidatedBase(ConfigurationLayerData layer, string key, SettingDefinition? def)
    {
        if (!layer.Values.TryGetValue(key, out var val))
            return null;
        if (def is not null && !def.TryValidate(val, out _))
            return null;
        return val;
    }

    private JsonElement? TryGetValidatedLanguage(ConfigurationLayerData layer, string key, string normalizedLang, SettingDefinition? def)
    {
        JsonElement? effective = null;
        for (int i = 0; i < layer.LanguageBlocks.Count; i++)
        {
            var block = layer.LanguageBlocks[i];
            if (!ContainsLanguage(block.LanguageIds, normalizedLang))
                continue;
            if (!block.Values.TryGetValue(key, out var val))
                continue;
            if (def is not null && !def.TryValidate(val, out _))
                continue;

            effective = MergeValues(effective, val, def);
        }
        return effective;
    }

    private JsonElement? TryGetValidatedDefaultLanguage(string key, string normalizedLang, SettingDefinition? def)
    {
        JsonElement? effective = null;
        for (int i = 0; i < Schema.DefaultOverrides.Count; i++)
        {
            var block = Schema.DefaultOverrides[i];
            if (!ContainsLanguage(block.LanguageIds, normalizedLang))
                continue;
            if (!block.Values.TryGetValue(key, out var val))
                continue;
            if (def is not null && !def.TryValidate(val, out _))
                continue;

            effective = MergeValues(effective, val, def);
        }
        return effective;
    }

    private static void ApplyCandidate(
        JsonElement? candidate,
        ConfigurationLayer layer,
        bool isLanguageOverride,
        string? languageId,
        Uri? folderUri,
        SettingDefinition? def,
        bool isUnknown,
        ref JsonElement? effective,
        ref ConfigurationValueSource? source)
    {
        if (candidate is not { } next)
            return;

        effective = MergeValues(effective, next, def);
        source = new ConfigurationValueSource(layer, isLanguageOverride, languageId, folderUri, isUnknown);
    }

    private static JsonElement MergeValues(JsonElement? lower, JsonElement higher, SettingDefinition? def)
    {
        // Scalars and arrays always replace whole-cloth.
        if (lower is not { ValueKind: JsonValueKind.Object } lowerObj || higher.ValueKind != JsonValueKind.Object)
            return higher;

        if (def is null || def.ObjectMergeMode == ConfigurationObjectMergeMode.Replace)
            return higher;

        var merged = new JsonObject();
        foreach (var prop in lowerObj.EnumerateObject())
            merged[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());

        if (def.ObjectMergeMode == ConfigurationObjectMergeMode.MergeAllFields)
        {
            foreach (var prop in higher.EnumerateObject())
            {
                if (ConfigurationKeyRules.IsForbiddenPathSegment(prop.Name))
                    continue;
                merged[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }
            return JsonSerializer.SerializeToElement(merged);
        }

        if (def.ObjectMergeMode == ConfigurationObjectMergeMode.MergeAllowedFields &&
            def.AllowedObjectMergeFields is { Count: > 0 } allowed)
        {
            foreach (var prop in higher.EnumerateObject())
            {
                if (ConfigurationKeyRules.IsForbiddenPathSegment(prop.Name))
                    continue;
                if (allowed.Contains(prop.Name))
                    merged[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }
            return JsonSerializer.SerializeToElement(merged);
        }

        return higher;
    }

    private IReadOnlyList<string> CollectLanguagesForKey(string key, ConfigurationLayerData? folderData)
    {
        HashSet<string>? langs = null;

        void ScanBlocks(IReadOnlyList<ConfigurationLanguageBlock> blocks)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                if (!blocks[i].Values.ContainsKey(key))
                    continue;
                langs ??= [with(StringComparer.Ordinal)];
                foreach (var lang in blocks[i].LanguageIds)
                    langs.Add(lang);
            }
        }

        for (int i = 0; i < Schema.DefaultOverrides.Count; i++)
        {
            if (!Schema.DefaultOverrides[i].Values.ContainsKey(key))
                continue;
            langs ??= [with(StringComparer.Ordinal)];
            foreach (var lang in Schema.DefaultOverrides[i].LanguageIds)
                langs.Add(lang);
        }

        ScanBlocks(userLayer.LanguageBlocks);
        ScanBlocks(workspaceLayer.LanguageBlocks);
        if (folderData is not null)
            ScanBlocks(folderData.LanguageBlocks);
        ScanBlocks(sessionLayer.LanguageBlocks);
        ScanBlocks(policyLayer.LanguageBlocks);

        return langs is null ? [] : langs.OrderBy(static l => l, StringComparer.Ordinal).ToArray();
    }

    private static bool ContainsLanguage(IReadOnlyList<string> languageIds, string normalizedLang)
    {
        for (int i = 0; i < languageIds.Count; i++)
        {
            if (string.Equals(languageIds[i], normalizedLang, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool InsertDotPath(JsonObject root, ReadOnlySpan<char> keyPath, JsonElement value)
    {
        var segments = keyPath.ToString().Split('.');
        if (segments.Length == 0)
            return false;

        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length == 0 || ConfigurationKeyRules.IsForbiddenPathSegment(segments[i]))
                return false;
        }

        JsonObject current = root;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            var seg = segments[i];
            if (!current.TryGetPropertyValue(seg, out var existing) || existing is null)
            {
                var next = new JsonObject();
                current[seg] = next;
                current = next;
            }
            else if (existing is JsonObject existingObj)
            {
                current = existingObj;
            }
            else
            {
                // Conflict with an existing scalar/array node.
                return false;
            }
        }

        var leafName = segments[^1];
        if (current.TryGetPropertyValue(leafName, out var existingLeaf) &&
            existingLeaf is JsonObject existingLeafObj &&
            existingLeafObj.Count > 0)
        {
            return false;
        }

        current[leafName] = JsonNode.Parse(value.GetRawText());
        return true;
    }

    private static IReadOnlySet<string> CollectAllKeys(
        ConfigurationSchemaSnapshot schema,
        ConfigurationLayerData userLayer,
        ConfigurationLayerData workspaceLayer,
        IReadOnlyDictionary<string, ConfigurationLayerData> folderLayers,
        ConfigurationLayerData sessionLayer,
        ConfigurationLayerData policyLayer)
    {
        HashSet<string> set = [with(StringComparer.Ordinal)];
        foreach (var key in schema.Definitions.Keys)
            set.Add(key);
        foreach (var ov in schema.DefaultOverrides)
            foreach (var key in ov.Values.Keys)
                set.Add(key);

        AddLayerKeys(userLayer, set);
        AddLayerKeys(workspaceLayer, set);
        foreach (var fl in folderLayers.Values)
            AddLayerKeys(fl, set);
        AddLayerKeys(sessionLayer, set);
        AddLayerKeys(policyLayer, set);
        return set;
    }

    private static void AddLayerKeys(ConfigurationLayerData layer, HashSet<string> set)
    {
        foreach (var key in layer.Values.Keys)
            set.Add(key);
        for (int i = 0; i < layer.LanguageBlocks.Count; i++)
        {
            foreach (var key in layer.LanguageBlocks[i].Values.Keys)
                set.Add(key);
        }
    }

    private static IReadOnlySet<string> CollectAllLanguages(
        ConfigurationSchemaSnapshot schema,
        ConfigurationLayerData userLayer,
        ConfigurationLayerData workspaceLayer,
        IReadOnlyDictionary<string, ConfigurationLayerData> folderLayers,
        ConfigurationLayerData sessionLayer,
        ConfigurationLayerData policyLayer)
    {
        HashSet<string> set = [with(StringComparer.Ordinal)];
        foreach (var ov in schema.DefaultOverrides)
            foreach (var lang in ov.LanguageIds)
                set.Add(lang);

        AddLayerLanguages(userLayer, set);
        AddLayerLanguages(workspaceLayer, set);
        foreach (var fl in folderLayers.Values)
            AddLayerLanguages(fl, set);
        AddLayerLanguages(sessionLayer, set);
        AddLayerLanguages(policyLayer, set);
        return set;
    }

    private static void AddLayerLanguages(ConfigurationLayerData layer, HashSet<string> set)
    {
        for (int i = 0; i < layer.LanguageBlocks.Count; i++)
        {
            foreach (var lang in layer.LanguageBlocks[i].LanguageIds)
                set.Add(lang);
        }
    }

    internal static string CanonicalFolderKey(string folderPath)
    {
        var normalized = NormalizePathForComparison(Path.GetFullPath(folderPath))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsLinux() ? normalized : normalized.ToLowerInvariant();
    }

    private static string NormalizeFolderPrefix(string folderPath)
    {
        var normalized = NormalizePathForComparison(Path.GetFullPath(folderPath))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return normalized + Path.DirectorySeparatorChar;
    }

    private static string NormalizePathForComparison(string path) =>
        Path.DirectorySeparatorChar == '\\' ? path.Replace('/', '\\') : path.Replace('\\', '/');
}
