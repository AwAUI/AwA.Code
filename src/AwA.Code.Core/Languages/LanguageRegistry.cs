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
    bool AllowHyphenInIdentifiers = false);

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

    public static IReadOnlyList<LanguageDescriptor> All { get; } =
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

    private static readonly FrozenDictionary<string, LanguageDescriptor> s_byId =
        All.ToFrozenDictionary(static d => d.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> s_byAlias = BuildAliasMap();
    private static readonly FrozenDictionary<string, string> s_byFilename = BuildFilenameMap();
    private static readonly FrozenDictionary<string, string> s_byExtension = BuildExtensionMap();

    private static FrozenDictionary<string, string> BuildAliasMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in All)
        {
            map[d.Id] = d.Id;
            map[d.DisplayName] = d.Id;
            foreach (var alias in d.Aliases)
            {
                map.TryAdd(alias, d.Id);
            }
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static FrozenDictionary<string, string> BuildFilenameMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in All)
        {
            foreach (var filename in d.Filenames)
            {
                map.TryAdd(filename, d.Id);
            }
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static FrozenDictionary<string, string> BuildExtensionMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in All)
        {
            foreach (var ext in d.Extensions)
            {
                map.TryAdd(ext, d.Id);
            }
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public static bool TryGetDescriptor(string? languageId, out LanguageDescriptor descriptor)
    {
        if (string.IsNullOrWhiteSpace(languageId))
        {
            descriptor = null!;
            return false;
        }
        var normalized = NormalizeLanguageId(languageId);
        return s_byId.TryGetValue(normalized, out descriptor!);
    }

    public static string NormalizeLanguageId(string? languageIdOrAlias)
    {
        if (string.IsNullOrWhiteSpace(languageIdOrAlias))
        {
            return PlaintextId;
        }

        var trimmed = languageIdOrAlias.Trim();
        return s_byAlias.TryGetValue(trimmed, out var canonical)
            ? canonical
            : trimmed.ToLowerInvariant();
    }

    public static bool AllowsHyphenInIdentifiers(string? languageId) =>
        TryGetDescriptor(languageId, out var desc) && desc.AllowHyphenInIdentifiers;

    public static string GetDisplayName(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return string.Empty;

        var normalized = NormalizeLanguageId(languageId);
        return s_byId.TryGetValue(normalized, out var desc)
            ? desc.DisplayName
            : normalized.ToUpperInvariant();
    }

    /// <summary>
    /// Resolves a canonical language ID from a file path or filename, honoring <c>files.associations</c>
    /// overrides before built-in filename and extension rules, and falling back to <c>plaintext</c>.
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

        if (fileAssociations is { Count: > 0 } &&
            TryMatchAssociation(normalizedPath, fileName, fileAssociations, out var associatedLanguage))
        {
            return NormalizeLanguageId(associatedLanguage);
        }

        if (s_byFilename.TryGetValue(fileName, out var byName))
        {
            return byName;
        }

        // Prefix-based Dockerfile variants such as Dockerfile.dev or Dockerfile.prod.
        if (fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase))
        {
            return "dockerfile";
        }

        var ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && s_byExtension.TryGetValue(ext, out var byExt))
        {
            return byExt;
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
