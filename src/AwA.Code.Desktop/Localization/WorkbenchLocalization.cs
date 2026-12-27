using System.Collections.Frozen;
using AwA.Code.Core.Localization;

namespace AwA.Code.Desktop.Localization;

internal static class WorkbenchLocalization
{
    public static CommunityWorkbenchCatalog LoadCatalog(string profile) => new(WorkbenchLanguagePackStore.ReadEnabled(profile));

    public static UiLocalizer Create(string profile, string? commandLineSelection, IReadOnlyList<string>? preferredLanguages = null,
        Action<int>? reportIgnoredMessages = null)
    {
        var catalog = LoadCatalog(profile);
        if (catalog.IgnoredMessageCount > 0)
            reportIgnoredMessages?.Invoke(catalog.IgnoredMessageCount);
        var locale = UiLocaleResolver.Resolve(commandLineSelection, UiLocalePreferenceStore.Read(profile),
            preferredLanguages ?? SystemUiLanguages.GetPreferred(), catalog.Languages);
        return new(locale, catalog);
    }
}

internal sealed partial class WorkbenchCatalog : IUiLanguageCatalog
{
    public static WorkbenchCatalog Instance { get; } = new();

    public IReadOnlyList<UiLanguage> Languages { get; } = Array.AsReadOnly<UiLanguage>(
        [new(UiLocaleResolver.English, "English"), new(UiLocaleResolver.SimplifiedChinese, "简体中文")]);

    public bool TryGetMessage(string locale, string key, out string? message)
    {
        bool isChinese = locale == UiLocaleResolver.SimplifiedChinese;
        message = null;
        if (!isChinese && locale != UiLocaleResolver.English)
            return false;
        if (TryLookupEntry(key, out var entry))
            message = isChinese ? entry.Zh : entry.En;
        return !string.IsNullOrEmpty(message);
    }

    private static bool TryLookupEntry(string key, out (string En, string Zh) entry)
    {
        int dot = key.IndexOf('.');
        ReadOnlySpan<char> prefix = dot > 0 ? key.AsSpan(0, dot) : key.AsSpan();
        return prefix switch
        {
            "command" => CommandsHolder.Lookup.TryGetValue(key.AsSpan("command.".Length), out entry),
            "core" => CoreHolder.Map.TryGetValue(key, out entry),
            "settings" => SettingsHolder.Map.TryGetValue(key, out entry) || MessagesHolder.Map.TryGetValue(key, out entry),
            "topMenu" => TopMenuHolder.Map.TryGetValue(key, out entry) || SurfacesHolder.Map.TryGetValue(key, out entry),
            "welcome" or "onboarding" or "trust" or "import" or "tabstrip" or "untitled" or "walkthrough" => OnboardingHolder.Map.TryGetValue(key, out entry),
            "taskRun" => DebugTasksHolder.Map.TryGetValue(key, out entry),
            "debug" => DebugTasksHolder.Map.TryGetValue(key, out entry) || SurfacesHolder.Map.TryGetValue(key, out entry),
            "cmdAuth" or "ext" or "extrt" or "extui" or "openvsx" or "webview" => ExtensionsHolder.Map.TryGetValue(key, out entry),
            "chord" or "cmds" or "compare" or "emmet" or "multiRoot" or "renameSym" or "snippets" or "vscodeImport" => MiscAHolder.Map.TryGetValue(key, out entry),
            "hierarchy" => MiscAHolder.Map.TryGetValue(key, out entry) || SurfacesHolder.Map.TryGetValue(key, out entry),
            "lifetime" or "mdPreview" or "memory" or "misc" or "multiWindow" or "quickInput" or "recovery" or "textTransform" or "window" => MiscBHolder.Map.TryGetValue(key, out entry),
            "gitGraph" or "output" => MiscBHolder.Map.TryGetValue(key, out entry) || SurfacesHolder.Map.TryGetValue(key, out entry),
            "editorPane" or "gutterPeek" or "merge" or "peek" or "recent" or "themes" => PanelsHolder.Map.TryGetValue(key, out entry),
            "manage" or "keybindings" => PanelsHolder.Map.TryGetValue(key, out entry) || SurfacesHolder.Map.TryGetValue(key, out entry),
            "languagePack" or "locale" or "outline" or "palette" or "timeline" => MessagesHolder.Map.TryGetValue(key, out entry),
            "explorer" or "workbench" or "quickPick" => MessagesHolder.Map.TryGetValue(key, out entry) || SurfacesHolder.Map.TryGetValue(key, out entry),
            _ => SurfacesHolder.Map.TryGetValue(key, out entry) || MessagesHolder.Map.TryGetValue(key, out entry),
        };
    }

    private static FrozenDictionary<string, (string En, string Zh)> Build(int capacity, Action<Dictionary<string, (string, string)>> fill)
    {
        Dictionary<string, (string, string)> messages = [with(capacity: capacity, comparer: StringComparer.Ordinal)];
        fill(messages);
        return messages.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
