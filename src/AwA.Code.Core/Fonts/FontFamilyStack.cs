using System.Buffers;
using System.Collections.Frozen;
using System.Text;

namespace AwA.Code.Core.Fonts;

/// <summary>
/// One entry of a CSS-style comma-separated font fallback stack such as <c>'JetBrains Mono', Menlo, monospace</c>.
/// </summary>
/// <param name="Name">Unquoted family name (<c>JetBrains Mono</c>).</param>
/// <param name="Raw">Trimmed source text of the entry, including any quotes (<c>'JetBrains Mono'</c>).</param>
public readonly record struct FontFamilyStackEntry(string Name, string Raw)
{
    public bool IsGeneric => FontFamilyStack.IsGenericFamily(Name);
}

/// <summary>
/// Pure, allocation-light helpers for reading and editing comma-separated font family stacks used by
/// <c>editor.fontFamily</c>, <c>terminal.integrated.fontFamily</c> and other font-family settings.
/// </summary>
public static class FontFamilyStack
{
    private static readonly FrozenSet<string> GenericFamilies = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "math", "emoji", "fangsong",
        "ui-serif", "ui-sans-serif", "ui-monospace", "ui-rounded");

    private static readonly SearchValues<char> NeedsQuoting = SearchValues.Create(" \t,'\"\\;:()[]{}/!@#$%^&*+=<>?|`~.");

    /// <summary>The CSS generic family appended as a final fallback for code fonts.</summary>
    public const string GenericMonospace = "monospace";

    /// <summary>Returns <see langword="true"/> for CSS generic family keywords (never quoted, never "installed").</summary>
    public static bool IsGenericFamily(string? name) =>
        !string.IsNullOrEmpty(name) && GenericFamilies.Contains(name);

    /// <summary>
    /// Splits a font stack on commas that are outside quotes and strips matching single or double quotes.
    /// Empty entries are skipped.
    /// </summary>
    public static List<FontFamilyStackEntry> Parse(string? value)
    {
        List<FontFamilyStackEntry> entries = [];
        if (string.IsNullOrWhiteSpace(value))
            return entries;

        var span = value.AsSpan();
        int start = 0;
        char quote = '\0';
        for (int i = 0; i <= span.Length; i++)
        {
            if (i < span.Length)
            {
                char c = span[i];
                if (quote != '\0')
                {
                    if (c == quote)
                        quote = '\0';
                    continue;
                }
                if (c is '\'' or '"')
                {
                    quote = c;
                    continue;
                }
                if (c != ',')
                    continue;
            }

            var raw = span[start..i].Trim();
            start = i + 1;
            if (raw.IsEmpty)
                continue;

            var name = Unquote(raw);
            if (!name.IsEmpty)
                entries.Add(new FontFamilyStackEntry(name.ToString(), raw.ToString()));
        }
        return entries;
    }

    /// <summary>The first (primary) family of the stack, unquoted, or <see langword="null"/> when the stack is empty.</summary>
    public static string? GetPrimaryFamily(string? value)
    {
        var entries = Parse(value);
        return entries.Count > 0 ? entries[0].Name : null;
    }

    /// <summary>Formats a family name for a stack, quoting it with single quotes when it is not a plain identifier.</summary>
    public static string Format(string family)
    {
        ArgumentNullException.ThrowIfNull(family);
        var trimmed = family.Trim();
        if (trimmed.Length == 0 || IsGenericFamily(trimmed))
            return trimmed;

        bool needsQuotes = trimmed.AsSpan().ContainsAny(NeedsQuoting) || char.IsAsciiDigit(trimmed[0]) || trimmed[0] == '-';
        if (!needsQuotes)
            return trimmed;

        return trimmed.Contains('\'') ? $"\"{trimmed.Replace("\"", string.Empty)}\"" : $"'{trimmed}'";
    }

    /// <summary>
    /// Applies a family picked from a font list to <paramref name="current"/> without clobbering the fallback chain:
    /// <list type="bullet">
    /// <item>an empty stack becomes just the picked family;</item>
    /// <item>a concrete primary family is replaced by the picked one;</item>
    /// <item>a generic primary (for example <c>monospace</c>) is kept as a fallback and the picked family is inserted before it;</item>
    /// <item>any later occurrence of the picked family is removed so it is not listed twice.</item>
    /// </list>
    /// The remaining entries keep their original spelling and quoting.
    /// </summary>
    public static string ApplyPick(string? current, string pickedFamily)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pickedFamily);
        var picked = pickedFamily.Trim();
        var entries = Parse(current);

        var sb = new StringBuilder(picked.Length + (current?.Length ?? 0) + 4);
        sb.Append(Format(picked));

        bool genericPicked = IsGenericFamily(picked);
        int startIndex = entries.Count > 0 && !entries[0].IsGeneric && !genericPicked ? 1 : 0;
        for (int i = startIndex; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (string.Equals(entry.Name, picked, StringComparison.OrdinalIgnoreCase))
                continue;
            sb.Append(", ").Append(entry.Raw);
        }
        return sb.ToString();
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="family"/> appears anywhere in the stack (case-insensitive).</summary>
    public static bool Contains(string? value, string family)
    {
        var entries = Parse(value);
        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Name, family, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static ReadOnlySpan<char> Unquote(ReadOnlySpan<char> raw)
    {
        if (raw.Length >= 2 && (raw[0] is '\'' or '"') && raw[^1] == raw[0])
            return raw[1..^1].Trim();
        // Tolerate a dangling quote while the user is still typing.
        return raw.Trim("'\"").Trim();
    }
}
