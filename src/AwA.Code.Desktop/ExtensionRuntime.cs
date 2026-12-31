using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Extensions;
using ArcEndOfLineSequence = AwA.Arc.Editor.EndOfLineSequence;
using CoreTextRange = AwA.Code.Core.TextRange;

namespace AwA.Code.Desktop;

internal enum ExtensionCommandValidationStatus
{
    Valid = 0,
    NotFound = 1,
    Disabled = 2,
    Untrusted = 3,
    Unavailable = 4,
    StaleGeneration = 5,
    Disposed = 6,
}

internal sealed record ExtensionCommandBinding(
    string OwnerId,
    long Generation,
    string? PackageSha256 = null,
    string? EntryDirectory = null,
    bool IsDynamicHost = false);

internal sealed record ExtensionHostStatusSnapshot(
    bool IsRunning,
    long Generation,
    bool BundleAvailable,
    string? BundleDirectory,
    string StatusText,
    string? ErrorMessage,
    IReadOnlyList<string> DynamicCommands);

internal interface IExtensionQuickInputUiAdapter
{
    Task<ExtensionInputBoxResult> ShowInputBoxAsync(ExtensionInputBoxSession session, CancellationToken cancellation);
    Task CreateOrUpdateQuickInputAsync(ExtensionQuickInputSessionHandle handle, ExtensionQuickInputSessionState state, CancellationToken cancellation);
    Task DisposeQuickInputAsync(long generation, int sessionId, CancellationToken cancellation);
    void CancelQuickInputsForGeneration(long generation);
}

internal sealed partial class ExtensionRuntime : IAsyncDisposable
{
    private sealed class MirroredDocumentState(long hostGeneration, EditorSession session, Uri canonicalUri, string canonicalKey)
    {
        public long HostGeneration { get; } = hostGeneration;
        public EditorSession Session { get; } = session;
        public Uri CanonicalUri { get; } = canonicalUri;
        public string CanonicalKey { get; } = canonicalKey;
        public int NextMirrorVersion { get; set; }
        public int ConfirmedMirrorVersion { get; set; }
        public int ConfirmedWorkingCopyVersion { get; set; }
        public int ConfirmedArcVersion { get; set; }
        public int InFlightCount { get; set; }
        public MirrorExtent ConfirmedExtent { get; set; }
        public DocumentSyncQueue Changes { get; } = new();
    }

    private sealed record PublishedEditorRecord(
        string EditorId,
        EditorTab Tab,
        EditorSession Session,
        Uri CanonicalUri,
        string CanonicalKey,
        int ViewColumn);

