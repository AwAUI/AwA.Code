using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using AwA.Arc;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Updates;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private AppUpdateService? appUpdateService;
    private int updatesDetached;
    private readonly State<UpdateState> appUpdateState = new(new UpdateState.Idle());
    private readonly State<bool> aboutDialogOpen = new(false);
    private string? lastNotifiedAvailableVersion;
    private string? lastNotifiedReadyVersion;

    public UpdateState CurrentUpdateState => appUpdateState.Peek();
    public bool IsAboutDialogOpen => aboutDialogOpen.Peek();
    internal State<UpdateState> AppUpdateStateState => appUpdateState;
    internal State<bool> AboutDialogOpenState => aboutDialogOpen;
    internal AppUpdateService? UpdateService => appUpdateService;

    internal bool HasPendingUpdateBadgeOnUi => appUpdateState.Value is UpdateState.Available or UpdateState.ReadyToInstall;

    private void InitializeUpdates()
    {
        if (options.UpdateService is { } externalService)
        {
            appUpdateService = externalService;
        }
        else
        {
            appUpdateService = new AppUpdateService(ProfileDirectory, diagnostics: Diagnostics, localizer: Localizer);
            WindowScope.RegisterAsyncDisposable(appUpdateService, "app_update_service");
        }

        appUpdateState.Value = appUpdateService.CurrentState;
        appUpdateService.StateChanged += OnAppUpdateStateChanged;
        WindowScope.RegisterCleanup(DetachUpdatesOnTeardown, "app_updates_ui_bridge");
    }

    private void StartUpdatesOnMount()
    {
        if (Volatile.Read(ref updatesDetached) != 0 || appUpdateService is null)
            return;

        appUpdateState.Value = appUpdateService.CurrentState;

        var settings = ReadCurrentUpdateSettingsSnapshot();
        if (settings.ShowReleaseNotes &&
            appUpdateService.TryConsumeJustUpdatedReleaseNotesVersion(out var updatedVersion) &&
            !string.IsNullOrWhiteSpace(updatedVersion))
        {
            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("update.justUpdated", updatedVersion),
                source: L("update.source.update"),
                actions:
                [
                    new WorkbenchNotificationAction(L("update.action.viewReleaseNotes"), IsPrimary: true, OnInvoke: () => ShowReleaseNotesOnUi(null)),
                ]);
        }

        if (options.EnableAutoUpdateChecks)
            appUpdateService.StartBackgroundScheduler(ReadCurrentUpdateSettingsSnapshot);
    }

    private void DetachUpdatesOnTeardown()
    {
        if (Interlocked.Exchange(ref updatesDetached, 1) != 0)
            return;

        if (appUpdateService is { } svc)
            svc.StateChanged -= OnAppUpdateStateChanged;
    }

    internal UpdateSettingsSnapshot ReadCurrentUpdateSettingsSnapshot()
    {
        var snap = ConfigurationSnapshot;
        var modeRaw = snap.Get<string>("update.mode", fallback: "default");
        var channelRaw = snap.Get<string>("update.channel", fallback: "stable");
        var showNotes = snap.Get<bool>("update.showReleaseNotes", fallback: true);
        var feedUrl = snap.Get<string>("update.feedUrl", fallback: string.Empty);

        return new UpdateSettingsSnapshot(
            Mode: UpdateSettingsSnapshot.ParseMode(modeRaw),
            Channel: UpdateSettingsSnapshot.ParseChannel(channelRaw),
            ShowReleaseNotes: showNotes,
            CustomFeedUrl: string.IsNullOrWhiteSpace(feedUrl) ? null : feedUrl.Trim());
    }

    private void OnAppUpdateStateChanged(UpdateState nextState)
    {
        if (Volatile.Read(ref updatesDetached) != 0 || !WindowScope.IsActive)
            return;

        var capturedEpoch = uiDispatcher.CurrentEpoch;
        void ApplyOnUi()
        {
            if (Volatile.Read(ref updatesDetached) != 0)
                return;

            appUpdateState.Value = nextState;
            EmitUpdateStateNotificationOnUi(nextState);
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            ApplyOnUi();
        else
            PostForEpoch(capturedEpoch, ApplyOnUi, DiagnosticCategories.Updates, "updates.state_changed");
    }

    private void EmitUpdateStateNotificationOnUi(UpdateState state)
    {
        switch (state)
        {
            case UpdateState.UpToDate upToDate when upToDate.IsManual:
                ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    L("update.upToDate", upToDate.CurrentVersion, AppVersionInfo.Current.VsCodeCompatBaseline),
                    source: L("update.source.check"),
                    actions:
                    [
                        new WorkbenchNotificationAction(L("update.action.openSettings"), IsPrimary: true, OnInvoke: OpenSettingsOnUi),
                    ]);
                break;

            case UpdateState.Disabled disabled when disabled.IsManual:
                ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    L("update.disabledNotice"),
                    source: L("update.source.check"),
                    actions:
                    [
                        new WorkbenchNotificationAction(L("update.action.openSettings"), IsPrimary: true, OnInvoke: OpenSettingsOnUi),
                    ]);
                break;

            case UpdateState.Available avail:
            {
                var verKey = avail.Release.Version.ToString();
                if (!avail.IsManual && string.Equals(lastNotifiedAvailableVersion, verKey, StringComparison.OrdinalIgnoreCase))
                    break;
                lastNotifiedAvailableVersion = verKey;

                var actions = new List<WorkbenchNotificationAction>(3);
                if (avail.Release.Asset is not null)
                {
                    actions.Add(new WorkbenchNotificationAction(
                        L("update.action.download"),
                        IsPrimary: true,
                        OnInvoke: () => DownloadUpdateFromUi(avail.Release)));
                }
                else if (!string.IsNullOrWhiteSpace(avail.Release.HtmlUrl))
                {
                    actions.Add(new WorkbenchNotificationAction(
                        L("update.action.openReleasePage"),
                        IsPrimary: true,
                        OnInvoke: () => OpenExternalUrlOnUi(avail.Release.HtmlUrl)));
                }

                if (!string.IsNullOrWhiteSpace(avail.Release.HtmlUrl) || !string.IsNullOrWhiteSpace(avail.Release.ReleaseNotes))
                {
                    actions.Add(new WorkbenchNotificationAction(
                        L("update.action.releaseNotes"),
                        IsPrimary: false,
                        OnInvoke: () => ShowReleaseNotesOnUi(avail.Release)));
                }

                actions.Add(new WorkbenchNotificationAction(
                    L("update.action.skipVersion"),
                    IsPrimary: false,
                    OnInvoke: () => SkipUpdateVersionFromUi(verKey)));

                var channelTag = avail.Release.IsPrerelease ? L("update.prereleaseTag") : string.Empty;
                var msg = avail.Release.Asset is not null
                    ? L("update.availableDownload", avail.Release.Version, channelTag)
                    : L("update.availableManual", avail.Release.Version, channelTag, AppVersionInfo.Current.RuntimeIdentifier);

                ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    msg,
                    source: L("update.source.check"),
                    actions: actions);
                break;
            }

            case UpdateState.ReadyToInstall ready:
            {
                var verKey = ready.Release.Version.ToString();
                if (string.Equals(lastNotifiedReadyVersion, verKey, StringComparison.OrdinalIgnoreCase))
                    break;
                lastNotifiedReadyVersion = verKey;

                var actions = new List<WorkbenchNotificationAction>(2);
                if (ready.CanSelfUpdateInPlace)
                {
                    actions.Add(new WorkbenchNotificationAction(
                        L("update.action.restartNow"),
                        IsPrimary: true,
                        OnInvoke: RestartToUpdateFromUi));
                    actions.Add(new WorkbenchNotificationAction(
                        L("update.action.later"),
                        IsPrimary: false,
                        OnInvoke: null));
                }
                else
                {
                    actions.Add(new WorkbenchNotificationAction(
                        L("update.action.openUpdateDir"),
                        IsPrimary: true,
                        OnInvoke: () => RevealUpdateStagingDirectoryOnUi(ready.ArchivePath)));
                    if (!string.IsNullOrWhiteSpace(ready.Release.HtmlUrl))
                    {
                        actions.Add(new WorkbenchNotificationAction(
                            L("update.action.openReleasePage"),
                            IsPrimary: false,
                            OnInvoke: () => OpenExternalUrlOnUi(ready.Release.HtmlUrl)));
                    }
                }

                var msg = ready.CanSelfUpdateInPlace
                    ? L("update.readyInPlace", ready.Release.Version)
                    : L("update.readyManual", ready.Release.Version);

                ShowNotificationOnUi(
                    NotificationSeverity.Info,
                    msg,
                    source: L("update.source.auto"),
                    actions: actions);
                break;
            }

            case UpdateState.Error err when err.IsManual:
                ShowNotificationOnUi(
                    NotificationSeverity.Warning,
                    err.Message,
                    source: L("update.source.check"),
                    actions:
                    [
                        new WorkbenchNotificationAction(L("update.action.retry"), IsPrimary: true, OnInvoke: TriggerCheckForUpdatesFromUi),
                        new WorkbenchNotificationAction(L("update.action.openSettings"), IsPrimary: false, OnInvoke: OpenSettingsOnUi),
                    ]);
                break;

            case UpdateState.Idle:
            case UpdateState.Disabled:
            case UpdateState.Checking:
            case UpdateState.Downloading:
            case UpdateState.Verifying:
            case UpdateState.Applying:
            case UpdateState.UpToDate:
            case UpdateState.Error:
                break;
        }
    }

    internal string GetUpdateMenuActionLabelOnUi() => appUpdateState.Value switch
    {
        UpdateState.Checking => L("update.menu.checking"),
        UpdateState.Available a => a.Release.Asset is not null
            ? L("update.menu.download", a.Release.Version)
            : L("update.menu.available", a.Release.Version),
        UpdateState.Downloading d => d.Percentage is { } pct
            ? L("update.menu.downloadingPercent", pct)
            : L("update.menu.downloading"),
        UpdateState.Verifying => L("update.menu.verifying"),
        UpdateState.ReadyToInstall r => r.CanSelfUpdateInPlace
            ? L("update.menu.restart", r.Release.Version)
            : L("update.menu.installDownloaded", r.Release.Version),
        UpdateState.Applying => L("update.menu.applying"),
        UpdateState.Idle or UpdateState.Disabled or UpdateState.UpToDate or UpdateState.Error => L("update.menu.check"),
    };

    public void TriggerPrimaryUpdateActionFromUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(TriggerPrimaryUpdateActionFromUi);
            return;
        }

        CloseManageMenuOnUi();
        switch (appUpdateState.Peek())
        {
            case UpdateState.ReadyToInstall:
                RestartToUpdateFromUi();
                break;
            case UpdateState.Available avail when avail.Release.Asset is not null:
                DownloadUpdateFromUi(avail.Release);
                break;
            case UpdateState.Available avail when !string.IsNullOrWhiteSpace(avail.Release.HtmlUrl):
                OpenExternalUrlOnUi(avail.Release.HtmlUrl);
                break;
            case UpdateState.Checking:
                ShowNotificationOnUi(NotificationSeverity.Info, L("update.checkingWait"), source: L("update.source.check"));
                break;
            case UpdateState.Downloading d:
            {
                var pctText = d.Percentage is { } pct ? $" ({pct}%)" : string.Empty;
                ShowNotificationOnUi(NotificationSeverity.Info, L("update.downloadingVersion", d.Release.Version, pctText), source: L("update.source.auto"));
                break;
            }
            case UpdateState.Verifying v:
                ShowNotificationOnUi(NotificationSeverity.Info, L("update.verifyingPackage", v.Release.Version), source: L("update.source.auto"));
                break;
            case UpdateState.Applying:
                break;
            case UpdateState.Idle:
            case UpdateState.Disabled:
            case UpdateState.UpToDate:
            case UpdateState.Error:
                TriggerCheckForUpdatesFromUi();
                break;
        }
    }

    public void TriggerCheckForUpdatesFromUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(TriggerCheckForUpdatesFromUi);
            return;
        }

        CloseManageMenuOnUi();
        if (appUpdateService is null || Volatile.Read(ref updatesDetached) != 0)
            return;

        var settings = ReadCurrentUpdateSettingsSnapshot();
        Tasks.Run(
            DiagnosticCategories.Updates,
            "updates.manual_check",
            async ct =>
            {
                _ = await appUpdateService.CheckForUpdatesAsync(isManual: true, settings, ct).ConfigureAwait(false);
            },
            epoch: WindowEpoch);
    }

    public Task<UpdateState> CheckForUpdatesAsync(bool isManual = true, CancellationToken ct = default)
    {
        if (appUpdateService is null || Volatile.Read(ref updatesDetached) != 0)
            return Task.FromResult(CurrentUpdateState);

        var settings = ReadCurrentUpdateSettingsSnapshot();
        return appUpdateService.CheckForUpdatesAsync(isManual, settings, ct);
    }

    public void DownloadUpdateFromUi(UpdateReleaseInfo? release = null)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => DownloadUpdateFromUi(release));
            return;
        }

        CloseManageMenuOnUi();
        if (appUpdateService is null || Volatile.Read(ref updatesDetached) != 0)
            return;

        var settings = ReadCurrentUpdateSettingsSnapshot();
        Tasks.Run(
            DiagnosticCategories.Updates,
            "updates.download",
            async ct =>
            {
                _ = await appUpdateService.DownloadUpdateAsync(release, settings, ct).ConfigureAwait(false);
            },
            epoch: WindowEpoch);
    }

    public void RestartToUpdateFromUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(RestartToUpdateFromUi);
            return;
        }

        CloseManageMenuOnUi();
        if (appUpdateService is null || Volatile.Read(ref updatesDetached) != 0)
            return;

        if (appUpdateState.Peek() is UpdateState.ReadyToInstall ready && !ready.CanSelfUpdateInPlace)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("update.savedToManualInstall", ready.ArchivePath),
                source: L("update.source.auto"),
                actions:
                [
                    new WorkbenchNotificationAction(L("update.action.openUpdateDir"), IsPrimary: true, OnInvoke: () => RevealUpdateStagingDirectoryOnUi(ready.ArchivePath)),
                ]);
            return;
        }

        // Guard against launching the self-update helper while unsaved documents exist across open windows.
        int totalDirtyCount = CountDirtyDocumentsAcrossWindowsOnUi();
        if (totalDirtyCount > 0)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Warning,
                L("update.dirtyFilesWarn", totalDirtyCount),
                source: L("update.source.auto"),
                actions:
                [
                    new WorkbenchNotificationAction(L("update.action.openScm"), IsPrimary: true, OnInvoke: OpenSourceControlSidebarFromCommandOnUi),
                ]);
            return;
        }

        var capturedEpoch = uiDispatcher.CurrentEpoch;
        var workspaceArg = WorkspaceFolderPath;

        Tasks.Run(
            DiagnosticCategories.Updates,
            "updates.apply_restart",
            async ct =>
            {
                var result = await appUpdateService.ApplyStagedUpdateAndRestartAsync(workspaceArg, ct).ConfigureAwait(false);
                if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                    return;

                PostForEpoch(
                    capturedEpoch,
                    () =>
                    {
                        if (!result.Succeeded)
                        {
                            ShowNotificationOnUi(
                                NotificationSeverity.Warning,
                                result.Message ?? L("update.cannotStartInstaller"),
                                source: L("update.source.auto"));
                            return;
                        }

                        if (result.ShouldExitApplication)
                        {
                            if (MultiWindowCoordinator is { } coordinator)
                            {
                                coordinator.CloseAllWindowsForUpdateRestartOnUi();
                            }
                            else if (window is { } hostWindow)
                            {
                                hostWindow.Close();
                            }
                            else
                            {
                                _ = RequestCloseAsync(force: true);
                            }
                        }
                    },
                    DiagnosticCategories.Updates,
                    "updates.apply_restart_result");
            },
            epoch: WindowEpoch);
    }

    private int CountDirtyDocumentsAcrossWindowsOnUi()
    {
        if (MultiWindowCoordinator is { } coordinator)
        {
            int sum = 0;
            var tracked = coordinator.GetTrackedWorkbenchesSnapshot();
            for (int i = 0; i < tracked.Count; i++)
                sum += tracked[i].CountAuthoritativeDirtyDocumentsForRestart();
            return sum;
        }

        return CountAuthoritativeDirtyDocumentsForRestart();
    }

    internal int CountAuthoritativeDirtyDocumentsForRestart()
    {
        var openTabs = tabs.Peek();
        if (openTabs.Length == 0)
            return 0;

        int dirtyCount = 0;
        for (int i = 0; i < openTabs.Length; i++)
        {
            var session = openTabs[i].Session;
            bool seen = false;
            for (int j = 0; j < i; j++)
            {
                if (ReferenceEquals(openTabs[j].Session, session))
                {
                    seen = true;
                    break;
                }
            }
            if (!seen && (openTabs[i].Document.Dirty || openTabs[i].Dirty.Peek()))
                dirtyCount++;
        }
        return dirtyCount;
    }

    public void SkipUpdateVersionFromUi(string version)
    {
        if (appUpdateService is null || string.IsNullOrWhiteSpace(version) || Volatile.Read(ref updatesDetached) != 0)
            return;

        Tasks.Run(
            DiagnosticCategories.Updates,
            "updates.skip_version",
            async ct =>
            {
                await appUpdateService.SkipVersionAsync(version, ct).ConfigureAwait(false);
            },
            epoch: WindowEpoch);
    }

    public void ShowReleaseNotesOnUi(UpdateReleaseInfo? release = null)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => ShowReleaseNotesOnUi(release));
            return;
        }

        var targetRelease = release ?? appUpdateState.Peek() switch
        {
            UpdateState.Available a => a.Release,
            UpdateState.Downloading d => d.Release,
            UpdateState.Verifying v => v.Release,
            UpdateState.ReadyToInstall r => r.Release,
            UpdateState.Applying ap => ap.Release,
            UpdateState.Idle or UpdateState.Disabled or UpdateState.Checking or UpdateState.UpToDate or UpdateState.Error => null,
        };

        var url = !string.IsNullOrWhiteSpace(targetRelease?.HtmlUrl)
            ? targetRelease.HtmlUrl
            : $"https://github.com/{AppVersionInfo.Current.Repository}/releases";

        if (!string.IsNullOrWhiteSpace(targetRelease?.ReleaseNotes))
        {
            var preview = targetRelease.ReleaseNotes.Length > 360
                ? targetRelease.ReleaseNotes[..360].TrimEnd() + "…"
                : targetRelease.ReleaseNotes.Trim();

            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("update.releaseNotesPreview", targetRelease.Version, preview),
                source: L("update.source.releaseNotes"),
                actions:
                [
                    new WorkbenchNotificationAction(L("update.action.viewInBrowser"), IsPrimary: true, OnInvoke: () => OpenExternalUrlOnUi(url)),
                ]);
            return;
        }

        OpenExternalUrlOnUi(url);
    }

    public void OpenAboutDialogOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(OpenAboutDialogOnUi);
            return;
        }

        CloseManageMenuOnUi();
        CloseTopMenuOnUi();
        aboutDialogOpen.Value = true;
    }

    public void CloseAboutDialogOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(CloseAboutDialogOnUi);
            return;
        }

        if (aboutDialogOpen.Peek())
            aboutDialogOpen.Value = false;
    }

    internal void CopyAboutVersionInfoOnUi()
    {
        var ver = AppVersionInfo.Current;
        var lines = new List<string>(7)
        {
            $"{AppVersionInfo.ProductName} {ver.DisplayVersion}",
            $"Commit: {ver.ShortCommit}",
            $"Channel: {ver.Channel}",
            $"Runtime: {RuntimeInformation.FrameworkDescription} ({ver.RuntimeIdentifier})",
            $"OS: {RuntimeInformation.OSDescription}",
            L("about.compatBaseline", ver.VsCodeCompatBaseline),
        };
        if (!string.IsNullOrWhiteSpace(ver.BuildTimeUtc))
            lines.Insert(2, $"Built: {ver.BuildTimeUtc}");
        var summary = string.Join(Environment.NewLine, lines);
        LastCopiedClipboardText = summary;
        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(summary);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }

        ShowNotificationOnUi(
            NotificationSeverity.Info,
            L("about.copyNotification"),
            source: L("about.source"));
    }

    private void RevealUpdateStagingDirectoryOnUi(string archivePath)
    {
        var dir = Path.GetDirectoryName(archivePath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            OpenFileInSystemAppOnUi(dir);
    }

    internal void OpenExternalUrlOnUi(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", uri.AbsoluteUri) { UseShellExecute = false });
            else if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("xdg-open", uri.AbsoluteUri) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Warning,
                L("update.cannotOpenLink", ex.Message),
                source: L("update.source.update"));
        }
    }

    private Node? BuildStatusBarUpdateIndicatorOnUi()
    {
        var state = appUpdateState.Value;
        (string label, string tooltip, SvgDocument icon, bool highlight) info = state switch
        {
            UpdateState.Checking => (L("update.status.checking"), L("update.status.checkingTip"), ArcIcons.LoaderCircle, false),
            UpdateState.Available a => (
                L("update.status.available", a.Release.Version),
                L("update.status.availableTip", a.Release.Version),
                ArcIcons.Download,
                true),
            UpdateState.Downloading d => (
                d.Percentage is { } pct ? L("update.status.downloadingPct", pct) : L("update.status.downloading"),
                L("update.status.downloadingTip", d.Release.Version),
                ArcIcons.Download,
                false),
            UpdateState.Verifying v => (
                L("update.status.verifying"),
                L("update.status.verifyingTip", v.Release.Version),
                ArcIcons.ShieldCheck,
                false),
            UpdateState.ReadyToInstall r => (
                r.CanSelfUpdateInPlace ? L("update.status.restart", r.Release.Version) : L("update.status.downloaded", r.Release.Version),
                r.CanSelfUpdateInPlace ? L("update.status.restartTip", r.Release.Version) : L("update.status.openDirTip"),
                ArcIcons.RefreshCw,
                true),
            UpdateState.Applying a => (
                L("update.status.applying", a.Release.Version),
                L("update.status.applyingTip"),
                ArcIcons.RefreshCw,
                true),
            UpdateState.Idle or UpdateState.Disabled or UpdateState.UpToDate or UpdateState.Error => default,
        };

        if (string.IsNullOrEmpty(info.label))
            return null;

        var cls = info.highlight
            ? "wb-status-item wb-status-update wb-status-update-ready"
            : "wb-status-item wb-status-update";

        var glyph = Glyph(info.icon, 13);
        if (state is UpdateState.Checking)
            glyph.Class = "wb-spin";

        var btn = ActionButton(
            info.tooltip,
            cls,
            TriggerPrimaryUpdateActionFromUi,
            glyph,
            new Text(info.label));
        btn.Attributes["data-slot"] = "status-update";
        return btn;
    }

    internal Node? RenderAboutDialogOverlayOnUi()
    {
        if (!aboutDialogOpen.Value)
            return null;

        return new AboutDialogOverlay(this) { Key = "about-dialog-overlay" };
    }
}

