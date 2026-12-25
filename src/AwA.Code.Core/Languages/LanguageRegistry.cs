using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace AwA.Code.Core.Languages;

/// <summary>Descriptor for a known language supported by syntax highlighting and offline completion.</summary>
public sealed record LanguageDescriptor(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<string> Filenames,
    IReadOnlyList<string> Aliases,
    bool AllowHyphenInIdentifiers = false,
    IReadOnlyList<string>? FilenamePatterns = null);

/// <summary>
/// Native code font preferences for compact editor presentation when user settings do not specify an explicit font family.
/// </summary>
public static class CodeFontPreferences
{
    public static IReadOnlyList<string> MacOsDefaultFamilies { get; } =
        ["SF Mono", "Menlo", "JetBrains Mono", "Monaco", "monospace"];

    public static IReadOnlyList<string> WindowsDefaultFamilies { get; } =
        ["Cascadia Code", "Consolas", "JetBrains Mono", "monospace"];

    public static IReadOnlyList<string> LinuxDefaultFamilies { get; } =
        ["JetBrains Mono", "DejaVu Sans Mono", "Liberation Mono", "monospace"];

    public static IReadOnlyList<string> DefaultFontFamilies =>
        GetDefaultFontFamilies(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows());

    public static IReadOnlyList<string> GetDefaultFontFamilies(bool isMacOs, bool isWindows) =>
        isMacOs ? MacOsDefaultFamilies : isWindows ? WindowsDefaultFamilies : LinuxDefaultFamilies;
}

/// <summary>
/// Resolves canonical VS Code / Monarch language IDs from filenames, extensions, aliases, and <c>files.associations</c>.
/// Pure domain service with zero UI dependencies.
/// </summary>
public static class LanguageRegistry
{
    public const string PlaintextId = "plaintext";

    private sealed class LanguageIndexSnapshot(
        IReadOnlyList<LanguageDescriptor> all,
        FrozenDictionary<string, LanguageDescriptor> byId,
        FrozenDictionary<string, string> byAlias,
        FrozenDictionary<string, string> byFilename,
        FrozenDictionary<string, string> byExtension,
        IReadOnlyList<(string Pattern, string LanguageId)> filenamePatterns)
    {
        public IReadOnlyList<LanguageDescriptor> All { get; } = all;
        public FrozenDictionary<string, LanguageDescriptor> ById { get; } = byId;
        public FrozenDictionary<string, string> ByAlias { get; } = byAlias;
        public FrozenDictionary<string, string> ByFilename { get; } = byFilename;
        public FrozenDictionary<string, string> ByExtension { get; } = byExtension;
        public IReadOnlyList<(string Pattern, string LanguageId)> FilenamePatterns { get; } = filenamePatterns;
    }

    private sealed class DynamicRegistration(object token, string ownerId, IReadOnlyList<LanguageDescriptor> languages)
    {
        public object Token { get; } = token;
        public string OwnerId { get; } = ownerId;
        public IReadOnlyList<LanguageDescriptor> Languages { get; } = languages;
    }

    private sealed class DynamicHandle(Action onDispose) : IDisposable
    {
        private Action? disposeAction = onDispose;

        public void Dispose() => Interlocked.Exchange(ref disposeAction, null)?.Invoke();
    }

