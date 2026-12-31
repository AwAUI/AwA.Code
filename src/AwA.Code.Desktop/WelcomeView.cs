using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Foundation;
using AwAUI.Svg;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code Dark Modern Welcome view rendered inside an editor tab or empty editor group.
/// Provides Start links, persisted Recent Workspaces (<c>recent-workspaces.json</c>) with pin/remove controls,
/// interactive walkthrough cards with real persisted progress, and a step-by-step Walkthrough Detail view
/// with live theme previews and "Mark Done" controls.
/// </summary>
internal sealed partial class WelcomeView(Workbench owner) : Component
{
    private static class PinIconHolder
    {
        internal static readonly SvgDocument Value = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" " +
            "fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.75\" stroke-linecap=\"round\" stroke-linejoin=\"round\">" +
            "<path d=\"M12 17v5\"/><path d=\"M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z\"/></svg>");
    }

    private static SvgDocument PinIcon => PinIconHolder.Value;

    private static readonly (string ThemeId, string LabelKey, string Bg, string Sidebar, string Accent, string LineA, string LineB)[] ThemePreviewChoices =
    [
        ("Default Dark Modern", "walkthrough.theme.darkModern", "#1f1f1f", "#181818", "#0078d4", "#569cd6", "#ce9178"),
        ("Default Light Modern", "walkthrough.theme.lightModern", "#ffffff", "#f3f3f3", "#005fb8", "#0000ff", "#a31515"),
        ("Default High Contrast", "walkthrough.theme.highContrast", "#000000", "#000000", "#f38518", "#6fc3df", "#f48771"),
        ("Tokyo Night", "walkthrough.theme.tokyoNight", "#1a1b26", "#16161e", "#7aa2f7", "#bb9af7", "#9ece6a"),
    ];

    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is WelcomeView w && ReferenceEquals(owner, w.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((WelcomeView)other).owner;

    protected override Node Build()
    {
        _ = owner.WalkthroughRevisionState.Value;
        _ = owner.SettingsUiRevisionState.Value;

        var activeWtId = owner.ActiveWalkthroughIdState.Value;
        if (!string.IsNullOrWhiteSpace(activeWtId) && Workbench.TryGetWalkthrough(activeWtId, out var walkthrough))
            return BuildWalkthroughDetail(walkthrough);

        return BuildOverview();
    }

    private Node BuildOverview()
    {
        var persistedRecents = owner.RecentWorkspacesState.Value;
        var sessionRecentFiles = owner.RecentFilePathsState.Value;
        var mergedRecents = Workbench.BuildMergedRecentEntriesForUi(persistedRecents, sessionRecentFiles);

        var settingsLabel = owner.L("welcome.openSettingsShortcut", OperatingSystem.IsMacOS() ? "⌘," : "Ctrl+,");

        var startLinks = new NodeList
        {
            new Text(owner.L("welcome.start")) { Class = "wb-welcome-section-title" },
            BuildStartLink(
                slot: "welcome-new-file",
                ariaLabel: owner.L("welcome.newFile"),
                icon: ArcIcons.FilePlus,
                text: owner.L("welcome.newFileAction"),
                onClick: () => owner.DispatchWelcomeCommandOnUi("workbench.action.files.newUntitledFile")),
            BuildStartLink(
                slot: "welcome-open-file",
                ariaLabel: owner.L("welcome.openFile"),
                icon: ArcIcons.File,
                text: owner.L("welcome.openFileAction"),
                onClick: () => owner.DispatchWelcomeCommandOnUi("workbench.action.files.openFile")),
            BuildStartLink(
                slot: "welcome-open-folder",
                ariaLabel: owner.L("welcome.openFolder"),
                icon: ArcIcons.FolderOpen,
                text: owner.L("welcome.openFolderAction"),
                onClick: () => owner.DispatchWelcomeCommandOnUi("workbench.action.files.openFolder")),
            BuildStartLink(
                slot: "welcome-open-recent",
                ariaLabel: owner.L("welcome.openRecent"),
                icon: ArcIcons.Clock,
                text: owner.L("welcome.openRecentAction"),
                onClick: owner.OpenRecentQuickPickOnUi),
            BuildStartLink(
                slot: "welcome-open-settings",
                ariaLabel: owner.L("welcome.openSettings"),
                icon: ArcIcons.Settings,
                text: settingsLabel,
                onClick: owner.OpenSettingsOnUi),
            BuildStartLink(
                slot: "welcome-display-language",
                ariaLabel: owner.L("locale.title"),
                icon: ArcIcons.Globe,
                text: owner.L("locale.title"),
                onClick: owner.OpenDisplayLanguagePickerOnUi),
            BuildStartLink(
                slot: "welcome-import-vscode",
                ariaLabel: owner.L("welcome.import"),
                icon: ArcIcons.Download,
                text: owner.L("welcome.importAction"),
                onClick: () => owner.OpenVsCodeImportDialogOnUi()),
        };

        var recentChildren = new NodeList
        {
            new Text(owner.L("welcome.recent")) { Class = "wb-welcome-section-title wb-welcome-recent-title" },
        };

        if (mergedRecents.Count == 0)
        {
            var emptyHint = new Text(owner.L("welcome.recentEmpty")) { Class = "wb-welcome-muted" };
            emptyHint.Attributes["data-slot"] = "welcome-recent-empty";
            recentChildren.Add(emptyHint);
        }
        else
        {
            int displayLimit = Math.Min(mergedRecents.Count, 8);
            for (int i = 0; i < displayLimit; i++)
            {
                var entry = mergedRecents[i];
                recentChildren.Add(BuildRecentRow(entry));
            }

            var moreBtn = Workbench.ActionButton(
                owner.L("welcome.recentAll"),
                "wb-welcome-link",
                owner.OpenRecentQuickPickOnUi,
                new Text(owner.L("welcome.more")));
            moreBtn.Style = "height:24px;padding:0 6px;margin-top:2px;font-size:12px;align-self:flex-start;";
            moreBtn.Attributes["data-slot"] = "welcome-recent-more";
            recentChildren.Add(moreBtn);
        }

        var recentSection = new Div
        {
            Style = "display:flex;flex-direction:column;gap:2px;min-width:0;",
            Children = recentChildren,
        };
        recentSection.Attributes["data-slot"] = "welcome-recent-section";

        var leftCol = new Div
        {
            Class = "wb-welcome-col wb-welcome-left",
            Children = [.. startLinks, recentSection],
        };

        var rightChildren = new NodeList(Workbench.BuiltInWalkthroughs.Count + 1)
        {
            new Text(owner.L("welcome.walkthroughs")) { Class = "wb-welcome-section-title" },
        };
        for (int i = 0; i < Workbench.BuiltInWalkthroughs.Count; i++)
        {
            var wt = Workbench.BuiltInWalkthroughs[i];
            rightChildren.Add(BuildWalkthroughCard(wt));
        }

        var rightCol = new Div
        {
            Class = "wb-welcome-col wb-welcome-right",
            Children = rightChildren,
        };

        var headerChildren = new NodeList();
        if (AppBranding.LogoImageSource is { } welcomeLogoSource)
        {
            var welcomeLogo = new Image
            {
                Source = welcomeLogoSource,
                Alt = "AwA.Code",
                Width = 44,
                Height = 44,
                Class = "wb-welcome-logo",
            };
            welcomeLogo.Attributes["data-slot"] = "welcome-brand-logo";
            headerChildren.Add(welcomeLogo);
        }
        headerChildren.Add(new Div
        {
            Class = "wb-welcome-header-text",
            Children =
            [
                new Text("AwA.Code") { Class = "wb-welcome-title" },
                new Text(owner.L("welcome.subtitle")) { Class = "wb-welcome-subtitle" },
            ],
        });

        bool showOnStartup = owner.ShowWelcomeOnStartup;
        Node startupCheckIcon = showOnStartup
            ? Workbench.Glyph(ArcIcons.Check, 12)
            : new Div { Style = "width:12px;height:12px;" };
        var startupBox = new Div
        {
            Class = showOnStartup ? "wb-welcome-checkbox wb-welcome-checkbox-checked" : "wb-welcome-checkbox",
            Children = [startupCheckIcon],
        };
        var startupToggleBtn = Workbench.ActionButton(
            owner.L("welcome.showOnStartup"),
            "wb-welcome-startup-toggle",
            owner.ToggleShowWelcomeOnStartupOnUi,
            startupBox,
            new Text(owner.L("welcome.showOnStartup")));
        startupToggleBtn.Attributes["data-slot"] = "welcome-startup-checkbox";
        startupToggleBtn.Attributes["data-checked"] = showOnStartup ? "true" : "false";

        var footer = new Div
        {
            Class = "wb-welcome-footer",
            Children = [startupToggleBtn],
        };

        var inner = new Div
        {
            Class = "wb-welcome-inner",
            Children =
            [
                new Div
                {
                    Class = "wb-welcome-header",
                    Children = headerChildren,
                },
                new Div
                {
                    Class = "wb-welcome-columns",
                    Children = [leftCol, rightCol],
                },
                footer,
            ],
        };

        var root = new Div
        {
            Class = "wb-welcome",
            Children = [inner],
        };
        root.Attributes["data-slot"] = "welcome-view";
        return root;
    }

    private Node BuildWalkthroughDetail(WalkthroughDefinition wt)
    {
        var (completed, total, percent) = owner.GetWalkthroughProgressOnUi(wt.Id);
        bool allDone = total > 0 && completed >= total;
        var expandedStepId = owner.ActiveWalkthroughStepIdState.Value;
        if (string.IsNullOrWhiteSpace(expandedStepId) && wt.Steps.Count > 0)
            expandedStepId = wt.Steps[0].Id;

        var backBtn = Workbench.ActionButton(
            owner.L("walkthrough.back"),
            "wb-walkthrough-back",
            owner.CloseWalkthroughDetailOnUi,
            Workbench.Glyph(ArcIcons.ChevronLeft, 14),
            new Text(owner.L("walkthrough.back")));
        backBtn.Attributes["data-slot"] = "walkthrough-back";

        var stepNodes = new NodeList(wt.Steps.Count);
        for (int i = 0; i < wt.Steps.Count; i++)
        {
            var step = wt.Steps[i];
            var capturedStep = step;
            bool isDone = owner.IsWalkthroughStepCompletedOnUi(step.Id);
            bool isExpanded = string.Equals(expandedStepId, step.Id, StringComparison.Ordinal);

            Node checkGlyph = isDone
                ? Workbench.Glyph(ArcIcons.Check, 11)
                : new Div { Style = "width:11px;height:11px;" };
            var toggleBtn = Workbench.ActionButton(
                isDone ? owner.L("walkthrough.markStepUndone") : owner.L("walkthrough.markStepDone"),
                isDone ? "wb-walkthrough-step-check wb-walkthrough-step-check-done" : "wb-walkthrough-step-check",
                () => owner.ToggleWalkthroughStepCompletedOnUi(capturedStep.Id),
                checkGlyph);
            toggleBtn.Attributes["data-slot"] = "walkthrough-step-toggle";
            toggleBtn.Attributes["data-step-id"] = step.Id;
            toggleBtn.Attributes["data-done"] = isDone ? "true" : "false";

            var titleBtn = Workbench.ActionButton(
                owner.L(step.TitleKey),
                "wb-walkthrough-step-title-btn",
                () => owner.SelectWalkthroughStepOnUi(capturedStep.Id),
                new Text(owner.L(step.TitleKey)) { Class = "wb-walkthrough-step-title" });

            var headerRow = new Div
            {
                Class = "wb-walkthrough-step-head",
                Children = [toggleBtn, titleBtn],
            };

            var stepChildren = new NodeList(3) { headerRow };
            if (isExpanded)
            {
                var actionBtn = Workbench.ActionButton(
                    owner.L(step.ActionLabelKey),
                    "wb-dialog-button wb-primary wb-walkthrough-step-cta",
                    () => owner.ExecuteWalkthroughStepActionOnUi(capturedStep.Id),
                    new Text(owner.L(step.ActionLabelKey)));
                actionBtn.Attributes["data-slot"] = "walkthrough-step-action";
                actionBtn.Attributes["data-step-id"] = step.Id;

                var stepBody = new Div
                {
                    Class = "wb-walkthrough-step-body",
                    Children =
                    [
                        new Text(owner.L(step.DescriptionKey)) { Class = "wb-walkthrough-step-desc" },
                        actionBtn,
                    ],
                };
                stepChildren.Add(stepBody);
            }

            var stepBox = new Div
            {
                Key = $"wt-step:{step.Id}",
                Class = isExpanded ? "wb-walkthrough-step wb-walkthrough-step-expanded" : "wb-walkthrough-step",
                Children = stepChildren,
            };
            stepBox.Attributes["data-slot"] = "walkthrough-step";
            stepBox.Attributes["data-step-id"] = step.Id;
            stepBox.Attributes["data-done"] = isDone ? "true" : "false";
            stepNodes.Add(stepBox);
        }

        var markAllBtn = Workbench.ActionButton(
            allDone ? owner.L("walkthrough.resetProgress") : owner.L("walkthrough.markAllDone"),
            "wb-welcome-link wb-walkthrough-footer-btn",
            () => owner.MarkWalkthroughAllCompletedOnUi(wt.Id, !allDone),
            Workbench.Glyph(allDone ? ArcIcons.RotateCcw : ArcIcons.CheckCheck, 14),
            new Text(allDone ? owner.L("walkthrough.resetProgress") : owner.L("walkthrough.markAllDone")));
        markAllBtn.Attributes["data-slot"] = "walkthrough-mark-all-done";
        markAllBtn.Attributes["data-all-done"] = allDone ? "true" : "false";

        var nextBtn = Workbench.ActionButton(
            owner.L("walkthrough.nextSection"),
            "wb-welcome-link wb-walkthrough-footer-btn",
            () => owner.NavigateNextWalkthroughOnUi(wt.Id),
            new Text(owner.L("walkthrough.nextSection")),
            Workbench.Glyph(ArcIcons.ArrowRight, 14));
        nextBtn.Attributes["data-slot"] = "walkthrough-next";

        var detailFooter = new Div
        {
            Class = "wb-walkthrough-detail-footer",
            Children = [markAllBtn, nextBtn],
        };

        var progressTrack = new Div
        {
            Class = "wb-welcome-card-progress",
            Style = "height:4px;border-radius:2px;overflow:hidden;",
            Children =
            [
                new Div
                {
                    Class = "wb-welcome-card-progress-fill",
                    Style = $"width:{percent}%;",
                },
            ],
        };

        var progressMeta = new Text(owner.L("walkthrough.progressSummary", completed, total))
        {
            Class = "wb-welcome-muted",
        };
        progressMeta.Attributes["data-slot"] = "walkthrough-progress-summary";

        var leftPane = new Div
        {
            Class = "wb-walkthrough-left",
            Children =
            [
                new Text(owner.L(wt.TitleKey)) { Class = "wb-walkthrough-title" },
                new Text(owner.L(wt.SubtitleKey)) { Class = "wb-walkthrough-subtitle" },
                progressTrack,
                progressMeta,
                new Div { Class = "wb-walkthrough-steps", Children = stepNodes },
                detailFooter,
            ],
        };

        var rightPane = BuildWalkthroughVisualPane(wt);

        var inner = new Div
        {
            Class = "wb-welcome-inner wb-walkthrough-inner",
            Children =
            [
                new Div { Class = "wb-walkthrough-topbar", Children = [backBtn] },
                new Div { Class = "wb-walkthrough-columns", Children = [leftPane, rightPane] },
            ],
        };

        var root = new Div
        {
            Class = "wb-welcome",
            Children = [inner],
        };
        root.Attributes["data-slot"] = "welcome-walkthrough-detail";
        root.Attributes["data-walkthrough-id"] = wt.Id;
        return root;
    }

    private Node BuildWalkthroughVisualPane(WalkthroughDefinition wt)
    {
        if (string.Equals(wt.Id, "welcome-card-settings", StringComparison.Ordinal))
        {
            var activeThemeId = owner.ResolvedActiveColorThemeIdOnUi;
            var gridCards = new NodeList(ThemePreviewChoices.Length);
            for (int i = 0; i < ThemePreviewChoices.Length; i++)
            {
                var choice = ThemePreviewChoices[i];
                var capturedId = choice.ThemeId;
                bool isSelected = string.Equals(activeThemeId, choice.ThemeId, StringComparison.OrdinalIgnoreCase);

                var previewMock = new Div
                {
                    Class = isSelected ? "wb-wt-theme-preview wb-wt-theme-preview-active" : "wb-wt-theme-preview",
                    Style = $"background:{choice.Bg};border-color:{(isSelected ? choice.Accent : "#3c3c3c")};",
                    Children =
                    [
                        new Div
                        {
                            Style = $"width:26%;height:100%;background:{choice.Sidebar};display:flex;flex-direction:column;gap:5px;padding:8px 6px;",
                            Children =
                            [
                                new Div { Style = $"height:4px;width:72%;border-radius:2px;background:{choice.Accent};opacity:0.9;" },
                                new Div { Style = "height:4px;width:54%;border-radius:2px;background:#7a7a7a;opacity:0.45;" },
                                new Div { Style = "height:4px;width:66%;border-radius:2px;background:#7a7a7a;opacity:0.35;" },
                            ],
                        },
                        new Div
                        {
                            Style = "flex:1;height:100%;display:flex;flex-direction:column;gap:6px;padding:10px;",
                            Children =
                            [
                                new Div { Style = $"height:5px;width:62%;border-radius:2px;background:{choice.LineA};" },
                                new Div { Style = $"height:5px;width:78%;border-radius:2px;background:{choice.LineB};" },
                                new Div { Style = $"height:5px;width:48%;border-radius:2px;background:{choice.Accent};" },
                                new Div { Style = "height:5px;width:70%;border-radius:2px;background:#808080;opacity:0.45;" },
                            ],
                        },
                    ],
                };

                var cardBtn = Workbench.ActionButton(
                    owner.L(choice.LabelKey),
                    "wb-wt-theme-card",
                    () => owner.ApplyColorThemeFromWalkthroughOnUi(capturedId),
                    previewMock,
                    new Text(owner.L(choice.LabelKey)) { Class = "wb-wt-theme-label" });
                cardBtn.Attributes["data-slot"] = "walkthrough-theme-card";
                cardBtn.Attributes["data-theme-id"] = choice.ThemeId;
                cardBtn.Attributes["data-selected"] = isSelected ? "true" : "false";
                gridCards.Add(cardBtn);
            }

            var moreThemesBtn = Workbench.ActionButton(
                owner.L("walkthrough.browseMoreThemes"),
                "wb-welcome-link",
                owner.OpenColorThemePickerOnUi,
                new Text(owner.L("walkthrough.browseMoreThemes")));
            moreThemesBtn.Style = "align-self:center;margin-top:4px;";
            moreThemesBtn.Attributes["data-slot"] = "walkthrough-more-themes";

            return new Div
            {
                Class = "wb-walkthrough-right",
                Children =
                [
                    new Div { Class = "wb-walkthrough-theme-grid", Children = gridCards },
                    moreThemesBtn,
                ],
            };
        }

        var iconDoc = ResolveWalkthroughIcon(wt.Id);
        var (completed, total, percent) = owner.GetWalkthroughProgressOnUi(wt.Id);
        var summaryCard = new Div
        {
            Class = "wb-walkthrough-visual-card",
            Children =
            [
                new Svg(iconDoc) { Style = $"width:44px;height:44px;color:{wt.IconColor};pointer-events:none;" },
                new Text(owner.L(wt.TitleKey)) { Class = "wb-walkthrough-visual-title" },
                new Text(owner.L(wt.SubtitleKey)) { Class = "wb-walkthrough-visual-desc" },
                new Text(string.Create(CultureInfo.InvariantCulture, $"{percent}% ({completed}/{total})"))
                {
                    Class = "wb-walkthrough-visual-stat",
                },
            ],
        };

        return new Div
        {
            Class = "wb-walkthrough-right",
            Children = [summaryCard],
        };
    }

    private static SvgDocument ResolveWalkthroughIcon(string walkthroughId) => walkthroughId switch
    {
        "welcome-card-settings" => ArcIcons.Settings,
        "welcome-card-keybindings" => ArcIcons.Keyboard,
        "welcome-card-openvsx" => ArcIcons.Package,
        "welcome-card-debug" => ArcIcons.Bug,
        _ => ArcIcons.BookOpen,
    };

    private static Node BuildStartLink(
        string slot,
        string ariaLabel,
        SvgDocument icon,
        string text,
        Action onClick)
    {
        var glyph = Workbench.Glyph(icon, 16);
        glyph.Style = "width:16px;height:16px;flex-shrink:0;pointer-events:none;color:#3794ff;";
        var btn = Workbench.ActionButton(ariaLabel, "wb-welcome-link", onClick, glyph, new Text(text));
        btn.Attributes["data-slot"] = slot;
        return btn;
    }

    private Node BuildRecentRow(RecentWorkspaceEntry entry)
    {
        var captured = entry;
        var kindIcon = entry.Kind == RecentEntryKind.Folder
            ? Workbench.Glyph(ArcIcons.Folder, 13)
            : Workbench.Glyph(ArcIcons.FileCode, 13);
        kindIcon.Style = entry.IsPinned
            ? "width:13px;height:13px;flex-shrink:0;pointer-events:none;color:#3794ff;"
            : "width:13px;height:13px;flex-shrink:0;pointer-events:none;color:#8c8c8c;";

        var openChildren = new NodeList
        {
            kindIcon,
            new Text(entry.DisplayName) { Class = "wb-welcome-recent-name" },
        };
        if (!string.IsNullOrWhiteSpace(entry.ParentDisplayPath))
        {
            openChildren.Add(new Text(entry.ParentDisplayPath) { Class = "wb-welcome-recent-path wb-truncate" });
        }

        var openBtn = Workbench.ActionButton(
            owner.L("welcome.openNamed", entry.DisplayName),
            "wb-welcome-recent-row",
            () => owner.OpenRecentEntryOnUi(captured),
            [.. openChildren]);
        openBtn.Style = "flex:1;min-width:0;width:auto;justify-content:flex-start;";

        var pinGlyph = Workbench.Glyph(PinIcon, 12);
        pinGlyph.Style = entry.IsPinned
            ? "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#3794ff;"
            : "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#7a7a7a;";
        var pinBtn = Workbench.ActionButton(
            entry.IsPinned ? owner.L("welcome.unpinNamed", entry.DisplayName) : owner.L("welcome.pinNamed", entry.DisplayName),
            "wb-tool",
            () => owner.TogglePinRecentWorkspaceOnUi(captured.Path),
            pinGlyph);
        pinBtn.Style = "width:20px;height:20px;flex-shrink:0;";
        pinBtn.Attributes["data-slot"] = "welcome-recent-pin";
        pinBtn.Attributes["data-path"] = entry.Path;
        pinBtn.Attributes["data-pinned"] = entry.IsPinned ? "true" : "false";

        var removeBtn = Workbench.ActionButton(
            owner.L("welcome.removeNamed", entry.DisplayName),
            "wb-tool",
            () => owner.RemoveRecentWorkspaceOnUi(captured.Path),
            Workbench.Glyph(ArcIcons.X, 12));
        removeBtn.Style = "width:20px;height:20px;flex-shrink:0;";
        removeBtn.Attributes["data-slot"] = "welcome-recent-remove";
        removeBtn.Attributes["data-path"] = entry.Path;

        var row = new Div
        {
            Key = $"recent-entry:{entry.Path}",
            Style = "display:flex;flex-direction:row;align-items:center;gap:2px;min-width:0;width:100%;",
            Children = [openBtn, pinBtn, removeBtn],
        };
        row.Attributes["data-slot"] = "welcome-recent-item";
        row.Attributes["data-path"] = entry.Path;
        row.Attributes["data-pinned"] = entry.IsPinned ? "true" : "false";
        row.Attributes["data-kind"] = entry.Kind.ToString().ToLowerInvariant();
        return row;
    }

    private Node BuildWalkthroughCard(WalkthroughDefinition wt)
    {
        var (completed, total, progressPercent) = owner.GetWalkthroughProgressOnUi(wt.Id);
        bool allDone = total > 0 && completed >= total;
        var title = owner.L(wt.TitleKey);
        var subtitle = owner.L(wt.SubtitleKey);
        var badge = wt.BadgeKey is not null ? owner.L(wt.BadgeKey) : null;
        var icon = ResolveWalkthroughIcon(wt.Id);
        var capturedId = wt.Id;

        var iconWrap = new Div
        {
            Class = "wb-welcome-card-icon",
            Children = [new Svg(icon) { Style = $"width:16px;height:16px;flex-shrink:0;pointer-events:none;color:{wt.IconColor};" }],
        };

        var titleChildren = new NodeList(3)
        {
            new Text(title) { Class = "wb-welcome-card-title wb-truncate" },
        };
        if (allDone)
        {
            titleChildren.Add(new Div
            {
                Class = "wb-welcome-card-badge wb-welcome-card-badge-done",
                Children = [new Text(owner.L("walkthrough.completedBadge"))],
            });
        }
        else if (!string.IsNullOrEmpty(badge))
        {
            titleChildren.Add(new Div
            {
                Class = "wb-welcome-card-badge",
                Children = [new Text(badge)],
            });
        }

        var body = new Div
        {
            Class = "wb-welcome-card-body",
            Children =
            [
                new Div { Class = "wb-welcome-card-head", Children = titleChildren },
                new Text(subtitle) { Class = "wb-welcome-card-desc wb-truncate" },
            ],
        };

        var progressFill = new Div
        {
            Class = "wb-welcome-card-progress-fill",
            Style = $"width:{Math.Clamp(progressPercent, 0, 100)}%;",
        };
        var progressTrack = new Div
        {
            Class = "wb-welcome-card-progress",
            Children = [progressFill],
        };

        var mainBtn = Workbench.ActionButton(
            title,
            "wb-welcome-card",
            () => owner.HandleWalkthroughCardClickOnUi(capturedId),
            new Div { Class = "wb-welcome-card-content", Children = [iconWrap, body] },
            progressTrack);
        mainBtn.Attributes["data-slot"] = "welcome-walkthrough-card";
        mainBtn.Attributes["data-card-id"] = wt.Id;
        mainBtn.Attributes["data-progress-percent"] = progressPercent.ToString(CultureInfo.InvariantCulture);
        mainBtn.Attributes["data-completed-steps"] = completed.ToString(CultureInfo.InvariantCulture);
        mainBtn.Attributes["data-total-steps"] = total.ToString(CultureInfo.InvariantCulture);

        var configureBtn = Workbench.ActionButton(
            owner.L("walkthrough.configureCard", title),
            "wb-tool wb-welcome-card-action",
            () => owner.OpenWalkthroughDetailOnUi(capturedId),
            Workbench.Glyph(ArcIcons.SlidersHorizontal, 12));
        configureBtn.Attributes["data-slot"] = "welcome-card-configure";
        configureBtn.Attributes["data-card-id"] = wt.Id;
        configureBtn.Attributes["title"] = owner.L("walkthrough.configureCard", title);

        var markDoneBtn = Workbench.ActionButton(
            allDone ? owner.L("walkthrough.resetProgress") : owner.L("walkthrough.markAllDone"),
            allDone ? "wb-tool wb-welcome-card-action wb-welcome-card-action-done" : "wb-tool wb-welcome-card-action",
            () => owner.MarkWalkthroughAllCompletedOnUi(capturedId, !allDone),
            Workbench.Glyph(ArcIcons.CheckCheck, 12));
        markDoneBtn.Attributes["data-slot"] = "welcome-card-mark-done";
        markDoneBtn.Attributes["data-card-id"] = wt.Id;
        markDoneBtn.Attributes["data-done"] = allDone ? "true" : "false";
        markDoneBtn.Attributes["title"] = allDone ? owner.L("walkthrough.resetProgress") : owner.L("walkthrough.markAllDone");

        var actionsOverlay = new Div
        {
            Class = "wb-welcome-card-actions",
            Children = [configureBtn, markDoneBtn],
        };

        var wrap = new Div
        {
            Key = $"welcome-card-wrap:{wt.Id}",
            Class = "wb-welcome-card-wrap",
            Children = [mainBtn, actionsOverlay],
        };
        return wrap;
    }
}
