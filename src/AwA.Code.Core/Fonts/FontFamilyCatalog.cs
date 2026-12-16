using System.Collections.Frozen;

namespace AwA.Code.Core.Fonts;

/// <summary>Where a font picker entry comes from.</summary>
public enum FontFamilyOrigin : byte
{
    /// <summary>A family found in the system font directories.</summary>
    Installed = 0,

    /// <summary>A CSS generic family keyword such as <c>monospace</c>.</summary>
    Generic = 1,

    /// <summary>A well-known coding font that is not installed on this machine (still selectable for synced settings).</summary>
    NotInstalled = 2,
}

/// <summary>One entry of the font picker list.</summary>
public sealed record FontFamilyEntry(string Name, bool IsMonospace, FontFamilyOrigin Origin)
{
    public bool IsInstalled => Origin == FontFamilyOrigin.Installed;
}

/// <summary>
/// Immutable, ordered list of font families for font-family settings: installed monospaced families first, then the
/// generic <c>monospace</c> keyword, then other installed families, then well-known coding fonts that are not
/// installed. Hidden system families (names starting with '.') are excluded.
/// </summary>
public sealed class FontFamilyCatalog
{
    /// <summary>Well-known programming fonts. They are always treated as monospaced and offered even when not installed.</summary>
    public static IReadOnlyList<string> CommonCodingFonts { get; } =
    [
        "JetBrains Mono", "Fira Code", "Cascadia Code", "Cascadia Mono", "Consolas", "SF Mono", "Menlo", "Monaco",
        "Source Code Pro", "Hack", "IBM Plex Mono", "Iosevka", "Roboto Mono", "Ubuntu Mono", "DejaVu Sans Mono",
        "Liberation Mono", "Noto Sans Mono", "Inconsolata", "Victor Mono", "Geist Mono", "Courier New",
    ];

    private static readonly FrozenSet<string> CommonCodingFontSet =
        CommonCodingFonts.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly FrozenDictionary<string, FontFamilyEntry> byName;