    public static IReadOnlyList<LanguageDescriptor> BuiltIn { get; } =
    [
        new("csharp", "C#", [".cs", ".csx", ".cake"], [], ["c#", "cs", "csharp"]),
        new("typescript", "TypeScript", [".ts", ".mts", ".cts"], [], ["ts", "typescript"]),
        new("typescriptreact", "TypeScript React", [".tsx"], [], ["tsx", "typescriptreact"]),
        new("javascript", "JavaScript", [".js", ".mjs", ".cjs", ".es6"], ["jakefile"], ["js", "javascript"]),
        new("javascriptreact", "JavaScript React", [".jsx"], [], ["jsx", "javascriptreact"]),
        new("python", "Python", [".py", ".pyw", ".pyi", ".rpy", ".cpy", ".gyp", ".gypi"], [], ["py", "python"]),
        new("json", "JSON", [".json", ".bowerrc", ".jshintrc", ".jscsrc", ".eslintrc", ".babelrc", ".webmanifest"], ["package.json", "composer.json"], ["json"]),
        new("jsonc", "JSON with Comments", [".jsonc", ".code-workspace"], ["tsconfig.json", "jsconfig.json", "settings.json", "keybindings.json", "launch.json", "tasks.json", "extensions.json", "devcontainer.json"], ["jsonc", "json with comments"]),
        new("html", "HTML", [".html", ".htm", ".shtml", ".xhtml", ".mdoc", ".jsp", ".asp", ".aspx", ".jshtm"], [], ["html", "htm", "xhtml"], AllowHyphenInIdentifiers: true),
        new("vue", "Vue", [".vue"], [], ["vue"], AllowHyphenInIdentifiers: true),
        new("css", "CSS", [".css"], [], ["css"], AllowHyphenInIdentifiers: true),
        new("scss", "SCSS", [".scss", ".sass", ".less"], [], ["scss", "less"], AllowHyphenInIdentifiers: true),
        new("markdown", "Markdown", [".md", ".markdown", ".mdown", ".mkdn", ".mkd", ".mdwn", ".mdtxt", ".mdtext", ".mdx"], [], ["md", "markdown"]),
        new("c", "C", [".c", ".h"], [], ["c"]),
        new("cpp", "C++", [".cpp", ".cc", ".cxx", ".hpp", ".hh", ".hxx", ".ipp", ".inl", ".tpp"], [], ["cpp", "c++", "cxx"]),
        new("go", "Go", [".go"], [], ["go", "golang"]),
        new("gomod", "Go Module", [".mod"], ["go.mod", "go.work"], ["gomod", "go.mod"]),
        new("gosum", "Go Checksum", [".sum"], ["go.sum", "go.work.sum"], ["gosum", "go.sum"]),
        new("rust", "Rust", [".rs"], [], ["rs", "rust"]),
        new("java", "Java", [".java"], [], ["java"]),
        new("xml", "XML", [".xml", ".csproj", ".fsproj", ".vbproj", ".props", ".targets", ".slnx", ".xaml", ".svg", ".config", ".plist", ".xsd", ".xsl"], [], ["xml"], AllowHyphenInIdentifiers: true),
        new("sln", "Solution", [".sln"], [], ["sln", "solution"]),
        new("awaui", "AwAUI", [".awaui"], [], ["awaui"], AllowHyphenInIdentifiers: true),
        new("yaml", "YAML", [".yaml", ".yml"], [], ["yaml", "yml"]),
        new("shell", "Shell Script", [".sh", ".bash", ".zsh", ".ksh"], [".bashrc", ".zshrc", ".profile", ".bash_profile"], ["sh", "bash", "zsh", "shell", "shellscript"]),
        new("sql", "SQL", [".sql"], [], ["sql"]),
        new("toml", "TOML", [".toml"], ["Cargo.toml", "Cargo.lock", "rust-toolchain.toml", "pyproject.toml"], ["toml"]),
        new("ini", "INI", [".ini", ".properties", ".cfg", ".conf", ".env"], [".editorconfig", ".gitignore", ".gitattributes"], ["ini", "properties"]),
        new("dockerfile", "Dockerfile", [".dockerfile"], ["dockerfile", "containerfile"], ["dockerfile", "docker"]),
        new("graphql", "GraphQL", [".graphql", ".gql"], [], ["graphql", "gql"]),
        new("razor", "Razor", [".cshtml", ".razor"], [], ["razor", "cshtml"]),
        new(PlaintextId, "Plain Text", [".txt", ".log"], [], ["text", "txt", "plain", "plaintext"]),
    ];

    private static readonly Lock s_dynamicGate = new();
    private static readonly List<DynamicRegistration> s_dynamicRegistrations = [];
    private static readonly LanguageIndexSnapshot s_builtInSnapshot = BuildSnapshot(BuiltIn);
    private static LanguageIndexSnapshot s_activeSnapshot = s_builtInSnapshot;

