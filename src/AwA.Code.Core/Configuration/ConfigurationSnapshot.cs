using System.Collections.Frozen;
using System.Runtime.CompilerServices;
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
    private readonly FrozenDictionary<string, ConfigurationLayerData> folderLayers;
    private readonly ConfigurationLayerData sessionLayer;
    private readonly ConfigurationLayerData policyLayer;

    private readonly FrozenDictionary<string, SettingDefinition> schemaDefinitions;
    private readonly FrozenDictionary<string, ConfigurationDefaultOverride[]> defaultOverridesByLanguage;
    private readonly FrozenLayerLookup userLookup;
    private readonly FrozenLayerLookup workspaceLookup;
    private readonly FrozenLayerLookup sessionLookup;
    private readonly FrozenLayerLookup policyLookup;
    private readonly ResolvedFolderEntry[] orderedFolders;

    private readonly FrozenSet<string> allKnownKeys;
    private readonly FrozenSet<string> allKnownLanguages;
    private readonly FrozenDictionary<string, string[]> sectionKeysByPrefix;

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
        this.folderLayers = folderLayers.Count > 0
            ? folderLayers.ToFrozenDictionary(StringComparer.Ordinal)
            : FrozenDictionary<string, ConfigurationLayerData>.Empty;
        WorkspaceFolders = workspaceFolders;
        this.sessionLayer = sessionLayer;
        this.policyLayer = policyLayer;
        Diagnostics = diagnostics;

        schemaDefinitions = schema.Definitions switch
        {
            FrozenDictionary<string, SettingDefinition> frozen => frozen,
            { Count: > 0 } => schema.Definitions.ToFrozenDictionary(StringComparer.Ordinal),
            _ => FrozenDictionary<string, SettingDefinition>.Empty,
        };
        defaultOverridesByLanguage = BuildDefaultOverridesByLanguage(schema.DefaultOverrides);

        userLookup = FrozenLayerLookup.Create(userLayer);
        workspaceLookup = FrozenLayerLookup.Create(workspaceLayer);
        sessionLookup = FrozenLayerLookup.Create(sessionLayer);
        policyLookup = FrozenLayerLookup.Create(policyLayer);

        orderedFolders = BuildResolvedFolders(workspaceFolders, this.folderLayers);

        if (ReferenceEquals(schemaDefinitions, BuiltInConfigurationDefinitions.DefaultFrozenDefinitions) &&
            schema.DefaultOverrides.Count == 0 &&
            AllLayerKeysContainedIn(schemaDefinitions, userLayer, workspaceLayer, this.folderLayers, sessionLayer, policyLayer))
        {
            allKnownKeys = BuiltInConfigurationDefinitions.DefaultAllKeys;
            sectionKeysByPrefix = BuiltInConfigurationDefinitions.DefaultSectionKeysByPrefix;
        }
        else
        {
            allKnownKeys = CollectAllKeys(schema, userLayer, workspaceLayer, this.folderLayers, sessionLayer, policyLayer);
            sectionKeysByPrefix = BuildSectionPrefixIndex(allKnownKeys);
        }
        allKnownLanguages = CollectAllLanguages(schema, userLayer, workspaceLayer, this.folderLayers, sessionLayer, policyLayer);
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
            FrozenDictionary<string, ConfigurationLayerData>.Empty,
            [],
            ConfigurationLayerData.Empty("layer:session"),
            ConfigurationLayerData.Empty("layer:policy"),
            []);

    public WorkspaceFolderDescriptor? ResolveOwningFolder(Uri? resource)
    {
        int idx = ResolveOwningFolderIndex(resource);
        return idx >= 0 ? orderedFolders[idx].Descriptor : null;
    }

    public string? ResolveOwningFolderKey(Uri? resource)
    {
        int idx = ResolveOwningFolderIndex(resource);
        return idx >= 0 ? orderedFolders[idx].CanonicalKey : null;
    }

    public T? Get<T>(string key, Uri? resource = null, string? languageId = null, T? fallback = default)
    {
        if (!TryGetRaw(key, out var raw, resource, languageId))
            return fallback;

        return TryExtractTypedValue(raw, out T? extracted)
            ? extracted
            : fallback;
    }

    private static bool TryExtractTypedValue<T>(JsonElement raw, out T? value)
    {
        value = default;

        if (typeof(T) == typeof(JsonElement))
        {
            var cloned = raw.Clone();
            value = Unsafe.As<JsonElement, T>(ref cloned);
            return true;
        }

        if (raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;

        if (typeof(T) == typeof(JsonElement?))
        {
            JsonElement? cloned = raw.Clone();
            value = Unsafe.As<JsonElement?, T>(ref cloned);
            return true;
        }

        if (typeof(T) == typeof(string))
        {
            if (raw.ValueKind == JsonValueKind.String)
            {
                string s = raw.GetString()!;
                value = Unsafe.As<string, T>(ref s);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(bool))
        {
            if (raw.ValueKind == JsonValueKind.True)
            {
                bool b = true;
                value = Unsafe.As<bool, T>(ref b);
                return true;
            }
            if (raw.ValueKind == JsonValueKind.False)
            {
                bool b = false;
                value = Unsafe.As<bool, T>(ref b);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(bool?))
        {
            if (raw.ValueKind == JsonValueKind.True)
            {
                bool? b = true;
                value = Unsafe.As<bool?, T>(ref b);
                return true;
            }
            if (raw.ValueKind == JsonValueKind.False)
            {
                bool? b = false;
                value = Unsafe.As<bool?, T>(ref b);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(int))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out var i))
            {
                value = Unsafe.As<int, T>(ref i);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(int?))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out var i))
            {
                int? ni = i;
                value = Unsafe.As<int?, T>(ref ni);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(long))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt64(out var l))
            {
                value = Unsafe.As<long, T>(ref l);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(long?))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt64(out var l))
            {
                long? nl = l;
                value = Unsafe.As<long?, T>(ref nl);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(double))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var d))
            {
                value = Unsafe.As<double, T>(ref d);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(double?))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var d))
            {
                double? nd = d;
                value = Unsafe.As<double?, T>(ref nd);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(float))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetSingle(out var f))
            {
                value = Unsafe.As<float, T>(ref f);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(float?))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetSingle(out var f))
            {
                float? nf = f;
                value = Unsafe.As<float?, T>(ref nf);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(decimal))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDecimal(out var m))
            {
                value = Unsafe.As<decimal, T>(ref m);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(decimal?))
        {
            if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDecimal(out var m))
            {
                decimal? nm = m;
                value = Unsafe.As<decimal?, T>(ref nm);
                return true;
            }
            return false;
        }

        if (typeof(T) == typeof(string[]) ||
            typeof(T) == typeof(IReadOnlyList<string>) ||
            typeof(T) == typeof(IList<string>) ||
            typeof(T) == typeof(IEnumerable<string>) ||
            typeof(T) == typeof(List<string>))
        {
            if (raw.ValueKind != JsonValueKind.Array)
                return false;

            int len = raw.GetArrayLength();
            if (typeof(T) == typeof(List<string>))
            {
                var list = new List<string>(len);
                foreach (var item in raw.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        list.Add(item.GetString()!);
                    else if (item.ValueKind == JsonValueKind.Null)
                        list.Add(null!);
                    else
                        return false;
                }
                value = (T)(object)list;
                return true;
            }

            var arr = new string[len];
            int idx = 0;
            foreach (var item in raw.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    arr[idx++] = item.GetString()!;
                else if (item.ValueKind == JsonValueKind.Null)
                    arr[idx++] = null!;
                else
                    return false;
            }
            value = (T)(object)arr;
            return true;
        }

        if (typeof(T) == typeof(int[]) ||
            typeof(T) == typeof(IReadOnlyList<int>) ||
            typeof(T) == typeof(List<int>))
        {
            if (raw.ValueKind != JsonValueKind.Array)
                return false;

            int len = raw.GetArrayLength();
            if (typeof(T) == typeof(List<int>))
            {
                var list = new List<int>(len);
                foreach (var item in raw.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var iv))
                        return false;
                    list.Add(iv);
                }
                value = (T)(object)list;
                return true;
            }

            var arr = new int[len];
            int idx = 0;
            foreach (var item in raw.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var iv))
                    return false;
                arr[idx++] = iv;
            }
            value = (T)(object)arr;
            return true;
        }

        if (typeof(T) == typeof(Dictionary<string, string>) ||
            typeof(T) == typeof(IReadOnlyDictionary<string, string>) ||
            typeof(T) == typeof(IDictionary<string, string>))
        {
            if (raw.ValueKind != JsonValueKind.Object)
                return false;

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in raw.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    dict[prop.Name] = prop.Value.GetString()!;
                else if (prop.Value.ValueKind == JsonValueKind.Null)
                    dict[prop.Name] = null!;
                else
                    return false;
            }
            value = (T)(object)dict;
            return true;
        }

        if (typeof(T) == typeof(Dictionary<string, bool>) ||
            typeof(T) == typeof(IReadOnlyDictionary<string, bool>) ||
            typeof(T) == typeof(IDictionary<string, bool>))
        {
            if (raw.ValueKind != JsonValueKind.Object)
                return false;

            var dict = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var prop in raw.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.True)
                    dict[prop.Name] = true;
                else if (prop.Value.ValueKind == JsonValueKind.False)
                    dict[prop.Name] = false;
                else
                    return false;
            }
            value = (T)(object)dict;
            return true;
        }

        if (typeof(T) == typeof(Dictionary<string, JsonElement>) ||
            typeof(T) == typeof(IReadOnlyDictionary<string, JsonElement>) ||
            typeof(T) == typeof(IDictionary<string, JsonElement>))
        {
            if (raw.ValueKind != JsonValueKind.Object)
                return false;

            var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in raw.EnumerateObject())
                dict[prop.Name] = prop.Value.Clone();
            value = (T)(object)dict;
            return true;
        }

        if (typeof(T) == typeof(JsonNode))
        {
            var node = JsonNode.Parse(raw.GetRawText());
            if (node is null)
                return false;
            value = (T)(object)node;
            return true;
        }

        return false;
    }

    public bool TryGetRaw(string key, out JsonElement value, Uri? resource = null, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        string? normalizedLang = NormalizeLanguageIdFast(languageId);
        int folderIndex = ResolveOwningFolderIndex(resource);

        if (TryResolveEffectiveValueCore(key, folderIndex, normalizedLang, out value))
            return true;

        // Support VS Code section lookup (e.g. GetSection("editor") -> nested object of all "editor.*" keys).
        if (!sectionKeysByPrefix.TryGetValue(key, out var candidateKeys))
        {
            value = default;
            return false;
        }

        int prefixLen = key.Length + 1;
        JsonObject? sectionObj = null;
        for (int i = 0; i < candidateKeys.Length; i++)
        {
            var candidateKey = candidateKeys[i];
            if (!TryResolveEffectiveValueCore(candidateKey, folderIndex, normalizedLang, out var leaf))
                continue;

            sectionObj ??= [];
            InsertDotPath(sectionObj, candidateKey.AsSpan(prefixLen), leaf);
        }

        if (sectionObj is not null)
        {
            value = AotJson.Element(sectionObj);
            return true;
        }

        value = default;
        return false;
    }

    public ConfigurationInspectionResult Inspect(string key, Uri? resource = null, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        schemaDefinitions.TryGetValue(key, out var def);
        bool isUnknown = def is null;
        string? normalizedLang = NormalizeLanguageIdFast(languageId);

        int folderIndex = ResolveOwningFolderIndex(resource);
        WorkspaceFolderDescriptor? matchedFolder = folderIndex >= 0 ? orderedFolders[folderIndex].Descriptor : null;
        ConfigurationLayerData? folderData = folderIndex >= 0 ? orderedFolders[folderIndex].LayerData : null;
        bool hasFolderLookup = folderIndex >= 0 && orderedFolders[folderIndex].HasLayerData;

        bool allowWorkspace = def is null || def.AllowsWorkspaceOverride;
        bool allowFolder = def is null || def.AllowsFolderOverride;
        bool allowLanguage = def is null || def.AllowsLanguageOverride;
        bool trustBlocked = !IsWorkspaceTrusted && def is { RequiresTrust: true };

        JsonElement? defaultValue = def?.DefaultValue;
        JsonElement? userValue = TryGetValidatedBase(in userLookup, key, def);

        JsonElement? rawWorkspaceValue = TryGetValidatedBase(in workspaceLookup, key, def);
        JsonElement? rawFolderValue = hasFolderLookup
            ? TryGetValidatedBase(in orderedFolders[folderIndex].Lookup, key, def)
            : null;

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
            userLangValue = TryGetValidatedLanguage(in userLookup, key, normalizedLang, def);

            var rawWsLang = TryGetValidatedLanguage(in workspaceLookup, key, normalizedLang, def);
            if (rawWsLang is not null && allowWorkspace)
            {
                if (trustBlocked)
                    restrictedHit = true;
                else
                    workspaceLangValue = rawWsLang;
            }

            if (hasFolderLookup)
            {
                var rawFolderLang = TryGetValidatedLanguage(in orderedFolders[folderIndex].Lookup, key, normalizedLang, def);
                if (rawFolderLang is not null && allowFolder)
                {
                    if (trustBlocked)
                        restrictedHit = true;
                    else
                        folderLangValue = rawFolderLang;
                }
            }
        }

        JsonElement? sessionValue = TryGetValidatedBase(in sessionLookup, key, def);
        JsonElement? sessionLangValue = normalizedLang is not null && allowLanguage
            ? TryGetValidatedLanguage(in sessionLookup, key, normalizedLang, def)
            : null;

        JsonElement? policyValue = TryGetValidatedBase(in policyLookup, key, def);
        JsonElement? policyLangValue = normalizedLang is not null && allowLanguage
            ? TryGetValidatedLanguage(in policyLookup, key, normalizedLang, def)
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

    internal bool TryResolveEffectiveValue(
        string key,
        string? languageId,
        int folderIndex,
        out JsonElement value)
    {
        string? normalizedLang = NormalizeLanguageIdFast(languageId);
        return TryResolveEffectiveValueCore(key, folderIndex, normalizedLang, out value);
    }

    private bool TryResolveEffectiveValueCore(
        string key,
        int folderIndex,
        string? normalizedLang,
        out JsonElement effectiveValue)
    {
        schemaDefinitions.TryGetValue(key, out var def);

        bool allowWorkspace = def is null || def.AllowsWorkspaceOverride;
        bool allowFolder = def is null || def.AllowsFolderOverride;
        bool allowLanguage = def is null || def.AllowsLanguageOverride;
        bool trustBlocked = !IsWorkspaceTrusted && def is { RequiresTrust: true };

        JsonElement? effective = def?.DefaultValue;

        if (TryGetValidatedBase(in userLookup, key, def) is { } userVal)
            effective = MergeValues(effective, userVal, def);

        if (allowWorkspace && !trustBlocked && TryGetValidatedBase(in workspaceLookup, key, def) is { } wsVal)
            effective = MergeValues(effective, wsVal, def);

        bool hasFolderLookup = (uint)folderIndex < (uint)orderedFolders.Length && orderedFolders[folderIndex].HasLayerData;
        if (hasFolderLookup && allowFolder && !trustBlocked &&
            TryGetValidatedBase(in orderedFolders[folderIndex].Lookup, key, def) is { } folderVal)
        {
            effective = MergeValues(effective, folderVal, def);
        }

        if (normalizedLang is not null && allowLanguage && allKnownLanguages.Count > 0)
        {
            if (TryGetValidatedDefaultLanguage(key, normalizedLang, def) is { } defLangVal)
                effective = MergeValues(effective, defLangVal, def);

            if (TryGetValidatedLanguage(in userLookup, key, normalizedLang, def) is { } userLangVal)
                effective = MergeValues(effective, userLangVal, def);

            if (allowWorkspace && !trustBlocked &&
                TryGetValidatedLanguage(in workspaceLookup, key, normalizedLang, def) is { } wsLangVal)
            {
                effective = MergeValues(effective, wsLangVal, def);
            }

            if (hasFolderLookup && allowFolder && !trustBlocked &&
                TryGetValidatedLanguage(in orderedFolders[folderIndex].Lookup, key, normalizedLang, def) is { } folderLangVal)
            {
                effective = MergeValues(effective, folderLangVal, def);
            }
        }

        if (TryGetValidatedBase(in sessionLookup, key, def) is { } sessionVal)
            effective = MergeValues(effective, sessionVal, def);

        if (normalizedLang is not null && allowLanguage && sessionLookup.HasLanguageBlocks &&
            TryGetValidatedLanguage(in sessionLookup, key, normalizedLang, def) is { } sessionLangVal)
        {
            effective = MergeValues(effective, sessionLangVal, def);
        }

        if (TryGetValidatedBase(in policyLookup, key, def) is { } policyVal)
            effective = MergeValues(effective, policyVal, def);

        if (normalizedLang is not null && allowLanguage && policyLookup.HasLanguageBlocks &&
            TryGetValidatedLanguage(in policyLookup, key, normalizedLang, def) is { } policyLangVal)
        {
            effective = MergeValues(effective, policyLangVal, def);
        }

        if (effective is { } resolved)
        {
            effectiveValue = resolved;
            return true;
        }

        effectiveValue = default;
        return false;
    }

    // Uri.LocalPath and GetFullPath can allocate on Windows. Snapshots are immutable;
    // keep only the last resource and publish its result as one atomic reference.
    private sealed record FolderMatch(Uri Resource, int Index);
    private FolderMatch? lastFolderMatch;

    private int ResolveOwningFolderIndex(Uri? resource)
    {
        if (resource is null || orderedFolders.Length == 0 || !resource.IsFile)
            return -1;

        if (Volatile.Read(ref lastFolderMatch) is { } hit && ReferenceEquals(resource, hit.Resource))
            return hit.Index;
        int index = FindOwningFolderIndex(resource);
        Volatile.Write(ref lastFolderMatch, new FolderMatch(resource, index));
        return index;
    }

    private int FindOwningFolderIndex(Uri resource)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(resource.LocalPath);
        }
        catch
        {
            return -1;
        }

        string normalizedFile = NormalizePathForComparison(fullPath);
        var fileSpan = normalizedFile.AsSpan();

        for (int i = 0; i < orderedFolders.Length; i++)
        {
            ref readonly var entry = ref orderedFolders[i];
            if (fileSpan.Equals(entry.NormalizedPath.AsSpan(), PathComparison) ||
                fileSpan.StartsWith(entry.NormalizedPrefix.AsSpan(), PathComparison))
            {
                return i;
            }
        }

        return -1;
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
        //    without allocating ConfigurationInspectionResult, ConfigurationValueSource, or CollectLanguagesForKey.
        foreach (var key in candidateKeys)
        {
            if (HasBaseLayerDifferenceFast(previous, current, key))
                affectedBase.Add(key);
        }

        // 2. Language-specific (no folder) diff — detects effective and per-layer language override changes.
        foreach (var lang in candidateLangs)
        {
            string? normalizedLang = NormalizeLanguageIdFast(lang);
            HashSet<string>? changedForLang = null;
            foreach (var key in candidateKeys)
            {
                if (HasLanguageLayerDifferenceFast(previous, current, key, normalizedLang))
                {
                    changedForLang ??= [with(StringComparer.Ordinal)];
                    changedForLang.Add(key);
                }
            }

            if (changedForLang is { Count: > 0 })
                affectedLangs[lang] = changedForLang;
        }

        // 3. Per-folder (base + language) diff — resolves folder indices once per folder without Path.GetFullPath.
        if (previous.orderedFolders.Length > 0 || current.orderedFolders.Length > 0)
        {
            var folderIndices = new Dictionary<string, (int PrevIndex, int CurrIndex)>(
                previous.orderedFolders.Length + current.orderedFolders.Length,
                StringComparer.Ordinal);
            for (int i = 0; i < previous.orderedFolders.Length; i++)
                folderIndices[previous.orderedFolders[i].CanonicalKey] = (i, -1);
            for (int i = 0; i < current.orderedFolders.Length; i++)
            {
                var fk = current.orderedFolders[i].CanonicalKey;
                folderIndices[fk] = folderIndices.TryGetValue(fk, out var existing)
                    ? (existing.PrevIndex, i)
                    : (-1, i);
            }

            foreach (var (folderKey, (prevIdx, currIdx)) in folderIndices)
            {
                HashSet<string>? changedForFolder = null;
                foreach (var key in candidateKeys)
                {
                    bool prevHasEff = previous.TryResolveEffectiveValue(key, languageId: null, prevIdx, out var prevEff);
                    bool currHasEff = current.TryResolveEffectiveValue(key, languageId: null, currIdx, out var currEff);
                    if (!AreResolvedValuesEqual(prevHasEff, prevEff, currHasEff, currEff) ||
                        !JsonElementEquality.AreEqual(
                            previous.TryGetEffectiveFolderBase(key, prevIdx),
                            current.TryGetEffectiveFolderBase(key, currIdx)))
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
                    string? normalizedLang = NormalizeLanguageIdFast(lang);
                    HashSet<string>? changedForFolderLang = null;
                    foreach (var key in candidateKeys)
                    {
                        bool prevHasEff = previous.TryResolveEffectiveValueCore(key, prevIdx, normalizedLang, out var prevEff);
                        bool currHasEff = current.TryResolveEffectiveValueCore(key, currIdx, normalizedLang, out var currEff);
                        if (!AreResolvedValuesEqual(prevHasEff, prevEff, currHasEff, currEff) ||
                            !JsonElementEquality.AreEqual(
                                previous.TryGetEffectiveFolderLanguage(key, normalizedLang, prevIdx),
                                current.TryGetEffectiveFolderLanguage(key, normalizedLang, currIdx)))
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

    private static bool AreResolvedValuesEqual(bool hasA, JsonElement a, bool hasB, JsonElement b)
    {
        if (hasA != hasB)
            return false;
        return !hasA || JsonElementEquality.AreEqual(a, b);
    }

    private static bool HasBaseLayerDifferenceFast(
        ConfigurationSnapshot previous,
        ConfigurationSnapshot current,
        string key)
    {
        bool prevHasEff = previous.TryResolveEffectiveValue(key, languageId: null, folderIndex: -1, out var prevEff);
        bool currHasEff = current.TryResolveEffectiveValue(key, languageId: null, folderIndex: -1, out var currEff);
        if (!AreResolvedValuesEqual(prevHasEff, prevEff, currHasEff, currEff))
            return true;

        previous.schemaDefinitions.TryGetValue(key, out var prevDef);
        current.schemaDefinitions.TryGetValue(key, out var currDef);

        if (!JsonElementEquality.AreEqual(prevDef?.DefaultValue, currDef?.DefaultValue))
            return true;
        if (!JsonElementEquality.AreEqual(
                TryGetValidatedBase(in previous.userLookup, key, prevDef),
                TryGetValidatedBase(in current.userLookup, key, currDef)))
            return true;
        if (!JsonElementEquality.AreEqual(
                previous.TryGetEffectiveWorkspaceBase(key, prevDef),
                current.TryGetEffectiveWorkspaceBase(key, currDef)))
            return true;
        if (!JsonElementEquality.AreEqual(
                TryGetValidatedBase(in previous.sessionLookup, key, prevDef),
                TryGetValidatedBase(in current.sessionLookup, key, currDef)))
            return true;
        return !JsonElementEquality.AreEqual(
            TryGetValidatedBase(in previous.policyLookup, key, prevDef),
            TryGetValidatedBase(in current.policyLookup, key, currDef));
    }

    private static bool HasLanguageLayerDifferenceFast(
        ConfigurationSnapshot previous,
        ConfigurationSnapshot current,
        string key,
        string? normalizedLang)
    {
        bool prevHasEff = previous.TryResolveEffectiveValueCore(key, folderIndex: -1, normalizedLang, out var prevEff);
        bool currHasEff = current.TryResolveEffectiveValueCore(key, folderIndex: -1, normalizedLang, out var currEff);
        if (!AreResolvedValuesEqual(prevHasEff, prevEff, currHasEff, currEff))
            return true;

        if (normalizedLang is null)
            return false;

        previous.schemaDefinitions.TryGetValue(key, out var prevDef);
        current.schemaDefinitions.TryGetValue(key, out var currDef);

        bool prevAllowLang = prevDef is null || prevDef.AllowsLanguageOverride;
        bool currAllowLang = currDef is null || currDef.AllowsLanguageOverride;

        JsonElement? prevDefLang = prevAllowLang ? previous.TryGetValidatedDefaultLanguage(key, normalizedLang, prevDef) : null;
        JsonElement? currDefLang = currAllowLang ? current.TryGetValidatedDefaultLanguage(key, normalizedLang, currDef) : null;
        if (!JsonElementEquality.AreEqual(prevDefLang, currDefLang))
            return true;

        JsonElement? prevUserLang = prevAllowLang ? TryGetValidatedLanguage(in previous.userLookup, key, normalizedLang, prevDef) : null;
        JsonElement? currUserLang = currAllowLang ? TryGetValidatedLanguage(in current.userLookup, key, normalizedLang, currDef) : null;
        if (!JsonElementEquality.AreEqual(prevUserLang, currUserLang))
            return true;

        JsonElement? prevWsLang = prevAllowLang ? previous.TryGetEffectiveWorkspaceLanguage(key, normalizedLang, prevDef) : null;
        JsonElement? currWsLang = currAllowLang ? current.TryGetEffectiveWorkspaceLanguage(key, normalizedLang, currDef) : null;
        if (!JsonElementEquality.AreEqual(prevWsLang, currWsLang))
            return true;

        JsonElement? prevSessLang = prevAllowLang ? TryGetValidatedLanguage(in previous.sessionLookup, key, normalizedLang, prevDef) : null;
        JsonElement? currSessLang = currAllowLang ? TryGetValidatedLanguage(in current.sessionLookup, key, normalizedLang, currDef) : null;
        if (!JsonElementEquality.AreEqual(prevSessLang, currSessLang))
            return true;

        JsonElement? prevPolLang = prevAllowLang ? TryGetValidatedLanguage(in previous.policyLookup, key, normalizedLang, prevDef) : null;
        JsonElement? currPolLang = currAllowLang ? TryGetValidatedLanguage(in current.policyLookup, key, normalizedLang, currDef) : null;
        return !JsonElementEquality.AreEqual(prevPolLang, currPolLang);
    }

    private JsonElement? TryGetEffectiveWorkspaceBase(string key, SettingDefinition? def)
    {
        if (def is not null && (!def.AllowsWorkspaceOverride || (!IsWorkspaceTrusted && def.RequiresTrust)))
            return null;
        return TryGetValidatedBase(in workspaceLookup, key, def);
    }

    private JsonElement? TryGetEffectiveWorkspaceLanguage(string key, string normalizedLang, SettingDefinition? def)
    {
        if (def is not null && (!def.AllowsWorkspaceOverride || (!IsWorkspaceTrusted && def.RequiresTrust)))
            return null;
        return TryGetValidatedLanguage(in workspaceLookup, key, normalizedLang, def);
    }

    private JsonElement? TryGetEffectiveFolderBase(string key, int folderIndex)
    {
        if ((uint)folderIndex >= (uint)orderedFolders.Length || !orderedFolders[folderIndex].HasLayerData)
            return null;

        schemaDefinitions.TryGetValue(key, out var def);
        if (def is not null && (!def.AllowsFolderOverride || (!IsWorkspaceTrusted && def.RequiresTrust)))
            return null;

        return TryGetValidatedBase(in orderedFolders[folderIndex].Lookup, key, def);
    }

    private JsonElement? TryGetEffectiveFolderLanguage(string key, string? normalizedLang, int folderIndex)
    {
        if (normalizedLang is null ||
            (uint)folderIndex >= (uint)orderedFolders.Length ||
            !orderedFolders[folderIndex].HasLayerData)
        {
            return null;
        }

        schemaDefinitions.TryGetValue(key, out var def);
        if (def is not null &&
            (!def.AllowsLanguageOverride || !def.AllowsFolderOverride || (!IsWorkspaceTrusted && def.RequiresTrust)))
        {
            return null;
        }

        return TryGetValidatedLanguage(in orderedFolders[folderIndex].Lookup, key, normalizedLang, def);
    }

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

        List<ConfigurationFolderModelProjection> folderProjections = [with(capacity: WorkspaceFolders.Count)];
        for (int i = 0; i < WorkspaceFolders.Count; i++)
        {
            var folder = WorkspaceFolders[i];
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

        var sortedKeys = SortSetToArray(allKeys);
        var sortedOverrides = langMap
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => new KeyValuePair<string, IReadOnlyList<string>>(
                kv.Key,
                SortSetToArray(kv.Value)))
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

        List<ExtensionFolderConfigurationData> folders = [with(capacity: WorkspaceFolders.Count)];
        for (int i = 0; i < WorkspaceFolders.Count; i++)
        {
            var folder = WorkspaceFolders[i];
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
        var overrides = hostChange.Overrides.Count == 0
            ? []
            : new ExtensionConfigurationLanguageChange[hostChange.Overrides.Count];
        for (int i = 0; i < hostChange.Overrides.Count; i++)
        {
            var kv = hostChange.Overrides[i];
            overrides[i] = new ExtensionConfigurationLanguageChange(kv.Key, kv.Value);
        }
        return new ExtensionConfigurationChange(hostChange.Keys, overrides);
    }

    private ExtensionConfigurationModelData BuildExtensionLayerModel(ConfigurationLayerData layer, ConfigurationLayer kind)
    {
        var values = new Dictionary<string, JsonElement>(layer.Values.Count, StringComparer.Ordinal);
        foreach (var (k, v) in layer.Values)
        {
            if (IsPermittedInLayer(k, v, kind, isLanguageOverride: false))
                values[k] = v.Clone();
        }

        List<ExtensionConfigurationOverride>? overrides = null;
        for (int i = 0; i < layer.LanguageBlocks.Count; i++)
        {
            var block = layer.LanguageBlocks[i];
            var ovValues = new Dictionary<string, JsonElement>(block.Values.Count, StringComparer.Ordinal);
            foreach (var (k, v) in block.Values)
            {
                if (IsPermittedInLayer(k, v, kind, isLanguageOverride: true))
                    ovValues[k] = v.Clone();
            }

            if (ovValues.Count > 0)
            {
                overrides ??= [with(capacity: layer.LanguageBlocks.Count)];
                overrides.Add(new ExtensionConfigurationOverride(block.LanguageIds, ovValues));
            }
        }

        return new ExtensionConfigurationModelData(values, overrides ?? []);
    }

    private ConfigurationLayerData MergeSessionAndPolicyLayers()
    {
        var mergedValues = new Dictionary<string, JsonElement>(
            sessionLayer.Values.Count + policyLayer.Values.Count,
            StringComparer.Ordinal);
        foreach (var (k, v) in sessionLayer.Values)
            mergedValues[k] = v;
        foreach (var (k, v) in policyLayer.Values)
            mergedValues[k] = v;

        List<ConfigurationLanguageBlock> mergedBlocks =
            [with(capacity: sessionLayer.LanguageBlocks.Count + policyLayer.LanguageBlocks.Count),
             .. sessionLayer.LanguageBlocks,
             .. policyLayer.LanguageBlocks];

        return new ConfigurationLayerData(mergedValues, mergedBlocks, [], "layer:policy+session");
    }

    private ConfigurationModelProjection BuildDefaultsProjection()
    {
        var contents = new JsonObject();
        List<string> keys = [with(capacity: Schema.Definitions.Count)];
        foreach (var def in Schema.Definitions.Values.OrderBy(static d => d.Key, StringComparer.Ordinal))
        {
            if (def.DefaultValue is not { } val)
                continue;
            if (InsertDotPath(contents, def.Key.AsSpan(), val))
                keys.Add(def.Key);
        }

        List<ConfigurationOverrideProjection> overrides = [with(capacity: Schema.DefaultOverrides.Count)];
        foreach (var defOverride in Schema.DefaultOverrides)
        {
            var ovContents = new JsonObject();
            List<string> ovKeys = [with(capacity: defOverride.Values.Count)];
            foreach (var (k, v) in defOverride.Values.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                schemaDefinitions.TryGetValue(k, out var def);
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
        List<string> keys = [with(capacity: layer.Values.Count)];

        foreach (var (k, v) in layer.Values.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!IsPermittedInLayer(k, v, kind, isLanguageOverride: false))
                continue;
            if (InsertDotPath(contents, k.AsSpan(), v))
                keys.Add(k);
        }

        List<ConfigurationOverrideProjection> overrides = [with(capacity: layer.LanguageBlocks.Count)];
        foreach (var block in layer.LanguageBlocks)
        {
            var ovContents = new JsonObject();
            List<string> ovKeys = [with(capacity: block.Values.Count)];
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

    private ConfigurationModelProjection BuildMergedSessionAndPolicyProjection() =>
        BuildLayerProjection(MergeSessionAndPolicyLayers(), ConfigurationLayer.Policy);

    private bool IsPermittedInLayer(string key, JsonElement value, ConfigurationLayer layer, bool isLanguageOverride)
    {
        if (schemaDefinitions.TryGetValue(key, out var def))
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

    private static JsonElement? TryGetValidatedBase(in FrozenLayerLookup lookup, string key, SettingDefinition? def)
    {
        if (!lookup.Values.TryGetValue(key, out var val))
            return null;
        if (def is not null && !def.TryValidate(val, out _))
            return null;
        return val;
    }

    private static JsonElement? TryGetValidatedLanguage(
        in FrozenLayerLookup lookup,
        string key,
        string normalizedLang,
        SettingDefinition? def)
    {
        if (!lookup.BlocksByLanguage.TryGetValue(normalizedLang, out var blocks))
            return null;

        JsonElement? effective = null;
        for (int i = 0; i < blocks.Length; i++)
        {
            if (!blocks[i].Values.TryGetValue(key, out var val))
                continue;
            if (def is not null && !def.TryValidate(val, out _))
                continue;

            effective = MergeValues(effective, val, def);
        }
        return effective;
    }

    private JsonElement? TryGetValidatedDefaultLanguage(string key, string normalizedLang, SettingDefinition? def)
    {
        if (!defaultOverridesByLanguage.TryGetValue(normalizedLang, out var overrides))
            return null;

        JsonElement? effective = null;
        for (int i = 0; i < overrides.Length; i++)
        {
            if (!overrides[i].Values.TryGetValue(key, out var val))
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
            return AotJson.Element(merged);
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
            return AotJson.Element(merged);
        }

        return higher;
    }

    private IReadOnlyList<string> CollectLanguagesForKey(string key, ConfigurationLayerData? folderData)
    {
        if (allKnownLanguages.Count == 0)
            return [];

        HashSet<string>? langs = null;

        void ScanBlocks(IReadOnlyList<ConfigurationLanguageBlock> blocks)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                if (!blocks[i].Values.ContainsKey(key))
                    continue;
                langs ??= [with(StringComparer.Ordinal)];
                var langIds = blocks[i].LanguageIds;
                for (int j = 0; j < langIds.Count; j++)
                    langs.Add(langIds[j]);
            }
        }

        var defaultOverrides = Schema.DefaultOverrides;
        for (int i = 0; i < defaultOverrides.Count; i++)
        {
            if (!defaultOverrides[i].Values.ContainsKey(key))
                continue;
            langs ??= [with(StringComparer.Ordinal)];
            var langIds = defaultOverrides[i].LanguageIds;
            for (int j = 0; j < langIds.Count; j++)
                langs.Add(langIds[j]);
        }

        ScanBlocks(userLayer.LanguageBlocks);
        ScanBlocks(workspaceLayer.LanguageBlocks);
        if (folderData is not null)
            ScanBlocks(folderData.LanguageBlocks);
        ScanBlocks(sessionLayer.LanguageBlocks);
        ScanBlocks(policyLayer.LanguageBlocks);

        return langs is null ? [] : SortSetToArray(langs);
    }

    private static string[] SortSetToArray(HashSet<string> set)
    {
        if (set.Count == 0)
            return [];

        var arr = new string[set.Count];
        set.CopyTo(arr);
        if (arr.Length > 1)
            Array.Sort(arr, StringComparer.Ordinal);
        return arr;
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

    private static string? NormalizeLanguageIdFast(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return null;

        if (!char.IsWhiteSpace(languageId[0]) && !char.IsWhiteSpace(languageId[^1]))
        {
            bool needsLower = false;
            for (int i = 0; i < languageId.Length; i++)
            {
                char c = languageId[i];
                if (char.IsUpper(c))
                {
                    needsLower = true;
                    break;
                }
            }

            if (!needsLower)
                return languageId;
        }

        return ConfigurationKeyRules.NormalizeLanguageId(languageId);
    }

    private static FrozenDictionary<string, ConfigurationDefaultOverride[]> BuildDefaultOverridesByLanguage(
        IReadOnlyList<ConfigurationDefaultOverride> overrides)
    {
        if (overrides.Count == 0)
            return FrozenDictionary<string, ConfigurationDefaultOverride[]>.Empty;

        var byLang = new Dictionary<string, List<ConfigurationDefaultOverride>>(StringComparer.Ordinal);
        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            for (int j = 0; j < ov.LanguageIds.Count; j++)
            {
                var lang = ov.LanguageIds[j];
                if (!byLang.TryGetValue(lang, out var list))
                {
                    list = [with(capacity: 2)];
                    byLang[lang] = list;
                }
                if (list.Count == 0 || !ReferenceEquals(list[^1], ov))
                    list.Add(ov);
            }
        }

        return byLang.Count > 0
            ? byLang.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.Ordinal)
            : FrozenDictionary<string, ConfigurationDefaultOverride[]>.Empty;
    }

    private static ResolvedFolderEntry[] BuildResolvedFolders(
        IReadOnlyList<WorkspaceFolderDescriptor> workspaceFolders,
        FrozenDictionary<string, ConfigurationLayerData> folderLayers)
    {
        if (workspaceFolders.Count == 0)
            return [];

        var entries = new ResolvedFolderEntry[workspaceFolders.Count];
        for (int i = 0; i < workspaceFolders.Count; i++)
        {
            var folder = workspaceFolders[i];
            string normalizedPath = NormalizePathForComparison(Path.GetFullPath(folder.FullPath))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedPrefix = normalizedPath + Path.DirectorySeparatorChar;
            string canonicalKey = OperatingSystem.IsLinux() ? normalizedPath : normalizedPath.ToLowerInvariant();
            bool hasLayer = folderLayers.TryGetValue(canonicalKey, out var layerData);
            entries[i] = new ResolvedFolderEntry(
                folder,
                normalizedPath,
                normalizedPrefix,
                canonicalKey,
                layerData,
                hasLayer ? FrozenLayerLookup.Create(layerData!) : FrozenLayerLookup.Empty,
                hasLayer);
        }

        Array.Sort(entries, static (a, b) =>
        {
            int lenCmp = b.NormalizedPrefix.Length.CompareTo(a.NormalizedPrefix.Length);
            return lenCmp != 0 ? lenCmp : StringComparer.Ordinal.Compare(a.Descriptor.FullPath, b.Descriptor.FullPath);
        });
        return entries;
    }

    private static bool AllLayerKeysContainedIn(
        FrozenDictionary<string, SettingDefinition> known,
        ConfigurationLayerData userLayer,
        ConfigurationLayerData workspaceLayer,
        FrozenDictionary<string, ConfigurationLayerData> folderLayers,
        ConfigurationLayerData sessionLayer,
        ConfigurationLayerData policyLayer)
    {
        if (!LayerKeysContainedIn(userLayer, known) ||
            !LayerKeysContainedIn(workspaceLayer, known) ||
            !LayerKeysContainedIn(sessionLayer, known) ||
            !LayerKeysContainedIn(policyLayer, known))
        {
            return false;
        }

        foreach (var fl in folderLayers.Values)
        {
            if (!LayerKeysContainedIn(fl, known))
                return false;
        }

        return true;
    }

    private static bool LayerKeysContainedIn(ConfigurationLayerData layer, FrozenDictionary<string, SettingDefinition> known)
    {
        foreach (var key in layer.Values.Keys)
        {
            if (!known.ContainsKey(key))
                return false;
        }

        for (int i = 0; i < layer.LanguageBlocks.Count; i++)
        {
            foreach (var key in layer.LanguageBlocks[i].Values.Keys)
            {
                if (!known.ContainsKey(key))
                    return false;
            }
        }

        return true;
    }

    private static FrozenSet<string> CollectAllKeys(
        ConfigurationSchemaSnapshot schema,
        ConfigurationLayerData userLayer,
        ConfigurationLayerData workspaceLayer,
        FrozenDictionary<string, ConfigurationLayerData> folderLayers,
        ConfigurationLayerData sessionLayer,
        ConfigurationLayerData policyLayer)
    {
        HashSet<string> set = [with(capacity: schema.Definitions.Count + userLayer.Values.Count, comparer: StringComparer.Ordinal)];
        foreach (var key in schema.Definitions.Keys)
            set.Add(key);
        for (int i = 0; i < schema.DefaultOverrides.Count; i++)
        {
            foreach (var key in schema.DefaultOverrides[i].Values.Keys)
                set.Add(key);
        }

        AddLayerKeys(userLayer, set);
        AddLayerKeys(workspaceLayer, set);
        foreach (var fl in folderLayers.Values)
            AddLayerKeys(fl, set);
        AddLayerKeys(sessionLayer, set);
        AddLayerKeys(policyLayer, set);
        return set.Count > 0 ? set.ToFrozenSet(StringComparer.Ordinal) : FrozenSet<string>.Empty;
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

    private static FrozenSet<string> CollectAllLanguages(
        ConfigurationSchemaSnapshot schema,
        ConfigurationLayerData userLayer,
        ConfigurationLayerData workspaceLayer,
        FrozenDictionary<string, ConfigurationLayerData> folderLayers,
        ConfigurationLayerData sessionLayer,
        ConfigurationLayerData policyLayer)
    {
        HashSet<string> set = [with(StringComparer.Ordinal)];
        for (int i = 0; i < schema.DefaultOverrides.Count; i++)
        {
            var langIds = schema.DefaultOverrides[i].LanguageIds;
            for (int j = 0; j < langIds.Count; j++)
                set.Add(langIds[j]);
        }

        AddLayerLanguages(userLayer, set);
        AddLayerLanguages(workspaceLayer, set);
        foreach (var fl in folderLayers.Values)
            AddLayerLanguages(fl, set);
        AddLayerLanguages(sessionLayer, set);
        AddLayerLanguages(policyLayer, set);
        return set.Count > 0 ? set.ToFrozenSet(StringComparer.Ordinal) : FrozenSet<string>.Empty;
    }

    private static void AddLayerLanguages(ConfigurationLayerData layer, HashSet<string> set)
    {
        for (int i = 0; i < layer.LanguageBlocks.Count; i++)
        {
            var langIds = layer.LanguageBlocks[i].LanguageIds;
            for (int j = 0; j < langIds.Count; j++)
                set.Add(langIds[j]);
        }
    }

    internal static FrozenDictionary<string, string[]> BuildSectionPrefixIndex(FrozenSet<string> keys)
    {
        if (keys.Count == 0)
            return FrozenDictionary<string, string[]>.Empty;

        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var mapLookup = map.GetAlternateLookup<ReadOnlySpan<char>>();

        foreach (var key in keys)
        {
            var span = key.AsSpan();
            int start = 0;
            while (start < span.Length)
            {
                int relDot = span[start..].IndexOf('.');
                if (relDot < 0)
                    break;

                int dotIdx = start + relDot;
                if (dotIdx > 0)
                {
                    var prefixSpan = span[..dotIdx];
                    if (!mapLookup.TryGetValue(prefixSpan, out var list))
                    {
                        list = [with(capacity: 4)];
                        map[prefixSpan.ToString()] = list;
                    }
                    list.Add(key);
                }

                start = dotIdx + 1;
            }
        }

        return map.Count > 0
            ? map.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.Ordinal)
            : FrozenDictionary<string, string[]>.Empty;
    }

    internal static string CanonicalFolderKey(string folderPath)
    {
        var normalized = NormalizePathForComparison(Path.GetFullPath(folderPath))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsLinux() ? normalized : normalized.ToLowerInvariant();
    }

    private static string NormalizePathForComparison(string path) =>
        Path.DirectorySeparatorChar == '\\' ? path.Replace('/', '\\') : path.Replace('\\', '/');

    private readonly struct FrozenLayerLookup(
        FrozenDictionary<string, JsonElement> values,
        FrozenDictionary<string, ConfigurationLanguageBlock[]> blocksByLanguage)
    {
        public static readonly FrozenLayerLookup Empty = new(
            FrozenDictionary<string, JsonElement>.Empty,
            FrozenDictionary<string, ConfigurationLanguageBlock[]>.Empty);

        public readonly FrozenDictionary<string, JsonElement> Values = values;
        public readonly FrozenDictionary<string, ConfigurationLanguageBlock[]> BlocksByLanguage = blocksByLanguage;

        public bool HasLanguageBlocks => BlocksByLanguage.Count > 0;

        public static FrozenLayerLookup Create(ConfigurationLayerData layer)
        {
            var frozenValues = layer.Values.Count > 0
                ? layer.Values.ToFrozenDictionary(StringComparer.Ordinal)
                : FrozenDictionary<string, JsonElement>.Empty;

            if (layer.LanguageBlocks.Count == 0)
                return new FrozenLayerLookup(frozenValues, FrozenDictionary<string, ConfigurationLanguageBlock[]>.Empty);

            var byLang = new Dictionary<string, List<ConfigurationLanguageBlock>>(StringComparer.Ordinal);
            for (int i = 0; i < layer.LanguageBlocks.Count; i++)
            {
                var block = layer.LanguageBlocks[i];
                for (int j = 0; j < block.LanguageIds.Count; j++)
                {
                    var lang = block.LanguageIds[j];
                    if (!byLang.TryGetValue(lang, out var list))
                    {
                        list = [with(capacity: 2)];
                        byLang[lang] = list;
                    }
                    if (list.Count == 0 || !ReferenceEquals(list[^1], block))
                        list.Add(block);
                }
            }

            var frozenLangs = byLang.Count > 0
                ? byLang.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.Ordinal)
                : FrozenDictionary<string, ConfigurationLanguageBlock[]>.Empty;

            return new FrozenLayerLookup(frozenValues, frozenLangs);
        }
    }

    private readonly struct ResolvedFolderEntry(
        WorkspaceFolderDescriptor descriptor,
        string normalizedPath,
        string normalizedPrefix,
        string canonicalKey,
        ConfigurationLayerData? layerData,
        FrozenLayerLookup lookup,
        bool hasLayerData)
    {
        public readonly WorkspaceFolderDescriptor Descriptor = descriptor;
        public readonly string NormalizedPath = normalizedPath;
        public readonly string NormalizedPrefix = normalizedPrefix;
        public readonly string CanonicalKey = canonicalKey;
        public readonly ConfigurationLayerData? LayerData = layerData;
        public readonly FrozenLayerLookup Lookup = lookup;
        public readonly bool HasLayerData = hasLayerData;
    }
}
