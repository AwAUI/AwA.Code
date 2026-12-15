using System.Buffers;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.LanguageServices;

/// <summary>
/// Kind of symbol hierarchy rendered in the Hierarchy panel.
/// </summary>
public enum HierarchyKind
{
    CallHierarchy,
    TypeHierarchy,
}

/// <summary>
/// Traversal direction for Call Hierarchy or Type Hierarchy queries.
/// </summary>
public enum HierarchyDirection
{
    Incoming,
    Outgoing,
    Supertypes,
    Subtypes,
}

/// <summary>
/// 1-based line and column source location within a file.
/// </summary>
public readonly record struct HierarchyLocation(int LineNumber, int Column);

/// <summary>
/// Represents a callable or type symbol node in a Call Hierarchy or Type Hierarchy tree.
/// </summary>
public sealed record HierarchyItem(
    string Id,
    string Name,
    string? Detail,
    string SymbolKind,
    string FilePath,
    int LineNumber,
    int Column,
    int SelectionEndColumn,
    string? ContainerName = null,
    string? RawLspItemJson = null);

/// <summary>
/// Represents a directed relationship from a parent <see cref="HierarchyItem"/> to a related
/// <see cref="Target"/> symbol together with its source call sites or declaration sites.
/// </summary>
public sealed record HierarchyEdge(
    HierarchyItem Target,
    IReadOnlyList<HierarchyLocation> CallSites,
    string? RelationLabel = null);

/// <summary>
/// Immutable result snapshot for a Call Hierarchy or Type Hierarchy query.
/// </summary>
public sealed record HierarchyQueryResult(
    HierarchyKind Kind,
    HierarchyDirection Direction,
    HierarchyItem Root,
    IReadOnlyList<HierarchyEdge> Edges,
    string SourceEngine);

/// <summary>
/// 100% reflection-free, Native AOT / Trimming-safe LSP JSON codec for Call Hierarchy
/// (<c>textDocument/prepareCallHierarchy</c>, <c>callHierarchy/incomingCalls</c>, <c>callHierarchy/outgoingCalls</c>)
/// and Type Hierarchy (<c>textDocument/prepareTypeHierarchy</c>, <c>typeHierarchy/supertypes</c>, <c>typeHierarchy/subtypes</c>).
/// </summary>
public static class LspHierarchyJsonCodec
{
    /// <summary>
    /// Parses an LSP <c>textDocument/prepareCallHierarchy</c> response into <see cref="HierarchyItem"/> entries.
    /// </summary>
    public static IReadOnlyList<HierarchyItem> ParseCallHierarchyItems(JsonElement response) =>
        ParseHierarchyItemList(response, defaultKind: "function");

    /// <summary>
    /// Parses an LSP <c>callHierarchy/incomingCalls</c> response into <see cref="HierarchyEdge"/> entries.
    /// </summary>
    public static IReadOnlyList<HierarchyEdge> ParseIncomingCalls(JsonElement response) =>
        ParseCallEdges(response, itemPropertyName: "from");

    /// <summary>
    /// Parses an LSP <c>callHierarchy/outgoingCalls</c> response into <see cref="HierarchyEdge"/> entries.
    /// </summary>
    public static IReadOnlyList<HierarchyEdge> ParseOutgoingCalls(JsonElement response) =>
        ParseCallEdges(response, itemPropertyName: "to");

    /// <summary>
    /// Parses an LSP <c>textDocument/prepareTypeHierarchy</c>, <c>typeHierarchy/supertypes</c>,
    /// or <c>typeHierarchy/subtypes</c> response into <see cref="HierarchyItem"/> entries.
    /// </summary>
    public static IReadOnlyList<HierarchyItem> ParseTypeHierarchyItems(JsonElement response) =>
        ParseHierarchyItemList(response, defaultKind: "class");

