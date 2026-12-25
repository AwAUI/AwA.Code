using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Recovery;

namespace AwA.Code.Core.Foundation;

/// <summary>
/// Native AOT-safe, zero-reflection <see cref="JsonElement"/> and <see cref="Utf8JsonWriter"/> helpers.
/// Eliminates reflection-based <see cref="JsonSerializer.SerializeToElement{TValue}(TValue, JsonSerializerOptions?)"/>
/// across <c>AwA.Code.Core</c> and <c>AwA.Code.Desktop</c>.
/// </summary>
public static class AotJson
{
    private const int SmallIntCacheCount = 65;
    private const int MaxRetainedBufferCapacity = 65_536;

    public static readonly JsonElement NullElement = ParseStatic("null");
    public static readonly JsonElement EmptyObjectElement = ParseStatic("{}");
    private static readonly JsonElement TrueElement = ParseStatic("true");
    private static readonly JsonElement FalseElement = ParseStatic("false");
    private static readonly JsonElement EmptyStringElement = ParseStatic("\"\"");
    private static readonly JsonElement[] SmallIntElements = CreateSmallIntElements();

    [ThreadStatic]
    private static ReusableScratch? threadScratch;

    public static JsonElement Element(bool value) => value ? TrueElement : FalseElement;

    public static JsonElement Element(int value) =>
        (uint)value < SmallIntCacheCount
            ? SmallIntElements[value]
            : WriteElement(value, static (writer, v) => writer.WriteNumberValue(v));

    public static JsonElement Element(long value) =>
        (ulong)value < SmallIntCacheCount
            ? SmallIntElements[(int)value]
            : WriteElement(value, static (writer, v) => writer.WriteNumberValue(v));

    public static JsonElement Element(double value) =>
        WriteElement(value, static (writer, v) => writer.WriteNumberValue(v));

    public static JsonElement Element(float value) =>
        WriteElement(value, static (writer, v) => writer.WriteNumberValue(v));

    public static JsonElement Element(decimal value) =>
        WriteElement(value, static (writer, v) => writer.WriteNumberValue(v));

    public static JsonElement Element(string? value) => value switch
    {
        null => NullElement,
        { Length: 0 } => EmptyStringElement,
        _ => WriteElement(value, static (writer, v) => writer.WriteStringValue(v)),
    };

    public static JsonElement Element(JsonElement value) =>
        value.ValueKind == JsonValueKind.Undefined ? NullElement : value.Clone();

    public static JsonElement Element(JsonNode? node) =>
        node is null ? NullElement : WriteElement(node, static (writer, n) => n.WriteTo(writer));

