using AwA.Arc;
using AwA.Code.Core.Foundation;
using AwAUI.Svg;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code 1.150.0 Dark Modern Welcome view rendered inside an empty editor group when no tabs are open.
/// Provides Start links, persisted Recent Workspaces (<c>recent-workspaces.json</c>) with pin/remove controls
/// and a recent-workspace picker, plus interactive walkthrough cards.
/// </summary>
internal sealed class WelcomeView(Workbench owner) : Component
{
    private static class PinIconHolder
    {
        internal static readonly SvgDocument Value = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" " +
            "fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.75\" stroke-linecap=\"round\" stroke-linejoin=\"round\">" +
            "<path d=\"M12 17v5\"/><path d=\"M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z\"/></svg>");
    }

    private static SvgDocument PinIcon => PinIconHolder.Value;

    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is WelcomeView w && ReferenceEquals(owner, w.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((WelcomeView)other).owner;

    protected override Node Build()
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

        var rightCol = new Div
        {
            Class = "wb-welcome-col wb-welcome-right",
            Children =
            [
                new Text(owner.L("welcome.walkthroughs")) { Class = "wb-welcome-section-title" },
                BuildWalkthroughCard(
                    slot: "welcome-card-settings",
                    icon: ArcIcons.Settings,
                    iconColor: "#3794ff",
                    title: owner.L("welcome.settingsCard"),
                    subtitle: owner.L("welcome.settingsDetail"),
                    badge: null,
                    progressPercent: 40,
                    onClick: owner.OpenSettingsOnUi),
                BuildWalkthroughCard(
                    slot: "welcome-card-keybindings",
                    icon: ArcIcons.Keyboard,
                    iconColor: "#4fc1ff",
                    title: owner.L("welcome.keybindingsCard"),
                    subtitle: owner.L("welcome.keybindingsDetail"),
                    badge: owner.L("welcome.new"),
                    progressPercent: 100,
                    onClick: () => owner.OpenKeybindingsEditorTabOnUi()),
                BuildWalkthroughCard(
                    slot: "welcome-card-openvsx",
                    icon: ArcIcons.Package,
                    iconColor: "#cca700",
                    title: owner.L("welcome.extensionsCard"),
                    subtitle: owner.L("welcome.extensionsDetail"),
                    badge: owner.L("welcome.updated"),
                    progressPercent: 55,
                    onClick: owner.ShowExtensionsSidebarFromCommandOnUi),
                BuildWalkthroughCard(
                    slot: "welcome-card-debug",
                    icon: ArcIcons.Bug,
                    iconColor: "#89d185",
                    title: owner.L("welcome.debugCard"),
                    subtitle: owner.L("welcome.debugDetail"),
                    badge: owner.L("welcome.ready"),
                    progressPercent: 75,
                    onClick: owner.OpenDebugSidebarFromCommandOnUi),
            ],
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

    private static Node BuildWalkthroughCard(
        string slot,
        SvgDocument icon,
        string iconColor,
        string title,
        string subtitle,
        string? badge,
        int progressPercent,
        Action onClick)
    {
        var iconWrap = new Div
        {
            Class = "wb-welcome-card-icon",
            Children = [new Svg(icon) { Style = $"width:16px;height:16px;flex-shrink:0;pointer-events:none;color:{iconColor};" }],
        };

        var titleChildren = new NodeList
        {
            new Text(title) { Class = "wb-welcome-card-title wb-truncate" },
        };
        if (!string.IsNullOrEmpty(badge))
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

        var btn = Workbench.ActionButton(
            title,
            "wb-welcome-card",
            onClick,
            new Div { Class = "wb-welcome-card-content", Children = [iconWrap, body] },
            progressTrack);
        btn.Attributes["data-slot"] = "welcome-walkthrough-card";
        btn.Attributes["data-card-id"] = slot;
        return btn;
    }
}
