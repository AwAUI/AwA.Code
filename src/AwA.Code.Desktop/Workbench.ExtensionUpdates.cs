using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Origin of an available update discovered for an installed extension.
/// </summary>
public enum ExtensionUpdateSource
{
    OpenVsx,
    LocalOfficialCatalog,
    OfficialRelease,
}

/// <summary>
/// AOT-safe descriptor of a strictly newer compatible release available for an installed extension.
/// </summary>
public sealed record ExtensionUpdateCandidate(
    string ExtensionId,
    string Publisher,
    string Name,
    string DisplayName,
    string InstalledVersion,
    string AvailableVersion,
    ExtensionUpdateSource Source,
    OpenVsxExtensionSummary? OpenVsxSummary = null,
    string? LocalVsixPath = null,
    string? ExpectedSha256 = null,
    OfficialExtensionCatalogEntry? OfficialEntry = null);

/// <summary>
/// Summary report produced by <see cref="Workbench.UpdateAllAvailableExtensionsAsync"/>.
/// </summary>
public sealed record ExtensionBatchUpdateReport(
    int CheckedCount,
    int UpdatesFoundCount,
    int UpdatedCount,
    int FailedCount,
    IReadOnlyList<string> UpdatedIds,
    IReadOnlyList<(string ExtensionId, string Error)> Failures);

/// <summary>
/// Wave 30 Track 30D Workbench partial: unified one-click extension update checker across
/// local official <c>AwA.Extensions/registry/catalog.json</c> and Eclipse Open VSX Registry,
/// SHA-256 verified single/batch updater, <c>@outdated</c> filter state, auto-check setting
/// hook, and theme-aware Extensions sidebar update banner.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
public sealed partial class Workbench
{
    public const string ExtensionsAutoCheckUpdatesSettingKey = "extensions.autoCheckUpdates";
    private const int MaxConcurrentExtensionUpdateChecks = 4;

    private static readonly IReadOnlyDictionary<string, ExtensionUpdateCandidate> EmptyExtensionUpdateCandidates =
        new ReadOnlyDictionary<string, ExtensionUpdateCandidate>(
            new Dictionary<string, ExtensionUpdateCandidate>(0, StringComparer.OrdinalIgnoreCase));

    private readonly State<IReadOnlyDictionary<string, ExtensionUpdateCandidate>> extensionUpdateCandidates =
        new(EmptyExtensionUpdateCandidates);
    private readonly State<DateTimeOffset?> extensionUpdatesLastCheckedUtc = new((DateTimeOffset?)null);
    private readonly State<bool> extensionUpdatingAll = new(false);
    private readonly State<string?> extensionUpdateProgressText = new((string?)null);
    private readonly State<bool> extensionOutdatedFilterActive = new(false);

    private int extensionBatchUpdateInFlight;
    private int extensionAutoCheckScheduled;

    // ---- Internal reactive state accessors ----

    internal State<IReadOnlyDictionary<string, ExtensionUpdateCandidate>> ExtensionUpdateCandidatesState => extensionUpdateCandidates;
    internal State<DateTimeOffset?> ExtensionUpdatesLastCheckedUtcState => extensionUpdatesLastCheckedUtc;
    internal State<bool> ExtensionUpdatingAllState => extensionUpdatingAll;
    internal State<string?> ExtensionUpdateProgressTextState => extensionUpdateProgressText;
    internal State<bool> ExtensionOutdatedFilterActiveState => extensionOutdatedFilterActive;

    /// <summary>
    /// Optional explicit override for local <c>AwA.Extensions/registry/catalog.json</c> discovery
    /// used by automated tests to isolate local catalog inspection from sibling repositories.
    /// Set to an empty string to disable local catalog discovery entirely.
    /// </summary>
    internal string? LocalOfficialCatalogPathOverrideForTesting { get; set; }

    // ---- Public reflection-free snapshot getters ----

    public IReadOnlyDictionary<string, ExtensionUpdateCandidate> ExtensionUpdateCandidates =>
        extensionUpdateCandidates.Peek();

    public DateTimeOffset? ExtensionUpdatesLastCheckedUtc =>
        extensionUpdatesLastCheckedUtc.Peek();

    public bool IsUpdatingAllExtensions =>
        extensionUpdatingAll.Peek();

    public bool IsExtensionOutdatedFilterActive =>
        extensionOutdatedFilterActive.Peek();

    public string? ExtensionUpdateProgressText =>
        extensionUpdateProgressText.Peek();

    /// <summary>
    /// Returns the number of installed extensions with an available update.
    /// Subscribes reactively when called on the UI thread (e.g. from the Activity Bar badge).
    /// </summary>
    public int GetExtensionsUpdateBadgeCountOnUi() =>
        uiDispatcher.CheckAccess()
            ? extensionUpdateCandidates.Value.Count
            : extensionUpdateCandidates.Peek().Count;

    /// <summary>
    /// Evaluates whether an installed extension matches the active <c>@outdated</c> filter on UI.
    /// </summary>
    internal bool ShouldIncludeInstalledExtensionInCurrentFilterOnUi(InstalledExtensionDescriptor ext)
    {
        ArgumentNullException.ThrowIfNull(ext);
        if (!extensionOutdatedFilterActive.Value)
            return true;

        return extensionUpdateCandidates.Value.ContainsKey(ext.ExtensionId);
    }

    // ---- One-Click Unified Concurrent Update Check ----

    /// <summary>
    /// Checks all installed extensions concurrently against both the local official
    /// <c>AwA.Extensions/registry/catalog.json</c> catalog and the configured Open VSX Registry,
    /// merging candidates by strictly newer SemVer (preferring verified local official packages on ties).
    /// </summary>
    public async Task<IReadOnlyList<ExtensionUpdateCandidate>> CheckAllExtensionUpdatesAsync(
        bool notifyUser = true,
        CancellationToken ct = default)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return [];

        await ApplyOpenVsxUiUpdateAsync(() =>
        {
            openVsxCheckingUpdates.Value = true;
            openVsxError.Value = null;
            extensionUpdateProgressText.Value = L("extupd.checking");
        }, ct).ConfigureAwait(false);