    /// <summary>
    /// Builds an LSP <c>CallHierarchyPrepareParams</c> / <c>TypeHierarchyPrepareParams</c> JSON payload
    /// using <see cref="Utf8JsonWriter"/> with zero reflection.
    /// </summary>
    public static string BuildPrepareRequestJson(string documentUri, int line0Based, int character0Based)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentUri);

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("textDocument");
            writer.WriteStartObject();
            writer.WriteString("uri", documentUri);
            writer.WriteEndObject();
            writer.WritePropertyName("position");
            writer.WriteStartObject();
            writer.WriteNumber("line", Math.Max(0, line0Based));
            writer.WriteNumber("character", Math.Max(0, character0Based));
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Builds an LSP <c>CallHierarchyIncomingCallsParams</c> / <c>CallHierarchyOutgoingCallsParams</c> /
    /// <c>TypeHierarchySupertypesParams</c> / <c>TypeHierarchySubtypesParams</c> JSON payload wrapping
    /// the raw LSP item JSON under <c>{"item": ...}</c>.
    /// </summary>
    public static string BuildItemRequestJson(string rawItemJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawItemJson);

        using var itemDoc = JsonDocument.Parse(rawItemJson);
        var buffer = new ArrayBufferWriter<byte>(Math.Max(128, rawItemJson.Length + 32));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("item");
            itemDoc.RootElement.WriteTo(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Maps a standard LSP 3.17 <c>SymbolKind</c> integer (1..26) to a normalized lowercase symbol kind string.
    /// </summary>
    public static string MapLspSymbolKind(int lspSymbolKind, string fallback = "symbol") => lspSymbolKind switch
    {
        1 => "file",
        2 => "module",
        3 => "namespace",
        4 => "package",
        5 => "class",
        6 => "method",
        7 => "property",
        8 => "field",
        9 => "constructor",
        10 => "enum",
        11 => "interface",
        12 => "function",
        13 => "variable",
        14 => "constant",
        15 => "string",
        16 => "number",
        17 => "boolean",
        18 => "array",
        19 => "object",
        20 => "key",
        21 => "null",
        22 => "enumMember",
        23 => "struct",
        24 => "event",
        25 => "operator",
        26 => "typeParameter",
        _ => fallback,
    };

    /// <summary>
    /// Decodes an LSP <c>file://</c> URI into a local filesystem path cleanly on both Unix and Windows.
    /// </summary>
    public static string DecodeDocumentUriToLocalPath(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
            return string.Empty;

        var trimmed = rawUri.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || !uri.IsFile)
            return trimmed;

        var localPath = uri.LocalPath;

        // When decoding a Windows file URI (e.g. file:///C:/repo/Foo.cs or file:///c%3A/repo/Foo.cs)
        // on Unix hosts, Uri.LocalPath retains a leading '/' before the drive letter ("/C:/...").
        if (!OperatingSystem.IsWindows()
            && localPath.Length >= 3
            && localPath[0] == '/'
            && char.IsAsciiLetter(localPath[1])
            && localPath[2] == ':')
        {
            localPath = localPath[1..];
        }

        return localPath;
    }

    private static IReadOnlyList<HierarchyItem> ParseHierarchyItemList(JsonElement response, string defaultKind)
    {
        if (response.ValueKind == JsonValueKind.Array)
        {
            int count = response.GetArrayLength();
            if (count == 0)
                return [];

            List<HierarchyItem> items = [with(capacity: count)];
            foreach (var elem in response.EnumerateArray())
            {
                if (TryParseHierarchyItem(elem, defaultKind) is { } parsed)
                    items.Add(parsed);
            }

            return items;
        }

        if (response.ValueKind == JsonValueKind.Object)
        {
            return TryParseHierarchyItem(response, defaultKind) is { } single
                ? [single]
                : [];
        }

        return [];
    }

    private static IReadOnlyList<HierarchyEdge> ParseCallEdges(JsonElement response, string itemPropertyName)
    {
        if (response.ValueKind != JsonValueKind.Array)
            return [];

        int count = response.GetArrayLength();
        if (count == 0)
            return [];

        List<HierarchyEdge> edges = [with(capacity: count)];
        foreach (var entry in response.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            if (!entry.TryGetProperty(itemPropertyName, out var itemElem)
                || TryParseHierarchyItem(itemElem, defaultKind: "function") is not { } target)
            {
                continue;
            }

            List<HierarchyLocation> callSites = [];
            if (entry.TryGetProperty("fromRanges", out var rangesElem) && rangesElem.ValueKind == JsonValueKind.Array)
            {
                int rangeCount = rangesElem.GetArrayLength();
                if (rangeCount > 0)
                    callSites = [with(capacity: rangeCount)];

                foreach (var rangeElem in rangesElem.EnumerateArray())
                {
                    if (TryParseLspRangeStart(rangeElem, out int line1, out int col1))
                        callSites.Add(new HierarchyLocation(line1, col1));
                }
            }

            edges.Add(new HierarchyEdge(target, callSites, RelationLabel: null));
        }

        return edges;
    }

    private static HierarchyItem? TryParseHierarchyItem(JsonElement elem, string defaultKind)
    {
        if (elem.ValueKind != JsonValueKind.Object)
            return null;

        if (!TryGetStringProperty(elem, "name", out var name) || string.IsNullOrWhiteSpace(name))
            return null;

        TryGetStringProperty(elem, "uri", out var rawUri);
        var filePath = DecodeDocumentUriToLocalPath(rawUri);

        string symbolKind = defaultKind;
        if (elem.TryGetProperty("kind", out var kindElem))
        {
            if (kindElem.ValueKind == JsonValueKind.Number && kindElem.TryGetInt32(out int kindInt))
                symbolKind = MapLspSymbolKind(kindInt, defaultKind);
            else if (kindElem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kindElem.GetString()))
                symbolKind = kindElem.GetString()!.Trim().ToLowerInvariant();
        }

        string? detail = TryGetStringProperty(elem, "detail", out var d) && !string.IsNullOrWhiteSpace(d)
            ? d
            : null;
        string? containerName = TryGetStringProperty(elem, "containerName", out var c) && !string.IsNullOrWhiteSpace(c)
            ? c
            : null;

        int line1 = 1;
        int col1 = 1;
        int endCol1 = 1 + name.Length;

        if (elem.TryGetProperty("selectionRange", out var selRange)
            && TryParseLspRange(selRange, name.Length, out int sl, out int sc, out int sec))
        {
            line1 = sl;
            col1 = sc;
            endCol1 = sec;
        }
        else if (elem.TryGetProperty("range", out var fullRange)
            && TryParseLspRange(fullRange, name.Length, out int rl, out int rc, out int rec))
        {
            line1 = rl;
            col1 = rc;
            endCol1 = rec;
        }

        var id = BuildStableItemId(symbolKind, filePath, line1, col1, name);
        var rawJson = elem.GetRawText();

        return new HierarchyItem(
            Id: id,
            Name: name,
            Detail: detail,
            SymbolKind: symbolKind,
            FilePath: filePath,
            LineNumber: line1,
            Column: col1,
            SelectionEndColumn: endCol1,
            ContainerName: containerName,
            RawLspItemJson: rawJson);
    }

    private static bool TryParseLspRangeStart(JsonElement rangeElem, out int line1Based, out int col1Based)
    {
        line1Based = 1;
        col1Based = 1;
        if (rangeElem.ValueKind != JsonValueKind.Object)
            return false;

        if (!rangeElem.TryGetProperty("start", out var startElem) || startElem.ValueKind != JsonValueKind.Object)
            return false;

        if (!TryGetInt32Property(startElem, "line", out int line0))
            return false;

        TryGetInt32Property(startElem, "character", out int char0);
        line1Based = Math.Max(1, line0 + 1);
        col1Based = Math.Max(1, char0 + 1);
        return true;
    }

    private static bool TryParseLspRange(
        JsonElement rangeElem,
        int fallbackNameLength,
        out int line1Based,
        out int startCol1Based,
        out int endCol1Based)
    {
        line1Based = 1;
        startCol1Based = 1;
        endCol1Based = 1 + Math.Max(1, fallbackNameLength);

        if (!TryParseLspRangeStart(rangeElem, out line1Based, out startCol1Based))
            return false;

        endCol1Based = startCol1Based + Math.Max(1, fallbackNameLength);
        if (rangeElem.TryGetProperty("end", out var endElem)
            && endElem.ValueKind == JsonValueKind.Object
            && TryGetInt32Property(endElem, "line", out int endLine0)
            && TryGetInt32Property(endElem, "character", out int endChar0))
        {
            int endLine1 = Math.Max(1, endLine0 + 1);
            if (endLine1 == line1Based)
            {
                int candidateEnd = Math.Max(startCol1Based, endChar0 + 1);
                endCol1Based = candidateEnd;
            }
        }

        return true;
    }

    private static bool TryGetStringProperty(JsonElement obj, string propertyName, out string value)
    {
        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? string.Empty;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetInt32Property(JsonElement obj, string propertyName, out int value)
    {
        if (obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    internal static string BuildStableItemId(string symbolKind, string filePath, int line1, int col1, string name)
    {
        var normalizedPath = string.IsNullOrEmpty(filePath)
            ? "external"
            : filePath.Replace('\\', '/');
        return $"{symbolKind}:{normalizedPath}:{line1}:{col1}:{name}";
    }
}
