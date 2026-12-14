using System.Globalization;
using AwA.Arc;
using AwA.Code.Core.Extensions;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// VS Code Dark Modern compact Open VSX Registry marketplace section for the Extensions sidebar.
/// Reuses existing <c>Workbench.css</c> tokens (<c>wb-ext-*</c>) plus self-contained inline layout styles
/// so it renders cleanly both standalone prior to Wave 8 wiring and inside the integrated Extensions sidebar.
/// </summary>
internal static class OpenVsxMarketplaceView
{
    private const int MaxReadmePreviewChars = 900;
    private const int MaxDisplayedVersions = 6;

    internal static void RenderSection(Workbench owner, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(body);

        var expanded = owner.OpenVsxSectionExpandedState.Value;
        var query = owner.OpenVsxSearchQueryState.Value;
        var sortBy = owner.OpenVsxSortByState.Value;
        var results = owner.OpenVsxSearchResultsState.Value;
        var totalSize = owner.OpenVsxTotalSizeState.Value;
        var offset = owner.OpenVsxOffsetState.Value;
        var isSearching = owner.OpenVsxSearchingState.Value;
        var hasSearched = owner.OpenVsxHasSearchedState.Value;
        var errorText = owner.OpenVsxErrorState.Value;
        var selectedId = owner.OpenVsxSelectedExtensionIdState.Value;
        var selectedDetail = owner.OpenVsxSelectedDetailState.Value;
        var selectedReadme = owner.OpenVsxSelectedReadmeState.Value;
        var detailLoading = owner.OpenVsxDetailLoadingState.Value;
        var installingMap = owner.OpenVsxInstallingStatusState.Value;
        var updatesMap = owner.OpenVsxAvailableUpdatesState.Value;
        var checkingUpdates = owner.OpenVsxCheckingUpdatesState.Value;
        var catalog = owner.ExtensionCatalogState.Value;
        var hostPlatform = owner.OpenVsxHostTargetPlatform;
        var sourceHost = Workbench.FormatOpenVsxSourceHost(owner.OpenVsxRegistryBaseUrl);

        // Curated local AwA.Extensions official catalog banner (if discovered).
        RenderOfficialCatalogSection(owner, body, catalog);

        // Collapsible section header with source hint & check-updates button.
        body.Add(BuildSectionHeader(owner, expanded, results.Count, updatesMap.Count, checkingUpdates));
        if (!expanded)
            return;

        if (isSearching || checkingUpdates)
            body.Add(WorkbenchMotion.BuildProgressBar("openvsx-progress", active: true));

        // Compact marketplace source hint strip ("Open VSX · open-vsx.org").
        var sourceRow = new Div
        {
            Class = "wb-openvsx-source",
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;padding:3px 10px 4px;font-size:11px;color:#969696;min-width:0;",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:5px;min-width:0;flex:1;",
                    Children =
                    [
                        Workbench.Glyph(ArcIcons.Globe, 12),
                        new Text($"Open VSX · {sourceHost}") { Class = "wb-truncate" },
                    ],
                },
                new Text(hostPlatform) { Style = "font-size:10px;color:#7e7e7e;flex-shrink:0;" },
            ],
        };
        sourceRow.Attributes["data-slot"] = "openvsx-source-hint";
        sourceRow.Attributes["data-registry-url"] = owner.OpenVsxRegistryBaseUrl;
        body.Add(sourceRow);

        // Search input (Enter + debounced search) + sleek icon search button.
        var searchInputAttrs = new AttributeDictionary
        {
            ["data-slot"] = "openvsx-search-input",
            ["aria-label"] = "搜索 Open VSX 扩展",
        };
        var searchInput = new AwA.Arc.Input
        {
            Size = ControlSize.Small,
            Class = "wb-search-input",
            Value = query,
            Placeholder = "搜索 Open VSX 扩展…",
            ValueChanged = owner.SetOpenVsxSearchQueryFromUi,
            OnSubmit = _ => owner.TriggerOpenVsxSearchFromUi(offset: 0),
            Rest = searchInputAttrs,
        };

        var searchBtn = CreateCompactButton(
            label: "搜索 Open VSX 扩展",
            cls: "wb-tool wb-openvsx-search-btn",
            onClick: () => owner.TriggerOpenVsxSearchFromUi(offset: 0),
            disabled: isSearching,
            extraStyle: "height:26px;width:26px;padding:0;justify-content:center;flex-shrink:0;",
            Workbench.Glyph(ArcIcons.Search, 13));
        searchBtn.Attributes["data-slot"] = "openvsx-search-button";

        var searchRow = new Div
        {
            Class = "wb-openvsx-search",
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;padding:2px 10px 5px;min-width:0;",
            Children =
            [
                new Div { Class = "wb-ext-input-wrap", Children = [searchInput] },
                searchBtn,
            ],
        };
        searchRow.Attributes["data-slot"] = "openvsx-search-bar";
        body.Add(searchRow);

        // Slim sort chips: 热门 / 评分 / 最新.
        var sortRow = new Div
        {
            Class = "wb-openvsx-sort",
            Style = "display:flex;flex-direction:row;align-items:center;gap:3px;padding:0 10px 5px;min-width:0;",
            Children =
            [
                new Text("排序") { Style = "font-size:11px;color:#7e7e7e;margin-right:2px;flex-shrink:0;" },
                BuildSortPill(owner, "热门", OpenVsxSortBy.DownloadCount, sortBy, "openvsx-sort-download"),
                BuildSortPill(owner, "评分", OpenVsxSortBy.AverageRating, sortBy, "openvsx-sort-rating"),
                BuildSortPill(owner, "最新", OpenVsxSortBy.Timestamp, sortBy, "openvsx-sort-timestamp"),
            ],
        };
        sortRow.Attributes["data-slot"] = "openvsx-sort-bar";
        body.Add(sortRow);

        // Available updates banner when updates were detected.
        if (updatesMap.Count > 0)
        {
            var updatesBanner = new Div
            {
                Class = "wb-ext-notice",
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;margin:0 10px 6px;padding:4px 8px;border-radius:3px;background:#1e2d3b;border:1px solid #2b4c6b;font-size:11px;color:#a7d5ff;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Download, 12),
                    new Text($"检测到 {updatesMap.Count} 个可扩展更新") { Class = "wb-truncate" },
                ],
            };
            updatesBanner.Attributes["data-slot"] = "openvsx-updates-banner";
            body.Add(updatesBanner);
        }

        // Error strip.
        if (!string.IsNullOrWhiteSpace(errorText))
        {
            var errorBox = new Div
            {
                Class = "wb-openvsx-error",
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;margin:0 10px 6px;padding:4px 8px;border-radius:3px;background:#3e1f1e;border:1px solid #7a3432;font-size:11px;color:#ffb8b3;min-width:0;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.CircleAlert, 13),
                    new Text(errorText) { Class = "wb-truncate", Style = "flex:1;min-width:0;" },
                    Workbench.ActionButton("关闭市场错误提示", "wb-close", owner.ClearOpenVsxErrorFromUi, Workbench.Glyph(ArcIcons.X, 12)),
                ],
            };
            errorBox.Attributes["data-slot"] = "openvsx-error";
            body.Add(errorBox);
        }

        // Searching progress strip.
        if (isSearching)
        {
            var loadingStrip = new Div
            {
                Class = "wb-ext-host",
                Style = "display:flex;flex-direction:row;align-items:center;gap:5px;margin:0 10px 6px;padding:4px 7px;border-radius:3px;background:#222223;border:1px solid #2b2b2b;font-size:11px;color:#b8b8b8;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.RefreshCw, 12),
                    new Text("正在从 Open VSX 获取扩展列表…") { Class = "wb-truncate" },
                ],
            };
            loadingStrip.Attributes["data-slot"] = "openvsx-loading";
            body.Add(loadingStrip);
        }

        // Empty states.
        if (results.Count == 0)
        {
            if (!isSearching)
            {
                if (hasSearched)
                {
                    var emptyNode = new Text("未找到匹配的 Open VSX 扩展。") { Class = "wb-hint" };
                    emptyNode.Attributes["data-slot"] = "openvsx-empty";
                    body.Add(emptyNode);
                }
                else
                {
                    var browseBtn = CreateCompactButton(
                        label: "浏览 Open VSX 热门扩展",
                        cls: "wb-ext-btn",
                        onClick: () => owner.TriggerOpenVsxSearchFromUi(offset: 0),
                        disabled: false,
                        Workbench.Glyph(ArcIcons.Package, 12),
                        new Text("浏览热门扩展"));
                    browseBtn.Attributes["data-slot"] = "openvsx-browse-popular";

                    var initialBox = new Div
                    {
                        Style = "display:flex;flex-direction:column;gap:6px;margin:2px 10px 8px;padding:8px;border-radius:4px;background:#1f1f20;border:1px solid #2b2b2b;",
                        Children =
                        [
                            new Text("输入关键词搜索 Open VSX 开源扩展，或直接浏览热门扩展。")
                            {
                                Style = "font-size:11px;color:#a0a0a0;line-height:1.4;",
                            },
                            browseBtn,
                        ],
                    };
                    initialBox.Attributes["data-slot"] = "openvsx-initial-prompt";
                    body.Add(initialBox);
                }
            }
            return;
        }

        // Summary count row.
        if (totalSize > 0)
        {
            var summaryRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:0 10px 4px;font-size:10px;color:#8e8e8e;",
                Children =
                [
                    new Text(string.Create(CultureInfo.InvariantCulture, $"第 {offset + 1}-{offset + results.Count} 项 · 共 {totalSize} 项")),
                ],
            };
            summaryRow.Attributes["data-slot"] = "openvsx-result-summary";
            body.Add(summaryRow);
        }

        // Result list items.
        for (int i = 0; i < results.Count; i++)
        {
            var ext = results[i];
            var installed = catalog.FindExtension(ext.ExtensionId);
            bool isTrusted = installed is not null && owner.IsInstalledExtensionTrusted(installed);
            bool isSelected = string.Equals(selectedId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase);
            installingMap.TryGetValue(ext.ExtensionId, out var installingStatus);
            updatesMap.TryGetValue(ext.ExtensionId, out var updateSummary);

            body.Add(BuildExtensionRow(
                owner,
                ext,
                installed,
                isTrusted,
                isSelected,
                isSelected ? selectedDetail : null,
                isSelected ? selectedReadme : null,
                isSelected && detailLoading,
                installingStatus,
                updateSummary,
                hostPlatform));
        }

        // Optional simple pagination controls when totalSize exceeds current page.
        if (offset > 0 || offset + results.Count < totalSize)
        {
            var pagerChildren = new NodeList();
            if (offset > 0)
            {
                int prevOffset = Math.Max(0, offset - 20);
                var prevBtn = CreateCompactButton("上一页", "wb-ext-btn", () => owner.TriggerOpenVsxSearchFromUi(prevOffset), isSearching, new Text("上一页"));
                prevBtn.Attributes["data-slot"] = "openvsx-page-prev";
                pagerChildren.Add(prevBtn);
            }
            pagerChildren.Add(new Div { Class = "wb-fill" });
            if (offset + results.Count < totalSize)
            {
                int nextOffset = offset + results.Count;
                var nextBtn = CreateCompactButton("下一页", "wb-ext-btn", () => owner.TriggerOpenVsxSearchFromUi(nextOffset), isSearching, new Text("下一页"));
                nextBtn.Attributes["data-slot"] = "openvsx-page-next";
                pagerChildren.Add(nextBtn);
            }

            body.Add(new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding:2px 10px 8px;",
                Children = pagerChildren,
            });
        }
    }

    private static Node BuildSectionHeader(
        Workbench owner,
        bool expanded,
        int resultCount,
        int updatesCount,
        bool checkingUpdates)
    {
        var toggleChevron = new Svg(ArcIcons.ChevronRight)
        {
            Style = WorkbenchMotion.ChevronStyle(expanded, 14, ArcThemeManager.MotionLevel),
        };
        var toggleChildren = new NodeList
        {
            toggleChevron,
            new Text("扩展市场") { Class = "wb-truncate", Style = "font-size:11px;font-weight:600;color:#cccccc;" },
        };

        if (resultCount > 0)
        {
            var badge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-muted",
                Children = [new Text(resultCount.ToString(CultureInfo.InvariantCulture))],
            };
            badge.Attributes["data-slot"] = "openvsx-count-badge";
            toggleChildren.Add(badge);
        }

        if (updatesCount > 0)
        {
            var updBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-warn",
                Children = [new Text($"{updatesCount} 可更新")],
            };
            updBadge.Attributes["data-slot"] = "openvsx-updates-badge";
            toggleChildren.Add(updBadge);
        }

        var toggleBtn = Workbench.ActionButton(
            "切换扩展市场折叠状态",
            "wb-scm-group-toggle",
            owner.ToggleOpenVsxSectionExpandedOnUi,
            [.. toggleChildren]);
        toggleBtn.Style = "flex:1;min-width:0;height:22px;padding:0 4px 0 6px;gap:4px;";
        toggleBtn.Attributes["aria-expanded"] = expanded ? "true" : "false";

        var checkUpdatesBtn = CreateCompactButton(
            label: checkingUpdates ? "正在检查 Open VSX 更新…" : "检查已安装扩展更新",
            cls: "wb-tool",
            onClick: owner.TriggerOpenVsxCheckUpdatesFromUi,
            disabled: checkingUpdates,
            Workbench.Glyph(ArcIcons.RefreshCw, 12));
        checkUpdatesBtn.Attributes["data-slot"] = "openvsx-check-updates";

        var header = new Div
        {
            Class = "wb-scm-group-header",
            Style = "display:flex;flex-direction:row;align-items:center;height:24px;padding-right:6px;margin-top:4px;border-top:1px solid #2b2b2b;min-width:0;",
            Children = [toggleBtn, checkUpdatesBtn],
        };
        header.Attributes["data-slot"] = "openvsx-section-header";
        header.Attributes["data-expanded"] = expanded ? "true" : "false";
        return header;
    }

    private static Node BuildSortPill(
        Workbench owner,
        string text,
        OpenVsxSortBy value,
        OpenVsxSortBy current,
        string slot)
    {
        bool active = current == value;
        var btn = Workbench.ActionButton(
            $"按{text}排序",
            active ? "wb-openvsx-sort-chip wb-openvsx-sort-chip-active" : "wb-openvsx-sort-chip",
            () => owner.SetOpenVsxSortByFromUi(value),
            new Text(text));
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["aria-pressed"] = active ? "true" : "false";
        return btn;
    }

    private static Node BuildExtensionRow(
        Workbench owner,
        OpenVsxExtensionSummary ext,
        InstalledExtensionDescriptor? installed,
        bool isTrusted,
        bool isSelected,
        OpenVsxExtensionDetail? detail,
        string? readme,
        bool detailLoading,
        string? installingStatus,
        OpenVsxExtensionSummary? updateSummary,
        string hostPlatform)
    {
        var captured = ext;
        var titleChildren = new NodeList
        {
            new Text(ext.DisplayName) { Class = "wb-ext-title wb-truncate" },
        };

        if (ext.Verified)
        {
            var verifiedBadge = new Div
            {
                Class = "wb-ext-badge wb-ext-badge-ok",
                Style = "display:flex;flex-direction:row;align-items:center;gap:2px;font-size:10px;padding:1px 4px;border-radius:3px;flex-shrink:0;",
                Children =
                [
                    Workbench.Glyph(ArcIcons.ShieldCheck, 10),
                    new Text("Verified"),
                ],
            };
            verifiedBadge.Attributes["data-slot"] = "openvsx-verified-badge";
            titleChildren.Add(verifiedBadge);
        }

        if (ext.Deprecated)
        {
            titleChildren.Add(new Text("已弃用") { Class = "wb-ext-badge wb-ext-badge-err" });
        }
        else if (ext.PreRelease)
        {
            titleChildren.Add(new Text("预发布") { Class = "wb-ext-badge wb-ext-badge-warn" });
        }

        titleChildren.Add(new Text($"v{ext.Version}") { Class = "wb-ext-ver" });

        var headerBtn = Workbench.ActionButton(
            $"查看扩展详情 {ext.ExtensionId}",
            "wb-openvsx-item-header",
            () => owner.ToggleOpenVsxExtensionDetailsFromUi(captured),
            [.. titleChildren]);
        headerBtn.Style = "display:flex;flex-direction:row;align-items:center;gap:5px;width:100%;min-width:0;padding:0;background:transparent;";
        headerBtn.Attributes["data-slot"] = "openvsx-item-toggle";
        headerBtn.Attributes["aria-expanded"] = isSelected ? "true" : "false";

        var cardChildren = new NodeList { headerBtn };

        if (!string.IsNullOrWhiteSpace(ext.Description))
        {
            cardChildren.Add(new Text(ext.Description)
            {
                Class = "wb-truncate",
                Style = "font-size:11px;color:#a8a8a8;",
            });
        }

        // Publisher + download count + rating + smart action button row.
        var metaLeftChildren = new NodeList
        {
            new Text(ext.Namespace) { Class = "wb-truncate", Style = "font-size:11px;color:#969696;" },
            new Text($"↓ {FormatDownloadCount(ext.DownloadCount)}") { Style = "font-size:10px;color:#8a8a8a;flex-shrink:0;" },
        };
        if (ext.AverageRating.HasValue)
        {
            metaLeftChildren.Add(new Text(string.Create(CultureInfo.InvariantCulture, $"★ {ext.AverageRating.Value:0.0}"))
            {
                Style = "font-size:10px;color:#e5c07b;flex-shrink:0;",
            });
        }

        var actionButton = BuildSmartActionButton(owner, ext, installed, isTrusted, installingStatus, updateSummary);

        var footerRow = new Div
        {
            Class = "wb-ext-meta",
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;margin-top:2px;min-width:0;",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;flex:1;",
                    Children = metaLeftChildren,
                },
                actionButton,
            ],
        };
        cardChildren.Add(footerRow);

        if (isSelected)
        {
            cardChildren.Add(BuildCompactDetailPanel(owner, ext, detail, readme, detailLoading, hostPlatform, !string.IsNullOrEmpty(installingStatus)));
        }

        var card = new Div
        {
            Key = "openvsx:" + ext.ExtensionId,
            Class = isSelected ? "wb-ext-card wb-openvsx-row wb-openvsx-row-selected" : "wb-ext-card wb-openvsx-row",
            Children = cardChildren,
        };
        card.Attributes["data-slot"] = "openvsx-item";
        card.Attributes["data-extension-id"] = ext.ExtensionId;
        card.Attributes["data-version"] = ext.Version;
        card.Attributes["data-verified"] = ext.Verified ? "true" : "false";
        return card;
    }

    private static Node BuildSmartActionButton(
        Workbench owner,
        OpenVsxExtensionSummary ext,
        InstalledExtensionDescriptor? installed,
        bool isTrusted,
        string? installingStatus,
        OpenVsxExtensionSummary? updateSummary)
    {
        if (!string.IsNullOrWhiteSpace(installingStatus))
        {
            var busyBtn = CreateCompactButton(
                label: $"{ext.ExtensionId} {installingStatus}",
                cls: "wb-ext-btn",
                onClick: static () => { },
                disabled: true,
                new Text(installingStatus));
            busyBtn.Attributes["data-slot"] = "openvsx-action-installing";
            return busyBtn;
        }

        if (installed is null)
        {
            var ns = ext.Namespace;
            var name = ext.Name;
            var version = ext.Version;
            var installBtn = CreateCompactButton(
                label: $"安装 {ext.ExtensionId}",
                cls: "wb-ext-btn wb-ext-btn-primary",
                onClick: () => owner.TriggerInstallFromOpenVsxUi(ns, name, version),
                disabled: false,
                new Text("安装"));
            installBtn.Attributes["data-slot"] = "openvsx-action-install";
            installBtn.Attributes["data-extension-id"] = ext.ExtensionId;
            return installBtn;
        }

        string latestVersion = updateSummary?.Version ?? ext.Version;
        bool hasUpdate = OpenVsxRegistryClient.IsNewerVersion(latestVersion, installed.Version);
        if (hasUpdate)
        {
            var ns = ext.Namespace;
            var name = ext.Name;
            var targetVer = latestVersion;
            var updateBtn = CreateCompactButton(
                label: $"更新 {ext.ExtensionId} 至 v{targetVer}",
                cls: "wb-ext-btn wb-ext-btn-primary",
                onClick: () => owner.TriggerInstallFromOpenVsxUi(ns, name, targetVer),
                disabled: false,
                new Text("更新"));
            updateBtn.Attributes["data-slot"] = "openvsx-action-update";
            updateBtn.Attributes["data-extension-id"] = ext.ExtensionId;
            return updateBtn;
        }

        if (!installed.IsEnabled || !isTrusted)
        {
            var capturedInstalled = installed;
            var trustBtn = CreateCompactButton(
                label: $"信任并启用 {ext.ExtensionId}",
                cls: "wb-ext-btn wb-ext-btn-primary",
                onClick: () => owner.OpenTrustPromptForInstalledExtensionOnUi(capturedInstalled),
                disabled: false,
                new Text("信任并启用"));
            trustBtn.Attributes["data-slot"] = "openvsx-action-trust";
            trustBtn.Attributes["data-extension-id"] = ext.ExtensionId;
            return trustBtn;
        }

        var installedBadge = new Div
        {
            Class = "wb-ext-badge wb-ext-badge-ok",
            Style = "display:flex;flex-direction:row;align-items:center;gap:3px;height:22px;padding:0 7px;border-radius:3px;font-size:11px;flex-shrink:0;",
            Children =
            [
                Workbench.Glyph(ArcIcons.Check, 11),
                new Text("已安装"),
            ],
        };
        installedBadge.Attributes["data-slot"] = "openvsx-action-installed";
        installedBadge.Attributes["data-extension-id"] = ext.ExtensionId;
        return installedBadge;
    }

    private static Node BuildCompactDetailPanel(
        Workbench owner,
        OpenVsxExtensionSummary summary,
        OpenVsxExtensionDetail? detail,
        string? readme,
        bool detailLoading,
        string hostPlatform,
        bool isInstalling)
    {
        var rows = new NodeList();

        if (detailLoading)
        {
            rows.Add(new Text("正在加载扩展详情与 README…") { Style = "font-size:11px;color:#9d9d9d;" });
        }
        else if (detail is null)
        {
            rows.Add(new Text("未能获取该扩展的详细元数据。") { Style = "font-size:11px;color:#a0a0a0;" });
        }
        else
        {
            // Target platform match row.
            var resolution = OpenVsxRegistryClient.ResolvePlatformDownload(detail, hostPlatform);
            var platformText = resolution.IsCompatible
                ? $"平台：{resolution.SelectedPlatform}（兼容 {hostPlatform}）"
                : $"平台不兼容：{resolution.RejectionReason ?? hostPlatform}";
            var platformNode = new Div
            {
                Style = resolution.IsCompatible
                    ? "display:flex;flex-direction:row;align-items:center;gap:4px;font-size:11px;color:#8be0a2;"
                    : "display:flex;flex-direction:row;align-items:center;gap:4px;font-size:11px;color:#ffaba5;",
                Children =
                [
                    Workbench.Glyph(resolution.IsCompatible ? ArcIcons.ShieldCheck : ArcIcons.TriangleAlert, 12),
                    new Text(platformText) { Class = "wb-truncate" },
                ],
            };
            platformNode.Attributes["data-slot"] = "openvsx-detail-platform";
            platformNode.Attributes["data-compatible"] = resolution.IsCompatible ? "true" : "false";
            rows.Add(platformNode);

            // Engine, license, dependencies metadata.
            if (!string.IsNullOrWhiteSpace(detail.EnginesVscode))
            {
                rows.Add(new Text($"引擎要求：vscode {detail.EnginesVscode}")
                {
                    Style = "font-size:11px;color:#b8b8b8;",
                });
            }

            if (!string.IsNullOrWhiteSpace(detail.License))
            {
                rows.Add(new Text($"许可证：{detail.License}")
                {
                    Style = "font-size:11px;color:#a8a8a8;",
                });
            }

            if (detail.Categories.Count > 0)
            {
                rows.Add(new Text($"分类：{string.Join(" / ", detail.Categories)}")
                {
                    Class = "wb-truncate",
                    Style = "font-size:11px;color:#a8a8a8;",
                });
            }

            var depsText = detail.Dependencies.Count > 0
                ? string.Join(", ", detail.Dependencies)
                : "无";
            rows.Add(new Text($"依赖：{depsText}")
            {
                Class = "wb-truncate",
                Style = "font-size:11px;color:#a8a8a8;",
            });

            if (detail.BundledExtensions.Count > 0)
            {
                rows.Add(new Text($"内置扩展包：{string.Join(", ", detail.BundledExtensions)}")
                {
                    Class = "wb-truncate",
                    Style = "font-size:11px;color:#a8a8a8;",
                });
            }

            if (!string.IsNullOrWhiteSpace(detail.Repository))
            {
                rows.Add(new Text($"仓库：{detail.Repository}")
                {
                    Class = "wb-truncate",
                    Style = "font-size:10px;color:#8c8c8c;",
                });
            }

            // Version list chips (skipping "latest" alias).
            var versionKeys = detail.AllVersions.Keys
                .Where(static k => !string.Equals(k, "latest", StringComparison.OrdinalIgnoreCase))
                .Take(MaxDisplayedVersions)
                .ToArray();
            if (versionKeys.Length > 0)
            {
                var chips = new NodeList();
                foreach (var ver in versionKeys)
                {
                    var capturedVer = ver;
                    var capturedNs = detail.Namespace;
                    var capturedName = detail.Name;
                    var chip = CreateCompactButton(
                        label: $"安装 {detail.ExtensionId} v{ver}",
                        cls: "wb-ext-btn",
                        onClick: () => owner.TriggerInstallFromOpenVsxUi(capturedNs, capturedName, capturedVer),
                        disabled: isInstalling || !resolution.IsCompatible,
                        extraStyle: "height:18px;padding:0 5px;font-size:10px;",
                        new Text($"v{ver}"));
                    chip.Attributes["data-slot"] = "openvsx-version-chip";
                    chip.Attributes["data-version"] = ver;
                    chips.Add(chip);
                }

                rows.Add(new Div
                {
                    Style = "display:flex;flex-direction:column;gap:3px;margin-top:2px;",
                    Children =
                    [
                        new Text("可用版本：") { Style = "font-size:10px;color:#8e8e8e;" },
                        new Div { Class = "wb-ext-actions", Children = chips },
                    ],
                });
            }

            // README summary block.
            if (!string.IsNullOrWhiteSpace(readme))
            {
                var excerpt = readme.Length > MaxReadmePreviewChars
                    ? readme[..MaxReadmePreviewChars].TrimEnd() + "\n…"
                    : readme;

                var readmeBox = new Div
                {
                    Style = "margin-top:3px;padding:6px;border-radius:3px;background:#181818;border:1px solid #2b2b2b;font-size:11px;color:#b8b8b8;white-space:pre-wrap;word-break:break-word;max-height:140px;overflow-y:auto;",
                    Children = [new Text(excerpt)],
                };
                readmeBox.Attributes["data-slot"] = "openvsx-detail-readme";
                rows.Add(readmeBox);
            }
        }

        var panel = new Div
        {
            Class = "wb-openvsx-detail",
            Style = "display:flex;flex-direction:column;gap:3px;margin-top:4px;padding-top:6px;border-top:1px solid #2b2b2b;min-width:0;",
            Children = rows,
        };
        panel.Attributes["data-slot"] = "openvsx-detail-panel";
        panel.Attributes["data-extension-id"] = summary.ExtensionId;
        return panel;
    }

    private static Button CreateCompactButton(
        string label,
        string cls,
        Action onClick,
        bool disabled,
        params Node[] children) =>
        CreateCompactButton(label, cls, onClick, disabled, extraStyle: null, children);

    private static Button CreateCompactButton(
        string label,
        string cls,
        Action onClick,
        bool disabled,
        string? extraStyle,
        params Node[] children)
    {
        var btn = Workbench.ActionButton(label, cls, disabled ? static () => { } : onClick, children);
        if (disabled)
        {
            btn.Attributes["aria-disabled"] = "true";
            btn.Style = string.IsNullOrEmpty(extraStyle)
                ? "opacity:0.55;cursor:default;"
                : extraStyle + "opacity:0.55;cursor:default;";
        }
        else if (!string.IsNullOrEmpty(extraStyle))
        {
            btn.Style = extraStyle;
        }
        return btn;
    }

    private static void RenderOfficialCatalogSection(
        Workbench owner,
        NodeList body,
        ExtensionCatalogSnapshot installedCatalog)
    {
        var official = owner.OfficialExtensionCatalogState.Value;
        if (official.Extensions.Count == 0)
            return;

        int enabledCount = 0;
        for (int i = 0; i < official.Extensions.Count; i++)
        {
            var entry = official.Extensions[i];
            var inst = installedCatalog.FindExtension(entry.Id);
            if (inst is { IsEnabled: true } && owner.IsInstalledExtensionTrusted(inst))
                enabledCount++;
        }

        // Deduplicate when every official AwA extension is already installed & enabled:
        // show a single slim muted 1-line summary instead of duplicating cards in the sidebar.
        if (enabledCount == official.Extensions.Count)
        {
            var slimSection = new Div
            {
                Key = "official-extensions-section",
                Class = "wb-official-ext-collapsed",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Sparkles, 12),
                    new Text("AwA 官方扩展 · 已安装") { Class = "wb-truncate" },
                    new Div { Class = "wb-fill" },
                    new Text(enabledCount.ToString(CultureInfo.InvariantCulture)) { Class = "wb-problem-count-badge" },
                ],
            };
            slimSection.Attributes["data-slot"] = "official-extensions-section";
            slimSection.Attributes["data-all-installed"] = "true";
            body.Add(slimSection);
            return;
        }

        var installingId = owner.OfficialExtensionInstallingIdState.Value;
        var cards = new NodeList
        {
            new Div
            {
                Class = "wb-official-ext-header",
                Children =
                [
                    Workbench.Glyph(ArcIcons.Sparkles, 13),
                    new Text("AwA 官方扩展") { Class = "wb-official-ext-title wb-truncate" },
                    new Div { Class = "wb-fill" },
                    new Text(official.Extensions.Count.ToString(CultureInfo.InvariantCulture)) { Class = "wb-problem-count-badge" },
                ],
            },
        };

        for (int i = 0; i < official.Extensions.Count; i++)
        {
            var entry = official.Extensions[i];
            var installed = installedCatalog.FindExtension(entry.Id);
            bool isEnabled = installed is { IsEnabled: true } && owner.IsInstalledExtensionTrusted(installed);
            if (isEnabled)
                continue;
            bool isInstalling = string.Equals(installingId, entry.Id, StringComparison.OrdinalIgnoreCase);

            Node actionNode;
            if (isInstalling)
            {
                var btn = CreateCompactButton(
                    label: $"正在安装 {entry.DisplayName}",
                    cls: "wb-ext-btn wb-ext-btn-primary",
                    onClick: static () => { },
                    disabled: true,
                    Workbench.Glyph(ArcIcons.LoaderCircle, 12),
                    new Text("安装中…"));
                btn.Attributes["data-slot"] = "official-ext-install";
                btn.Attributes["data-extension-id"] = entry.Id;
                actionNode = btn;
            }
            else if (isEnabled)
            {
                var badge = new Div
                {
                    Class = "wb-official-ext-installed",
                    Children =
                    [
                        Workbench.Glyph(ArcIcons.CircleCheck, 12),
                        new Text("已启用"),
                    ],
                };
                badge.Attributes["data-slot"] = "official-ext-enabled";
                badge.Attributes["data-extension-id"] = entry.Id;
                actionNode = badge;
            }
            else
            {
                var captured = entry;
                var label = installed is not null ? "信任并启用" : "一键安装并启用";
                var btn = CreateCompactButton(
                    label: $"{label} {entry.DisplayName}",
                    cls: "wb-ext-btn wb-ext-btn-primary",
                    onClick: () => owner.TriggerInstallOfficialExtensionFromUi(captured),
                    disabled: !entry.VsixExists || installingId is not null,
                    Workbench.Glyph(ArcIcons.Download, 12),
                    new Text(label));
                btn.Attributes["data-slot"] = "official-ext-install";
                btn.Attributes["data-extension-id"] = entry.Id;
                actionNode = btn;
            }

            var metaLine = string.Create(CultureInfo.InvariantCulture, $"v{entry.Version}");

            var card = new Div
            {
                Key = "official:" + entry.Id,
                Class = "wb-official-ext-card",
                Children =
                [
                    new Div
                    {
                        Class = "wb-official-ext-row",
                        Children =
                        [
                            new Text(entry.DisplayName) { Class = "wb-official-ext-name wb-truncate" },
                            new Text(metaLine) { Class = "wb-official-ext-meta" },
                        ],
                    },
                    new Div
                    {
                        Class = "wb-official-ext-actions",
                        Children = [actionNode],
                    },
                ],
            };
            card.Attributes["data-slot"] = "official-ext-card";
            card.Attributes["data-extension-id"] = entry.Id;
            if (!string.IsNullOrWhiteSpace(entry.Description))
                card.Attributes["title"] = entry.Description;
            cards.Add(card);
        }

        var section = new Div
        {
            Key = "official-extensions-section",
            Class = "wb-official-ext-section",
            Children = cards,
        };
        section.Attributes["data-slot"] = "official-extensions-section";
        body.Add(section);
    }

    internal static string FormatDownloadCount(long count)
    {
        if (count >= 1_000_000)
            return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000_000.0:0.0}M");
        if (count >= 1_000)
            return string.Create(CultureInfo.InvariantCulture, $"{count / 1_000.0:0.0}K");
        return count.ToString(CultureInfo.InvariantCulture);
    }
}