    public static IReadOnlyList<LanguageDescriptor> All => Volatile.Read(ref s_activeSnapshot).All;

    /// <summary>
    /// Dynamically registers extension-contributed languages (e.g., <c>contributes.languages</c>) into
    /// <see cref="LanguageRegistry"/> so file detection, status pickers, and language ID normalization
    /// recognize newly installed languages immediately. Dispose the returned handle to unregister.
    /// </summary>
    public static IDisposable RegisterDynamicLanguages(string ownerId, IReadOnlyList<LanguageDescriptor> languages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        ArgumentNullException.ThrowIfNull(languages);
        if (languages.Count == 0)
            return new DynamicHandle(static () => { });

        var token = new object();
        var registration = new DynamicRegistration(token, ownerId.Trim(), [.. languages]);
        lock (s_dynamicGate)
        {
            s_dynamicRegistrations.Add(registration);
            RebuildSnapshotLocked();
        }

        return new DynamicHandle(() =>
        {
            lock (s_dynamicGate)
            {
                if (s_dynamicRegistrations.RemoveAll(r => ReferenceEquals(r.Token, token)) > 0)
                    RebuildSnapshotLocked();
            }
        });
    }

    private static void RebuildSnapshotLocked()
    {
        if (s_dynamicRegistrations.Count == 0)
        {
            Volatile.Write(ref s_activeSnapshot, s_builtInSnapshot);
            return;
        }

        var mergedById = new Dictionary<string, LanguageDescriptor>(BuiltIn.Count + 16, StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(BuiltIn.Count + 16);

        for (int i = 0; i < BuiltIn.Count; i++)
        {
            var b = BuiltIn[i];
            mergedById[b.Id] = b;
            order.Add(b.Id);
        }

        for (int r = 0; r < s_dynamicRegistrations.Count; r++)
        {
            var langs = s_dynamicRegistrations[r].Languages;
            for (int i = 0; i < langs.Count; i++)
            {
                var incoming = langs[i];
                if (string.IsNullOrWhiteSpace(incoming.Id))
                    continue;

                var id = incoming.Id.Trim();
                if (mergedById.TryGetValue(id, out var existing))
                {
                    mergedById[id] = MergeDescriptors(existing, incoming);
                }
                else
                {
                    var display = string.IsNullOrWhiteSpace(incoming.DisplayName) ? id : incoming.DisplayName.Trim();
                    mergedById[id] = incoming with { Id = id, DisplayName = display };
                    order.Add(id);
                }
            }
        }

        var combined = new LanguageDescriptor[order.Count];
        for (int i = 0; i < order.Count; i++)
            combined[i] = mergedById[order[i]];

        Volatile.Write(ref s_activeSnapshot, BuildSnapshot(combined));
    }

    private static LanguageDescriptor MergeDescriptors(LanguageDescriptor existing, LanguageDescriptor incoming)
    {
        static IReadOnlyList<string> UnionLists(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
        {
            if (b is null || b.Count == 0) return a ?? [];
            if (a is null || a.Count == 0) return b;
            var set = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
            var list = new List<string>(a.Count + b.Count);
            list.AddRange(a);
            for (int i = 0; i < b.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(b[i]) && set.Add(b[i]))
                    list.Add(b[i]);
            }
            return list;
        }

        return existing with
        {
            Extensions = UnionLists(existing.Extensions, incoming.Extensions),
            Filenames = UnionLists(existing.Filenames, incoming.Filenames),
            Aliases = UnionLists(existing.Aliases, incoming.Aliases),
            FilenamePatterns = UnionLists(existing.FilenamePatterns, incoming.FilenamePatterns),
        };
    }

    private static LanguageIndexSnapshot BuildSnapshot(IReadOnlyList<LanguageDescriptor> all)
    {
        var byId = new Dictionary<string, LanguageDescriptor>(all.Count, StringComparer.OrdinalIgnoreCase);
        var byAlias = new Dictionary<string, string>(all.Count * 3, StringComparer.OrdinalIgnoreCase);
        var byFilename = new Dictionary<string, string>(32, StringComparer.OrdinalIgnoreCase);
        var byExtension = new Dictionary<string, string>(all.Count * 3, StringComparer.OrdinalIgnoreCase);
        var filenamePatterns = new List<(string Pattern, string LanguageId)>();

        for (int i = 0; i < all.Count; i++)
        {
            var d = all[i];
            byId[d.Id] = d;
            byAlias[d.Id] = d.Id;
            if (!string.IsNullOrWhiteSpace(d.DisplayName))
                byAlias.TryAdd(d.DisplayName, d.Id);

            for (int a = 0; a < d.Aliases.Count; a++)
            {
                if (!string.IsNullOrWhiteSpace(d.Aliases[a]))
                    byAlias.TryAdd(d.Aliases[a], d.Id);
            }

            for (int f = 0; f < d.Filenames.Count; f++)
            {
                if (!string.IsNullOrWhiteSpace(d.Filenames[f]))
                    byFilename.TryAdd(d.Filenames[f], d.Id);
            }

            for (int e = 0; e < d.Extensions.Count; e++)
            {
                var rawExt = d.Extensions[e]?.Trim();
                if (string.IsNullOrEmpty(rawExt)) continue;
                var normalizedExt = rawExt[0] == '.' ? rawExt : "." + rawExt;
                byExtension.TryAdd(normalizedExt, d.Id);
            }

            if (d.FilenamePatterns is { Count: > 0 } patterns)
            {
                for (int p = 0; p < patterns.Count; p++)
                {
                    var pat = patterns[p]?.Trim();
                    if (!string.IsNullOrEmpty(pat))
                        filenamePatterns.Add((pat, d.Id));
                }
            }
        }

        return new LanguageIndexSnapshot(
            all,
            byId.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            byAlias.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            byFilename.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            byExtension.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            filenamePatterns);
    }

    public static bool TryGetDescriptor(string? languageId, out LanguageDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(languageId))
        {
            descriptor = null!;
            return false;
        }
        var snapshot = Volatile.Read(ref s_activeSnapshot);
        var normalized = NormalizeLanguageId(languageId, snapshot);
        return snapshot.ById.TryGetValue(normalized, out descriptor!);
    }

