using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Extensions;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Official VS Code-aligned Extensions Sidebar (<c>#图1</c> Marketplace Search &amp;
/// <c>#图2</c> Installed + Recommended accordion lists).
/// Clicking any installed or marketplace extension opens the full
/// <see cref="ExtensionDetailEditorView"/> tab (<c>#图3</c>) in the editor area.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
internal static class OpenVsxMarketplaceView
{
    internal static void RenderSidebar(
        Workbench owner,
        NodeList heading,
        NodeList body,
        Node? localVsixDrawerNode)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(body);

        owner.EnsureRecommendedExtensionsLoadedOnUi();
        owner.EnsureOfficialExtensionsLoadedOnUi();

        var query = owner.OpenVsxSearchQueryState.Value;
        var sortBy = owner.OpenVsxSortByState.Value;
        var results = owner.OpenVsxSearchResultsState.Value;
        var nextOffset = owner.OpenVsxNextOffsetState.Value;
        var offset = owner.OpenVsxOffsetState.Value;
        var isSearching = owner.OpenVsxSearchingState.Value;
        var hasSearched = owner.OpenVsxHasSearchedState.Value;
        var errorText = owner.OpenVsxErrorState.Value;
        var activeDetailId = owner.ExtensionDetailTabOpenState.Value
            ? owner.ExtensionDetailExtensionIdState.Value
            : owner.OpenVsxSelectedExtensionIdState.Value;
        var installingMap = owner.OpenVsxInstallingStatusState.Value;
        var updatesMap = owner.OpenVsxAvailableUpdatesState.Value;
        var updateCandidates = owner.ExtensionUpdateCandidatesState.Value;
        var checkingUpdates = owner.OpenVsxCheckingUpdatesState.Value;
        var catalog = owner.ExtensionCatalogState.Value;
        var host = owner.ExtensionHostStatusSnapshotOnUi();
        var officialCatalog = owner.OfficialExtensionCatalogState.Value;
        var officialLoading = owner.OfficialExtensionCatalogLoadingState.Value;
        var officialError = owner.OfficialExtensionCatalogErrorState.Value;
        var recommended = owner.OpenVsxRecommendedResultsState.Value;
        var recommendedLoading = owner.OpenVsxRecommendedLoadingState.Value;
        var installedExpanded = owner.ExtensionsInstalledSectionExpandedState.Value;
        var officialExpanded = owner.ExtensionsOfficialSectionExpandedState.Value;
        var recommendedExpanded = owner.ExtensionsRecommendedSectionExpandedState.Value;
        var filterMenuOpen = owner.ExtensionsFilterMenuOpenState.Value;
        var moreMenuOpen = owner.ExtensionsMoreMenuOpenState.Value;
        var manageMenuTargetId = owner.ExtensionsManageMenuTargetIdState.Value;
        var outdatedFlag = owner.ExtensionOutdatedFilterActiveState.Value;

        var (parsedMode, cleanQuery, _) = Workbench.ParseExtensionSearchQuery(query);
        if (outdatedFlag && parsedMode == ExtensionSidebarFilterMode.Default)
            parsedMode = ExtensionSidebarFilterMode.Outdated;

        // ---- 1. Clean VS Code Header Actions: Refresh (↻) + More (···) ----
        var refreshBtn = Workbench.ActionButton(
            owner.L("extensions.refresh"),
            "wb-tool",
            owner.RefreshAllExtensionsAndMarketplaceFromUi,
            Workbench.Glyph(ArcIcons.RefreshCw, 14));
        refreshBtn.Attributes["data-slot"] = "extensions-refresh-btn";
        heading.Add(new Tooltip
        {
            Key = "ext-refresh-tip",
            Content = owner.L("extensions.refreshShort"),
            Side = AwAUI.Controls.Primitives.Side.Bottom,
            Children = [refreshBtn],
        });

        var moreBtn = Workbench.ActionButton(
            owner.L("extensions.more"),
            moreMenuOpen ? "wb-tool wb-tool-active" : "wb-tool",
            owner.ToggleExtensionsMoreMenuOnUi,
            Workbench.Glyph(ArcIcons.Ellipsis, 14));
        moreBtn.Attributes["data-slot"] = "extensions-more-btn";
        moreBtn.Attributes["aria-expanded"] = moreMenuOpen ? "true" : "false";
        heading.Add(new Tooltip
        {
            Key = "ext-more-tip",
            Content = owner.L("extensions.moreShort"),
            Side = AwAUI.Controls.Primitives.Side.Bottom,
            Children = [moreBtn],
        });

        // ---- 2. Pinned Unified VS Code Search Box ----
        body.Add(BuildUnifiedSearchBox(owner, query, filterMenuOpen));

        if (isSearching || checkingUpdates || recommendedLoading || officialLoading)
            body.Add(WorkbenchMotion.BuildProgressBar("openvsx-progress", active: true));

        // ---- 3. Optional Dropdown Menus (Filter ▽ / More ···) ----
        if (moreMenuOpen)
            body.Add(BuildMoreActionsMenu(owner, updateCandidates.Count, checkingUpdates));
        if (filterMenuOpen)
            body.Add(BuildFilterAndSortMenu(owner, parsedMode, sortBy));

        // ---- 4. Optional Local VSIX Drawer (opened from ··· -> 从 VSIX 安装...) ----
        if (localVsixDrawerNode is not null)
            body.Add(localVsixDrawerNode);

        // ---- 5. Compact Host Warning / Notice / Error Strips (only when present) ----
        if (owner.ShouldShowExtensionHostWarningOnUi(host))
        {
            var hostMessage = string.IsNullOrWhiteSpace(host.ErrorMessage) ? host.StatusText : host.ErrorMessage!;
            var viewOutputBtn = Workbench.ActionButton(
                owner.L("extui.viewOutputTooltip"),
                "wb-ext-host-action",
                owner.OpenExtensionHostOutputOnUi,
                new Text(owner.L("extui.viewOutput")));
            viewOutputBtn.Attributes["data-slot"] = "extensions-host-error-output-btn";

            var hostMessageNode = new Text(hostMessage) { Class = "wb-ext-host-msg" };
            var hostStrip = new Div
            {
                Class = "wb-ext-host wb-ext-host-warn",
                Children =
                [
                    new Div
                    {
                        Class = "wb-ext-host-row",
                        Children =
                        [
                            new Div { Class = "wb-ext-host-icon", Children = [Workbench.Glyph(ArcIcons.TriangleAlert, 13)] },
                            hostMessageNode,
                        ],
                    },
                    new Div
                    {
                        Class = "wb-ext-host-actions",
                        Children = [viewOutputBtn],
                    },
                ],
            };
            hostStrip.Attributes["data-slot"] = "extensions-host-error";
            hostStrip.Attributes["title"] = hostMessage;
            body.Add(hostStrip);
        }

        if (!string.IsNullOrWhiteSpace(errorText))
        {
            var errorBox = new Div
            {
                Class = "wb-ext-inline-error",
                Children =
                [
                    Workbench.Glyph(ArcIcons.CircleAlert, 13),
                    new Text(errorText) { Class = "wb-truncate", Style = "flex:1;min-width:0;" },
            Workbench.ActionButton(owner.L("extensions.closeNotice"), "wb-close", owner.ClearOpenVsxErrorFromUi, Workbench.Glyph(ArcIcons.X, 12)),
                ],
            };
            errorBox.Attributes["data-slot"] = "openvsx-error";
            body.Add(errorBox);
        }

        if (owner.ExtensionNoticeTextOnUi() is { } noticeText)
        {
            body.Add(new Div
            {
                Class = "wb-ext-notice",
                Children =
                [
                    new Text(noticeText) { Class = "wb-truncate" },
                    Workbench.ActionButton(owner.L("extensions.closeNotice"), "wb-close", owner.ClearExtensionNoticeOnUi, Workbench.Glyph(ArcIcons.X, 12)),
                ],
            });
        }

        if (updateCandidates.Count > 0 && parsedMode is not (ExtensionSidebarFilterMode.MarketplaceSearch or ExtensionSidebarFilterMode.LanguagePacks))
        {
            bool updatingAll = owner.ExtensionUpdatingAllState.Value;
            var updateAllBtn = CreateCompactButton(
                label: owner.L("extensions.updateAll"),
                cls: "wb-ext-install-btn",
                onClick: owner.TriggerUpdateAllExtensionsFromUi,
                disabled: updatingAll,
                new Text(updatingAll ? owner.L("extensions.updating") : owner.L("extensions.updateAll")));
            updateAllBtn.Attributes["data-slot"] = "extensions-update-all-inline-btn";

            var banner = new Div
            {
                Class = "wb-ext-update-strip",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Download, 12),
                    new Text(owner.L("extensions.updateAvailableCount", updateCandidates.Count)) { Class = "wb-truncate", Style = "flex:1;min-width:0;" },
                    updateAllBtn,
                ],
            };
            banner.Attributes["data-slot"] = "openvsx-updates-banner";
            body.Add(banner);
        }

        // ---- 6. Scrollable Main Extension List ----
        var scrollChildren = new NodeList();

        if (parsedMode is ExtensionSidebarFilterMode.MarketplaceSearch or ExtensionSidebarFilterMode.LanguagePacks)
        {
            bool languagePacks = parsedMode == ExtensionSidebarFilterMode.LanguagePacks;
            if (languagePacks)
                scrollChildren.Add(new Text(owner.L("languagePack.marketplace")) { Class = "wb-ext-dropdown-header" });
            RenderMarketplaceSearchList(
                owner,
                scrollChildren,
                results,
                nextOffset,
                offset,
                languagePacks,
                isSearching,
                hasSearched,
                cleanQuery,
                catalog,
                activeDetailId,
                installingMap,
                updatesMap,
                updateCandidates);
        }
        else if (parsedMode is ExtensionSidebarFilterMode.Installed
                 or ExtensionSidebarFilterMode.Enabled
                 or ExtensionSidebarFilterMode.Disabled
                 or ExtensionSidebarFilterMode.Outdated)
        {
            var filtered = FilterInstalledExtensions(owner, catalog.Extensions, parsedMode, cleanQuery);
            string sectionTitle = parsedMode switch
            {
                ExtensionSidebarFilterMode.Enabled => owner.L("extensions.enabled"),
                ExtensionSidebarFilterMode.Disabled => owner.L("extensions.disabled"),
                ExtensionSidebarFilterMode.Outdated => owner.L("extensions.outdated"),
                _ => owner.L("extensions.installed"),
            };

            RenderInstalledSection(
                owner,
                scrollChildren,
                sectionTitle,
                expanded: true,
                collapsible: false,
                filtered,
                activeDetailId,
                installingMap,
                updatesMap,
                updateCandidates,
                manageMenuTargetId,
                emptyText: parsedMode == ExtensionSidebarFilterMode.Outdated
                    ? owner.L("extensions.noUpdatableInstalled")
                    : owner.L("extensions.noMatchingInstalledShort"),
                emptySlot: parsedMode == ExtensionSidebarFilterMode.Outdated ? "extensions-outdated-empty" : null);
        }
        else if (parsedMode == ExtensionSidebarFilterMode.Official)
        {
            var filteredOfficial = FilterOfficialExtensions(officialCatalog.Extensions, cleanQuery);
            RenderOfficialSection(
                owner,
                scrollChildren,
                expanded: true,
                collapsible: false,
                filteredOfficial,
                officialLoading,
                officialError,
                cleanQuery,
                catalog,
                activeDetailId,
                installingMap,
                updateCandidates);
        }
        else if (parsedMode == ExtensionSidebarFilterMode.Recommended)
        {
            RenderRecommendedSection(
                owner,
                scrollChildren,
                expanded: true,
                collapsible: false,
                recommended,
                recommendedLoading,
                catalog,
                activeDetailId,
                installingMap,
                updatesMap,
                updateCandidates);
        }
        else
        {
            // Default VS Code view: 已安装 (collapsible) + 官方插件 (collapsible) + 推荐 (collapsible)
            RenderInstalledSection(
                owner,
                scrollChildren,
                owner.L("extensions.installed"),
                expanded: installedExpanded,
                collapsible: true,
                catalog.Extensions,
                activeDetailId,
                installingMap,
                updatesMap,
                updateCandidates,
                manageMenuTargetId,
                emptyText: owner.L("extensions.noneInstalled"),
                emptySlot: null);

            RenderOfficialSection(
                owner,
                scrollChildren,
                expanded: officialExpanded,
                collapsible: true,
                officialCatalog.Extensions,
                officialLoading,
                officialError,
                keyword: string.Empty,
                catalog,
                activeDetailId,
                installingMap,
                updateCandidates);

            RenderRecommendedSection(
                owner,
                scrollChildren,
                expanded: recommendedExpanded,
                collapsible: true,
                recommended,
                recommendedLoading,
                catalog,
                activeDetailId,
                installingMap,
                updatesMap,
                updateCandidates);
        }

        // Recovery notices (if any) at bottom.
        for (int i = 0; i < catalog.RecoveryNotices.Count; i++)
            scrollChildren.Add(new Text(catalog.RecoveryNotices[i]) { Class = "wb-ext-reason wb-ext-recovery-note" });

        var scrollArea = new Div
        {
            Class = "wb-ext-scroll-list",
            Children = scrollChildren,
        };
        scrollArea.Attributes["data-slot"] = "extensions-scroll-list";
        body.Add(scrollArea);
    }

    // Kept for legacy callers (Workbench.OpenVsx.cs RenderOpenVsxMarketplaceSectionOnUi)
    internal static void RenderSection(Workbench owner, NodeList body)
    {
        var dummyHeading = new NodeList();
        RenderSidebar(owner, dummyHeading, body, localVsixDrawerNode: null);
    }

    private static Node BuildUnifiedSearchBox(Workbench owner, string query, bool filterMenuOpen)
    {
        var inputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "openvsx-search-input",
            ["aria-label"] = owner.L("extensions.searchAria"),
        };
        var input = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Class = "wb-ext-search-input",
            Value = query,
            Placeholder = owner.L("extensions.searchPlaceholder"),
            ValueChanged = owner.SetOpenVsxSearchQueryFromUi,
            OnSubmit = _ => owner.TriggerOpenVsxSearchFromUi(offset: 0),
            Rest = inputAttrs,
        };

        var rightTools = new NodeList();
        if (!string.IsNullOrEmpty(query))
        {
            var clearBtn = Workbench.ActionButton(
                owner.L("extensions.clearSearch"),
                "wb-ext-search-icon-btn",
                owner.ClearUnifiedExtensionSearchFromUi,
                Workbench.Glyph(ArcIcons.FilterX, 13));
            clearBtn.Attributes["data-slot"] = "extensions-search-clear";
            rightTools.Add(clearBtn);
        }

        var filterBtn = Workbench.ActionButton(
            owner.L("extensions.filter"),
            filterMenuOpen ? "wb-ext-search-icon-btn wb-ext-search-icon-btn-active" : "wb-ext-search-icon-btn",
            owner.ToggleExtensionsFilterMenuOnUi,
            Workbench.Glyph(ArcIcons.Filter, 13));
        filterBtn.Attributes["data-slot"] = "extensions-filter-btn";
        filterBtn.Attributes["aria-expanded"] = filterMenuOpen ? "true" : "false";
        rightTools.Add(filterBtn);

        var box = new Div
        {
            Class = "wb-ext-search-box",
            Children =
            [
                new Div { Class = "wb-ext-search-input-wrap", Children = [input] },
                new Div { Class = "wb-ext-search-icons", Children = rightTools },
            ],
        };
        box.Attributes["data-slot"] = "openvsx-search-bar";

        return new Div
        {
            Class = "wb-ext-search-container",
            Children = [box],
        };
    }

    private static Node BuildMoreActionsMenu(Workbench owner, int updatesCount, bool checkingUpdates)
    {
        var items = new NodeList
        {
            BuildDropdownRow(
                checkingUpdates ? owner.L("extensions.checkingUpdates") : owner.L("extensions.checkUpdates"),
                disabled: checkingUpdates,
                onClick: () =>
                {
                    owner.CloseExtensionsMenusOnUi();
                    owner.TriggerCheckAllExtensionUpdatesFromUi();
                }),
        };

        if (updatesCount > 0)
        {
            items.Add(BuildDropdownRow(
                owner.L("extensions.updateAllCount", updatesCount),
                disabled: owner.ExtensionUpdatingAllState.Value,
                onClick: () =>
                {
                    owner.CloseExtensionsMenusOnUi();
                    owner.TriggerUpdateAllExtensionsFromUi();
                }));
        }

        var vsixRow = BuildDropdownRow(
            owner.L("extensions.installVsixShort"),
            disabled: false,
            onClick: () =>
            {
                owner.CloseExtensionsMenusOnUi();
                owner.ToggleLocalVsixInputOnUi();
            });
        vsixRow.Attributes["data-slot"] = "extensions-vsix-toggle";
        items.Add(vsixRow);

        items.Add(new Div { Class = "wb-ext-dropdown-sep" });
        items.Add(BuildDropdownRow(owner.L("extensions.showInstalled"), false, () => owner.ApplyExtensionSearchPresetFromUi("@installed")));
        items.Add(BuildDropdownRow(owner.L("extensions.showOutdated"), false, () => owner.ApplyExtensionSearchPresetFromUi("@outdated")));
        items.Add(BuildDropdownRow(owner.L("extensions.showOfficial"), false, () => owner.ApplyExtensionSearchPresetFromUi("@official")));
        items.Add(BuildDropdownRow(owner.L("extensions.showRecommended"), false, () => owner.ApplyExtensionSearchPresetFromUi("@recommended")));
        items.Add(BuildDropdownRow(owner.L("languagePack.marketplaceFilter"), false, () => owner.ApplyExtensionSearchPresetFromUi("@languagepacks")));

        var menu = new Div
        {
            Class = "wb-ext-dropdown",
            Children = items,
        };
        menu.Attributes["data-slot"] = "extensions-more-menu";
        return menu;
    }

    private static Node BuildFilterAndSortMenu(Workbench owner, ExtensionSidebarFilterMode mode, OpenVsxSortBy sortBy)
    {
        var languagePackRow = BuildDropdownRow(owner.L("languagePack.marketplaceFilter"), false,
            () => owner.ApplyExtensionSearchPresetFromUi("@languagepacks"), active: mode == ExtensionSidebarFilterMode.LanguagePacks);
        languagePackRow.Attributes["data-slot"] = "openvsx-filter-language-packs";
        languagePackRow.Attributes["aria-pressed"] = mode == ExtensionSidebarFilterMode.LanguagePacks ? "true" : "false";

        var officialFilterRow = BuildDropdownRow(owner.L("extensions.filterOfficial"), false,
            () => owner.ApplyExtensionSearchPresetFromUi("@official"), active: mode == ExtensionSidebarFilterMode.Official);
        officialFilterRow.Attributes["data-slot"] = "extensions-filter-official";
        officialFilterRow.Attributes["aria-pressed"] = mode == ExtensionSidebarFilterMode.Official ? "true" : "false";

        var items = new NodeList
        {
            new Text(owner.L("extensions.filterHeading")) { Class = "wb-ext-dropdown-header" },
            BuildDropdownRow(owner.L("extensions.filterInstalled"), false, () => owner.ApplyExtensionSearchPresetFromUi("@installed"), active: mode == ExtensionSidebarFilterMode.Installed),
            BuildDropdownRow(owner.L("extensions.filterEnabled"), false, () => owner.ApplyExtensionSearchPresetFromUi("@enabled"), active: mode == ExtensionSidebarFilterMode.Enabled),
            BuildDropdownRow(owner.L("extensions.filterDisabled"), false, () => owner.ApplyExtensionSearchPresetFromUi("@disabled"), active: mode == ExtensionSidebarFilterMode.Disabled),
            BuildDropdownRow(owner.L("extensions.filterOutdated"), false, () => owner.ApplyExtensionSearchPresetFromUi("@outdated"), active: mode == ExtensionSidebarFilterMode.Outdated),
            officialFilterRow,
            BuildDropdownRow(owner.L("extensions.filterRecommended"), false, () => owner.ApplyExtensionSearchPresetFromUi("@recommended"), active: mode == ExtensionSidebarFilterMode.Recommended),
            languagePackRow,
            new Div { Class = "wb-ext-dropdown-sep" },
            new Text(owner.L("extensions.sortHeading")) { Class = "wb-ext-dropdown-header" },
        };

        var sortInstalls = BuildDropdownRow(owner.L("extensions.installs"), false, () => owner.SetOpenVsxSortByFromUi(OpenVsxSortBy.DownloadCount), active: sortBy == OpenVsxSortBy.DownloadCount);
        sortInstalls.Attributes["data-slot"] = "openvsx-sort-download";
        sortInstalls.Attributes["aria-pressed"] = sortBy == OpenVsxSortBy.DownloadCount ? "true" : "false";
        items.Add(sortInstalls);

        var sortRating = BuildDropdownRow(owner.L("extensions.rating"), false, () => owner.SetOpenVsxSortByFromUi(OpenVsxSortBy.AverageRating), active: sortBy == OpenVsxSortBy.AverageRating);
        sortRating.Attributes["data-slot"] = "openvsx-sort-rating";
        sortRating.Attributes["aria-pressed"] = sortBy == OpenVsxSortBy.AverageRating ? "true" : "false";
        items.Add(sortRating);

        var sortTimestamp = BuildDropdownRow(owner.L("extensions.releaseDate"), false, () => owner.SetOpenVsxSortByFromUi(OpenVsxSortBy.Timestamp), active: sortBy == OpenVsxSortBy.Timestamp);
        sortTimestamp.Attributes["data-slot"] = "openvsx-sort-timestamp";
        sortTimestamp.Attributes["aria-pressed"] = sortBy == OpenVsxSortBy.Timestamp ? "true" : "false";
        items.Add(sortTimestamp);

        var menu = new Div
        {
            Class = "wb-ext-dropdown",
            Children = items,
        };
        menu.Attributes["data-slot"] = "extensions-filter-menu";
        return menu;
    }

    private static Button BuildDropdownRow(string label, bool disabled, Action onClick, bool active = false)
    {
        var children = new NodeList();
        if (active)
            children.Add(Workbench.Glyph(ArcIcons.Check, 12));
        else
            children.Add(new Div { Style = "width:12px;height:12px;flex-shrink:0;" });
        children.Add(new Text(label) { Class = "wb-truncate" });

        var btn = new Button
        {
            Class = active ? "wb-button wb-ext-dropdown-item wb-ext-dropdown-item-active" : "wb-button wb-ext-dropdown-item",
            Disabled = disabled,
            OnClick = e =>
            {
                e.StopPropagation();
                if (!disabled)
                    onClick();
            },
            Children = children,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    // ---- Collapsible Accordion Header (VS Code style with blue count pill, #图2) ----

    private static Node BuildAccordionHeader(
        string title,
        int count,
        bool expanded,
        bool collapsible,
        Action? onToggle,
        string slot)
    {
        var chevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(expanded, 14, ArcThemeManager.MotionLevel),
        };

        var pill = new Div
        {
            Class = "wb-ext-count-pill",
            Children = [new Text(count.ToString(CultureInfo.InvariantCulture))],
        };

        var children = new NodeList
        {
            chevron,
            new Text(title) { Class = "wb-ext-accordion-title wb-truncate" },
            new Div { Class = "wb-fill" },
            pill,
        };

        if (collapsible && onToggle is not null)
        {
            var btn = Workbench.ActionButton(
                title,
                "wb-ext-accordion-header",
                onToggle,
                [.. children]);
            btn.Attributes["data-slot"] = slot;
            btn.Attributes["aria-expanded"] = expanded ? "true" : "false";
            return btn;
        }

        var row = new Div
        {
            Class = "wb-ext-accordion-header",
            Children = children,
        };
        row.Attributes["data-slot"] = slot;
        return row;
    }

    // ---- Section: Installed Extensions (#图2) ----

    private static void RenderInstalledSection(
        Workbench owner,
        NodeList target,
        string sectionTitle,
        bool expanded,
        bool collapsible,
        IReadOnlyList<InstalledExtensionDescriptor> items,
        string? activeDetailId,
        IReadOnlyDictionary<string, string> installingMap,
        IReadOnlyDictionary<string, OpenVsxExtensionSummary> updatesMap,
        IReadOnlyDictionary<string, ExtensionUpdateCandidate> updateCandidates,
        string? manageMenuTargetId,
        string emptyText,
        string? emptySlot)
    {
        target.Add(BuildAccordionHeader(
            sectionTitle,
            items.Count,
            expanded,
            collapsible,
            owner.ToggleExtensionsInstalledSectionOnUi,
            "extensions-installed-section"));

        if (!expanded)
            return;

        if (items.Count == 0)
        {
            var hint = new Text(emptyText) { Class = "wb-hint" };
            if (emptySlot is not null)
                hint.Attributes["data-slot"] = emptySlot;
            target.Add(hint);
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var ext = items[i];
            bool trusted = owner.IsInstalledExtensionReady(ext);
            bool selected = string.Equals(activeDetailId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase);
            installingMap.TryGetValue(ext.ExtensionId, out var installingStatus);
            updatesMap.TryGetValue(ext.ExtensionId, out var openVsxUpdate);
            updateCandidates.TryGetValue(ext.ExtensionId, out var unifiedUpdate);
            bool menuOpen = string.Equals(manageMenuTargetId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase);

            target.Add(BuildInstalledExtensionRow(
                owner,
                ext,
                trusted,
                selected,
                installingStatus,
                openVsxUpdate,
                unifiedUpdate,
                menuOpen));
        }
    }

    private static Node BuildInstalledExtensionRow(
        Workbench owner,
        InstalledExtensionDescriptor ext,
        bool trusted,
        bool isSelected,
        string? installingStatus,
        OpenVsxExtensionSummary? openVsxUpdate,
        ExtensionUpdateCandidate? unifiedUpdate,
        bool manageMenuOpen)
    {
        var knownSummary = owner.FindKnownMarketplaceSummary(ext.ExtensionId);
        var cachedIcon = owner.ResolveMarketplaceIconOnUi(knownSummary?.IconUrl, ext);
        var iconNode = ExtensionVisualAssets.BuildIconNode(cachedIcon, 42, "wb-ext-row-icon");

        string displayName = ext.DisplayName ?? ext.Name;
        string description = ext.Manifest.LanguagePack is { } pack
            ? owner.L("languagePack.dataOnly", pack.Locale)
            : ext.Manifest.Description ?? string.Empty;
        string publisher = !string.IsNullOrWhiteSpace(ext.Publisher) ? ext.Publisher : ext.ExtensionId;
        bool healthyEnabled = ext.IsEnabled && trusted && ext.Availability == ExtensionAvailabilityStatus.Available;

        // Line 1: DisplayName + right-aligned version/status tag
        var line1Children = new NodeList
        {
            new Text(displayName) { Class = "wb-ext-row-name wb-truncate" },
        };
        if (!healthyEnabled)
        {
            var statusLabel = !ext.IsEnabled ? owner.L("extensions.disabled") : (!trusted ? owner.L("extensions.untrusted") : owner.L("extensions.error"));
            line1Children.Add(new Text(statusLabel) { Class = "wb-ext-row-status-tag" });
        }
        else
        {
            line1Children.Add(new Text($"v{ext.Version}") { Class = "wb-ext-row-stat" });
        }

        // Line 3: Publisher (+ verified checkmark if verified) + right-aligned action / Gear (⚙)
        var pubChildren = new NodeList();
        if (knownSummary?.Verified == true)
        {
            pubChildren.Add(new Svg(ExtensionVisualAssets.VerifiedBadgeIcon)
            {
                Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;",
            });
        }
        pubChildren.Add(new Text(publisher) { Class = "wb-ext-row-publisher wb-truncate" });

        var rightControls = new NodeList();
        if (!string.IsNullOrWhiteSpace(installingStatus))
        {
            rightControls.Add(new Text(installingStatus!) { Class = "wb-ext-row-installing" });
        }
        else if (!ext.IsEnabled || !trusted)
        {
            var captured = ext;
            var trustBtn = CreateCompactButton(
                ext.IsLanguagePack ? owner.L("languagePack.enableNamed", ext.ExtensionId) : owner.L("extensions.trustEnableNamed", ext.ExtensionId),
                "wb-ext-install-btn",
                () => owner.RequestEnableInstalledExtensionOnUi(captured),
                disabled: false,
                new Text(ext.IsLanguagePack ? owner.L("languagePack.enable") : ext.IsEnabled ? owner.L("extensions.trust") : owner.L("extensions.enable")));
            trustBtn.Attributes["data-slot"] = ext.IsLanguagePack ? "enable-language-pack" : "extensions-installed-trust-btn";
            rightControls.Add(trustBtn);
        }
        else if (unifiedUpdate is not null)
        {
            var updId = unifiedUpdate.ExtensionId;
            var updBtn = CreateCompactButton(
                owner.L("extensions.updatingNamed", updId),
                "wb-ext-install-btn",
                () => owner.TriggerUpdateSingleExtensionFromUi(updId),
                disabled: false,
                new Text(owner.L("extensions.update")));
            rightControls.Add(updBtn);
        }
        else if (openVsxUpdate is not null)
        {
            var capturedNs = openVsxUpdate.Namespace;
            var capturedName = openVsxUpdate.Name;
            var targetVer = openVsxUpdate.Version;
            var updBtn = CreateCompactButton(
                owner.L("extensions.updatingNamed", ext.ExtensionId),
                "wb-ext-install-btn",
                () => owner.TriggerInstallFromOpenVsxUi(capturedNs, capturedName, targetVer),
                disabled: false,
                new Text(owner.L("extensions.update")));
            rightControls.Add(updBtn);
        }

        var extIdCaptured = ext.ExtensionId;
        var gearBtn = CreateCompactButton(
            owner.L("extensions.manage", ext.ExtensionId),
            "wb-ext-row-gear",
            () => owner.ToggleInstalledExtensionManageMenuOnUi(extIdCaptured),
            disabled: false,
            Workbench.Glyph(ArcIcons.Settings, 13));
        gearBtn.Attributes["data-slot"] = "extensions-installed-gear";
        gearBtn.Attributes["aria-expanded"] = manageMenuOpen ? "true" : "false";
        rightControls.Add(gearBtn);

        var infoChildren = new NodeList
        {
            new Div { Class = "wb-ext-row-line1", Children = line1Children },
            new Text(string.IsNullOrWhiteSpace(description) ? ext.ExtensionId : description) { Class = "wb-ext-row-desc wb-truncate" },
            new Div
            {
                Class = "wb-ext-row-line3",
                Children =
                [
                    new Div { Class = "wb-ext-row-pub-wrap", Children = pubChildren },
                    new Div { Class = "wb-ext-row-actions", Children = rightControls },
                ],
            },
        };

        var capturedExt = ext;
        var rowMain = new Div
        {
            Class = isSelected ? "wb-ext-row wb-ext-row-selected" : "wb-ext-row",
            OnClick = _ => owner.OpenInstalledExtensionDetailOnUi(capturedExt),
            Children =
            [
                iconNode,
                new Div { Class = "wb-ext-row-info", Children = infoChildren },
            ],
        };
        rowMain.Attributes["data-slot"] = "extensions-installed-item";
        rowMain.Attributes["data-extension-id"] = ext.ExtensionId;
        var shortSha = ext.PackageSha256.Length > 12 ? ext.PackageSha256[..12] : ext.PackageSha256;
        var tooltipLines = new List<string>(4)
        {
            $"{displayName} ({ext.ExtensionId} v{ext.Version})",
            $"SHA-256: #{shortSha}",
        };
        if (ext.Commands.Count > 0)
            tooltipLines.Add(owner.L("extensions.commandCount", ext.Commands.Count,
                ext.HasNodeMainEntry ? owner.L("extensions.nodeHost") : owner.L("extensions.declarative")));
        if (ext.RollbackTarget is { } rb)
        {
            var rbSha = rb.PackageSha256.Length > 12 ? rb.PackageSha256[..12] : rb.PackageSha256;
            tooltipLines.Add(owner.L("extensions.rollbackVersion", rb.Version, rbSha));
        }
        rowMain.Attributes["title"] = string.Join("\n", tooltipLines);

        if (!manageMenuOpen)
            return rowMain;

        // Compact inline manage menu below row when Gear (⚙) is clicked
        var menuItems = new NodeList();
        if (!ext.IsEnabled || !trusted)
        {
            menuItems.Add(BuildDropdownRow(ext.IsLanguagePack ? owner.L("languagePack.enableNamed", ext.ExtensionId) :
                owner.L("extensions.trustEnableNamed", ext.ExtensionId), false, () =>
            {
                owner.CloseExtensionsMenusOnUi();
                owner.RequestEnableInstalledExtensionOnUi(capturedExt);
            }));
        }
        if (ext.IsEnabled)
        {
            menuItems.Add(BuildDropdownRow(owner.L("extensions.disableNamed", ext.ExtensionId), false, () => owner.TriggerDisableInstalledExtensionFromUi(extIdCaptured)));
        }
        menuItems.Add(BuildDropdownRow(owner.L("extensions.upgradeNamed", ext.ExtensionId), false, () => owner.TriggerUpgradeInstalledExtensionFromUi(extIdCaptured)));
        if (ext.RollbackTarget is not null)
        {
            menuItems.Add(BuildDropdownRow(owner.L("extensions.rollbackNamed", ext.ExtensionId), false, () => owner.TriggerRollbackInstalledExtensionFromUi(extIdCaptured)));
        }
        menuItems.Add(BuildDropdownRow(owner.L("extensions.uninstallNamed", ext.ExtensionId), false, () => owner.TriggerUninstallInstalledExtensionFromUi(extIdCaptured)));

        var manageMenu = new Div
        {
            Class = "wb-ext-dropdown wb-ext-manage-dropdown",
            Children = menuItems,
        };
        manageMenu.Attributes["data-slot"] = "extensions-installed-manage-menu";

        return new Div
        {
            Key = $"inst-wrap:{ext.ExtensionId}",
            Style = "display:flex;flex-direction:column;",
            Children = [rowMain, manageMenu],
        };
    }

    // ---- Section: Official Extensions (AwA.Extensions) ----

    private static void RenderOfficialSection(
        Workbench owner,
        NodeList target,
        bool expanded,
        bool collapsible,
        IReadOnlyList<OfficialExtensionCatalogEntry> items,
        bool loading,
        string? errorText,
        string keyword,
        ExtensionCatalogSnapshot catalog,
        string? activeDetailId,
        IReadOnlyDictionary<string, string> installingMap,
        IReadOnlyDictionary<string, ExtensionUpdateCandidate> updateCandidates)
    {
        target.Add(BuildAccordionHeader(
            owner.L("extensions.official"),
            items.Count,
            expanded,
            collapsible,
            owner.ToggleExtensionsOfficialSectionOnUi,
            "extensions-official-section"));

        if (!expanded)
            return;

        if (loading && items.Count == 0)
        {
            target.Add(new Text(owner.L("extensions.loadingOfficial")) { Class = "wb-hint" });
            return;
        }

        if (items.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                target.Add(new Text(owner.L("extensions.noMatchingOfficial", keyword)) { Class = "wb-hint" });
                return;
            }

            var retryBtn = CreateCompactButton(
                label: owner.L("extensions.retryOfficial"),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerLoadOfficialExtensionsFromUi(force: true),
                disabled: loading,
                new Text(owner.L("extensions.retryOfficial")));
            retryBtn.Attributes["data-slot"] = "official-extensions-retry";

            target.Add(new Div
            {
                Class = "wb-ext-empty-rec",
                Children =
                [
                    new Text(string.IsNullOrWhiteSpace(errorText) ? owner.L("extensions.emptyOfficial") : errorText!)
                    {
                        Class = "wb-ext-empty-rec-text",
                    },
                    retryBtn,
                ],
            });
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            var installed = catalog.FindExtension(entry.Id);
            bool trusted = installed is not null && owner.IsInstalledExtensionReady(installed);
            bool selected = string.Equals(activeDetailId, entry.Id, StringComparison.OrdinalIgnoreCase);
            installingMap.TryGetValue(entry.Id, out var installingStatus);
            updateCandidates.TryGetValue(entry.Id, out var unifiedUpdate);

            target.Add(BuildOfficialExtensionRow(
                owner,
                entry,
                installed,
                trusted,
                selected,
                installingStatus,
                unifiedUpdate));
        }
    }

    private static Node BuildOfficialExtensionRow(
        Workbench owner,
        OfficialExtensionCatalogEntry entry,
        InstalledExtensionDescriptor? installed,
        bool isTrusted,
        bool isSelected,
        string? installingStatus,
        ExtensionUpdateCandidate? unifiedUpdate)
    {
        var captured = entry;
        var cachedIcon = owner.ResolveOfficialExtensionIconOnUi(entry, installed);
        var iconNode = ExtensionVisualAssets.BuildIconNode(cachedIcon, 42, "wb-ext-row-icon");

        var line1 = new Div
        {
            Class = "wb-ext-row-line1",
            Children =
            [
                new Text(entry.DisplayName) { Class = "wb-ext-row-name wb-truncate" },
                new Text($"v{entry.Version}") { Class = "wb-ext-row-stat" },
            ],
        };

        var line2 = new Text(string.IsNullOrWhiteSpace(entry.Description) ? entry.Id : entry.Description)
        {
            Class = "wb-ext-row-desc wb-truncate",
        };

        var verifiedBadge = new Svg(ExtensionVisualAssets.VerifiedBadgeIcon)
        {
            Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;",
        };
        verifiedBadge.Attributes["data-slot"] = "official-verified-badge";

        var pubChildren = new NodeList
        {
            verifiedBadge,
            new Text(entry.Publisher) { Class = "wb-ext-row-publisher wb-truncate" },
            new Text(owner.L("extensions.officialTag")) { Class = "wb-ext-official-tag" },
        };

        Node actionNode = BuildOfficialRowAction(owner, entry, installed, isTrusted, installingStatus, unifiedUpdate);

        var line3 = new Div
        {
            Class = "wb-ext-row-line3",
            Children =
            [
                new Div { Class = "wb-ext-row-pub-wrap", Children = pubChildren },
                new Div { Class = "wb-ext-row-actions", Children = [actionNode] },
            ],
        };

        var clickToggle = new Div
        {
            Class = isSelected ? "wb-ext-row wb-ext-row-selected" : "wb-ext-row",
            OnClick = _ => owner.OpenOfficialExtensionDetailOnUi(captured),
            Children =
            [
                iconNode,
                new Div
                {
                    Class = "wb-ext-row-info",
                    Children = [line1, line2, line3],
                },
            ],
        };
        clickToggle.Attributes["data-slot"] = "official-extension-item-toggle";

        var wrapper = new Div
        {
            Key = $"official:{entry.Id}",
            Children = [clickToggle],
        };
        wrapper.Attributes["data-slot"] = "official-extension-item";
        wrapper.Attributes["data-extension-id"] = entry.Id;
        return wrapper;
    }

    private static Node BuildOfficialRowAction(
        Workbench owner,
        OfficialExtensionCatalogEntry entry,
        InstalledExtensionDescriptor? installed,
        bool isTrusted,
        string? installingStatus,
        ExtensionUpdateCandidate? unifiedUpdate)
    {
        if (!string.IsNullOrWhiteSpace(installingStatus))
        {
            var busyBtn = new Button
            {
                Class = "wb-button wb-ext-install-btn wb-ext-install-btn-busy",
                Disabled = true,
                Children = [new Text(installingStatus!)],
            };
            busyBtn.Attributes["type"] = "button";
            busyBtn.Attributes["data-slot"] = "official-action-installing";
            return busyBtn;
        }

        if (installed is null)
        {
            var captured = entry;
            var btn = CreateCompactButton(
                label: owner.L("extensions.installNamed", entry.Id),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerInstallOfficialExtensionFromUi(captured),
                disabled: !entry.CanInstall,
                new Text(owner.L("extensions.install")));
            btn.Attributes["data-slot"] = "official-action-install";
            return btn;
        }

        if (!installed.IsEnabled || !isTrusted)
        {
            var captured = installed;
            var btn = CreateCompactButton(
                label: owner.L("extensions.trustEnableNamed", installed.ExtensionId),
                cls: "wb-ext-install-btn",
                onClick: () => owner.RequestEnableInstalledExtensionOnUi(captured),
                disabled: false,
                new Text(owner.L("extensions.trustEnable")));
            btn.Attributes["data-slot"] = "official-action-trust";
            return btn;
        }

        if (unifiedUpdate is not null)
        {
            var updId = unifiedUpdate.ExtensionId;
            var btn = CreateCompactButton(
                label: owner.L("extensions.updatingNamed", updId),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerUpdateSingleExtensionFromUi(updId),
                disabled: false,
                new Text(owner.L("extensions.update")));
            btn.Attributes["data-slot"] = "official-action-update";
            return btn;
        }

        if (entry.CanInstall && OpenVsxRegistryClient.IsNewerVersion(entry.Version, installed.Version))
        {
            var captured = entry;
            var btn = CreateCompactButton(
                label: owner.L("extensions.updateNamedTo", entry.Id, entry.Version),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerInstallOfficialExtensionFromUi(captured),
                disabled: false,
                new Text(owner.L("extensions.update")));
            btn.Attributes["data-slot"] = "official-action-update";
            return btn;
        }

        var gearBtn = Workbench.ActionButton(
            owner.L("extensions.installedNamed", installed.ExtensionId),
            "wb-ext-row-gear",
            () => owner.OpenOfficialExtensionDetailOnUi(entry),
            Workbench.Glyph(ArcIcons.Settings, 13));
        gearBtn.Attributes["data-slot"] = "official-action-installed";
        return gearBtn;
    }

    private static List<OfficialExtensionCatalogEntry> FilterOfficialExtensions(
        IReadOnlyList<OfficialExtensionCatalogEntry> all,
        string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return [with(capacity: all.Count), .. all];

        List<OfficialExtensionCatalogEntry> list = [with(capacity: all.Count)];
        for (int i = 0; i < all.Count; i++)
        {
            var entry = all[i];
            bool hit = entry.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                       entry.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                       entry.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                       entry.Publisher.Contains(keyword, StringComparison.OrdinalIgnoreCase);
            if (!hit)
            {
                for (int j = 0; j < entry.Languages.Count; j++)
                {
                    if (entry.Languages[j].Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    {
                        hit = true;
                        break;
                    }
                }
            }
            if (hit)
                list.Add(entry);
        }
        return list;
    }

    // ---- Section: Recommended Extensions (#图2) ----

    private static void RenderRecommendedSection(
        Workbench owner,
        NodeList target,
        bool expanded,
        bool collapsible,
        IReadOnlyList<OpenVsxExtensionSummary> recommended,
        bool loading,
        ExtensionCatalogSnapshot catalog,
        string? activeDetailId,
        IReadOnlyDictionary<string, string> installingMap,
        IReadOnlyDictionary<string, OpenVsxExtensionSummary> updatesMap,
        IReadOnlyDictionary<string, ExtensionUpdateCandidate> updateCandidates)
    {
        var unInstalledRecs = new List<OpenVsxExtensionSummary>(recommended.Count);
        for (int i = 0; i < recommended.Count; i++)
        {
            if (catalog.FindExtension(recommended[i].ExtensionId) is null)
                unInstalledRecs.Add(recommended[i]);
        }

        target.Add(BuildAccordionHeader(
            owner.L("extensions.recommended"),
            unInstalledRecs.Count,
            expanded,
            collapsible,
            owner.ToggleExtensionsRecommendedSectionOnUi,
            "extensions-recommended-section"));

        if (!expanded)
            return;

        if (loading && unInstalledRecs.Count == 0)
        {
            target.Add(new Text(owner.L("extensions.loadingRecommended")) { Class = "wb-hint" });
            return;
        }

        if (unInstalledRecs.Count == 0)
        {
            var browseBtn = CreateCompactButton(
                label: owner.L("extensions.browsePopular"),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerLoadRecommendedExtensionsFromUi(force: true),
                disabled: loading,
                new Text(owner.L("extensions.browsePopular")));
            browseBtn.Attributes["data-slot"] = "openvsx-browse-popular";

            target.Add(new Div
            {
                Class = "wb-ext-empty-rec",
                Children =
                [
                    new Text(owner.L("extensions.emptyRecommended")) { Class = "wb-ext-empty-rec-text" },
                    browseBtn,
                ],
            });
            return;
        }

        for (int i = 0; i < unInstalledRecs.Count; i++)
        {
            var ext = unInstalledRecs[i];
            var installed = catalog.FindExtension(ext.ExtensionId);
            bool trusted = installed is not null && owner.IsInstalledExtensionReady(installed);
            bool selected = string.Equals(activeDetailId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase);
            installingMap.TryGetValue(ext.ExtensionId, out var installingStatus);
            updatesMap.TryGetValue(ext.ExtensionId, out var updateSummary);
            updateCandidates.TryGetValue(ext.ExtensionId, out var unifiedUpdate);

            target.Add(BuildMarketplaceExtensionRow(
                owner,
                ext,
                installed,
                trusted,
                selected,
                installingStatus,
                updateSummary,
                unifiedUpdate));
        }
    }

    // ---- Section: Marketplace Search Results (#图1) ----

    private static void RenderMarketplaceSearchList(
        Workbench owner,
        NodeList target,
        IReadOnlyList<OpenVsxExtensionSummary> results,
        int? nextOffset,
        int offset,
        bool languagePacks,
        bool isSearching,
        bool hasSearched,
        string cleanQuery,
        ExtensionCatalogSnapshot catalog,
        string? activeDetailId,
        IReadOnlyDictionary<string, string> installingMap,
        IReadOnlyDictionary<string, OpenVsxExtensionSummary> updatesMap,
        IReadOnlyDictionary<string, ExtensionUpdateCandidate> updateCandidates)
    {
        if (results.Count == 0)
        {
            if (isSearching)
            {
                var loadingNode = new Text(owner.L("extensions.loadingMarketplace")) { Class = "wb-hint" };
                loadingNode.Attributes["data-slot"] = "openvsx-loading";
                target.Add(loadingNode);
            }
            else if (hasSearched)
            {
                var emptyNode = new Text(languagePacks ? owner.L("languagePack.marketplaceEmpty") : owner.L("extensions.searchEmpty", cleanQuery)) { Class = "wb-hint" };
                emptyNode.Attributes["data-slot"] = "openvsx-empty";
                target.Add(emptyNode);
            }
        }

        for (int i = 0; i < results.Count; i++)
        {
            var ext = results[i];
            var installed = catalog.FindExtension(ext.ExtensionId);
            bool trusted = installed is not null && owner.IsInstalledExtensionReady(installed);
            bool selected = string.Equals(activeDetailId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase);
            installingMap.TryGetValue(ext.ExtensionId, out var installingStatus);
            updatesMap.TryGetValue(ext.ExtensionId, out var updateSummary);
            updateCandidates.TryGetValue(ext.ExtensionId, out var unifiedUpdate);

            target.Add(BuildMarketplaceExtensionRow(
                owner,
                ext,
                installed,
                trusted,
                selected,
                installingStatus,
                updateSummary,
                unifiedUpdate));
        }

        if (offset > 0 || nextOffset.HasValue)
        {
            var pagerChildren = new NodeList();
            if (offset > 0)
            {
                int prevOffset = Math.Max(0, offset - 20);
                var prevBtn = CreateCompactButton(owner.L("extensions.previousPage"), "wb-ext-btn", () => owner.TriggerOpenVsxSearchFromUi(prevOffset), isSearching, new Text(owner.L("extensions.previousPage")));
                prevBtn.Attributes["data-slot"] = "openvsx-page-prev";
                pagerChildren.Add(prevBtn);
            }
            pagerChildren.Add(new Div { Class = "wb-fill" });
            if (nextOffset is int next)
            {
                var nextBtn = CreateCompactButton(owner.L("extensions.nextPage"), "wb-ext-btn", () => owner.TriggerOpenVsxSearchFromUi(next), isSearching, new Text(owner.L("extensions.nextPage")));
                nextBtn.Attributes["data-slot"] = "openvsx-page-next";
                pagerChildren.Add(nextBtn);
            }
            target.Add(new Div { Class = "wb-ext-pager", Children = pagerChildren });
        }
    }

    // ---- Official VS Code 3-line Marketplace Row (#图1 & #图2) ----

    private static Node BuildMarketplaceExtensionRow(
        Workbench owner,
        OpenVsxExtensionSummary ext,
        InstalledExtensionDescriptor? installed,
        bool isTrusted,
        bool isSelected,
        string? installingStatus,
        OpenVsxExtensionSummary? updateSummary,
        ExtensionUpdateCandidate? unifiedUpdate)
    {
        var captured = ext;
        var cachedIcon = owner.ResolveMarketplaceIconOnUi(ext.IconUrl, installed);
        var iconNode = ExtensionVisualAssets.BuildIconNode(cachedIcon, 42, "wb-ext-row-icon");

        // Line 1: Bold DisplayName + right-aligned cloud-download count + orange star rating
        var statsChildren = new NodeList();
        if (ext.DownloadCount > 0)
        {
            statsChildren.Add(new Svg(ExtensionVisualAssets.CloudDownloadIcon)
            {
                Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#9d9d9d;",
            });
            statsChildren.Add(new Text(FormatDownloadCount(ext.DownloadCount)) { Class = "wb-ext-row-stat" });
        }
        if (ext.AverageRating is > 0)
        {
            statsChildren.Add(new Svg(ExtensionVisualAssets.StarFilledIcon)
            {
                Style = "width:11px;height:11px;flex-shrink:0;pointer-events:none;color:#e89b3c;margin-left:3px;",
            });
            var ratingStr = ext.AverageRating.Value % 1.0 == 0
                ? ext.AverageRating.Value.ToString("0", CultureInfo.InvariantCulture)
                : ext.AverageRating.Value.ToString("0.0", CultureInfo.InvariantCulture);
            statsChildren.Add(new Text(ratingStr) { Class = "wb-ext-row-stat" });
        }

        var line1 = new Div
        {
            Class = "wb-ext-row-line1",
            Children =
            [
                new Text(ext.DisplayName) { Class = "wb-ext-row-name wb-truncate" },
                statsChildren.Count > 0 ? new Div { Class = "wb-ext-row-stats", Children = statsChildren } : null,
            ],
        };

        // Line 2: 1-line truncated description
        var line2 = new Text(string.IsNullOrWhiteSpace(ext.Description) ? ext.ExtensionId : ext.Description)
        {
            Class = "wb-ext-row-desc wb-truncate",
        };

        // Line 3: Verified badge + Publisher on left, compact VS Code blue "安装" button on right
        var pubChildren = new NodeList();
        if (ext.Verified)
        {
            var badge = new Svg(ExtensionVisualAssets.VerifiedBadgeIcon)
            {
                Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;",
            };
            badge.Attributes["data-slot"] = "openvsx-verified-badge";
            pubChildren.Add(badge);
        }
        pubChildren.Add(new Text(ext.Namespace) { Class = "wb-ext-row-publisher wb-truncate" });

        Node actionNode = BuildMarketplaceRowAction(owner, ext, installed, isTrusted, installingStatus, updateSummary, unifiedUpdate);

        var line3 = new Div
        {
            Class = "wb-ext-row-line3",
            Children =
            [
                new Div { Class = "wb-ext-row-pub-wrap", Children = pubChildren },
                new Div { Class = "wb-ext-row-actions", Children = [actionNode] },
            ],
        };

        var clickToggle = new Div
        {
            Class = isSelected ? "wb-ext-row wb-ext-row-selected" : "wb-ext-row",
            OnClick = _ => owner.OpenMarketplaceExtensionDetailOnUi(captured),
            Children =
            [
                iconNode,
                new Div
                {
                    Class = "wb-ext-row-info",
                    Children = [line1, line2, line3],
                },
            ],
        };
        clickToggle.Attributes["data-slot"] = "openvsx-item-toggle";

        var wrapper = new Div
        {
            Key = $"openvsx:{ext.ExtensionId}",
            Children = [clickToggle],
        };
        wrapper.Attributes["data-slot"] = "openvsx-item";
        wrapper.Attributes["data-extension-id"] = ext.ExtensionId;
        return wrapper;
    }

    private static Node BuildMarketplaceRowAction(
        Workbench owner,
        OpenVsxExtensionSummary ext,
        InstalledExtensionDescriptor? installed,
        bool isTrusted,
        string? installingStatus,
        OpenVsxExtensionSummary? updateSummary,
        ExtensionUpdateCandidate? unifiedUpdate)
    {
        if (!string.IsNullOrWhiteSpace(installingStatus))
        {
            var busyBtn = new Button
            {
                Class = "wb-button wb-ext-install-btn wb-ext-install-btn-busy",
                Disabled = true,
                Children = [new Text(installingStatus!)],
            };
            busyBtn.Attributes["type"] = "button";
            busyBtn.Attributes["data-slot"] = "openvsx-action-installing";
            return busyBtn;
        }

        bool languagePack = ext.AdvertisesWorkbenchLanguagePack;
        if (languagePack && installed is { IsLanguagePack: false })
            return new Text(owner.L("languagePack.marketplaceConflict")) { Class = "wb-ext-row-stat wb-truncate" };

        if (installed is null)
        {
            var ns = ext.Namespace;
            var name = ext.Name;
            var version = ext.Version;
            var btn = CreateCompactButton(
                label: languagePack ? owner.L("languagePack.marketplaceInstallNamed", ext.ExtensionId) : owner.L("extensions.installNamed", ext.ExtensionId),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerInstallFromOpenVsxUi(ns, name, version, requireWorkbenchLanguagePack: languagePack),
                disabled: false,
                new Text(languagePack ? owner.L("languagePack.marketplaceInstallCompact") : owner.L("extensions.install")));
            btn.Attributes["data-slot"] = "openvsx-action-install";
            return btn;
        }

        if (!installed.IsEnabled || !isTrusted)
        {
            var captured = installed;
            var btn = CreateCompactButton(
                label: installed.IsLanguagePack ? owner.L("languagePack.enableNamed", installed.ExtensionId) : owner.L("extensions.trustEnableNamed", installed.ExtensionId),
                cls: "wb-ext-install-btn",
                onClick: () => owner.RequestEnableInstalledExtensionOnUi(captured),
                disabled: false,
                new Text(installed.IsLanguagePack ? owner.L("languagePack.enable") : owner.L("extensions.trustEnable")));
            btn.Attributes["data-slot"] = installed.IsLanguagePack ? "enable-language-pack" : "openvsx-action-trust";
            return btn;
        }

        if (unifiedUpdate is not null)
        {
            var updId = unifiedUpdate.ExtensionId;
            var btn = CreateCompactButton(
                label: owner.L("extensions.updatingNamed", updId),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerUpdateSingleExtensionFromUi(updId),
                disabled: false,
                new Text(owner.L("extensions.update")));
            btn.Attributes["data-slot"] = "openvsx-action-update";
            return btn;
        }

        if (updateSummary is not null || OpenVsxRegistryClient.IsNewerVersion(installed.Version, ext.Version))
        {
            var targetVer = updateSummary?.Version ?? ext.Version;
            var ns = ext.Namespace;
            var name = ext.Name;
            var btn = CreateCompactButton(
                label: owner.L("extensions.updateNamedTo", ext.ExtensionId, targetVer),
                cls: "wb-ext-install-btn",
                onClick: () => owner.TriggerInstallFromOpenVsxUi(ns, name, targetVer),
                disabled: false,
                new Text(owner.L("extensions.update")));
            btn.Attributes["data-slot"] = "openvsx-action-update";
            return btn;
        }

        var gearBtn = Workbench.ActionButton(
            owner.L("extensions.installedNamed", installed.ExtensionId),
            "wb-ext-row-gear",
            () => owner.OpenInstalledExtensionDetailOnUi(installed),
            Workbench.Glyph(ArcIcons.Settings, 13));
        gearBtn.Attributes["data-slot"] = "openvsx-action-installed";
        return gearBtn;
    }

    private static List<InstalledExtensionDescriptor> FilterInstalledExtensions(
        Workbench owner,
        IReadOnlyList<InstalledExtensionDescriptor> all,
        ExtensionSidebarFilterMode mode,
        string keyword)
    {
        var list = new List<InstalledExtensionDescriptor>(all.Count);
        for (int i = 0; i < all.Count; i++)
        {
            var ext = all[i];
            bool trusted = owner.IsInstalledExtensionReady(ext);
            bool matchesMode = mode switch
            {
                ExtensionSidebarFilterMode.Enabled => ext.IsEnabled && trusted,
                ExtensionSidebarFilterMode.Disabled => !ext.IsEnabled || !trusted,
                ExtensionSidebarFilterMode.Outdated => owner.ShouldIncludeInstalledExtensionInCurrentFilterOnUi(ext),
                _ => true,
            };
            if (!matchesMode)
                continue;

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                bool hit = ext.ExtensionId.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                           (ext.DisplayName?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false) ||
                           (ext.Manifest.Description?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false) ||
                           ext.Publisher.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                if (!hit)
                    continue;
            }

            list.Add(ext);
        }
        return list;
    }

    private static Button CreateCompactButton(
        string label,
        string cls,
        Action onClick,
        bool disabled,
        params Node[] children)
    {
        var btn = new Button
        {
            Class = "wb-button " + cls,
            Disabled = disabled,
            OnClick = e =>
            {
                e.StopPropagation();
                if (!disabled)
                    onClick();
            },
            Children = [.. children],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["aria-label"] = label;
        btn.Attributes["title"] = label;
        return btn;
    }

    internal static string FormatDownloadCount(long count)
    {
        if (count >= 1_000_000)
        {
            double m = count / 1_000_000.0;
            return m >= 100
                ? string.Create(CultureInfo.InvariantCulture, $"{m:0}M")
                : string.Create(CultureInfo.InvariantCulture, $"{m:0.0}M");
        }
        if (count >= 1_000)
        {
            double k = count / 1_000.0;
            return k >= 10
                ? string.Create(CultureInfo.InvariantCulture, $"{k:0}K")
                : string.Create(CultureInfo.InvariantCulture, $"{k:0.#}K");
        }
        return count.ToString(CultureInfo.InvariantCulture);
    }
}
