using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwA.Code.Core.Configuration;

namespace AwA.Code.Core.Workspace;

/// <summary>
/// Single folder entry declared inside a VS Code multi-root <c>.code-workspace</c> manifest.
/// </summary>
public sealed record CodeWorkspaceFolderEntry(
    string RawPath,
    string ResolvedPath,
    string DisplayName,
    string? ExplicitName = null);

/// <summary>
/// Workspace-level extension recommendations parsed from the <c>extensions</c> section
/// of a <c>.code-workspace</c> manifest.
/// </summary>
public sealed record CodeWorkspaceExtensionsSection(
    IReadOnlyList<string> Recommendations,
    IReadOnlyList<string> UnwantedRecommendations)
{
    public static CodeWorkspaceExtensionsSection Empty { get; } = new([], []);
}

/// <summary>
/// Immutable, reflection-free representation of an official VS Code multi-root
/// <c>.code-workspace</c> JSONC manifest, preserving <c>folders</c>, <c>settings</c>,
/// <c>launch</c>, <c>tasks</c>, <c>extensions</c>, and any non-fatal parse diagnostics.
/// </summary>
public sealed record CodeWorkspaceDocument(
    string FilePath,
    IReadOnlyList<CodeWorkspaceFolderEntry> Folders,
    string? SettingsRawJson,
    string? LaunchRawJson,
    string? TasksRawJson,
    CodeWorkspaceExtensionsSection Extensions,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Reflection-free, AOT-safe parser, editor, serializer, and atomic file I/O helper for official
/// VS Code multi-root <c>.code-workspace</c> JSONC manifests.
/// </summary>
public static class CodeWorkspaceFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private static readonly JsonDocumentOptions JsoncReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    private static readonly JsonWriterOptions IndentedWriteOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Parses a VS Code <c>.code-workspace</c> JSONC document without throwing on malformed JSON
    /// or malformed entries. Relative folder paths are resolved against the directory containing
    /// <paramref name="filePath"/> with symlink-safe canonicalization, and duplicate resolved folder
    /// paths are deduplicated preserving first-seen order.
    /// </summary>
    public static CodeWorkspaceDocument Parse(string filePath, string jsoncText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(jsoncText);

        var fullFilePath = Path.GetFullPath(filePath.Trim());
        var baseDirectory = GetBaseDirectory(fullFilePath);
        var diagnostics = new List<string>();

        var source = StripLeadingBom(jsoncText);
        if (InspectJsoncContent(source.AsSpan(), out bool hasUnterminatedBlockComment))
        {
            return EmptyDocument(fullFilePath, diagnostics);
        }

        if (hasUnterminatedBlockComment)
        {
            diagnostics.Add("Unterminated block comment in workspace file.");
            return EmptyDocument(fullFilePath, diagnostics);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(source, JsoncReadOptions);
        }
        catch (JsonException ex)
        {
            diagnostics.Add($"Invalid JSONC syntax: {ex.Message}");
            return EmptyDocument(fullFilePath, diagnostics);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add($"Workspace manifest root must be a JSON object, but found {root.ValueKind}.");
                return EmptyDocument(fullFilePath, diagnostics);
            }

            var folders = ParseFolders(root, baseDirectory, diagnostics);
            var settingsRawJson = ParseRawObjectSection(root, "settings", diagnostics);
            var launchRawJson = ParseRawObjectSection(root, "launch", diagnostics);
            var tasksRawJson = ParseRawObjectSection(root, "tasks", diagnostics);
            var extensions = ParseExtensionsSection(root, diagnostics);

            return new CodeWorkspaceDocument(
                FilePath: fullFilePath,
                Folders: folders,
                SettingsRawJson: settingsRawJson,
                LaunchRawJson: launchRawJson,
                TasksRawJson: tasksRawJson,
                Extensions: extensions,
                Diagnostics: diagnostics);
        }
    }

    /// <summary>
    /// Synchronously reads and parses a <c>.code-workspace</c> file from disk, surfacing I/O or
    /// JSONC errors as non-fatal diagnostics instead of throwing.
    /// </summary>
    public static CodeWorkspaceDocument LoadFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullFilePath = Path.GetFullPath(filePath.Trim());
        try
        {
            var text = File.ReadAllText(fullFilePath, Encoding.UTF8);
            return Parse(fullFilePath, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return EmptyDocument(fullFilePath, [$"Failed to read workspace file '{fullFilePath}': {ex.Message}"]);
        }
    }

    /// <summary>
    /// Asynchronously reads and parses a <c>.code-workspace</c> file from disk, surfacing I/O or
    /// JSONC errors as non-fatal diagnostics instead of throwing.
    /// </summary>
    public static async Task<CodeWorkspaceDocument> LoadFromFileAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ct.ThrowIfCancellationRequested();

        var fullFilePath = Path.GetFullPath(filePath.Trim());
        try
        {
            var text = await File.ReadAllTextAsync(fullFilePath, Encoding.UTF8, ct).ConfigureAwait(false);
            return Parse(fullFilePath, text);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return EmptyDocument(fullFilePath, [$"Failed to read workspace file '{fullFilePath}': {ex.Message}"]);
        }
    }

    /// <summary>
    /// Returns a new <see cref="CodeWorkspaceDocument"/> with <paramref name="folderPath"/> added
    /// (deduplicating against existing canonical folder paths and optionally storing a path relative
    /// to <see cref="CodeWorkspaceDocument.FilePath"/>).
    /// </summary>
    public static CodeWorkspaceDocument AddFolder(
        CodeWorkspaceDocument doc,
        string folderPath,
        string? explicitName = null,
        bool preferRelative = true)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        var baseDirectory = GetBaseDirectory(doc.FilePath);
        var resolvedPath = ResolveFolderPath(baseDirectory, folderPath.Trim());
        var normalizedExplicitName = string.IsNullOrWhiteSpace(explicitName) ? null : explicitName.Trim();

        for (int i = 0; i < doc.Folders.Count; i++)
        {
            var existing = doc.Folders[i];
            if (!PathComparer.Equals(existing.ResolvedPath, resolvedPath))
                continue;

            if (normalizedExplicitName is null ||
                string.Equals(existing.ExplicitName, normalizedExplicitName, StringComparison.Ordinal))
            {
                return doc;
            }

            var updatedExisting = new List<CodeWorkspaceFolderEntry>(doc.Folders);
            updatedExisting[i] = existing with
            {
                DisplayName = normalizedExplicitName,
                ExplicitName = normalizedExplicitName,
            };
            return doc with { Folders = updatedExisting };
        }

        string rawPath;
        if (preferRelative)
        {
            var canonicalBase = CanonicalizePath(baseDirectory);
            var relative = Path.GetRelativePath(canonicalBase, resolvedPath);
            rawPath = Path.IsPathRooted(relative)
                ? relative
                : relative.Replace('\\', '/');
        }
        else
        {
            rawPath = resolvedPath;
        }

        var displayName = normalizedExplicitName ?? ComputeDefaultDisplayName(resolvedPath);
        var nextFolders = new List<CodeWorkspaceFolderEntry>(doc.Folders.Count + 1);
        nextFolders.AddRange(doc.Folders);
        nextFolders.Add(new CodeWorkspaceFolderEntry(
            RawPath: rawPath,
            ResolvedPath: resolvedPath,
            DisplayName: displayName,
            ExplicitName: normalizedExplicitName));

        return doc with { Folders = nextFolders };
    }

    /// <summary>
    /// Returns a new <see cref="CodeWorkspaceDocument"/> with any folder matching
    /// <paramref name="folderPath"/> (by canonical resolved path or raw path) removed.
    /// </summary>
    public static CodeWorkspaceDocument RemoveFolder(CodeWorkspaceDocument doc, string folderPath)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (string.IsNullOrWhiteSpace(folderPath) || doc.Folders.Count == 0)
            return doc;

        var trimmed = folderPath.Trim();
        var baseDirectory = GetBaseDirectory(doc.FilePath);
        string? targetResolved = null;
        try
        {
            targetResolved = ResolveFolderPath(baseDirectory, trimmed);
        }
        catch
        {
            // Fall back to raw path comparison if the input cannot be resolved.
        }

        var remaining = new List<CodeWorkspaceFolderEntry>(doc.Folders.Count);
        bool removed = false;
        for (int i = 0; i < doc.Folders.Count; i++)
        {
            var entry = doc.Folders[i];
            bool matches = (targetResolved is not null && PathComparer.Equals(entry.ResolvedPath, targetResolved)) ||
                PathComparer.Equals(entry.RawPath, trimmed);
            if (matches)
            {
                removed = true;
                continue;
            }

            remaining.Add(entry);
        }

        return removed ? doc with { Folders = remaining } : doc;
    }

    /// <summary>
    /// Returns a new <see cref="CodeWorkspaceDocument"/> with the folder at <paramref name="fromIndex"/>
    /// moved to <paramref name="toIndex"/>. Out-of-range or no-op moves return <paramref name="doc"/> unchanged.
    /// </summary>
    public static CodeWorkspaceDocument ReorderFolder(CodeWorkspaceDocument doc, int fromIndex, int toIndex)
    {
        ArgumentNullException.ThrowIfNull(doc);

        if (doc.Folders.Count <= 1 ||
            fromIndex < 0 || fromIndex >= doc.Folders.Count ||
            toIndex < 0 || toIndex >= doc.Folders.Count ||
            fromIndex == toIndex)
        {
            return doc;
        }

        var reordered = new List<CodeWorkspaceFolderEntry>(doc.Folders);
        var moved = reordered[fromIndex];
        reordered.RemoveAt(fromIndex);
        reordered.Insert(toIndex, moved);
        return doc with { Folders = reordered };
    }

    /// <summary>
    /// Serializes <paramref name="doc"/> as indented, reflection-free JSON using <see cref="Utf8JsonWriter"/>,
    /// preserving <c>folders</c>, <c>settings</c>, <c>launch</c>, <c>tasks</c>, and <c>extensions</c>.
    /// </summary>
    public static string Serialize(CodeWorkspaceDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var bytes = SerializeUtf8(doc);
        return Utf8NoBom.GetString(bytes);
    }

    /// <summary>
    /// Atomically writes <paramref name="doc"/> to <paramref name="targetPath"/> (or
    /// <see cref="CodeWorkspaceDocument.FilePath"/> when omitted) via a sibling temporary file
    /// and <see cref="File.Move(string, string, bool)"/> replacement.
    /// </summary>
    public static async Task SaveToFileAsync(
        CodeWorkspaceDocument doc,
        string? targetPath = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ct.ThrowIfCancellationRequested();

        var destination = string.IsNullOrWhiteSpace(targetPath) ? doc.FilePath : targetPath.Trim();
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);

        var fullDestination = Path.GetFullPath(destination);
        var directory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var payload = SerializeUtf8(doc);
        var tempFileName = $".{Path.GetFileName(fullDestination)}.{Guid.NewGuid():N}.tmp";
        var tempPath = string.IsNullOrEmpty(directory)
            ? tempFileName
            : Path.Combine(directory, tempFileName);

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16384,
                FileOptions.Asynchronous))
            {
                await fs.WriteAsync(payload, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullDestination, overwrite: true);
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Symlink-safe path canonicalization shared across workspace and local history components.
    /// </summary>
    public static string CanonicalizePath(string path) =>
        WorkspaceTrustStore.CanonicalizeFolderPath(path);

    private static byte[] SerializeUtf8(CodeWorkspaceDocument doc)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, IndentedWriteOptions))
        {
            writer.WriteStartObject();

            writer.WriteStartArray("folders");
            for (int i = 0; i < doc.Folders.Count; i++)
            {
                var folder = doc.Folders[i];
                var pathValue = string.IsNullOrWhiteSpace(folder.RawPath)
                    ? folder.ResolvedPath
                    : folder.RawPath;

                writer.WriteStartObject();
                writer.WriteString("path", pathValue);
                if (!string.IsNullOrWhiteSpace(folder.ExplicitName))
                    writer.WriteString("name", folder.ExplicitName.Trim());
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            WriteRawJsonSectionIfPresent(writer, "settings", doc.SettingsRawJson);
            WriteRawJsonSectionIfPresent(writer, "launch", doc.LaunchRawJson);
            WriteRawJsonSectionIfPresent(writer, "tasks", doc.TasksRawJson);

            var ext = doc.Extensions;
            if (ext is not null &&
                (ext.Recommendations.Count > 0 || ext.UnwantedRecommendations.Count > 0))
            {
                writer.WriteStartObject("extensions");
                if (ext.Recommendations.Count > 0)
                {
                    writer.WriteStartArray("recommendations");
                    for (int i = 0; i < ext.Recommendations.Count; i++)
                        writer.WriteStringValue(ext.Recommendations[i]);
                    writer.WriteEndArray();
                }

                if (ext.UnwantedRecommendations.Count > 0)
                {
                    writer.WriteStartArray("unwantedRecommendations");
                    for (int i = 0; i < ext.UnwantedRecommendations.Count; i++)
                        writer.WriteStringValue(ext.UnwantedRecommendations[i]);
                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteRawJsonSectionIfPresent(Utf8JsonWriter writer, string propertyName, string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return;

        var stripped = StripLeadingBom(rawJson);
        using var sectionDoc = JsonDocument.Parse(stripped, JsoncReadOptions);
        writer.WritePropertyName(propertyName);
        sectionDoc.RootElement.WriteTo(writer);
    }

    private static List<CodeWorkspaceFolderEntry> ParseFolders(
        JsonElement root,
        string baseDirectory,
        List<string> diagnostics)
    {
        var folders = new List<CodeWorkspaceFolderEntry>();
        if (!root.TryGetProperty("folders", out var foldersProp))
            return folders;

        if (foldersProp.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add($"Property 'folders' must be a JSON array, but found {foldersProp.ValueKind}.");
            return folders;
        }

        var seenResolved = new HashSet<string>(PathComparer);
        int index = 0;
        foreach (var item in foldersProp.EnumerateArray())
        {
            int currentIndex = index++;
            if (item.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add($"folders[{currentIndex}] must be a JSON object.");
                continue;
            }

            if (!item.TryGetProperty("path", out var pathProp) || pathProp.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add($"folders[{currentIndex}] is missing a valid string 'path' property.");
                continue;
            }

            var rawPath = pathProp.GetString()?.Trim();
            if (string.IsNullOrEmpty(rawPath))
            {
                diagnostics.Add($"folders[{currentIndex}].path is empty.");
                continue;
            }

            string resolvedPath;
            try
            {
                resolvedPath = ResolveFolderPath(baseDirectory, rawPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                diagnostics.Add($"folders[{currentIndex}].path '{rawPath}' is invalid: {ex.Message}");
                continue;
            }

            if (!seenResolved.Add(resolvedPath))
                continue;

            string? explicitName = null;
            if (item.TryGetProperty("name", out var nameProp))
            {
                if (nameProp.ValueKind == JsonValueKind.String)
                {
                    var trimmedName = nameProp.GetString()?.Trim();
                    explicitName = string.IsNullOrEmpty(trimmedName) ? null : trimmedName;
                }
                else if (nameProp.ValueKind != JsonValueKind.Null)
                {
                    diagnostics.Add($"folders[{currentIndex}].name must be a string.");
                }
            }

            var displayName = explicitName ?? ComputeDefaultDisplayName(resolvedPath);
            folders.Add(new CodeWorkspaceFolderEntry(
                RawPath: rawPath,
                ResolvedPath: resolvedPath,
                DisplayName: displayName,
                ExplicitName: explicitName));
        }

        return folders;
    }

    private static string? ParseRawObjectSection(
        JsonElement root,
        string propertyName,
        List<string> diagnostics)
    {
        if (!root.TryGetProperty(propertyName, out var prop))
            return null;

        if (prop.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add($"Property '{propertyName}' must be a JSON object, but found {prop.ValueKind}.");
            return null;
        }

        return SerializeElement(prop);
    }

    private static CodeWorkspaceExtensionsSection ParseExtensionsSection(
        JsonElement root,
        List<string> diagnostics)
    {
        if (!root.TryGetProperty("extensions", out var extProp))
            return CodeWorkspaceExtensionsSection.Empty;

        if (extProp.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add($"Property 'extensions' must be a JSON object, but found {extProp.ValueKind}.");
            return CodeWorkspaceExtensionsSection.Empty;
        }

        var recommendations = ParseStringListProperty(extProp, "recommendations", "extensions.recommendations", diagnostics);
        var unwanted = ParseStringListProperty(extProp, "unwantedRecommendations", "extensions.unwantedRecommendations", diagnostics);
        return new CodeWorkspaceExtensionsSection(recommendations, unwanted);
    }

    private static IReadOnlyList<string> ParseStringListProperty(
        JsonElement obj,
        string propertyName,
        string diagnosticPath,
        List<string> diagnostics)
    {
        if (!obj.TryGetProperty(propertyName, out var arrayProp))
            return [];

        if (arrayProp.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add($"Property '{diagnosticPath}' must be a JSON array, but found {arrayProp.ValueKind}.");
            return [];
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int idx = 0;
        foreach (var item in arrayProp.EnumerateArray())
        {
            int current = idx++;
            if (item.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add($"{diagnosticPath}[{current}] must be a string.");
                continue;
            }

            var value = item.GetString()?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                diagnostics.Add($"{diagnosticPath}[{current}] must be a non-empty string.");
                continue;
            }

            if (seen.Add(value))
                results.Add(value);
        }

        return results;
    }

    private static string SerializeElement(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, IndentedWriteOptions))
        {
            element.WriteTo(writer);
        }
        return Utf8NoBom.GetString(buffer.WrittenSpan);
    }

    private static string ResolveFolderPath(string baseDirectory, string rawPath)
    {
        var combined = Path.IsPathRooted(rawPath)
            ? rawPath
            : Path.Combine(baseDirectory, rawPath);
        return CanonicalizePath(combined);
    }

    private static string GetBaseDirectory(string fullFilePath) =>
        Path.GetDirectoryName(fullFilePath)
            ?? Path.GetPathRoot(fullFilePath)
            ?? Environment.CurrentDirectory;

    private static string ComputeDefaultDisplayName(string resolvedPath)
    {
        var trimmed = resolvedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(leaf) ? resolvedPath : leaf;
    }

    private static CodeWorkspaceDocument EmptyDocument(string fullFilePath, IReadOnlyList<string> diagnostics) =>
        new(
            FilePath: fullFilePath,
            Folders: [],
            SettingsRawJson: null,
            LaunchRawJson: null,
            TasksRawJson: null,
            Extensions: CodeWorkspaceExtensionsSection.Empty,
            Diagnostics: diagnostics);

    private static string StripLeadingBom(string text) =>
        text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    /// <summary>
    /// Scans JSONC text while preserving string literals to detect comment-only/empty documents
    /// and unterminated block comments cleanly before handing off to <see cref="JsonDocument"/>.
    /// </summary>
    private static bool InspectJsoncContent(ReadOnlySpan<char> source, out bool hasUnterminatedBlockComment)
    {
        hasUnterminatedBlockComment = false;
        bool hasToken = false;
        int i = 0;

        while (i < source.Length)
        {
            char c = source[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Single-line comment //
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                i += 2;
                while (i < source.Length && source[i] is not '\r' and not '\n')
                    i++;
                continue;
            }

            // Block comment /* ... */
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                i += 2;
                bool closed = false;
                while (i < source.Length)
                {
                    if (source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')
                    {
                        i += 2;
                        closed = true;
                        break;
                    }
                    i++;
                }

                if (!closed)
                {
                    hasUnterminatedBlockComment = true;
                    return false;
                }
                continue;
            }

            // String literal (must not treat // or /* inside strings as comments)
            if (c == '"')
            {
                hasToken = true;
                i++;
                while (i < source.Length)
                {
                    char sc = source[i];
                    if (sc == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (sc == '"' || sc is '\r' or '\n')
                    {
                        i++;
                        break;
                    }

                    i++;
                }
                continue;
            }

            hasToken = true;
            i++;
        }

        return !hasToken;
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