        try
        {
            var snapshot = extensions.Manager.GetSnapshot();
            if (snapshot.CatalogVersion == 0 && File.Exists(Path.Combine(ProfileDirectory, "state.json")))
                snapshot = await extensions.InitializeAsync(ct).ConfigureAwait(false);

            var installedList = snapshot.Extensions;
            if (installedList.Count == 0)
            {
                var emptyCheckedAt = DateTimeOffset.UtcNow;
                await ApplyOpenVsxUiUpdateAsync(() =>
                {
                    extensionUpdateCandidates.Value = EmptyExtensionUpdateCandidates;
                    openVsxAvailableUpdates.Value = EmptyOpenVsxUpdatesMap;
                    extensionUpdatesLastCheckedUtc.Value = emptyCheckedAt;
                    openVsxCheckingUpdates.Value = false;
                    extensionUpdateProgressText.Value = null;

                    if (notifyUser)
                    {
                        ShowNotificationOnUi(
                            NotificationSeverity.Info,
                            L("extupd.noneInstalled"),
                            source: L("extupd.source"));
                    }
                }, CancellationToken.None).ConfigureAwait(false);

                return [];
            }

            // Source 1 (local official AwA.Extensions catalog), Source 2 (Open VSX Registry),
            // & Source 3 (remote AwA.Extensions GitHub Release) run in parallel.
            var localCatalogTask = LoadLocalOfficialCatalogUpdatesAsync(installedList, ct);
            var openVsxTask = CheckOpenVsxRegistryUpdatesConcurrentlyAsync(installedList, ct);
            var remoteOfficialTask = LoadRemoteOfficialReleaseUpdatesAsync(installedList, ct);

            await Task.WhenAll(localCatalogTask, openVsxTask, remoteOfficialTask).ConfigureAwait(false);

            var localCandidates = await localCatalogTask.ConfigureAwait(false);
            var openVsxCandidates = await openVsxTask.ConfigureAwait(false);
            var remoteOfficialCandidates = await remoteOfficialTask.ConfigureAwait(false);

            Dictionary<string, ExtensionUpdateCandidate> merged =
                [with(localCandidates.Count + openVsxCandidates.Count + remoteOfficialCandidates.Count, StringComparer.OrdinalIgnoreCase)];

            foreach (var (extId, localCand) in localCandidates)
                merged[extId] = localCand;

            foreach (var (extId, remoteCand) in remoteOfficialCandidates)
            {
                if (merged.TryGetValue(extId, out var existingLocal))
                    merged[extId] = SelectPreferredUpdateCandidate(existingLocal, remoteCand);
                else
                    merged[extId] = remoteCand;
            }

            foreach (var (extId, openVsxCand) in openVsxCandidates)
            {
                if (merged.TryGetValue(extId, out var existingOfficial))
                    merged[extId] = SelectPreferredUpdateCandidate(existingOfficial, openVsxCand);
                else
                    merged[extId] = openVsxCand;
            }

            Dictionary<string, OpenVsxExtensionSummary> legacyOpenVsxMap =
                [with(merged.Count, StringComparer.OrdinalIgnoreCase)];
            List<ExtensionUpdateCandidate> ordered = [with(capacity: merged.Count)];

            foreach (var cand in merged.Values)
            {
                ordered.Add(cand);
                if (cand.Source == ExtensionUpdateSource.OpenVsx && cand.OpenVsxSummary is { } summary)
                    legacyOpenVsxMap[cand.ExtensionId] = summary;
            }

            ordered.Sort(CompareUpdateCandidates);

            IReadOnlyDictionary<string, ExtensionUpdateCandidate> readOnlyCandidates = merged.Count == 0
                ? EmptyExtensionUpdateCandidates
                : new ReadOnlyDictionary<string, ExtensionUpdateCandidate>(merged);

            IReadOnlyDictionary<string, OpenVsxExtensionSummary> readOnlyLegacyUpdates = legacyOpenVsxMap.Count == 0
                ? EmptyOpenVsxUpdatesMap
                : new ReadOnlyDictionary<string, OpenVsxExtensionSummary>(legacyOpenVsxMap);

            var checkedAt = DateTimeOffset.UtcNow;
            var installedCount = installedList.Count;
            var candidateCount = ordered.Count;

            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                extensionUpdateCandidates.Value = readOnlyCandidates;
                openVsxAvailableUpdates.Value = readOnlyLegacyUpdates;
                extensionUpdatesLastCheckedUtc.Value = checkedAt;
                openVsxCheckingUpdates.Value = false;
                extensionUpdateProgressText.Value = null;

                if (notifyUser)
                {
                    if (candidateCount > 0)
                    {
                        ShowNotificationOnUi(
                            NotificationSeverity.Info,
                            L("extupd.foundUpdates", candidateCount),
                            source: L("extupd.source"),
                            actions:
                            [
                                new WorkbenchNotificationAction(L("extupd.updateAllCount", candidateCount), true, TriggerUpdateAllExtensionsFromUi),
                                new WorkbenchNotificationAction(L("extupd.viewUpdates"), false, ShowOutdatedExtensionsOnUi),
                            ]);
                    }
                    else
                    {
                        ShowNotificationOnUi(
                            NotificationSeverity.Info,
                            L("extupd.allUpToDateCount", installedCount),
                            source: L("extupd.source"));
                    }
                }
            }, CancellationToken.None).ConfigureAwait(false);

            return ordered;
        }
        catch (OperationCanceledException)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                openVsxCheckingUpdates.Value = false;
                extensionUpdateProgressText.Value = null;
            }, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                openVsxCheckingUpdates.Value = false;
                extensionUpdateProgressText.Value = null;
                openVsxError.Value = L("extupd.checkFailed", ex.Message);
            }, CancellationToken.None).ConfigureAwait(false);
            return [];
        }
    }

    // ---- Single Extension Update ----

    /// <summary>
    /// Updates a single extension using its discovered <see cref="ExtensionUpdateCandidate"/>.
    /// Verifies SHA-256 digests for local official catalog packages before invoking upgrade/install.
    /// </summary>
    public async Task<VsixOperationResult> UpdateSingleExtensionAsync(
        string extensionId,
        CancellationToken ct = default)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        var currentSnapshot = extensions.Manager.GetSnapshot();
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ExtensionNotFound,
                FailureMessage: L("extupd.emptyId"),
                Extension: null,
                Snapshot: currentSnapshot);
        }

        var trimmedId = extensionId.Trim();
        if (!extensionUpdateCandidates.Peek().TryGetValue(trimmedId, out var candidate))
        {
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ExtensionNotFound,
                FailureMessage: L("extupd.noUpdateFound", trimmedId),
                Extension: currentSnapshot.FindExtension(trimmedId),
                Snapshot: currentSnapshot);
        }

        VsixOperationResult opResult;
        if (candidate.Source == ExtensionUpdateSource.LocalOfficialCatalog)
        {
            opResult = await UpdateFromLocalOfficialCatalogAsync(candidate, ct).ConfigureAwait(false);
        }
        else if (candidate.Source == ExtensionUpdateSource.OfficialRelease && candidate.OfficialEntry is { } officialEntry)
        {
            opResult = await InstallAndEnableOfficialExtensionAsync(officialEntry, ct).ConfigureAwait(false);
        }
        else
        {
            opResult = await InstallExtensionFromOpenVsxAsync(
                candidate.Publisher,
                candidate.Name,
                candidate.AvailableVersion,
                ct).ConfigureAwait(false);
        }

        if (opResult.Succeeded)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                RemoveExtensionUpdateCandidateDirectOnUi(candidate.ExtensionId);
                RemoveAvailableUpdateDirectOnUi(candidate.ExtensionId);
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return opResult;
    }

    private async Task<VsixOperationResult> UpdateFromLocalOfficialCatalogAsync(
        ExtensionUpdateCandidate candidate,
        CancellationToken ct)
    {
        var currentSnapshot = extensions.Manager.GetSnapshot();
        var existing = currentSnapshot.FindExtension(candidate.ExtensionId);

        if (string.IsNullOrWhiteSpace(candidate.LocalVsixPath) || !File.Exists(candidate.LocalVsixPath))
        {
            var missingMsg = L("extupd.localVsixMissing", candidate.LocalVsixPath ?? L("extupd.unspecified"));
            await ReportOpenVsxErrorOnUiAsync(missingMsg).ConfigureAwait(false);
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ArchiveNotFound,
                FailureMessage: missingMsg,
                Extension: existing,
                Snapshot: currentSnapshot);
        }

        await SetInstallingStatusOnUiAsync(candidate.ExtensionId, L("extupd.verifying"), ct).ConfigureAwait(false);

        try
        {
            if (!string.IsNullOrWhiteSpace(candidate.ExpectedSha256))
            {
                var actualSha = await ComputeFileSha256HexAsync(candidate.LocalVsixPath, ct).ConfigureAwait(false);
                if (!string.Equals(actualSha, candidate.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var tamperMsg = L("extupd.hashMismatch", candidate.DisplayName);
                    await ReportOpenVsxErrorOnUiAsync(tamperMsg).ConfigureAwait(false);
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: VsixFailureCode.VsixManifestMismatch,
                        FailureMessage: tamperMsg,
                        Extension: existing,
                        Snapshot: currentSnapshot);
                }
            }

            await SetInstallingStatusOnUiAsync(candidate.ExtensionId, L("extupd.updating"), ct).ConfigureAwait(false);

            // Hydrate persisted state if needed before deciding upgrade vs fresh install.
            if (currentSnapshot.CatalogVersion == 0 && File.Exists(Path.Combine(ProfileDirectory, "state.json")))
            {
                currentSnapshot = await extensions.InitializeAsync(ct).ConfigureAwait(false);
                existing = currentSnapshot.FindExtension(candidate.ExtensionId);
            }

            var opResult = existing is not null
                ? await UpgradeExtensionAsync(existing.ExtensionId, candidate.LocalVsixPath, ct).ConfigureAwait(false)
                : await InstallVsixAsync(candidate.LocalVsixPath, ct).ConfigureAwait(false);

            if (opResult.Succeeded)
            {
                await ApplyOpenVsxUiUpdateAsync(() => openVsxError.Value = null, CancellationToken.None)
                    .ConfigureAwait(false);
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
            var errMsg = L("extupd.localUpdateFailed", candidate.DisplayName, ex.Message);
            await ReportOpenVsxErrorOnUiAsync(errMsg).ConfigureAwait(false);
            var latestSnap = extensions.Manager.GetSnapshot();
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.IoError,
                FailureMessage: errMsg,
                Extension: latestSnap.FindExtension(candidate.ExtensionId),
                Snapshot: latestSnap);
        }
        finally
        {
            await ClearInstallingStatusOnUiAsync(candidate.ExtensionId).ConfigureAwait(false);
        }
    }

    // ---- One-Click Batch Update All ----

    /// <summary>
    /// Sequentially updates every extension with an available update (running a silent check first
    /// if no candidates are cached), reporting live progress and emitting a summary notification.
    /// </summary>
    public async Task<ExtensionBatchUpdateReport> UpdateAllAvailableExtensionsAsync(CancellationToken ct = default)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return new ExtensionBatchUpdateReport(0, 0, 0, 0, [], []);

        if (Interlocked.CompareExchange(ref extensionBatchUpdateInFlight, 1, 0) != 0)
        {
            var snap = extensions.Manager.GetSnapshot();
            return new ExtensionBatchUpdateReport(snap.Extensions.Count, extensionUpdateCandidates.Peek().Count, 0, 0, [], []);
        }

        try
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                extensionUpdatingAll.Value = true;
                openVsxError.Value = null;
                extensionUpdateProgressText.Value = L("extupd.preparing");
            }, ct).ConfigureAwait(false);

            if (extensionUpdateCandidates.Peek().Count == 0)
                await CheckAllExtensionUpdatesAsync(notifyUser: false, ct).ConfigureAwait(false);

            var snapshotBefore = extensions.Manager.GetSnapshot();
            int checkedCount = snapshotBefore.Extensions.Count;

            var cachedMap = extensionUpdateCandidates.Peek();
            List<ExtensionUpdateCandidate> pending = [with(capacity: cachedMap.Count)];
            foreach (var cand in cachedMap.Values)
                pending.Add(cand);
            pending.Sort(CompareUpdateCandidates);

            int updatesFoundCount = pending.Count;
            if (updatesFoundCount == 0)
            {
                await ApplyOpenVsxUiUpdateAsync(() =>
                {
                    extensionUpdatingAll.Value = false;
                    extensionUpdateProgressText.Value = null;
                    ShowNotificationOnUi(
                        NotificationSeverity.Info,
                        checkedCount == 0 ? L("extupd.noneInstalled") : L("extupd.allUpToDateCount", checkedCount),
                        source: L("extupd.source"));
                }, CancellationToken.None).ConfigureAwait(false);

                return new ExtensionBatchUpdateReport(checkedCount, 0, 0, 0, [], []);
            }

            List<string> updatedIds = [with(capacity: pending.Count)];
            List<(string ExtensionId, string Error)> failures = [];

            for (int i = 0; i < pending.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var cand = pending[i];
                int step = i + 1;
                var progressMsg = L("extupd.updatingProgress", step, pending.Count, cand.DisplayName);

                await ApplyOpenVsxUiUpdateAsync(() =>
                {
                    extensionUpdateProgressText.Value = progressMsg;
                }, ct).ConfigureAwait(false);

                try
                {
                    var result = await UpdateSingleExtensionAsync(cand.ExtensionId, ct).ConfigureAwait(false);
                    if (result.Succeeded)
                    {
                        updatedIds.Add(cand.ExtensionId);
                    }
                    else
                    {
                        var reason = string.IsNullOrWhiteSpace(result.FailureMessage)
                            ? L("extupd.updateFailedCode", result.FailureCode)
                            : result.FailureMessage;
                        failures.Add((cand.ExtensionId, reason));
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures.Add((cand.ExtensionId, ex.Message));
                }
            }

            var refreshedSnapshot = extensions.Manager.GetSnapshot();
            var updatedCount = updatedIds.Count;
            var failedCount = failures.Count;

            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                extensionCatalog.Value = extensions.ProjectDisplayCatalog(refreshedSnapshot);
                extensionHostStatus.Value = extensions.GetStatusSnapshot();
                SyncExtensionConfigurationSchemas(refreshedSnapshot);
                commandService?.SyncContributions();
                extensionUpdatingAll.Value = false;
                extensionUpdateProgressText.Value = null;

                if (failedCount == 0)
                {
                    ShowNotificationOnUi(
                        NotificationSeverity.Info,
                        L("extupd.updatedCount", updatedCount),
                        source: L("extupd.source"));
                }
                else if (updatedCount > 0)
                {
                    ShowNotificationOnUi(
                        NotificationSeverity.Warning,
                        L("extupd.updatedCountWithFailures", updatedCount, failedCount),
                        source: L("extupd.source"));
                }
                else
                {
                    ShowNotificationOnUi(
                        NotificationSeverity.Warning,
                        L("extupd.batchFailed", failedCount, failures[0].Error),
                        source: L("extupd.source"));
                }
            }, CancellationToken.None).ConfigureAwait(false);

            return new ExtensionBatchUpdateReport(
                CheckedCount: checkedCount,
                UpdatesFoundCount: updatesFoundCount,
                UpdatedCount: updatedCount,
                FailedCount: failedCount,
                UpdatedIds: updatedIds,
                Failures: failures);
        }
        finally
        {
            Interlocked.Exchange(ref extensionBatchUpdateInFlight, 0);
            if (extensionUpdatingAll.Peek() || extensionUpdateProgressText.Peek() is not null)
            {
                await ApplyOpenVsxUiUpdateAsync(() =>
                {
                    extensionUpdatingAll.Value = false;
                    extensionUpdateProgressText.Value = null;
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    // ---- UI Triggers, Outdated Filter & Auto-Check ----

    public void TriggerCheckAllExtensionUpdatesFromUi(bool notifyUser = true)
    {
        EnsureOpenVsxLifecycleHooked();
        if (openVsxCheckingUpdates.Peek() ||
            extensionUpdatingAll.Peek() ||
            Volatile.Read(ref openVsxDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return;
        }

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "extensions.check_all_updates",
            async ct =>
            {
                try
                {
                    await CheckAllExtensionUpdatesAsync(notifyUser, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    public void TriggerUpdateSingleExtensionFromUi(string extensionId)
    {
        EnsureOpenVsxLifecycleHooked();
        if (string.IsNullOrWhiteSpace(extensionId) ||
            extensionUpdatingAll.Peek() ||
            Volatile.Read(ref openVsxDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return;
        }

        var trimmedId = extensionId.Trim();
        if (openVsxInstallingStatus.Peek().ContainsKey(trimmedId))
            return;

        extensionUpdateCandidates.Peek().TryGetValue(trimmedId, out var candidateSnapshot);

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "extensions.update_single",
            async ct =>
            {
                try
                {
                    var result = await UpdateSingleExtensionAsync(trimmedId, ct).ConfigureAwait(false);
                    var displayName = candidateSnapshot?.DisplayName ?? result.Extension?.DisplayName ?? trimmedId;
                    var version = result.Extension?.Version ?? candidateSnapshot?.AvailableVersion;

                    await ApplyOpenVsxUiUpdateAsync(() =>
                    {
                        if (result.Succeeded)
                        {
                            ShowNotificationOnUi(
                                NotificationSeverity.Info,
                                string.IsNullOrWhiteSpace(version)
                                    ? L("extupd.updatedExtension", displayName)
                                    : L("extupd.updatedExtensionVersion", displayName, version),
                                source: L("extupd.source"));
                        }
                        else
                        {
                            ShowNotificationOnUi(
                                NotificationSeverity.Warning,
                                result.FailureMessage ?? L("extupd.updateExtensionFailed", displayName),
                                source: L("extupd.source"));
                        }
                    }, CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    public void TriggerUpdateAllExtensionsFromUi()
    {
        EnsureOpenVsxLifecycleHooked();
        if (extensionUpdatingAll.Peek() ||
            Volatile.Read(ref openVsxDetached) != 0 ||
            !WindowScope.IsActive)
        {
            return;
        }

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "extensions.update_all",
            async ct =>
            {
                try
                {
                    await UpdateAllAvailableExtensionsAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    public void ShowOutdatedExtensionsOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ShowOutdatedExtensionsOnUi);
            return;
        }

        ClearCustomActivityContainerOnUi();
        sidebar.Value = View.Extensions;
        extensionOutdatedFilterActive.Value = true;

        if (extensionUpdatesLastCheckedUtc.Peek() is null && !openVsxCheckingUpdates.Peek())
            TriggerCheckAllExtensionUpdatesFromUi(notifyUser: false);
    }

    public void ToggleExtensionOutdatedFilterOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleExtensionOutdatedFilterOnUi);
            return;
        }

        extensionOutdatedFilterActive.Value = !extensionOutdatedFilterActive.Peek();
    }

    public void ScheduleAutoCheckExtensionUpdatesIfEnabledOnUi()
    {
        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return;

        bool autoCheckEnabled = ConfigurationSnapshot.Get<bool>(ExtensionsAutoCheckUpdatesSettingKey, fallback: false);
        if (!autoCheckEnabled)
            return;

        if (Interlocked.Exchange(ref extensionAutoCheckScheduled, 1) != 0)
            return;

        TriggerCheckAllExtensionUpdatesFromUi(notifyUser: false);
    }

    // ---- Theme-Aware Extensions Sidebar Update Banner ----

    private readonly record struct ExtensionUpdatesThemePalette(
        string PanelBg,
        string CardBg,
        string BorderColor,
        string Foreground,
        string BrightForeground,
        string MutedForeground,
        string Accent,
        string AccentForeground,
        string PillBg,
        string PillBorder,
        string PillActiveBg,
        string PillActiveBorder,
        string PillActiveFg,
        string VersionPillBg,
        string VersionPillBorder,
        string VersionPillFg,
        string OpenVsxBadgeBg,
        string OpenVsxBadgeBorder,
        string OpenVsxBadgeFg,
        string OfficialBadgeBg,
        string OfficialBadgeBorder,
        string OfficialBadgeFg);

    internal void RenderExtensionUpdatesBannerOnUi(NodeList body)
    {
        ArgumentNullException.ThrowIfNull(body);
        EnsureOpenVsxLifecycleHooked();

        // Reactive subscriptions for appearance & extension update state.
        _ = appearanceRevision.Value;
        var candidates = extensionUpdateCandidates.Value;
        var lastCheckedUtc = extensionUpdatesLastCheckedUtc.Value;
        var isChecking = openVsxCheckingUpdates.Value;
        var isUpdatingAll = extensionUpdatingAll.Value;
        var progressText = extensionUpdateProgressText.Value;
        var outdatedFilter = extensionOutdatedFilterActive.Value;
        var installingMap = openVsxInstallingStatus.Value;

        var theme = BuiltInColorThemeCatalog.ResolveDescriptor(ResolvedActiveColorThemeIdOnUi);
        var palette = ResolveExtensionUpdatesPalette(theme);

        // Top action bar: 检查更新, @outdated filter pill, and primary 全部更新 (N) when updates exist.
        bool checkDisabled = isChecking || isUpdatingAll;
        var checkIcon = Glyph(isChecking ? ArcIcons.LoaderCircle : ArcIcons.RefreshCw, 12, spin: isChecking);
        var checkBtn = CreateUpdatePanelButton(
            label: isChecking ? L("extupd.checkingShort") : L("extupd.checkForUpdates"),
            cls: "wb-ext-btn",
            onClick: () => TriggerCheckAllExtensionUpdatesFromUi(notifyUser: true),
            disabled: checkDisabled,
            style: BuildSecondaryButtonStyle(palette, checkDisabled),
            checkIcon,
            new Text(isChecking ? L("extupd.checkingEllipsis") : L("extupd.checkAction")));
        checkBtn.Attributes["data-slot"] = "extensions-check-updates-btn";

        var filterIcon = Glyph(ArcIcons.Filter, 11);
        var filterLabel = candidates.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"@outdated ({candidates.Count})")
            : "@outdated";
        var filterBtn = CreateUpdatePanelButton(
            label: outdatedFilter ? L("extupd.clearOutdatedFilter") : L("extupd.showOutdatedOnly"),
            cls: "wb-ext-btn",
            onClick: ToggleExtensionOutdatedFilterOnUi,
            disabled: false,
            style: outdatedFilter
                ? $"height:22px;padding:0 7px;border-radius:3px;font-size:11px;display:flex;flex-direction:row;align-items:center;gap:4px;background:{palette.PillActiveBg};border:1px solid {palette.PillActiveBorder};color:{palette.PillActiveFg};"
                : $"height:22px;padding:0 7px;border-radius:3px;font-size:11px;display:flex;flex-direction:row;align-items:center;gap:4px;background:{palette.PillBg};border:1px solid {palette.PillBorder};color:{palette.Foreground};",
            filterIcon,
            new Text(filterLabel));
        filterBtn.Attributes["data-slot"] = "extensions-outdated-filter-btn";
        filterBtn.Attributes["aria-pressed"] = outdatedFilter ? "true" : "false";
        filterBtn.Attributes["data-active"] = outdatedFilter ? "true" : "false";

        NodeList toolbarChildren =
        [
            with(capacity: candidates.Count > 0 ? 4 : 2),
            checkBtn,
            filterBtn,
        ];

        if (candidates.Count > 0)
        {
            toolbarChildren.Add(new Div { Class = "wb-fill" });

            bool updateAllDisabled = isUpdatingAll || isChecking;
            var updateAllLabel = isUpdatingAll
                ? L("extupd.updatingEllipsis")
                : L("extupd.updateAllCount", candidates.Count);
            var updateAllBtn = CreateUpdatePanelButton(
                label: L("extupd.updateAllTooltip", candidates.Count),
                cls: "wb-ext-btn wb-ext-btn-primary",
                onClick: TriggerUpdateAllExtensionsFromUi,
                disabled: updateAllDisabled,
                style: BuildPrimaryButtonStyle(palette),
                Glyph(isUpdatingAll ? ArcIcons.LoaderCircle : ArcIcons.Download, 12, spin: isUpdatingAll),
                new Text(updateAllLabel));
            updateAllBtn.Attributes["data-slot"] = "extensions-update-all-btn";
            toolbarChildren.Add(updateAllBtn);
        }

        var toolbar = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;gap:5px;min-width:0;",
            Children = toolbarChildren,
        };
        toolbar.Attributes["data-slot"] = "extensions-updates-toolbar";

        // Compact status line.
        var statusText = BuildUpdatesStatusLine(candidates.Count, lastCheckedUtc, isChecking, progressText);
        var statusLine = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;gap:5px;font-size:11px;color:{palette.MutedForeground};min-width:0;",
            Children =
            [
                new Text(statusText) { Class = "wb-truncate", Style = $"color:{palette.MutedForeground};" },
            ],
        };
        statusLine.Attributes["data-slot"] = "extensions-updates-status";

        NodeList panelChildren =
        [
            with(capacity: 3 + candidates.Count),
            toolbar,
        ];

        if (isChecking || isUpdatingAll)
            panelChildren.Add(WorkbenchMotion.BuildProgressBar("extensions-updates-progress", active: true));

        panelChildren.Add(statusLine);

        if (candidates.Count > 0)
        {
            List<ExtensionUpdateCandidate> ordered = [with(capacity: candidates.Count)];
            foreach (var cand in candidates.Values)
                ordered.Add(cand);
            ordered.Sort(CompareUpdateCandidates);

            NodeList cardsList = [with(capacity: ordered.Count)];
            for (int i = 0; i < ordered.Count; i++)
            {
                var cand = ordered[i];
                cardsList.Add(BuildUpdateCandidateCard(cand, isUpdatingAll, installingMap, palette));
            }

            var cardsContainer = new Div
            {
                Style = "display:flex;flex-direction:column;gap:5px;min-width:0;margin-top:2px;",
                Children = cardsList,
            };
            cardsContainer.Attributes["data-slot"] = "extensions-updates-list";
            panelChildren.Add(cardsContainer);
        }

        var panel = new Div
        {
            Key = "extensions-updates-panel",
            Class = "wb-ext-updates-panel",
            Style = $"display:flex;flex-direction:column;gap:5px;margin:6px 10px 6px;padding:7px 8px;border-radius:4px;background:{palette.PanelBg};border:1px solid {palette.BorderColor};color:{palette.Foreground};min-width:0;",
            Children = panelChildren,
        };
        panel.Attributes["data-slot"] = "extensions-updates-panel";
        panel.Attributes["data-theme-id"] = theme.Id;
        panel.Attributes["data-theme-kind"] = theme.BaseKind;
        panel.Attributes["data-update-count"] = candidates.Count.ToString(CultureInfo.InvariantCulture);
        panel.Attributes["data-outdated-filter"] = outdatedFilter ? "true" : "false";
        panel.Attributes["data-checking"] = isChecking ? "true" : "false";
        panel.Attributes["data-updating-all"] = isUpdatingAll ? "true" : "false";

        body.Add(panel);
    }

    private Node BuildUpdateCandidateCard(
        ExtensionUpdateCandidate cand,
        bool isUpdatingAll,
        IReadOnlyDictionary<string, string> installingMap,
        ExtensionUpdatesThemePalette palette)
    {
        bool isOfficial = cand.Source is ExtensionUpdateSource.LocalOfficialCatalog or ExtensionUpdateSource.OfficialRelease;
        var sourceLabel = isOfficial ? L("extupd.officialGallery") : "Open VSX";
        var sourceBg = isOfficial ? palette.OfficialBadgeBg : palette.OpenVsxBadgeBg;
        var sourceBorder = isOfficial ? palette.OfficialBadgeBorder : palette.OpenVsxBadgeBorder;
        var sourceFg = isOfficial ? palette.OfficialBadgeFg : palette.OpenVsxBadgeFg;

        var sourceBadge = new Text(sourceLabel)
        {
            Style = $"font-size:10px;padding:1px 5px;border-radius:3px;flex-shrink:0;background:{sourceBg};border:1px solid {sourceBorder};color:{sourceFg};",
        };
        sourceBadge.Attributes["data-slot"] = "extension-update-source-badge";

        var topRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;min-width:0;",
            Children =
            [
                new Text(cand.DisplayName)
                {
                    Class = "wb-truncate",
                    Style = $"font-size:12px;font-weight:600;color:{palette.BrightForeground};flex:1;min-width:0;",
                },
                sourceBadge,
            ],
        };

        var versionTransition = $"v{cand.InstalledVersion} → v{cand.AvailableVersion}";
        var versionPill = new Text(versionTransition)
        {
            Style = $"font-size:10px;padding:1px 6px;border-radius:3px;flex-shrink:0;background:{palette.VersionPillBg};border:1px solid {palette.VersionPillBorder};color:{palette.VersionPillFg};",
        };
        versionPill.Attributes["data-slot"] = "extension-update-version-pill";

        bool hasPerExtStatus = installingMap.TryGetValue(cand.ExtensionId, out var perExtStatus);
        bool singleDisabled = isUpdatingAll || hasPerExtStatus;
        var singleBtnText = hasPerExtStatus
            ? perExtStatus!
            : (isUpdatingAll ? L("extupd.waiting") : L("extupd.updateAction"));

        var capturedId = cand.ExtensionId;
        var singleBtn = CreateUpdatePanelButton(
            label: L("extupd.updateTooltip", cand.DisplayName, cand.AvailableVersion),
            cls: "wb-ext-btn wb-ext-btn-primary",
            onClick: () => TriggerUpdateSingleExtensionFromUi(capturedId),
            disabled: singleDisabled,
            style: BuildPrimaryButtonStyle(palette),
            Glyph(singleDisabled ? ArcIcons.LoaderCircle : ArcIcons.ArrowUp, 11, spin: singleDisabled),
            new Text(singleBtnText));
        singleBtn.Attributes["data-slot"] = "extension-update-single-btn";
        singleBtn.Attributes["data-extension-id"] = cand.ExtensionId;

        var bottomRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;min-width:0;",
            Children =
            [
                versionPill,
                singleBtn,
            ],
        };

        var card = new Div
        {
            Key = "ext-update-card:" + cand.ExtensionId,
            Class = "wb-ext-update-card",
            Style = $"display:flex;flex-direction:column;gap:4px;padding:6px 7px;border-radius:3px;background:{palette.CardBg};border:1px solid {palette.BorderColor};min-width:0;",
            Children =
            [
                topRow,
                bottomRow,
            ],
        };
        card.Attributes["data-slot"] = "extension-update-card";
        card.Attributes["data-extension-id"] = cand.ExtensionId;
        card.Attributes["data-update-source"] = isOfficial ? "local-official" : "openvsx";
        card.Attributes["title"] = $"{cand.DisplayName} ({cand.ExtensionId}): {versionTransition} · {sourceLabel}";
        return card;
    }

    // ---- Source Loaders & Helpers ----

    private string? ResolveLocalOfficialCatalogPathForUpdates()
    {
        if (LocalOfficialCatalogPathOverrideForTesting is { } overridePath)
        {
            if (string.IsNullOrWhiteSpace(overridePath))
                return null;
            var expanded = Path.GetFullPath(overridePath.Trim());
            return File.Exists(expanded) ? expanded : null;
        }

        return OfficialExtensionCatalogLoader.TryFindCatalogPath();
    }

    private async Task<Dictionary<string, ExtensionUpdateCandidate>> LoadLocalOfficialCatalogUpdatesAsync(
        IReadOnlyList<InstalledExtensionDescriptor> installedExtensions,
        CancellationToken ct)
    {
        Dictionary<string, ExtensionUpdateCandidate> updates = [with(StringComparer.OrdinalIgnoreCase)];
        if (installedExtensions.Count == 0)
            return updates;

        var catalogPath = ResolveLocalOfficialCatalogPathForUpdates();
        if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
            return updates;

        Dictionary<string, InstalledExtensionDescriptor> installedById =
            [with(installedExtensions.Count, StringComparer.OrdinalIgnoreCase)];
        for (int i = 0; i < installedExtensions.Count; i++)
            installedById[installedExtensions[i].ExtensionId] = installedExtensions[i];

        try
        {
            var rawBytes = await File.ReadAllBytesAsync(catalogPath, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(rawBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("extensions", out var extArray) ||
                extArray.ValueKind != JsonValueKind.Array)
            {
                return updates;
            }

            var catalogDir = Path.GetFullPath(Path.GetDirectoryName(catalogPath)!);
            var allowedRoot = string.Equals(Path.GetFileName(catalogDir), "registry", StringComparison.OrdinalIgnoreCase) &&
                              Directory.GetParent(catalogDir) is { } repoParent
                ? Path.GetFullPath(repoParent.FullName)
                : catalogDir;

            foreach (var elem in extArray.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;

                var publisher = ReadCatalogJsonString(elem, "publisher");
                var name = ReadCatalogJsonString(elem, "name");
                var id = ReadCatalogJsonString(elem, "id");
                if (string.IsNullOrWhiteSpace(id) &&
                    !string.IsNullOrWhiteSpace(publisher) &&
                    !string.IsNullOrWhiteSpace(name))
                {
                    id = $"{publisher}.{name}";
                }

                var version = ReadCatalogJsonString(elem, "version");
                var relVsix = ReadCatalogJsonString(elem, "vsixRelativePath");
                if (string.IsNullOrWhiteSpace(id) ||
                    string.IsNullOrWhiteSpace(version) ||
                    string.IsNullOrWhiteSpace(relVsix))
                {
                    continue;
                }

                if (!installedById.TryGetValue(id, out var installed))
                    continue;

                if (!OpenVsxRegistryClient.IsNewerVersion(version, installed.Version))
                    continue;

                var fullVsix = ResolveSafeCatalogVsixPath(allowedRoot, catalogDir, relVsix);
                if (fullVsix is null)
                    continue;

                var displayName = ReadCatalogJsonString(elem, "displayName");
                var expectedSha256 = ReadCatalogJsonString(elem, "sha256");

                var candidate = new ExtensionUpdateCandidate(
                    ExtensionId: installed.ExtensionId,
                    Publisher: !string.IsNullOrWhiteSpace(publisher) ? publisher : installed.Publisher,
                    Name: !string.IsNullOrWhiteSpace(name) ? name : installed.Name,
                    DisplayName: !string.IsNullOrWhiteSpace(displayName)
                        ? displayName
                        : (installed.DisplayName ?? installed.ExtensionId),
                    InstalledVersion: installed.Version,
                    AvailableVersion: version,
                    Source: ExtensionUpdateSource.LocalOfficialCatalog,
                    OpenVsxSummary: null,
                    LocalVsixPath: fullVsix,
                    ExpectedSha256: string.IsNullOrWhiteSpace(expectedSha256) ? null : expectedSha256);

                if (!updates.TryGetValue(installed.ExtensionId, out var existing) ||
                    OpenVsxRegistryClient.IsNewerVersion(candidate.AvailableVersion, existing.AvailableVersion))
                {
                    updates[installed.ExtensionId] = candidate;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Malformed or unreadable local catalog must never abort update checking.
        }

        return updates;
    }

    private async Task<Dictionary<string, ExtensionUpdateCandidate>> LoadRemoteOfficialReleaseUpdatesAsync(
        IReadOnlyList<InstalledExtensionDescriptor> installedExtensions,
        CancellationToken ct)
    {
        Dictionary<string, ExtensionUpdateCandidate> updates = [with(StringComparer.OrdinalIgnoreCase)];
        if (installedExtensions.Count == 0 || !ShouldFetchRemoteOfficialCatalog())
            return updates;

        try
        {
            var client = ResolveOfficialCatalogClient();
            var feedOverride = ReadConfiguredOfficialExtensionsFeedUrl();
            var remote = await client.FetchLatestCatalogAsync(feedOverride, ct).ConfigureAwait(false);
            if (remote is null || remote.Extensions.Count == 0)
                return updates;

            var remoteSnapshot = OfficialExtensionCatalogLoader.FromRemote(remote);
            Dictionary<string, InstalledExtensionDescriptor> installedById =
                [with(installedExtensions.Count, StringComparer.OrdinalIgnoreCase)];
            for (int i = 0; i < installedExtensions.Count; i++)
                installedById[installedExtensions[i].ExtensionId] = installedExtensions[i];

            for (int i = 0; i < remoteSnapshot.Extensions.Count; i++)
            {
                var entry = remoteSnapshot.Extensions[i];
                if (!entry.HasDownloadUrl || !installedById.TryGetValue(entry.Id, out var installed))
                    continue;
                if (!OpenVsxRegistryClient.IsNewerVersion(entry.Version, installed.Version))
                    continue;

                updates[installed.ExtensionId] = new ExtensionUpdateCandidate(
                    ExtensionId: installed.ExtensionId,
                    Publisher: entry.Publisher,
                    Name: entry.Name,
                    DisplayName: !string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.DisplayName : (installed.DisplayName ?? installed.ExtensionId),
                    InstalledVersion: installed.Version,
                    AvailableVersion: entry.Version,
                    Source: ExtensionUpdateSource.OfficialRelease,
                    OpenVsxSummary: null,
                    LocalVsixPath: null,
                    ExpectedSha256: entry.ExpectedSha256,
                    OfficialEntry: entry);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Network/rate-limit failures for remote official releases must never abort update checking.
        }

        return updates;
    }

    private async Task<Dictionary<string, ExtensionUpdateCandidate>> CheckOpenVsxRegistryUpdatesConcurrentlyAsync(
        IReadOnlyList<InstalledExtensionDescriptor> installedExtensions,
        CancellationToken ct)
    {
        Dictionary<string, ExtensionUpdateCandidate> updates = [with(StringComparer.OrdinalIgnoreCase)];
        if (installedExtensions.Count == 0)
            return updates;

        OpenVsxRegistryClient client = ResolveOpenVsxClient();
        string hostPlatform = extensions.Manager.HostEnvironment.TargetPlatform;

        using var throttle = new SemaphoreSlim(MaxConcurrentExtensionUpdateChecks, MaxConcurrentExtensionUpdateChecks);
        var tasks = new Task<ExtensionUpdateCandidate?>[installedExtensions.Count];

        for (int i = 0; i < installedExtensions.Count; i++)
        {
            var installed = installedExtensions[i];
            tasks[i] = CheckSingleOpenVsxExtensionAsync(client, installed, hostPlatform, throttle, ct);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (int i = 0; i < results.Length; i++)
        {
            if (results[i] is { } candidate)
                updates[candidate.ExtensionId] = candidate;
        }

        return updates;
    }

    private static async Task<ExtensionUpdateCandidate?> CheckSingleOpenVsxExtensionAsync(
        OpenVsxRegistryClient client,
        InstalledExtensionDescriptor installed,
        string hostPlatform,
        SemaphoreSlim throttle,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(installed.Publisher) || string.IsNullOrWhiteSpace(installed.Name))
            return null;
        // Official extensions update only from the GitHub Release catalog, never from a same-named registry entry.
        if (OfficialExtensionCatalogOptions.IsOfficialPublisher(installed.Publisher))
            return null;

        await throttle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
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
                return null;
            }
            catch (HttpRequestException)
            {
                return null;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            catch (TimeoutException)
            {
                return null;
            }
            catch (JsonException)
            {
                return null;
            }

            if (detail is null)
                return null;

            if (!OpenVsxRegistryClient.IsNewerVersion(detail.Version, installed.Version))
                return null;

            if (!client.ResolveTargetPlatformDownload(detail, hostPlatform).IsCompatible)
                return null;

            var summary = detail.ToSummary();
            return new ExtensionUpdateCandidate(
                ExtensionId: installed.ExtensionId,
                Publisher: !string.IsNullOrWhiteSpace(detail.Namespace) ? detail.Namespace : installed.Publisher,
                Name: !string.IsNullOrWhiteSpace(detail.Name) ? detail.Name : installed.Name,
                DisplayName: !string.IsNullOrWhiteSpace(detail.DisplayName)
                    ? detail.DisplayName
                    : (installed.DisplayName ?? installed.ExtensionId),
                InstalledVersion: installed.Version,
                AvailableVersion: detail.Version,
                Source: ExtensionUpdateSource.OpenVsx,
                OpenVsxSummary: summary,
                LocalVsixPath: null,
                ExpectedSha256: null);
        }
        finally
        {
            throttle.Release();
        }
    }

    private void RemoveExtensionUpdateCandidateDirectOnUi(string extensionId)
    {
        var current = extensionUpdateCandidates.Peek();
        if (!current.ContainsKey(extensionId))
            return;

        Dictionary<string, ExtensionUpdateCandidate> next =
            [with(current.Count, StringComparer.OrdinalIgnoreCase)];
        foreach (var (key, value) in current)
        {
            if (!string.Equals(key, extensionId, StringComparison.OrdinalIgnoreCase))
                next[key] = value;
        }

        extensionUpdateCandidates.Value = next.Count == 0
            ? EmptyExtensionUpdateCandidates
            : new ReadOnlyDictionary<string, ExtensionUpdateCandidate>(next);
    }

    private static ExtensionUpdateCandidate SelectPreferredUpdateCandidate(
        ExtensionUpdateCandidate localCandidate,
        ExtensionUpdateCandidate openVsxCandidate)
    {
        if (OpenVsxRegistryClient.IsNewerVersion(openVsxCandidate.AvailableVersion, localCandidate.AvailableVersion))
            return openVsxCandidate;

        if (OpenVsxRegistryClient.IsNewerVersion(localCandidate.AvailableVersion, openVsxCandidate.AvailableVersion))
            return localCandidate;

        // Equal SemVer tie: prefer LocalOfficialCatalog when verified (has SHA-256 and existing local VSIX).
        bool localVerified = !string.IsNullOrWhiteSpace(localCandidate.ExpectedSha256) &&
                             !string.IsNullOrWhiteSpace(localCandidate.LocalVsixPath) &&
                             File.Exists(localCandidate.LocalVsixPath);
        return localVerified ? localCandidate : openVsxCandidate;
    }

    private static int CompareUpdateCandidates(ExtensionUpdateCandidate a, ExtensionUpdateCandidate b)
    {
        int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.ExtensionId, b.ExtensionId);
    }

    private static string? ReadCatalogJsonString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;

    private static string? ResolveSafeCatalogVsixPath(string allowedRoot, string catalogDir, string relativePath)
    {
        var normalizedRel = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var fromRoot = Path.GetFullPath(Path.Combine(allowedRoot, normalizedRel));
        if (IsPathWithinAllowedRoot(fromRoot, allowedRoot) && File.Exists(fromRoot))
            return fromRoot;

        if (!string.Equals(catalogDir, allowedRoot, StringComparison.OrdinalIgnoreCase))
        {
            var fromCatalogDir = Path.GetFullPath(Path.Combine(catalogDir, normalizedRel));
            if (IsPathWithinAllowedRoot(fromCatalogDir, allowedRoot) && File.Exists(fromCatalogDir))
                return fromCatalogDir;
        }

        return null;
    }

    private static bool IsPathWithinAllowedRoot(string candidatePath, string allowedRoot)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var rootWithSep = allowedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? allowedRoot
            : allowedRoot + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(rootWithSep, cmp);
    }

    private string BuildUpdatesStatusLine(
        int candidateCount,
        DateTimeOffset? lastCheckedUtc,
        bool isChecking,
        string? progressText)
    {
        if (!string.IsNullOrWhiteSpace(progressText))
            return progressText;

        if (isChecking)
            return L("extupd.checking");

        string? timeText = lastCheckedUtc is { } checkedAt
            ? checkedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)
            : null;

        if (candidateCount > 0)
        {
            return timeText is not null
                ? L("extupd.statusFoundWithTime", candidateCount, timeText)
                : L("extupd.statusFound", candidateCount);
        }

        if (timeText is not null)
            return L("extupd.statusUpToDateWithTime", timeText);

        return L("extupd.statusClickToCheck");
    }

    private static Button CreateUpdatePanelButton(
        string label,
        string cls,
        Action onClick,
        bool disabled,
        string style,
        params Node[] children)
    {
        var btn = ActionButton(label, cls, disabled ? static () => { } : onClick, children);
        if (disabled)
        {
            btn.Attributes["aria-disabled"] = "true";
            btn.Style = style + "opacity:0.58;cursor:default;";
        }
        else
        {
            btn.Style = style;
        }
        return btn;
    }

    private static string BuildSecondaryButtonStyle(ExtensionUpdatesThemePalette palette, bool disabled) =>
        $"height:22px;padding:0 7px;border-radius:3px;font-size:11px;display:flex;flex-direction:row;align-items:center;gap:4px;background:{palette.PillBg};border:1px solid {palette.PillBorder};color:{(disabled ? palette.MutedForeground : palette.Foreground)};";

    private static string BuildPrimaryButtonStyle(ExtensionUpdatesThemePalette palette) =>
        $"height:22px;padding:0 8px;border-radius:3px;font-size:11px;font-weight:600;display:flex;flex-direction:row;align-items:center;gap:4px;background:{palette.Accent};border:1px solid {palette.Accent};color:{palette.AccentForeground};";

    private static ExtensionUpdatesThemePalette ResolveExtensionUpdatesPalette(BuiltInColorThemeDescriptor theme)
    {
        bool isLight = theme.IsLight;
        bool isHc = theme.IsHighContrast;
        bool accentNeedsDarkText = isHc ||
            string.Equals(theme.Id, "Monokai Pro", StringComparison.OrdinalIgnoreCase);

        if (isHc)
        {
            return new ExtensionUpdatesThemePalette(
                PanelBg: "#000000",
                CardBg: "#000000",
                BorderColor: "#6fc3df",
                Foreground: "#ffffff",
                BrightForeground: "#ffffff",
                MutedForeground: "#d4d4d4",
                Accent: theme.Accent,
                AccentForeground: "#000000",
                PillBg: "#000000",
                PillBorder: "#6fc3df",
                PillActiveBg: theme.Accent,
                PillActiveBorder: theme.Accent,
                PillActiveFg: "#000000",
                VersionPillBg: "#000000",
                VersionPillBorder: "#6fc3df",
                VersionPillFg: "#6fc3df",
                OpenVsxBadgeBg: "#000000",
                OpenVsxBadgeBorder: "#89d185",
                OpenVsxBadgeFg: "#89d185",
                OfficialBadgeBg: "#000000",
                OfficialBadgeBorder: "#ffd866",
                OfficialBadgeFg: "#ffd866");
        }

        if (isLight)
        {
            return new ExtensionUpdatesThemePalette(
                PanelBg: "#f3f3f3",
                CardBg: "#ffffff",
                BorderColor: "#dcdcdc",
                Foreground: "#24292f",
                BrightForeground: "#1f2328",
                MutedForeground: "#656d76",
                Accent: theme.Accent,
                AccentForeground: "#ffffff",
                PillBg: "rgba(0,0,0,0.04)",
                PillBorder: "#d0d7de",
                PillActiveBg: "rgba(0,95,184,0.12)",
                PillActiveBorder: theme.Accent,
                PillActiveFg: theme.Accent,
                VersionPillBg: "rgba(0,95,184,0.09)",
                VersionPillBorder: "rgba(0,95,184,0.30)",
                VersionPillFg: "#005fb8",
                OpenVsxBadgeBg: "rgba(26,127,55,0.10)",
                OpenVsxBadgeBorder: "rgba(26,127,55,0.28)",
                OpenVsxBadgeFg: "#1a7f37",
                OfficialBadgeBg: "rgba(154,103,0,0.11)",
                OfficialBadgeBorder: "rgba(154,103,0,0.30)",
                OfficialBadgeFg: "#9a6700");
        }

        return new ExtensionUpdatesThemePalette(
            PanelBg: theme.Chrome,
            CardBg: theme.Bg,
            BorderColor: "#2b2b2b",
            Foreground: "#cccccc",
            BrightForeground: "#ffffff",
            MutedForeground: "#8c8c8c",
            Accent: theme.Accent,
            AccentForeground: accentNeedsDarkText ? "#1a1a1a" : "#ffffff",
            PillBg: "rgba(255,255,255,0.05)",
            PillBorder: "rgba(255,255,255,0.12)",
            PillActiveBg: "rgba(0,120,212,0.24)",
            PillActiveBorder: theme.Accent,
            PillActiveFg: "#ffffff",
            VersionPillBg: "rgba(0,120,212,0.16)",
            VersionPillBorder: "rgba(0,120,212,0.38)",
            VersionPillFg: "#9cdcfe",
            OpenVsxBadgeBg: "rgba(115,201,145,0.14)",
            OpenVsxBadgeBorder: "rgba(115,201,145,0.34)",
            OpenVsxBadgeFg: "#8be0a2",
            OfficialBadgeBg: "rgba(204,167,0,0.16)",
            OfficialBadgeBorder: "rgba(204,167,0,0.36)",
            OfficialBadgeFg: "#f2c97d");
    }
}