/// <summary>
/// Clean VS Code-style About modal displaying AwA Code version, channel badge, commit, runtime,
/// friendly OS description, clickable repository link, rich update status banner, and quick actions.
/// Theme-aware across Dark Modern, Light Modern, High Contrast Dark, and built-in developer themes.
/// </summary>
internal sealed partial class AboutDialogOverlay(Workbench owner) : Component
{
    private readonly Ref<Element> dialogRef = new();
    private readonly State<bool> copiedFeedback = new(false);
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is AboutDialogOverlay o && ReferenceEquals(owner, o.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((AboutDialogOverlay)other).owner;

    protected override void OnMount()
    {
        copiedFeedback.Value = false;
        dialogRef.Current?.Focus();
    }

    private void OnKeyDownCapture(KeyEvent e)
    {
        if (e.IsRepeat)
            return;

        if (e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            owner.CloseAboutDialogOnUi();
        }
    }

    protected override Node Build()
    {
        var ver = AppVersionInfo.Current;
        var updateState = owner.AppUpdateStateState.Value;
        var updateLabel = owner.GetUpdateMenuActionLabelOnUi();
        var copied = copiedFeedback.Value;
        var themeId = owner.EffectiveColorThemeIdOnUi;
        bool isHighContrast = themeId.Contains("High Contrast", StringComparison.OrdinalIgnoreCase)
            || themeId.Contains("hc", StringComparison.OrdinalIgnoreCase);

        bool isPrereleaseChannel = !string.Equals(ver.Channel, "stable", StringComparison.OrdinalIgnoreCase);
        bool isBusyUpdate = updateState is UpdateState.Checking or UpdateState.Downloading or UpdateState.Verifying or UpdateState.Applying;

        // 1. Hero Header: brand icon frame + title/version/channel pills + top-right X close
        Node logoNode;
        if (AppBranding.LogoImageSource is { } logoSrc)
        {
            logoNode = new Image
            {
                Source = logoSrc,
                Alt = AppVersionInfo.ProductName,
                Width = 28,
                Height = 28,
                Class = "wb-about-logo-img",
            };
        }
        else
        {
            logoNode = Workbench.Glyph(ArcIcons.Code, 24);
        }

        var logoFrame = new Div
        {
            Class = "wb-about-logo-frame",
            Children = [logoNode],
        };

        var versionPill = new Div
        {
            Class = "wb-about-pill wb-about-version-pill",
            Children = [new Text(ver.DisplayVersion)],
        };
        versionPill.Attributes["data-slot"] = "about-version-badge";

        var channelPill = new Div
        {
            Class = isPrereleaseChannel
                ? "wb-about-pill wb-about-channel-pill wb-about-channel-pre"
                : "wb-about-pill wb-about-channel-pill",
            Children = [new Text(LocalizedChannelDisplayName(ver.Channel))],
        };
        channelPill.Attributes["data-slot"] = "about-channel-badge";
        channelPill.Attributes["title"] = owner.L("about.channelTooltip", ver.Channel);

        var topCloseBtn = Workbench.ActionButton(
            owner.L("about.closeEsc"),
            "wb-about-close-icon",
            owner.CloseAboutDialogOnUi,
            Workbench.Glyph(ArcIcons.X, 14));
        topCloseBtn.Attributes["data-slot"] = "about-close-icon";

        var header = new Div
        {
            Class = "wb-about-header",
            Children =
            [
                logoFrame,
                new Div
                {
                    Class = "wb-about-title-group",
                    Children =
                    [
                        new Div
                        {
                            Class = "wb-about-title-row",
                            Children =
                            [
                                new Text(AppVersionInfo.ProductName) { Class = "wb-about-title" },
                                versionPill,
                                channelPill,
                            ],
                        },
                        new Text(owner.L("about.compatBaseline", ver.VsCodeCompatBaseline))
                        {
                            Class = "wb-about-subtitle",
                        },
                    ],
                },
                topCloseBtn,
            ],
        };

        // 2. Structured System Information Card (divided rows, icons, monospace tech values, interactive repo link)
        var detailRows = new NodeList();
        var commitDisplay = ver.IsDevCommit ? owner.L("about.devBuild") : ver.ShortCommit;
        var commitTooltip = ver.IsDevCommit ? owner.L("about.devBuildTooltip") : $"Commit: {ver.Commit}";
        AddDetailRow(detailRows, ArcIcons.GitBranch, owner.L("about.commit"), commitDisplay, monospace: !ver.IsDevCommit, tooltip: commitTooltip);

        if (!string.IsNullOrWhiteSpace(ver.BuildTimeUtc))
        {
            AddDetailRow(
                detailRows,
                ArcIcons.Clock,
                owner.L("about.buildTime"),
                AppVersionInfo.FormatBuildTime(ver.BuildTimeUtc),
                monospace: true,
                tooltip: ver.BuildTimeUtc);
        }

        var runtimeText = $"{RuntimeInformation.FrameworkDescription} · {ver.RuntimeIdentifier}";
        AddDetailRow(detailRows, ArcIcons.Layers, owner.L("about.runtime"), runtimeText, monospace: true, tooltip: runtimeText);

        var rawOs = RuntimeInformation.OSDescription;
        var friendlyOs = AppVersionInfo.FormatFriendlyOsDescription(rawOs);
        AddDetailRow(detailRows, ArcIcons.Terminal, owner.L("about.operatingSystem"), friendlyOs, monospace: false, tooltip: rawOs);

        var repoUrl = $"https://github.com/{ver.Repository}";
        var repoBtn = Workbench.ActionButton(
            owner.L("about.openInBrowser", repoUrl),
            "wb-about-repo-link",
            () => owner.OpenExternalUrlOnUi(repoUrl),
            new Text(ver.Repository) { Class = "wb-truncate" },
            Workbench.Glyph(ArcIcons.ExternalLink, 11));
        repoBtn.Attributes["data-slot"] = "about-repo-link";
        AddCustomDetailRow(detailRows, ArcIcons.Globe, owner.L("about.repository"), repoBtn);

        var detailsCard = new Div
        {
            Class = "wb-about-details",
            Children = detailRows,
        };
        detailsCard.Attributes["data-slot"] = "about-details";

        // 3. Semantic Update Status Banner (with optional inline progress bar / quick action)
        var statusBanner = BuildUpdateStatusBanner(updateState, ver);

        // 4. Footer: quick Release Notes link on left; Copy / Update / Close buttons on right
        var releaseNotesBtn = Workbench.ActionButton(
            owner.L("about.releaseNotes"),
            "wb-about-ghost-link",
            () => owner.ShowReleaseNotesOnUi(null),
            Workbench.Glyph(ArcIcons.BookOpen, 13),
            new Text(owner.L("about.releaseNotesShort")));
        releaseNotesBtn.Attributes["data-slot"] = "about-release-notes";

        var copyBtn = Workbench.ActionButton(
            owner.L("about.copyVersionInfo"),
            copied ? "wb-dialog-button wb-about-btn wb-about-btn-copied" : "wb-dialog-button wb-about-btn",
            () =>
            {
                owner.CopyAboutVersionInfoOnUi();
                copiedFeedback.Value = true;
            },
            Workbench.Glyph(copied ? ArcIcons.Check : ArcIcons.Copy, 13),
            new Text(copied ? owner.L("about.copied") : owner.L("about.copyVersionInfo")));
        copyBtn.Attributes["data-slot"] = "about-copy";

        var updateBtnIcon = updateState switch
        {
            UpdateState.Checking or UpdateState.Verifying => ArcIcons.LoaderCircle,
            UpdateState.Available or UpdateState.Downloading => ArcIcons.Download,
            _ => ArcIcons.RefreshCw,
        };
        var updateBtn = Workbench.ActionButton(
            updateLabel,
            isBusyUpdate ? "wb-dialog-button wb-primary wb-about-btn wb-about-btn-busy" : "wb-dialog-button wb-primary wb-about-btn",
            () =>
            {
                if (isBusyUpdate)
                    return;

                bool shouldCloseBeforeAction = updateState is UpdateState.ReadyToInstall
                    || (updateState is UpdateState.Available avail && avail.Release.Asset is null);
                if (shouldCloseBeforeAction)
                    owner.CloseAboutDialogOnUi();

                owner.TriggerPrimaryUpdateActionFromUi();
            },
            Workbench.Glyph(updateBtnIcon, 13, spin: ReferenceEquals(updateBtnIcon, ArcIcons.LoaderCircle)),
            new Text(updateLabel));
        updateBtn.Attributes["data-slot"] = "about-check-updates";
        if (isBusyUpdate)
            updateBtn.Attributes["aria-disabled"] = "true";

        var closeBtn = Workbench.ActionButton(
            owner.L("about.close"),
            "wb-dialog-button wb-about-btn",
            owner.CloseAboutDialogOnUi,
            new Text(owner.L("about.close")));
        closeBtn.Attributes["data-slot"] = "about-close";

        var footer = new Div
        {
            Class = "wb-about-footer",
            Children =
            [
                releaseNotesBtn,
                new Div
                {
                    Class = "wb-about-footer-actions",
                    Children = [copyBtn, updateBtn, closeBtn],
                },
            ],
        };

        var card = new Div
        {
            Ref = dialogRef,
            TabIndex = 0,
            Class = "wb-about-modal wb-popover-enter",
            Style = isHighContrast
                ? "background:#000000;border:1px solid #6fc3df;color:#ffffff;"
                : null,
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = [header, detailsCard, statusBanner, footer],
        };
        card.Attributes["data-slot"] = "about-dialog";
        card.Attributes["data-theme"] = themeId;
        card.Attributes["role"] = "dialog";
        card.Attributes["aria-modal"] = "true";
        card.Attributes["aria-label"] = owner.L("about.aria");

        var backdrop = new Div
        {
            Class = "wb-about-backdrop",
            OnClick = _ => owner.CloseAboutDialogOnUi(),
            OnKeyDownCapture = OnKeyDownCapture,
            Children = [card],
        };
        backdrop.Attributes["data-slot"] = "about-dialog-backdrop";
        return backdrop;
    }

    private Node BuildUpdateStatusBanner(UpdateState updateState, AppVersionInfo ver)
    {
        (string toneClass, SvgDocument icon, string message, string? detailTooltip, string? rightMeta, Node? rightAction, int? determinatePercent, bool indeterminate) info = updateState switch
        {
            UpdateState.Checking => (
                "wb-about-status-info",
                ArcIcons.LoaderCircle,
                owner.L("about.status.checking"),
                null,
                null,
                null,
                null,
                true),
            UpdateState.UpToDate u => (
                "wb-about-status-ok",
                ArcIcons.CircleCheck,
                owner.L("about.status.upToDate"),
                owner.L("about.status.currentVersion", u.CurrentVersion),
                FormatCheckedAtMeta(u.CheckedAt),
                null,
                null,
                false),
            UpdateState.Available a => (
                "wb-about-status-info",
                ArcIcons.Download,
                a.Release.IsPrerelease
                    ? owner.L("about.status.newPreview", a.Release.Version)
                    : owner.L("about.status.newVersion", a.Release.Version),
                null,
                null,
                (!string.IsNullOrWhiteSpace(a.Release.HtmlUrl) || !string.IsNullOrWhiteSpace(a.Release.ReleaseNotes))
                    ? BuildStatusInlineAction(owner.L("about.status.viewReleaseNotes"), owner.L("about.status.viewChanges"), () => owner.ShowReleaseNotesOnUi(a.Release))
                    : null,
                null,
                false),
            UpdateState.Downloading d => (
                "wb-about-status-info",
                ArcIcons.Download,
                owner.L("about.status.downloading", d.Release.Version),
                null,
                FormatDownloadProgressMeta(d),
                null,
                d.Percentage,
                d.Percentage is null),
            UpdateState.Verifying v => (
                "wb-about-status-info",
                ArcIcons.ShieldCheck,
                owner.L("about.status.verifying", v.Release.Version),
                null,
                null,
                null,
                null,
                true),
            UpdateState.ReadyToInstall r => (
                "wb-about-status-ready",
                ArcIcons.RefreshCw,
                r.CanSelfUpdateInPlace
                    ? owner.L("about.status.ready", r.Release.Version)
                    : owner.L("about.status.downloadedManual", r.Release.Version),
                null,
                null,
                null,
                null,
                false),
            UpdateState.Applying a => (
                "wb-about-status-info",
                ArcIcons.RefreshCw,
                owner.L("about.status.applying", a.Release.Version),
                null,
                null,
                null,
                null,
                true),
            UpdateState.Disabled => (
                "wb-about-status-muted",
                ArcIcons.Info,
                owner.L("about.status.disabled"),
                null,
                null,
                BuildStatusInlineAction(owner.L("about.status.openUpdateSettings"), owner.L("about.status.openSettings"), () =>
                {
                    owner.CloseAboutDialogOnUi();
                    owner.OpenSettingsOnUi();
                }),
                null,
                false),
            UpdateState.Error err => (
                "wb-about-status-error",
                ArcIcons.TriangleAlert,
                err.Message,
                err.Detail,
                null,
                null,
                null,
                false),
            UpdateState.Idle => (
                "wb-about-status-muted",
                ArcIcons.Info,
                owner.L("about.updateChannel", LocalizedChannelDisplayName(ver.Channel), ver.Channel),
                null,
                null,
                BuildStatusInlineAction(owner.L("about.status.openUpdateSettings"), owner.L("about.status.settings"), () =>
                {
                    owner.CloseAboutDialogOnUi();
                    owner.OpenSettingsOnUi();
                }),
                null,
                false),
        };

        var mainRowChildren = new NodeList
        {
            new Div
            {
                Class = "wb-about-status-icon",
                Children = [Workbench.Glyph(info.icon, 14, spin: ReferenceEquals(info.icon, ArcIcons.LoaderCircle))],
            },
            new Text(info.message)
            {
                Class = "wb-about-status-text wb-truncate",
            },
        };

        if (!string.IsNullOrWhiteSpace(info.rightMeta))
        {
            mainRowChildren.Add(new Text(info.rightMeta)
            {
                Class = "wb-about-status-meta",
            });
        }

        if (info.rightAction is not null)
            mainRowChildren.Add(info.rightAction);

        var bannerChildren = new NodeList
        {
            new Div
            {
                Class = "wb-about-status-row",
                Children = mainRowChildren,
            },
        };

        if (info.determinatePercent is { } pct)
        {
            bannerChildren.Add(new Div
            {
                Class = "wb-about-progress-track",
                Children =
                [
                    new Div
                    {
                        Class = "wb-about-progress-fill",
                        Style = $"width:{pct.ToString(CultureInfo.InvariantCulture)}%;",
                    },
                ],
            });
        }
        else if (info.indeterminate)
        {
            bannerChildren.Add(WorkbenchMotion.BuildProgressBar("about-update-progress", active: true));
        }

        var banner = new Div
        {
            Class = $"wb-about-status {info.toneClass}",
            Children = bannerChildren,
        };
        banner.Attributes["data-slot"] = "about-update-status";
        if (!string.IsNullOrWhiteSpace(info.detailTooltip))
            banner.Attributes["title"] = info.detailTooltip;

        return banner;
    }

    private static Button BuildStatusInlineAction(string ariaLabel, string label, Action onClick)
    {
        var btn = Workbench.ActionButton(
            ariaLabel,
            "wb-about-status-link",
            onClick,
            new Text(label));
        return btn;
    }

    private string FormatCheckedAtMeta(DateTimeOffset checkedAt)
    {
        if (checkedAt == default)
            return string.Empty;

        var elapsed = DateTimeOffset.UtcNow - checkedAt.ToUniversalTime();
        if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(1))
            return owner.L("about.checkedNow");

        return owner.L("about.checkedAt", checkedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    private string LocalizedChannelDisplayName(string channel) => channel.ToLowerInvariant() switch
    {
        "stable" => owner.L("about.channel.stable"),
        "prerelease" or "pre-release" or "preview" or "beta" or "insiders" => owner.L("about.channel.preview"),
        _ => channel,
    };

    private static string FormatDownloadProgressMeta(UpdateState.Downloading d)
    {
        if (d.Percentage is { } pct && d.TotalBytes is { } total and > 0)
            return $"{pct}% · {FormatMegabytes(d.BytesReceived)} / {FormatMegabytes(total)}";
        if (d.BytesReceived > 0)
            return FormatMegabytes(d.BytesReceived);
        return string.Empty;
    }

    private static string FormatMegabytes(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return mb >= 10
            ? $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB"
            : $"{mb.ToString("0.00", CultureInfo.InvariantCulture)} MB";
    }

    private static void AddDetailRow(
        NodeList rows,
        SvgDocument icon,
        string label,
        string value,
        bool monospace,
        string? tooltip = null)
    {
        var valNode = new Text(value)
        {
            Class = monospace ? "wb-about-value wb-about-mono wb-truncate" : "wb-about-value wb-truncate",
        };
        if (!string.IsNullOrWhiteSpace(tooltip))
            valNode.Attributes["title"] = tooltip;

        AddCustomDetailRow(rows, icon, label, valNode);
    }

    private static void AddCustomDetailRow(NodeList rows, SvgDocument icon, string label, Node valueNode)
    {
        var rowClass = rows.Count == 0 ? "wb-about-row" : "wb-about-row wb-about-row-sep";
        rows.Add(new Div
        {
            Class = rowClass,
            Children =
            [
                new Div
                {
                    Class = "wb-about-label-wrap",
                    Children =
                    [
                        new Div
                        {
                            Class = "wb-about-row-icon",
                            Children = [Workbench.Glyph(icon, 13)],
                        },
                        new Text(label) { Class = "wb-about-label" },
                    ],
                },
                valueNode,
            ],
        });
    }
}
