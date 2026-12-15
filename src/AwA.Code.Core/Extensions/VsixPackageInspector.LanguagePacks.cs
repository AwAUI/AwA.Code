using System.Collections.Frozen;
using System.IO.Compression;
using System.Text.Json;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Extensions;

internal static partial class VsixPackageInspector
{
    private static readonly FrozenSet<string> LanguagePackManifestProperties = ((string[])
    [
        "publisher", "name", "version", "displayName", "description", "engines", "contributes",
        "categories", "keywords", "license", "homepage", "repository", "bugs", "preview", "private", "pricing", "extensionKind",
    ]).ToFrozenSet(StringComparer.Ordinal);

    private static ManifestParseResult InvalidLanguagePack(string reason) =>
        new(false, VsixFailureCode.InvalidLanguagePack, reason, null, null, null);

    private static bool TryReadLanguagePackDeclaration(JsonElement manifest, string targetPlatform,
        Dictionary<string, ZipArchiveEntry> files, out WorkbenchLanguagePack? pack, out string? error)
    {
        pack = null;
        error = null;
        // Inspect every occurrence so duplicate top-level properties cannot hide a language pack declaration.
        JsonElement contributes = default, declarations = default;
        foreach (var property in manifest.EnumerateObject())
        {
            if (property.NameEquals("contributes") && property.Value.ValueKind == JsonValueKind.Object &&
                property.Value.TryGetProperty(WorkbenchLanguagePackFormat.Contribution, out declarations))
            {
                contributes = property.Value;
                break;
            }
        }
        if (contributes.ValueKind == JsonValueKind.Undefined)
            return true;

        error = "A language pack must contain only one AwA.Code language declaration and no executable entries or other contributions.";
        if (targetPlatform != ExtensionTargetPlatform.Universal || !HasOnlyLanguagePackProperties(manifest) ||
            contributes.EnumerateObject().Count() != 1 || declarations.ValueKind != JsonValueKind.Array || declarations.GetArrayLength() != 1)
            return false;

        var declaration = declarations[0];
        error = "Invalid language declaration: specify a supported LTR locale, both language names, catalog API version 1 and a translations/*.json file.";
        if (declaration.ValueKind != JsonValueKind.Object || declaration.EnumerateObject().Count() != 5 ||
            !TryReadRequiredString(declaration, "locale", out var rawLocale) ||
            !WorkbenchLanguagePackFormat.TryNormalizePackLocale(rawLocale, out string locale) ||
            !TryReadRequiredString(declaration, "languageName", out var languageName) || !WorkbenchLanguagePackFormat.IsPlainText(languageName, 80) ||
            !TryReadRequiredString(declaration, "localizedLanguageName", out var nativeName) || !WorkbenchLanguagePackFormat.IsPlainText(nativeName, 80) ||
            !TryReadRequiredString(declaration, "path", out var rawPath) ||
            !WorkbenchLanguagePackFormat.TryNormalizeCatalogPath(rawPath, out var path) ||
            !declaration.TryGetProperty("catalogApiVersion", out var api) || api.ValueKind != JsonValueKind.Number ||
            !api.TryGetInt32(out int apiVersion) || apiVersion != WorkbenchLanguagePackFormat.ApiVersion)
            return false;

        string catalogFile = $"extension/{path}";
        error = "A language pack may only ship its declared translation catalog, VSIX metadata and optional README, CHANGELOG and LICENSE files.";
        bool found = false;
        foreach (var (name, entry) in files)
        {
            if (string.Equals(name, catalogFile, StringComparison.Ordinal))
            {
                found = entry.Length is > 0 and <= WorkbenchLanguagePackFormat.MaxCatalogBytes;
                continue;
            }
            if (entry.Length > WorkbenchLanguagePackFormat.MaxCatalogBytes || name.ToLowerInvariant() is not
                ("extension/package.json" or "extension.vsixmanifest" or "[content_types].xml" or
                 "extension/readme.md" or "extension/changelog.md" or "extension/license" or "extension/license.md" or "extension/license.txt"))
                return false;
        }
        if (!found)
            return false;

        pack = new(locale, languageName, nativeName, apiVersion, path, string.Empty);
        error = null;
        return true;
    }

    private static bool HasOnlyLanguagePackProperties(JsonElement manifest)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in manifest.EnumerateObject())
            if (!LanguagePackManifestProperties.Contains(property.Name) || !seen.Add(property.Name))
                return false;
        return true;
    }
}
