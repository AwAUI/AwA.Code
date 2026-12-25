using System.Collections.Frozen;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Languages;

namespace AwA.Code.Desktop.LanguageFeatures;

/// <summary>Resolved active TextMate grammar entry contributed by an enabled &amp; trusted extension.</summary>
public sealed record ActiveExtensionGrammar(
    string ExtensionId,
    string ScopeName,
    string GrammarFilePath,
    string? LanguageId,
    IReadOnlyList<string> InjectTo,
    IReadOnlyDictionary<string, string>? EmbeddedLanguages,
    string? LanguageConfigurationFilePath);

/// <summary>
/// Synchronizes enabled &amp; trusted extensions' <c>contributes.languages</c>, <c>contributes.grammars</c>,
/// and <c>contributes.semanticTokenTypes</c> into <see cref="LanguageRegistry"/> and a live grammar /
/// semantic-token superType catalog, revoking cleanly on disable, untrust, upgrade, or uninstall.
/// 100% reflection-free and NativeAOT-safe.
/// </summary>
internal sealed class ExtensionLanguageAndGrammarSynchronizer : IDisposable
{
    private const int MaxManifestBytes = 8 * 1024 * 1024;

    private static readonly FrozenSet<string> StandardSemanticTokenTypes = new[]
    {
        "namespace", "type", "class", "enum", "interface", "struct", "typeParameter",
        "parameter", "variable", "property", "enumMember", "event", "function", "method",
        "macro", "keyword", "modifier", "comment", "string", "number", "regexp", "operator",
        "decorator", "label",
    }.ToFrozenSet(StringComparer.Ordinal);

    private sealed record ActiveExtensionEntry(
        string ExtensionId,
        string PackageSha256,
        string EntryDirectory,
        IDisposable? LanguageRegistryHandle,
        IReadOnlyList<ActiveExtensionGrammar> Grammars,
        IReadOnlyList<ExtensionSemanticTokenTypeContribution> SemanticTokenTypes);

    private readonly IDiagnosticSink diagnostics;
    private readonly string scopeId;
    private readonly Lock gate = new();
    private readonly Dictionary<string, ActiveExtensionEntry> activeByExtensionId = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<ActiveExtensionGrammar> grammarsSnapshot = [];
    private FrozenDictionary<string, string> semanticTokenSuperTypes = FrozenDictionary<string, string>.Empty;
    private bool disposed;

    public ExtensionLanguageAndGrammarSynchronizer(IDiagnosticSink diagnostics, string scopeId)
    {
        this.diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        this.scopeId = scopeId;
    }

    public IReadOnlyList<ActiveExtensionGrammar> GetActiveGrammarsSnapshot() =>
        Volatile.Read(ref grammarsSnapshot);

    public IReadOnlyDictionary<string, string> GetSemanticTokenSuperTypeMap() =>
        Volatile.Read(ref semanticTokenSuperTypes);

    /// <summary>
    /// Resolves a custom LSP semantic token type (such as SAS's <c>sec-keyword</c>, <c>proc-name</c>,
    /// <c>date</c>, or <c>macro-keyword</c>) to a standard semantic token type using active extensions'
    /// <c>contributes.semanticTokenTypes</c> <c>superType</c> chains.
    /// </summary>
    public string ResolveSemanticTokenType(string tokenType)
    {
        if (string.IsNullOrWhiteSpace(tokenType))
            return tokenType;

        if (StandardSemanticTokenTypes.Contains(tokenType))
            return tokenType;

        var map = Volatile.Read(ref semanticTokenSuperTypes);
        if (map.Count == 0)
            return tokenType;

        var current = tokenType;
        for (int depth = 0; depth < 8; depth++)
        {
            if (!map.TryGetValue(current, out var superType) || string.IsNullOrWhiteSpace(superType))
                break;

            if (StandardSemanticTokenTypes.Contains(superType))
                return superType;

            if (string.Equals(superType, current, StringComparison.Ordinal))
                break;

            current = superType;
        }

        return current;
    }

    public bool Sync(ExtensionCatalogSnapshot snapshot, Func<InstalledExtensionDescriptor, bool> isTrusted)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(isTrusted);

