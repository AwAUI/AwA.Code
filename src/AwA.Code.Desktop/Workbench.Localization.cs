using AwA.Code.Core;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop.Localization;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    internal const string ConfigureLocaleCommand = "workbench.action.configureLocale";
    private readonly State<string?> pendingDisplayLocale = new((string?)null);

    internal UiLocalizer Localizer { get; }
    public UiLocaleSnapshot DisplayLocale => Localizer.Locale;
    internal string L(string key) => Localizer.Get(key) ?? key;
    internal string L(string key, params ReadOnlySpan<object?> args) => Localizer.Format(key, args);

    internal string FormatReferenceCodeLensLabel(int count)
    {
        if (count > 99)
            return L("editor.codeLens.references99");
        if (count == 1)
            return L("editor.codeLens.reference");
        return L("editor.codeLens.references", Math.Max(0, count));
    }

    internal string DisplayLanguageStatus => pendingDisplayLocale.Value is { } pending
        ? L("locale.currentAndPending", LanguageName(DisplayLocale.EffectiveLanguage), LanguageName(pending))
        : L("locale.current", LanguageName(DisplayLocale.EffectiveLanguage));

    private string LanguageName(string tag)
    {
        if (tag == UiLocaleResolver.Auto)
            return L("locale.followSystem");
        foreach (var language in Localizer.Languages)
        {
            if (tag == language.Tag)
                return language.NativeName;
        }
        return tag;
    }

    internal void OpenDisplayLanguagePickerOnUi()
    {
        CloseManageMenuOnUi();
        Tasks.Run(DiagnosticCategories.Workspace, "localization.configure", async ct =>
        {
            var saved = UiLocalePreferenceStore.Read(ProfileDirectory);
            string savedChoice = saved.Selection ?? UiLocaleResolver.Auto;
            // The running UI is immutable; only the list of choices for the next launch changes.
            var available = WorkbenchLocalization.LoadCatalog(ProfileDirectory);
            var choices = available.Languages;
            var items = new ExtensionQuickPickItem[choices.Count + 1];
            items[0] = new(0, L("locale.followSystem"), Description: Detail(UiLocaleResolver.Auto));
            for (int i = 0; i < choices.Count; i++)
                items[i + 1] = new(i + 1, choices[i].NativeName, Description: Detail(choices[i].Tag));

            var prompt = DisplayLocale.Fallback == UiLocaleFallback.RequestedLanguageUnavailable
                ? L("locale.unavailable", DisplayLocale.Selection, LanguageName(DisplayLocale.EffectiveLanguage))
                : L("locale.current", LanguageName(DisplayLocale.EffectiveLanguage));
            if (DisplayLocale.Source == UiLocaleSource.CommandLine)
                prompt += " " + L("locale.overridden");
            if (savedChoice != UiLocaleResolver.Auto && !choices.Any(language => language.Tag == savedChoice))
                prompt += " " + L("locale.savedUnavailable", savedChoice);

            var result = await ShowQuickPickAsync(new(Title: L("locale.title"), PlaceHolder: L("locale.choose"),
                Prompt: prompt, MatchOnDescription: true), Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items), ct)
                .ConfigureAwait(false);
            if (result is not { Accepted: true, SelectedHandle: int handle } || (uint)handle >= (uint)items.Length)
                return;

            var selection = handle == 0 ? UiLocaleResolver.Auto : choices[handle - 1].Tag;
            ct.ThrowIfCancellationRequested();
            try
            {
                UiLocalePreferenceStore.Write(ProfileDirectory, selection);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Post(() => ShowNotificationOnUi(NotificationSeverity.Error, L("locale.saveFailed"), source: L("settings.title")));
                return;
            }
            Post(() =>
            {
                pendingDisplayLocale.Value = selection == DisplayLocale.Selection ? null : selection;
                ShowNotificationOnUi(NotificationSeverity.Info, L("locale.savedForNextLaunch"), source: L("settings.title"));
            });

            string? Detail(string tag)
            {
                string? detail = available.GetProvider(tag) is { } provider ? $"{tag} · {provider}" : null;
                if (tag != savedChoice)
                    return detail;
                return detail is null ? L("locale.saved") : $"{detail} · {L("locale.saved")}";
            }
        }, epoch: WindowEpoch);
    }
}
