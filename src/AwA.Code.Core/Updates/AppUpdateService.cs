using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Updates;

/// <summary>
/// Thread-safe, Native AOT-safe application update coordinator managing background checks,
/// manual checks, download/verification/extraction staging, persisted update state, and
/// restart-to-update handoff.
/// </summary>
public sealed class AppUpdateService : IAsyncDisposable
{
    private readonly GitHubReleaseUpdateClient client;
    private readonly bool ownsClient;
    private readonly UpdateFeedOptions baseOptions;
    private readonly string stagingRoot;
    private readonly string stateFilePath;
    private readonly IDiagnosticSink diagnostics;
    private readonly Func<UpdateInstallTarget> installTargetResolver;
    private readonly Func<ProcessStartInfo, bool>? processStarterOverride;
    private readonly OSPlatform? targetOsOverride;
    private readonly UiLocalizer? localizer;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly Lock stateGate = new();
    private readonly CancellationTokenSource lifetimeCts = new();

    private UpdateState currentState = new UpdateState.Idle();
    private PersistedUpdateState persistedState;
    private Func<UpdateSettingsSnapshot>? settingsProvider;
    private Task? backgroundLoopTask;
    private int disposed;

    public AppUpdateService(
        string profileDirectory,
        UpdateFeedOptions? options = null,
        GitHubReleaseUpdateClient? client = null,
        IDiagnosticSink? diagnostics = null,
        Func<UpdateInstallTarget>? installTargetResolver = null,
        Func<ProcessStartInfo, bool>? processStarterOverride = null,
        OSPlatform? targetOsOverride = null,
        UiLocalizer? localizer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);

        baseOptions = options ?? new UpdateFeedOptions();
        stagingRoot = !string.IsNullOrWhiteSpace(baseOptions.StagingDirectory)
            ? Path.GetFullPath(baseOptions.StagingDirectory)
            : Path.Combine(Path.GetFullPath(profileDirectory), "updates");
        stateFilePath = Path.Combine(stagingRoot, "state.json");

        this.localizer = localizer;
        this.client = client ?? new GitHubReleaseUpdateClient { Localizer = localizer };
        ownsClient = client is null;
        this.diagnostics = diagnostics ?? NullDiagnosticSink.Instance;
        this.installTargetResolver = installTargetResolver ?? (() => UpdateInstaller.EvaluateInstallTarget(localizer: localizer));
        this.processStarterOverride = processStarterOverride;
        this.targetOsOverride = targetOsOverride;

