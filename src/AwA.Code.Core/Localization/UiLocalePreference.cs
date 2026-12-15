using System.Text.Json;

namespace AwA.Code.Core.Localization;

public readonly record struct UiLocalePreference(string? Selection, bool Invalid = false);

public static class UiLocalePreferenceStore
{
    private const int MaxBytes = 4096;

    public static UiLocalePreference Read(string profileDirectory)
    {
        string path = Path.Combine(profileDirectory, "locale.json");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> bytes = stackalloc byte[MaxBytes + 1];
            int length = stream.ReadAtLeast(bytes, bytes.Length, false);
            if (length > MaxBytes)
                return new(null, Invalid: true);

            var json = bytes[..length];
            if (json.StartsWith("\uFEFF"u8))
                json = json[3..];
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            if (reader.Read() || document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("locale", out var locale) || locale.ValueKind != JsonValueKind.String ||
                !UiLocaleResolver.TryNormalizeSelection(locale.GetString(), out var selection))
                return new(null, Invalid: true);
            return new(selection);
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(null, Invalid: true);
        }
    }

    public static void Write(string profileDirectory, string selection)
    {
        if (!UiLocaleResolver.TryNormalizeSelection(selection, out var normalized))
            throw new ArgumentException("Invalid UI locale.", nameof(selection));

        Directory.CreateDirectory(profileDirectory);
        string path = Path.Combine(profileDirectory, "locale.json");
        string temp = Path.Combine(profileDirectory, $".locale-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("locale", normalized);
                writer.WriteEndObject();
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
