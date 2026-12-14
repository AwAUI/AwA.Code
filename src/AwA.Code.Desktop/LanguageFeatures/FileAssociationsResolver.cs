using System.Text.Json;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Languages;

namespace AwA.Code.Desktop.LanguageFeatures;

/// <summary>
/// Extracts <c>files.associations</c> mappings from <see cref="ConfigurationSnapshot"/> and resolves
/// effective language IDs for document URIs without touching configuration storage files.
/// </summary>
internal static class FileAssociationsResolver
{
    public const string KeyFilesAssociations = "files.associations";

    public static IReadOnlyDictionary<string, string>? ReadAssociations(
        ConfigurationSnapshot? snapshot,
        Uri? resourceUri)
    {
        if (snapshot is null) return null;
        if (!snapshot.TryGetRaw(KeyFilesAssociations, out var raw, resourceUri, languageId: null))
            return null;
        if (raw.ValueKind != JsonValueKind.Object)
            return null;

        Dictionary<string, string>? map = null;
        foreach (var prop in raw.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String) continue;
            var lang = prop.Value.GetString();
            if (string.IsNullOrWhiteSpace(prop.Name) || string.IsNullOrWhiteSpace(lang)) continue;
            map ??= new Dictionary<string, string>(StringComparer.Ordinal);
            map[prop.Name] = lang;
        }
        return map;
    }

    public static string ResolveLanguageId(
        string filePathOrName,
        ConfigurationSnapshot? snapshot,
        Uri? resourceUri)
    {
        var associations = ReadAssociations(snapshot, resourceUri);
        return LanguageRegistry.ResolveLanguageId(filePathOrName, associations);
    }
}
