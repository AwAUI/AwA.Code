using System.Buffers;
using System.Text.Json;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Localization;

public static class WorkbenchLanguagePackStore
{
    private const int MaxProfileBytes = 16 * 1024 * 1024;

    /// <summary>Reads the current atomic profile index only; does not recover state, scan packages or start an extension host.</summary>
    public static IReadOnlyList<InstalledWorkbenchLanguagePack> ReadEnabled(string profileDirectory)
    {
        var index = ReadIndex(profileDirectory);
        if (index.Length == 0)
            return [];

        // A corrupt/conflicting index must not silently choose another publisher.
        List<InstalledWorkbenchLanguagePack> result = [];
        foreach (var group in index.Where(static e => e?.Pack is not null).GroupBy(static e => e.Pack.Locale, StringComparer.OrdinalIgnoreCase))
        {
            var entry = group.SingleOrDefaultIfUnique();
            if (entry is not null && WorkbenchLanguagePackFormat.TryReadInstalledFile(profileDirectory, entry, out var messages))
                result.Add(new(entry.ExtensionId, entry.Pack, messages));
        }
        return result;
    }

    private static LanguagePackIndexEntry[] ReadIndex(string profileDirectory)
    {
        string path = ProfileStateStore.GetStatePath(profileDirectory);
        byte[]? buffer = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > MaxProfileBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = stream.Length;
            if (length is 0 or > MaxProfileBytes)
                return [];
            buffer = ArrayPool<byte>.Shared.Rent((int)length);
            stream.ReadExactly(buffer.AsSpan(0, (int)length));
            if (stream.ReadByte() != -1)
                return [];
            return ParseIndex(buffer.AsSpan(0, (int)length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static LanguagePackIndexEntry[] ParseIndex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("\uFEFF"u8))
            bytes = bytes[3..];
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return [];
        int version = 0;
        bool versionSeen = false, indexSeen = false;
        LanguagePackIndexEntry[]? index = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool isVersion = reader.ValueTextEquals("schemaVersion"u8);
            bool isIndex = reader.ValueTextEquals("workbenchLanguagePacks"u8);
            if (!reader.Read())
                return [];
            if (isVersion)
            {
                if (versionSeen || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out version))
                    return [];
                versionSeen = true;
            }
            else if (isIndex)
            {
                if (indexSeen || reader.TokenType is not (JsonTokenType.StartArray or JsonTokenType.Null))
                    return [];
                indexSeen = true;
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    var bounded = reader;
                    int count = 0;
                    while (bounded.Read() && bounded.TokenType != JsonTokenType.EndArray)
                    {
                        if (++count > WorkbenchLanguagePackFormat.MaxEnabledPacks || bounded.TokenType != JsonTokenType.StartObject)
                            return [];
                        bounded.Skip();
                    }
                    index = JsonSerializer.Deserialize(ref reader, AwACodeCoreJsonContext.Default.LanguagePackIndexEntryArray);
                }
            }
            else
                reader.Skip();
        }
        return reader.TokenType == JsonTokenType.EndObject && !reader.Read() &&
            version is >= ProfileStateDocument.MinSupportedSchemaVersion and <= ProfileStateDocument.CurrentSchemaVersion
                ? index ?? [] : [];
    }

    private static T? SingleOrDefaultIfUnique<T>(this IEnumerable<T> items) where T : class
    {
        using var e = items.GetEnumerator();
        if (!e.MoveNext())
            return null;
        var item = e.Current;
        return e.MoveNext() ? null : item;
    }
}
