using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AwA.Arc;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Markdown;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Official VS Code-aligned Extension Detail Editor Tab (<c>扩展: Name</c>):
/// 120px hero icon + title + verified publisher + downloads + 5-star rating + action toolbar,
/// sub-tabs (<c>细节</c>, <c>功能</c>, <c>更改日志</c>), native Markdown README rendering,
/// and right-hand metadata rail (<c>安装</c>, <c>市场</c>, <c>类别</c>, <c>可用版本</c>, <c>资源</c>).
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
internal static partial class ExtensionDetailEditorView
{
    private const int MaxDisplayedVersionChips = 8;

    [GeneratedRegex(@"<!--[\s\S]*?-->", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<a\s+[^>]*href=[""']([^""']+)[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlAnchorRegex();

    [GeneratedRegex(@"<img\s+[^>]*alt=[""']([^""']*)[""'][^>]*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlImgAltRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"</?(?:table|thead|tbody|tr|td|th|div|p|section|center|span|picture|source|figure|figcaption|details|summary|h[1-6]|ul|ol|li|strong|b|em|i|code|pre|sub|sup|img|hr|font)[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    internal static Node BuildTabHost(Workbench owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        var targetId = owner.ExtensionDetailExtensionIdState.Value ?? string.Empty;
        var summary = owner.ExtensionDetailSummaryState.Value;
        var detail = owner.OpenVsxSelectedDetailState.Value;
        if (detail is not null && !string.Equals(detail.ExtensionId, targetId, StringComparison.OrdinalIgnoreCase))
            detail = null;

        var officialEntry = owner.OfficialExtensionSelectedEntryState.Value;
        if (officialEntry is not null && !string.Equals(officialEntry.Id, targetId, StringComparison.OrdinalIgnoreCase))
            officialEntry = null;
        officialEntry ??= !string.IsNullOrWhiteSpace(targetId)
            ? owner.OfficialExtensionCatalogState.Value.FindById(targetId)
            : null;

        var readme = detail is not null
            ? owner.OpenVsxSelectedReadmeState.Value
            : owner.OfficialExtensionSelectedReadmeState.Value;
        var remoteChangelog = detail is not null ? owner.OpenVsxSelectedChangelogState.Value : null;
        var detailLoading = owner.OpenVsxDetailLoadingState.Value || owner.OfficialExtensionDetailLoadingState.Value;
        var subTab = owner.ExtensionDetailSubTabState.Value;
        var catalog = owner.ExtensionCatalogState.Value;
        var installed = !string.IsNullOrWhiteSpace(targetId) ? catalog.FindExtension(targetId) : null;
        var installingMap = owner.OpenVsxInstallingStatusState.Value;
        var updatesMap = owner.OpenVsxAvailableUpdatesState.Value;
        var updateCandidates = owner.ExtensionUpdateCandidatesState.Value;

        string displayName = installed?.DisplayName
            ?? officialEntry?.DisplayName
            ?? detail?.DisplayName
            ?? summary?.DisplayName
            ?? installed?.Name
            ?? (string.IsNullOrWhiteSpace(targetId) ? owner.L("extensionDetail.detailsFallback") : targetId);

        // ---- 1. Editor Tab Strip (code tabs + active "扩展: <Name>" tab) ----
        var tabStrip = BuildTabStrip(owner, displayName, targetId);

        // ---- 2. Main Extension Detail Page ----
        var page = BuildDetailPage(
            owner,
            targetId,
            displayName,
            summary,
            detail,
            officialEntry,
            installed,
            readme,
            remoteChangelog,
            detailLoading,
            subTab,
            installingMap,
            updatesMap,
            updateCandidates);

        var host = new Div
        {
            Key = "extension-detail-tab-host",
            Class = "wb-editor-stage wb-ext-detail-tab-host",
            Children = [tabStrip, page],
        };
        host.Attributes["data-slot"] = "extension-detail-tab-host";
        host.Attributes["data-extension-id"] = targetId;
        return host;
    }

    private static Node BuildTabStrip(Workbench owner, string displayName, string extensionId)
    {
        var tabItems = new NodeList();
        var openTabs = owner.OpenEditorTabsSnapshotForSpecialTabHost();
        for (int i = 0; i < openTabs.Length; i++)
        {
            var openTab = openTabs[i];
            var name = openTab.Document.Name;
            var btn = Workbench.ActionButton(
                name,
                "wb-tab-name",
                () => owner.ActivateCodeTabFromExtensionDetailOnUi(openTab),
                Workbench.FileIcon(name),
                new Text(name) { Class = "wb-truncate" });
            tabItems.Add(new Div
            {
                Key = $"ext-detail-host-code-tab:{openTab.EditorId}",
                Class = "wb-tab",
                Children = [btn],
            });
        }

        var tabTitle = owner.L("extensionDetail.title", displayName);
        var tabLabel = Workbench.ActionButton(
            tabTitle,
            "wb-tab-name",
            () => { },
            new Svg(ExtensionVisualAssets.DefaultExtensionIcon) { Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:#cccccc;" },
            new Text(tabTitle) { Class = "wb-truncate" });

        var closeBtn = Workbench.ActionButton(
            owner.L("extensionDetail.closeTab"),
            "wb-close",
            owner.CloseExtensionDetailTabOnUi,
            Workbench.Glyph(ArcIcons.X, 14));
        closeBtn.Attributes["data-slot"] = "extension-detail-tab-close";

        var extTab = new Div
        {
            Key = $"extension-detail-tab:{extensionId}",
            Class = "wb-tab wb-active",
            Children = [tabLabel, closeBtn],
        };
        extTab.Attributes["data-slot"] = "extension-detail-tab";
        tabItems.Add(extTab);

        var strip = new Div
        {
            Class = "wb-strip",
            Children = [new Div { Class = "wb-tabs", Children = tabItems }],
        };
        strip.Attributes["data-slot"] = "extension-detail-tab-strip";
        return strip;
    }

    private static Node BuildDetailPage(
        Workbench owner,
        string targetId,
        string displayName,
        OpenVsxExtensionSummary? summary,
        OpenVsxExtensionDetail? detail,
        OfficialExtensionCatalogEntry? officialEntry,
        InstalledExtensionDescriptor? installed,
        string? remoteReadme,
        string? remoteChangelog,
        bool detailLoading,
        ExtensionDetailSubTab activeSubTab,
        IReadOnlyDictionary<string, string> installingMap,
        IReadOnlyDictionary<string, OpenVsxExtensionSummary> updatesMap,
        IReadOnlyDictionary<string, ExtensionUpdateCandidate> updateCandidates)
    {
        var localMeta = installed is not null ? ExtensionVisualAssets.GetOrLoadLocalMetadata(installed) : null;
        string? iconUrl = detail?.IconUrl ?? summary?.IconUrl;
        var cachedIcon = officialEntry is not null && string.IsNullOrWhiteSpace(iconUrl)
            ? owner.ResolveOfficialExtensionIconOnUi(officialEntry, installed)
            : owner.ResolveMarketplaceIconOnUi(iconUrl, installed);

        string publisher = detail?.NamespaceDisplayName
            ?? detail?.Namespace
            ?? summary?.Namespace
            ?? officialEntry?.Publisher
            ?? installed?.Publisher
            ?? string.Empty;
        string ns = detail?.Namespace ?? summary?.Namespace ?? officialEntry?.Publisher ?? installed?.Publisher ?? string.Empty;
        string name = detail?.Name ?? summary?.Name ?? officialEntry?.Name ?? installed?.Name ?? string.Empty;
        string version = installed?.Version ?? officialEntry?.Version ?? detail?.Version ?? summary?.Version ?? string.Empty;
        string description = installed?.Manifest.Description ?? officialEntry?.Description ?? detail?.Description ?? summary?.Description ?? string.Empty;
        bool verified = detail?.Verified ?? summary?.Verified ?? (officialEntry is not null);
        bool preRelease = detail?.PreRelease ?? summary?.PreRelease ?? false;
        bool deprecated = detail?.Deprecated ?? summary?.Deprecated ?? false;
        long downloadCount = detail?.DownloadCount ?? summary?.DownloadCount ?? 0;
        double? rating = detail?.AverageRating ?? summary?.AverageRating;
        int? reviewCount = detail?.ReviewCount;
        bool isTrusted = installed is not null && owner.IsInstalledExtensionReady(installed);
        installingMap.TryGetValue(targetId, out var installingStatus);
        updatesMap.TryGetValue(targetId, out var openVsxUpdate);
        updateCandidates.TryGetValue(targetId, out var unifiedUpdate);

        // ---- Hero Header ----
        var hero = BuildHeroHeader(
            owner,
            targetId,
            ns,
            name,
            displayName,
            publisher,
            version,
            description,
            verified,
            preRelease,
            deprecated,
            downloadCount,
            rating,
            reviewCount,
            cachedIcon,
            installed,
            summary,
            officialEntry,
            isTrusted,
            installingStatus,
            detail,
            openVsxUpdate,
            unifiedUpdate,
            activeSubTab);

        // ---- Left Content Column (Details / Features / Changelog) ----
        var mainContent = activeSubTab switch
        {
            ExtensionDetailSubTab.Features => BuildFeaturesTab(owner, installed, detail, localMeta),
            ExtensionDetailSubTab.Changelog => BuildChangelogTab(owner, ns, name, detail, remoteChangelog ?? localMeta?.ChangelogMarkdown, detailLoading),
            _ => BuildDetailsTab(owner, remoteReadme ?? localMeta?.ReadmeMarkdown, description, detailLoading, installed),
        };

        // ---- Right Metadata Rail ----
        var rightRail = BuildMetadataSidebar(
            owner,
            targetId,
            ns,
            name,
            version,
            installed,
            isTrusted,
            detail,
            summary,
            officialEntry,
            localMeta);

        var bodyRow = new Div
        {
            Class = "wb-ext-detail-body",
            Children = [mainContent, rightRail],
        };

        var root = new Div
        {
            Class = "wb-ext-detail-page",
            Children = [hero, bodyRow],
        };
        root.Attributes["data-slot"] = "openvsx-detail-panel";
        root.Attributes["data-extension-id"] = targetId;
        return root;
    }

    private static Node BuildHeroHeader(
        Workbench owner,
        string targetId,
        string ns,
        string name,
        string displayName,
        string publisher,
        string version,
        string description,
        bool verified,
        bool preRelease,
        bool deprecated,
        long downloadCount,
        double? rating,
        int? reviewCount,
        CachedExtensionIcon? cachedIcon,
        InstalledExtensionDescriptor? installed,
        OpenVsxExtensionSummary? summary,
        OfficialExtensionCatalogEntry? officialEntry,
        bool isTrusted,
        string? installingStatus,
        OpenVsxExtensionDetail? detail,
        OpenVsxExtensionSummary? openVsxUpdate,
        ExtensionUpdateCandidate? unifiedUpdate,
        ExtensionDetailSubTab activeSubTab)
    {
        var iconNode = ExtensionVisualAssets.BuildIconNode(cachedIcon, 112, "wb-ext-detail-hero-icon");

        // Title line: DisplayName + version + badges
        var titleChildren = new NodeList
        {
            new Text(displayName) { Class = "wb-ext-detail-title" },
        };
        if (!string.IsNullOrWhiteSpace(version))
            titleChildren.Add(new Text($"v{version}") { Class = "wb-ext-detail-ver-pill" });
        if (preRelease)
            titleChildren.Add(new Text(owner.L("extensionDetail.prerelease")) { Class = "wb-ext-badge wb-ext-badge-warn" });
        if (deprecated)
            titleChildren.Add(new Text(owner.L("extensionDetail.deprecated")) { Class = "wb-ext-badge wb-ext-badge-err" });

        // Meta line: Publisher + Verified + | + Downloads + | + 5 Stars
        var metaChildren = new NodeList();
        if (!string.IsNullOrWhiteSpace(publisher))
        {
            var pubRow = new NodeList
            {
                new Text(publisher) { Class = "wb-ext-detail-publisher" },
            };
            if (verified)
            {
                pubRow.Add(new Svg(ExtensionVisualAssets.VerifiedBadgeIcon)
                {
                    Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;",
                });
            }
            metaChildren.Add(new Div { Class = "wb-ext-detail-meta-group", Children = pubRow });
        }

        if (downloadCount > 0)
        {
            if (metaChildren.Count > 0)
                metaChildren.Add(new Div { Class = "wb-ext-detail-meta-sep" });

            metaChildren.Add(new Div
            {
                Class = "wb-ext-detail-meta-group",
                Children =
                [
                    new Svg(ExtensionVisualAssets.CloudDownloadIcon) { Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:#cccccc;" },
                    new Text(downloadCount.ToString("N0", CultureInfo.InvariantCulture)) { Class = "wb-ext-detail-meta-text" },
                ],
            });
        }

        if (rating is > 0)
        {
            if (metaChildren.Count > 0)
                metaChildren.Add(new Div { Class = "wb-ext-detail-meta-sep" });

            int filledStars = Math.Clamp((int)Math.Round(rating.Value, MidpointRounding.AwayFromZero), 0, 5);
            var starRow = new NodeList();
            for (int s = 1; s <= 5; s++)
            {
                bool filled = s <= filledStars;
                starRow.Add(new Svg(filled ? ExtensionVisualAssets.StarFilledIcon : ExtensionVisualAssets.StarOutlineIcon)
                {
                    Style = filled
                        ? "width:13px;height:13px;flex-shrink:0;pointer-events:none;color:#e89b3c;"
                        : "width:13px;height:13px;flex-shrink:0;pointer-events:none;color:#8c8c8c;",
                });
            }

            var ratingLabel = reviewCount is > 0
                ? $"({reviewCount.Value.ToString("N0", CultureInfo.InvariantCulture)})"
                : rating.Value.ToString("0.0", CultureInfo.InvariantCulture);
            starRow.Add(new Text(ratingLabel) { Class = "wb-ext-detail-meta-text", Style = "margin-left:3px;" });
            metaChildren.Add(new Div { Class = "wb-ext-detail-meta-group", Children = starRow });
        }

        // Action buttons bar
        bool languagePackOffer = installed?.IsLanguagePack == true || summary?.AdvertisesWorkbenchLanguagePack == true ||
            detail?.AdvertisesWorkbenchLanguagePack == true;
        bool languagePackConflict = languagePackOffer && installed is { IsLanguagePack: false };

        var actionButtons = new NodeList();
        bool isInstalling = !string.IsNullOrWhiteSpace(installingStatus);

        if (isInstalling)
        {
            var progressBtn = new Button
            {
                Class = "wb-button wb-ext-detail-btn wb-ext-detail-btn-primary wb-ext-detail-btn-busy",
                Disabled = true,
                Children = [new Text(installingStatus!)],
            };
            progressBtn.Attributes["type"] = "button";
            actionButtons.Add(progressBtn);
        }
        // Never offer execution trust from a listing that the publisher advertises as data-only.
        else if (installed is not null && !languagePackConflict)
        {
            if (!installed.IsEnabled || !isTrusted)
            {
                var capturedExt = installed;
                var trustBtn = Workbench.ActionButton(
                    installed.IsLanguagePack ? owner.L("languagePack.enableNamed", installed.ExtensionId) : owner.L("extensions.trustEnableNamed", installed.ExtensionId),
                    "wb-ext-detail-btn wb-ext-detail-btn-primary",
                    () => owner.RequestEnableInstalledExtensionOnUi(capturedExt),
                    new Text(installed.IsLanguagePack ? owner.L("languagePack.enable") : installed.IsEnabled ? owner.L("extensionDetail.trustEnable") : owner.L("extensions.enable")));
                trustBtn.Attributes["data-slot"] = installed.IsLanguagePack ? "enable-language-pack" : "ext-detail-action-trust";
                actionButtons.Add(trustBtn);
            }
            else
            {
                var capturedId = installed.ExtensionId;
                var disableBtn = Workbench.ActionButton(
                    owner.L("extensions.disableNamed", capturedId),
                    "wb-ext-detail-btn",
                    () => owner.TriggerDisableInstalledExtensionFromUi(capturedId),
                    new Text(owner.L("extensionDetail.disable")));
                disableBtn.Attributes["data-slot"] = "ext-detail-action-disable";
                actionButtons.Add(disableBtn);
            }

            if (unifiedUpdate is not null)
            {
                var updId = unifiedUpdate.ExtensionId;
                var updBtn = Workbench.ActionButton(
                    owner.L("extensionDetail.updateTo", unifiedUpdate.AvailableVersion),
                    "wb-ext-detail-btn wb-ext-detail-btn-primary",
                    () => owner.TriggerUpdateSingleExtensionFromUi(updId),
                    new Text(owner.L("extensionDetail.updateTo", unifiedUpdate.AvailableVersion)));
                updBtn.Attributes["data-slot"] = "ext-detail-action-update";
                actionButtons.Add(updBtn);
            }
            else if (openVsxUpdate is not null)
            {
                var capturedNs = ns;
                var capturedName = name;
                var targetVer = openVsxUpdate.Version;
                var updBtn = Workbench.ActionButton(
                    owner.L("extensionDetail.updateTo", targetVer),
                    "wb-ext-detail-btn wb-ext-detail-btn-primary",
                    () => owner.TriggerInstallFromOpenVsxUi(capturedNs, capturedName, targetVer),
                    new Text(owner.L("extensionDetail.updateTo", targetVer)));
                updBtn.Attributes["data-slot"] = "ext-detail-action-update";
                actionButtons.Add(updBtn);
            }
            else if (officialEntry is { CanInstall: true } && OpenVsxRegistryClient.IsNewerVersion(officialEntry.Version, installed.Version))
            {
                var capturedOfficial = officialEntry;
                var updBtn = Workbench.ActionButton(
                    owner.L("extensionDetail.updateTo", capturedOfficial.Version),
                    "wb-ext-detail-btn wb-ext-detail-btn-primary",
                    () => owner.TriggerInstallOfficialExtensionFromUi(capturedOfficial),
                    new Text(owner.L("extensionDetail.updateTo", capturedOfficial.Version)));
                updBtn.Attributes["data-slot"] = "ext-detail-action-update";
                actionButtons.Add(updBtn);
            }

            {
                var capturedId = installed.ExtensionId;
                var uninstallBtn = Workbench.ActionButton(
                    owner.L("extensions.uninstallNamed", capturedId),
                    "wb-ext-detail-btn",
                    () => owner.TriggerUninstallInstalledExtensionFromUi(capturedId),
                    new Text(owner.L("extensionDetail.uninstall")));
                uninstallBtn.Attributes["data-slot"] = "ext-detail-action-uninstall";
                actionButtons.Add(uninstallBtn);
            }

            if (installed.RollbackTarget is { } rb)
            {
                var capturedId = installed.ExtensionId;
                var rbBtn = Workbench.ActionButton(
                    owner.L("extensionDetail.rollbackTo", rb.Version),
                    "wb-ext-detail-btn",
                    () => owner.TriggerRollbackInstalledExtensionFromUi(capturedId),
                    new Text(owner.L("extensionDetail.rollbackTo", rb.Version)));
                actionButtons.Add(rbBtn);
            }

            var settingsGear = Workbench.ActionButton(
                owner.L("extensionDetail.openSettings"),
                "wb-tool wb-ext-detail-gear",
                owner.OpenSettingsOnUi,
                Workbench.Glyph(ArcIcons.Settings, 14));
            actionButtons.Add(settingsGear);
        }
        else if (installed is null && officialEntry is { CanInstall: true } && detail is null && summary is null)
        {
            var capturedOfficial = officialEntry;
            var installBtn = Workbench.ActionButton(
                owner.L("extensions.installNamed", targetId),
                "wb-ext-detail-btn wb-ext-detail-btn-primary",
                () => owner.TriggerInstallOfficialExtensionFromUi(capturedOfficial),
                new Text(owner.L("extensionDetail.installShort")));
            installBtn.Attributes["data-slot"] = "ext-detail-action-install";
            actionButtons.Add(installBtn);
        }
        else if (installed is null && !string.IsNullOrWhiteSpace(ns) && !string.IsNullOrWhiteSpace(name))
        {
            var capturedNs = ns;
            var capturedName = name;
            var capturedVer = languagePackOffer && summary?.AdvertisesWorkbenchLanguagePack == true
                ? summary.Version : detail?.Version ?? summary?.Version;
            var installBtn = Workbench.ActionButton(
                languagePackOffer ? owner.L("languagePack.marketplaceInstallNamed", targetId) : owner.L("extensions.installNamed", targetId),
                "wb-ext-detail-btn wb-ext-detail-btn-primary",
                () => owner.TriggerInstallFromOpenVsxUi(capturedNs, capturedName, capturedVer, languagePackOffer),
                new Text(languagePackOffer ? owner.L("languagePack.marketplaceInstall") : owner.L("extensionDetail.installShort")));
            installBtn.Attributes["data-slot"] = "ext-detail-action-install";
            actionButtons.Add(installBtn);
        }

        // Info column
        var infoChildren = new NodeList
        {
            new Div { Class = "wb-ext-detail-title-row", Children = titleChildren },
        };
        if (metaChildren.Count > 0)
            infoChildren.Add(new Div { Class = "wb-ext-detail-meta-row", Children = metaChildren });
        if (!string.IsNullOrWhiteSpace(description))
            infoChildren.Add(new Text(description) { Class = "wb-ext-detail-desc" });
        if (languagePackOffer)
        {
            var note = new Text(languagePackConflict ? owner.L("languagePack.marketplaceConflict") : installed?.Manifest.LanguagePack is { } pack
                ? owner.L("languagePack.dataOnly", pack.Locale) : owner.L("languagePack.marketplacePending")) { Class = "wb-ext-detail-desc" };
            note.Attributes["data-slot"] = "ext-detail-language-pack-note";
            infoChildren.Add(note);
        }
        if (actionButtons.Count > 0)
            infoChildren.Add(new Div { Class = "wb-ext-detail-actions", Children = actionButtons });

        var heroTop = new Div
        {
            Class = "wb-ext-detail-hero-top",
            Children =
            [
                iconNode,
                new Div { Class = "wb-ext-detail-hero-info", Children = infoChildren },
            ],
        };

        // Sub-tabs row: 细节 | 功能 | 更改日志
        var subTabs = new Div
        {
            Class = "wb-ext-detail-tabs",
            Children =
            [
                BuildSubTabButton(owner, "details", ExtensionDetailSubTab.Details, activeSubTab, "ext-detail-tab-details"),
                BuildSubTabButton(owner, "features", ExtensionDetailSubTab.Features, activeSubTab, "ext-detail-tab-features"),
                BuildSubTabButton(owner, "changelog", ExtensionDetailSubTab.Changelog, activeSubTab, "ext-detail-tab-changelog"),
            ],
        };

        return new Div
        {
            Class = "wb-ext-detail-hero",
            Children = [heroTop, subTabs],
        };
    }

    private static Node BuildSubTabButton(
        Workbench owner,
        string label,
        ExtensionDetailSubTab target,
        ExtensionDetailSubTab current,
        string slot)
    {
        bool active = target == current;
        var btn = Workbench.ActionButton(
            label,
            active ? "wb-ext-detail-subtab wb-ext-detail-subtab-active" : "wb-ext-detail-subtab",
            () => owner.SetExtensionDetailSubTabOnUi(target),
            new Text(label));
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["aria-selected"] = active ? "true" : "false";
        return btn;
    }

    private static Node BuildDetailsTab(
        Workbench owner,
        string? markdown,
        string fallbackDescription,
        bool loading,
        InstalledExtensionDescriptor? installed)
    {
        var children = new NodeList();

        if (installed is not null && installed.AvailabilityReasons.Count > 0)
        {
            var reasonLines = new NodeList();
            foreach (var r in installed.AvailabilityReasons)
            {
                if (r.Code == ExtensionAvailabilityReasonCode.DisabledByProfile && !installed.IsEnabled)
                    continue;
                reasonLines.Add(new Text($"• {r.Message}") { Class = "wb-ext-detail-alert-text" });
            }
            if (reasonLines.Count > 0)
            {
                children.Add(new Div
                {
                    Class = "wb-ext-detail-alert",
                    Children = reasonLines,
                });
            }
        }

        if (loading && string.IsNullOrWhiteSpace(markdown))
        {
            children.Add(BuildLoadingIndicator(owner.L("extensionDetail.loadingReadme"), "ext-detail-loading-readme"));
        }
        else if (!string.IsNullOrWhiteSpace(markdown))
        {
            RenderMarkdownInto(children, markdown!);
        }
        else if (!string.IsNullOrWhiteSpace(fallbackDescription))
        {
            children.Add(new Text(fallbackDescription) { Class = "wb-ext-md-p" });
        }
        else
        {
            children.Add(new Text(owner.L("extensionDetail.noReadme")) { Class = "wb-ext-detail-muted" });
        }

        var container = new Div
        {
            Class = "wb-ext-detail-main",
            Children = children,
        };
        container.Attributes["data-slot"] = "openvsx-detail-readme";
        return container;
    }

    private static Node BuildFeaturesTab(
        Workbench owner,
        InstalledExtensionDescriptor? installed,
        OpenVsxExtensionDetail? detail,
        LocalExtensionPackageMetadata? localMeta)
    {
        var children = new NodeList();

        if (installed is not null)
        {
            var m = installed.Manifest;
            children.Add(new Text(owner.L("extensionDetail.features")) { Class = "wb-ext-md-h2" });

            AddContributionCountRow(children, owner.L("extensionDetail.commands"), m.Commands.Count);
            AddContributionCountRow(children, owner.L("extensionDetail.keybindings"), m.Keybindings.Count);
            AddContributionCountRow(children, owner.L("extensionDetail.menus"), m.Menus.Count);
            AddContributionCountRow(children, owner.L("extensionDetail.views"), m.Views.Count);
            AddContributionCountRow(children, owner.L("extensionDetail.viewContainers"), m.ViewContainers.Count);
            AddContributionCountRow(children, owner.L("extensionDetail.languageServers"), m.LanguageServers.Count);
            AddContributionCountRow(children, owner.L("extensionDetail.activationEvents"), m.ActivationEvents.Count);
            if (m.ContributedSections.Count > 0)
                AddContributionTextRow(children, owner.L("extensionDetail.contributedSections"), string.Join(", ", m.ContributedSections));

            if (m.Commands.Count > 0)
            {
                children.Add(new Text(owner.L("extensionDetail.commandList")) { Class = "wb-ext-md-h3" });
                int limit = Math.Min(m.Commands.Count, 40);
                for (int i = 0; i < limit; i++)
                {
                    var cmd = m.Commands[i];
                    children.Add(new Div
                    {
                        Class = "wb-ext-feature-row",
                        Children =
                        [
                            new Text(cmd.CommandId) { Class = "wb-ext-feature-code" },
                            new Text(cmd.QualifiedTitle) { Class = "wb-ext-feature-desc" },
                        ],
                    });
                }
            }

            if (m.Keybindings.Count > 0)
            {
                children.Add(new Text(owner.L("extensionDetail.keybindingList")) { Class = "wb-ext-md-h3" });
                int limit = Math.Min(m.Keybindings.Count, 30);
                for (int i = 0; i < limit; i++)
                {
                    var kb = m.Keybindings[i];
                    children.Add(new Div
                    {
                        Class = "wb-ext-feature-row",
                        Children =
                        [
                            new Text(kb.CommandId) { Class = "wb-ext-feature-code" },
                            new Text(kb.GetKeyForPlatform() ?? string.Empty) { Class = "wb-ext-feature-desc" },
                        ],
                    });
                }
            }

            if (m.Views.Count > 0)
            {
                children.Add(new Text(owner.L("extensionDetail.viewList")) { Class = "wb-ext-md-h3" });
                int limit = Math.Min(m.Views.Count, 30);
                for (int i = 0; i < limit; i++)
                {
                    var v = m.Views[i];
                    children.Add(new Div
                    {
                        Class = "wb-ext-feature-row",
                        Children =
                        [
                            new Text(v.Id) { Class = "wb-ext-feature-code" },
                            new Text(v.Name) { Class = "wb-ext-feature-desc" },
                        ],
                    });
                }
            }
        }
        else if (detail is not null)
        {
            children.Add(new Text(owner.L("extensionDetail.capabilities")) { Class = "wb-ext-md-h2" });
            AddContributionTextRow(children, owner.L("extensionDetail.engineRequirement"), string.IsNullOrWhiteSpace(detail.EnginesVscode) ? owner.L("extensionDetail.generic") : $"vscode {detail.EnginesVscode}");
            AddContributionTextRow(children, owner.L("extensionDetail.targetPlatform"), detail.TargetPlatform);
            if (detail.Dependencies.Count > 0)
                AddContributionTextRow(children, owner.L("extensionDetail.dependencies"), string.Join(", ", detail.Dependencies));
            if (detail.BundledExtensions.Count > 0)
                AddContributionTextRow(children, owner.L("extensionDetail.bundledExtensions"), string.Join(", ", detail.BundledExtensions));
            children.Add(new Text(owner.L("extensionDetail.installToView")) { Class = "wb-ext-detail-muted" });
        }
        else
        {
            _ = localMeta;
            children.Add(new Text(owner.L("extensionDetail.noContributions")) { Class = "wb-ext-detail-muted" });
        }

        return new Div
        {
            Class = "wb-ext-detail-main",
            Children = children,
        };
    }

    private static Node BuildChangelogTab(
        Workbench owner,
        string ns,
        string name,
        OpenVsxExtensionDetail? detail,
        string? changelogMarkdown,
        bool loading)
    {
        var children = new NodeList();

        if (!string.IsNullOrWhiteSpace(changelogMarkdown))
        {
            RenderMarkdownInto(children, changelogMarkdown!);
        }
        else if (loading)
        {
            children.Add(BuildLoadingIndicator(owner.L("extensionDetail.loadingChangelog"), "ext-detail-loading-changelog"));
        }
        else
        {
            children.Add(new Text("changelog") { Class = "wb-ext-md-h2" });
            children.Add(new Text(owner.L("extensionDetail.noChangelog")) { Class = "wb-ext-detail-muted" });
        }

        if (detail is not null && detail.AllVersions.Count > 0)
        {
            children.Add(new Text(owner.L("extensionDetail.previousVersions")) { Class = "wb-ext-md-h3" });
            var versionList = new NodeList();
            foreach (var ver in detail.AllVersions.Keys.Take(20))
            {
                var capturedVer = ver;
                var rowBtn = Workbench.ActionButton(
                    owner.L("extensionDetail.installVersion", capturedVer),
                    "wb-ext-detail-btn",
                    () => owner.TriggerInstallFromOpenVsxUi(ns, name, capturedVer),
                    new Text(owner.L("extensionDetail.installShortVersion", capturedVer)));
                versionList.Add(new Div
                {
                    Class = "wb-ext-feature-row",
                    Children =
                    [
                        new Text($"v{capturedVer}") { Class = "wb-ext-feature-code" },
                        new Div { Class = "wb-fill" },
                        rowBtn,
                    ],
                });
            }
            children.Add(new Div { Style = "display:flex;flex-direction:column;gap:4px;", Children = versionList });
        }

        return new Div
        {
            Class = "wb-ext-detail-main",
            Children = children,
        };
    }

    private static Node BuildMetadataSidebar(
        Workbench owner,
        string targetId,
        string ns,
        string name,
        string version,
        InstalledExtensionDescriptor? installed,
        bool isTrusted,
        OpenVsxExtensionDetail? detail,
        OpenVsxExtensionSummary? summary,
        OfficialExtensionCatalogEntry? officialEntry,
        LocalExtensionPackageMetadata? localMeta)
    {
        var sections = new NodeList();

        // ---- 安装 / Installation section ----
        var installRows = new NodeList();
        if (!string.IsNullOrWhiteSpace(targetId))
            installRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.identifier"), targetId));
        if (!string.IsNullOrWhiteSpace(version))
            installRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.version"), version));

        if (installed is not null)
        {
            string statusText = !installed.IsEnabled ? owner.L("extensions.statusDisabled") : (isTrusted ? owner.L("extensionDetail.enabled") : owner.L("extensionDetail.untrusted"));
            installRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.status"), statusText));
        }

        var engineReq = detail?.EnginesVscode ?? installed?.Manifest.EngineVscodeRange;
        if (!string.IsNullOrWhiteSpace(engineReq))
            installRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.engine"), $"vscode {engineReq}"));

        var platform = detail?.TargetPlatform ?? summary?.TargetPlatform ?? installed?.Manifest.TargetPlatform;
        if (!string.IsNullOrWhiteSpace(platform))
            installRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.platform"), platform));

        long? pkgSize = ResolveExpectedPackageSize(detail, owner.OpenVsxHostTargetPlatform)
            ?? (officialEntry is { ByteLength: > 0 } ? officialEntry.ByteLength : null);
        if (pkgSize is > 0)
            installRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.size"), FormatByteSize(pkgSize.Value)));

        sections.Add(BuildAsideSection(installed is not null ? owner.L("extensionDetail.installSection") : owner.L("extensionDetail.detailsSection"), installRows));

        // ---- 市场 / Marketplace section ----
        var timestamp = detail?.Timestamp ?? summary?.Timestamp;
        long downloads = detail?.DownloadCount ?? summary?.DownloadCount ?? 0;
        double? rating = detail?.AverageRating ?? summary?.AverageRating;
        if (detail is not null || summary is not null)
        {
            var marketRows = new NodeList();
            if (timestamp is { } ts)
                marketRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.lastUpdated"), FormatRelativeOrDate(owner, ts)));
            if (downloads > 0)
                marketRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.downloads"), OpenVsxMarketplaceView.FormatDownloadCount(downloads)));
            if (rating is > 0)
                marketRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.rating"), $"{rating.Value:0.0} / 5.0"));
            marketRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.source"), Workbench.FormatOpenVsxSourceHost(owner.OpenVsxRegistryBaseUrl)));
            sections.Add(BuildAsideSection(owner.L("extensionDetail.marketplace"), marketRows));
        }
        else if (officialEntry is not null)
        {
            var officialRows = new NodeList
            {
                BuildMetaKeyValue(owner.L("extensionDetail.source"), owner.L("extui.officialSource")),
            };
            if (!string.IsNullOrWhiteSpace(officialEntry.ReleaseTag))
                officialRows.Add(BuildMetaKeyValue("Release", officialEntry.ReleaseTag!));
            if (officialEntry.Languages.Count > 0)
                officialRows.Add(BuildMetaKeyValue(owner.L("extensions.officialLanguages"), string.Join(", ", officialEntry.Languages)));
            sections.Add(BuildAsideSection(owner.L("extensionDetail.marketplace"), officialRows));
        }

        // ---- 类别 / Categories section ----
        IReadOnlyList<string> categories = detail is { Categories.Count: > 0 }
            ? detail.Categories
            : (officialEntry?.Categories is { Count: > 0 }
                ? officialEntry.Categories
                : (localMeta is { Categories.Count: > 0 } ? localMeta.Categories : []));
        if (categories.Count > 0)
        {
            var chips = new NodeList();
            for (int i = 0; i < categories.Count; i++)
                chips.Add(new Div { Class = "wb-ext-detail-cat-chip", Children = [new Text(categories[i])] });
            sections.Add(BuildAsideSection(owner.L("extensionDetail.categories"), [new Div { Class = "wb-ext-detail-chip-wrap", Children = chips }]));
        }

        // ---- 依赖项 / Dependencies section ----
        var deps = detail is { Dependencies.Count: > 0 }
            ? detail.Dependencies
            : (installed is { Manifest.ExtensionDependencies.Count: > 0 } ? installed.Manifest.ExtensionDependencies : []);
        if (deps.Count > 0)
        {
            var depNodes = new NodeList();
            for (int i = 0; i < deps.Count; i++)
                depNodes.Add(new Text(deps[i]) { Class = "wb-ext-detail-dep-item" });
            sections.Add(BuildAsideSection(owner.L("extensionDetail.dependenciesSection"), depNodes));
        }

        // ---- 可用版本 / Available Versions chips (kept with data-slot="openvsx-version-chip") ----
        if (detail is not null && detail.AllVersions.Count > 0 && !string.IsNullOrWhiteSpace(ns) && !string.IsNullOrWhiteSpace(name))
        {
            var verChips = new NodeList();
            foreach (var verKey in detail.AllVersions.Keys.Take(MaxDisplayedVersionChips))
            {
                var capturedVer = verKey;
                var chip = Workbench.ActionButton(
                    owner.L("extensionDetail.installVersion", capturedVer),
                    "wb-ext-detail-ver-chip",
                    () => owner.TriggerInstallFromOpenVsxUi(ns, name, capturedVer),
                    new Text($"v{capturedVer}"));
                chip.Attributes["data-slot"] = "openvsx-version-chip";
                chip.Attributes["data-version"] = capturedVer;
                verChips.Add(chip);
            }
            sections.Add(BuildAsideSection(owner.L("extensionDetail.availableVersions"), [new Div { Class = "wb-ext-detail-chip-wrap", Children = verChips }]));
        }

        // ---- 资源 / Resources section ----
        var repoUrl = detail?.Repository ?? officialEntry?.RepositoryUrl ?? localMeta?.RepositoryUrl;
        var bugsUrl = detail?.BugsUrl ?? localMeta?.BugsUrl;
        var homeUrl = detail?.Homepage ?? localMeta?.HomepageUrl;
        var license = detail?.License ?? localMeta?.License;
        var marketUrl = detail?.DetailUrl ?? summary?.DetailUrl;

        var resRows = new NodeList();
        if (!string.IsNullOrWhiteSpace(repoUrl))
            resRows.Add(BuildResourceLink(owner, owner.L("extensionDetail.repository"), repoUrl!, ArcIcons.GitBranch));
        if (!string.IsNullOrWhiteSpace(bugsUrl))
            resRows.Add(BuildResourceLink(owner, owner.L("extensionDetail.issues"), bugsUrl!, ArcIcons.Bug));
        if (!string.IsNullOrWhiteSpace(homeUrl))
            resRows.Add(BuildResourceLink(owner, owner.L("extensionDetail.homepage"), homeUrl!, ArcIcons.Globe));
        if (!string.IsNullOrWhiteSpace(license))
        {
            if (Uri.TryCreate(license, UriKind.Absolute, out _))
                resRows.Add(BuildResourceLink(owner, owner.L("extensionDetail.license"), license!, ArcIcons.FileText));
            else
                resRows.Add(BuildMetaKeyValue(owner.L("extensionDetail.license"), license!));
        }
        if (!string.IsNullOrWhiteSpace(marketUrl))
            resRows.Add(BuildResourceLink(owner, owner.L("extensionDetail.marketplacePage"), marketUrl!, ArcIcons.ExternalLink));

        if (resRows.Count > 0)
            sections.Add(BuildAsideSection(owner.L("extensionDetail.resources"), resRows));

        return new Div
        {
            Class = "wb-ext-detail-aside",
            Children = sections,
        };
    }

    private static Node BuildLoadingIndicator(string message, string slot)
    {
        var row = new Div
        {
            Class = "wb-ext-detail-loading",
            Children =
            [
                Workbench.Glyph(ArcIcons.LoaderCircle, 14, spin: true),
                new Text(message),
            ],
        };
        row.Attributes["data-slot"] = slot;
        return row;
    }

    private static Node BuildAsideSection(string heading, NodeList content)
    {
        var sectionChildren = new NodeList
        {
            new Text(heading) { Class = "wb-ext-detail-aside-heading" },
        };
        for (int i = 0; i < content.Count; i++)
            sectionChildren.Add(content[i]);

        return new Div
        {
            Class = "wb-ext-detail-aside-section",
            Children = sectionChildren,
        };
    }

    private static Node BuildMetaKeyValue(string key, string value) =>
        new Div
        {
            Class = "wb-ext-detail-kv",
            Children =
            [
                new Text(key) { Class = "wb-ext-detail-kv-key" },
                new Text(value) { Class = "wb-ext-detail-kv-val" },
            ],
        };

    private static Node BuildResourceLink(Workbench owner, string label, string url, SvgDocument icon)
    {
        var capturedUrl = url;
        var btn = Workbench.ActionButton(
            $"{label}: {url}",
            "wb-ext-detail-res-link",
            () => owner.OpenExternalUrlFromExtensionDetailOnUi(capturedUrl),
            Workbench.Glyph(icon, 13),
            new Text(label) { Class = "wb-truncate" });
        btn.Attributes["title"] = url;
        return btn;
    }

    private static void AddContributionCountRow(NodeList target, string label, int count)
    {
        if (count <= 0)
            return;
        target.Add(BuildMetaKeyValue(label, count.ToString(CultureInfo.InvariantCulture)));
    }

    private static void AddContributionTextRow(NodeList target, string label, string value)
    {
        target.Add(BuildMetaKeyValue(label, value));
    }

    // ---- Markdown Rendering (cleanly strips raw GitHub HTML table/badge tags before parsing) ----

    private static void RenderMarkdownInto(NodeList target, string rawMarkdown)
    {
        var cleaned = SanitizeHtmlInMarkdown(rawMarkdown);
        var ast = MarkdownBlockParser.Parse(cleaned);

        int maxBlocks = Math.Min(ast.Blocks.Count, 240);
        for (int i = 0; i < maxBlocks; i++)
        {
            if (RenderBlock(ast.Blocks[i]) is { } node)
                target.Add(node);
        }
    }

    internal static string SanitizeHtmlInMarkdown(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = HtmlCommentRegex().Replace(raw, string.Empty);
        s = HtmlBreakRegex().Replace(s, "\n");
        s = HtmlImgAltRegex().Replace(s, static m =>
        {
            var alt = m.Groups[1].Value.Trim();
            return string.IsNullOrEmpty(alt) ? string.Empty : $"[{alt}]";
        });
        s = HtmlAnchorRegex().Replace(s, static m =>
        {
            var href = m.Groups[1].Value.Trim();
            var inner = HtmlTagRegex().Replace(m.Groups[2].Value, string.Empty).Trim();
            return string.IsNullOrEmpty(inner) ? string.Empty : $"[{inner}]({href})";
        });
        s = HtmlTagRegex().Replace(s, "\n");
        return s.Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
            .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase)
            .Replace("&quot;", "\"", StringComparison.OrdinalIgnoreCase);
    }

    private static Node? RenderBlock(MarkdownBlock block) => block switch
    {
        MarkdownHeadingBlock h => new Text(FlattenInlines(h.Inlines))
        {
            Class = h.Level switch
            {
                1 => "wb-ext-md-h1",
                2 => "wb-ext-md-h2",
                _ => "wb-ext-md-h3",
            },
        },
        MarkdownParagraphBlock p => BuildParagraphNode(p.Inlines),
        MarkdownCodeBlock c => new Div
        {
            Class = "wb-ext-md-code",
            Children = [new Text(c.Code) { Class = "wb-ext-md-code-text" }],
        },
        MarkdownQuoteBlock q => BuildQuoteNode(q),
        MarkdownListBlock l => BuildListNode(l),
        MarkdownTableBlock t => BuildTableNode(t),
        MarkdownHorizontalRuleBlock => new Div { Class = "wb-ext-md-hr" },
    };

    private static Node? BuildParagraphNode(IReadOnlyList<MarkdownInline> inlines)
    {
        var text = FlattenInlines(inlines).Trim();
        if (text.Length == 0)
            return null;
        return new Text(text) { Class = "wb-ext-md-p" };
    }

    private static Node BuildQuoteNode(MarkdownQuoteBlock quote)
    {
        var children = new NodeList();
        for (int i = 0; i < quote.Children.Count; i++)
        {
            if (RenderBlock(quote.Children[i]) is { } child)
                children.Add(child);
        }
        return new Div { Class = "wb-ext-md-quote", Children = children };
    }

    private static Node BuildListNode(MarkdownListBlock list)
    {
        var items = new NodeList();
        for (int i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            var text = FlattenInlines(item.Inlines).Trim();
            if (text.Length == 0)
                continue;

            var marker = list.Ordered
                ? $"{list.StartNumber + i}."
                : (item.TaskChecked is true ? "☑" : item.TaskChecked is false ? "☐" : "•");

            items.Add(new Div
            {
                Class = "wb-ext-md-li",
                Children =
                [
                    new Text(marker) { Class = "wb-ext-md-li-bullet" },
                    new Text(text) { Class = "wb-ext-md-li-text" },
                ],
            });
        }
        return new Div { Class = "wb-ext-md-list", Children = items };
    }

    private static Node BuildTableNode(MarkdownTableBlock table)
    {
        var rows = new NodeList();
        if (table.Headers.Count > 0)
        {
            var headerCells = new NodeList();
            for (int c = 0; c < table.Headers.Count; c++)
                headerCells.Add(new Text(FlattenInlines(table.Headers[c])) { Class = "wb-ext-md-th" });
            rows.Add(new Div { Class = "wb-ext-md-tr wb-ext-md-tr-head", Children = headerCells });
        }

        int maxRows = Math.Min(table.Rows.Count, 30);
        for (int r = 0; r < maxRows; r++)
        {
            var rowCells = new NodeList();
            for (int c = 0; c < table.Rows[r].Count; c++)
                rowCells.Add(new Text(FlattenInlines(table.Rows[r][c])) { Class = "wb-ext-md-td" });
            rows.Add(new Div { Class = "wb-ext-md-tr", Children = rowCells });
        }

        return new Div { Class = "wb-ext-md-table", Children = rows };
    }

    private static string FlattenInlines(IReadOnlyList<MarkdownInline> inlines)
    {
        if (inlines.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        AppendInlines(sb, inlines);
        return sb.ToString();
    }

    private static void AppendInlines(StringBuilder sb, IReadOnlyList<MarkdownInline> inlines)
    {
        for (int i = 0; i < inlines.Count; i++)
        {
            switch (inlines[i])
            {
                case MarkdownTextInline t:
                    sb.Append(t.Text);
                    break;
                case MarkdownCodeInline c:
                    sb.Append('`').Append(c.Code).Append('`');
                    break;
                case MarkdownStrongInline s:
                    AppendInlines(sb, s.Children);
                    break;
                case MarkdownEmphasisInline e:
                    AppendInlines(sb, e.Children);
                    break;
                case MarkdownStrikethroughInline st:
                    AppendInlines(sb, st.Children);
                    break;
                case MarkdownLinkInline link:
                    AppendInlines(sb, link.Label);
                    break;
                case MarkdownImageInline img:
                    if (!string.IsNullOrWhiteSpace(img.Alt))
                        sb.Append(img.Alt);
                    break;
            }
        }
    }

    private static long? ResolveExpectedPackageSize(OpenVsxExtensionDetail? detail, string hostPlatform)
    {
        if (detail is null || detail.DownloadSizes.Count == 0)
            return null;

        if (detail.DownloadSizes.TryGetValue(hostPlatform, out var exact) && exact > 0)
            return exact;
        if (detail.DownloadSizes.TryGetValue(ExtensionTargetPlatform.Universal, out var uni) && uni > 0)
            return uni;
        foreach (var kv in detail.DownloadSizes)
        {
            if (kv.Value > 0)
                return kv.Value;
        }
        return null;
    }

    internal static string FormatByteSize(long bytes)
    {
        if (bytes >= 1024L * 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.00} MB");
        if (bytes >= 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.0} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    private static string FormatRelativeOrDate(Workbench owner, DateTimeOffset timestamp)
    {
        var elapsed = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (elapsed.TotalDays >= 365)
            return owner.L("extensionDetail.yearsAgo", (int)(elapsed.TotalDays / 365));
        if (elapsed.TotalDays >= 30)
            return owner.L("extensionDetail.monthsAgo", (int)(elapsed.TotalDays / 30));
        if (elapsed.TotalDays >= 1)
            return owner.L("extensionDetail.daysAgo", (int)elapsed.TotalDays);
        if (elapsed.TotalHours >= 1)
            return owner.L("extensionDetail.hoursAgo", (int)elapsed.TotalHours);
        return timestamp.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
