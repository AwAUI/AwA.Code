using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI.UI;

namespace AwA.Code.Desktop;

internal enum ExtensionDetailSubTab
{
    Details = 0,
    Features = 1,
    Changelog = 2,
}

internal enum ExtensionSidebarFilterMode
{
    Default = 0,
    MarketplaceSearch = 1,
    Installed = 2,
    Enabled = 3,
    Disabled = 4,
    Outdated = 5,
    Recommended = 6,
    LanguagePacks = 7,
    Official = 8,
}

/// <summary>
/// Official VS Code-aligned Extensions Marketplace &amp; Extension Detail Editor Tab orchestration
/// for <see cref="Workbench"/>: manages the full-editor detail tab (<c>扩展: Name</c>),
/// unified search/filter syntax (<c>@installed</c>, <c>@outdated</c>, <c>@enabled</c>,
/// <c>@disabled</c>, <c>@sort:...</c>), collapsible Installed/Recommended sections,
/// and bounded async remote icon loading.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
public sealed partial class Workbench
{
    private readonly Lock extIconSync = new();
    private readonly HashSet<string> inFlightExtensionIcons = new(StringComparer.OrdinalIgnoreCase);

    private readonly State<bool> extensionDetailTabOpen = new(false);
    private readonly State<string?> extensionDetailExtensionId = new((string?)null);
    private readonly State<OpenVsxExtensionSummary?> extensionDetailSummary = new((OpenVsxExtensionSummary?)null);
    private readonly State<ExtensionDetailSubTab> extensionDetailSubTab = new(ExtensionDetailSubTab.Details);
    private readonly State<string?> openVsxSelectedChangelog = new((string?)null);
    private readonly State<int> extensionIconRevision = new(0);

    private readonly State<bool> extensionsInstalledSectionExpanded = new(true);
    private readonly State<bool> extensionsOfficialSectionExpanded = new(true);
    private readonly State<bool> extensionsRecommendedSectionExpanded = new(true);
    private readonly State<bool> extensionsFilterMenuOpen = new(false);
    private readonly State<bool> extensionsMoreMenuOpen = new(false);
    private readonly State<string?> extensionsManageMenuTargetId = new((string?)null);
    private readonly State<bool> extensionDetailVersionMenuOpen = new(false);

    private readonly State<IReadOnlyList<OpenVsxExtensionSummary>> openVsxRecommendedResults =
        new(Array.Empty<OpenVsxExtensionSummary>());
    private readonly State<bool> openVsxRecommendedLoading = new(false);
    private int openVsxRecommendedRequested;

    // ---- Reactive accessors for sidebar & detail editor ----
    internal State<bool> ExtensionDetailTabOpenState => extensionDetailTabOpen;
    internal State<string?> ExtensionDetailExtensionIdState => extensionDetailExtensionId;
    internal State<OpenVsxExtensionSummary?> ExtensionDetailSummaryState => extensionDetailSummary;
    internal State<ExtensionDetailSubTab> ExtensionDetailSubTabState => extensionDetailSubTab;
    internal State<string?> OpenVsxSelectedChangelogState => openVsxSelectedChangelog;
    internal State<int> ExtensionIconRevisionState => extensionIconRevision;

    internal State<bool> ExtensionsInstalledSectionExpandedState => extensionsInstalledSectionExpanded;
    internal State<bool> ExtensionsOfficialSectionExpandedState => extensionsOfficialSectionExpanded;
    internal State<bool> ExtensionsRecommendedSectionExpandedState => extensionsRecommendedSectionExpanded;
    internal State<bool> ExtensionsFilterMenuOpenState => extensionsFilterMenuOpen;
    internal State<bool> ExtensionsMoreMenuOpenState => extensionsMoreMenuOpen;
    internal State<string?> ExtensionsManageMenuTargetIdState => extensionsManageMenuTargetId;
    internal State<bool> ExtensionDetailVersionMenuOpenState => extensionDetailVersionMenuOpen;
    internal State<IReadOnlyList<OpenVsxExtensionSummary>> OpenVsxRecommendedResultsState => openVsxRecommendedResults;
    internal State<bool> OpenVsxRecommendedLoadingState => openVsxRecommendedLoading;