    public static string NormalizeLanguageId(string? languageIdOrAlias) =>
        NormalizeLanguageId(languageIdOrAlias, Volatile.Read(ref s_activeSnapshot));

    private static string NormalizeLanguageId(string? languageIdOrAlias, LanguageIndexSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(languageIdOrAlias))
        {
            return PlaintextId;
        }

        var trimmed = languageIdOrAlias.Trim();
        return snapshot.ByAlias.TryGetValue(trimmed, out var canonical)
            ? canonical
            : trimmed.ToLowerInvariant();
    }

    public static bool AllowsHyphenInIdentifiers(string? languageId) =>
        TryGetDescriptor(languageId, out var desc) && desc.AllowHyphenInIdentifiers;

    public static string GetDisplayName(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return string.Empty;

        var snapshot = Volatile.Read(ref s_activeSnapshot);
        var normalized = NormalizeLanguageId(languageId, snapshot);
        return snapshot.ById.TryGetValue(normalized, out var desc)
            ? desc.DisplayName
            : normalized.ToUpperInvariant();
    }

    /// <summary>
    /// Resolves a canonical language ID from a file path or filename, honoring <c>files.associations</c>
    /// overrides before built-in and extension-contributed filename/extension rules, and falling back to <c>plaintext</c>.
    /// </summary>
    public static string ResolveLanguageId(
        string? filePathOrName,
        IReadOnlyDictionary<string, string>? fileAssociations = null)
    {
        if (string.IsNullOrWhiteSpace(filePathOrName))
        {
            return PlaintextId;
        }

        var normalizedPath = filePathOrName.Replace('\\', '/').Trim();
        var fileName = ExtractFileName(normalizedPath);
        if (string.IsNullOrEmpty(fileName))
        {
            return PlaintextId;
        }

        var snapshot = Volatile.Read(ref s_activeSnapshot);

        if (fileAssociations is { Count: > 0 } &&
            TryMatchAssociation(normalizedPath, fileName, fileAssociations, out var associatedLanguage))
        {
            return NormalizeLanguageId(associatedLanguage, snapshot);
        }

        if (snapshot.ByFilename.TryGetValue(fileName, out var byName))
        {
            return byName;
        }

        // Prefix-based Dockerfile variants such as Dockerfile.dev or Dockerfile.prod.
        if (fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase))
        {
            return "dockerfile";
        }

        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && snapshot.ByExtension.TryGetValue(ext, out var byExt))
        {
            return byExt;
        }

        if (snapshot.FilenamePatterns.Count > 0)
        {
            for (int i = 0; i < snapshot.FilenamePatterns.Count; i++)
            {
                var (pattern, langId) = snapshot.FilenamePatterns[i];
                var normalizedPat = pattern.Replace('\\', '/');
                bool isPathPattern = normalizedPat.Contains('/');
                var target = isPathPattern ? normalizedPath : fileName;
                if (MatchesGlob(normalizedPat, target, isPathPattern))
                    return langId;
            }
        }

        return PlaintextId;
    }

    private static string ExtractFileName(string normalizedPath)
    {
        var slash = normalizedPath.LastIndexOf('/');
        return slash >= 0 ? normalizedPath[(slash + 1)..] : normalizedPath;
    }

    private static bool TryMatchAssociation(
        string normalizedPath,
        string fileName,
        IReadOnlyDictionary<string, string> associations,
        out string languageId)
    {
        string? bestLanguage = null;
        int bestPriority = -1;
        int bestLength = -1;

        foreach (var (rawPattern, rawLang) in associations)
        {
            if (string.IsNullOrWhiteSpace(rawPattern) || string.IsNullOrWhiteSpace(rawLang))
                continue;

            var pattern = rawPattern.Replace('\\', '/').Trim();
            bool isPathPattern = pattern.Contains('/');
            var target = isPathPattern ? normalizedPath : fileName;

            if (!MatchesGlob(pattern, target, isPathPattern))
                continue;

            // Specificity ranking: exact match > path pattern > basename wildcard, then longer literal pattern.
            int priority = (!pattern.Contains('*') && !pattern.Contains('?'))
                ? (isPathPattern ? 4 : 3)
                : (isPathPattern ? 2 : 1);

            if (priority > bestPriority || (priority == bestPriority && pattern.Length > bestLength))
            {
                bestPriority = priority;
                bestLength = pattern.Length;
                bestLanguage = rawLang;
            }
        }

        if (bestLanguage is not null)
        {
            languageId = bestLanguage;
            return true;
        }

        languageId = string.Empty;
        return false;
    }

    private static bool MatchesGlob(string pattern, string target, bool isPathPattern)
    {
        if (!pattern.Contains('*') && !pattern.Contains('?'))
        {
            if (isPathPattern)
            {
                return target.Equals(pattern, StringComparison.OrdinalIgnoreCase)
                    || target.EndsWith("/" + pattern.TrimStart('/'), StringComparison.OrdinalIgnoreCase);
            }
            return target.Equals(pattern, StringComparison.OrdinalIgnoreCase);
        }

        var regex = GlobToRegex(pattern, isPathPattern);
        return Regex.IsMatch(target, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string GlobToRegex(string pattern, bool isPathPattern)
    {
        var sb = new System.Text.StringBuilder(pattern.Length * 2 + 8);
        sb.Append(isPathPattern && !pattern.StartsWith('/') && !pattern.StartsWith("**/", StringComparison.Ordinal)
            ? "(?:^|/)"
            : "^");

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append(isPathPattern ? "[^/]*" : ".*");
                }
            }
            else if (c == '?')
            {
                sb.Append(isPathPattern ? "[^/]" : ".");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append('$');
        return sb.ToString();
    }
}
