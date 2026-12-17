using System.Collections.Frozen;
using System.Text.Json;
using AwA.Code.Core.Localization;

namespace AwA.Code.Desktop.Localization;

/// <summary>Catalog API v1. Only explicitly reviewed UI copy may come from a third party.</summary>
internal sealed class CommunityWorkbenchCatalog : IUiLanguageCatalog
{
    // Never use namespace wildcards here. In particular, keep trust, credentials, install,
    // destructive operations, and the language picker/recovery controls built-in.
    private static class PublicKeysHolder
    {
        internal static readonly FrozenSet<string> Keys = ((string[])
        [
            "command.workbench.action.openSettings", "command.workbench.action.openSettings2",
            "command.workbench.action.showCommands",
            "explorer.title", "explorer.refresh", "explorer.refreshExplorer", "explorer.collapseAll",
            "explorer.collapseFolders", "explorer.filter", "explorer.filterPlaceholder", "explorer.clearFilter",
            "explorer.toggleFilter", "explorer.closeFilter", "explorer.noFolder", "explorer.noMatch",
            "explorer.openEditors", "explorer.collapseOpenEditors", "explorer.expandOpenEditors", "explorer.noOpenEditors",
            "outline.title", "outline.collapse", "outline.expand", "outline.refresh", "outline.collapseAll",
            "outline.noEditor", "outline.loading", "outline.empty", "outline.expandSymbol", "outline.collapseSymbol",
            "outline.location", "outline.line",
            "palette.title", "palette.open", "palette.recentlyUsed", "palette.search", "palette.noMatch",
            "settings.title", "settings.search", "settings.searchHint", "settings.clearSearch", "settings.clearQuery",
            "settings.clearSearchFilter", "settings.filters", "settings.filter.modified", "settings.categoryEmpty",
            "settings.results", "settings.noResults", "settings.description.editor.lineNumbers",
            "settings.description.editor.renderWhitespace", "settings.description.editor.wordWrap",
            "timeline.title", "timeline.collapse", "timeline.expand", "timeline.refresh", "timeline.empty", "timeline.loading",
            "workbench.search", "workbench.scm", "workbench.testing", "workbench.theme", "workbench.density",
        ]).ToFrozenSet(StringComparer.Ordinal);
    }

    private readonly FrozenDictionary<string, FrozenDictionary<string, string>> messages;
    private readonly FrozenDictionary<string, string> providers;

    public CommunityWorkbenchCatalog(IReadOnlyList<InstalledWorkbenchLanguagePack> packs)
    {
        if (packs.Count == 0)
        {
            Languages = WorkbenchCatalog.Instance.Languages;
            messages = FrozenDictionary<string, FrozenDictionary<string, string>>.Empty;
            providers = FrozenDictionary<string, string>.Empty;
            return;
        }

        Dictionary<string, FrozenDictionary<string, string>> catalogs = [with(capacity: packs.Count, comparer: StringComparer.Ordinal)];
        Dictionary<string, string> identities = [with(capacity: packs.Count, comparer: StringComparer.Ordinal)];
        List<UiLanguage> languages = [with(capacity: WorkbenchCatalog.Instance.Languages.Count + packs.Count), .. WorkbenchCatalog.Instance.Languages];
        var publicKeys = PublicKeysHolder.Keys;
        foreach (var pack in packs.OrderBy(static candidate => candidate.Pack.Locale, StringComparer.Ordinal))
        {
            Dictionary<string, string> approved = [with(capacity: pack.Messages.Count, comparer: StringComparer.Ordinal)];
            foreach (var (key, translation) in pack.Messages)
            {
                if (publicKeys.Contains(key) &&
                    WorkbenchCatalog.Instance.TryGetMessage(UiLocaleResolver.English, key, out var source) &&
                    source is not null && HasSamePlaceholders(source, translation))
                    approved.Add(key, translation);
                else
                    IgnoredMessageCount++;
            }
            // Do not match a locale that would produce no translated workbench messages.
            if (approved.Count > 0)
            {
                languages.Add(new(pack.Pack.Locale, pack.Pack.LocalizedLanguageName));
                catalogs.Add(pack.Pack.Locale, approved.ToFrozenDictionary(StringComparer.Ordinal));
                identities.Add(pack.Pack.Locale, pack.ExtensionId);
            }
        }
        Languages = languages.AsReadOnly();
        messages = catalogs.ToFrozenDictionary(StringComparer.Ordinal);
        providers = identities.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public IReadOnlyList<UiLanguage> Languages { get; }
    public int IgnoredMessageCount { get; }
    public string? GetProvider(string tag) => providers.GetValueOrDefault(tag);

    public bool TryGetMessage(string locale, string key, out string? message)
    {
        if (WorkbenchCatalog.Instance.TryGetMessage(locale, key, out message))
            return true;
        return messages.TryGetValue(locale, out var catalog) && catalog.TryGetValue(key, out message);
    }

    public static void WriteSourceCatalog(Stream output)
    {
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        foreach (var key in PublicKeysHolder.Keys.Order(StringComparer.Ordinal))
            if (WorkbenchCatalog.Instance.TryGetMessage(UiLocaleResolver.English, key, out var message))
                writer.WriteString(key, message);
        writer.WriteEndObject();
    }

    // API v1 allows reordering of the exact source placeholders, without composite format specifiers.
    // In addition to rejecting invalid syntax, compare counts to prevent large repeated substitutions.
    private static bool HasSamePlaceholders(ReadOnlySpan<char> source, ReadOnlySpan<char> translation)
    {
        Span<int> counts = stackalloc int[10];
        counts.Clear();
        return CountPlaceholders(source, counts, 1) && CountPlaceholders(translation, counts, -1) &&
            !counts.ContainsAnyExcept(0);
    }

    private static bool CountPlaceholders(ReadOnlySpan<char> text, Span<int> counts, int delta)
    {
        while (true)
        {
            int start = text.IndexOfAny('{', '}');
            if (start < 0)
                return true;
            if (text[start] != '{' || text.Length - start < 3 || !char.IsAsciiDigit(text[start + 1]) || text[start + 2] != '}')
                return false;
            counts[text[start + 1] - '0'] += delta;
            text = text[(start + 3)..];
        }
    }
}
