using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace AwA.Code.Core.Localization;

public sealed record UiLanguage(string Tag, string NativeName);

/// <summary>Immutable catalog of built-in messages and any validated profile language packs.</summary>
public interface IUiLanguageCatalog
{
    IReadOnlyList<UiLanguage> Languages { get; }
    bool TryGetMessage(string locale, string key, out string? message);
}

public enum UiLocaleSource { System, Profile, CommandLine }
public enum UiLocaleFallback { None, NoSupportedSystemLanguage, RequestedLanguageUnavailable }

/// <summary>Startup decision; shared across windows. EffectiveLanguage is also used for extension localization.</summary>
public sealed record UiLocaleSnapshot(
    string Selection, string? RequestedLanguage, string EffectiveLanguage, UiLocaleSource Source,
    UiLocaleFallback Fallback, bool InvalidProfilePreference = false);

public static class UiLocaleResolver
{
    public const string Auto = "auto";
    public const string English = "en";
    public const string SimplifiedChinese = "zh-CN";

    public static bool TryNormalizeSelection(string? value, out string normalized)
    {
        if (string.Equals(value?.Trim(), Auto, StringComparison.OrdinalIgnoreCase))
        {
            normalized = Auto;
            return true;
        }
        return TryNormalizeTag(value, out normalized);
    }

    public static bool TryNormalizeTag(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 85)
            return false;

        var parts = value.Trim().Replace('_', '-').Split('-');
        if (parts[0].Length is < 2 or > 8 || !IsLetters(parts[0]) ||
            parts[0].Equals("auto", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("posix", StringComparison.OrdinalIgnoreCase))
            return false;
        parts[0] = parts[0].ToLowerInvariant();
        int i = 1;
        // BCP 47 extended language subtags precede script and region.
        for (int extlangs = 0; parts[0].Length is 2 or 3 && extlangs < 3 && i < parts.Length &&
             parts[i].Length == 3 && IsLetters(parts[i]); extlangs++, i++)
            parts[i] = parts[i].ToLowerInvariant();
        if (i < parts.Length && parts[i].Length == 4 && IsLetters(parts[i]))
        {
            var script = parts[i].ToLowerInvariant();
            parts[i++] = char.ToUpperInvariant(script[0]) + script[1..];
        }
        if (i < parts.Length && (parts[i].Length == 2 && IsLetters(parts[i]) ||
                                parts[i].Length == 3 && parts[i].All(char.IsAsciiDigit)))
        {
            parts[i] = parts[i].ToUpperInvariant();
            i++;
        }
        while (i < parts.Length && (parts[i].Length is >= 5 and <= 8 ||
               parts[i].Length == 4 && char.IsAsciiDigit(parts[i][0])) && parts[i].All(char.IsAsciiLetterOrDigit))
        {
            parts[i] = parts[i].ToLowerInvariant();
            i++;
        }
        // Validate extensions but ignore them for UI matching (e.g. en-US-u-nu-arab).
        int end = i;
        while (i < parts.Length)
        {
            if (parts[i].Length != 1 || !char.IsAsciiLetterOrDigit(parts[i][0]))
                return false;
            bool privateUse = char.ToLowerInvariant(parts[i++][0]) == 'x';
            int start = i;
            while (i < parts.Length && parts[i].Length <= 8 && parts[i].Length >= (privateUse ? 1 : 2) &&
                   parts[i].All(char.IsAsciiLetterOrDigit))
                i++;
            if (i == start)
                return false;
        }
        normalized = string.Join('-', parts, 0, end);
        return true;
    }

    public static UiLocaleSnapshot Resolve(string? commandLineSelection, UiLocalePreference preference,
        IReadOnlyList<string> systemPreferences, IReadOnlyList<UiLanguage> available)
    {
        bool hasProfileSelection = TryNormalizeSelection(preference.Selection, out var profileSelection);
        bool invalidPreference = preference.Invalid || (preference.Selection is not null && !hasProfileSelection);
        var source = hasProfileSelection ? UiLocaleSource.Profile : UiLocaleSource.System;
        var selection = hasProfileSelection ? profileSelection : Auto;
        if (commandLineSelection is not null)
        {
            if (!TryNormalizeSelection(commandLineSelection, out selection))
                throw new ArgumentException("Invalid UI locale.", nameof(commandLineSelection));
            source = UiLocaleSource.CommandLine;
        }
        if (selection == Auto)
        {
            string? first = null;
            foreach (var tag in systemPreferences)
            {
                if (!TryNormalizeTag(tag, out var requested))
                    continue;
                first ??= requested;
                if (Match(requested, available) is { } effective)
                    return new(selection, requested, effective, source, UiLocaleFallback.None, invalidPreference);
            }
            return new(selection, first, English, source, UiLocaleFallback.NoSupportedSystemLanguage, invalidPreference);
        }

        var match = Match(selection, available);
        return new(selection, selection, match ?? English, source,
            match is null ? UiLocaleFallback.RequestedLanguageUnavailable : UiLocaleFallback.None, invalidPreference);
    }

