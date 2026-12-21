using System.Globalization;
using AwA.Arc.GradientMesh;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop.Localization;
using AwAUI;
using AwAUI.UI;
using ArcIcons = AwA.Arc.ArcIcons;
using ArcMotionLevel = AwA.Arc.ArcMotionLevel;
using Button = AwAUI.UI.Button;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    internal enum FirstRunStep { Language, Import, Ready }

    // Keep point identities stable across language previews, import updates and navigation.
    private static class FirstRunPalette
    {
        internal static readonly Color DarkBase = Color.Parse("#0D1116");
        internal static readonly Color LightBase = Color.Parse("#F6F8FA");

        internal static readonly GradientMeshPoint[] Dark =
        [
            new(Color.Parse("#0A2632"), 0.68, 0.62, 0.40),
            new(Color.Parse("#0B3430"), 0.36, 0.42, 0.42),
        ];

        internal static readonly GradientMeshPoint[] Light =
        [
            new(Color.Parse("#DAE8FE"), 0.68, 0.62, 0.40),
            new(Color.Parse("#C8F4E7"), 0.36, 0.42, 0.42),
        ];
    }

    private Div BuildFirstRunBackdrop()
    {
        bool light = IsLightColorThemeOnUi;
        bool animated = ResolveEffectiveMotionLevelOnUi() == ArcMotionLevel.Full;
        var backdrop = new Div
        {
            Class = "wb-first-run-backdrop",
            Children =
            [
                new GradientMesh
                {
                    Mode = GradientMeshMode.Background,
                    BaseColor = light ? FirstRunPalette.LightBase : FirstRunPalette.DarkBase,
                    Points = light ? FirstRunPalette.Light : FirstRunPalette.Dark,
                    IsAnimated = false,
                    Grain = 0,
                },
                new Div { Class = "wb-first-run-veil" },
                new FirstRunParticles { Animated = animated, Light = light },
            ],
        };
        backdrop.Attributes["aria-hidden"] = "true";
        return backdrop;
    }

    private readonly State<FirstRunStep?> firstRunStep = new((FirstRunStep?)null);
    private readonly State<string> firstRunLanguage = new(UiLocaleResolver.Auto);
    private readonly State<string?> firstRunError = new((string?)null);
    private IReadOnlyList<DetectedEditorProfile> firstRunSources = [];
    private string firstRunPageClass = "wb-first-run-page";
    private string firstRunSystemLanguage = UiLocaleResolver.English;
    private (string Id, string Name, string Path)? firstRunImport;
    private readonly State<bool> firstRunLanguageChanged = new(false);
    private int externalFileActivated;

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
        ShowFirstRunStepOnUi(FirstRunStep.Language);
    }

    private void ShowFirstRunStepOnUi(FirstRunStep step)
    {
        var previous = firstRunStep.Peek();
        if (previous == step)
            return;

        firstRunPageClass = previous switch
        {
            null => "wb-first-run-page",
            var prior when prior > step => "wb-first-run-page wb-first-run-page-back",
            _ => "wb-first-run-page wb-first-run-page-next",
        };
        firstRunStep.Value = step;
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
            ShowFirstRunStepOnUi(FirstRunStep.Ready);
            return;
        }

        if (!vsCodeImportDialogOpen.Peek() || !vsCodeImportIsFirstRun.Peek())
            OpenImportWizardOnUi(explicitSourceDir: null, isFirstRun: true, preDetectedSources: firstRunSources);
        ShowFirstRunStepOnUi(FirstRunStep.Import);
    }

    private void BackFromFirstRunImportOnUi()
    {
        if (vsCodeImportBusy.Peek() || firstRunStep.Peek() != FirstRunStep.Import)
            return;
        ShowFirstRunStepOnUi(FirstRunStep.Language);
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

    internal void MarkExternalFileActivated() => Volatile.Write(ref externalFileActivated, 1);

    internal void DismissFirstRunWelcomeForExternalOpenOnUi()
    {
        MarkExternalFileActivated();
        if (!firstRunStep.Peek().HasValue && !(vsCodeImportDialogOpen.Peek() && vsCodeImportIsFirstRun.Peek()))
            return;

        firstRunSources = [];
        firstRunError.Value = null;
        firstRunStep.Value = null;
        if (vsCodeImportIsFirstRun.Peek())
        {
            vsCodeImportDialogOpen.Value = false;
            vsCodeImportIsFirstRun.Value = false;
        }
        Interlocked.Exchange(ref pendingPostOnboardingTrustEvaluation, null);
    }

    private Node BuildFirstRunWindowChrome()
    {
        bool mac = UseMacWindowControls;
        var bar = new Div
        {
            Class = mac ? "wb-title wb-title-custom wb-title-mac wb-first-run-chrome" :
                "wb-title wb-title-custom wb-title-win wb-first-run-chrome",
            OnPointerDown = UsesNativeExtendedTitleBarOnUi ? null : OnTitleBarPointerDown,
            Children = mac
                ? [BuildMacTrafficLightsOnUi(), new Div { Class = "wb-fill" }]
                : [new Div { Class = "wb-fill" }, BuildWindowsCaptionControlsOnUi()],
        };
        bar.Attributes["data-window-region"] = "caption";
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
        string pageSlot = step switch
        {
            FirstRunStep.Language => "first-run-step-language",
            FirstRunStep.Import => "first-run-step-import",
            _ => "first-run-step-ready",
        };
        var main = new Div
        {
            // Remount only on navigation, not on language preview or import status updates.
            Key = pageSlot,
            Class = firstRunPageClass,
            Children = [header, page],
        };
        main.Attributes["data-slot"] = pageSlot;

        var steps = new Div
        {
            Class = "wb-first-run-step-list",
            Children =
            [
                BuildFirstRunStep(FirstRunStep.Language, step, "onboarding.language"),
                new Div { Class = "wb-first-run-connector" },
                BuildFirstRunStep(FirstRunStep.Import, step, "onboarding.import"),
                new Div { Class = "wb-first-run-connector" },
                BuildFirstRunStep(FirstRunStep.Ready, step, "onboarding.ready"),
            ],
        };
        steps.Attributes["role"] = "group";
        steps.Attributes["aria-label"] = FirstRunText("onboarding.steps");
        var rail = new Div
        {
            Class = "wb-first-run-rail",
            Children = [BuildFirstRunBackdrop(), new Text("AwA.Code") { Class = "wb-first-run-wordmark" }, steps],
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
            new Div { Class = "wb-first-run-radio", Children = [new Div { Class = "wb-first-run-radio-dot" }] });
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
                        ShowFirstRunStepOnUi(FirstRunStep.Language);
                    else
                    {
                        OpenImportWizardOnUi(explicitSourceDir: null, isFirstRun: true, preDetectedSources: firstRunSources);
                        ShowFirstRunStepOnUi(FirstRunStep.Import);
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
        var button = primary
            ? ActionButton(label, "wb-dialog-button wb-primary wb-first-run-primary", action, new Text(label), Glyph(ArcIcons.ArrowRight, 14))
            : ActionButton(label, "wb-dialog-button", action, new Text(label));
        button.Disabled = disabled;
        button.Attributes["data-slot"] = slot;
        return button;
    }
}
