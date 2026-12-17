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
        if (Messages.TryGetValue(key, out var entry) || SurfaceMessages.TryGetValue(key, out entry) ||
            SettingsMessages.TryGetValue(key, out entry) ||
            PanelMessages.TryGetValue(key, out entry) || DebugTaskMessages.TryGetValue(key, out entry) ||
            ExtensionMessages.TryGetValue(key, out entry) || MiscAMessages.TryGetValue(key, out entry) ||
            MiscBMessages.TryGetValue(key, out entry) ||
            OnboardingMessages.TryGetValue(key, out entry) || TopMenuMessages.TryGetValue(key, out entry) ||
            CoreMessages.TryGetValue(key, out entry) ||
            (key.StartsWith("command.", StringComparison.Ordinal) && CommandLookup.TryGetValue(key.AsSpan("command.".Length), out entry)))
            message = isChinese ? entry.Zh : entry.En;
        return !string.IsNullOrEmpty(message);
    }

    private static FrozenDictionary<string, (string En, string Zh)> Build(Action<Dictionary<string, (string, string)>> fill)
    {
        var messages = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        fill(messages);
        return messages.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
