using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AwA.Arc;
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

/// <summary>Observability record capturing whether an extension's TextMate grammar was loaded into AwA.Arc.</summary>
public sealed record ExtensionGrammarLoadDiagnostic(
    string ExtensionId,
    string ScopeName,
    string? LanguageId,
    string DeclaredPath,
    bool Loaded,
    string? FailureReason = null);

/// <summary>
/// Synchronizes enabled &amp; trusted extensions' <c>contributes.languages</c>, <c>contributes.grammars</c>,
/// and <c>contributes.semanticTokenTypes</c> into <see cref="LanguageRegistry"/> and a live grammar /
/// semantic-token superType catalog, revoking cleanly on disable, untrust, upgrade, or uninstall.
/// 100% reflection-free and NativeAOT-safe.
/// </summary>
internal sealed class ExtensionLanguageAndGrammarSynchronizer : IDisposable
{
    private const int MaxManifestBytes = 8 * 1024 * 1024;
    private const int MaxLanguageConfigBytes = 1 * 1024 * 1024;
    private const int MaxGrammarBytes = 16 * 1024 * 1024;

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
        IReadOnlyList<IDisposable> ArcRegistrations,
        IReadOnlyList<ActiveExtensionGrammar> Grammars,
        IReadOnlyList<ExtensionGrammarLoadDiagnostic> GrammarDiagnostics,
        IReadOnlyList<ExtensionSemanticTokenTypeContribution> SemanticTokenTypes);

    private readonly IDiagnosticSink diagnostics;
    private readonly string scopeId;
    private readonly Action<string>? logOutput;
    private readonly Lock gate = new();
    private readonly Dictionary<string, ActiveExtensionEntry> activeByExtensionId = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<ActiveExtensionGrammar> grammarsSnapshot = [];
    private IReadOnlyList<ExtensionGrammarLoadDiagnostic> grammarDiagnosticsSnapshot = [];
    private FrozenDictionary<string, string> semanticTokenSuperTypes = FrozenDictionary<string, string>.Empty;
    private bool disposed;

    public ExtensionLanguageAndGrammarSynchronizer(
        IDiagnosticSink diagnostics,
        string scopeId,
        Action<string>? logOutput = null)
    {
        this.diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        this.scopeId = scopeId;
        this.logOutput = logOutput;
    }

    public IReadOnlyList<ActiveExtensionGrammar> GetActiveGrammarsSnapshot() =>
        Volatile.Read(ref grammarsSnapshot);

    public IReadOnlyList<ExtensionGrammarLoadDiagnostic> GetGrammarDiagnosticsSnapshot() =>
        Volatile.Read(ref grammarDiagnosticsSnapshot);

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
                    for (int h = 0; h < existing.ArcRegistrations.Count; h++)
                        handlesToDispose.Add(existing.ArcRegistrations[h]);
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
            var (activeGrammars, grammarDiags) = BuildActiveGrammarsWithDiagnostics(
                ext.ExtensionId, ext.EntryDirectory, grammars, langConfigByLangId);

            IDisposable? langHandle = descriptors.Count > 0
                ? LanguageRegistry.RegisterDynamicLanguages(ext.ExtensionId, descriptors)
                : null;

            List<IDisposable> arcRegistrations = RegisterWithArcEditor(
                ext.ExtensionId, descriptors, langConfigByLangId, activeGrammars, grammarDiags);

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
                        arcRegistrations,
                        activeGrammars,
                        grammarDiags,
                        semTypes);
                    keep = true;
                    changed = true;
                }
            }

            if (!keep)
            {
                if (langHandle is not null)
                {
                    try { langHandle.Dispose(); } catch { }
                }
                for (int h = 0; h < arcRegistrations.Count; h++)
                {
                    try { arcRegistrations[h].Dispose(); } catch { }
                }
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

    private (IReadOnlyList<ActiveExtensionGrammar> Grammars, List<ExtensionGrammarLoadDiagnostic> Diagnostics)
        BuildActiveGrammarsWithDiagnostics(
            string extensionId,
            string entryDirectory,
            IReadOnlyList<ExtensionGrammarContribution> grammars,
            Dictionary<string, string> langConfigByLangId)
    {
        if (grammars.Count == 0)
            return ([], []);

        var list = new List<ActiveExtensionGrammar>(grammars.Count);
        var diags = new List<ExtensionGrammarLoadDiagnostic>(grammars.Count);
        for (int i = 0; i < grammars.Count; i++)
        {
            var g = grammars[i];
            var resolved = ResolveContainedPath(entryDirectory, g.Path);
            if (resolved is null)
            {
                var reason = "Grammar path escapes extension directory or is invalid.";
                diags.Add(new ExtensionGrammarLoadDiagnostic(extensionId, g.ScopeName, g.LanguageId, g.Path, Loaded: false, FailureReason: reason));
                LogSafe($"[grammar:{extensionId}] Skipped '{g.ScopeName}' ({g.Path}): {reason}");
                continue;
            }
            if (!File.Exists(resolved))
            {
                var reason = "Grammar file not found.";
                diags.Add(new ExtensionGrammarLoadDiagnostic(extensionId, g.ScopeName, g.LanguageId, g.Path, Loaded: false, FailureReason: reason));
                LogSafe($"[grammar:{extensionId}] Skipped '{g.ScopeName}' ({g.Path}): {reason}");
                continue;
            }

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
        return (list, diags);
    }

    private List<IDisposable> RegisterWithArcEditor(
        string extensionId,
        IReadOnlyList<LanguageDescriptor> descriptors,
        Dictionary<string, string> langConfigByLangId,
        IReadOnlyList<ActiveExtensionGrammar> activeGrammars,
        List<ExtensionGrammarLoadDiagnostic> grammarDiags)
    {
        List<IDisposable> registrations = [];
        HashSet<string> grammarLanguageIds = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < descriptors.Count; i++)
        {
            var desc = descriptors[i];
            string? langConfigJson = null;
            if (langConfigByLangId.TryGetValue(desc.Id, out var configPath))
                langConfigJson = TryReadBoundedUtf8File(configPath, MaxLanguageConfigBytes, out _);

            try
            {
                registrations.Add(CodeEditorLanguages.RegisterLanguage(new CodeEditorLanguageRegistration(
                    Id: desc.Id,
                    Aliases: desc.Aliases,
                    Extensions: desc.Extensions,
                    Filenames: desc.Filenames,
                    LanguageConfigurationJson: langConfigJson)));
            }
            catch (Exception ex)
            {
                LogSafe($"[language:{extensionId}] Failed to register language '{desc.Id}' in editor: {ex.Message}");
            }
        }

        for (int i = 0; i < activeGrammars.Count; i++)
        {
            var g = activeGrammars[i];
            var content = TryReadBoundedUtf8File(g.GrammarFilePath, MaxGrammarBytes, out var readError);
            if (content is null)
            {
                grammarDiags.Add(new ExtensionGrammarLoadDiagnostic(
                    extensionId, g.ScopeName, g.LanguageId, g.GrammarFilePath, Loaded: false, FailureReason: readError));
                LogSafe($"[grammar:{extensionId}] Failed to read '{g.ScopeName}' ({g.GrammarFilePath}): {readError}");
                continue;
            }

            if (!TryValidateGrammarSyntax(content, out var syntaxError))
            {
                grammarDiags.Add(new ExtensionGrammarLoadDiagnostic(
                    extensionId, g.ScopeName, g.LanguageId, g.GrammarFilePath, Loaded: false, FailureReason: syntaxError));
                LogSafe($"[grammar:{extensionId}] Invalid TextMate grammar '{g.ScopeName}' ({g.GrammarFilePath}): {syntaxError}");
                continue;
            }

            try
            {
                var handle = CodeEditorLanguages.RegisterTextMateGrammar(new CodeEditorTextMateGrammarRegistration(
                    ScopeName: g.ScopeName,
                    GrammarContent: content,
                    LanguageId: g.LanguageId,
                    IsPlist: null,
                    InjectTo: g.InjectTo,
                    EmbeddedLanguages: g.EmbeddedLanguages,
                    OverrideBuiltIn: false));
                registrations.Add(handle);

                if (!string.IsNullOrWhiteSpace(g.LanguageId))
                    grammarLanguageIds.Add(g.LanguageId.Trim());

                grammarDiags.Add(new ExtensionGrammarLoadDiagnostic(
                    extensionId, g.ScopeName, g.LanguageId, g.GrammarFilePath, Loaded: true));
                LogSafe(string.IsNullOrWhiteSpace(g.LanguageId)
                    ? $"[grammar:{extensionId}] Registered TextMate scope '{g.ScopeName}' (injectTo: {string.Join(", ", g.InjectTo)})"
                    : $"[grammar:{extensionId}] Registered TextMate grammar '{g.ScopeName}' -> language '{g.LanguageId}'");
            }
            catch (Exception ex)
            {
                grammarDiags.Add(new ExtensionGrammarLoadDiagnostic(
                    extensionId, g.ScopeName, g.LanguageId, g.GrammarFilePath, Loaded: false, FailureReason: ex.Message));
                LogSafe($"[grammar:{extensionId}] Failed to register '{g.ScopeName}': {ex.Message}");
            }
        }

        for (int i = 0; i < descriptors.Count; i++)
        {
            var desc = descriptors[i];
            if (!grammarLanguageIds.Contains(desc.Id) && !CodeEditorLanguages.HasCustomRegistration(desc.Id))
            {
                LogSafe($"[language:{extensionId}] Language '{desc.Id}' has no TextMate grammar; falling back to built-in/plaintext or semantic tokens.");
            }
        }

        return registrations;
    }

    private static string? TryReadBoundedUtf8File(string path, int maxBytes, out string? error)
    {
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "File does not exist.";
                return null;
            }
            if (info.Length <= 0)
            {
                error = "File is empty.";
                return null;
            }
            if (info.Length > maxBytes)
            {
                error = $"File exceeds size limit ({maxBytes / (1024 * 1024)} MB).";
                return null;
            }
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    private static bool TryValidateGrammarSyntax(string content, out string? error)
    {
        error = null;
        var trimmed = content.AsSpan().TrimStart("\ufeff \t\r\n");
        if (trimmed.IsEmpty)
        {
            error = "Grammar content is empty.";
            return false;
        }

        if (trimmed[0] == '<')
        {
            try
            {
                var doc = XDocument.Parse(content);
                if (doc.Root is null || !string.Equals(doc.Root.Name.LocalName, "plist", StringComparison.OrdinalIgnoreCase))
                {
                    error = "XML TextMate grammar root element must be <plist>.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"Invalid XML Plist grammar: {ex.Message}";
                return false;
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 64,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "JSON TextMate grammar root must be an object.";
                return false;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON grammar: {ex.Message}";
            return false;
        }
    }

    private void LogSafe(string message)
    {
        try { logOutput?.Invoke(message); }
        catch { }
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
        var grammarDiags = new List<ExtensionGrammarLoadDiagnostic>();
        var superTypes = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var entry in activeByExtensionId.Values)
        {
            if (entry.Grammars.Count > 0)
                grammars.AddRange(entry.Grammars);
            if (entry.GrammarDiagnostics.Count > 0)
                grammarDiags.AddRange(entry.GrammarDiagnostics);

            for (int i = 0; i < entry.SemanticTokenTypes.Count; i++)
            {
                var st = entry.SemanticTokenTypes[i];
                if (!string.IsNullOrWhiteSpace(st.Id) && !string.IsNullOrWhiteSpace(st.SuperType))
                    superTypes[st.Id.Trim()] = st.SuperType.Trim();
            }
        }

        Volatile.Write(ref grammarsSnapshot, grammars);
        Volatile.Write(ref grammarDiagnosticsSnapshot, grammarDiags);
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
            handles = new List<IDisposable>(activeByExtensionId.Count * 2);
            foreach (var entry in activeByExtensionId.Values)
            {
                if (entry.LanguageRegistryHandle is not null)
                    handles.Add(entry.LanguageRegistryHandle);
                for (int h = 0; h < entry.ArcRegistrations.Count; h++)
                    handles.Add(entry.ArcRegistrations[h]);
            }
            activeByExtensionId.Clear();
            Volatile.Write(ref grammarsSnapshot, []);
            Volatile.Write(ref grammarDiagnosticsSnapshot, []);
            Volatile.Write(ref semanticTokenSuperTypes, FrozenDictionary<string, string>.Empty);
        }

        for (int i = 0; i < handles.Count; i++)
        {
            try { handles[i].Dispose(); } catch { }
        }
    }
}
