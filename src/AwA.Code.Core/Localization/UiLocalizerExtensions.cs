using System.Globalization;

namespace AwA.Code.Core.Localization;

/// <summary>
/// Resolves user-visible text produced by AwA.Code.Core. Core services receive an optional
/// <see cref="UiLocalizer"/> from the desktop composition root; without one (tests, headless callers) or when the
/// catalog lacks the key, the built-in English text is returned.
/// </summary>
public static class UiLocalizerExtensions
{
    public static string Text(this UiLocalizer? localizer, string key, string english) =>
        localizer?.Get(key) ?? english;

    public static string Text(this UiLocalizer? localizer, string key, string englishFormat, params ReadOnlySpan<object?> args) =>
        localizer?.Get(key) is not null
            ? localizer.Format(key, args)
            : string.Format(CultureInfo.InvariantCulture, englishFormat, args);
}
