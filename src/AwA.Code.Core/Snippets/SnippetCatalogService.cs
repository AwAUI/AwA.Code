using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using AwA.Code.Core.Languages;

namespace AwA.Code.Core.Snippets;

/// <summary>
/// Reflection-free, AOT-safe VS Code snippet catalog, JSONC parser, multi-layer aggregator
/// (User &gt; Workspace &gt; Extension &gt; BuiltIn), variable expander, and plain-preview formatter.
/// </summary>
public sealed class SnippetCatalogService
{
    private const int MaxSnippetFileBytes = 4 * 1024 * 1024;

    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    private static readonly HashSet<string> KnownVariableNames = new(StringComparer.Ordinal)
    {
        "TM_FILENAME",
        "TM_FILENAME_BASE",
        "TM_FILEPATH",
        "TM_DIRECTORY",
        "TM_SELECTED_TEXT",
        "TM_CURRENT_LINE_NUMBER",
        "TM_LINE_NUMBER",
        "TM_LINE_INDEX",
        "CLIPBOARD",
        "LINE_COMMENT",
        "CURRENT_YEAR",
        "CURRENT_YEAR_SHORT",
        "CURRENT_MONTH",
        "CURRENT_MONTH_NAME",
        "CURRENT_MONTH_NAME_SHORT",
        "CURRENT_DATE",
        "CURRENT_DAY_NAME",
        "CURRENT_DAY_NAME_SHORT",
        "CURRENT_HOUR",
        "CURRENT_MINUTE",
        "CURRENT_SECOND",
        "CURRENT_SECONDS_UNIX",
    };

    private readonly Lock sync = new();
    private CodeSnippetDefinition[] allSnippets;
    private Dictionary<string, IReadOnlyList<CodeSnippetDefinition>> languageCache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<CodeSnippetDefinition> BuiltInSnippets { get; } = CreateBuiltInSnippets();

    public SnippetCatalogService()
    {
        allSnippets = [.. BuiltInSnippets];
    }

    public IReadOnlyList<CodeSnippetDefinition> AllSnippets
    {
        get
        {
            lock (sync)
                return allSnippets;
        }
    }

    /// <summary>
    /// Aggregates snippets in VS Code precedence order (User &gt; Workspace &gt; Extension &gt; BuiltIn)
    /// and resets the per-language resolution cache.
    /// </summary>
    public IReadOnlyList<CodeSnippetDefinition> LoadCatalog(
        string? profileDirectory,
        string? workspaceRoot,
        IReadOnlyList<ExtensionSnippetContribution>? extensionSnippets = null)
    {
        var aggregated = new List<CodeSnippetDefinition>(BuiltInSnippets.Count + 64);

        // 1. User snippets: <profileDir>/snippets/*.code-snippets and <profileDir>/snippets/{lang}.json
        if (!string.IsNullOrWhiteSpace(profileDirectory))
        {
            var userSnippetsDir = Path.Combine(profileDirectory.Trim(), "snippets");
            LoadDirectorySnippets(userSnippetsDir, SnippetSourceKind.User, includeLanguageJsonFiles: true, labelPrefix: "user", aggregated);
        }

        // 2. Workspace snippets: <workspaceRoot>/.vscode/*.code-snippets
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var workspaceSnippetsDir = Path.Combine(workspaceRoot.Trim(), ".vscode");
            LoadDirectorySnippets(workspaceSnippetsDir, SnippetSourceKind.Workspace, includeLanguageJsonFiles: false, labelPrefix: "workspace", aggregated);
        }

        // 3. Enabled extension snippets
        if (extensionSnippets is { Count: > 0 })
        {
            for (int i = 0; i < extensionSnippets.Count; i++)
            {
                var contrib = extensionSnippets[i];
                if (contrib is null || string.IsNullOrWhiteSpace(contrib.SnippetFilePath))
                    continue;

                var loaded = LoadSnippetFile(
                    contrib.SnippetFilePath,
                    SnippetSourceKind.Extension,
                    contrib.LanguageId,
                    sourceLabel: string.IsNullOrWhiteSpace(contrib.ExtensionId) ? "extension" : contrib.ExtensionId.Trim());

                if (loaded.Count > 0)
                    aggregated.AddRange(loaded);
            }
        }

        // 4. Built-in multi-language snippets
        aggregated.AddRange(BuiltInSnippets);

        // Sort strictly by precedence descending (User > Workspace > Extension > BuiltIn), preserving file order within each tier.
        var ordered = aggregated
            .Select(static (snippet, index) => (snippet, index))
            .OrderByDescending(static x => (int)x.snippet.Source)
            .ThenBy(static x => x.index)
            .Select(static x => x.snippet)
            .ToArray();

