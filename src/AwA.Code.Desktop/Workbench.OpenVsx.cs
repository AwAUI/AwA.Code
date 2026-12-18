using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Track P7-OPENVSX Workbench partial: owns the Open VSX Registry client lifecycle,
/// monotonic out-of-order-safe search orchestration, extension detail/README inspection,
/// SHA-256 verified VSIX download into an isolated profile cache, delegation to existing
/// <see cref="InstallVsixAsync"/> / <see cref="UpgradeExtensionAsync"/> (preserving default-disabled
/// explicit-trust security), update checking, and Wave 8 sidebar/teardown hooks.
/// </summary>
public sealed partial class Workbench
{
    public const string OpenVsxUrlSettingKey = "awacode.extensions.openVsxUrl";
    private const int OpenVsxSearchDebounceMs = 250;
    private const string OpenVsxCacheDirectoryName = ".openvsx-cache";

    private static readonly IReadOnlyDictionary<string, string> EmptyOpenVsxInstallingMap =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase));

    private static readonly IReadOnlyDictionary<string, OpenVsxExtensionSummary> EmptyOpenVsxUpdatesMap =
        new ReadOnlyDictionary<string, OpenVsxExtensionSummary>(new Dictionary<string, OpenVsxExtensionSummary>(0, StringComparer.OrdinalIgnoreCase));

    private readonly Lock openVsxSync = new();
    private OpenVsxRegistryClient? ownedOpenVsxClient;
    private OpenVsxRegistryClient? testingOpenVsxClient;
    private CancellationTokenSource? openVsxSearchDebounceCts;
    private CancellationTokenSource? activeOpenVsxSearchCts;
    private CancellationTokenSource? activeOpenVsxDetailCts;
    private long openVsxSearchSequence;
    private long latestOpenVsxSearchSequence;
    private long openVsxDetailSequence;
    private long latestOpenVsxDetailSequence;
    private int openVsxLifecycleHooked;
    private int openVsxDetached;

    // ---- Reactive UI states consumed by OpenVsxMarketplaceView ----
    private readonly State<string> openVsxSearchQuery = new("");
    private readonly State<OpenVsxSortBy> openVsxSortBy = new(OpenVsxSortBy.DownloadCount);
    private readonly State<IReadOnlyList<OpenVsxExtensionSummary>> openVsxSearchResults =
        new(Array.Empty<OpenVsxExtensionSummary>());
    private readonly State<int?> openVsxNextOffset = new((int?)null);
    private readonly State<int> openVsxOffset = new(0);
    private readonly State<bool> openVsxSearching = new(false);
    private readonly State<bool> openVsxHasSearched = new(false);
    private readonly State<string?> openVsxError = new((string?)null);
    private readonly State<string?> openVsxSelectedExtensionId = new((string?)null);
    private readonly State<OpenVsxExtensionDetail?> openVsxSelectedDetail = new((OpenVsxExtensionDetail?)null);
    private readonly State<string?> openVsxSelectedReadme = new((string?)null);
    private readonly State<bool> openVsxDetailLoading = new(false);
    private readonly State<IReadOnlyDictionary<string, string>> openVsxInstallingStatus = new(EmptyOpenVsxInstallingMap);
    private readonly State<IReadOnlyDictionary<string, OpenVsxExtensionSummary>> openVsxAvailableUpdates = new(EmptyOpenVsxUpdatesMap);
    private readonly State<bool> openVsxCheckingUpdates = new(false);
    private readonly State<bool> openVsxSectionExpanded = new(true);

    // ---- Internal state accessors for OpenVsxMarketplaceView ----
    internal State<string> OpenVsxSearchQueryState => openVsxSearchQuery;
    internal State<OpenVsxSortBy> OpenVsxSortByState => openVsxSortBy;
    internal State<IReadOnlyList<OpenVsxExtensionSummary>> OpenVsxSearchResultsState => openVsxSearchResults;
    internal State<int?> OpenVsxNextOffsetState => openVsxNextOffset;
    internal State<int> OpenVsxOffsetState => openVsxOffset;
    internal State<bool> OpenVsxSearchingState => openVsxSearching;
    internal State<bool> OpenVsxHasSearchedState => openVsxHasSearched;
    internal State<string?> OpenVsxErrorState => openVsxError;
    internal State<string?> OpenVsxSelectedExtensionIdState => openVsxSelectedExtensionId;
    internal State<OpenVsxExtensionDetail?> OpenVsxSelectedDetailState => openVsxSelectedDetail;
    internal State<string?> OpenVsxSelectedReadmeState => openVsxSelectedReadme;
    internal State<bool> OpenVsxDetailLoadingState => openVsxDetailLoading;
    internal State<IReadOnlyDictionary<string, string>> OpenVsxInstallingStatusState => openVsxInstallingStatus;
    internal State<IReadOnlyDictionary<string, OpenVsxExtensionSummary>> OpenVsxAvailableUpdatesState => openVsxAvailableUpdates;
    internal State<bool> OpenVsxCheckingUpdatesState => openVsxCheckingUpdates;
    internal State<bool> OpenVsxSectionExpandedState => openVsxSectionExpanded;
    internal State<ExtensionCatalogSnapshot> ExtensionCatalogState => extensionCatalog;
    internal string OpenVsxHostTargetPlatform => extensions.Manager.HostEnvironment.TargetPlatform;

    internal bool IsInstalledExtensionReady(InstalledExtensionDescriptor ext) =>
        ext.IsLanguagePack ? ext.IsEnabled : extensions.IsTrusted(ext);

    // ---- Public reflection-free properties ----

    public string OpenVsxRegistryBaseUrl
    {
        get
        {
            lock (openVsxSync)
            {
                if (testingOpenVsxClient is not null)
                    return testingOpenVsxClient.BaseUrl;
            }

            var configured = ReadConfiguredOpenVsxUrl();
            return string.IsNullOrWhiteSpace(configured)
                ? OpenVsxRegistryOptions.DefaultBaseUrl
                : configured.Trim().TrimEnd('/');
        }
    }

    public IReadOnlyList<OpenVsxExtensionSummary> OpenVsxSearchResults => openVsxSearchResults.Peek();

    public bool IsOpenVsxSearching => openVsxSearching.Peek();

    public string? OpenVsxError => openVsxError.Peek();

    public OpenVsxExtensionDetail? SelectedOpenVsxExtension => openVsxSelectedDetail.Peek();

    public string? SelectedOpenVsxReadme => openVsxSelectedReadme.Peek();

    public IReadOnlyDictionary<string, OpenVsxExtensionSummary> OpenVsxAvailableUpdates => openVsxAvailableUpdates.Peek();

    // ---- Testing seam ----

    internal void SetOpenVsxClientForTesting(OpenVsxRegistryClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        EnsureOpenVsxLifecycleHooked();

        OpenVsxRegistryClient? previousOwned;
        lock (openVsxSync)
        {
            testingOpenVsxClient = client;
            previousOwned = ownedOpenVsxClient;
            ownedOpenVsxClient = null;
        }

        previousOwned?.Dispose();
    }

    // ---- Public async APIs ----

    /// <summary>
    /// Searches the configured Open VSX Registry. Assigns a monotonic sequence number and cancels
    /// any prior in-flight search so slow out-of-order responses can never overwrite newer results.
    /// </summary>
    public async Task<OpenVsxSearchResult> SearchOpenVsxAsync(
        string? query,
        OpenVsxSortBy sortBy = OpenVsxSortBy.DownloadCount,
        int size = 20,
        int offset = 0,
        CancellationToken ct = default)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        int clampedOffset = Math.Max(0, offset);
        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return new OpenVsxSearchResult(clampedOffset, 0, []);

        long seq;
        CancellationTokenSource linkedCts;
        lock (openVsxSync)
        {
            seq = Interlocked.Increment(ref openVsxSearchSequence);
            CancelAndDisposeOpenVsxCtsLocked(ref openVsxSearchDebounceCts);
            CancelAndDisposeOpenVsxCtsLocked(ref activeOpenVsxSearchCts);
            Volatile.Write(ref latestOpenVsxSearchSequence, seq);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken, ct);
            activeOpenVsxSearchCts = linkedCts;
        }

        string normalizedQuery = query ?? string.Empty;
        var (mode, terms, _) = ParseExtensionSearchQuery(normalizedQuery);

        try
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxSearchSequence) != seq)
                    return;

                openVsxSearchQuery.Value = normalizedQuery;
                openVsxSortBy.Value = sortBy;
                openVsxSearching.Value = true;
                openVsxError.Value = null;
            }, linkedCts.Token).ConfigureAwait(false);

            OpenVsxRegistryClient client = ResolveOpenVsxClient();
            var result = mode == ExtensionSidebarFilterMode.LanguagePacks
                ? await client.SearchWorkbenchLanguagePacksAsync(terms, sortBy, size, clampedOffset, linkedCts.Token).ConfigureAwait(false)
                : await client.SearchAsync(terms, sortBy, size, clampedOffset, ct: linkedCts.Token).ConfigureAwait(false);

            if (linkedCts.IsCancellationRequested ||
                Volatile.Read(ref openVsxDetached) != 0 ||
                !WindowScope.IsActive ||
                Volatile.Read(ref latestOpenVsxSearchSequence) != seq)
            {
                return new OpenVsxSearchResult(clampedOffset, 0, []);
            }

            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxSearchSequence) != seq)
                    return;

                openVsxSearchResults.Value = WithoutOfficialNamespace(result.Extensions);
                openVsxNextOffset.Value = result.NextOffset;
                openVsxOffset.Value = result.Offset;
                openVsxSearching.Value = false;
                openVsxHasSearched.Value = true;
                openVsxError.Value = null;
                for (int i = 0; i < result.Extensions.Count; i++)
                    EnsureRemoteIconLoadedOnUi(result.Extensions[i].IconUrl);
            }, CancellationToken.None).ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxSearchSequence) == seq)
                    openVsxSearching.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);

            return new OpenVsxSearchResult(clampedOffset, 0, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxSearchSequence) != seq)
                    return;

                openVsxSearching.Value = false;
                openVsxHasSearched.Value = true;
                openVsxError.Value = ex.Message;
            }, CancellationToken.None).ConfigureAwait(false);

            return new OpenVsxSearchResult(clampedOffset, 0, []);
        }
        finally
        {
            lock (openVsxSync)
            {
                if (ReferenceEquals(activeOpenVsxSearchCts, linkedCts))
                    activeOpenVsxSearchCts = null;
            }
            try { linkedCts.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Selects an Open VSX extension and loads its detailed metadata and optional README summary.
    /// </summary>
    public async Task<OpenVsxExtensionDetail?> SelectOpenVsxExtensionAsync(
        string ns,
        string name,
        CancellationToken ct = default,
        string? version = null)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(ns) || string.IsNullOrWhiteSpace(name) ||
            Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
        {
            return null;
        }

        string trimmedNs = ns.Trim();
        string trimmedName = name.Trim();
        string targetId = $"{trimmedNs}.{trimmedName}";

        long seq;
        CancellationTokenSource linkedCts;
        lock (openVsxSync)
        {
            seq = Interlocked.Increment(ref openVsxDetailSequence);
            CancelAndDisposeOpenVsxCtsLocked(ref activeOpenVsxDetailCts);
            Volatile.Write(ref latestOpenVsxDetailSequence, seq);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken, ct);
            activeOpenVsxDetailCts = linkedCts;
        }

        try
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxDetailSequence) != seq)
                    return;

                openVsxSelectedExtensionId.Value = targetId;
                openVsxSelectedDetail.Value = null;
                openVsxSelectedReadme.Value = null;
                openVsxDetailLoading.Value = true;
                openVsxError.Value = null;
            }, linkedCts.Token).ConfigureAwait(false);

            OpenVsxRegistryClient client = ResolveOpenVsxClient();
            var detail = await client.GetExtensionAsync(
                trimmedNs,
                trimmedName,
                version: version,
                targetPlatform: null,
                ct: linkedCts.Token).ConfigureAwait(false);

            if (detail is not null && (!string.Equals(detail.ExtensionId, targetId, StringComparison.OrdinalIgnoreCase) ||
                (version is not null && !string.Equals(detail.Version, version, StringComparison.Ordinal))))
                throw new OpenVsxRegistryException("The registry response did not match the selected extension or version.");

            string? readme = null;
            if (detail is not null && !string.IsNullOrWhiteSpace(detail.ReadmeUrl))
            {
                try
                {
                    readme = await client.FetchReadmeAsync(detail.ReadmeUrl, maxChars: 65536, ct: linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // README preview failure is non-fatal; keep extension metadata visible.
                    readme = null;
                }
            }

            string? changelog = null;
            if (detail is not null && !string.IsNullOrWhiteSpace(detail.ChangelogUrl))
            {
                try
                {
                    changelog = await client.FetchReadmeAsync(detail.ChangelogUrl, maxChars: 32768, ct: linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    changelog = null;
                }
            }

            if (linkedCts.IsCancellationRequested ||
                Volatile.Read(ref openVsxDetached) != 0 ||
                !WindowScope.IsActive ||
                Volatile.Read(ref latestOpenVsxDetailSequence) != seq)
            {
                return null;
            }

            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxDetailSequence) != seq)
                    return;

                openVsxSelectedExtensionId.Value = detail?.ExtensionId ?? targetId;
                openVsxSelectedDetail.Value = detail;
                openVsxSelectedReadme.Value = readme;
                openVsxSelectedChangelog.Value = changelog;
                openVsxDetailLoading.Value = false;
                if (detail?.IconUrl is { } iconUrl)
                    EnsureRemoteIconLoadedOnUi(iconUrl);
            }, CancellationToken.None).ConfigureAwait(false);

            return detail;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxDetailSequence) == seq)
                    openVsxDetailLoading.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (Volatile.Read(ref latestOpenVsxDetailSequence) != seq)
                    return;

                openVsxDetailLoading.Value = false;
                openVsxError.Value = ex.Message;
            }, CancellationToken.None).ConfigureAwait(false);

            return null;
        }
        finally
        {
            lock (openVsxSync)
            {
                if (ReferenceEquals(activeOpenVsxDetailCts, linkedCts))
                    activeOpenVsxDetailCts = null;
            }
            try { linkedCts.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Downloads an extension VSIX from Open VSX into an isolated cache directory under
    /// <see cref="Workbench.ProfileDirectory"/>, verifies its SHA-256 checksum, delegates installation
    /// or upgrade to <see cref="InstallVsixAsync"/> or <see cref="UpgradeExtensionAsync"/> (strictly
    /// preserving the default-disabled, explicit-trust-required contract), and cleans up the temp VSIX.
    /// </summary>
    public async Task<VsixOperationResult> InstallExtensionFromOpenVsxAsync(
        string ns,
        string name,
        string? version = null,
        CancellationToken ct = default,
        bool requireWorkbenchLanguagePack = false)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(ns) || string.IsNullOrWhiteSpace(name))
        {
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ExtensionNotFound,
                FailureMessage: L("openvsx.namespaceNameRequired"),
                Extension: null,
                Snapshot: extensions.Manager.GetSnapshot());
        }

        string trimmedNs = ns.Trim();
        string trimmedName = name.Trim();
        string extensionId = $"{trimmedNs}.{trimmedName}";
        string? downloadedVsixPath = null;

        // Official extensions are published only as GitHub Release assets; an Open VSX entry in that namespace is not ours.
        if (OfficialExtensionCatalogOptions.IsOfficialPublisher(trimmedNs))
        {
            var officialOnly = L("openvsx.officialNamespaceReserved", extensionId);
            await ReportOpenVsxErrorOnUiAsync(officialOnly).ConfigureAwait(false);
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ExtensionNotFound,
                FailureMessage: officialOnly,
                Extension: null,
                Snapshot: extensions.Manager.GetSnapshot());
        }

        await SetInstallingStatusOnUiAsync(extensionId, L("openvsx.statusFetchingDetails"), ct).ConfigureAwait(false);

        try
        {
            OpenVsxRegistryClient client = ResolveOpenVsxClient();
            string hostPlatform = extensions.Manager.HostEnvironment.TargetPlatform;

            var detail = await client.GetExtensionAsync(
                trimmedNs,
                trimmedName,
                version: string.IsNullOrWhiteSpace(version) ? null : version.Trim(),
                targetPlatform: null,
                ct: ct).ConfigureAwait(false);

            if (detail is null)
            {
                var notFoundMsg = string.IsNullOrWhiteSpace(version)
                    ? L("openvsx.extensionNotFound", extensionId)
                    : L("openvsx.extensionVersionNotFound", extensionId, version);
                await ReportOpenVsxErrorOnUiAsync(notFoundMsg).ConfigureAwait(false);
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.ExtensionNotFound,
                    FailureMessage: notFoundMsg,
                    Extension: null,
                    Snapshot: extensions.Manager.GetSnapshot());
            }

            if (!string.Equals(detail.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(version) && !string.Equals(version.Trim(), "latest", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(detail.Version, version.Trim(), StringComparison.Ordinal)))
            {
                var message = "The registry response did not match the selected extension or version.";
                await ReportOpenVsxErrorOnUiAsync(message).ConfigureAwait(false);
                return new(false, VsixFailureCode.VsixManifestMismatch, message, null, extensions.Manager.GetSnapshot());
            }

            // A filtered/marked storefront entry must never silently become an ordinary extension.
            requireWorkbenchLanguagePack |= detail.AdvertisesWorkbenchLanguagePack;
            if (requireWorkbenchLanguagePack)
                hostPlatform = ExtensionTargetPlatform.Universal;

            var resolution = client.ResolveTargetPlatformDownload(detail, hostPlatform);
            if (!resolution.IsCompatible)
            {
                var incompatMsg = resolution.RejectionReason ?? L("openvsx.platformIncompatible", detail.ExtensionId, hostPlatform);
                await ReportOpenVsxErrorOnUiAsync(incompatMsg).ConfigureAwait(false);
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: VsixFailureCode.PlatformIncompatible,
                    FailureMessage: incompatMsg,
                    Extension: null,
                    Snapshot: extensions.Manager.GetSnapshot());
            }

            // If platform-specific download came from detail.Downloads without matching files.sha256,
            // opportunistically query the platform-specific endpoint to obtain its official SHA-256 URL.
            if (string.IsNullOrWhiteSpace(resolution.Sha256Url) &&
                !string.IsNullOrWhiteSpace(resolution.SelectedPlatform) &&
                !string.Equals(resolution.SelectedPlatform, ExtensionTargetPlatform.Normalize(detail.TargetPlatform), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var platformDetail = await client.GetExtensionAsync(
                        detail.Namespace,
                        detail.Name,
                        detail.Version,
                        resolution.SelectedPlatform,
                        ct).ConfigureAwait(false);

                    if (platformDetail is not null &&
                        string.Equals(platformDetail.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(platformDetail.Version, detail.Version, StringComparison.Ordinal))
                    {
                        var platformResolution = client.ResolveTargetPlatformDownload(platformDetail, hostPlatform);
                        if (platformResolution.IsCompatible && !string.IsNullOrWhiteSpace(platformResolution.Sha256Url))
                            detail = platformDetail;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Fallback gracefully to the initial detail when mirror does not expose platform endpoint.
                }
            }

            await SetInstallingStatusOnUiAsync(extensionId, L("openvsx.statusDownloading"), ct).ConfigureAwait(false);

            var cacheDirectory = Path.Combine(ProfileDirectory, OpenVsxCacheDirectoryName);
            var progress = new Progress<double>(fraction =>
            {
                int pct = Math.Clamp((int)Math.Round(fraction * 100.0), 0, 100);
                Post(() => UpdateInstallingStatusDirectOnUi(extensionId, L("openvsx.statusDownloadingPercent", pct)));
            });

            var download = await client.DownloadVsixAsync(
                detail,
                cacheDirectory,
                hostPlatform,
                progress,
                ct).ConfigureAwait(false);

            if (!download.Succeeded || string.IsNullOrWhiteSpace(download.LocalVsixPath))
            {
                var downloadErr = download.ErrorMessage ?? L("openvsx.downloadFailed", detail.ExtensionId);
                var failureCode = MapDownloadFailureCode(download);
                await ReportOpenVsxErrorOnUiAsync(downloadErr).ConfigureAwait(false);
                return new VsixOperationResult(
                    Succeeded: false,
                    FailureCode: failureCode,
                    FailureMessage: downloadErr,
                    Extension: extensions.Manager.GetSnapshot().FindExtension(detail.ExtensionId),
                    Snapshot: extensions.Manager.GetSnapshot());
            }

            downloadedVsixPath = download.LocalVsixPath;
            await SetInstallingStatusOnUiAsync(extensionId, L("openvsx.statusInstalling"), ct).ConfigureAwait(false);

            // Pass the download expectations into the manager. They are checked against the
            // exact isolated archive that is later extracted, not a separate preflight read.
            var currentSnapshot = extensions.Manager.GetSnapshot();
            if (currentSnapshot.CatalogVersion == 0 && File.Exists(Path.Combine(ProfileDirectory, "state.json")))
                currentSnapshot = await extensions.InitializeAsync(ct).ConfigureAwait(false);

            var existing = currentSnapshot.FindExtension(extensionId);
            var installOptions = new VsixInstallOptions
            {
                ExpectedExtensionId = extensionId,
                ExpectedVersion = detail.Version,
                ExpectedPackageSha256 = download.ActualSha256,
                RequireWorkbenchLanguagePack = requireWorkbenchLanguagePack || detail.AdvertisesWorkbenchLanguagePack || existing?.IsLanguagePack == true,
            };
            var opResult = existing is not null
                ? await extensions.UpgradeAsync(existing.ExtensionId, downloadedVsixPath, ct, installOptions).ConfigureAwait(false)
                : await extensions.InstallLocalVsixAsync(downloadedVsixPath, ct, installOptions).ConfigureAwait(false);
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (existing is not null)
                    ApplyUpgradeResultOnUi(opResult);
                else
                    ApplyInstallResultOnUi(opResult);
            }, CancellationToken.None).ConfigureAwait(false);

            if (opResult.Succeeded)
            {
                await ApplyOpenVsxUiUpdateAsync(() =>
                {
                    openVsxError.Value = null;
                    RemoveAvailableUpdateDirectOnUi(detail.ExtensionId);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(opResult.FailureMessage))
            {
                await ReportOpenVsxErrorOnUiAsync(opResult.FailureMessage).ConfigureAwait(false);
            }

            return opResult;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errMsg = L("openvsx.installFailed", extensionId, ex.Message);
            await ReportOpenVsxErrorOnUiAsync(errMsg).ConfigureAwait(false);
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.IoError,
                FailureMessage: errMsg,
                Extension: extensions.Manager.GetSnapshot().FindExtension(extensionId),
                Snapshot: extensions.Manager.GetSnapshot());
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(downloadedVsixPath))
                SafeDeleteOpenVsxTempFile(downloadedVsixPath);

            await ClearInstallingStatusOnUiAsync(extensionId).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Compares all installed extensions against the configured Open VSX Registry and returns
    /// those with a strictly newer compatible release available.
    /// </summary>
    public async Task<IReadOnlyList<OpenVsxExtensionSummary>> CheckOpenVsxUpdatesAsync(CancellationToken ct = default)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return [];

        await ApplyOpenVsxUiUpdateAsync(() =>
        {
            openVsxCheckingUpdates.Value = true;
            openVsxError.Value = null;
        }, ct).ConfigureAwait(false);

        try
        {
            var snapshot = extensions.Manager.GetSnapshot();
            if (snapshot.CatalogVersion == 0 && File.Exists(Path.Combine(ProfileDirectory, "state.json")))
                snapshot = await extensions.InitializeAsync(ct).ConfigureAwait(false);

            if (snapshot.Extensions.Count == 0)
            {
                await ApplyOpenVsxUiUpdateAsync(() =>
                {
                    openVsxAvailableUpdates.Value = EmptyOpenVsxUpdatesMap;
                    openVsxCheckingUpdates.Value = false;
                }, CancellationToken.None).ConfigureAwait(false);
                return [];
            }

            OpenVsxRegistryClient client = ResolveOpenVsxClient();
            string hostPlatform = extensions.Manager.HostEnvironment.TargetPlatform;

            var updatesList = new List<OpenVsxExtensionSummary>();
            var updatesMap = new Dictionary<string, OpenVsxExtensionSummary>(StringComparer.OrdinalIgnoreCase);

            foreach (var installed in snapshot.Extensions)
            {
                ct.ThrowIfCancellationRequested();

                OpenVsxExtensionDetail? detail;
                try
                {
                    detail = await client.GetExtensionAsync(
                        installed.Publisher,
                        installed.Name,
                        version: null,
                        targetPlatform: null,
                        ct: ct).ConfigureAwait(false);
                }
                catch (OpenVsxRegistryException)
                {
                    // Skip individual registry errors for sideloaded or unavailable packages.
                    continue;
                }

                if (detail is null)
                    continue;

                if (!OpenVsxRegistryClient.IsNewerVersion(detail.Version, installed.Version))
                    continue;

                if (!client.ResolveTargetPlatformDownload(detail, hostPlatform).IsCompatible)
                    continue;

                var summary = detail.ToSummary();
                updatesList.Add(summary);
                updatesMap[installed.ExtensionId] = summary;
            }

            IReadOnlyDictionary<string, OpenVsxExtensionSummary> readOnlyUpdates = updatesMap.Count == 0
                ? EmptyOpenVsxUpdatesMap
                : new ReadOnlyDictionary<string, OpenVsxExtensionSummary>(updatesMap);

            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                openVsxAvailableUpdates.Value = readOnlyUpdates;
                openVsxCheckingUpdates.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);

            return updatesList;
        }
        catch (OperationCanceledException)
        {
            await ApplyOpenVsxUiUpdateAsync(() => openVsxCheckingUpdates.Value = false, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                openVsxCheckingUpdates.Value = false;
                openVsxError.Value = L("openvsx.checkUpdatesFailed", ex.Message);
            }, CancellationToken.None).ConfigureAwait(false);
            return [];
        }
    }

    // ---- Wave 8 internal wiring entry points ----

    internal void RenderOpenVsxMarketplaceSectionOnUi(NodeList body)
    {
        EnsureOpenVsxLifecycleHooked();
        OpenVsxMarketplaceView.RenderSection(this, body);
    }

    internal void DetachOpenVsxOnTeardown()
    {
        if (Interlocked.Exchange(ref openVsxDetached, 1) != 0)
            return;

        OpenVsxRegistryClient? toDispose;
        lock (openVsxSync)
        {
            CancelAndDisposeOpenVsxCtsLocked(ref openVsxSearchDebounceCts);
            CancelAndDisposeOpenVsxCtsLocked(ref activeOpenVsxSearchCts);
            CancelAndDisposeOpenVsxCtsLocked(ref activeOpenVsxDetailCts);
            toDispose = ownedOpenVsxClient;
            ownedOpenVsxClient = null;
        }

        toDispose?.Dispose();
    }

    // ---- Internal UI interaction callbacks (called from OpenVsxMarketplaceView) ----

    private static bool IsMarketplaceSearchMode(ExtensionSidebarFilterMode mode) =>
        mode is ExtensionSidebarFilterMode.MarketplaceSearch or ExtensionSidebarFilterMode.LanguagePacks;

    private void ResetOpenVsxSearchPageOnUi()
    {
        CancelPendingOpenVsxSearchOnUi();
        openVsxSearchResults.Value = [];
        openVsxNextOffset.Value = null;
        openVsxOffset.Value = 0;
        openVsxHasSearched.Value = false;
        openVsxError.Value = null;
    }

    // Supersedes any debounced or in-flight search without clearing what is on screen.
    private void CancelPendingOpenVsxSearchOnUi()
    {
        lock (openVsxSync)
        {
            Volatile.Write(ref latestOpenVsxSearchSequence, Interlocked.Increment(ref openVsxSearchSequence));
            CancelAndDisposeOpenVsxCtsLocked(ref openVsxSearchDebounceCts);
            CancelAndDisposeOpenVsxCtsLocked(ref activeOpenVsxSearchCts);
        }
        openVsxSearching.Value = false;
    }

    internal void SetOpenVsxSearchQueryFromUi(string text)
    {
        EnsureOpenVsxLifecycleHooked();
        var next = text ?? string.Empty;
        var (previousMode, _, _) = ParseExtensionSearchQuery(openVsxSearchQuery.Peek());
        openVsxSearchQuery.Value = next;

        var (mode, _, explicitSort) = ParseExtensionSearchQuery(next);
        if (explicitSort is { } s)
            openVsxSortBy.Value = s;
        else if (mode == ExtensionSidebarFilterMode.LanguagePacks && previousMode != mode)
            openVsxSortBy.Value = OpenVsxSortBy.Relevance;

        extensionOutdatedFilterActive.Value = mode == ExtensionSidebarFilterMode.Outdated;

        // Keep the current page visible while refining a query in the same mode; the debounced search replaces
        // it. Clearing on every keystroke made the list flash empty and re-render once per key.
        if (mode != previousMode || !IsMarketplaceSearchMode(mode))
            ResetOpenVsxSearchPageOnUi();
        else
            CancelPendingOpenVsxSearchOnUi();
        CancellationToken debounceToken;
        lock (openVsxSync)
        {
            if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
                return;
            if (!IsMarketplaceSearchMode(mode))
                return;
            var debounceCts = CancellationTokenSource.CreateLinkedTokenSource(WindowScope.LifetimeToken);
            debounceToken = debounceCts.Token;
            openVsxSearchDebounceCts = debounceCts;
        }

        var capturedSort = explicitSort ?? openVsxSortBy.Peek();

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "openvsx.search_debounce",
            async _ =>
            {
                try
                {
                    await Task.Delay(OpenVsxSearchDebounceMs, debounceToken).ConfigureAwait(false);
                    if (debounceToken.IsCancellationRequested || Volatile.Read(ref openVsxDetached) != 0)
                        return;
                    await SearchOpenVsxAsync(next, capturedSort, size: 20, offset: 0, ct: WindowScope.LifetimeToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    internal void TriggerOpenVsxSearchFromUi(int offset = 0, string? queryOverride = null, OpenVsxSortBy? sortOverride = null)
    {
        EnsureOpenVsxLifecycleHooked();
        var raw = queryOverride ?? openVsxSearchQuery.Peek();
        var (mode, _, explicitSort) = ParseExtensionSearchQuery(raw);
        if (mode is ExtensionSidebarFilterMode.Installed or ExtensionSidebarFilterMode.Enabled or ExtensionSidebarFilterMode.Disabled)
            return;
        if (mode == ExtensionSidebarFilterMode.Outdated)
        {
            extensionOutdatedFilterActive.Value = true;
            TriggerCheckAllExtensionUpdatesFromUi();
            return;
        }

        var query = IsMarketplaceSearchMode(mode) ? raw : string.Empty;
        var sort = sortOverride ?? explicitSort ?? openVsxSortBy.Peek();

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "openvsx.search",
            async ct =>
            {
                try
                {
                    await SearchOpenVsxAsync(query, sort, size: 20, offset: offset, ct: ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    internal void SetOpenVsxSortByFromUi(OpenVsxSortBy sortBy)
    {
        EnsureOpenVsxLifecycleHooked();
        CloseExtensionsMenusOnUi();
        openVsxSortBy.Value = sortBy;
        TriggerOpenVsxSearchFromUi(offset: 0, sortOverride: sortBy);
    }

    internal void TriggerOpenVsxCheckUpdatesFromUi()
    {
        EnsureOpenVsxLifecycleHooked();
        if (openVsxCheckingUpdates.Peek())
            return;

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "openvsx.check_updates",
            async ct =>
            {
                try
                {
                    await CheckOpenVsxUpdatesAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    internal void ToggleOpenVsxExtensionDetailsFromUi(OpenVsxExtensionSummary summary)
    {
        EnsureOpenVsxLifecycleHooked();
        ArgumentNullException.ThrowIfNull(summary);
        OpenMarketplaceExtensionDetailOnUi(summary);
    }

    /// <summary>Hides registry entries that claim the official publisher namespace (official packages come from GitHub Releases).</summary>
    private static IReadOnlyList<OpenVsxExtensionSummary> WithoutOfficialNamespace(IReadOnlyList<OpenVsxExtensionSummary> results)
    {
        for (int i = 0; i < results.Count; i++)
        {
            if (OfficialExtensionCatalogOptions.IsOfficialPublisher(results[i].Namespace))
                return results.Where(static r => !OfficialExtensionCatalogOptions.IsOfficialPublisher(r.Namespace)).ToArray();
        }
        return results;
    }

    internal void TriggerInstallFromOpenVsxUi(string ns, string name, string? version = null, bool requireWorkbenchLanguagePack = false)
    {
        EnsureOpenVsxLifecycleHooked();
        var extId = $"{ns.Trim()}.{name.Trim()}";
        if (openVsxInstallingStatus.Peek().ContainsKey(extId))
            return;

        var selectedSummary = extensionDetailSummary.Peek();
        var selectedDetail = openVsxSelectedDetail.Peek();
        bool requirePack = requireWorkbenchLanguagePack || extensionCatalog.Peek().FindExtension(extId)?.IsLanguagePack == true ||
            (selectedSummary?.AdvertisesWorkbenchLanguagePack == true && string.Equals(selectedSummary.ExtensionId, extId, StringComparison.OrdinalIgnoreCase)) ||
            (selectedDetail?.AdvertisesWorkbenchLanguagePack == true && string.Equals(selectedDetail.ExtensionId, extId, StringComparison.OrdinalIgnoreCase));

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "openvsx.install",
            async ct =>
            {
                try
                {
                    await InstallExtensionFromOpenVsxAsync(ns, name, version, ct, requirePack).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    internal void RequestEnableInstalledExtensionOnUi(InstalledExtensionDescriptor ext)
    {
        ArgumentNullException.ThrowIfNull(ext);
        if (ext.IsLanguagePack)
        {
            // Enabling translations is not a grant of extension execution trust. The exact
            // installed digest is checked by the manager under its state lock.
            RunExtensionAction(() => extensions.EnableLanguagePackAsync(ext.ExtensionId, ext.PackageSha256),
                ApplyEnableResultOnUi);
            return;
        }
        trustPrompt.Value = ext;
    }

    internal void ClearOpenVsxErrorFromUi() => openVsxError.Value = null;

    internal void ToggleOpenVsxSectionExpandedOnUi() => openVsxSectionExpanded.Value = !openVsxSectionExpanded.Peek();

    // ---- Private helpers ----

    private void EnsureOpenVsxLifecycleHooked()
    {
        if (Interlocked.Exchange(ref openVsxLifecycleHooked, 1) != 0)
            return;

        WindowScope.RegisterCleanup(DetachOpenVsxOnTeardown, "openvsx_marketplace");
    }

    private string? ReadConfiguredOpenVsxUrl()
    {
        if (configuration is null)
            return null;

        // Security: Open VSX registry URL is user/application-scoped. Never allow an untrusted
        // repository's .vscode/settings.json to redirect extension downloads.
        var inspection = configuration.Inspect(OpenVsxUrlSettingKey);
        var candidate = inspection.PolicyValue
            ?? inspection.SessionValue
            ?? inspection.UserValue
            ?? inspection.DefaultValue;

        if (candidate is { ValueKind: JsonValueKind.String } elem)
        {
            var raw = elem.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
                return raw.Trim();
        }

        return null;
    }

    private OpenVsxRegistryClient ResolveOpenVsxClient()
    {
        lock (openVsxSync)
        {
            if (testingOpenVsxClient is not null)
                return testingOpenVsxClient;

            var configuredUrl = OpenVsxRegistryBaseUrl;
            if (ownedOpenVsxClient is not null &&
                string.Equals(ownedOpenVsxClient.BaseUrl, configuredUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                return ownedOpenVsxClient;
            }

            var created = new OpenVsxRegistryClient(new OpenVsxRegistryOptions
            {
                BaseUrl = configuredUrl,
            });
            var previous = ownedOpenVsxClient;
            ownedOpenVsxClient = created;
            previous?.Dispose();
            return created;
        }
    }

    private async Task ApplyOpenVsxUiUpdateAsync(Action mutation, CancellationToken ct)
    {
        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        try
        {
            await InvokeOnUiAsync(() =>
            {
                if (Volatile.Read(ref openVsxDetached) == 0 && WindowScope.IsActive)
                    mutation();
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Window closed or UI dispatcher invalidated during update.
        }
    }

    private Task ReportOpenVsxErrorOnUiAsync(string message) =>
        ApplyOpenVsxUiUpdateAsync(() => openVsxError.Value = message, CancellationToken.None);

    private Task SetInstallingStatusOnUiAsync(string extensionId, string statusText, CancellationToken ct) =>
        ApplyOpenVsxUiUpdateAsync(() => UpdateInstallingStatusDirectOnUi(extensionId, statusText), ct);

    private Task ClearInstallingStatusOnUiAsync(string extensionId) =>
        ApplyOpenVsxUiUpdateAsync(() =>
        {
            var current = openVsxInstallingStatus.Peek();
            if (!current.ContainsKey(extensionId))
                return;
            var next = new Dictionary<string, string>(current, StringComparer.OrdinalIgnoreCase);
            next.Remove(extensionId);
            openVsxInstallingStatus.Value = next.Count == 0
                ? EmptyOpenVsxInstallingMap
                : new ReadOnlyDictionary<string, string>(next);
        }, CancellationToken.None);

    private void UpdateInstallingStatusDirectOnUi(string extensionId, string statusText)
    {
        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return;
        var next = new Dictionary<string, string>(openVsxInstallingStatus.Peek(), StringComparer.OrdinalIgnoreCase)
        {
            [extensionId] = statusText,
        };
        openVsxInstallingStatus.Value = new ReadOnlyDictionary<string, string>(next);
    }

    private void RemoveAvailableUpdateDirectOnUi(string extensionId)
    {
        var current = openVsxAvailableUpdates.Peek();
        if (!current.ContainsKey(extensionId))
            return;
        var next = new Dictionary<string, OpenVsxExtensionSummary>(current, StringComparer.OrdinalIgnoreCase);
        next.Remove(extensionId);
        openVsxAvailableUpdates.Value = next.Count == 0
            ? EmptyOpenVsxUpdatesMap
            : new ReadOnlyDictionary<string, OpenVsxExtensionSummary>(next);
    }

    private static VsixFailureCode MapDownloadFailureCode(OpenVsxDownloadResult download)
    {
        var msg = download.ErrorMessage ?? string.Empty;
        if (msg.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("checksum", StringComparison.OrdinalIgnoreCase))
        {
            return VsixFailureCode.VsixManifestMismatch;
        }
        if (msg.Contains("maximum allowed limit", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("exceeds", StringComparison.OrdinalIgnoreCase))
        {
            return VsixFailureCode.ArchiveTooLarge;
        }
        if (msg.Contains("platform", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("incompatible", StringComparison.OrdinalIgnoreCase))
        {
            return VsixFailureCode.PlatformIncompatible;
        }
        return VsixFailureCode.IoError;
    }

    private static void CancelAndDisposeOpenVsxCtsLocked(ref CancellationTokenSource? slot)
    {
        var existing = slot;
        slot = null;
        if (existing is null)
            return;
        try { existing.Cancel(); } catch { }
        try { existing.Dispose(); } catch { }
    }

    private static void SafeDeleteOpenVsxTempFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch
        {
            // Best-effort cleanup of downloaded temporary VSIX.
        }
    }

    internal static string FormatOpenVsxSourceHost(string baseUrl)
    {
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.IsDefaultPort
                ? uri.Host
                : string.Create(CultureInfo.InvariantCulture, $"{uri.Host}:{uri.Port}");
        }
        return "open-vsx.org";
    }
}