        var desired = new Dictionary<string, InstalledExtensionDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in snapshot.Extensions)
        {
            if (ext.IsEnabled && !ext.IsLanguagePack && isTrusted(ext))
                desired[ext.ExtensionId] = ext;
        }

        List<IDisposable> handlesToDispose = [];
        bool changed = false;

        lock (gate)
        {
            if (disposed)
                return false;

            foreach (var (extId, existing) in activeByExtensionId.ToArray())
            {
                if (!desired.TryGetValue(extId, out var target) ||
                    !string.Equals(existing.PackageSha256, target.PackageSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existing.EntryDirectory, target.EntryDirectory, StringComparison.Ordinal))
                {
                    activeByExtensionId.Remove(extId);
                    if (existing.LanguageRegistryHandle is not null)
                        handlesToDispose.Add(existing.LanguageRegistryHandle);
                    changed = true;
                }
            }
        }

        for (int i = 0; i < handlesToDispose.Count; i++)
        {
            try { handlesToDispose[i].Dispose(); } catch { }
        }

        foreach (var (extId, ext) in desired)
        {
            lock (gate)
            {
                if (disposed)
                    return changed;
                if (activeByExtensionId.ContainsKey(extId))
                    continue;
            }

            var (languages, grammars, semTypes) = ResolveContributions(ext);
            if (languages.Count == 0 && grammars.Count == 0 && semTypes.Count == 0)
                continue;

            var descriptors = BuildLanguageDescriptors(languages);
            var langConfigByLangId = BuildLanguageConfigPaths(ext.EntryDirectory, languages);
            var activeGrammars = BuildActiveGrammars(ext.ExtensionId, ext.EntryDirectory, grammars, langConfigByLangId);

            IDisposable? langHandle = descriptors.Count > 0
                ? LanguageRegistry.RegisterDynamicLanguages(ext.ExtensionId, descriptors)
                : null;

            bool keep = false;
            lock (gate)
            {
                if (!disposed && !activeByExtensionId.ContainsKey(extId))
                {
                    activeByExtensionId[extId] = new ActiveExtensionEntry(
                        ext.ExtensionId,
                        ext.PackageSha256,
                        ext.EntryDirectory,
                        langHandle,
                        activeGrammars,
                        semTypes);
                    keep = true;
                    changed = true;
                }
            }

            if (!keep && langHandle is not null)
            {
                try { langHandle.Dispose(); } catch { }
            }
        }

        if (changed)
        {
            lock (gate)
            {
                if (!disposed)
                    RebuildSnapshotsLocked();
            }
        }

        return changed;
    }

    private (
        IReadOnlyList<ExtensionLanguageContribution> Languages,
        IReadOnlyList<ExtensionGrammarContribution> Grammars,
        IReadOnlyList<ExtensionSemanticTokenTypeContribution> SemanticTokenTypes)
        ResolveContributions(InstalledExtensionDescriptor ext)
    {
        var manifest = ext.Manifest;
        if (manifest.Languages.Count > 0 || manifest.Grammars.Count > 0 || manifest.SemanticTokenTypes.Count > 0)
        {
            return (manifest.Languages, manifest.Grammars, manifest.SemanticTokenTypes);
        }

        // Backward compatibility for extensions installed before language/grammar metadata was persisted in extensions.json.
        bool mayHaveContributions = manifest.ContributedSections.Count == 0 ||
            manifest.ContributedSections.Contains("languages", StringComparer.Ordinal) ||
            manifest.ContributedSections.Contains("grammars", StringComparer.Ordinal) ||
            manifest.ContributedSections.Contains("semanticTokenTypes", StringComparer.Ordinal);
        if (!mayHaveContributions)
            return ([], [], []);

        var manifestPath = Path.Combine(ext.EntryDirectory, "package.json");
        try
        {
            var info = new FileInfo(manifestPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxManifestBytes)
                return ([], [], []);

            var bytes = File.ReadAllBytes(manifestPath);
            if (ExtensionLanguageManifestParser.TryParseFromPackageJsonBytes(bytes, ext.ExtensionId, out var parsed, out _) &&
                parsed is not null)
            {
                return (parsed.Languages, parsed.Grammars, parsed.SemanticTokenTypes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.RecordEvent(
                DiagnosticCategories.ExtensionHost,
                "extension.languages.hydrate_failed",
                DiagnosticSeverity.Warning,
                scopeId,
                errorKind: ex.GetType().Name);
        }

        return ([], [], []);
    }

    private static IReadOnlyList<LanguageDescriptor> BuildLanguageDescriptors(
        IReadOnlyList<ExtensionLanguageContribution> languages)
    {
        if (languages.Count == 0)
            return [];

        var list = new List<LanguageDescriptor>(languages.Count);
        for (int i = 0; i < languages.Count; i++)
        {
            var l = languages[i];
            if (string.IsNullOrWhiteSpace(l.Id))
                continue;

            var id = l.Id.Trim();
            var displayName = l.Aliases.Count > 0 && !string.IsNullOrWhiteSpace(l.Aliases[0])
                ? l.Aliases[0].Trim()
                : id.ToUpperInvariant();

            list.Add(new LanguageDescriptor(
                Id: id,
                DisplayName: displayName,
                Extensions: l.Extensions,
                Filenames: l.Filenames,
                Aliases: l.Aliases,
                AllowHyphenInIdentifiers: false,
                FilenamePatterns: l.FilenamePatterns));
        }
        return list;
    }

    private static Dictionary<string, string> BuildLanguageConfigPaths(
        string entryDirectory,
        IReadOnlyList<ExtensionLanguageContribution> languages)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < languages.Count; i++)
        {
            var l = languages[i];
            if (string.IsNullOrWhiteSpace(l.Id) || string.IsNullOrWhiteSpace(l.ConfigurationPath))
                continue;

            var resolved = ResolveContainedPath(entryDirectory, l.ConfigurationPath);
            if (resolved is not null && File.Exists(resolved))
                map[l.Id.Trim()] = resolved;
        }
        return map;
    }

    private static IReadOnlyList<ActiveExtensionGrammar> BuildActiveGrammars(
        string extensionId,
        string entryDirectory,
        IReadOnlyList<ExtensionGrammarContribution> grammars,
        Dictionary<string, string> langConfigByLangId)
    {
        if (grammars.Count == 0)
            return [];

        var list = new List<ActiveExtensionGrammar>(grammars.Count);
        for (int i = 0; i < grammars.Count; i++)
        {
            var g = grammars[i];
            var resolved = ResolveContainedPath(entryDirectory, g.Path);
            if (resolved is null || !File.Exists(resolved))
                continue;

            string? configPath = null;
            if (!string.IsNullOrWhiteSpace(g.LanguageId))
                langConfigByLangId.TryGetValue(g.LanguageId.Trim(), out configPath);

            list.Add(new ActiveExtensionGrammar(
                ExtensionId: extensionId,
                ScopeName: g.ScopeName,
                GrammarFilePath: resolved,
                LanguageId: g.LanguageId,
                InjectTo: g.InjectTo,
                EmbeddedLanguages: g.EmbeddedLanguages,
                LanguageConfigurationFilePath: configPath));
        }
        return list;
    }

    private static string? ResolveContainedPath(string rootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(relativePath))
            return null;

        try
        {
            var normalizedRoot = Path.GetFullPath(rootDirectory);
            var rootPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;
            var cleaned = relativePath.Trim().Replace('/', Path.DirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.Combine(normalizedRoot, cleaned));
            return candidate.StartsWith(rootPrefix, StringComparison.Ordinal) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private void RebuildSnapshotsLocked()
    {
        var grammars = new List<ActiveExtensionGrammar>();
        var superTypes = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var entry in activeByExtensionId.Values)
        {
            if (entry.Grammars.Count > 0)
                grammars.AddRange(entry.Grammars);

            for (int i = 0; i < entry.SemanticTokenTypes.Count; i++)
            {
                var st = entry.SemanticTokenTypes[i];
                if (!string.IsNullOrWhiteSpace(st.Id) && !string.IsNullOrWhiteSpace(st.SuperType))
                    superTypes[st.Id.Trim()] = st.SuperType.Trim();
            }
        }

        Volatile.Write(ref grammarsSnapshot, grammars);
        Volatile.Write(ref semanticTokenSuperTypes, superTypes.Count > 0
            ? superTypes.ToFrozenDictionary(StringComparer.Ordinal)
            : FrozenDictionary<string, string>.Empty);
    }

    public void Dispose()
    {
        List<IDisposable> handles;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            handles = new List<IDisposable>(activeByExtensionId.Count);
            foreach (var entry in activeByExtensionId.Values)
            {
                if (entry.LanguageRegistryHandle is not null)
                    handles.Add(entry.LanguageRegistryHandle);
            }
            activeByExtensionId.Clear();
            Volatile.Write(ref grammarsSnapshot, []);
            Volatile.Write(ref semanticTokenSuperTypes, FrozenDictionary<string, string>.Empty);
        }

        for (int i = 0; i < handles.Count; i++)
        {
            try { handles[i].Dispose(); } catch { }
        }
    }
}