        lock (sync)
        {
            allSnippets = ordered;
            languageCache = new Dictionary<string, IReadOnlyList<CodeSnippetDefinition>>(StringComparer.OrdinalIgnoreCase);
        }

        return ordered;
    }

    /// <summary>
    /// Resolves all snippets applicable to <paramref name="languageId"/> (exact normalized language match
    /// plus global empty-scope snippets), deduplicated by <c>(Prefix, Name)</c> favoring higher-precedence sources.
    /// </summary>
    public IReadOnlyList<CodeSnippetDefinition> GetSnippetsForLanguage(string languageId)
    {
        var normalizedLang = string.IsNullOrWhiteSpace(languageId)
            ? LanguageRegistry.PlaintextId
            : LanguageRegistry.NormalizeLanguageId(languageId);

        CodeSnippetDefinition[] snapshot;
        lock (sync)
        {
            if (languageCache.TryGetValue(normalizedLang, out var cached))
                return cached;
            snapshot = allSnippets;
        }

        var resolved = ResolveForLanguage(snapshot, normalizedLang);

        lock (sync)
        {
            if (ReferenceEquals(allSnippets, snapshot))
                languageCache[normalizedLang] = resolved;
        }

        return resolved;
    }

    /// <summary>
    /// Parses a VS Code JSONC snippet file (supporting <c>//</c>, <c>/* */</c>, trailing commas,
    /// string or array <c>prefix</c>, string or array <c>body</c>, and comma-separated <c>scope</c>).
    /// Never throws on malformed input.
    /// </summary>
    public static IReadOnlyList<CodeSnippetDefinition> ParseSnippetFileJson(
        string? json,
        SnippetSourceKind source = SnippetSourceKind.User,
        string? defaultLanguageId = null,
        string? sourceLabel = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        string[]? fallbackScopes = string.IsNullOrWhiteSpace(defaultLanguageId)
            ? null
            : [LanguageRegistry.NormalizeLanguageId(defaultLanguageId)];

        try
        {
            using var doc = JsonDocument.Parse(json, JsoncOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return [];

            var results = new List<CodeSnippetDefinition>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var name = prop.Name.Trim();
                if (name.Length == 0 || prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var obj = prop.Value;
                var prefixes = ReadPrefixes(obj);
                if (prefixes.Length == 0)
                    continue;

                var body = ReadBody(obj);
                if (body is null)
                    continue;

                var description = ReadDescription(obj);
                var scopes = ReadScopes(obj, fallbackScopes);

                results.Add(new CodeSnippetDefinition(
                    Name: name,
                    Prefixes: prefixes,
                    Body: body,
                    Description: description,
                    Scopes: scopes,
                    Source: source,
                    SourceLabel: sourceLabel));
            }

            return results.AsReadOnly();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Loads and parses a VS Code snippet JSONC file from disk, returning an empty list cleanly
    /// when the file is missing, unreadable, oversized, or malformed.
    /// </summary>
    public static IReadOnlyList<CodeSnippetDefinition> LoadSnippetFile(
        string filePath,
        SnippetSourceKind source = SnippetSourceKind.User,
        string? defaultLanguageId = null,
        string? sourceLabel = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return [];

        try
        {
            var fullPath = Path.GetFullPath(filePath.Trim());
            if (!File.Exists(fullPath))
                return [];

            var info = new FileInfo(fullPath);
            if (info.Length == 0 || info.Length > MaxSnippetFileBytes)
                return [];

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            return ParseSnippetFileJson(text, source, defaultLanguageId, sourceLabel ?? Path.GetFileName(fullPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reads an extension's <c>package.json</c> <c>contributes.snippets</c> declarations safely,
    /// rejecting any path traversal or symlink escape outside <paramref name="extensionRootDirectory"/>.
    /// </summary>
    public static IReadOnlyList<ExtensionSnippetContribution> DiscoverExtensionSnippetFiles(
        string extensionRootDirectory,
        string? extensionIdOverride = null)
    {
        if (string.IsNullOrWhiteSpace(extensionRootDirectory))
            return [];

        string normalizedRoot;
        string realRoot;
        try
        {
            normalizedRoot = NormalizeDirectoryPath(extensionRootDirectory);
            if (!Directory.Exists(normalizedRoot))
                return [];
            realRoot = ResolveRealPathSafe(normalizedRoot);
        }
        catch
        {
            return [];
        }

        var manifestPath = Path.Combine(normalizedRoot, "package.json");
        if (!File.Exists(manifestPath))
            return [];

        string manifestJson;
        try
        {
            var info = new FileInfo(manifestPath);
            if (info.Length == 0 || info.Length > MaxSnippetFileBytes)
                return [];
            manifestJson = File.ReadAllText(manifestPath, Encoding.UTF8);
        }
        catch
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(manifestJson, JsoncOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return [];

            var extensionId = ResolveExtensionId(root, normalizedRoot, extensionIdOverride);

            if (!root.TryGetProperty("contributes", out var contributes) ||
                contributes.ValueKind != JsonValueKind.Object ||
                !contributes.TryGetProperty("snippets", out var snippetsElem) ||
                snippetsElem.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var discovered = new List<ExtensionSnippetContribution>();
            var seen = new HashSet<(string? Lang, string FilePath)>();

            foreach (var item in snippetsElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                if (!item.TryGetProperty("path", out var pathProp) || pathProp.ValueKind != JsonValueKind.String)
                    continue;

                var rawRelPath = pathProp.GetString();
                if (!TryResolveContainedFilePath(normalizedRoot, realRoot, rawRelPath, out var resolvedPath))
                    continue;

                string? languageId = null;
                if (item.TryGetProperty("language", out var langProp) &&
                    langProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(langProp.GetString()))
                {
                    languageId = LanguageRegistry.NormalizeLanguageId(langProp.GetString());
                }

                if (seen.Add((languageId, resolvedPath)))
                    discovered.Add(new ExtensionSnippetContribution(extensionId, languageId, resolvedPath));
            }

            return discovered.AsReadOnly();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Expands standard VS Code snippet variables (<c>$VAR</c>, <c>${VAR}</c>, <c>${VAR:default}</c>,
    /// including variables nested inside tab-stop defaults like <c>${1:${TM_FILENAME_BASE}}</c>)
    /// while preserving all tab-stop placeholders (<c>$0</c>, <c>$1</c>, <c>${1:default}</c>, <c>${2|a,b|}</c>) intact.
    /// </summary>
    public static string ExpandVariables(string? body, SnippetVariableContext? context)
    {
        if (string.IsNullOrEmpty(body))
            return string.Empty;

        if (!body.Contains('$'))
            return body;

        var ctx = context ?? SnippetVariableContext.Empty;
        return ExpandVariablesCore(body, ctx, escapeForPlaceholderDefault: false, depth: 0);
    }

    /// <summary>
    /// Removes snippet tab-stop markers and unwraps placeholder defaults / choice first options
    /// to produce clean human-readable preview text for completion documentation.
    /// </summary>
    public static string StripPlaceholdersForPlainPreview(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return string.Empty;

        return StripPlaceholdersCore(body, depth: 0);
    }

    /// <summary>
    /// Expands variables using <paramref name="context"/> and strips tab-stop placeholders for preview display.
    /// </summary>
    public static string StripPlaceholdersForPlainPreview(string? body, SnippetVariableContext context) =>
        StripPlaceholdersForPlainPreview(ExpandVariables(body, context));

    private static IReadOnlyList<CodeSnippetDefinition> ResolveForLanguage(
        CodeSnippetDefinition[] all,
        string normalizedLanguageId)
    {
        var seenPrefixName = new HashSet<(string Prefix, string Name)>(PrefixNameComparer.Instance);
        var matched = new List<CodeSnippetDefinition>();

        for (int i = 0; i < all.Length; i++)
        {
            var snippet = all[i];
            if (!MatchesLanguage(snippet, normalizedLanguageId))
                continue;

            List<string>? keptPrefixes = null;
            bool allKept = true;

            for (int p = 0; p < snippet.Prefixes.Count; p++)
            {
                var prefix = snippet.Prefixes[p];
                if (seenPrefixName.Add((prefix, snippet.Name)))
                {
                    keptPrefixes?.Add(prefix);
                }
                else
                {
                    if (allKept)
                    {
                        allKept = false;
                        keptPrefixes = new List<string>(snippet.Prefixes.Count - 1);
                        for (int k = 0; k < p; k++)
                            keptPrefixes.Add(snippet.Prefixes[k]);
                    }
                }
            }

            if (allKept)
            {
                matched.Add(snippet);
            }
            else if (keptPrefixes is { Count: > 0 })
            {
                matched.Add(snippet with { Prefixes = keptPrefixes.ToArray() });
            }
        }

        return matched.AsReadOnly();
    }

    private static bool MatchesLanguage(CodeSnippetDefinition snippet, string normalizedLanguageId)
    {
        if (snippet.Scopes.Count == 0)
            return true;

        for (int i = 0; i < snippet.Scopes.Count; i++)
        {
            if (string.Equals(snippet.Scopes[i], normalizedLanguageId, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void LoadDirectorySnippets(
        string directoryPath,
        SnippetSourceKind source,
        bool includeLanguageJsonFiles,
        string labelPrefix,
        List<CodeSnippetDefinition> target)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
                return;

            var files = Directory.GetFiles(directoryPath);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < files.Length; i++)
            {
                var file = files[i];
                var fileName = Path.GetFileName(file);
                if (fileName.EndsWith(".code-snippets", StringComparison.OrdinalIgnoreCase))
                {
                    var loaded = LoadSnippetFile(file, source, defaultLanguageId: null, sourceLabel: $"{labelPrefix}:{fileName}");
                    if (loaded.Count > 0)
                        target.AddRange(loaded);
                }
                else if (includeLanguageJsonFiles && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    var langStem = Path.GetFileNameWithoutExtension(fileName);
                    if (string.IsNullOrWhiteSpace(langStem))
                        continue;

                    var langId = LanguageRegistry.NormalizeLanguageId(langStem);
                    var loaded = LoadSnippetFile(file, source, defaultLanguageId: langId, sourceLabel: $"{labelPrefix}:{fileName}");
                    if (loaded.Count > 0)
                        target.AddRange(loaded);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            // Ignore unreadable snippet folders cleanly.
        }
    }

    private static string[] ReadPrefixes(JsonElement obj)
    {
        if (!obj.TryGetProperty("prefix", out var prop))
            return [];

        if (prop.ValueKind == JsonValueKind.String)
        {
            var single = prop.GetString()?.Trim();
            return string.IsNullOrEmpty(single) ? [] : [single];
        }

        if (prop.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>(prop.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var elem in prop.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                    continue;
                var val = elem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(val) && seen.Add(val))
                    list.Add(val);
            }
            return [.. list];
        }

        return [];
    }

    private static string? ReadBody(JsonElement obj)
    {
        if (!obj.TryGetProperty("body", out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.String)
            return NormalizeLf(prop.GetString() ?? string.Empty);

        if (prop.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            bool first = true;
            foreach (var elem in prop.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                    continue;
                if (!first)
                    sb.Append('\n');
                first = false;
                sb.Append(NormalizeLf(elem.GetString() ?? string.Empty));
            }
            return first ? string.Empty : sb.ToString();
        }

        return null;
    }

    private static string? ReadDescription(JsonElement obj)
    {
        if (!obj.TryGetProperty("description", out var prop))
            return null;

        if (prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        if (prop.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var elem in prop.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                    continue;
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(elem.GetString());
            }
            return sb.Length == 0 ? null : sb.ToString().Trim();
        }

        return null;
    }

    private static string[] ReadScopes(JsonElement obj, string[]? fallbackScopes)
    {
        if (obj.TryGetProperty("scope", out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var raw = prop.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var list = new List<string>(parts.Length);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length == 0)
                        continue;
                    var normalized = LanguageRegistry.NormalizeLanguageId(parts[i]);
                    if (seen.Add(normalized))
                        list.Add(normalized);
                }

                if (list.Count > 0)
                    return [.. list];
            }
        }

        return fallbackScopes ?? [];
    }

    private static string NormalizeLf(string value)
    {
        if (!value.Contains('\r'))
            return value;

        var lf = value.Replace("\r\n", "\n", StringComparison.Ordinal);
        return lf.Contains('\r') ? lf.Replace('\r', '\n') : lf;
    }

    private static string ResolveExtensionId(JsonElement packageRoot, string normalizedRoot, string? overrideId)
    {
        if (!string.IsNullOrWhiteSpace(overrideId))
            return overrideId.Trim();

        string? publisher = packageRoot.TryGetProperty("publisher", out var pubProp) && pubProp.ValueKind == JsonValueKind.String
            ? pubProp.GetString()?.Trim()
            : null;
        string? name = packageRoot.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString()?.Trim()
            : null;

        if (!string.IsNullOrEmpty(publisher) && !string.IsNullOrEmpty(name))
            return $"{publisher}.{name}";
        if (!string.IsNullOrEmpty(name))
            return name;

        return Path.GetFileName(normalizedRoot);
    }

    private static bool TryResolveContainedFilePath(
        string normalizedRoot,
        string realRoot,
        string? rawRelativePath,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawRelativePath))
            return false;

        var trimmed = rawRelativePath.Trim();
        if (trimmed.Contains('\0'))
            return false;

        // Reject absolute / drive-rooted / UNC paths before combining.
        if (Path.IsPathRooted(trimmed) ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':'))
        {
            return false;
        }

        try
        {
            var combined = Path.GetFullPath(Path.Combine(normalizedRoot, trimmed.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsPathStrictlyInsideRoot(combined, normalizedRoot))
                return false;

            if (!File.Exists(combined))
                return false;

            // Prevent symlink escapes outside the extension directory.
            var realTarget = ResolveRealPathSafe(combined);
            if (!IsPathStrictlyInsideRoot(realTarget, realRoot))
                return false;

            resolvedPath = combined;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPathStrictlyInsideRoot(string fullPath, string normalizedRoot)
    {
        if (fullPath.Length <= normalizedRoot.Length)
            return false;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(normalizedRoot, comparison))
            return false;

        char lastRootChar = normalizedRoot[^1];
        if (lastRootChar == Path.DirectorySeparatorChar || lastRootChar == Path.AltDirectorySeparatorChar)
            return true;

        char boundary = fullPath[normalizedRoot.Length];
        return boundary == Path.DirectorySeparatorChar || boundary == Path.AltDirectorySeparatorChar;
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        if (root is not null && Documents.PathComparer.Equals(full, root))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string ResolveRealPathSafe(string fullPath)
    {
        try
        {
            var target = Directory.ResolveLinkTarget(fullPath, returnFinalTarget: true)
                ?? File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
            return target is not null ? NormalizeDirectoryPath(target.FullName) : fullPath;
        }
        catch
        {
            return fullPath;
        }
    }

    private static string ExpandVariablesCore(
        string text,
        SnippetVariableContext ctx,
        bool escapeForPlaceholderDefault,
        int depth)
    {
        if (depth > 8 || text.Length == 0)
            return text;

        var sb = new StringBuilder(text.Length + 16);
        int i = 0;

        while (i < text.Length)
        {
            char c = text[i];

            // Preserve snippet escape sequences (\$ \\ \}) verbatim so InsertSnippet interprets them accurately.
            if (c == '\\' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                if (next is '$' or '}' or '\\')
                {
                    sb.Append('\\');
                    sb.Append(next);
                    i += 2;
                    continue;
                }
            }

            if (c != '$' || i + 1 >= text.Length)
            {
                sb.Append(c);
                i++;
                continue;
            }

            char afterDollar = text[i + 1];

            // 1. Bare tab-stop ($0, $1, ...) -> preserve verbatim.
            if (char.IsAsciiDigit(afterDollar))
            {
                int start = i;
                i += 2;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                    i++;
                sb.Append(text, start, i - start);
                continue;
            }

            // 2. Bare variable ($TM_FILENAME_BASE, $CURRENT_YEAR, ...)
            if (IsIdentifierStart(afterDollar))
            {
                int nameStart = i + 1;
                int nameEnd = nameStart + 1;
                while (nameEnd < text.Length && IsIdentifierPart(text[nameEnd]))
                    nameEnd++;

                var varName = text[nameStart..nameEnd];
                if (TryResolveVariable(varName, ctx, out var resolved))
                {
                    AppendVariableValue(sb, resolved, escapeForPlaceholderDefault);
                }
                else
                {
                    sb.Append(text, i, nameEnd - i);
                }

                i = nameEnd;
                continue;
            }

            // 3. Braced placeholder or variable (${...})
            if (afterDollar == '{')
            {
                int closeIdx = FindMatchingBrace(text, i + 1);
                if (closeIdx < 0)
                {
                    sb.Append('$');
                    i++;
                    continue;
                }

                var inner = text[(i + 2)..closeIdx];
                if (inner.Length > 0 && char.IsAsciiDigit(inner[0]))
                {
                    // Tab-stop placeholder: ${1}, ${1:default}, ${1|a,b|}.
                    int digitEnd = 0;
                    while (digitEnd < inner.Length && char.IsAsciiDigit(inner[digitEnd]))
                        digitEnd++;

                    if (digitEnd < inner.Length && inner[digitEnd] == ':')
                    {
                        var digits = inner[..digitEnd];
                        var defaultExpr = inner[(digitEnd + 1)..];
                        var expandedDefault = ExpandVariablesCore(defaultExpr, ctx, escapeForPlaceholderDefault: true, depth + 1);
                        sb.Append("${");
                        sb.Append(digits);
                        sb.Append(':');
                        sb.Append(expandedDefault);
                        sb.Append('}');
                    }
                    else
                    {
                        // Bare braced tab-stop (${1}) or choice (${1|a,b|}) -> preserve verbatim.
                        sb.Append(text, i, (closeIdx - i) + 1);
                    }

                    i = closeIdx + 1;
                    continue;
                }

                if (inner.Length > 0 && IsIdentifierStart(inner[0]))
                {
                    int nameEnd = 1;
                    while (nameEnd < inner.Length && IsIdentifierPart(inner[nameEnd]))
                        nameEnd++;

                    var varName = inner[..nameEnd];
                    if (nameEnd == inner.Length)
                    {
                        // ${VAR}
                        if (TryResolveVariable(varName, ctx, out var resolved))
                            AppendVariableValue(sb, resolved, escapeForPlaceholderDefault);
                        else
                            sb.Append(text, i, (closeIdx - i) + 1);

                        i = closeIdx + 1;
                        continue;
                    }

                    if (inner[nameEnd] == ':')
                    {
                        // ${VAR:default}
                        if (TryResolveVariable(varName, ctx, out var resolved))
                        {
                            if (!string.IsNullOrEmpty(resolved))
                            {
                                AppendVariableValue(sb, resolved, escapeForPlaceholderDefault);
                            }
                            else
                            {
                                var defaultExpr = inner[(nameEnd + 1)..];
                                var expandedDefault = ExpandVariablesCore(defaultExpr, ctx, escapeForPlaceholderDefault, depth + 1);
                                sb.Append(expandedDefault);
                            }
                        }
                        else
                        {
                            sb.Append(text, i, (closeIdx - i) + 1);
                        }

                        i = closeIdx + 1;
                        continue;
                    }
                }

                sb.Append(text, i, (closeIdx - i) + 1);
                i = closeIdx + 1;
                continue;
            }

            sb.Append('$');
            i++;
        }

        return sb.ToString();
    }

    private static string StripPlaceholdersCore(string text, int depth)
    {
        if (depth > 8 || text.Length == 0)
            return text;

        var sb = new StringBuilder(text.Length);
        int i = 0;

        while (i < text.Length)
        {
            char c = text[i];

            if (c == '\\' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                if (next is '$' or '}' or '\\' or ',' or '|')
                {
                    sb.Append(next);
                    i += 2;
                    continue;
                }
            }

            if (c != '$' || i + 1 >= text.Length)
            {
                sb.Append(c);
                i++;
                continue;
            }

            char afterDollar = text[i + 1];

            // Bare tab-stop ($0, $1) -> strip.
            if (char.IsAsciiDigit(afterDollar))
            {
                i += 2;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                    i++;
                continue;
            }

            // Bare known variable ($TM_SELECTED_TEXT, ...) -> strip cleanly.
            if (IsIdentifierStart(afterDollar))
            {
                int nameStart = i + 1;
                int nameEnd = nameStart + 1;
                while (nameEnd < text.Length && IsIdentifierPart(text[nameEnd]))
                    nameEnd++;

                var varName = text[nameStart..nameEnd];
                if (!KnownVariableNames.Contains(varName))
                    sb.Append(text, i, nameEnd - i);

                i = nameEnd;
                continue;
            }

            if (afterDollar == '{')
            {
                int closeIdx = FindMatchingBrace(text, i + 1);
                if (closeIdx < 0)
                {
                    sb.Append('$');
                    i++;
                    continue;
                }

                var inner = text[(i + 2)..closeIdx];
                if (inner.Length > 0 && char.IsAsciiDigit(inner[0]))
                {
                    int digitEnd = 0;
                    while (digitEnd < inner.Length && char.IsAsciiDigit(inner[digitEnd]))
                        digitEnd++;

                    if (digitEnd == inner.Length)
                    {
                        // ${1} -> strip.
                    }
                    else if (inner[digitEnd] == ':')
                    {
                        // ${1:default} -> recursively unwrap default.
                        sb.Append(StripPlaceholdersCore(inner[(digitEnd + 1)..], depth + 1));
                    }
                    else if (inner[digitEnd] == '|' && inner.EndsWith('|') && inner.Length > digitEnd + 2)
                    {
                        // ${2|choice1,choice2|} -> pick first choice.
                        var choicesSpan = inner[(digitEnd + 1)..^1];
                        sb.Append(ExtractFirstChoice(choicesSpan));
                    }
                    else
                    {
                        sb.Append(text, i, (closeIdx - i) + 1);
                    }

                    i = closeIdx + 1;
                    continue;
                }

                if (inner.Length > 0 && IsIdentifierStart(inner[0]))
                {
                    int nameEnd = 1;
                    while (nameEnd < inner.Length && IsIdentifierPart(inner[nameEnd]))
                        nameEnd++;

                    var varName = inner[..nameEnd];
                    if (KnownVariableNames.Contains(varName))
                    {
                        if (nameEnd < inner.Length && inner[nameEnd] == ':')
                            sb.Append(StripPlaceholdersCore(inner[(nameEnd + 1)..], depth + 1));
                        i = closeIdx + 1;
                        continue;
                    }
                }

                sb.Append(text, i, (closeIdx - i) + 1);
                i = closeIdx + 1;
                continue;
            }

            sb.Append('$');
            i++;
        }

        return sb.ToString();
    }

    private static string ExtractFirstChoice(string choicesContent)
    {
        var sb = new StringBuilder(choicesContent.Length);
        for (int i = 0; i < choicesContent.Length; i++)
        {
            char c = choicesContent[i];
            if (c == '\\' && i + 1 < choicesContent.Length)
            {
                sb.Append(choicesContent[++i]);
                continue;
            }
            if (c == ',')
                break;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static int FindMatchingBrace(string text, int openBraceIndex)
    {
        int depth = 0;
        for (int i = openBraceIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static void AppendVariableValue(StringBuilder sb, string value, bool escapeForPlaceholderDefault)
    {
        if (!escapeForPlaceholderDefault || value.Length == 0)
        {
            sb.Append(value);
            return;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is '$' or '}' or '\\')
                sb.Append('\\');
            sb.Append(c);
        }
    }

    private static bool TryResolveVariable(string variableName, SnippetVariableContext ctx, out string value)
    {
        if (!KnownVariableNames.Contains(variableName))
        {
            value = string.Empty;
            return false;
        }

        var now = ctx.Now ?? DateTimeOffset.Now;
        var filePath = string.IsNullOrWhiteSpace(ctx.FilePath) ? null : ctx.FilePath.Trim();

        value = variableName switch
        {
            "TM_FILENAME" => filePath is null ? string.Empty : Path.GetFileName(filePath),
            "TM_FILENAME_BASE" => filePath is null ? string.Empty : Path.GetFileNameWithoutExtension(filePath),
            "TM_FILEPATH" => filePath ?? string.Empty,
            "TM_DIRECTORY" => filePath is null ? string.Empty : (Path.GetDirectoryName(filePath) ?? string.Empty),
            "TM_SELECTED_TEXT" => ctx.SelectedText ?? string.Empty,
            "TM_CURRENT_LINE_NUMBER" or "TM_LINE_NUMBER" =>
                ctx.LineNumber.HasValue ? Math.Max(1, ctx.LineNumber.Value).ToString(CultureInfo.InvariantCulture) : string.Empty,
            "TM_LINE_INDEX" =>
                ctx.LineNumber.HasValue ? Math.Max(0, ctx.LineNumber.Value - 1).ToString(CultureInfo.InvariantCulture) : string.Empty,
            "CLIPBOARD" => ctx.ClipboardText ?? string.Empty,
            "LINE_COMMENT" => ctx.LineComment ?? string.Empty,
            "CURRENT_YEAR" => now.ToString("yyyy", CultureInfo.InvariantCulture),
            "CURRENT_YEAR_SHORT" => now.ToString("yy", CultureInfo.InvariantCulture),
            "CURRENT_MONTH" => now.ToString("MM", CultureInfo.InvariantCulture),
            "CURRENT_MONTH_NAME" => now.ToString("MMMM", CultureInfo.InvariantCulture),
            "CURRENT_MONTH_NAME_SHORT" => now.ToString("MMM", CultureInfo.InvariantCulture),
            "CURRENT_DATE" => now.ToString("dd", CultureInfo.InvariantCulture),
            "CURRENT_DAY_NAME" => now.ToString("dddd", CultureInfo.InvariantCulture),
            "CURRENT_DAY_NAME_SHORT" => now.ToString("ddd", CultureInfo.InvariantCulture),
            "CURRENT_HOUR" => now.ToString("HH", CultureInfo.InvariantCulture),
            "CURRENT_MINUTE" => now.ToString("mm", CultureInfo.InvariantCulture),
            "CURRENT_SECOND" => now.ToString("ss", CultureInfo.InvariantCulture),
            "CURRENT_SECONDS_UNIX" => now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            _ => string.Empty,
        };

        return true;
    }

    private static bool IsIdentifierStart(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';

    private static bool IsIdentifierPart(char c) =>
        IsIdentifierStart(c) || (c >= '0' && c <= '9');

    private static IReadOnlyList<CodeSnippetDefinition> CreateBuiltInSnippets()
    {
        string[] cs = ["csharp"];
        string[] tsJs = ["typescript", "javascript", "typescriptreact", "javascriptreact"];
        string[] tsOnly = ["typescript", "typescriptreact"];
        string[] py = ["python"];
        string[] cAndCpp = ["cpp", "c"];
        string[] cppOnly = ["cpp"];
        string[] cOnly = ["c"];

        static CodeSnippetDefinition BuiltIn(string name, string prefix, string body, string description, string[] scopes) =>
            new(name, [prefix], body, description, scopes, SnippetSourceKind.BuiltIn, "builtin");

        return
        [
            // C#
            BuiltIn("Auto Property", "prop", "public ${1:int} ${2:MyProperty} { get; set; }$0", "Auto-implemented C# property", cs),
            BuiltIn("Constructor", "ctor", "public ${1:${TM_FILENAME_BASE}}(${2})\n{\n    $0\n}", "Constructor declaration", cs),
            BuiltIn("Console WriteLine", "cw", "Console.WriteLine(${1});$0", "Write line to Console", cs),
            BuiltIn("Public Class", "class", "public sealed class ${1:${TM_FILENAME_BASE}}\n{\n    $0\n}", "Class declaration", cs),
            BuiltIn("Public Record", "record", "public sealed record ${1:${TM_FILENAME_BASE}}(${2:string Name});$0", "Record declaration", cs),
            BuiltIn("If Statement", "if", "if (${1:condition})\n{\n    $0\n}", "If block", cs),
            BuiltIn("Try Catch", "try", "try\n{\n    ${1:$TM_SELECTED_TEXT}\n}\ncatch (${2:Exception} ${3:ex})\n{\n    $0\n}", "Try/catch block", cs),
            BuiltIn("Foreach Loop", "foreach", "foreach (var ${1:item} in ${2:collection})\n{\n    $0\n}", "Foreach loop", cs),
            BuiltIn("Async Method", "async", "public async Task<${1:bool}> ${2:ExecuteAsync}(${3:CancellationToken cancellationToken = default})\n{\n    $0\n}", "Async Task method", cs),

            // TypeScript / JavaScript
            BuiltIn("Console Log", "log", "console.log(${1});$0", "Log output to console", tsJs),
            BuiltIn("Function Declaration", "fn", "function ${1:name}(${2:params}) {\n  $0\n}", "Function declaration", tsJs),
            BuiltIn("Arrow Function", "afn", "const ${1:name} = (${2:params}) => {\n  $0\n};", "Arrow function expression", tsJs),
            BuiltIn("ES Import", "imp", "import { ${2:name} } from '${1:module}';$0", "ES module named import", tsJs),
            BuiltIn("Try Catch Block", "try", "try {\n  ${1:$TM_SELECTED_TEXT}\n} catch (${2:error}) {\n  $0\n}", "Try/catch block", tsJs),
            BuiltIn("TypeScript Interface", "iface", "export interface ${1:${TM_FILENAME_BASE}} {\n  ${2:id}: ${3:string};\n  $0\n}", "TypeScript interface declaration", tsOnly),

            // Python
            BuiltIn("Function Definition", "def", "def ${1:func_name}(${2:args}):\n    ${0:pass}", "Python function definition", py),
            BuiltIn("Class Definition", "cls", "class ${1:${TM_FILENAME_BASE}}:\n    def __init__(self${2:}):\n        ${0:pass}", "Python class definition", py),
            BuiltIn("Main Guard", "main", "if __name__ == \"__main__\":\n    ${0:main()}", "Python main entry point guard", py),
            BuiltIn("Try Except", "try", "try:\n    ${1:pass}\nexcept ${2:Exception} as ${3:ex}:\n    ${0:raise}", "Python try/except block", py),
            BuiltIn("For Loop", "for", "for ${1:item} in ${2:iterable}:\n    ${0:pass}", "Python for loop", py),

            // C / C++
            BuiltIn("Main Function", "main", "int main(int argc, char* argv[]) {\n    $0\n    return 0;\n}", "C/C++ main entry function", cAndCpp),
            BuiltIn("For Loop", "for", "for (int ${1:i} = 0; ${1:i} < ${2:count}; ++${1:i}) {\n    $0\n}", "C/C++ indexed for loop", cAndCpp),
            BuiltIn("Struct Declaration", "struct", "struct ${1:${TM_FILENAME_BASE}} {\n    $0\n};", "C/C++ struct declaration", cAndCpp),
            BuiltIn("Include Header (C++)", "inc", "#include <${1:iostream}>$0", "C++ #include directive", cppOnly),
            BuiltIn("Include Header (C)", "inc", "#include <${1:stdio.h}>$0", "C #include directive", cOnly),
        ];
    }

    private sealed class PrefixNameComparer : IEqualityComparer<(string Prefix, string Name)>
    {
        public static PrefixNameComparer Instance { get; } = new();

        public bool Equals((string Prefix, string Name) x, (string Prefix, string Name) y) =>
            string.Equals(x.Prefix, y.Prefix, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Prefix, string Name) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Prefix),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
    }
}