    // Chinese script aliases are deliberately one-way. Never treat zh-CN as a parent of Traditional Chinese.
    internal static IEnumerable<string> Candidates(string locale)
    {
        yield return locale;
        if (locale == "zh" || locale.StartsWith("zh-", StringComparison.Ordinal))
        {
            string[] parts = locale.Split('-');
            var script = parts.Skip(1).FirstOrDefault(static part => part.Length == 4 && IsLetters(part));
            var region = parts.Skip(1).FirstOrDefault(static part => part.Length == 2);
            bool simplified = script == "Hans" || script is null && (region is "CN" or "SG" || locale == "zh");
            var scriptTag = script is not null ? $"zh-{script}" : simplified ? "zh-Hans" :
                region is "TW" or "HK" or "MO" ? "zh-Hant" : null;
            if (scriptTag is not null && scriptTag != locale)
                yield return scriptTag;
            if (simplified && locale != SimplifiedChinese)
                yield return SimplifiedChinese;
            yield break;
        }

        for (int separator = locale.LastIndexOf('-'); separator > 0; separator = locale.LastIndexOf('-'))
        {
            locale = locale[..separator];
            yield return locale;
        }
    }

    private static string? Match(string candidate, IReadOnlyList<UiLanguage> available)
    {
        foreach (var tag in Candidates(candidate))
        {
            foreach (var language in available)
            {
                if (tag.Equals(language.Tag, StringComparison.OrdinalIgnoreCase))
                    return language.Tag;
            }
        }
        return null;
    }

    private static bool IsLetters(string value) => value.All(char.IsAsciiLetter);
}

public sealed class UiLocalizer
{
    private readonly IUiLanguageCatalog catalog;
    private readonly string[] lookupLanguages;
    // Templates come from immutable catalogs, so this is bounded by the catalog size. A null entry marks an
    // invalid template. Avoids re-parsing the same composite format on every render.
    private readonly ConcurrentDictionary<string, CompositeFormat?> formats = new(StringComparer.Ordinal);

    public UiLocalizer(UiLocaleSnapshot locale, IUiLanguageCatalog catalog)
    {
        Locale = locale;
        this.catalog = catalog;
        lookupLanguages = UiLocaleResolver.Candidates(locale.EffectiveLanguage)
            .Append(UiLocaleResolver.English).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public UiLocaleSnapshot Locale { get; }
    public IReadOnlyList<UiLanguage> Languages => catalog.Languages;

    public string? Get(string key)
    {
        foreach (string language in lookupLanguages)
        {
            if (catalog.TryGetMessage(language, key, out var value) && !string.IsNullOrEmpty(value))
                return value;
        }
        return null;
    }

    public string? GetEnglish(string key) => catalog.TryGetMessage(UiLocaleResolver.English, key, out var value) ? value : null;

    public string Format(string key, params ReadOnlySpan<object?> args)
    {
        foreach (string language in lookupLanguages)
        {
            if (!catalog.TryGetMessage(language, key, out var value) || string.IsNullOrEmpty(value) ||
                formats.GetOrAdd(value, ParseTemplate) is not { } format)
                continue;
            try
            {
                // Avoid triggering lazy CultureInfo.CurrentCulture / ICU table initialization on startup
                // when all interpolation arguments are plain strings (or null) that do not use culture formatting.
                var provider = AllArgsArePlainStrings(args) ? CultureInfo.InvariantCulture : CultureInfo.CurrentCulture;
                return string.Format(provider, format, args);
            }
            catch (FormatException) { /* A bad template must not break rendering or hide the English source. */ }
        }
        return key;
    }

    private static bool AllArgsArePlainStrings(ReadOnlySpan<object?> args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is not (null or string))
                return false;
        }
        return true;
    }

    private static CompositeFormat? ParseTemplate(string template)
    {
        try { return CompositeFormat.Parse(template); }
        catch (FormatException) { return null; }
    }
}