        persistedState = LoadPersistedStateBestEffort();
        RestoreStagedUpdateIfStillNewer();
    }

    public UpdateState CurrentState
    {
        get
        {
            lock (stateGate)
                return currentState;
        }
    }

    public string StagingRootDirectory => stagingRoot;
    public SemVer CurrentVersion => baseOptions.CurrentVersion;
    public string RuntimeIdentifier => baseOptions.RuntimeIdentifier;

    public event Action<UpdateState>? StateChanged;

    /// <summary>
    /// Starts the background startup &amp; periodic update scheduler if not already running.
    /// Respects <see cref="UpdateMode"/> dynamically on every tick.
    /// </summary>
    public void StartBackgroundScheduler(Func<UpdateSettingsSnapshot> settingsProvider)
    {
        ArgumentNullException.ThrowIfNull(settingsProvider);
        if (Volatile.Read(ref disposed) != 0)
            return;

        lock (stateGate)
        {
            this.settingsProvider = settingsProvider;
            if (backgroundLoopTask is not null)
                return;

            backgroundLoopTask = Task.Run(() => RunBackgroundLoopAsync(lifetimeCts.Token));
        }
    }

    /// <summary>
    /// Checks for a newer release according to current settings.
    /// When <paramref name="isManual"/> is <see langword="false"/> and <see cref="UpdateMode.Default"/>
    /// is active, automatically downloads and stages the update in the background.
    /// </summary>
    public async Task<UpdateState> CheckForUpdatesAsync(
        bool isManual = true,
        UpdateSettingsSnapshot? settingsOverride = null,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref disposed) != 0)
            return CurrentState;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var token = linkedCts.Token;

        await operationGate.WaitAsync(token).ConfigureAwait(false);
        UpdateState.ReadyToInstall? previousReady = CurrentState as UpdateState.ReadyToInstall;
        try
        {
            var settings = ResolveSettings(settingsOverride);
            if (!isManual && settings.Mode is UpdateMode.None or UpdateMode.Manual)
            {
                if (settings.Mode == UpdateMode.None)
                    TransitionState(new UpdateState.Disabled(IsManual: false));
                return CurrentState;
            }

            if (isManual && settings.Mode == UpdateMode.None)
            {
                return TransitionState(new UpdateState.Disabled(IsManual: true));
            }

            bool hasValidExistingReady = previousReady is not null &&
                previousReady.Release.Version.CompareTo(baseOptions.CurrentVersion) > 0 &&
                Directory.Exists(previousReady.StagedPayloadDirectory);

            // For background checks, do not re-download if we already have a newer staged update ready on disk.
            if (!isManual && hasValidExistingReady)
            {
                return previousReady!;
            }

            TransitionState(new UpdateState.Checking(isManual));
            diagnostics.RecordEvent(
                DiagnosticCategories.Updates,
                isManual ? "update.check_manual" : "update.check_background",
                DiagnosticSeverity.Info);

            var effectiveOptions = BuildEffectiveFeedOptions(settings);
            var latest = await client.GetLatestReleaseAsync(effectiveOptions, token).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;

            MutatePersistedState(s => s.LastCheckedUtc = now);

            // If we already staged an update that is >= remote latest, preserve and surface ReadyToInstall.
            if (hasValidExistingReady &&
                (latest is null || latest.Version.CompareTo(previousReady!.Release.Version) <= 0))
            {
                return TransitionState(previousReady!);
            }

            if (latest is null || latest.Version.CompareTo(effectiveOptions.CurrentVersion) <= 0)
            {
                return TransitionState(new UpdateState.UpToDate(effectiveOptions.CurrentVersion, now, isManual));
            }

            // Respect skipped version for background checks only; manual check always surfaces it.
            var skippedVersion = ReadPersistedState(static s => s.SkippedVersion);
            if (!isManual &&
                !string.IsNullOrWhiteSpace(skippedVersion) &&
                string.Equals(skippedVersion, latest.Version.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return TransitionState(new UpdateState.UpToDate(effectiveOptions.CurrentVersion, now, IsManual: false));
            }

            var availableState = TransitionState(new UpdateState.Available(latest, isManual));

            // In default mode, background checks auto-download & verify if a matching platform asset exists.
            if (!isManual && settings.Mode == UpdateMode.Default && latest.Asset is not null)
            {
                return await DownloadAndStageCoreAsync(latest, effectiveOptions, token).ConfigureAwait(false);
            }

            return availableState;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (CurrentState is UpdateState.Checking)
                TransitionState(previousReady is not null ? previousReady : new UpdateState.Idle());
            return CurrentState;
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategories.Updates, "update.check_failed", ex);
            if (!isManual && previousReady is not null && Directory.Exists(previousReady.StagedPayloadDirectory))
                return TransitionState(previousReady);

            return TransitionState(new UpdateState.Error(
                Message: localizer.Text("core.update.checkFailed", "Checking for updates failed: {0}", ex.Message),
                Detail: ex.GetType().Name,
                IsManual: isManual,
                OccurredAt: DateTimeOffset.UtcNow));
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Downloads, SHA-256 verifies, and extracts the specified (or currently available) release.
    /// </summary>
    public async Task<UpdateState> DownloadUpdateAsync(
        UpdateReleaseInfo? release = null,
        UpdateSettingsSnapshot? settingsOverride = null,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref disposed) != 0)
            return CurrentState;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var token = linkedCts.Token;

        await operationGate.WaitAsync(token).ConfigureAwait(false);
        UpdateReleaseInfo? targetRelease = null;
        try
        {
            targetRelease = release ?? ExtractReleaseFromCurrentState();
            if (targetRelease is null)
            {
                return TransitionState(new UpdateState.Error(
                    Message: localizer.Text("core.update.noDownloadableRelease", "There is no new version to download. Check for updates first."),
                    Detail: null,
                    IsManual: true,
                    OccurredAt: DateTimeOffset.UtcNow));
            }

            if (targetRelease.Asset is null)
            {
                return TransitionState(new UpdateState.Error(
                    Message: localizer.Text(
                        "core.update.noAssetForPlatform",
                        "Version v{0} has no installation package for the current platform ({1}).",
                        targetRelease.Version,
                        baseOptions.RuntimeIdentifier),
                    Detail: targetRelease.HtmlUrl,
                    IsManual: true,
                    OccurredAt: DateTimeOffset.UtcNow));
            }

            var settings = ResolveSettings(settingsOverride);
            var effectiveOptions = BuildEffectiveFeedOptions(settings);
            return await DownloadAndStageCoreAsync(targetRelease, effectiveOptions, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (targetRelease is not null)
                TransitionState(new UpdateState.Available(targetRelease, IsManual: true));
            return CurrentState;
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategories.Updates, "update.download_failed", ex);
            return TransitionState(new UpdateState.Error(
                Message: localizer.Text("core.update.downloadFailed", "Downloading the update failed: {0}", ex.Message),
                Detail: ex.GetType().Name,
                IsManual: true,
                OccurredAt: DateTimeOffset.UtcNow));
        }
        finally
        {
            operationGate.Release();
        }
    }

    /// <summary>
    /// Launches the detached self-update handoff script for a staged <see cref="UpdateState.ReadyToInstall"/>
    /// release. When <see cref="UpdateApplyResult.ShouldExitApplication"/> is <see langword="true"/>,
    /// the host UI should initiate a clean graceful window shutdown immediately.
    /// </summary>
    public async Task<UpdateApplyResult> ApplyStagedUpdateAndRestartAsync(
        string? relaunchWorkspacePath = null,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return new UpdateApplyResult(
                false,
                false,
                null,
                localizer.Text("core.update.serviceClosed", "The update service has been shut down."),
                UpdateInstallTargetKind.Unknown);
        }

        await operationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (CurrentState is not UpdateState.ReadyToInstall ready)
            {
                return new UpdateApplyResult(
                    false,
                    false,
                    null,
                    localizer.Text("core.update.noStagedUpdate", "No update package is ready yet. Download the update first."),
                    UpdateInstallTargetKind.Unknown);
            }

            var target = installTargetResolver();
            if (!target.CanSelfUpdateInPlace)
            {
                return new UpdateApplyResult(
                    Succeeded: false,
                    ShouldExitApplication: false,
                    HelperScriptPath: null,
                    Message: target.Reason ?? localizer.Text(
                        "core.update.restartUpdateUnsupported",
                        "The current environment does not support restart-to-update in place."),
                    TargetKind: target.Kind);
            }

            TransitionState(new UpdateState.Applying(ready.Release));
            MutatePersistedState(s =>
            {
                s.LastInstalledVersion = ready.Release.Version.ToString();
                s.PendingReleaseNotesVersion = ready.Release.Version.ToString();
            });

            var result = UpdateInstaller.LaunchSelfUpdateHandoff(
                target,
                ready.StagedPayloadDirectory,
                stagingRoot,
                Environment.ProcessId,
                relaunchWorkspacePath,
                targetOsOverride,
                processStarterOverride,
                localizer);

            if (!result.Succeeded)
            {
                TransitionState(ready);
            }

            return result;
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task SkipVersionAsync(string version, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(version) || Volatile.Read(ref disposed) != 0)
            return;

        await operationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var normalizedSkipped = version.Trim().TrimStart('v', 'V');
            MutatePersistedState(s => s.SkippedVersion = normalizedSkipped);

            if (CurrentState is UpdateState.Available avail &&
                string.Equals(avail.Release.Version.ToString(), normalizedSkipped, StringComparison.OrdinalIgnoreCase))
            {
                TransitionState(new UpdateState.Idle());
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    public bool TryConsumeJustUpdatedReleaseNotesVersion(out string? version)
    {
        lock (stateGate)
        {
            if (!string.IsNullOrWhiteSpace(persistedState.PendingReleaseNotesVersion) &&
                string.Equals(persistedState.PendingReleaseNotesVersion, baseOptions.CurrentVersion.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                version = persistedState.PendingReleaseNotesVersion;
                persistedState.PendingReleaseNotesVersion = null;
                SavePersistedStateBestEffortLocked();
                return true;
            }
        }

        version = null;
        return false;
    }

    private async Task<UpdateState> DownloadAndStageCoreAsync(
        UpdateReleaseInfo release,
        UpdateFeedOptions effectiveOptions,
        CancellationToken ct)
    {
        var asset = release.Asset!;
        var versionFolder = Path.Combine(stagingRoot, $"v{release.Version}");
        Directory.CreateDirectory(versionFolder);

        var archivePath = Path.Combine(versionFolder, Path.GetFileName(asset.Name));
        var extractRoot = Path.Combine(versionFolder, "payload");

        TransitionState(new UpdateState.Downloading(release, 0, asset.SizeBytes > 0 ? asset.SizeBytes : null));

        // Use synchronous progress reporting so late ThreadPool callbacks can never overwrite ReadyToInstall/Error.
        var progress = new SynchronousProgress<UpdateProgress>(p =>
        {
            if (Volatile.Read(ref disposed) != 0)
                return;

            if (string.Equals(p.Phase, "verifying", StringComparison.Ordinal))
                TransitionState(new UpdateState.Verifying(release));
            else
                TransitionState(new UpdateState.Downloading(release, p.BytesReceived, p.TotalBytes));
        });

        var downloadResult = await client.DownloadAssetAsync(
            asset,
            archivePath,
            effectiveOptions,
            progress,
            ct).ConfigureAwait(false);

        TransitionState(new UpdateState.Verifying(release));

        var stagedPayloadDir = await UpdateArchiveExtractor.ExtractAndResolvePayloadAsync(
            downloadResult.ArchivePath,
            asset.Format,
            extractRoot,
            targetOsOverride,
            ct,
            localizer).ConfigureAwait(false);

        var installTarget = installTargetResolver();

        MutatePersistedState(s =>
        {
            s.PendingVersion = release.Version.ToString();
            s.PendingTagName = release.TagName;
            s.PendingReleaseName = release.Name;
            s.PendingReleaseNotes = release.ReleaseNotes;
            s.PendingHtmlUrl = release.HtmlUrl;
            s.PendingPayloadDirectory = stagedPayloadDir;
            s.PendingArchivePath = downloadResult.ArchivePath;
            s.PendingSha256 = downloadResult.ActualSha256;
        });

        CleanupOldStagedVersionsBestEffort(keepFolderName: $"v{release.Version}");

        diagnostics.RecordEvent(
            DiagnosticCategories.Updates,
            "update.ready_to_install",
            DiagnosticSeverity.Info);

        return TransitionState(new UpdateState.ReadyToInstall(
            Release: release,
            StagedPayloadDirectory: stagedPayloadDir,
            ArchivePath: downloadResult.ArchivePath,
            VerifiedSha256: downloadResult.ActualSha256,
            CanSelfUpdateInPlace: installTarget.CanSelfUpdateInPlace,
            TargetKind: installTarget.Kind));
    }

    private async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        try
        {
            var initialDelay = baseOptions.StartupCheckDelay;
            if (initialDelay > TimeSpan.Zero)
                await Task.Delay(initialDelay, ct).ConfigureAwait(false);

            bool completedStartupCheck = false;
            while (!ct.IsCancellationRequested)
            {
                var settings = ResolveSettings(null);
                bool shouldCheckNow = settings.Mode == UpdateMode.Default ||
                    (settings.Mode == UpdateMode.Start && !completedStartupCheck);

                if (shouldCheckNow)
                {
                    await CheckForUpdatesAsync(isManual: false, settings, ct).ConfigureAwait(false);
                    completedStartupCheck = true;
                }

                var interval = baseOptions.BackgroundCheckInterval > TimeSpan.FromMinutes(1)
                    ? baseOptions.BackgroundCheckInterval
                    : TimeSpan.FromHours(4);
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            diagnostics.RecordException(DiagnosticCategories.Updates, "update.scheduler_error", ex);
        }
    }

    private void RestoreStagedUpdateIfStillNewer()
    {
        if (string.IsNullOrWhiteSpace(persistedState.PendingVersion) ||
            string.IsNullOrWhiteSpace(persistedState.PendingPayloadDirectory) ||
            string.IsNullOrWhiteSpace(persistedState.PendingArchivePath))
        {
            return;
        }

        if (!AppVersionInfo.TryParseVersionTag(persistedState.PendingVersion, out var pendingVer))
            return;

        if (pendingVer.CompareTo(baseOptions.CurrentVersion) <= 0)
        {
            // Already running the updated version (or newer); clean up stale pending staging files.
            ClearPendingPersistedState();
            CleanupOldStagedVersionsBestEffort(keepFolderName: null);
            return;
        }

        if (!Directory.Exists(persistedState.PendingPayloadDirectory) ||
            !File.Exists(persistedState.PendingArchivePath))
        {
            ClearPendingPersistedState();
            return;
        }

        var installTarget = installTargetResolver();
        var release = new UpdateReleaseInfo(
            TagName: persistedState.PendingTagName ?? $"v{pendingVer}",
            Version: pendingVer,
            Name: persistedState.PendingReleaseName ?? $"AwA Code v{pendingVer}",
            ReleaseNotes: persistedState.PendingReleaseNotes ?? string.Empty,
            HtmlUrl: persistedState.PendingHtmlUrl ?? string.Empty,
            PublishedAt: null,
            IsPrerelease: !string.IsNullOrEmpty(pendingVer.PreRelease),
            Asset: null);

        currentState = new UpdateState.ReadyToInstall(
            Release: release,
            StagedPayloadDirectory: persistedState.PendingPayloadDirectory,
            ArchivePath: persistedState.PendingArchivePath,
            VerifiedSha256: persistedState.PendingSha256 ?? string.Empty,
            CanSelfUpdateInPlace: installTarget.CanSelfUpdateInPlace,
            TargetKind: installTarget.Kind);
    }

    private void ClearPendingPersistedState()
    {
        MutatePersistedState(static s =>
        {
            s.PendingVersion = null;
            s.PendingTagName = null;
            s.PendingReleaseName = null;
            s.PendingReleaseNotes = null;
            s.PendingHtmlUrl = null;
            s.PendingPayloadDirectory = null;
            s.PendingArchivePath = null;
            s.PendingSha256 = null;
        });
    }

    private void MutatePersistedState(Action<PersistedUpdateState> mutate)
    {
        lock (stateGate)
        {
            mutate(persistedState);
            SavePersistedStateBestEffortLocked();
        }
    }

    private T ReadPersistedState<T>(Func<PersistedUpdateState, T> read)
    {
        lock (stateGate)
            return read(persistedState);
    }

    private UpdateSettingsSnapshot ResolveSettings(UpdateSettingsSnapshot? overrideSnapshot)
    {
        if (overrideSnapshot.HasValue)
            return overrideSnapshot.Value;

        Func<UpdateSettingsSnapshot>? provider;
        lock (stateGate)
            provider = settingsProvider;

        return provider is not null ? provider() : UpdateSettingsSnapshot.Default;
    }

    private UpdateFeedOptions BuildEffectiveFeedOptions(UpdateSettingsSnapshot settings)
    {
        var envFeed = Environment.GetEnvironmentVariable("AWACODE_UPDATE_URL");
        var feedUrl = !string.IsNullOrWhiteSpace(settings.CustomFeedUrl)
            ? settings.CustomFeedUrl.Trim()
            : (!string.IsNullOrWhiteSpace(baseOptions.FeedUrl)
                ? baseOptions.FeedUrl.Trim()
                : (!string.IsNullOrWhiteSpace(envFeed) ? envFeed.Trim() : null));

        return baseOptions with
        {
            Channel = settings.Channel,
            FeedUrl = feedUrl,
        };
    }

    private UpdateReleaseInfo? ExtractReleaseFromCurrentState() => CurrentState switch
    {
        UpdateState.Available a => a.Release,
        UpdateState.ReadyToInstall r => r.Release,
        UpdateState.Downloading d => d.Release,
        UpdateState.Verifying v => v.Release,
        UpdateState.Applying ap => ap.Release,
        UpdateState.Idle or UpdateState.Disabled or UpdateState.Checking or UpdateState.UpToDate or UpdateState.Error => null,
    };

    private UpdateState TransitionState(UpdateState next)
    {
        Action<UpdateState>? listeners;
        lock (stateGate)
        {
            currentState = next;
            listeners = StateChanged;
        }

        try
        {
            listeners?.Invoke(next);
        }
        catch
        {
            // Never allow UI observer exceptions to crash the updater state machine.
        }

        return next;
    }

    private PersistedUpdateState LoadPersistedStateBestEffort()
    {
        try
        {
            if (!File.Exists(stateFilePath))
                return new PersistedUpdateState();

            var bytes = File.ReadAllBytes(stateFilePath);
            var loaded = JsonSerializer.Deserialize(bytes, AwACodeCoreJsonContext.Default.PersistedUpdateState);
            return loaded ?? new PersistedUpdateState();
        }
        catch
        {
            return new PersistedUpdateState();
        }
    }

    private void SavePersistedStateBestEffort()
    {
        lock (stateGate)
            SavePersistedStateBestEffortLocked();
    }

    private void SavePersistedStateBestEffortLocked()
    {
        try
        {
            Directory.CreateDirectory(stagingRoot);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(persistedState, AwACodeCoreJsonContext.Default.PersistedUpdateState);
            var temp = stateFilePath + $".tmp-{Guid.NewGuid():N}";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, stateFilePath, overwrite: true);
        }
        catch
        {
            // Best-effort persistence.
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private void CleanupOldStagedVersionsBestEffort(string? keepFolderName)
    {
        try
        {
            if (!Directory.Exists(stagingRoot))
                return;

            foreach (var dir in Directory.GetDirectories(stagingRoot, "v*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(dir);
                if (!string.IsNullOrEmpty(keepFolderName) &&
                    string.Equals(name, keepFolderName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        try
        {
            await lifetimeCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation race.
        }

        Task? loop;
        lock (stateGate)
        {
            loop = backgroundLoopTask;
            backgroundLoopTask = null;
            StateChanged = null;
        }

        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore timeout/cancellation on shutdown.
            }
        }

        lifetimeCts.Dispose();
        operationGate.Dispose();
        if (ownsClient)
            client.Dispose();
    }
}