    private sealed class HostSession
    {
        public required ExtensionHostClient Client { get; init; }
        public required long Generation { get; init; }
        public required long WorkspaceEpoch { get; init; }
        public required bool WorkspaceTrusted { get; set; }
        public required string LoadedSignature { get; init; }
        public required string BundleDirectory { get; init; }
        public Lock StateLock { get; } = new();
        public SemaphoreSlim SyncGate { get; } = new(1, 1);
        public Dictionary<long, MirroredDocumentState> MirroredBySessionId { get; } = new();
        public Dictionary<string, MirroredDocumentState> MirroredByUriKey { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, PublishedEditorRecord> PublishedEditors { get; } = new(StringComparer.Ordinal);
        public HashSet<string> DynamicCommands { get; } = new(StringComparer.Ordinal);
        /// <summary>Activation events already dispatched to this host session (guarded by <see cref="StateLock"/>).</summary>
        public HashSet<string> FiredActivationEvents { get; } = new(StringComparer.Ordinal);
        public string? ActiveEditorId { get; set; }
        public Task SyncTail { get; set; } = Task.CompletedTask;
        public bool Stopping { get; set; }
        public ExtensionHostKind Kind { get; init; } = ExtensionHostKind.Node;
        /// <summary>The single extension hosted by a native session; null for the Node host.</summary>
        public string? NativeExtensionId { get; init; }
        public bool Activated { get; set; }
        /// <summary>Native hosts: <c>none</c>, <c>selector</c> or <c>all</c> (Node: always <c>all</c>).</summary>
        public string DocumentSync { get; set; } = "all";
        /// <summary>Selector hosts: languages whose documents are mirrored (guarded by <see cref="StateLock"/>).</summary>
        public HashSet<string> DocumentLanguages { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Selector hosts: documents the extension opened or showed itself (guarded by <see cref="StateLock"/>).</summary>
        public HashSet<string> ExplicitDocumentKeys { get; } = new(StringComparer.Ordinal);
        /// <summary>Selector hosts: document selectors of the language providers they registered (guarded by <see cref="StateLock"/>).</summary>
        public List<ExtensionDocumentSelectorFilter> DocumentSelectors { get; } = [];
    }

    private readonly Workbench owner;
    private readonly WorkbenchOptions options;
    private readonly ILocalExtensionManager manager;
    private readonly ExtensionTrustStore trustStore;
    private readonly bool ownsManager;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly Lock statusLock = new();
    private readonly string windowId = $"window-{Guid.NewGuid():N}";

    private sealed record CachedHostBundleResolution(
        string? ExplicitDir,
        string? EnvDir,
        string? WorkspaceFolderPath,
        ExtensionHostBundleLocation? Bundle,
        string? Reason);

    private HostSession? activeHost;
    private ExtensionConfigurationSnapshot? latestConfigurationSnapshot;
    private ExtensionGitStateSnapshot? latestGitStateSnapshot;
    private CachedHostBundleResolution? cachedHostBundle;
    private string? lastHostError;
    private string? lastHostNotice;
    private long trustRevision;
    private int languageHostStarting;
    private bool disposed;

    public IExtensionQuickInputUiAdapter? QuickInputUiAdapter { get; set; }

    partial void ResolveQuickInputUiAdapter(ref IExtensionQuickInputUiAdapter? adapter);

    private IExtensionQuickInputUiAdapter? GetQuickInputUiAdapter()
    {
        var adapter = QuickInputUiAdapter;
        if (adapter is null)
            ResolveQuickInputUiAdapter(ref adapter);
        return adapter;
    }

    partial void CollectInitialConfiguration(ref ExtensionConfigurationSnapshot? snapshot);
    partial void AttachUiContributionBridge(HostSession session);
    partial void ResetUiContributionsForGeneration(long generation);
    partial void AttachLanguageAndDiagnosticsBridge(HostSession session);
    partial void ResetLanguageAndDiagnosticsForGeneration(long generation);

    public void SetConfigurationSnapshot(ExtensionConfigurationSnapshot? snapshot)
    {
        Volatile.Write(ref latestConfigurationSnapshot, snapshot);
    }

    public async Task SyncConfigurationChangedAsync(
        ExtensionConfigurationSnapshot snapshot,
        ExtensionConfigurationChange? change = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Volatile.Write(ref latestConfigurationSnapshot, snapshot);

        await SyncNativeConfigurationChangedAsync(snapshot, change, cancellation).ConfigureAwait(false);

        var host = Volatile.Read(ref activeHost);
        if (host is null || host.Stopping || !host.Client.IsConnected)
            return;

        if (!host.Client.Info?.SupportsCapability(ExtensionHostCapabilities.LayeredConfiguration) ?? true)
            return;

        var step = EnqueueHostSync(host, async ct =>
        {
            if (host.Stopping || !host.Client.IsConnected)
                return;

            try
            {
                await host.Client.SyncConfigurationChangedAsync(snapshot, change, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ExtensionHostDisconnectedException) { }
            catch (Exception ex)
            {
                SetHostError(owner.L("extrt.syncConfigFailed", ex.Message));
                owner.NotifyExtensionRuntimeChanged();
            }
        });

        await step.WaitAsync(cancellation).ConfigureAwait(false);
    }

    public async Task SyncWorkspaceFoldersAsync(
        IReadOnlyList<ExtensionWorkspaceFolderData> folders,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(folders);

        await SyncNativeWorkspaceFoldersAsync(folders, cancellation).ConfigureAwait(false);

        var host = Volatile.Read(ref activeHost);
        if (host is null || host.Stopping || !host.Client.IsConnected)
            return;

        var step = EnqueueHostSync(host, async ct =>
        {
            if (host.Stopping || !host.Client.IsConnected)
                return;

            try
            {
                await host.Client.UpdateWorkspaceFoldersAsync(folders, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ExtensionHostDisconnectedException) { }
            catch (Exception ex)
            {
                owner.AppendOutputLine(
                    Workbench.ExtensionHostOutputChannel,
                    $"[workspace] failed to sync workspaceFolders: {ex.Message}");
            }
        });

        await step.WaitAsync(cancellation).ConfigureAwait(false);
    }

    public void NotifyGitStateChanged(ExtensionGitStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Volatile.Write(ref latestGitStateSnapshot, snapshot);

        var host = Volatile.Read(ref activeHost);
        if (host is null || host.Stopping || !host.Client.IsConnected)
            return;

        _ = EnqueueHostSync(host, async ct =>
        {
            if (host.Stopping || !host.Client.IsConnected)
                return;

            var latest = Volatile.Read(ref latestGitStateSnapshot);
            if (latest is null)
                return;

            try
            {
                await host.Client.SyncGitStateAsync(latest, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ExtensionHostDisconnectedException) { }
            catch (Exception) { }
        });
    }

    public ExtensionRuntime(
        Workbench owner,
        WorkbenchOptions options,
        ILocalExtensionManager manager,
        ExtensionTrustStore trustStore,
        bool ownsManager)
    {
        this.owner = owner;
        this.options = options;
        this.manager = manager;
        this.trustStore = trustStore;
        this.ownsManager = ownsManager;
    }

    public string WindowId => owner.WindowId.Value;
    public ILocalExtensionManager Manager => manager;
    public ExtensionTrustStore TrustStore => trustStore;
    public string ProfileDirectory => manager.ProfileDirectory;
    public long TrustRevision => Interlocked.Read(ref trustRevision);

    public bool IsHostRunning
    {
        get
        {
            var host = Volatile.Read(ref activeHost);
            return host is not null && !host.Stopping && host.Client.IsConnected;
        }
    }

    public long ActiveGeneration
    {
        get
        {
            var host = Volatile.Read(ref activeHost);
            return host is not null && !host.Stopping && host.Client.IsConnected ? host.Generation : 0;
        }
    }

    public IReadOnlyList<string> DynamicCommands
    {
        get
        {
            var host = Volatile.Read(ref activeHost);
            if (host is null || host.Stopping) return [];
            lock (host.StateLock)
                return host.DynamicCommands.OrderBy(static c => c, StringComparer.Ordinal).ToArray();
        }
    }

    public ExtensionHostStatusSnapshot GetStatusSnapshot()
    {
        var host = Volatile.Read(ref activeHost);
        string? err;
        string? notice;
        lock (statusLock)
        {
            err = lastHostError;
            notice = lastHostNotice;
        }

        if (host is not null && !host.Stopping && host.Client.IsConnected)
        {
            string[] dynamicCmds;
            lock (host.StateLock)
                dynamicCmds = host.DynamicCommands.OrderBy(static c => c, StringComparer.Ordinal).ToArray();
            return new ExtensionHostStatusSnapshot(
                IsRunning: true,
                Generation: host.Generation,
                BundleAvailable: true,
                BundleDirectory: host.BundleDirectory,
                StatusText: owner.L("extensionHost.running", host.Generation),
                ErrorMessage: err,
                DynamicCommands: dynamicCmds);
        }

        var (bundle, bundleReason) = ResolveHostBundle();

        var statusText = !string.IsNullOrWhiteSpace(notice)
            ? notice!
            : bundle is null
                ? bundleReason ?? owner.L("extensionHost.notDetected")
                : owner.L("extensionHost.standby");

        return new ExtensionHostStatusSnapshot(
            IsRunning: false,
            Generation: 0,
            BundleAvailable: bundle is not null,
            BundleDirectory: bundle?.Directory,
            StatusText: statusText,
            ErrorMessage: err ?? (bundle is null ? bundleReason : null),
            DynamicCommands: []);
    }

    public async Task<ExtensionCatalogSnapshot> InitializeAsync(CancellationToken cancellation = default)
    {
        await trustStore.LoadAsync(cancellation).ConfigureAwait(false);
        var snapshot = await manager.LoadAsync(cancellation).ConfigureAwait(false);
        ScheduleNativeStartupActivation(snapshot);
        ScheduleNodeStartupActivation(snapshot);
        return snapshot;
    }

    public bool IsTrusted(InstalledExtensionDescriptor ext) => !ext.IsLanguagePack && trustStore.IsTrusted(ext);

    public IReadOnlyList<InstalledExtensionDescriptor> GetTrustedActivatableNodeExtensions(ExtensionCatalogSnapshot snapshot) =>
        snapshot.ActivatableNodeExtensions
            .Where(ext => ext.IsEnabled && IsTrusted(ext) && !ShouldRunInNativeHost(ext) &&
                (owner.IsWorkspaceTrusted || !ext.Manifest.Views.Any(v => v.Kind == ExtensionViewKind.Webview)))
            .ToArray();

    public IReadOnlyList<ExtensionCommandContribution> GetTrustedAvailableCommands(ExtensionCatalogSnapshot snapshot)
    {
        var trustedIds = GetTrustedAvailableExtensionIds(snapshot);
        if (trustedIds.Count == 0)
            return [];

        return snapshot.AvailableCommands
            .Where(cmd => trustedIds.Contains(cmd.ExtensionId))
            .ToArray();
    }

    public IReadOnlyList<ExtensionKeybindingContribution> GetTrustedAvailableKeybindings(ExtensionCatalogSnapshot snapshot)
    {
        var trustedIds = GetTrustedAvailableExtensionIds(snapshot);
        if (trustedIds.Count == 0)
            return [];

        return snapshot.AvailableKeybindings
            .Where(kb => trustedIds.Contains(kb.ExtensionId))
            .ToArray();
    }

    public IReadOnlyList<ExtensionMenuContribution> GetTrustedAvailableMenus(ExtensionCatalogSnapshot snapshot)
    {
        var trustedIds = GetTrustedAvailableExtensionIds(snapshot);
        if (trustedIds.Count == 0)
            return [];

        return snapshot.AvailableMenus
            .Where(menu => trustedIds.Contains(menu.ExtensionId))
            .ToArray();
    }

    public IReadOnlyList<ExtensionSubmenuContribution> GetTrustedAvailableSubmenus(ExtensionCatalogSnapshot snapshot)
    {
        var trustedIds = GetTrustedAvailableExtensionIds(snapshot);
        if (trustedIds.Count == 0)
            return [];

        return snapshot.AvailableSubmenus
            .Where(submenu => trustedIds.Contains(submenu.ExtensionId))
            .ToArray();
    }

    public ExtensionCommandBinding? TryCreateCommandBinding(ExtensionCatalogSnapshot snapshot, string extensionId)
    {
        var ext = snapshot.FindExtension(extensionId);
        if (ext is null || !ext.IsEnabled || !ext.IsAvailable || !trustStore.IsTrusted(ext))
            return null;

        return new ExtensionCommandBinding(
            OwnerId: ext.ExtensionId,
            Generation: ext.Generation,
            PackageSha256: ext.PackageSha256,
            EntryDirectory: Path.GetFullPath(ext.EntryDirectory),
            IsDynamicHost: false);
    }

    public ExtensionCommandValidationStatus ValidateExtensionCommand(
        string commandId,
        ExtensionCommandBinding? expectedBinding,
        out ExtensionCatalogSnapshot snapshot,
        out string? failureMessage)
    {
        snapshot = manager.GetSnapshot();
        if (disposed)
        {
            failureMessage = owner.L("extrt.runtimeDisposed");
            return ExtensionCommandValidationStatus.Disposed;
        }

        if (expectedBinding is { IsDynamicHost: true })
        {
            var host = Volatile.Read(ref activeHost);
            if (host is null || host.Stopping || !host.Client.IsConnected || host.Generation != expectedBinding.Generation)
            {
                failureMessage = owner.L("extrt.dynamicCommandStaleGeneration", commandId, expectedBinding.Generation);
                return ExtensionCommandValidationStatus.StaleGeneration;
            }

            bool present;
            lock (host.StateLock)
                present = host.DynamicCommands.Contains(commandId);
            if (!present)
            {
                failureMessage = owner.L("extrt.dynamicCommandRevoked", commandId);
                return ExtensionCommandValidationStatus.StaleGeneration;
            }

            failureMessage = null;
            return ExtensionCommandValidationStatus.Valid;
        }

        var contributed = GetTrustedAvailableCommands(snapshot)
            .FirstOrDefault(c => string.Equals(c.CommandId, commandId, StringComparison.Ordinal));

        if (expectedBinding is not null)
        {
            var boundExt = snapshot.FindExtension(expectedBinding.OwnerId);
            if (boundExt is null)
            {
                failureMessage = owner.L("extrt.extensionUninstalled", expectedBinding.OwnerId);
                return ExtensionCommandValidationStatus.StaleGeneration;
            }

            if (!boundExt.IsEnabled)
            {
                failureMessage = owner.L("extrt.commandExtensionDisabled", commandId, boundExt.ExtensionId);
                return ExtensionCommandValidationStatus.Disabled;
            }

            if (!trustStore.IsTrusted(boundExt))
            {
                failureMessage = owner.L("extrt.commandExtensionUntrusted", commandId, boundExt.ExtensionId);
                return ExtensionCommandValidationStatus.Untrusted;
            }

            if (!boundExt.IsAvailable)
            {
                failureMessage = owner.L("extrt.commandExtensionUnavailable", commandId, boundExt.ExtensionId, boundExt.Availability);
                return ExtensionCommandValidationStatus.Unavailable;
            }

            if (boundExt.Generation != expectedBinding.Generation ||
                (expectedBinding.PackageSha256 is not null &&
                 !string.Equals(boundExt.PackageSha256, expectedBinding.PackageSha256, StringComparison.OrdinalIgnoreCase)) ||
                (expectedBinding.EntryDirectory is not null &&
                 !string.Equals(Path.GetFullPath(boundExt.EntryDirectory), Path.GetFullPath(expectedBinding.EntryDirectory), StringComparison.Ordinal)))
            {
                failureMessage = owner.L("extrt.extensionReinstalled", boundExt.ExtensionId, expectedBinding.Generation);
                return ExtensionCommandValidationStatus.StaleGeneration;
            }

            if (contributed is null || !string.Equals(contributed.ExtensionId, boundExt.ExtensionId, StringComparison.OrdinalIgnoreCase))
            {
                failureMessage = owner.L("extrt.commandNoLongerProvided", commandId, boundExt.ExtensionId);
                return ExtensionCommandValidationStatus.StaleGeneration;
            }

            failureMessage = null;
            return ExtensionCommandValidationStatus.Valid;
        }

        if (contributed is not null)
        {
            failureMessage = null;
            return ExtensionCommandValidationStatus.Valid;
        }

        var runningHost = Volatile.Read(ref activeHost);
        if (runningHost is not null && !runningHost.Stopping && runningHost.Client.IsConnected)
        {
            lock (runningHost.StateLock)
            {
                if (runningHost.DynamicCommands.Contains(commandId))
                {
                    failureMessage = null;
                    return ExtensionCommandValidationStatus.Valid;
                }
            }
        }

        var untrustedOwner = snapshot.Extensions.FirstOrDefault(e =>
            e.Commands.Any(c => string.Equals(c.CommandId, commandId, StringComparison.Ordinal)));
        if (untrustedOwner is not null)
        {
            if (!untrustedOwner.IsEnabled)
            {
                failureMessage = owner.L("extrt.commandExtensionNotEnabled", commandId, untrustedOwner.ExtensionId);
                return ExtensionCommandValidationStatus.Disabled;
            }
            if (!trustStore.IsTrusted(untrustedOwner))
            {
                failureMessage = owner.L("extrt.commandExtensionUntrusted", commandId, untrustedOwner.ExtensionId);
                return ExtensionCommandValidationStatus.Untrusted;
            }
            failureMessage = owner.L("extrt.commandExtensionUnavailable", commandId, untrustedOwner.ExtensionId, untrustedOwner.Availability);
            return ExtensionCommandValidationStatus.Unavailable;
        }

        failureMessage = owner.L("extrt.trustedCommandNotFound", commandId);
        return ExtensionCommandValidationStatus.NotFound;
    }

    private HashSet<string> GetTrustedAvailableExtensionIds(ExtensionCatalogSnapshot snapshot) =>
        new(
            snapshot.AvailableExtensions
                .Where(ext => ext.IsEnabled && IsTrusted(ext))
                .Select(static ext => ext.ExtensionId),
            StringComparer.OrdinalIgnoreCase);

    public async Task<VsixOperationResult> InstallLocalVsixAsync(string vsixPath, CancellationToken cancellation = default,
        VsixInstallOptions? options = null)
    {
        // Always install disabled by default; activation requires explicit trust and enablement.
        var result = await manager.InstallAsync(
            vsixPath,
            (options ?? new VsixInstallOptions()) with { EnableOnInstall = false },
            cancellation).ConfigureAwait(false);

        if (result.Succeeded && result.Extension?.IsLanguagePack != true)
            await ReconcileHostWithCatalogAsync(result.Snapshot, cancellation).ConfigureAwait(false);

        return result;
    }

    public Task<VsixOperationResult> EnableLanguagePackAsync(string extensionId, string expectedPackageSha256,
        CancellationToken cancellation = default) => manager.EnableLanguagePackAsync(extensionId, expectedPackageSha256, cancellation);

    public async Task<VsixOperationResult> TrustAndEnableAsync(
        string extensionId,
        string? expectedPackageSha256 = null,
        string? expectedEntryDirectory = null,
        CancellationToken cancellation = default)
    {
        var snapshot = manager.GetSnapshot();
        var ext = snapshot.FindExtension(extensionId);
        if (ext is null)
        {
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ExtensionNotFound,
                FailureMessage: owner.L("extrt.installedExtensionNotFound", extensionId),
                Extension: null,
                Snapshot: snapshot);
        }

        if (!string.IsNullOrWhiteSpace(expectedPackageSha256) &&
            !string.Equals(ext.PackageSha256, expectedPackageSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.VsixManifestMismatch,
                FailureMessage: owner.L("extrt.packageDigestChanged", ext.ExtensionId),
                Extension: ext,
                Snapshot: snapshot);
        }

        if (!string.IsNullOrWhiteSpace(expectedEntryDirectory) &&
            !Documents.PathComparer.Equals(Path.GetFullPath(ext.EntryDirectory), Path.GetFullPath(expectedEntryDirectory)))
        {
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.VsixManifestMismatch,
                FailureMessage: owner.L("extrt.entryDirectoryChanged", ext.ExtensionId),
                Extension: ext,
                Snapshot: snapshot);
        }

        if (ext.IsLanguagePack)
            return new VsixOperationResult(false, VsixFailureCode.InvalidLanguagePack,
                "Use Enable Language Pack to load translations without granting execution trust.", ext, snapshot);

        await trustStore.TrustAsync(ext, cancellation).ConfigureAwait(false);
        Interlocked.Increment(ref trustRevision);
        ClearNativeFault(ext.ExtensionId);
        var result = ext.IsEnabled
            ? new VsixOperationResult(true, VsixFailureCode.None, null, ext, manager.GetSnapshot())
            : await manager.EnableAsync(ext.ExtensionId, cancellation).ConfigureAwait(false);

        if (result.Succeeded)
        {
            ClearHostError();
            await ReconcileHostWithCatalogAsync(result.Snapshot, cancellation).ConfigureAwait(false);
        }

        return result;
    }

    public async Task<VsixOperationResult> DisableAsync(string extensionId, CancellationToken cancellation = default)
    {
        var result = await manager.DisableAsync(extensionId, cancellation).ConfigureAwait(false);
        if (result.Succeeded)
            await ReconcileHostWithCatalogAsync(result.Snapshot, cancellation).ConfigureAwait(false);
        return result;
    }

    public async Task<VsixOperationResult> UpgradeAsync(string extensionId, string vsixPath, CancellationToken cancellation = default,
        VsixInstallOptions? options = null)
    {
        // Upgrading changes package SHA-256 and entry directory, so the new version will NOT be trusted
        // until the user explicitly confirms trust for the new digest.
        var result = await manager.UpgradeAsync(
            extensionId,
            vsixPath,
            (options ?? new VsixInstallOptions()) with { EnableOnInstall = false },
            cancellation).ConfigureAwait(false);

        if (result.Succeeded && result.Extension?.IsLanguagePack != true)
            await ReconcileHostWithCatalogAsync(result.Snapshot, cancellation).ConfigureAwait(false);

        return result;
    }

    public async Task<VsixOperationResult> RollbackAsync(string extensionId, CancellationToken cancellation = default)
    {
        var result = await manager.RollbackAsync(extensionId, cancellation).ConfigureAwait(false);
        if (result.Succeeded)
            await ReconcileHostWithCatalogAsync(result.Snapshot, cancellation).ConfigureAwait(false);
        return result;
    }

    public async Task<VsixOperationResult> UninstallAsync(string extensionId, CancellationToken cancellation = default)
    {
        var result = await manager.UninstallAsync(extensionId, cancellation: cancellation).ConfigureAwait(false);
        if (result.Succeeded)
        {
            await trustStore.RevokeAsync(extensionId, cancellation).ConfigureAwait(false);
            Interlocked.Increment(ref trustRevision);
            await ReconcileHostWithCatalogAsync(result.Snapshot, cancellation).ConfigureAwait(false);
        }
        return result;
    }

    public Task<ExtensionCommandResult> ExecuteExtensionCommandAsync(
        string commandId,
        object?[]? args = null,
        CancellationToken cancellation = default) =>
        ExecuteExtensionCommandAsync(commandId, args, expectedBinding: null, cancellation: cancellation);

    public async Task<ExtensionCommandResult> ExecuteExtensionCommandAsync(
        string commandId,
        object?[]? args,
        ExtensionCommandBinding? expectedBinding,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);

        var validation = ValidateExtensionCommand(commandId, expectedBinding, out var snapshot, out var failureMessage);
        if (validation != ExtensionCommandValidationStatus.Valid)
            throw new InvalidOperationException(failureMessage ?? owner.L("extrt.commandNotExecutable", commandId, validation));

        if (ResolveNativeCommandOwner(snapshot, commandId, expectedBinding) is { } nativeOwner)
            return await ExecuteNativeCommandAsync(nativeOwner, commandId, args, cancellation).ConfigureAwait(false);

        var host = await EnsureHostStartedAsync(snapshot, cancellation).ConfigureAwait(false);
        await SyncWorkbenchStateAsync(host, cancellation).ConfigureAwait(false);
        await FlushHostSyncAsync(host, cancellation).ConfigureAwait(false);

        try
        {
            var result = await host.Client.ExecuteCommandAsync(commandId, args, cancellation).ConfigureAwait(false);
            ClearHostError();
            owner.NotifyExtensionRuntimeChanged();
            return result;
        }
        catch (ExtensionHostDisconnectedException ex)
        {
        SetHostError(owner.L("extensionHost.disconnected", ex.Reason));
            owner.NotifyExtensionRuntimeChanged();
            throw;
        }
    }

    public void NotifyLanguageEncountered(string languageId)
    {
        DispatchNativeLanguageActivation(languageId);
        if (disposed || options.DisableExtensionHost || owner.IsTeardownStarted || IsHostRunning || Volatile.Read(ref languageHostStarting) != 0)
            return;

        var snapshot = manager.GetSnapshot();
        if (!HasLanguageActivationCandidate(snapshot, languageId) ||
            Interlocked.CompareExchange(ref languageHostStarting, 1, 0) != 0)
            return;

        _ = StartLanguageHostAsync(snapshot, languageId, owner.WorkspaceEpoch);
    }

    private bool HasLanguageActivationCandidate(ExtensionCatalogSnapshot snapshot, string languageId)
    {
        foreach (var ext in snapshot.ActivatableNodeExtensions)
        {
            if (!ext.IsEnabled || !IsTrusted(ext) || ShouldRunInNativeHost(ext) ||
                (!owner.IsWorkspaceTrusted && ext.Manifest.Views.Any(v => v.Kind == ExtensionViewKind.Webview)))
                continue;

            foreach (var activationEvent in ext.Manifest.ActivationEvents)
            {
                const string prefix = "onLanguage:";
                if (activationEvent == "onLanguage" ||
                    (activationEvent.StartsWith(prefix, StringComparison.Ordinal) &&
                        activationEvent.AsSpan(prefix.Length).SequenceEqual(languageId)))
                    return true;
            }
        }
        return false;
    }

    private async Task StartLanguageHostAsync(ExtensionCatalogSnapshot snapshot, string languageId, long workspaceEpoch)
    {
        try
        {
            var host = await EnsureHostStartedAsync(snapshot, default, (workspaceEpoch, languageId)).ConfigureAwait(false);
            await SyncWorkbenchStateAsync(host, default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (disposed) { }
        catch (Exception ex)
        {
            SetHostError(owner.L("extensionHost.startFailed", ex.Message));
            owner.NotifyExtensionRuntimeChanged();
        }
        finally
        {
            Volatile.Write(ref languageHostStarting, 0);
        }
    }

    public void NotifyWorkbenchLayoutChanged()
    {
        foreach (var host in DocumentSyncTargets())
            NotifyWorkbenchLayoutChanged(host);
    }

    private void NotifyWorkbenchLayoutChanged(HostSession host)
    {
        lock (host.StateLock)
        {
            foreach (var doc in host.MirroredBySessionId.Values) doc.Changes.Seal();
            EnqueueHostSync(host, async ct =>
            {
                try
                {
                    await SyncWorkbenchStateCoreAsync(host, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ExtensionHostDisconnectedException) { }
            });
        }
    }

    public void NotifySessionContentChanged(EditorSession session, EditorDocumentContentChangedEvent evt)
    {
        if (session.IsDisposed)
            return;

        foreach (var host in DocumentSyncTargets())
        {
            lock (host.StateLock)
            {
                if (host.MirroredBySessionId.TryGetValue(session.SessionId, out var state))
                    QueueDocumentChange(host, state, evt);
            }
        }
    }

    // Caller holds StateLock so version assignment and placement on SyncTail are atomic.
    private void QueueDocumentChange(HostSession host, MirroredDocumentState state, EditorDocumentContentChangedEvent? delta)
    {
        var item = state.Changes.Push(state.Session, delta);
        if (item is null) return;
        int nextMirrorVersion = ++state.NextMirrorVersion;
        state.InFlightCount++;
        EnqueueHostSync(host, async ct =>
        {
            try
            {
                MirrorExtent previous;
                lock (host.StateLock)
                {
                    state.Changes.BeginSend(item);
                    if (host.MirroredBySessionId.GetValueOrDefault(state.Session.SessionId) != state) return;
                    previous = state.ConfirmedExtent;
                }
                var edit = item.Delta;
                IReadOnlyList<TextDocumentContentChange> wireChanges = edit is not null
                    ? ConvertChanges(edit.Changes)
                    : [previous.ReplaceWith(item.Snapshot!.GetText().Replace("\r\n", "\n"))];
                await host.Client.SyncDocumentChangeAsync(
                    state.CanonicalUri,
                    nextMirrorVersion,
                    wireChanges,
                    edit?.EndOfLine ?? item.Snapshot!.EndOfLine,
                    item.Dirty,
                    isUndoing: edit?.IsUndoing ?? false,
                    isRedoing: edit?.IsRedoing ?? false,
                    isFlush: edit?.IsFlush ?? true,
                    isEolChange: edit?.IsEolChange ?? false,
                    cancellation: ct).ConfigureAwait(false);

                lock (host.StateLock)
                {
                    if (nextMirrorVersion > state.ConfirmedMirrorVersion)
                    {
                        state.ConfirmedMirrorVersion = nextMirrorVersion;
                        state.ConfirmedWorkingCopyVersion = item.WorkingCopyVersion;
                        state.ConfirmedArcVersion = item.ArcVersion;
                        state.ConfirmedExtent = item.Extent;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ExtensionHostDisconnectedException) { }
            catch (Exception ex)
            {
                SetHostError(owner.L("extrt.syncDocumentFailed", ex.Message));
                owner.NotifyExtensionRuntimeChanged();
            }
            finally
            {
                lock (host.StateLock)
                {
                    state.InFlightCount = Math.Max(0, state.InFlightCount - 1);
                }
            }
        });
    }

    public void NotifySessionSaved(EditorSession session, WorkingCopySave save)
    {
        foreach (var host in DocumentSyncTargets())
            NotifySessionSaved(host, session, save);
    }

    private void NotifySessionSaved(HostSession host, EditorSession session, WorkingCopySave save)
    {
        lock (host.StateLock)
        {
            if (!host.MirroredBySessionId.TryGetValue(session.SessionId, out var state))
                return;
            state.Changes.Seal();
            EnqueueHostSync(host, async ct =>
            {
                try
                {
                    if (host.Stopping || !host.Client.IsConnected)
                        return;

                    await host.Client.SyncDocumentSavedAsync(state.CanonicalUri, save.Dirty, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ExtensionHostDisconnectedException) { }
                catch (Exception ex)
                {
                    SetHostError(owner.L("extrt.syncDocumentSaveFailed", ex.Message));
                    owner.NotifyExtensionRuntimeChanged();
                }
            });
        }
    }

    public void NotifyTabSelectionsChanged(EditorTab tab, IReadOnlyList<ExtensionSelection> selections, string? source)
    {
        var copy = selections.ToArray();
        foreach (var host in DocumentSyncTargets())
            NotifyTabSelectionsChanged(host, tab, copy, source);
    }

    private void NotifyTabSelectionsChanged(HostSession host, EditorTab tab, ExtensionSelection[] copy, string? source)
    {
        EnqueueHostSync(host, async ct =>
        {
            try
            {
                if (host.Stopping || !host.Client.IsConnected)
                    return;

                bool stillPublished;
                lock (host.StateLock)
                    stillPublished = host.PublishedEditors.ContainsKey(tab.EditorId);
                if (!stillPublished)
                    return;

                await host.Client.SyncEditorPropertiesAsync(
                    tab.EditorId,
                    new ExtensionEditorPropertiesChange
                    {
                        Selections = copy,
                        SelectionSource = source,
                    },
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ExtensionHostDisconnectedException) { }
        });
    }

    public async Task FlushActiveHostSyncAsync(CancellationToken cancellation = default)
    {
        var host = Volatile.Read(ref activeHost);
        if (host is null || host.Stopping)
            return;
        await FlushHostSyncAsync(host, cancellation).ConfigureAwait(false);
    }

    public async Task SyncWorkspaceTrustAsync()
    {
        await SyncNativeWorkspaceTrustAsync().ConfigureAwait(false);

        // Serialize trust transitions with startup, including a host still handshaking.
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (activeHost is { Stopping: false } host)
            {
                var snapshot = owner.ConfigurationSnapshot;
                if (host.WorkspaceEpoch != owner.WorkspaceEpoch || host.WorkspaceEpoch != snapshot.WorkspaceEpoch ||
                    (host.WorkspaceTrusted && !snapshot.IsWorkspaceTrusted))
                {
                    // Code OSS has a grant event but no revoke event. Discard the old trust context.
                    await StopHostLockedAsync(null).ConfigureAwait(false);
                }
                else if (!host.WorkspaceTrusted && snapshot.IsWorkspaceTrusted)
                {
                    try
                    {
                        await host.Client.GrantWorkspaceTrustAsync().ConfigureAwait(false);
                        host.WorkspaceTrusted = true;
                    }
                    catch (Exception ex)
                    {
                        await StopHostLockedAsync(ex.Message).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            lifecycleGate.Release();
        }

        ScheduleNodeStartupActivation(manager.GetSnapshot());
    }

    public async Task StopHostAsync(string? notice = null, CancellationToken cancellation = default)
    {
        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await StopHostLockedAsync(notice).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task ReconcileHostWithCatalogAsync(ExtensionCatalogSnapshot snapshot, CancellationToken cancellation)
    {
        // Prime presentation metadata while reconciling, before posting the catalog to the UI.
        _ = ProjectDisplayCatalog(snapshot);
        await ReconcileNativeHostsAsync(snapshot, cancellation).ConfigureAwait(false);
        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var host = activeHost;
            if (host is null)
            {
                owner.NotifyExtensionRuntimeChanged();
            }
            else
            {
                var trustedNode = GetTrustedActivatableNodeExtensions(snapshot);
                var desiredSignature = ComputeSignature(trustedNode);
                if (!string.Equals(host.LoadedSignature, desiredSignature, StringComparison.Ordinal))
                {
                    var notice = trustedNode.Count == 0
                        ? owner.L("extrt.hostStoppedNoExtensions")
                        : owner.L("extrt.hostStoppedConfigChanged");
                    await StopHostLockedAsync(notice).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            lifecycleGate.Release();
        }

        ScheduleNodeStartupActivation(snapshot);
    }

    /// <summary>
    /// Evaluates startup activation events (<c>*</c>, <c>onStartupFinished</c>, <c>onLanguage</c> for
    /// already-open documents, and <c>workspaceContains:*</c>) for trusted enabled Node extensions,
    /// mirroring the native extension activation model in <see cref="ScheduleNativeStartupActivation"/>.
    /// </summary>
    internal void ScheduleNodeStartupActivation(ExtensionCatalogSnapshot snapshot)
    {
        if (disposed || options.DisableExtensionHost || owner.IsTeardownStarted)
            return;

        if (options.HostClientFactory is null && ResolveHostBundle().Bundle is null)
            return;

        var candidates = GetTrustedActivatableNodeExtensions(snapshot);
        if (candidates.Count == 0)
            return;

        long targetEpoch = owner.WorkspaceEpoch;
        _ = Task.Run(async () =>
        {
            try
            {
                await StartEagerNodeExtensionsAsync(snapshot, targetEpoch, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) when (disposed) { }
            catch (Exception ex)
            {
                owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[node] Startup activation failed: {ex.Message}");
            }
        });
    }

    internal async Task<IReadOnlyList<(string ExtensionId, string ActivationEvent)>> CollectNodeStartupActivationReasonsAsync(
        ExtensionCatalogSnapshot snapshot,
        CancellationToken cancellation)
    {
        var trustedNode = GetTrustedActivatableNodeExtensions(snapshot);
        if (trustedNode.Count == 0)
            return [];

        HashSet<string>? openLanguages = null;
        List<(string ExtensionId, string ActivationEvent)> matches = [];

        for (int i = 0; i < trustedNode.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var ext = trustedNode[i];
            var reason = GetEagerActivationEvent(ext);
            if (reason is null && HasLanguageActivationEvent(ext))
            {
                openLanguages ??= await CaptureOpenLanguagesAsync(cancellation).ConfigureAwait(false);
                foreach (var language in openLanguages)
                {
                    if (MatchLanguageActivationEvent(ext, language) is { } matchedLang)
                    {
                        reason = matchedLang;
                        break;
                    }
                }
            }
            reason ??= MatchWorkspaceContains(ext, cancellation);
            if (reason is not null)
                matches.Add((ext.ExtensionId, reason));
        }

        return matches;
    }

    private async Task StartEagerNodeExtensionsAsync(
        ExtensionCatalogSnapshot snapshot,
        long targetWorkspaceEpoch,
        CancellationToken cancellation)
    {
        if (disposed || options.DisableExtensionHost || owner.IsTeardownStarted || owner.WorkspaceEpoch != targetWorkspaceEpoch)
            return;

        var matches = await CollectNodeStartupActivationReasonsAsync(snapshot, cancellation).ConfigureAwait(false);
        if (matches.Count == 0 || disposed || owner.IsTeardownStarted || owner.WorkspaceEpoch != targetWorkspaceEpoch)
            return;

        var latestSnapshot = manager.GetSnapshot();
        var host = await EnsureHostStartedAsync(latestSnapshot, cancellation).ConfigureAwait(false);
        await SyncWorkbenchStateAsync(host, cancellation).ConfigureAwait(false);
        await FlushHostSyncAsync(host, cancellation).ConfigureAwait(false);

        if (disposed || host.Stopping || !host.Client.IsConnected || owner.WorkspaceEpoch != targetWorkspaceEpoch)
            return;

        HashSet<string> uniqueEvents = new(StringComparer.Ordinal);
        for (int i = 0; i < matches.Count; i++)
        {
            var (extId, activationEvent) = matches[i];
            if (!uniqueEvents.Add(activationEvent))
                continue;

            bool shouldFire;
            lock (host.StateLock)
                shouldFire = host.FiredActivationEvents.Add(activationEvent);

            if (!shouldFire)
                continue;

            owner.AppendOutputLine(
                Workbench.ExtensionHostOutputChannel,
                $"[node:{extId}] Activating on '{activationEvent}'...");
            try
            {
                await host.Client.ActivateByEventAsync(activationEvent, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ExtensionHostDisconnectedException)
            {
                return;
            }
            catch (Exception ex)
            {
                owner.AppendOutputLine(
                    Workbench.ExtensionHostOutputChannel,
                    $"[node:{extId}] Activation for '{activationEvent}' failed: {ex.Message}");
            }
        }
    }

    internal async Task<ExtensionHostClient> GetChatStageBHostAsync(CancellationToken cancellation)
    {
        if (options.ChatStageBExtensions.Count == 0 || !owner.IsWorkspaceTrusted || owner.IsTeardownStarted)
            throw new InvalidOperationException("The Sessions probe requires an isolated, trusted workspace.");
        return (await EnsureHostStartedAsync(manager.GetSnapshot(), cancellation).ConfigureAwait(false)).Client;
    }

    private async Task<HostSession> EnsureHostStartedAsync(
        ExtensionCatalogSnapshot snapshot,
        CancellationToken cancellation,
        (long WorkspaceEpoch, string LanguageId)? languageStart = null)
    {
        var trustedNode = GetTrustedActivatableNodeExtensions(snapshot);
        var desiredSignature = ComputeSignature(trustedNode);

        var current = Volatile.Read(ref activeHost);
        if (current is not null &&
            !current.Stopping &&
            current.Client.IsConnected &&
            current.WorkspaceEpoch == owner.WorkspaceEpoch && current.WorkspaceTrusted == owner.IsWorkspaceTrusted &&
            string.Equals(current.LoadedSignature, desiredSignature, StringComparison.Ordinal))
        {
            return current;
        }

        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var workspace = owner.ConfigurationSnapshot;
            if (disposed || owner.IsTeardownStarted || workspace.WorkspaceEpoch != owner.WorkspaceEpoch)
                throw new OperationCanceledException("Workbench is closing or changing workspaces.");
            if (languageStart is { } request)
            {
                snapshot = manager.GetSnapshot();
                if (workspace.WorkspaceEpoch != request.WorkspaceEpoch || !HasLanguageActivationCandidate(snapshot, request.LanguageId))
                    throw new OperationCanceledException("Language activation request became stale.");
            }
            trustedNode = GetTrustedActivatableNodeExtensions(snapshot);
            desiredSignature = ComputeSignature(trustedNode);
            current = activeHost;
            if (current is not null &&
                current.WorkspaceEpoch == workspace.WorkspaceEpoch && current.WorkspaceTrusted == workspace.IsWorkspaceTrusted &&
                !current.Stopping &&
                current.Client.IsConnected &&
                string.Equals(current.LoadedSignature, desiredSignature, StringComparison.Ordinal))
            {
                return current;
            }

            if (current is not null)
                await StopHostLockedAsync(null).ConfigureAwait(false);

            bool chatProbe = options.ChatStageBExtensions.Count > 0 && owner.IsWorkspaceTrusted;
            if (trustedNode.Count == 0 && !chatProbe)
                throw new InvalidOperationException(owner.L("extrt.noActivatableExtensions"));

            var (bundle, bundleReason) = ResolveHostBundle();
            if (bundle is null)
            {
                var msg = bundleReason ?? owner.L("extrt.hostBundleNotFound");
                SetHostError(msg);
                owner.NotifyExtensionRuntimeChanged();
                throw new FileNotFoundException(msg);
            }

            var extensionPaths = trustedNode.Select(static ext => Path.GetFullPath(ext.EntryDirectory)).ToArray();
            var hostDataDir = Path.Combine(ProfileDirectory, "host-data");
            Directory.CreateDirectory(hostDataDir);

            HostSession? createdSession = null;
            var callbacks = new ExtensionHostCallbackHandlers
            {
                ApplyWorkspaceEditAsync = (req, ct) => HandleApplyWorkspaceEditAsync(createdSession, req, ct),
                ApplyTextEditorEditsAsync = (req, ct) => HandleApplyTextEditorEditsAsync(createdSession, req, ct),
                ShowTextDocumentAsync = (req, ct) => HandleShowTextDocumentAsync(createdSession, req, ct),
                OpenDocumentAsync = (req, ct) => HandleOpenDocumentAsync(createdSession, req, ct),
                SaveDocumentAsync = (uri, ct) => HandleSaveDocumentAsync(createdSession, uri, ct),
                SetSelectionsAsync = (req, ct) => HandleSetSelectionsAsync(createdSession, req, ct),
                ExecuteWorkbenchCommandAsync = (req, ct) => HandleExecuteWorkbenchCommandAsync(createdSession, req, ct),
                ShowQuickPickAsync = (session, ct) => HandleShowQuickPickAsync(createdSession, session, ct),
                ShowInputBoxAsync = (session, ct) => HandleShowInputBoxAsync(createdSession, session, ct),
                CreateOrUpdateQuickInputAsync = (handle, state, ct) => HandleCreateOrUpdateQuickInputAsync(createdSession, handle, state, ct),
                DisposeQuickInputAsync = (gen, sid, ct) => HandleDisposeQuickInputAsync(createdSession, gen, sid, ct),
                GitSetInputBoxAsync = (req, ct) => HandleGitSetInputBoxAsync(createdSession, req, ct),
                ExecuteGitActionAsync = (req, ct) => HandleExecuteGitActionAsync(createdSession, req, ct),
            };

            var initialConfig = Volatile.Read(ref latestConfigurationSnapshot);
            CollectInitialConfiguration(ref initialConfig);
            var initialGitState = Volatile.Read(ref latestGitStateSnapshot) ?? owner.CaptureExtensionGitStateSnapshot();

            var launchOptions = new ExtensionHostLaunchOptions
            {
                BridgeScriptPath = bundle.BridgeScriptPath,
                ExtHostScriptPath = bundle.ExtHostScriptPath,
                ExtensionPaths = chatProbe ? [] : extensionPaths,
                ChatStageBProbe = chatProbe,
                DevelopmentExtensionPaths = chatProbe ? options.ChatStageBExtensions : [],
                UiLocale = owner.DisplayLocale.EffectiveLanguage,
                Localizer = owner.Localizer,
                ManifestLocalizations = trustedNode.ToDictionary(static ext => Path.GetFullPath(ext.EntryDirectory), GetManifestLocalization, StringComparer.Ordinal),
                WorkspaceFolder = owner.WorkspaceFolderPath,
                IsWorkspaceTrusted = workspace.IsWorkspaceTrusted,
                RequiredCapabilities = [.. ExtensionHostCapabilities.CoreV2, ExtensionHostCapabilities.WorkspaceTrust],
                InitialConfiguration = initialConfig,
                InitialGitState = initialGitState,
                DataDirectory = hostDataDir,
                NodeExecutable = string.IsNullOrWhiteSpace(options.NodeExecutable) ? "node" : options.NodeExecutable!,
                Callbacks = callbacks,
            };

            var client = options.HostClientFactory is not null
                ? options.HostClientFactory(launchOptions)
                : new ExtensionHostClient(launchOptions);

            createdSession = new HostSession
            {
                Client = client,
                Generation = client.Generation,
                WorkspaceEpoch = workspace.WorkspaceEpoch,
                WorkspaceTrusted = workspace.IsWorkspaceTrusted,
                LoadedSignature = desiredSignature,
                BundleDirectory = bundle.Directory,
            };

            client.CommandRegistered += evt => OnHostCommandRegistered(createdSession, evt);
            client.CommandUnregistered += evt => OnHostCommandUnregistered(createdSession, evt);
            client.Disconnected += evt => OnHostDisconnected(createdSession, evt);
            client.StderrReceived += line => owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[stderr] {line}");
            AttachUiContributionBridge(createdSession);
            AttachLanguageAndDiagnosticsBridge(createdSession);
            AttachTerminalTestingDebugBridge(createdSession);

            owner.AppendOutputLine(
                Workbench.ExtensionHostOutputChannel,
                $"Starting extension host (generation=#{client.Generation}, node={launchOptions.NodeExecutable}, bundle={bundle.Directory}, extensions={extensionPaths.Length})...");

            try
            {
                var info = await client.StartAsync(cancellation).ConfigureAwait(false);
                owner.AppendOutputLine(
                    Workbench.ExtensionHostOutputChannel,
                    $"Extension host started (generation=#{info.Generation}, hostPid={info.HostPid}, bridgePid={info.BridgePid}, node=v{info.NodeVersion}, protocol=v{info.ProtocolVersion}, nodePath={client.ResolvedNodeExecutable ?? launchOptions.NodeExecutable}).");
            }
            catch (Exception ex)
            {
                createdSession.Stopping = true;
                ResetUiContributionsForGeneration(createdSession.Generation);
                ResetLanguageAndDiagnosticsForGeneration(createdSession.Generation);
                ResetTerminalTestingDebugForGeneration(createdSession.Generation);
                if (!string.IsNullOrWhiteSpace(client.ResolvedNodeExecutable))
                {
                    owner.AppendOutputLine(
                        Workbench.ExtensionHostOutputChannel,
                        $"Resolved Node.js executable: {client.ResolvedNodeExecutable}");
                }
                var capturedStderr = client.LastStderr.Trim();
                if (!string.IsNullOrWhiteSpace(capturedStderr) &&
                    !ex.Message.Contains(capturedStderr, StringComparison.Ordinal))
                {
                    owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[stderr] {capturedStderr}");
                }
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
                SetHostError(owner.L("extensionHost.startFailed", ex.Message));
                owner.NotifyExtensionRuntimeChanged();
                throw;
            }

            Volatile.Write(ref activeHost, createdSession);
            ClearHostError();
            owner.NotifyExtensionRuntimeChanged();
            return createdSession;
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task StopHostLockedAsync(string? notice)
    {
        var old = Interlocked.Exchange(ref activeHost, null);
        if (old is null)
            return;

        old.Stopping = true;
        lock (old.StateLock)
        {
            old.DynamicCommands.Clear();
            old.PublishedEditors.Clear();
            old.MirroredBySessionId.Clear();
            old.MirroredByUriKey.Clear();
            old.ActiveEditorId = null;
        }

        try
        {
            await old.Client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore teardown errors; process cleanup already ran.
        }

        owner.CancelQuickPicksForGeneration(old.Generation);
        GetQuickInputUiAdapter()?.CancelQuickInputsForGeneration(old.Generation);
        owner.ReleaseHostOnlyDocumentLeases();
        ResetUiContributionsForGeneration(old.Generation);
        ResetLanguageAndDiagnosticsForGeneration(old.Generation);
        ResetTerminalTestingDebugForGeneration(old.Generation);
        lock (statusLock)
        {
            lastHostNotice = notice;
        }
        if (!string.IsNullOrWhiteSpace(notice))
            owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, notice);
        owner.NotifyExtensionRuntimeChanged();
    }

    private void OnHostCommandRegistered(HostSession session, ExtensionCommandRegistrationEvent evt)
    {
        if (evt.Generation != session.Generation || session.Stopping ||
            (Volatile.Read(ref activeHost) != session && !IsLiveNativeSession(session)))
            return;

        lock (session.StateLock)
            session.DynamicCommands.Add(evt.Command);
        owner.NotifyExtensionRuntimeChanged();
    }

    private void OnHostCommandUnregistered(HostSession session, ExtensionCommandRegistrationEvent evt)
    {
        if (evt.Generation != session.Generation || session.Stopping ||
            (Volatile.Read(ref activeHost) != session && !IsLiveNativeSession(session)))
            return;

        lock (session.StateLock)
            session.DynamicCommands.Remove(evt.Command);
        owner.NotifyExtensionRuntimeChanged();
    }

    private void OnHostDisconnected(HostSession session, ExtensionHostDisconnectedEvent evt)
    {
        if (evt.Generation != session.Generation)
            return;

        bool wasActive = Interlocked.CompareExchange(ref activeHost, null, session) == session;
        session.Stopping = true;
        lock (session.StateLock)
        {
            session.DynamicCommands.Clear();
            session.PublishedEditors.Clear();
            session.MirroredBySessionId.Clear();
            session.MirroredByUriKey.Clear();
            session.ActiveEditorId = null;
        }

        if (wasActive && !disposed)
        {
            owner.CancelQuickPicksForGeneration(evt.Generation);
            GetQuickInputUiAdapter()?.CancelQuickInputsForGeneration(evt.Generation);
            owner.ReleaseHostOnlyDocumentLeases();
            ResetUiContributionsForGeneration(evt.Generation);
            ResetLanguageAndDiagnosticsForGeneration(evt.Generation);
            ResetTerminalTestingDebugForGeneration(evt.Generation);
            SetHostError(owner.L("extrt.hostDisconnectedGeneration", evt.Generation, evt.Reason));
            owner.NotifyExtensionRuntimeChanged();
        }
    }

    internal void InvalidateHostBundleCache() =>
        Volatile.Write(ref cachedHostBundle, null);

    private (ExtensionHostBundleLocation? Bundle, string? Reason) ResolveHostBundle()
    {
        if (options.DisableExtensionHost)
        return (null, owner.L("extensionHost.stopDisabled"));

        string? explicitDir = options.ExtensionHostDirectory;
        string? envDir = string.IsNullOrWhiteSpace(explicitDir)
            ? Environment.GetEnvironmentVariable("AWACODE_EXTHOST_DIR")
            : null;
        string? workspaceFolder = string.IsNullOrWhiteSpace(explicitDir)
            ? owner.WorkspaceFolderPath
            : null;

        var cached = Volatile.Read(ref cachedHostBundle);
        if (cached is not null &&
            string.Equals(cached.ExplicitDir, explicitDir, StringComparison.Ordinal) &&
            string.Equals(cached.EnvDir, envDir, StringComparison.Ordinal) &&
            string.Equals(cached.WorkspaceFolderPath, workspaceFolder, StringComparison.Ordinal))
        {
            return (cached.Bundle, cached.Reason);
        }

        ExtensionHostBundleLocation? resolvedBundle = null;
        string? resolvedReason = null;

        if (!ExtensionHostLocator.TryLocate(out var location, explicitDir) || location is null)
        {
            resolvedReason = owner.L("extensionHost.notBuilt");
        }
        else if (string.IsNullOrWhiteSpace(explicitDir) &&
                 !string.IsNullOrWhiteSpace(workspaceFolder) &&
                 ExtensionTrustStore.IsPathWithin(location.Directory, workspaceFolder!))
        {
            // Security invariant: never auto-resolve an executable host from inside the opened workspace folder
            // unless the user/caller explicitly configured --ext-host-dir / AWACODE_EXTHOST_DIR.
            resolvedReason = owner.L("extensionHost.blockedWorkspace", location.Directory);
        }
        else
        {
            resolvedBundle = location;
        }

        Volatile.Write(
            ref cachedHostBundle,
            new CachedHostBundleResolution(explicitDir, envDir, workspaceFolder, resolvedBundle, resolvedReason));
        return (resolvedBundle, resolvedReason);
    }

    private static string ComputeSignature(IReadOnlyList<InstalledExtensionDescriptor> extensions)
    {
        if (extensions.Count == 0)
            return "";
        return string.Join(
            "|",
            extensions
                .OrderBy(static e => e.ExtensionId, StringComparer.OrdinalIgnoreCase)
                .Select(static e => $"{e.ExtensionId.ToLowerInvariant()}@{e.PackageSha256.ToLowerInvariant()}@{Path.GetFullPath(e.EntryDirectory)}"));
    }

    private Task EnqueueHostSync(HostSession host, Func<CancellationToken, Task> work)
    {
        lock (host.StateLock)
        {
            if (host.Stopping)
                return Task.CompletedTask;

            var prev = host.SyncTail;
            var next = RunQueuedStepAsync(prev, host, work);
            host.SyncTail = next;
            return next;
        }
    }

    private static async Task RunQueuedStepAsync(Task previous, HostSession host, Func<CancellationToken, Task> work)
    {
        try { await previous.ConfigureAwait(false); } catch { }
        if (host.Stopping || !host.Client.IsConnected)
            return;

        await host.SyncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (host.Stopping || !host.Client.IsConnected)
                return;
            await work(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            host.SyncGate.Release();
        }
    }

    private static async Task FlushHostSyncAsync(HostSession host, CancellationToken cancellation)
    {
        Task tail;
        lock (host.StateLock)
            tail = host.SyncTail;
        await tail.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private Task SyncWorkbenchStateAsync(HostSession host, CancellationToken cancellation)
    {
        // Native hosts that declare documentSync "none" get no document/editor mirroring.
        if (host.Kind == ExtensionHostKind.Native && host.DocumentSync == "none")
            return Task.CompletedTask;

        var step = EnqueueHostSync(host, ct => SyncWorkbenchStateCoreAsync(host, ct));
        return step.WaitAsync(cancellation);
    }

    private sealed record DesiredDocumentSnapshot(
        EditorSession Session,
        Uri CanonicalUri,
        string CanonicalKey,
        string LanguageId,
        string NormalizedText,
        string Eol,
        bool IsDirty,
        bool IsReadOnly,
        int WorkingCopyVersion,
        int ArcVersion);

    private sealed record DesiredEditorSnapshot(
        EditorTab Tab,
        EditorSession Session,
        Uri CanonicalUri,
        string CanonicalKey,
        int ViewColumn,
        IReadOnlyList<ExtensionSelection> Selections,
        IReadOnlyList<CoreTextRange> VisibleRanges);

    private sealed record DesiredWorkbenchSnapshot(
        IReadOnlyList<DesiredDocumentSnapshot> Documents,
        IReadOnlyList<DesiredEditorSnapshot> Editors,
        string? ActiveEditorId);

    private async Task SyncWorkbenchStateCoreAsync(HostSession host, CancellationToken cancellation)
    {
        if (host.Stopping || !host.Client.IsConnected)
            return;

        var desired = FilterForHost(host, await owner.InvokeOnUiAsync(() => CaptureDesiredWorkbenchSnapshot(), cancellation).ConfigureAwait(false));
        if (host.Client.Info?.SupportsCapability(ExtensionHostCapabilities.EditorTabs) == true)
        {
            var groups = await owner.InvokeOnUiAsync(owner.CaptureExtensionTabs, cancellation).ConfigureAwait(false);
            await host.Client.SyncEditorTabsAsync(writer => Workbench.WriteExtensionTabs(writer, groups), cancellation).ConfigureAwait(false);
        }

        List<string> removedEditors = [];
        List<(MirroredDocumentState State, bool ReplacedByNewSession)> removedDocs = [];
        List<DesiredDocumentSnapshot> addedDocs = [];
        List<DesiredEditorSnapshot> addedEditors = [];
        Dictionary<string, int> movedEditorColumns = new(StringComparer.Ordinal);
        string? currentPublishedActive;

        lock (host.StateLock)
        {
            var desiredSessionIds = desired.Documents.Select(static d => d.Session.SessionId).ToHashSet();
            var desiredEditorById = desired.Editors.ToDictionary(static e => e.Tab.EditorId, StringComparer.Ordinal);

            foreach (var existing in host.PublishedEditors.Values)
            {
                if (!desiredEditorById.TryGetValue(existing.EditorId, out var desiredEditor) ||
                    desiredEditor.Session.SessionId != existing.Session.SessionId)
                {
                    removedEditors.Add(existing.EditorId);
                }
                else if (desiredEditor.ViewColumn != existing.ViewColumn)
                {
                    movedEditorColumns[existing.EditorId] = desiredEditor.ViewColumn;
                }
            }

            foreach (var existingDoc in host.MirroredBySessionId.Values)
            {
                if (!desiredSessionIds.Contains(existingDoc.Session.SessionId))
                {
                    bool replaced = desired.Documents.Any(d => d.CanonicalKey == existingDoc.CanonicalKey);
                    removedDocs.Add((existingDoc, replaced));
                }
            }

            foreach (var doc in desired.Documents)
            {
                if (!host.MirroredBySessionId.ContainsKey(doc.Session.SessionId))
                    addedDocs.Add(doc);
            }

            foreach (var ed in desired.Editors)
            {
                if (!host.PublishedEditors.TryGetValue(ed.Tab.EditorId, out var existing) ||
                    existing.Session.SessionId != ed.Session.SessionId)
                {
                    addedEditors.Add(ed);
                }
            }

            currentPublishedActive = host.ActiveEditorId;
        }

        // If any active editor is being removed or desired active changed, compute tri-state ActiveEditorChange.
        ExtensionActiveEditorChange activeChange;
        if (string.Equals(desired.ActiveEditorId, currentPublishedActive, StringComparison.Ordinal))
        {
            activeChange = ExtensionActiveEditorChange.Unchanged;
        }
        else if (desired.ActiveEditorId is null)
        {
            activeChange = ExtensionActiveEditorChange.Clear;
        }
        else
        {
            activeChange = ExtensionActiveEditorChange.Set(desired.ActiveEditorId);
        }

        bool hasStructuralDelta =
            removedEditors.Count > 0 ||
            removedDocs.Count > 0 ||
            addedDocs.Count > 0 ||
            addedEditors.Count > 0 ||
            activeChange.IsSpecified;

        if (hasStructuralDelta)
        {
            // Bridge processes removedEditors -> removedDocuments -> addedDocuments -> addedEditors -> newActiveEditor.
            var delta = new ExtensionDocumentsAndEditorsDelta
            {
                RemovedEditors = removedEditors.Count > 0 ? removedEditors : null,
                RemovedDocuments = removedDocs.Count > 0 ? removedDocs.Select(static r => r.State.CanonicalUri).ToArray() : null,
                AddedDocuments = addedDocs.Count > 0
                    ? addedDocs.Select(static d => new ExtensionDocumentOpenData(
                        d.CanonicalUri,
                        d.LanguageId,
                        VersionId: 1,
                        d.NormalizedText,
                        d.Eol,
                        d.IsDirty,
                        Encoding: "utf8",
                        IsReadonly: d.IsReadOnly)).ToArray()
                    : null,
                AddedEditors = addedEditors.Count > 0
                    ? addedEditors.Select(static e => new ExtensionTextEditorAddData(
                        e.Tab.EditorId,
                        e.CanonicalUri,
                        e.Selections,
                        e.VisibleRanges,
                        e.ViewColumn)).ToArray()
                    : null,
                ActiveEditor = activeChange,
            };

            await host.Client.SyncDocumentsAndEditorsDeltaAsync(delta, cancellation).ConfigureAwait(false);

            lock (host.StateLock)
            {
                foreach (var id in removedEditors)
                    host.PublishedEditors.Remove(id);

                foreach (var (removedDoc, _) in removedDocs)
                {
                    host.MirroredBySessionId.Remove(removedDoc.Session.SessionId);
                    if (host.MirroredByUriKey.TryGetValue(removedDoc.CanonicalKey, out var currentByKey) &&
                        currentByKey.Session.SessionId == removedDoc.Session.SessionId)
                    {
                        host.MirroredByUriKey.Remove(removedDoc.CanonicalKey);
                    }
                }

                foreach (var added in addedDocs)
                {
                    var state = new MirroredDocumentState(host.Generation, added.Session, added.CanonicalUri, added.CanonicalKey)
                    {
                        NextMirrorVersion = 1,
                        ConfirmedMirrorVersion = 1,
                        ConfirmedWorkingCopyVersion = added.WorkingCopyVersion,
                        ConfirmedArcVersion = added.ArcVersion,
                        ConfirmedExtent = MirrorExtent.FromText(added.NormalizedText),
                    };
                    host.MirroredBySessionId[added.Session.SessionId] = state;
                    host.MirroredByUriKey[added.CanonicalKey] = state;
                }

                foreach (var added in addedEditors)
                {
                    host.PublishedEditors[added.Tab.EditorId] = new PublishedEditorRecord(
                        added.Tab.EditorId,
                        added.Tab,
                        added.Session,
                        added.CanonicalUri,
                        added.CanonicalKey,
                        added.ViewColumn);
                }

                if (activeChange.IsSpecified)
                    host.ActiveEditorId = activeChange.EditorId;
            }
        }

        if (movedEditorColumns.Count > 0)
        {
            await host.Client.SyncEditorPositionsAsync(movedEditorColumns, cancellation).ConfigureAwait(false);
            lock (host.StateLock)
            {
                foreach (var (editorId, column) in movedEditorColumns)
                {
                    if (host.PublishedEditors.TryGetValue(editorId, out var existing))
                        host.PublishedEditors[editorId] = existing with { ViewColumn = column };
                }
            }
        }
    }

    /// <summary>Every live host that mirrors documents: the Node host plus native hosts with documentSync != none.</summary>
    private List<HostSession> DocumentSyncTargets()
    {
        var targets = new List<HostSession>(2);
        var node = Volatile.Read(ref activeHost);
        if (node is not null && !node.Stopping && node.Client.IsConnected)
            targets.Add(node);
        foreach (var native in SnapshotLiveNativeHosts())
        {
            if (native.DocumentSync != "none")
                targets.Add(native);
        }
        return targets;
    }

    /// <summary>Selector hosts only see documents of their languages plus the ones they opened themselves.</summary>
    private static DesiredWorkbenchSnapshot FilterForHost(HostSession host, DesiredWorkbenchSnapshot desired)
    {
        if (host.Kind != ExtensionHostKind.Native || host.DocumentSync == "all")
            return desired;

        HashSet<long> included;
        lock (host.StateLock)
        {
            included = desired.Documents
                .Where(d => host.DocumentSync == "selector" &&
                            (host.DocumentLanguages.Contains(d.LanguageId) ||
                             host.ExplicitDocumentKeys.Contains(d.CanonicalKey) ||
                             (host.DocumentSelectors.Count > 0 && MatchesSelector(host.DocumentSelectors, d.LanguageId, d.CanonicalUri))))
                .Select(static d => d.Session.SessionId)
                .ToHashSet();
        }

        var docs = desired.Documents.Where(d => included.Contains(d.Session.SessionId)).ToArray();
        var editors = desired.Editors.Where(e => included.Contains(e.Session.SessionId)).ToArray();
        var active = desired.ActiveEditorId is { } id && editors.Any(e => e.Tab.EditorId == id) ? id : null;
        return new DesiredWorkbenchSnapshot(docs, editors, active);
    }

    private static void MarkExplicitDocument(HostSession? host, Uri canonicalUri)
    {
        if (host is not { Kind: ExtensionHostKind.Native })
            return;
        lock (host.StateLock)
            host.ExplicitDocumentKeys.Add(WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri));
    }

    private DesiredWorkbenchSnapshot CaptureDesiredWorkbenchSnapshot()
    {
        var openSessions = owner.GetAllOpenSessions();
        var docs = new List<DesiredDocumentSnapshot>(openSessions.Count);
        foreach (var session in openSessions)
        {
            if (session.IsDisposed) continue;
            var wcSnap = session.Document.CaptureSnapshot();
            var eol = session.Buffer.EndOfLine;
            docs.Add(new DesiredDocumentSnapshot(
                session,
                session.CanonicalUri,
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(session.CanonicalUri),
                session.Buffer.LanguageId,
                wcSnap.Text,
                eol,
                wcSnap.Dirty,
                owner.IsSessionReadOnlyOnUi(session),
                wcSnap.Version,
                session.Buffer.Version));
        }

        var visibleTabs = owner.GetVisibleTabsWithColumns();
        var editors = new List<DesiredEditorSnapshot>(visibleTabs.Count);
        foreach (var (tab, viewColumn) in visibleTabs)
        {
            if (tab.Session.IsDisposed) continue;
            int lineCount = Math.Max(1, tab.Session.Buffer.LineCount);
            int lastCol = Math.Max(1, tab.Session.Buffer.GetLineMaxColumn(lineCount));
            var selections = tab.Selections.Count > 0
                ? tab.Selections.ToArray()
                : [ExtensionSelection.Collapsed(1, 1)];
            editors.Add(new DesiredEditorSnapshot(
                tab,
                tab.Session,
                tab.Session.CanonicalUri,
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(tab.Session.CanonicalUri),
                viewColumn,
                selections,
                [new CoreTextRange(1, 1, lineCount, lastCol)]));
        }

        var activeTab = owner.GetActiveVisibleTab();
        string? activeId = activeTab is not null && editors.Any(e => e.Tab.EditorId == activeTab.EditorId)
            ? activeTab.EditorId
            : null;

        return new DesiredWorkbenchSnapshot(docs, editors, activeId);
    }

    // ---- Reverse callbacks from Extension Host ----

    private async Task<ExtensionOpenDocumentResult> HandleOpenDocumentAsync(
        HostSession? host,
        ExtensionOpenDocumentRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return ExtensionOpenDocumentResult.Rejected("Stale extension host generation.");

        if (!request.Uri.IsFile)
            return ExtensionOpenDocumentResult.Rejected($"Only file:// documents are supported (got '{request.Uri.Scheme}').");

        var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(request.Uri);
        try
        {
            await owner.OpenDocumentLeaseAsync(canonicalUri, cancellation).ConfigureAwait(false);
            if (!IsCurrentHost(host, request.Generation))
                return ExtensionOpenDocumentResult.Rejected("Extension host disconnected while opening document.");

            MarkExplicitDocument(host, canonicalUri);
            await SyncWorkbenchStateAsync(host!, cancellation).ConfigureAwait(false);
            return ExtensionOpenDocumentResult.Opened(canonicalUri);
        }
        catch (Exception ex)
        {
            return ExtensionOpenDocumentResult.Rejected(ex.Message);
        }
    }

    private async Task<ExtensionShowTextDocumentResult> HandleShowTextDocumentAsync(
        HostSession? host,
        ExtensionShowTextDocumentRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return ExtensionShowTextDocumentResult.Rejected("Stale extension host generation.");

        if (!request.Uri.IsFile)
            return ExtensionShowTextDocumentResult.Rejected($"Only file:// documents are supported (got '{request.Uri.Scheme}').");

        var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(request.Uri);
        try
        {
            var tab = await owner.ShowDocumentFromExtensionAsync(
                canonicalUri,
                request.ViewColumn,
                request.PreserveFocus,
                request.Selection,
                cancellation).ConfigureAwait(false);

            if (!IsCurrentHost(host, request.Generation))
                return ExtensionShowTextDocumentResult.Rejected("Extension host disconnected before view publication.");

            // Publish document & editor delta (and any queued selection update from ShowDocumentFromExtensionAsync)
            // in strict FIFO order BEFORE returning editorId (extHostTextEditors.ts:85 invariant).
            MarkExplicitDocument(host, canonicalUri);
            await SyncWorkbenchStateAsync(host!, cancellation).ConfigureAwait(false);

            bool published;
            lock (host!.StateLock)
                published = host.PublishedEditors.ContainsKey(tab.EditorId);
            if (!published)
                return ExtensionShowTextDocumentResult.Rejected($"Editor '{tab.EditorId}' could not be published.");

            return ExtensionShowTextDocumentResult.Shown(tab.EditorId);
        }
        catch (Exception ex)
        {
            return ExtensionShowTextDocumentResult.Rejected(ex.Message);
        }
    }

    private async Task<bool> HandleSaveDocumentAsync(HostSession? host, Uri uri, CancellationToken cancellation)
    {
        if (host is null || !IsCurrentHost(host, host.Generation) || !uri.IsFile)
            return false;

        var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(uri);
        var saved = await owner.SaveDocumentFromExtensionAsync(canonicalUri, cancellation).ConfigureAwait(false);
        if (saved && IsCurrentHost(host, host.Generation))
            await FlushHostSyncAsync(host, cancellation).ConfigureAwait(false);
        return saved;
    }

    private async Task HandleSetSelectionsAsync(
        HostSession? host,
        ExtensionSetSelectionsRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return;

        PublishedEditorRecord? captured;
        lock (host!.StateLock)
            host.PublishedEditors.TryGetValue(request.EditorId, out captured);
        if (captured is null)
            return;

        var syncTask = await owner.InvokeOnUiAsync<Task?>(() =>
        {
            if (!IsCurrentHost(host, request.Generation))
                return null;

            var liveTab = owner.FindTabByEditorId(request.EditorId);
            if (liveTab is null ||
                !ReferenceEquals(liveTab, captured.Tab) ||
                !ReferenceEquals(liveTab.Session, captured.Session) ||
                liveTab.Session.IsDisposed ||
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(liveTab.Session.CanonicalUri) !=
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(request.DocumentUri))
            {
                return null;
            }

            var applied = liveTab.ApplySelections(request.Selections, source: "api");
            var copy = applied.ToArray();
            return EnqueueHostSync(host, async ct =>
            {
                if (!IsCurrentHost(host, request.Generation))
                    return;

                bool stillPublished;
                lock (host.StateLock)
                    stillPublished = host.PublishedEditors.ContainsKey(request.EditorId);
                if (!stillPublished)
                    return;

                await host.Client.SyncEditorPropertiesAsync(
                    request.EditorId,
                    new ExtensionEditorPropertiesChange { Selections = copy, SelectionSource = "api" },
                    ct).ConfigureAwait(false);
            });
        }, cancellation).ConfigureAwait(false);

        if (syncTask is not null)
            await syncTask.WaitAsync(cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionEditApplyResult> HandleApplyTextEditorEditsAsync(
        HostSession? host,
        ExtensionTextEditorEditRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return ExtensionEditApplyResult.Rejected("Stale extension host generation.");

        // Capture source editor identity BEFORE dispatching onto the UI queue so close+reopen is never accepted.
        PublishedEditorRecord? capturedEditor;
        MirroredDocumentState? capturedMirror;
        lock (host!.StateLock)
        {
            host.PublishedEditors.TryGetValue(request.EditorId, out capturedEditor);
            capturedMirror = capturedEditor is not null &&
                             host.MirroredBySessionId.TryGetValue(capturedEditor.Session.SessionId, out var m)
                ? m
                : null;
        }

        if (capturedEditor is null || capturedMirror is null)
            return ExtensionEditApplyResult.Rejected($"Source editor '{request.EditorId}' is no longer open.");

        var coreEdits = request.Edits
            .Select(static e => new WorkspaceTextEdit(
                new OneBasedRange(e.Range.StartLineNumber, e.Range.StartColumn, e.Range.EndLineNumber, e.Range.EndColumn),
                e.Text,
                e.ForceMoveMarkers))
            .ToArray();

        var coreRequest = WorkspaceEditRequest.FromTextEditorEdit(
            windowId,
            request.EditorId,
            request.DocumentUri,
            request.DocumentVersionId,
            coreEdits,
            undoStopBefore: request.UndoStopBefore,
            undoStopAfter: request.UndoStopAfter,
            setEndOfLine: MapEol(request.SetEndOfLine),
            source: "textEditor.edit");

        var capturedMirrors = new Dictionary<string, MirroredDocumentState>(StringComparer.Ordinal)
        {
            [capturedMirror.CanonicalKey] = capturedMirror,
        };

        return await ExecuteEditTransactionOnUiAndConfirmAsync(
            host,
            request.Generation,
            coreRequest,
            capturedMirrors,
            capturedEditor,
            cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionEditApplyResult> HandleApplyWorkspaceEditAsync(
        HostSession? host,
        ExtensionWorkspaceEditRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return ExtensionEditApplyResult.Rejected("Stale extension host generation.");

        if (request.HasUnsupportedOperations)
        {
            var detail = string.Join("; ", request.UnsupportedOperations.Select(static u => $"{u.Kind}: {u.Detail}"));
            return ExtensionEditApplyResult.Rejected($"Unsupported workspace edit operations: {detail}");
        }

        // Until native per-edit confirmation UX exists, reject the entire batch atomically
        // whenever any entry carries MetadataNeedsConfirmation = true.
        if (request.TextEdits.Any(static e => e.MetadataNeedsConfirmation))
        {
            var labels = request.TextEdits
                .Where(static e => e.MetadataNeedsConfirmation)
                .Select(static e => string.IsNullOrWhiteSpace(e.MetadataLabel) ? e.Uri.AbsoluteUri : e.MetadataLabel!)
                .Distinct(StringComparer.Ordinal);
            return ExtensionEditApplyResult.Rejected(
                $"Workspace edit requires explicit user confirmation (not supported): {string.Join(", ", labels)}");
        }

        // Capture mirrored session bindings at callback arrival time (before UI dispatch).
        var capturedMirrors = new Dictionary<string, MirroredDocumentState>(StringComparer.Ordinal);
        PublishedEditorRecord? capturedSourceEditor = null;

        lock (host!.StateLock)
        {
            if (!string.IsNullOrWhiteSpace(request.SourceEditorId))
                host.PublishedEditors.TryGetValue(request.SourceEditorId, out capturedSourceEditor);

            foreach (var edit in request.TextEdits)
            {
                var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(edit.Uri);
                if (host.MirroredByUriKey.TryGetValue(key, out var mirror))
                    capturedMirrors[key] = mirror;
            }
        }

        // Validate consistent SetEndOfLine if any text edit specifies NewEol.
        ExtensionEndOfLine? effectiveEol = request.SetEndOfLine;
        foreach (var edit in request.TextEdits)
        {
            if (edit.NewEol.HasValue)
            {
                if (effectiveEol.HasValue && effectiveEol.Value != edit.NewEol.Value)
                    return ExtensionEditApplyResult.Rejected("Conflicting end-of-line requests in workspace edit batch.");
                effectiveEol = edit.NewEol.Value;
            }
        }

        string? undoGroupId = request.UndoRedoGroupId?.ToString();
        var operations = new List<WorkspaceEditOperation>(request.TextEdits.Count + request.UnsupportedOperations.Count);
        foreach (var unsupported in request.UnsupportedOperations)
        {
            operations.Add(WorkspaceEditOperation.Unsupported(
                MapUnsupportedKind(unsupported.Kind),
                null,
                unsupported.Detail));
        }

        foreach (var edit in request.TextEdits)
        {
            var textEdit = new WorkspaceTextEdit(
                new OneBasedRange(edit.Range.StartLineNumber, edit.Range.StartColumn, edit.Range.EndLineNumber, edit.Range.EndColumn),
                edit.Text,
                edit.ForceMoveMarkers);
            operations.Add(WorkspaceEditOperation.Text(
                new WorkspaceTextEditEntry(edit.Uri, textEdit, edit.VersionId, undoGroupId)));
        }

        var coreRequest = new WorkspaceEditRequest
        {
            WindowId = windowId,
            Operations = operations,
            SourceEditorId = request.SourceEditorId,
            SourceResource = capturedSourceEditor?.CanonicalUri,
            UndoStopBefore = request.UndoStopBefore ?? true,
            UndoStopAfter = request.UndoStopAfter ?? true,
            SetEndOfLine = MapEol(effectiveEol),
            Source = request.SourceEditorId is not null ? "textEditor.edit" : "workspace.applyEdit",
            UndoGroupId = undoGroupId,
            RequireExpectedVersion = request.SourceEditorId is not null,
        };

        return await ExecuteEditTransactionOnUiAndConfirmAsync(
            host,
            request.Generation,
            coreRequest,
            capturedMirrors,
            capturedSourceEditor,
            cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionEditApplyResult> ExecuteEditTransactionOnUiAndConfirmAsync(
        HostSession host,
        long requestGeneration,
        WorkspaceEditRequest coreRequest,
        Dictionary<string, MirroredDocumentState> capturedMirrors,
        PublishedEditorRecord? capturedEditor,
        CancellationToken cancellation)
    {
        var execution = await owner.InvokeOnUiAsync(() =>
        {
            // Re-verify generation on UI thread right before executing C's transaction.
            if (!IsCurrentHost(host, requestGeneration))
            {
                return WorkspaceEditExecutionResult.Rejected(
                    WorkspaceEditFailureReason.TargetDisposed,
                    $"Stale host generation {requestGeneration}.");
            }

            var resolver = new WorkbenchEditTargetResolver(owner, host, windowId, capturedMirrors, capturedEditor);
            return WorkspaceEditTransactionCoordinator.Execute(coreRequest, resolver);
        }, cancellation).ConfigureAwait(false);

        if (!execution.Applied)
        {
            if (execution.RequiresResync && execution.FailedResource is not null && IsCurrentHost(host, requestGeneration))
                await ResyncDocumentAsync(host, execution.FailedResource, cancellation).ConfigureAwait(false);

            return ExtensionEditApplyResult.Rejected(execution.Message ?? execution.FailureReason.ToString());
        }

        if (execution.Changed)
        {
            if (!IsCurrentHost(host, requestGeneration))
                return ExtensionEditApplyResult.Rejected("Extension host disconnected before mirror confirmation.");

            // Wait for the incremental change queued by EditorSession.ContentChanged to be confirmed by the host.
            await FlushHostSyncAsync(host, cancellation).ConfigureAwait(false);
        }

        return ExtensionEditApplyResult.Succeeded;
    }

    private async Task ResyncDocumentAsync(HostSession host, Uri resource, CancellationToken cancellation)
    {
        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(resource);
        var queued = await owner.InvokeOnUiAsync(() =>
        {
            if (!IsCurrentHost(host, host.Generation))
                return false;
            var live = owner.FindOpenSessionByUri(resource);
            lock (host.StateLock)
            {
                if (!host.MirroredByUriKey.TryGetValue(key, out var state) || state.Session.IsDisposed ||
                    !ReferenceEquals(live, state.Session)) return false;
                QueueDocumentChange(host, state, null);
                state.Changes.Seal();
                return true;
            }
        }, cancellation).ConfigureAwait(false);
        if (queued) await FlushHostSyncAsync(host, cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionWorkbenchCommandResult> HandleExecuteWorkbenchCommandAsync(
        HostSession? host,
        ExtensionWorkbenchCommandRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return ExtensionWorkbenchCommandResult.Unhandled("Stale extension host generation.");

        if (request.Command is "vscode.diff" or "awacode.closeExtensionTabs" or
            "workbench.action.lockEditorGroup" or "workbench.action.unlockEditorGroup")
        {
            var result = await owner.ExecuteExtensionTabCommandAsync(request, () => IsCurrentHost(host, request.Generation), cancellation).ConfigureAwait(false);
            if (result.Handled && IsCurrentHost(host, request.Generation))
                await SyncWorkbenchStateAsync(host!, cancellation).ConfigureAwait(false);
            return result;
        }

        if (request.Command is "_setContext" or "setContext")
        {
            bool applied = await owner.InvokeOnUiAsync(() => IsCurrentHost(host, request.Generation) &&
                owner.SetExtensionContextOnUi(request.Generation, request.Arguments), cancellation).ConfigureAwait(false);
            return applied ? ExtensionWorkbenchCommandResult.Ok() : ExtensionWorkbenchCommandResult.Unhandled("Invalid extension context");
        }

        if (string.Equals(request.Command, "workbench.action.files.save", StringComparison.Ordinal))
        {
            var activeUri = await owner.InvokeOnUiAsync(() => owner.ActiveDocument is { } d ? new Uri(Path.GetFullPath(d.Path)) : null, cancellation)
                .ConfigureAwait(false);
            if (activeUri is null)
                return ExtensionWorkbenchCommandResult.Ok(false);
            var saved = await HandleSaveDocumentAsync(host, activeUri, cancellation).ConfigureAwait(false);
            return ExtensionWorkbenchCommandResult.Ok(saved);
        }

        var (handled, layoutChanged, contentChanged, reason) = await owner
            .ExecuteExtensionWorkbenchCommandViaPlatformAsync(request.Command, request.Arguments, cancellation)
            .ConfigureAwait(false);

        if (!handled)
            return ExtensionWorkbenchCommandResult.Unhandled(reason ?? $"Unsupported workbench command '{request.Command}'.");

        if (IsCurrentHost(host, request.Generation))
        {
            if (layoutChanged)
                await SyncWorkbenchStateAsync(host!, cancellation).ConfigureAwait(false);
            if (contentChanged)
                await FlushHostSyncAsync(host!, cancellation).ConfigureAwait(false);
        }

        return ExtensionWorkbenchCommandResult.Ok();
    }

    private async Task HandleGitSetInputBoxAsync(
        HostSession? host,
        ExtensionGitSetInputBoxRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return;

        await owner.InvokeOnUiAsync(() =>
        {
            if (!IsCurrentHost(host, request.Generation))
                return false;
            owner.SetGitCommitMessageFromExtensionOnUi(request.RootPath, request.Value);
            return true;
        }, cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionGitActionResult> HandleExecuteGitActionAsync(
        HostSession? host,
        ExtensionGitActionRequest request,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, request.Generation))
            return ExtensionGitActionResult.Fail("Stale extension host generation.");

        return await owner.ExecuteExtensionGitActionAsync(request, cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionQuickPickResult> HandleShowQuickPickAsync(
        HostSession? host,
        ExtensionQuickPickSession session,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, session.Generation))
            return ExtensionQuickPickResult.Cancelled;

        return await owner.ShowQuickPickAsync(session, cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionInputBoxResult> HandleShowInputBoxAsync(
        HostSession? host,
        ExtensionInputBoxSession session,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, session.Generation))
            return ExtensionInputBoxResult.Cancelled;

        var adapter = GetQuickInputUiAdapter()
            ?? throw new ExtensionHostBridgeException("UNSUPPORTED_HOST_CALLBACK", "No QuickInput UI adapter is attached for ShowInputBoxAsync.");

        return await adapter.ShowInputBoxAsync(session, cancellation).ConfigureAwait(false);
    }

    private async Task HandleCreateOrUpdateQuickInputAsync(
        HostSession? host,
        ExtensionQuickInputSessionHandle handle,
        ExtensionQuickInputSessionState state,
        CancellationToken cancellation)
    {
        if (!IsCurrentHost(host, state.Generation))
            return;

        var adapter = GetQuickInputUiAdapter()
            ?? throw new ExtensionHostBridgeException("UNSUPPORTED_HOST_CALLBACK", "No QuickInput UI adapter is attached for CreateOrUpdateQuickInputAsync.");

        await adapter.CreateOrUpdateQuickInputAsync(handle, state, cancellation).ConfigureAwait(false);
    }

    private async Task HandleDisposeQuickInputAsync(
        HostSession? host,
        long generation,
        int sessionId,
        CancellationToken cancellation)
    {
        var adapter = GetQuickInputUiAdapter();
        if (adapter is null)
            return;

        await adapter.DisposeQuickInputAsync(generation, sessionId, cancellation).ConfigureAwait(false);
    }

    private bool IsCurrentHost(HostSession? host, long generation) =>
        !disposed
        && host is not null
        && !host.Stopping
        && host.Generation == generation
        && (Volatile.Read(ref activeHost) == host || IsLiveNativeSession(host))
        && host.Client.IsConnected;

    private void SetHostError(string message)
    {
        bool changed;
        lock (statusLock)
        {
            changed = !string.Equals(lastHostError, message, StringComparison.Ordinal);
            lastHostError = message;
        }

        if (changed && !string.IsNullOrWhiteSpace(message))
            owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, message);
    }

    private void ClearHostError()
    {
        lock (statusLock)
        {
            lastHostError = null;
            lastHostNotice = null;
        }
    }

    private static IReadOnlyList<TextDocumentContentChange> ConvertChanges(IReadOnlyList<EditorDocumentContentChange> changes)
    {
        if (changes.Count == 0)
            return [];
        var result = new TextDocumentContentChange[changes.Count];
        for (int i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            result[i] = new TextDocumentContentChange(
                new CoreTextRange(c.Range.StartLineNumber, c.Range.StartColumn, c.Range.EndLineNumber, c.Range.EndColumn),
                c.RangeOffset,
                c.RangeLength,
                c.Text);
        }
        return result;
    }

    private static WorkspaceEditEndOfLine? MapEol(ExtensionEndOfLine? eol) => eol switch
    {
        ExtensionEndOfLine.LF => WorkspaceEditEndOfLine.Lf,
        ExtensionEndOfLine.CRLF => WorkspaceEditEndOfLine.Crlf,
        _ => null,
    };

    private static ArcEndOfLineSequence? MapArcEol(WorkspaceEditEndOfLine? eol) => eol switch
    {
        WorkspaceEditEndOfLine.Lf => ArcEndOfLineSequence.LF,
        WorkspaceEditEndOfLine.Crlf => ArcEndOfLineSequence.CRLF,
        _ => null,
    };

    private static WorkspaceEditOperationKind MapUnsupportedKind(string kind) => kind switch
    {
        "fileEdit" => WorkspaceEditOperationKind.ResourceCreate,
        "cellEdit" => WorkspaceEditOperationKind.NotebookCellEdit,
        "snippetEdit" => WorkspaceEditOperationKind.SnippetTextEdit,
        "steppedSequence" => WorkspaceEditOperationKind.StagedEdit,
        _ => WorkspaceEditOperationKind.Unsupported,
    };

    private static WorkspaceEditFailureReason MapArcFailure(EditorDocumentEditFailureReason reason) => reason switch
    {
        EditorDocumentEditFailureReason.None => WorkspaceEditFailureReason.None,
        EditorDocumentEditFailureReason.Disposed => WorkspaceEditFailureReason.TargetDisposed,
        EditorDocumentEditFailureReason.ReadOnly => WorkspaceEditFailureReason.ReadOnly,
        EditorDocumentEditFailureReason.VersionMismatch => WorkspaceEditFailureReason.VersionMismatch,
        EditorDocumentEditFailureReason.InvalidRange => WorkspaceEditFailureReason.InvalidRange,
        EditorDocumentEditFailureReason.SurrogatePairBoundary => WorkspaceEditFailureReason.SurrogatePairBoundary,
        EditorDocumentEditFailureReason.OverlappingRanges => WorkspaceEditFailureReason.OverlappingRanges,
        EditorDocumentEditFailureReason.InvalidText => WorkspaceEditFailureReason.InvalidText,
        EditorDocumentEditFailureReason.InvalidEndOfLine => WorkspaceEditFailureReason.InvalidEndOfLine,
        _ => WorkspaceEditFailureReason.CommitFailed,
    };

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;
        await StopAllNativeHostsAsync().ConfigureAwait(false);
        await StopHostAsync(null).ConfigureAwait(false);
        if (ownsManager && manager is IDisposable disposableManager)
            disposableManager.Dispose();
        lifecycleGate.Dispose();
        nativeLifecycleGate.Dispose();
    }

    private sealed class WorkbenchEditTargetResolver(
        Workbench owner,
        HostSession host,
        string windowId,
        Dictionary<string, MirroredDocumentState> capturedMirrors,
        PublishedEditorRecord? capturedEditor) : IWorkspaceEditTargetResolver
    {
        public IWorkspaceEditDocument? ResolveByUri(Uri canonicalUri)
        {
            var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonicalUri);
            if (!capturedMirrors.TryGetValue(key, out var capturedMirror))
                return null;

            return CreateAdapterIfLive(capturedMirror);
        }

        public IWorkspaceEditDocument? ResolveByEditorId(string editorId)
        {
            if (capturedEditor is null || !string.Equals(capturedEditor.EditorId, editorId, StringComparison.Ordinal))
                return null;

            var liveTab = owner.FindTabByEditorId(editorId);
            if (liveTab is null || !ReferenceEquals(liveTab, capturedEditor.Tab))
                return null;

            if (!capturedMirrors.TryGetValue(capturedEditor.CanonicalKey, out var capturedMirror))
                return null;

            if (!ReferenceEquals(liveTab.Session, capturedMirror.Session))
                return null;

            return CreateAdapterIfLive(capturedMirror);
        }

        private IWorkspaceEditDocument? CreateAdapterIfLive(MirroredDocumentState capturedMirror)
        {
            if (host.Stopping || capturedMirror.HostGeneration != host.Generation)
                return null;

            MirroredDocumentState? currentMirror;
            lock (host.StateLock)
                host.MirroredBySessionId.TryGetValue(capturedMirror.Session.SessionId, out currentMirror);

            if (!ReferenceEquals(currentMirror, capturedMirror))
                return null;

            var liveSession = owner.FindOpenSessionByUri(capturedMirror.CanonicalUri);
            if (liveSession is null ||
                !ReferenceEquals(liveSession, capturedMirror.Session) ||
                liveSession.IsDisposed)
            {
                return null;
            }

            return new WorkbenchEditDocumentAdapter(owner, host, capturedMirror, liveSession, windowId);
        }
    }

    private sealed class WorkbenchEditDocumentAdapter(
        Workbench owner,
        HostSession host,
        MirroredDocumentState mirror,
        EditorSession session,
        string windowId) : IWorkspaceEditDocument
    {
        public Uri CanonicalUri => session.CanonicalUri;
        public string WindowId => windowId;
        public bool IsDisposed => session.IsDisposed || session.Buffer.IsDisposed;
        public bool IsWritable => !IsDisposed && !owner.IsSessionReadOnlyOnUi(session);

        public int HostMirrorVersion
        {
            get
            {
                lock (host.StateLock)
                    return mirror.ConfirmedMirrorVersion;
            }
        }

        public int WorkingCopyVersion => session.Document.Version;
        public int EditorDocumentVersion => session.Buffer.Version;

        public bool IsMirrorSynchronized
        {
            get
            {
                if (IsDisposed || host.Stopping || !host.Client.IsConnected)
                    return false;

                int confirmedMirror;
                int confirmedWc;
                int confirmedArc;
                int inFlight;
                lock (host.StateLock)
                {
                    confirmedMirror = mirror.ConfirmedMirrorVersion;
                    confirmedWc = mirror.ConfirmedWorkingCopyVersion;
                    confirmedArc = mirror.ConfirmedArcVersion;
                    inFlight = mirror.InFlightCount;
                }

                if (inFlight != 0 || confirmedMirror <= 0)
                    return false;
                if (confirmedWc != session.Document.Version || confirmedArc != session.Buffer.Version)
                    return false;

                return host.Client.TryGetMirroredDocumentVersion(session.CanonicalUri, out var hostVersion)
                    && hostVersion == confirmedMirror;
            }
        }

        public WorkspaceEditEndOfLine EndOfLine =>
            session.Buffer.EndOfLine == "\r\n" ? WorkspaceEditEndOfLine.Crlf : WorkspaceEditEndOfLine.Lf;

        public WorkspaceEditValidationResult ValidateBatch(WorkspaceEditDocumentBatch batch)
        {
            var arcBatch = ToArcBatch(batch);
            var validation = session.Buffer.ValidateEdits(arcBatch);
            return validation.IsValid
                ? WorkspaceEditValidationResult.Valid()
                : WorkspaceEditValidationResult.Invalid(
                    MapArcFailure(validation.FailureReason),
                    validation.Message ?? "Arc EditorDocument validation failed.",
                    validation.FailedEditIndex);
        }

        public WorkspaceEditCommitResult CommitBatch(WorkspaceEditDocumentBatch batch)
        {
            var arcBatch = ToArcBatch(batch);
            var result = session.Buffer.ApplyEdits(arcBatch);
            return new WorkspaceEditCommitResult(
                result.Applied,
                result.Changed,
                result.VersionBefore,
                result.VersionAfter,
                result.AlternativeVersionAfter,
                MapArcFailure(result.FailureReason),
                result.Message,
                result.FailedEditIndex);
        }

        public bool TryRollbackLastCommit() => !IsDisposed && session.Buffer.Undo();

        private static EditorDocumentEditBatch ToArcBatch(WorkspaceEditDocumentBatch batch)
        {
            var edits = new EditorDocumentEdit[batch.Edits.Count];
            for (int i = 0; i < batch.Edits.Count; i++)
            {
                var e = batch.Edits[i];
                edits[i] = new EditorDocumentEdit(
                    e.Range.StartLineNumber,
                    e.Range.StartColumn,
                    e.Range.EndLineNumber,
                    e.Range.EndColumn,
                    e.Text,
                    e.ForceMoveMarkers);
            }

            return new EditorDocumentEditBatch(batch.ExpectedArcVersion, edits)
            {
                UndoStopBefore = batch.UndoStopBefore,
                UndoStopAfter = batch.UndoStopAfter,
                SetEndOfLine = MapArcEol(batch.SetEndOfLine),
                Source = batch.Source,
                UndoGroupId = batch.UndoGroupId,
            };
        }
    }
}