    private FontFamilyCatalog(FontFamilyEntry[] entries, int installedFamilyCount)
    {
        Entries = entries;
        InstalledFamilyCount = installedFamilyCount;
        byName = entries.ToFrozenDictionary(static e => e.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A catalog with only the generic family and the well-known coding fonts (used until enumeration completes).</summary>
    public static FontFamilyCatalog Fallback { get; } = Build([]);

    public IReadOnlyList<FontFamilyEntry> Entries { get; }

    public int InstalledFamilyCount { get; }

    /// <summary>Case-insensitive lookup of an entry by family name.</summary>
    public FontFamilyEntry? Find(string? family) =>
        family is not null && byName.TryGetValue(family.Trim(), out var entry) ? entry : null;

    /// <summary>
    /// Builds a catalog from installed faces. Faces of the same family are merged (case-insensitive); a family is
    /// monospaced when any of its faces is, or when it is a well-known coding font.
    /// </summary>
    public static FontFamilyCatalog Build(IEnumerable<SfntFaceFamily> installedFaces)
    {
        ArgumentNullException.ThrowIfNull(installedFaces);
        var families = new Dictionary<string, (string Name, bool Mono)>(StringComparer.OrdinalIgnoreCase);
        foreach (var face in installedFaces)
        {
            var name = face.Family?.Trim();
            if (string.IsNullOrEmpty(name) || name[0] == '.' || FontFamilyStack.IsGenericFamily(name) || HasControlChars(name))
                continue;

            bool faceIsMono = face.IsMonospace || CommonCodingFontSet.Contains(name);
            families[name] = families.TryGetValue(name, out var existing)
                ? (existing.Name, existing.Mono || faceIsMono)
                : (name, faceIsMono);
        }

        List<FontFamilyEntry> mono = [with(capacity: families.Count)];
        List<FontFamilyEntry> proportional = [with(capacity: families.Count)];
        foreach (var (name, isMono) in families.Values)
            (isMono ? mono : proportional).Add(new FontFamilyEntry(name, isMono, FontFamilyOrigin.Installed));

        List<FontFamilyEntry> missing = [];
        for (int i = 0; i < CommonCodingFonts.Count; i++)
        {
            if (!families.ContainsKey(CommonCodingFonts[i]))
                missing.Add(new FontFamilyEntry(CommonCodingFonts[i], true, FontFamilyOrigin.NotInstalled));
        }

        mono.Sort(CompareByName);
        proportional.Sort(CompareByName);
        missing.Sort(CompareByName);

        var entries = new FontFamilyEntry[mono.Count + 1 + proportional.Count + missing.Count];
        int index = 0;
        foreach (var entry in mono)
            entries[index++] = entry;
        entries[index++] = new FontFamilyEntry(FontFamilyStack.GenericMonospace, true, FontFamilyOrigin.Generic);
        foreach (var entry in proportional)
            entries[index++] = entry;
        foreach (var entry in missing)
            entries[index++] = entry;

        return new FontFamilyCatalog(entries, families.Count);
    }

    /// <summary>Reads every font file (off the UI thread) and builds the catalog. Unreadable files are skipped.</summary>
    public static FontFamilyCatalog LoadFromFiles(IReadOnlyList<string> fontFiles, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(fontFiles);
        List<SfntFaceFamily> faces = [with(capacity: fontFiles.Count)];
        for (int i = 0; i < fontFiles.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            faces.AddRange(SfntFamilyReader.ReadFaces(fontFiles[i]));
        }
        return Build(faces);
    }

    /// <summary>
    /// Filters the catalog for a typed query. Whitespace-separated terms must all occur in the family name
    /// (case-insensitive). Matches are ranked exact &gt; name prefix &gt; word prefix &gt; substring; ties keep catalog
    /// order so monospaced families stay ahead. At most <paramref name="limit"/> entries are returned and
    /// <paramref name="totalMatches"/> reports how many matched in total.
    /// </summary>
    public List<FontFamilyEntry> Filter(string? query, int limit, out int totalMatches)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        var trimmed = query.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            totalMatches = Entries.Count;
            int take = Math.Min(limit, Entries.Count);
            List<FontFamilyEntry> all = [with(capacity: take)];
            for (int i = 0; i < take; i++)
                all.Add(Entries[i]);
            return all;
        }

        var ranked = new List<(int Rank, int Order, FontFamilyEntry Entry)>();
        for (int i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];
            int rank = Rank(entry.Name, trimmed);
            if (rank >= 0)
                ranked.Add((rank, i, entry));
        }

        ranked.Sort(static (a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Order.CompareTo(b.Order));
        totalMatches = ranked.Count;
        int count = Math.Min(limit, ranked.Count);
        List<FontFamilyEntry> result = [with(capacity: count)];
        for (int i = 0; i < count; i++)
            result.Add(ranked[i].Entry);
        return result;
    }

    /// <summary>Returns the match rank of <paramref name="name"/> for <paramref name="query"/>, or -1 when it does not match.</summary>
    internal static int Rank(string name, ReadOnlySpan<char> query)
    {
        var nameSpan = name.AsSpan();
        if (nameSpan.Equals(query, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (nameSpan.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 1;

        ReadOnlySpan<char> firstTerm = default;
        foreach (var range in query.SplitAny(' ', '\t'))
        {
            var term = query[range];
            if (term.IsEmpty)
                continue;
            if (nameSpan.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0)
                return -1;
            if (firstTerm.IsEmpty)
                firstTerm = term;
        }

        return StartsWord(nameSpan, firstTerm) ? 2 : 3;
    }

    private static bool StartsWord(ReadOnlySpan<char> name, ReadOnlySpan<char> term)
    {
        for (int i = 1; i < name.Length; i++)
        {
            char prev = name[i - 1];
            bool boundary = prev is ' ' or '-' or '_' || (char.IsLower(prev) && char.IsUpper(name[i]));
            if (boundary && name[i..].StartsWith(term, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int CompareByName(FontFamilyEntry a, FontFamilyEntry b) =>
        StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name) is var c && c != 0
            ? c
            : StringComparer.Ordinal.Compare(a.Name, b.Name);

    private static bool HasControlChars(string name)
    {
        foreach (char c in name)
        {
            if (char.IsControl(c))
                return true;
        }
        return false;
    }
}
