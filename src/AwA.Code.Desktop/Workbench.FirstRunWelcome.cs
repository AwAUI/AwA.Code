using System.Globalization;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop.Localization;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    internal enum FirstRunStep { Language, Import, Ready }

    private readonly State<FirstRunStep?> firstRunStep = new((FirstRunStep?)null);
    private readonly State<string> firstRunLanguage = new(UiLocaleResolver.Auto);
    private readonly State<string?> firstRunError = new((string?)null);
    private IReadOnlyList<DetectedEditorProfile> firstRunSources = [];
    private string firstRunSystemLanguage = UiLocaleResolver.English;
    private (string Id, string Name, string Path)? firstRunImport;
    private readonly State<bool> firstRunLanguageChanged = new(false);

    internal bool IsFirstRunWelcomeOpenOnUi => firstRunStep.Peek().HasValue;
    private string FirstRunPreviewLanguage => firstRunLanguage.Value switch
    {
        UiLocaleResolver.English => UiLocaleResolver.English,
        UiLocaleResolver.SimplifiedChinese => UiLocaleResolver.SimplifiedChinese,
        _ => firstRunLanguageChanged.Value ? firstRunSystemLanguage : DisplayLocale.EffectiveLanguage,
    };

    // First-run UI and security copy use only the shipped catalog, never a community language pack.
    private static string BuiltInMessage(string language, string key, ReadOnlySpan<object?> args)
    {
        var builtIn = WorkbenchCatalog.Instance;
        if (!builtIn.TryGetMessage(language, key, out var text))
            builtIn.TryGetMessage(UiLocaleResolver.English, key, out text);
        if (text is null)
            return key;
        return args.IsEmpty ? text : string.Format(CultureInfo.CurrentCulture, text, args);
    }

    private string FirstRunText(string key, params ReadOnlySpan<object?> args) => BuiltInMessage(FirstRunPreviewLanguage, key, args);
    private string ImportText(string key, params ReadOnlySpan<object?> args) =>
        BuiltInMessage(vsCodeImportIsFirstRun.Peek() ? FirstRunPreviewLanguage : DisplayLocale.EffectiveLanguage, key, args);

    private void OpenFirstRunWelcomeOnUi(IReadOnlyList<DetectedEditorProfile> sources, string languageSelection, string systemLanguage)
    {
        firstRunSources = sources;
        firstRunSystemLanguage = systemLanguage;
        firstRunLanguage.Value = languageSelection is UiLocaleResolver.English or UiLocaleResolver.SimplifiedChinese
            ? languageSelection : UiLocaleResolver.Auto;
        firstRunLanguageChanged.Value = false;
        firstRunImport = null;
        firstRunError.Value = null;
        firstRunStep.Value = FirstRunStep.Language;
    }

    private void ChooseFirstRunLanguageOnUi(string language)
    {
        firstRunLanguage.Value = language;
        firstRunLanguageChanged.Value = true;
        firstRunError.Value = null;
    }

    internal void ContinueFirstRunLanguageOnUi()
    {
        if (firstRunStep.Peek() != FirstRunStep.Language)
            return;

        if (firstRunImport.HasValue)
        {
            firstRunStep.Value = FirstRunStep.Ready;
            return;
        }

        if (!vsCodeImportDialogOpen.Peek() || !vsCodeImportIsFirstRun.Peek())
            OpenImportWizardOnUi(explicitSourceDir: null, isFirstRun: true, preDetectedSources: firstRunSources);
        firstRunStep.Value = FirstRunStep.Import;
    }

    private void BackFromFirstRunImportOnUi()
    {
        if (vsCodeImportBusy.Peek() || firstRunStep.Peek() != FirstRunStep.Import)
            return;
        firstRunStep.Value = FirstRunStep.Language;
    }

    internal void FinishFirstRunWelcomeOnUi()
    {
        if (firstRunStep.Peek() != FirstRunStep.Ready || !WindowScope.IsActive || IsTeardownStarted)
            return;

        string selection = firstRunLanguage.Peek();
        if (firstRunLanguageChanged.Peek())
        {
            try
            {
                UiLocalePreferenceStore.Write(ProfileDirectory, selection);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                firstRunError.Value = "onboarding.saveFailed";
                return;
            }
        }

        bool saved = firstRunImport is { } source
            ? GetFirstRunOnboardingStore().MarkCompleted("imported", source.Id, source.Name, source.Path)
            : GetFirstRunOnboardingStore().MarkCompleted("skipped");
        if (!saved)
        {
            firstRunError.Value = "onboarding.saveFailed";
            return;
        }

        if (firstRunLanguageChanged.Peek())
            pendingDisplayLocale.Value = selection == DisplayLocale.Selection ? null : selection;
        firstRunSources = [];
        firstRunStep.Value = null;
        FlushPendingPostOnboardingTrustEvaluation();
    }

    private Node BuildFirstRunWindowChrome()
    {
        bool mac = UseMacWindowControls;
        var bar = new Div
        {
            Class = mac ? "wb-title wb-title-custom wb-title-mac wb-first-run-chrome" :
                "wb-title wb-title-custom wb-title-win wb-first-run-chrome",
            OnPointerDown = OnTitleBarPointerDown,
            Children = mac
                ? [BuildMacTrafficLightsOnUi(), new Div { Class = "wb-fill" }]
                : [new Div { Class = "wb-fill" }, BuildWindowsCaptionControlsOnUi()],
        };
        return bar;
    }

    private Node BuildFirstRunWelcome(FirstRunStep step)
    {
        string title = FirstRunText(step switch
        {
            FirstRunStep.Language => "onboarding.languageTitle",
            FirstRunStep.Import => "onboarding.importTitle",
            _ => "onboarding.readyTitle",
        });
        string description = FirstRunText(step switch
        {
            FirstRunStep.Language => "onboarding.languageDescription",
            FirstRunStep.Import => "onboarding.importDescription",
            _ => "onboarding.readyDescription",
        });

        Node page = step switch
        {
            FirstRunStep.Language => BuildFirstRunLanguagePage(),
            FirstRunStep.Import => RenderVsCodeImportDialogOnUi(embedded: true) ?? new Div(),
            _ => BuildFirstRunReadyPage(),
        };
        var header = new Div
        {
            Class = "wb-first-run-heading",
            TabIndex = -1,
            Children =
            [
                new Text(FirstRunText("onboarding.progress", (int)step + 1, 3)) { Class = "wb-first-run-eyebrow" },
                new Text(title) { Class = "wb-first-run-title" },
                new Text(description) { Class = "wb-first-run-description" },
            ],
        };
        header.Attributes["data-slot"] = "first-run-heading";
        var main = new Div
        {
            Class = "wb-first-run-page",
            Children = [header, page],
        };
        main.Attributes["data-slot"] = $"first-run-step-{step.ToString().ToLowerInvariant()}";

        var steps = new Div
        {
            Class = "wb-first-run-step-list",
            Children =
            [
                BuildFirstRunStep(FirstRunStep.Language, step, "onboarding.language"),
                BuildFirstRunStep(FirstRunStep.Import, step, "onboarding.import"),
                BuildFirstRunStep(FirstRunStep.Ready, step, "onboarding.ready"),
            ],
        };
        steps.Attributes["role"] = "group";
        steps.Attributes["aria-label"] = FirstRunText("onboarding.steps");
        var brand = new Div
        {
            Class = "wb-first-run-brand",
            Children =
            [
                AppBranding.LogoImageSource is { } logo ? new Image { Source = logo, Alt = "", Width = 42, Height = 42 } : null,
                new Text("AwA.Code") { Class = "wb-first-run-wordmark" },
            ],
        };
        var rail = new Div
        {
            Class = "wb-first-run-rail",
            Children = [brand, new Text(FirstRunText("onboarding.intro")) { Class = "wb-first-run-intro" }, steps],
        };
        var screen = new Div
        {
            Class = "wb-first-run",
            Children = [new Div { Class = "wb-first-run-shell", Children = [rail, main] }],
        };
        screen.Attributes["data-slot"] = "first-run-welcome";
        screen.Attributes["role"] = "main";
        screen.Attributes["aria-label"] = FirstRunText("onboarding.title");
        return screen;
    }

    private Node BuildFirstRunStep(FirstRunStep value, FirstRunStep active, string labelKey)
    {
        var step = new Div
        {
            Class = value == active ? "wb-first-run-step wb-first-run-step-active" :
                value < active ? "wb-first-run-step wb-first-run-step-complete" : "wb-first-run-step",
            Children =
            [
                new Div
                {
                    Class = "wb-first-run-step-number",
                    Children = [new Text(value < active ? "✓" : ((int)value + 1).ToString(CultureInfo.InvariantCulture))],
                },
                new Text(FirstRunText(labelKey)) { Class = "wb-first-run-step-label" },
            ],
        };
        if (value == active)
            step.Attributes["aria-current"] = "step";
        return step;
    }

    private Node BuildFirstRunLanguagePage() => new Div
    {
        Class = "wb-first-run-content",
        Children =
        [
            new Div
            {
                Class = "wb-first-run-choices",
                Children =
                [
                    BuildFirstRunLanguageChoice(UiLocaleResolver.Auto, "↻", FirstRunText("locale.followSystem"), "onboarding.followNote"),
                    BuildFirstRunLanguageChoice(UiLocaleResolver.English, "EN", "English", "onboarding.englishNote"),
                    BuildFirstRunLanguageChoice(UiLocaleResolver.SimplifiedChinese, "简", "简体中文", "onboarding.chineseNote"),
                ],
            },
            new Div { Class = "wb-first-run-footer", Children = [FirstRunAction("onboarding.next", "first-run-next", ContinueFirstRunLanguageOnUi)] },
        ],
    };

    private Node BuildFirstRunLanguageChoice(string tag, string mark, string label, string descriptionKey)
    {
        bool selected = firstRunLanguage.Value == tag;
        var row = ActionButton(
            label,
            selected ? "wb-button wb-first-run-choice wb-first-run-choice-selected" : "wb-button wb-first-run-choice",
            () => ChooseFirstRunLanguageOnUi(tag),
            new Div { Class = "wb-first-run-language-mark", Children = [new Text(mark)] },
            new Div
            {
                Class = "wb-first-run-choice-copy",
                Children =
                [
                    new Text(label) { Class = "wb-first-run-choice-label" },
                    new Text(FirstRunText(descriptionKey)) { Class = "wb-first-run-choice-detail" },
                ],
            },
            new Div { Class = "wb-first-run-radio", Children = selected ? [new Div { Class = "wb-first-run-radio-dot" }] : [] });
        row.Attributes["aria-pressed"] = selected ? "true" : "false";
        row.Attributes["data-slot"] = $"first-run-language-{tag}";
        return row;
    }

    private Node BuildFirstRunReadyPage()
    {
        string name = firstRunLanguage.Value switch
        {
            UiLocaleResolver.English => "English",
            UiLocaleResolver.SimplifiedChinese => "简体中文",
            _ => FirstRunText("locale.followSystem"),
        };
        var content = new NodeList
        {
            new Div
            {
                Class = "wb-first-run-summary",
                Children =
                [
                    new Text(FirstRunText("onboarding.summary.language", name)),
                    new Text(firstRunImport is { } source ? FirstRunText("onboarding.summary.imported", source.Name) :
                        FirstRunText("onboarding.summary.skipped")),
                ],
            },
        };
        if (firstRunLanguageChanged.Value && FirstRunPreviewLanguage != DisplayLocale.EffectiveLanguage)
            content.Add(new Text(FirstRunText("onboarding.relaunch")) { Class = "wb-first-run-choice-detail" });
        content.Add(new Text(FirstRunText("onboarding.trustNote")) { Class = "wb-first-run-choice-detail" });
        if (firstRunError.Value is { } errorKey)
        {
            var errorText = new Text(FirstRunText(errorKey)) { Class = "wb-first-run-error" };
            errorText.Attributes["role"] = "alert";
            content.Add(errorText);
        }
        content.Add(new Div
        {
            Class = "wb-first-run-footer",
            Children =
            [
                FirstRunAction(firstRunImport.HasValue ? "onboarding.changeLanguage" : "onboarding.back", "first-run-ready-back", () =>
                {
                    if (firstRunImport.HasValue)
                        firstRunStep.Value = FirstRunStep.Language;
                    else
                    {
                        OpenImportWizardOnUi(explicitSourceDir: null, isFirstRun: true, preDetectedSources: firstRunSources);
                        firstRunStep.Value = FirstRunStep.Import;
                    }
                }, primary: false),
                FirstRunAction("onboarding.finish", "first-run-finish", FinishFirstRunWelcomeOnUi),
            ],
        });
        return new Div { Class = "wb-first-run-content", Children = content };
    }

    private Button FirstRunAction(string key, string slot, Action action, bool primary = true, bool disabled = false)
    {
        var label = FirstRunText(key);
        var button = ActionButton(label, primary ? "wb-dialog-button wb-primary" : "wb-dialog-button", action, new Text(label));
        button.Disabled = disabled;
        button.Attributes["data-slot"] = slot;
        return button;
    }
}