    public static JsonElement Element(IReadOnlyList<string>? values)
    {
        if (values is null)
            return NullElement;

        return WriteElement(values, static (writer, list) =>
        {
            writer.WriteStartArray();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is { } item)
                    writer.WriteStringValue(item);
                else
                    writer.WriteNullValue();
            }
            writer.WriteEndArray();
        });
    }

    public static JsonElement ElementFromObject(object? value) => value switch
    {
        null => NullElement,
        bool b => Element(b),
        int i => Element(i),
        long l => Element(l),
        string s => Element(s),
        JsonElement el => Element(el),
        _ => WriteElement(value, static (writer, v) => WriteValue(writer, v)),
    };

    public static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        ArgumentNullException.ThrowIfNull(writer);

        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonElement el:
                if (el.ValueKind == JsonValueKind.Undefined)
                    writer.WriteNullValue();
                else
                    el.WriteTo(writer);
                return;
            case JsonDocument doc:
                doc.RootElement.WriteTo(writer);
                return;
            case JsonNode node:
                node.WriteTo(writer);
                return;
            case string s:
                writer.WriteStringValue(s);
                return;
            case bool b:
                writer.WriteBooleanValue(b);
                return;
            case int i:
                writer.WriteNumberValue(i);
                return;
            case long l:
                writer.WriteNumberValue(l);
                return;
            case double d:
                writer.WriteNumberValue(d);
                return;
            case float f:
                writer.WriteNumberValue(f);
                return;
            case decimal m:
                writer.WriteNumberValue(m);
                return;
            case short s16:
                writer.WriteNumberValue(s16);
                return;
            case ushort u16:
                writer.WriteNumberValue(u16);
                return;
            case uint u32:
                writer.WriteNumberValue(u32);
                return;
            case ulong u64:
                writer.WriteNumberValue(u64);
                return;
            case byte b8:
                writer.WriteNumberValue(b8);
                return;
            case sbyte sb8:
                writer.WriteNumberValue(sb8);
                return;
            case Uri uri:
                writer.WriteStringValue(uri.AbsoluteUri);
                return;
            case IReadOnlyDictionary<string, JsonElement> dictEl:
                writer.WriteStartObject();
                foreach (var kv in dictEl)
                {
                    writer.WritePropertyName(kv.Key);
                    if (kv.Value.ValueKind == JsonValueKind.Undefined)
                        writer.WriteNullValue();
                    else
                        kv.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
                return;
            case IReadOnlyDictionary<string, string?> dictStr:
                writer.WriteStartObject();
                foreach (var kv in dictStr)
                {
                    if (kv.Value is not null)
                        writer.WriteString(kv.Key, kv.Value);
                    else
                        writer.WriteNull(kv.Key);
                }
                writer.WriteEndObject();
                return;
            case IReadOnlyDictionary<string, bool> dictBool:
                writer.WriteStartObject();
                foreach (var kv in dictBool)
                    writer.WriteBoolean(kv.Key, kv.Value);
                writer.WriteEndObject();
                return;
            case IReadOnlyDictionary<string, int> dictInt:
                writer.WriteStartObject();
                foreach (var kv in dictInt)
                    writer.WriteNumber(kv.Key, kv.Value);
                writer.WriteEndObject();
                return;
            case IReadOnlyDictionary<string, object?> dictObj:
                writer.WriteStartObject();
                foreach (var kv in dictObj)
                {
                    writer.WritePropertyName(kv.Key);
                    WriteValue(writer, kv.Value);
                }
                writer.WriteEndObject();
                return;
            case IDictionary<string, object?> mutDictObj:
                writer.WriteStartObject();
                foreach (var kv in mutDictObj)
                {
                    writer.WritePropertyName(kv.Key);
                    WriteValue(writer, kv.Value);
                }
                writer.WriteEndObject();
                return;
            case IDictionary nonGenericDict:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in nonGenericDict)
                {
                    writer.WritePropertyName(entry.Key?.ToString() ?? string.Empty);
                    WriteValue(writer, entry.Value);
                }
                writer.WriteEndObject();
                return;
            case IReadOnlyList<string?> strList:
                writer.WriteStartArray();
                for (int i = 0; i < strList.Count; i++)
                {
                    if (strList[i] is { } item)
                        writer.WriteStringValue(item);
                    else
                        writer.WriteNullValue();
                }
                writer.WriteEndArray();
                return;
            case IReadOnlyList<int> intList:
                writer.WriteStartArray();
                for (int i = 0; i < intList.Count; i++)
                    writer.WriteNumberValue(intList[i]);
                writer.WriteEndArray();
                return;
            case IReadOnlyList<JsonElement> elList:
                writer.WriteStartArray();
                for (int i = 0; i < elList.Count; i++)
                {
                    if (elList[i].ValueKind == JsonValueKind.Undefined)
                        writer.WriteNullValue();
                    else
                        elList[i].WriteTo(writer);
                }
                writer.WriteEndArray();
                return;
            case IEnumerable seq:
                writer.WriteStartArray();
                foreach (var item in seq)
                    WriteValue(writer, item);
                writer.WriteEndArray();
                return;
            default:
                throw new NotSupportedException(
                    $"Unsupported value type '{value.GetType().FullName}' for Native AOT JSON serialization.");
        }
    }

    public static JsonElement WriteElement(Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        return WriteElement(write, static (writer, action) => action(writer));
    }

    public static JsonElement WriteElement<TState>(TState state, Action<Utf8JsonWriter, TState> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        // Take ownership from [ThreadStatic] so re-entrant callbacks safely allocate their own scratch.
        var scratch = threadScratch;
        threadScratch = null;
        scratch ??= new ReusableScratch();

        try
        {
            scratch.Buffer.ResetWrittenCount();
            scratch.Writer.Reset(scratch.Buffer);
            write(scratch.Writer, state);
            scratch.Writer.Flush();
            using var doc = JsonDocument.Parse(scratch.Buffer.WrittenMemory);
            return doc.RootElement.Clone();
        }
        finally
        {
            scratch.Buffer.ResetWrittenCount();
            if (scratch.Buffer.Capacity <= MaxRetainedBufferCapacity)
            {
                scratch.Writer.Reset();
                threadScratch ??= scratch;
            }
            else
            {
                scratch.Writer.Dispose();
            }
        }
    }

    private static JsonElement[] CreateSmallIntElements()
    {
        var elements = new JsonElement[SmallIntCacheCount];
        for (int i = 0; i < elements.Length; i++)
            elements[i] = ParseStatic(i.ToString(CultureInfo.InvariantCulture));
        return elements;
    }

    private static JsonElement ParseStatic(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private sealed class ReusableScratch
    {
        public readonly ArrayBufferWriter<byte> Buffer = new(256);
        public readonly Utf8JsonWriter Writer;

        public ReusableScratch()
        {
            Writer = new Utf8JsonWriter(Buffer);
        }
    }
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    WriteIndented = true)]
[JsonSerializable(typeof(ProfileStateDocument))]
[JsonSerializable(typeof(AwA.Code.Core.Localization.LanguagePackIndexEntry[]))]
[JsonSerializable(typeof(PersistedExtensionRecord))]
[JsonSerializable(typeof(PersistedRollbackRecord))]
[JsonSerializable(typeof(ExtensionManifestInfo))]
[JsonSerializable(typeof(ExtensionLanguageContribution))]
[JsonSerializable(typeof(ExtensionGrammarContribution))]
[JsonSerializable(typeof(ExtensionSemanticTokenTypeContribution))]
[JsonSerializable(typeof(WorkspaceRecoveryManifest))]
[JsonSerializable(typeof(DraftBackupRecord))]
[JsonSerializable(typeof(WorkspaceChromeSnapshot))]
[JsonSerializable(typeof(AwA.Code.Core.Updates.PersistedUpdateState))]
internal sealed partial class AwACodeCoreJsonContext : JsonSerializerContext;
