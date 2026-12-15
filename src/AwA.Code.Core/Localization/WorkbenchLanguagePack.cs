using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Core.Localization;

/// <summary>Validated data-only declaration stored with the package identity in the profile.</summary>
public sealed record WorkbenchLanguagePack(
    string Locale, string LanguageName, string LocalizedLanguageName, int CatalogApiVersion, string Path, string CatalogSha256);

internal sealed record LanguagePackIndexEntry(
    string ExtensionId, string Version, string PackageSha256, string EngineVscodeRange, WorkbenchLanguagePack Pack);

public sealed record InstalledWorkbenchLanguagePack(string ExtensionId, WorkbenchLanguagePack Pack, IReadOnlyDictionary<string, string> Messages);

/// <summary>Format and bounds shared by VSIX installation and the read-only startup loader.</summary>
internal static class WorkbenchLanguagePackFormat
{
    public const string Contribution = "awacode.languagePacks";
    public const int ApiVersion = 1;
    public const int MaxCatalogBytes = 256 * 1024;
    public const int MaxEnabledPacks = 32;

    public static bool TryNormalizePackLocale(string? raw, out string locale)
    {
        if (!UiLocaleResolver.TryNormalizeTag(raw, out locale) || !string.Equals(raw, locale, StringComparison.OrdinalIgnoreCase) ||
            locale == UiLocaleResolver.English || locale.StartsWith("en-", StringComparison.Ordinal) ||
            UiLocaleResolver.Candidates(locale).Contains(UiLocaleResolver.SimplifiedChinese, StringComparer.Ordinal))
            return false;

        try { return !CultureInfo.GetCultureInfo(locale).TextInfo.IsRightToLeft; }
        catch (CultureNotFoundException) { return false; }
    }

    public static bool TryNormalizeCatalogPath(string? raw, [NotNullWhen(true)] out string? path)
    {
        path = raw;
        if (path is null)
            return false;
        if (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        if (!path.StartsWith("translations/", StringComparison.Ordinal) || !path.EndsWith(".json", StringComparison.Ordinal) || path.Length > 120)
            return false;
        var name = path.AsSpan("translations/".Length, path.Length - "translations/".Length - ".json".Length);
        if (name.IsEmpty)
            return false;
        foreach (char c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return false;
        return true;
    }

    public static bool IsPlainText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit)
            return false;
        foreach (char c in value)
            if (c is '<' or '>' || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                return false;
        return true;
    }

    public static bool TryReadCatalog(ReadOnlyMemory<byte> bytes, [NotNullWhen(true)] out Dictionary<string, string>? messages)
    {
        messages = null;
        if (bytes.Length is 0 or > MaxCatalogBytes)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes.Span.StartsWith("\uFEFF"u8) ? bytes[3..] : bytes,
                new JsonDocumentOptions { MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in doc.RootElement.EnumerateObject())
            {
                if (parsed.Count >= 2048 || item.Name.Length is 0 or > 160 ||
                    !item.Name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ||
                    item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() is not { } text ||
                    !IsPlainText(text, 4096) || !parsed.TryAdd(item.Name, text))
                    return false;
            }
            if (parsed.Count == 0)
                return false;
            messages = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }

    public static bool IsValidMetadata(WorkbenchLanguagePack pack) => pack.CatalogApiVersion == ApiVersion &&
        TryNormalizePackLocale(pack.Locale, out var locale) && pack.Locale == locale &&
        TryNormalizeCatalogPath(pack.Path, out var path) && pack.Path == path &&
        IsPlainText(pack.LanguageName, 80) && IsPlainText(pack.LocalizedLanguageName, 80) && IsSha256(pack.CatalogSha256);

    public static bool IsSha256(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    public static bool TryReadInstalledFile(string profileDirectory, LanguagePackIndexEntry entry,
        [NotNullWhen(true)] out Dictionary<string, string>? messages)
    {
        messages = null;
        if (entry.Pack is not { } pack || !IsValidMetadata(pack) || !IsSha256(entry.PackageSha256) ||
            string.IsNullOrWhiteSpace(entry.ExtensionId) || entry.ExtensionId.Length > 150 || entry.ExtensionId is "." or ".." ||
            !entry.ExtensionId.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            entry.Version is not { Length: > 0 and <= 120 } || !SemVer.TryParse(entry.Version, out _) || !SemVer.TryParse(ExtensionHostConstants.LockedVersion, out var hostVersion) ||
            !VsCodeEngineRange.TryParse(entry.EngineVscodeRange, out var range) || range is null || !range.IsSatisfiedBy(hostVersion))
            return false;

        // Rebuild the package path from its installed identity; persisted metadata cannot supply an arbitrary file path.
        var path = Path.GetFullPath(profileDirectory);
        string relative = $"{ProfileStateStore.BuildRelativePackageDirectory(entry.ExtensionId, entry.Version, entry.PackageSha256)}/extension/{pack.Path}";
        try
        {
            foreach (string segment in relative.Split('/'))
            {
                path = Path.Combine(path, segment);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            var info = new FileInfo(path);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0 || info.Length is 0 or > MaxCatalogBytes)
                return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is 0 or > MaxCatalogBytes)
                return false;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return stream.ReadByte() == -1 && string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), pack.CatalogSha256, StringComparison.Ordinal) &&
                TryReadCatalog(bytes, out messages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