    public bool IsExtensionDetailTabOpen => extensionDetailTabOpen.Peek();
    public string? ActiveExtensionDetailId => extensionDetailExtensionId.Peek();

    // ---- Detail Editor Tab host & lifecycle ----

    internal Node BuildExtensionDetailTabHostOnUi() => ExtensionDetailEditorView.BuildTabHost(this);

    internal void OpenMarketplaceExtensionDetailOnUi(OpenVsxExtensionSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        EnsureOpenVsxLifecycleHooked();

        CloseCompetingEditorSpecialTabsForExtensionDetailOnUi();
        CloseExtensionsMenusOnUi();

        bool sameExt = string.Equals(extensionDetailExtensionId.Peek(), summary.ExtensionId, StringComparison.OrdinalIgnoreCase);
        extensionDetailExtensionId.Value = summary.ExtensionId;
        extensionDetailSummary.Value = summary;
        officialExtensionSelectedEntry.Value = officialExtensionCatalog.Peek().FindById(summary.ExtensionId);
        if (!sameExt)
        {
            extensionDetailSubTab.Value = ExtensionDetailSubTab.Details;
            openVsxSelectedChangelog.Value = null;
            officialExtensionSelectedReadme.Value = null;
            officialExtensionDetailLoading.Value = false;
        }
        extensionDetailVersionMenuOpen.Value = false;
        extensionDetailTabOpen.Value = true;

        openVsxSelectedExtensionId.Value = summary.ExtensionId;
        EnsureRemoteIconLoadedOnUi(summary.IconUrl);

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "openvsx.select_detail",
            async ct =>
            {
                try
                {
                    await SelectOpenVsxExtensionAsync(summary.Namespace, summary.Name, ct,
                        version: summary.AdvertisesWorkbenchLanguagePack ? summary.Version : null).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    internal void OpenInstalledExtensionDetailOnUi(InstalledExtensionDescriptor ext)
    {
        ArgumentNullException.ThrowIfNull(ext);
        EnsureOpenVsxLifecycleHooked();

        CloseCompetingEditorSpecialTabsForExtensionDetailOnUi();
        CloseExtensionsMenusOnUi();

        bool sameExt = string.Equals(extensionDetailExtensionId.Peek(), ext.ExtensionId, StringComparison.OrdinalIgnoreCase);
        extensionDetailExtensionId.Value = ext.ExtensionId;
        officialExtensionSelectedEntry.Value = officialExtensionCatalog.Peek().FindById(ext.ExtensionId);
        if (!sameExt)
        {
            extensionDetailSubTab.Value = ExtensionDetailSubTab.Details;
            openVsxSelectedDetail.Value = null;
            openVsxSelectedReadme.Value = null;
            openVsxSelectedChangelog.Value = null;
            officialExtensionSelectedReadme.Value = null;
            officialExtensionDetailLoading.Value = false;
        }
        extensionDetailVersionMenuOpen.Value = false;
        extensionDetailTabOpen.Value = true;
        openVsxSelectedExtensionId.Value = ext.ExtensionId;

        // If we already have a summary from search/recommended/updates, preserve it for download/rating stats.
        var knownSummary = FindKnownMarketplaceSummary(ext.ExtensionId);
        extensionDetailSummary.Value = knownSummary;
        if (knownSummary?.IconUrl is { } iconUrl)
            EnsureRemoteIconLoadedOnUi(iconUrl);

        // Best-effort background enrichment from Open VSX when running interactively (not ephemeral offline tests).
        if (!string.IsNullOrWhiteSpace(ext.Publisher) &&
            !string.IsNullOrWhiteSpace(ext.Name) &&
            (testingOpenVsxClient is not null || !options.OwnsEphemeralProfile))
        {
            var pub = ext.Publisher;
            var name = ext.Name;
            Tasks.Run(
                DiagnosticCategories.ExtensionHost,
                "openvsx.enrich_installed_detail",
                async ct =>
                {
                    try
                    {
                        await SelectOpenVsxExtensionAsync(pub, name, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Local installed detail remains fully usable offline.
                    }
                },
                epoch: WindowEpoch);
        }
    }

    internal void OpenOfficialExtensionDetailOnUi(OfficialExtensionCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        EnsureOpenVsxLifecycleHooked();

        CloseCompetingEditorSpecialTabsForExtensionDetailOnUi();
        CloseExtensionsMenusOnUi();

        bool sameExt = string.Equals(extensionDetailExtensionId.Peek(), entry.Id, StringComparison.OrdinalIgnoreCase);
        extensionDetailExtensionId.Value = entry.Id;
        officialExtensionSelectedEntry.Value = entry;
        extensionDetailSummary.Value = null;
        if (!sameExt)
        {
            extensionDetailSubTab.Value = ExtensionDetailSubTab.Details;
            openVsxSelectedDetail.Value = null;
            openVsxSelectedReadme.Value = null;
            openVsxSelectedChangelog.Value = null;
            officialExtensionSelectedReadme.Value = null;
        }
        extensionDetailVersionMenuOpen.Value = false;
        extensionDetailTabOpen.Value = true;
        openVsxSelectedExtensionId.Value = entry.Id;
        EnsureOfficialExtensionIconLoadedOnUi(entry);

        var targetId = entry.Id;
        var localReadmePath = entry.LocalReadmePath;
        var readmeUrl = entry.ReadmeUrl;

        if (!string.IsNullOrWhiteSpace(localReadmePath) && File.Exists(localReadmePath))
        {
            try
            {
                officialExtensionSelectedReadme.Value = File.ReadAllText(localReadmePath);
                officialExtensionDetailLoading.Value = false;
                return;
            }
            catch
            {
            }
        }

        if (string.IsNullOrWhiteSpace(readmeUrl) || !ShouldFetchRemoteOfficialCatalog())
        {
            officialExtensionDetailLoading.Value = false;
            return;
        }

        officialExtensionDetailLoading.Value = true;
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "official_catalog.fetch_readme",
            async ct =>
            {
                try
                {
                    var client = ResolveOfficialCatalogClient();
                    var markdown = await client.FetchTextAsync(readmeUrl, maxChars: 65536, ct).ConfigureAwait(false);
                    await ApplyOpenVsxUiUpdateAsync(() =>
                    {
                        if (string.Equals(extensionDetailExtensionId.Peek(), targetId, StringComparison.OrdinalIgnoreCase))
                        {
                            officialExtensionSelectedReadme.Value = markdown;
                            officialExtensionDetailLoading.Value = false;
                        }
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    await ApplyOpenVsxUiUpdateAsync(() =>
                    {
                        if (string.Equals(extensionDetailExtensionId.Peek(), targetId, StringComparison.OrdinalIgnoreCase))
                            officialExtensionDetailLoading.Value = false;
                    }, CancellationToken.None).ConfigureAwait(false);
                }
            },
            epoch: WindowEpoch);
    }

    public void CloseExtensionDetailTabOnUi()
    {
        if (extensionDetailTabOpen.Peek())
            extensionDetailTabOpen.Value = false;
        extensionDetailVersionMenuOpen.Value = false;
    }

    internal void SetExtensionDetailSubTabOnUi(ExtensionDetailSubTab subTab)
    {
        extensionDetailSubTab.Value = subTab;
        extensionDetailVersionMenuOpen.Value = false;
    }

    internal void ToggleExtensionDetailVersionMenuOnUi() =>
        extensionDetailVersionMenuOpen.Value = !extensionDetailVersionMenuOpen.Peek();

    private void CloseCompetingEditorSpecialTabsForExtensionDetailOnUi()
    {
        CloseManageMenuOnUi();
        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus: false);

        if (settingsModalOpen.Peek())
            settingsModalOpen.Value = false;
        if (settingsEditorTabOpen.Peek())
            CloseSettingsEditorTabOnUi();
        if (keybindingsEditorTabOpen.Peek())
            CloseKeybindingsEditorTabOnUi();
        if (gitGraphOpen.Peek())
            CloseGitGraphOnUi();
        if (gitDiff.Peek() is not null)
            CloseGitDiff();
    }

    // ---- Sidebar section & menu actions ----

    internal void ToggleExtensionsInstalledSectionOnUi() =>
        extensionsInstalledSectionExpanded.Value = !extensionsInstalledSectionExpanded.Peek();

    internal void ToggleExtensionsOfficialSectionOnUi()
    {
        bool next = !extensionsOfficialSectionExpanded.Peek();
        extensionsOfficialSectionExpanded.Value = next;
        if (next && officialExtensionCatalog.Peek().Extensions.Count == 0 && !officialExtensionCatalogLoading.Peek())
            TriggerLoadOfficialExtensionsFromUi(force: false);
    }

    internal void ToggleExtensionsRecommendedSectionOnUi()
    {
        bool next = !extensionsRecommendedSectionExpanded.Peek();
        extensionsRecommendedSectionExpanded.Value = next;
        if (next && openVsxRecommendedResults.Peek().Count == 0 && !openVsxRecommendedLoading.Peek())
            TriggerLoadRecommendedExtensionsFromUi(force: false);
    }

    internal void ToggleExtensionsFilterMenuOnUi()
    {
        bool next = !extensionsFilterMenuOpen.Peek();
        extensionsFilterMenuOpen.Value = next;
        if (next)
        {
            extensionsMoreMenuOpen.Value = false;
            extensionsManageMenuTargetId.Value = null;
        }
    }

    internal void ToggleExtensionsMoreMenuOnUi()
    {
        bool next = !extensionsMoreMenuOpen.Peek();
        extensionsMoreMenuOpen.Value = next;
        if (next)
        {
            extensionsFilterMenuOpen.Value = false;
            extensionsManageMenuTargetId.Value = null;
        }
    }

    internal void ToggleInstalledExtensionManageMenuOnUi(string extensionId)
    {
        var current = extensionsManageMenuTargetId.Peek();
        extensionsManageMenuTargetId.Value = string.Equals(current, extensionId, StringComparison.OrdinalIgnoreCase)
            ? null
            : extensionId;
        extensionsFilterMenuOpen.Value = false;
        extensionsMoreMenuOpen.Value = false;
    }

    internal void CloseExtensionsMenusOnUi()
    {
        if (extensionsFilterMenuOpen.Peek())
            extensionsFilterMenuOpen.Value = false;
        if (extensionsMoreMenuOpen.Peek())
            extensionsMoreMenuOpen.Value = false;
        if (extensionsManageMenuTargetId.Peek() is not null)
            extensionsManageMenuTargetId.Value = null;
    }

    // ---- Unified VS Code Search Query Parsing & Execution ----

    internal static (ExtensionSidebarFilterMode Mode, string CleanQuery, OpenVsxSortBy? ExplicitSort) ParseExtensionSearchQuery(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return (ExtensionSidebarFilterMode.Default, string.Empty, null);

        var trimmed = rawQuery.Trim();
        var tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ExtensionSidebarFilterMode mode = ExtensionSidebarFilterMode.MarketplaceSearch;
        OpenVsxSortBy? sort = null;
        var remaining = new List<string>(tokens.Length);

        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (string.Equals(token, "@installed", StringComparison.OrdinalIgnoreCase))
            {
                mode = ExtensionSidebarFilterMode.Installed;
            }
            else if (string.Equals(token, "@enabled", StringComparison.OrdinalIgnoreCase))
            {
                mode = ExtensionSidebarFilterMode.Enabled;
            }
            else if (string.Equals(token, "@disabled", StringComparison.OrdinalIgnoreCase))
            {
                mode = ExtensionSidebarFilterMode.Disabled;
            }
            else if (string.Equals(token, "@outdated", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "@updates", StringComparison.OrdinalIgnoreCase))
            {
                mode = ExtensionSidebarFilterMode.Outdated;
            }
            else if (string.Equals(token, "@languagepacks", StringComparison.OrdinalIgnoreCase))
            {
                mode = ExtensionSidebarFilterMode.LanguagePacks;
            }
            else if (string.Equals(token, "@recommended", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "@popular", StringComparison.OrdinalIgnoreCase))
            {
                mode = ExtensionSidebarFilterMode.Recommended;
            }
            else if (string.Equals(token, "@official", StringComparison.OrdinalIgnoreCase))
            {
                mode = ExtensionSidebarFilterMode.Official;
            }
            else if (string.Equals(token, "@sort:installs", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "@sort:popular", StringComparison.OrdinalIgnoreCase))
            {
                sort = OpenVsxSortBy.DownloadCount;
            }
            else if (string.Equals(token, "@sort:rating", StringComparison.OrdinalIgnoreCase))
            {
                sort = OpenVsxSortBy.AverageRating;
            }
            else if (string.Equals(token, "@sort:publishedDate", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "@sort:updateDate", StringComparison.OrdinalIgnoreCase))
            {
                sort = OpenVsxSortBy.Timestamp;
            }
            else if (string.Equals(token, "@sort:relevance", StringComparison.OrdinalIgnoreCase))
            {
                sort = OpenVsxSortBy.Relevance;
            }
            else
            {
                remaining.Add(token);
            }
        }

        var clean = string.Join(' ', remaining);
        return (mode, clean, sort);
    }

    internal void ApplyExtensionSearchPresetFromUi(string presetQuery)
    {
        CloseExtensionsMenusOnUi();
        var (mode, _, explicitSort) = ParseExtensionSearchQuery(presetQuery);
        openVsxSearchQuery.Value = presetQuery;
        ResetOpenVsxSearchPageOnUi();

        if (explicitSort is { } s)
            openVsxSortBy.Value = s;
        else if (mode == ExtensionSidebarFilterMode.LanguagePacks)
            openVsxSortBy.Value = OpenVsxSortBy.Relevance;

        if (mode == ExtensionSidebarFilterMode.Outdated)
        {
            extensionOutdatedFilterActive.Value = true;
            if (extensionUpdateCandidates.Peek().Count == 0 && !openVsxCheckingUpdates.Peek())
                TriggerCheckAllExtensionUpdatesFromUi();
            return;
        }

        extensionOutdatedFilterActive.Value = false;

        if (mode is ExtensionSidebarFilterMode.Installed or ExtensionSidebarFilterMode.Enabled or ExtensionSidebarFilterMode.Disabled)
            return;

        if (mode == ExtensionSidebarFilterMode.Recommended)
        {
            TriggerLoadRecommendedExtensionsFromUi(force: false);
            return;
        }

        if (mode == ExtensionSidebarFilterMode.Official)
        {
            if (officialExtensionCatalog.Peek().Extensions.Count == 0)
                TriggerLoadOfficialExtensionsFromUi(force: false);
            return;
        }

        if (IsMarketplaceSearchMode(mode))
            TriggerOpenVsxSearchFromUi(offset: 0, sortOverride: explicitSort);
    }

    internal void ClearUnifiedExtensionSearchFromUi()
    {
        CloseExtensionsMenusOnUi();
        openVsxSearchQuery.Value = string.Empty;
        extensionOutdatedFilterActive.Value = false;
        ResetOpenVsxSearchPageOnUi();
    }

    internal void EnsureRecommendedExtensionsLoadedOnUi()
    {
        // Only auto-fetch on real desktop sessions (never surprise offline unit tests with live HTTP).
        if (options.OwnsEphemeralProfile && testingOpenVsxClient is null)
            return;
        if (Interlocked.Exchange(ref openVsxRecommendedRequested, 1) != 0)
            return;

        TriggerLoadRecommendedExtensionsFromUi(force: false);
    }

    internal void TriggerLoadRecommendedExtensionsFromUi(bool force)
    {
        EnsureOpenVsxLifecycleHooked();
        if (!force && (openVsxRecommendedLoading.Peek() || openVsxRecommendedResults.Peek().Count > 0))
            return;

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "openvsx.recommended",
            async ct =>
            {
                try
                {
                    await LoadRecommendedOpenVsxAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    private async Task LoadRecommendedOpenVsxAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return;

        await ApplyOpenVsxUiUpdateAsync(() => openVsxRecommendedLoading.Value = true, ct).ConfigureAwait(false);
        try
        {
            var client = ResolveOpenVsxClient();
            var res = await client.SearchAsync(
                query: string.Empty,
                sortBy: OpenVsxSortBy.DownloadCount,
                size: 16,
                offset: 0,
                targetPlatform: null,
                ct: ct).ConfigureAwait(false);

            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                var recommended = WithoutOfficialNamespace(res.Extensions);
                openVsxRecommendedResults.Value = recommended;
                openVsxRecommendedLoading.Value = false;
                for (int i = 0; i < recommended.Count; i++)
                    EnsureRemoteIconLoadedOnUi(recommended[i].IconUrl);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ApplyOpenVsxUiUpdateAsync(() => openVsxRecommendedLoading.Value = false, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await ApplyOpenVsxUiUpdateAsync(() => openVsxRecommendedLoading.Value = false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal void RefreshAllExtensionsAndMarketplaceFromUi()
    {
        CloseExtensionsMenusOnUi();
        RunExtensionAction(
            () => extensions.InitializeAsync(),
            snapshot =>
            {
                extensionCatalog.Value = extensions.ProjectDisplayCatalog(snapshot);
                extensionHostStatus.Value = extensions.GetStatusSnapshot();
                SyncExtensionConfigurationSchemas(snapshot);
                commandService?.SyncContributions();
            });

        var (mode, _, explicitSort) = ParseExtensionSearchQuery(openVsxSearchQuery.Peek());
        if (IsMarketplaceSearchMode(mode))
            TriggerOpenVsxSearchFromUi(offset: 0, sortOverride: explicitSort);
        else if (!options.OwnsEphemeralProfile || testingOpenVsxClient is not null)
        {
            TriggerLoadRecommendedExtensionsFromUi(force: true);
        }

        TriggerLoadOfficialExtensionsFromUi(force: true);
    }

    internal CachedExtensionIcon? ResolveOfficialExtensionIconOnUi(
        OfficialExtensionCatalogEntry entry,
        InstalledExtensionDescriptor? installed = null)
    {
        _ = extensionIconRevision.Value;

        if (installed is not null)
        {
            var localMeta = ExtensionVisualAssets.GetOrLoadLocalMetadata(installed);
            if (!string.IsNullOrWhiteSpace(localMeta.IconFilePath))
            {
                var installedIcon = ExtensionVisualAssets.GetOrLoadLocalIcon(localMeta.IconFilePath);
                if (installedIcon is not null)
                    return installedIcon;
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.LocalIconPath))
        {
            var localIcon = ExtensionVisualAssets.GetOrLoadLocalIcon(entry.LocalIconPath);
            if (localIcon is not null)
                return localIcon;
        }

        if (string.IsNullOrWhiteSpace(entry.IconUrl))
            return null;

        if (ExtensionVisualAssets.TryGetCachedIcon(entry.IconUrl, out var cached))
            return cached;

        EnsureOfficialExtensionIconLoadedOnUi(entry);
        return null;
    }

    internal void EnsureOfficialExtensionIconLoadedOnUi(OfficialExtensionCatalogEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.LocalIconPath) && File.Exists(entry.LocalIconPath))
            return;

        var iconUrl = entry.IconUrl;
        if (string.IsNullOrWhiteSpace(iconUrl))
            return;
        if (!ShouldFetchRemoteOfficialCatalog())
            return;
        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return;
        if (ExtensionVisualAssets.TryGetCachedIcon(iconUrl, out _))
            return;

        lock (extIconSync)
        {
            if (!inFlightExtensionIcons.Add(iconUrl))
                return;
        }

        var capturedUrl = iconUrl;
        EnsureOpenVsxLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "official_catalog.fetch_icon",
            async ct =>
            {
                try
                {
                    var client = ResolveOfficialCatalogClient();
                    var bytes = await client.FetchIconBytesAsync(capturedUrl, ct: ct).ConfigureAwait(false);
                    var stored = ExtensionVisualAssets.StoreIconBytes(capturedUrl, bytes);
                    if (stored is not null)
                    {
                        await ApplyOpenVsxUiUpdateAsync(
                            () => extensionIconRevision.Value = extensionIconRevision.Peek() + 1,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch
                {
                    ExtensionVisualAssets.StoreIconBytes(capturedUrl, null);
                }
                finally
                {
                    lock (extIconSync)
                        inFlightExtensionIcons.Remove(capturedUrl);
                }
            },
            epoch: WindowEpoch);
    }

    // ---- Async Remote Icon Loader (bounded & deduplicated) ----

    internal CachedExtensionIcon? ResolveMarketplaceIconOnUi(string? iconUrl, InstalledExtensionDescriptor? installed = null)
    {
        // Subscribe reactively to icon loads so images pop in as soon as fetched.
        _ = extensionIconRevision.Value;

        if (installed is not null)
        {
            var localMeta = ExtensionVisualAssets.GetOrLoadLocalMetadata(installed);
            if (!string.IsNullOrWhiteSpace(localMeta.IconFilePath))
            {
                var localIcon = ExtensionVisualAssets.GetOrLoadLocalIcon(localMeta.IconFilePath);
                if (localIcon is not null)
                    return localIcon;
            }
        }

        if (string.IsNullOrWhiteSpace(iconUrl))
            return null;

        if (ExtensionVisualAssets.TryGetCachedIcon(iconUrl, out var cached))
            return cached;

        EnsureRemoteIconLoadedOnUi(iconUrl);
        return null;
    }

    internal void EnsureRemoteIconLoadedOnUi(string? iconUrl)
    {
        if (string.IsNullOrWhiteSpace(iconUrl))
            return;
        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return;
        if (ExtensionVisualAssets.TryGetCachedIcon(iconUrl, out _))
            return;

        lock (extIconSync)
        {
            if (!inFlightExtensionIcons.Add(iconUrl))
                return;
        }

        var capturedUrl = iconUrl;
        EnsureOpenVsxLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "openvsx.fetch_icon",
            async ct =>
            {
                try
                {
                    var client = ResolveOpenVsxClient();
                    var bytes = await client.FetchIconBytesAsync(capturedUrl, ct: ct).ConfigureAwait(false);
                    var stored = ExtensionVisualAssets.StoreIconBytes(capturedUrl, bytes);
                    if (stored is not null)
                    {
                        await ApplyOpenVsxUiUpdateAsync(
                            () => extensionIconRevision.Value = extensionIconRevision.Peek() + 1,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch
                {
                    ExtensionVisualAssets.StoreIconBytes(capturedUrl, null);
                }
                finally
                {
                    lock (extIconSync)
                        inFlightExtensionIcons.Remove(capturedUrl);
                }
            },
            epoch: WindowEpoch);
    }

    internal OpenVsxExtensionSummary? FindKnownMarketplaceSummary(string extensionId)
    {
        var search = openVsxSearchResults.Peek();
        for (int i = 0; i < search.Count; i++)
        {
            if (string.Equals(search[i].ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase))
                return search[i];
        }

        var rec = openVsxRecommendedResults.Peek();
        for (int i = 0; i < rec.Count; i++)
        {
            if (string.Equals(rec[i].ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase))
                return rec[i];
        }

        if (openVsxAvailableUpdates.Peek().TryGetValue(extensionId, out var upd))
            return upd;

        return null;
    }

    internal void TriggerDisableInstalledExtensionFromUi(string extensionId)
    {
        CloseExtensionsMenusOnUi();
        RunExtensionAction(() => extensions.DisableAsync(extensionId), r => ApplyDisableResultOnUi(extensionId, r));
    }

    internal void TriggerUninstallInstalledExtensionFromUi(string extensionId)
    {
        CloseExtensionsMenusOnUi();
        RunExtensionAction(() => extensions.UninstallAsync(extensionId), r => ApplyUninstallResultOnUi(extensionId, r));
    }

    internal void TriggerRollbackInstalledExtensionFromUi(string extensionId)
    {
        CloseExtensionsMenusOnUi();
        RunExtensionAction(() => extensions.RollbackAsync(extensionId), ApplyRollbackResultOnUi);
    }

    internal void TriggerUpgradeInstalledExtensionFromUi(string extensionId)
    {
        CloseExtensionsMenusOnUi();
        PickVsixPackage(extensionId);
    }

    internal EditorTab[] OpenEditorTabsSnapshotForSpecialTabHost() => tabs.Value;

    internal void ActivateCodeTabFromExtensionDetailOnUi(EditorTab openTab)
    {
        CloseExtensionDetailTabOnUi();
        Activate(openTab);
    }

    internal void OpenExternalUrlFromExtensionDetailOnUi(string url) => OpenExternalUrlOnUi(url);
}
