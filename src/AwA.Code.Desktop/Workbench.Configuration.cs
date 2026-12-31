using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Configuration;
using AwA.Code.Desktop.LanguageFeatures;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private IConfigurationService configuration = null!;
    private bool ownsConfigurationService;
    private ExtensionConfigurationSchemaSynchronizer? extensionConfigSchemaSync;
    private ExtensionLanguageAndGrammarSynchronizer? extensionLanguageGrammarSync;
    private ProfileKeybindingsWatcher? keybindingsWatcher;
    private readonly Lock hostConfigSyncLock = new();
    private Task hostConfigSyncTail = Task.CompletedTask;
    private WorkspaceConfigurationTarget activeWorkspaceTarget = EmptyWorkspaceConfigurationTarget.Instance;
    private long lastAppliedConfigGeneration = -1;
    private long lastAppliedConfigWorkspaceEpoch = -1;
    private int configurationDetached;

    public IConfigurationService Configuration => configuration;
    public ConfigurationSnapshot ConfigurationSnapshot => configuration.Snapshot;
    public IReadOnlyList<ConfigurationDiagnostic> ConfigurationDiagnostics => configuration.Diagnostics;
    public bool IsWorkspaceTrusted => configuration.IsWorkspaceTrusted;
    public string UserSettingsFilePath => Path.Combine(ProfileDirectory, "settings.json");
    public UserKeybindingsFileChange? LatestUserKeybindingsChange => keybindingsWatcher?.LatestChange;

    public event Action<ConfigurationChangeEvent>? ConfigurationChanged;
    public event Action<IReadOnlyList<ConfigurationDiagnostic>>? ConfigurationDiagnosticsChanged;
    public event Action<UserKeybindingsFileChange>? UserKeybindingsFileChanged;

    public T? GetConfigurationValue<T>(
        string key,
        Uri? resourceUri = null,
        string? languageId = null,
        T? fallback = default) =>
        configuration.Get(key, resourceUri, languageId, fallback);

    public ConfigurationInspectionResult InspectConfiguration(
        string key,
        Uri? resourceUri = null,
        string? languageId = null) =>
        configuration.Inspect(key, resourceUri, languageId);

    public async Task<ConfigurationSnapshot> ReloadConfigurationAsync(CancellationToken cancellation = default)
    {
        if (!WindowScope.IsActive)
            return configuration.Snapshot;

        var expectedEpoch = WorkspaceEpoch;
        var snapshot = await configuration.ReloadAsync(cancellation).ConfigureAwait(false);
        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return snapshot;

        var hostSnap = ProjectHostConfigurationSnapshot(snapshot);
        extensions.SetConfigurationSnapshot(hostSnap);
        await EnqueueHostConfigurationSyncAsync(hostSnap, hostChange: null, expectedEpoch, cancellation).ConfigureAwait(false);

        if (uiDispatcher.IsAlive)
        {
            var uiEpoch = uiDispatcher.CurrentEpoch;
            try
            {
                await InvokeOnUiForEpochAsync(
                    uiEpoch,
                    () =>
                    {
                        ApplyConfigurationToUiOnUiThread(snapshot, change: null, forceApplyWindowGlobals: true);
                        return true;
                    },
                    cancellation,
                    DiagnosticCategories.Workspace,
                    "configuration.reload_apply").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                // Window unmounted or epoch advanced while awaiting UI apply.
            }
        }

        NotifyLanguageServicesConfigurationOrTrustChanged();
        return snapshot;
    }

    public Task<ConfigurationSnapshot> SetWorkspaceTrustedAsync(
        bool isTrusted,
        CancellationToken cancellation = default) =>
        SetWorkspaceTrustedCoreAsync(isTrusted, persist: true, customTrustPath: null, cancellation);

    internal async Task<ConfigurationSnapshot> SetWorkspaceTrustedCoreAsync(
        bool isTrusted,
        bool persist,
        string? customTrustPath,
        CancellationToken cancellation = default)
    {
        if (!WindowScope.IsActive)
            return configuration.Snapshot;

        var expectedEpoch = WorkspaceEpoch;
        if (persist && workspaceTrustStore is not null)
        {
            if (!string.IsNullOrWhiteSpace(customTrustPath))
            {
                if (isTrusted)
                    await workspaceTrustStore.AddTrustedFolderAsync(customTrustPath, cancellation).ConfigureAwait(false);
                else
                    await workspaceTrustStore.RevokeTrustForFolderAsync(customTrustPath, cancellation).ConfigureAwait(false);
            }
            else
            {
                var trustRoots = GetCurrentWorkspaceTrustRoots();
                for (int i = 0; i < trustRoots.Count; i++)
                {
                    if (isTrusted)
                        await workspaceTrustStore.AddTrustedFolderAsync(trustRoots[i], cancellation).ConfigureAwait(false);
                    else
                        await workspaceTrustStore.RevokeTrustForFolderAsync(trustRoots[i], cancellation).ConfigureAwait(false);
                }
            }
        }

        var snapshot = await configuration.SetWorkspaceTrustedAsync(isTrusted, cancellation).ConfigureAwait(false);
        await extensions.SyncWorkspaceTrustAsync().ConfigureAwait(false);
        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
            return snapshot;

        var hostSnap = ProjectHostConfigurationSnapshot(snapshot);
        extensions.SetConfigurationSnapshot(hostSnap);
        await EnqueueHostConfigurationSyncAsync(hostSnap, hostChange: null, expectedEpoch, cancellation).ConfigureAwait(false);

        if (uiDispatcher.IsAlive)
        {
            var uiEpoch = uiDispatcher.CurrentEpoch;
            try
            {
                await InvokeOnUiForEpochAsync(
                    uiEpoch,
                    () =>
                    {
                        ApplyConfigurationToUiOnUiThread(snapshot, change: null, forceApplyWindowGlobals: true);
                        if (isTrusted)
                        {
                            ClearDebugFeedbackOnUi();
                            CloseWorkspaceTrustPromptOnUi();
                            restrictedBannerDismissed.Value = false;
                        }
                        workspaceTrustRevision.Value = workspaceTrustRevision.Peek() + 1;
                        BumpSettingsUiRevision();
                        return true;
                    },
                    cancellation,
                    DiagnosticCategories.Workspace,
                    "configuration.trust_apply").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                // Window unmounted or epoch advanced.
            }
        }
        else
        {
            NotifyWorkspaceTrustUiChanged();
        }

        NotifyLanguageServicesConfigurationOrTrustChanged();
        return snapshot;
    }

    public Task FlushConfigurationHostSyncAsync(CancellationToken cancellation = default)
    {
        Task tail;
        lock (hostConfigSyncLock)
            tail = hostConfigSyncTail;
        return tail.WaitAsync(cancellation);
    }

    public Task<UserKeybindingsFileChange?> ReloadUserKeybindingsAsync(CancellationToken cancellation = default) =>
        keybindingsWatcher is { } watcher
            ? watcher.ReloadNowAsync(cancellation)
            : Task.FromResult<UserKeybindingsFileChange?>(null);

    internal ExtensionConfigurationSnapshot CaptureHostConfigurationSnapshot() =>
        ProjectHostConfigurationSnapshot(configuration.Snapshot);

    private ExtensionConfigurationSnapshot ProjectHostConfigurationSnapshot(ConfigurationSnapshot snapshot) =>
        ConfigurationHostProjector.ToExtensionHostSnapshot(
            snapshot,
            isSingleFolderWorkspace: Volatile.Read(ref activeWorkspaceTarget) is SingleFolderWorkspaceConfigurationTarget);

    internal IReadOnlyList<ExtensionWorkspaceFolderData> CaptureHostWorkspaceFolders() =>
        ConfigurationHostProjector.ToExtensionWorkspaceFolders(configuration.Snapshot);

    private void InitializeConfiguration()
    {
        var initialTarget = ResolveWorkspaceConfigurationTarget(initialPath);
        Volatile.Write(ref activeWorkspaceTarget, initialTarget);
        bool initialWorkspaceTrusted = InitializeWorkspaceTrust(initialTarget);

        if (options.ConfigurationService is { } injected)
        {
            configuration = injected;
            ownsConfigurationService = false;
        }
        else
        {
            configuration = new ConfigurationService(new ConfigurationServiceOptions
            {
                ProfileDirectory = ProfileDirectory,
                WorkspaceTarget = initialTarget,
                InitialWorkspaceEpoch = WorkspaceEpoch,
                IsWorkspaceTrusted = initialWorkspaceTrusted,
                Diagnostics = Diagnostics,
                DebounceDelay = options.ConfigurationDebounceDelay ?? TimeSpan.FromMilliseconds(80),
                ScopeId = WindowId.Value,
            });
            ownsConfigurationService = true;
        }

        extensionConfigSchemaSync = new ExtensionConfigurationSchemaSynchronizer(
            configuration,
            Diagnostics,
            WindowId.Value,
            extensions.GetManifestLocalization);

        extensionLanguageGrammarSync = new ExtensionLanguageAndGrammarSynchronizer(
            Diagnostics,
            WindowId.Value,
            line => AppendOutputLine(ExtensionHostOutputChannel, line));

        keybindingsWatcher = new ProfileKeybindingsWatcher(
            ProfileDirectory,
            WindowScope,
            Diagnostics,
            HandleUserKeybindingsSnapshot,
            options.ConfigurationDebounceDelay);

        configuration.Changed += OnConfigurationChanged;
        configuration.DiagnosticsChanged += OnConfigurationDiagnosticsChanged;

        // Register reverse-order teardown on WindowScope (disposed before ephemeral profile cleanup).
        if (ownsConfigurationService)
            WindowScope.RegisterAsyncDisposable(configuration, "configuration_service");
        WindowScope.RegisterDisposable(extensionConfigSchemaSync, "extension_config_schema_sync");
        WindowScope.RegisterDisposable(extensionLanguageGrammarSync, "extension_language_grammar_sync");
        WindowScope.RegisterAsyncDisposable(keybindingsWatcher, "profile_keybindings_watcher");

        // Seed initial extension schema definitions from any already-loaded catalog snapshot.
        SyncExtensionConfigurationSchemas(extensionCatalog.Peek());
        extensions.SetConfigurationSnapshot(CaptureHostConfigurationSnapshot());
    }

    private void StartConfigurationOnMount()
    {
        var capturedWindowEpoch = WindowEpoch;
        var capturedWorkspaceEpoch = WorkspaceEpoch;
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        bool startWatching = !options.DisableConfigurationWatching;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "configuration.mount_load",
            async ct =>
            {
                var snapshot = await configuration.LoadAsync(startWatching, ct).ConfigureAwait(false);
                if (!WindowScope.IsActive || !uiDispatcher.IsAlive || WorkspaceEpoch != capturedWorkspaceEpoch)
                    return;

                var hostSnap = ProjectHostConfigurationSnapshot(snapshot);
                extensions.SetConfigurationSnapshot(hostSnap);
                await EnqueueHostConfigurationSyncAsync(hostSnap, hostChange: null, capturedWorkspaceEpoch, ct).ConfigureAwait(false);

                PostForEpoch(
                    capturedUiEpoch,
                    () =>
                    {
                        if (!WindowScope.IsActive || WorkspaceEpoch != capturedWorkspaceEpoch)
                            return;
                        ApplyConfigurationToUiOnUiThread(snapshot, change: null, forceApplyWindowGlobals: false);
                    },
                    DiagnosticCategories.Workspace,
                    "configuration.mount_apply");

                bool deferredTrustForFirstRunImport = await TryScheduleFirstRunImportOnboardingAsync(
                    snapshot,
                    capturedWorkspaceEpoch,
                    capturedUiEpoch,
                    ct).ConfigureAwait(false);

                if (!deferredTrustForFirstRunImport)
                {
                    await EvaluateWorkspaceTrustPolicyAfterConfigLoadAsync(
                        snapshot,
                        capturedWorkspaceEpoch,
                        capturedUiEpoch,
                        isInteractiveFolderSwitch: false,
                        ct).ConfigureAwait(false);
                }

                NotifyLanguageServicesConfigurationOrTrustChanged();
            },
            epoch: capturedWindowEpoch);

        if (keybindingsWatcher is { } kbWatcher)
        {
            Tasks.Run(
                DiagnosticCategories.Commands,
                "keybindings.mount_load",
                async ct => await kbWatcher.StartAsync(startWatching, ct).ConfigureAwait(false),
                epoch: capturedWindowEpoch);
        }
    }

    private void DetachConfigurationSubscriptions()
    {
        if (Interlocked.Exchange(ref configurationDetached, 1) != 0)
            return;

        if (configuration is not null)
        {
            configuration.Changed -= OnConfigurationChanged;
            configuration.DiagnosticsChanged -= OnConfigurationDiagnosticsChanged;
        }
    }

    internal IReadOnlyList<ActiveExtensionGrammar> GetActiveExtensionGrammars() =>
        extensionLanguageGrammarSync?.GetActiveGrammarsSnapshot() ?? [];

    internal IReadOnlyList<ExtensionGrammarLoadDiagnostic> GetExtensionGrammarDiagnostics() =>
        extensionLanguageGrammarSync?.GetGrammarDiagnosticsSnapshot() ?? [];

    internal string ResolveExtensionSemanticTokenType(string tokenType) =>
        extensionLanguageGrammarSync?.ResolveSemanticTokenType(tokenType) ?? tokenType;

    private void SyncExtensionConfigurationSchemas(ExtensionCatalogSnapshot snapshot)
    {
        extensionConfigSchemaSync?.Sync(snapshot, extensions.IsTrusted);
        if (extensionLanguageGrammarSync?.Sync(snapshot, extensions.IsTrusted) == true &&
            WindowScope.IsActive &&
            !IsTeardownStarted)
        {
            var capturedEpoch = uiDispatcher.CurrentEpoch;
            if (uiDispatcher.IsAlive)
            {
                PostForEpoch(
                    capturedEpoch,
                    () => ReconcileOpenSessionsLanguageAssociationsOnUi(force: true),
                    DiagnosticCategories.Workspace,
                    "extensions.languages.reconcile_open_sessions");
            }
            else
            {
                ReconcileOpenSessionsLanguageAssociationsOnUi(force: true);
            }
        }
    }

    private EditorResolvedSettings ResolveEditorSettingsForTab(Uri canonicalUri, string languageId) =>
        EditorSettingsResolver.ResolveForTab(configuration.Snapshot, canonicalUri, languageId);

    private void OnConfigurationChanged(ConfigurationChangeEvent change)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        // Drop stale notifications from a superseded workspace epoch.
        if (change.WorkspaceEpoch != WorkspaceEpoch)
        {
            Diagnostics.RecordEvent(
                DiagnosticCategories.Workspace,
                "configuration.change_dropped_stale_epoch",
                AwA.Code.Core.Foundation.DiagnosticSeverity.Debug,
                WindowId.Value,
                change.WorkspaceEpoch);
            return;
        }

        var snapshot = change.Snapshot;
        var hostSnap = ProjectHostConfigurationSnapshot(snapshot);
        var hostChange = ConfigurationHostProjector.ToExtensionHostChange(change);
        extensions.SetConfigurationSnapshot(hostSnap);

        // Push incrementally to any running real extension host in FIFO generation order.
        _ = EnqueueHostConfigurationSyncAsync(hostSnap, hostChange, change.WorkspaceEpoch, WindowScope.LifetimeToken);

        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        PostForEpoch(
            capturedUiEpoch,
            () =>
            {
                if (!WindowScope.IsActive || WorkspaceEpoch != change.WorkspaceEpoch)
                    return;
                ApplyConfigurationToUiOnUiThread(snapshot, change, forceApplyWindowGlobals: false);
            },
            DiagnosticCategories.Workspace,
            "configuration.apply_change");

        try
        {
            ConfigurationChanged?.Invoke(change);
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "configuration.subscriber_failed",
                ex,
                WindowId.Value,
                change.WorkspaceEpoch);
        }
    }

    private void OnConfigurationDiagnosticsChanged(IReadOnlyList<ConfigurationDiagnostic> diagList)
    {
        if (!WindowScope.IsActive)
            return;

        try
        {
            ConfigurationDiagnosticsChanged?.Invoke(diagList);
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.Workspace,
                "configuration.diagnostics_subscriber_failed",
                ex,
                WindowId.Value,
                WorkspaceEpoch);
        }
    }

    private void HandleUserKeybindingsSnapshot(UserKeybindingsFileChange change)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
            return;

        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        PostForEpoch(
            capturedUiEpoch,
            () =>
            {
                if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                    return;

                ApplyUserKeybindingsFileChange(change);

                try
                {
                    UserKeybindingsFileChanged?.Invoke(change);
                }
                catch (Exception ex)
                {
                    Diagnostics.RecordException(
                        DiagnosticCategories.Commands,
                        "keybindings.subscriber_failed",
                        ex,
                        WindowId.Value,
                        WindowEpoch,
                        anonymousTargetId: change.AnonymousSourceId);
                }
            },
            DiagnosticCategories.Commands,
            "keybindings.apply");
    }

    private void ApplyConfigurationToUiOnUiThread(
        ConfigurationSnapshot snapshot,
        ConfigurationChangeEvent? change,
        bool forceApplyWindowGlobals)
    {
        // Guard against out-of-order UI delivery within the same workspace epoch.
        if (snapshot.WorkspaceEpoch < lastAppliedConfigWorkspaceEpoch ||
            (snapshot.WorkspaceEpoch == lastAppliedConfigWorkspaceEpoch && snapshot.Generation < lastAppliedConfigGeneration))
        {
            return;
        }

        lastAppliedConfigWorkspaceEpoch = snapshot.WorkspaceEpoch;
        lastAppliedConfigGeneration = snapshot.Generation;

        bool shouldUpdateWrap = change is not null
            ? change.AffectsConfiguration(EditorSettingsResolver.KeyWordWrap)
            : forceApplyWindowGlobals || HasNonDefaultSource(snapshot, EditorSettingsResolver.KeyWordWrap);

        if (shouldUpdateWrap)
            wrap.Value = EditorSettingsResolver.ResolveWindowWordWrap(snapshot);

        bool shouldUpdateMinimap = change is not null
            ? change.AffectsConfiguration(EditorSettingsResolver.KeyMinimapEnabled)
            : forceApplyWindowGlobals || HasNonDefaultSource(snapshot, EditorSettingsResolver.KeyMinimapEnabled);

        if (shouldUpdateMinimap)
            minimap.Value = EditorSettingsResolver.ResolveWindowMinimap(snapshot);

        bool appearanceSettingChanged = change is not null
            ? change.AffectsConfiguration("workbench.colorTheme") ||
              change.AffectsConfiguration("workbench.layoutDensity") ||
              change.AffectsConfiguration("awacode.motion.level")
            : HasNonDefaultSource(snapshot, "workbench.colorTheme") ||
              HasNonDefaultSource(snapshot, "workbench.layoutDensity") ||
              HasNonDefaultSource(snapshot, "awacode.motion.level");

        bool shellVisibilityChanged = change is not null
            ? change.AffectsConfiguration("breadcrumbs.enabled") ||
              change.AffectsConfiguration("workbench.statusBar.visible") ||
              change.AffectsConfiguration("workbench.editor.showTabs") ||
              change.AffectsConfiguration("workbench.startupEditor") ||
              change.AffectsConfiguration("window.zoomLevel") ||
              change.AffectsConfiguration("window.menuBarVisibility") ||
              change.AffectsConfiguration("workbench.secondarySideBar.defaultVisibility") ||
              change.AffectsConfiguration("diffEditor.renderSideBySide") ||
              change.AffectsConfiguration("diffEditor.ignoreTrimWhitespace") ||
              change.AffectsConfiguration("diffEditor.overviewRulerWidth") ||
              change.AffectsConfiguration("terminal.integrated.fontSize") ||
              change.AffectsConfiguration("terminal.integrated.fontFamily") ||
              change.AffectsConfiguration("terminal.integrated.cursorStyle") ||
              change.AffectsConfiguration("terminal.integrated.cursorBlinking") ||
              change.AffectsConfiguration("terminal.integrated.scrollback") ||
              change.AffectsConfiguration("git.enabled") ||
              change.AffectsConfiguration("git.inlineBlame.enabled") ||
              change.AffectsConfiguration("git.repositoryScanMaxDepth")
            : forceApplyWindowGlobals ||
              HasNonDefaultSource(snapshot, "breadcrumbs.enabled") ||
              HasNonDefaultSource(snapshot, "workbench.statusBar.visible") ||
              HasNonDefaultSource(snapshot, "workbench.editor.showTabs") ||
              HasNonDefaultSource(snapshot, "workbench.startupEditor") ||
              HasNonDefaultSource(snapshot, "window.zoomLevel") ||
              HasNonDefaultSource(snapshot, "window.menuBarVisibility") ||
              HasNonDefaultSource(snapshot, "workbench.secondarySideBar.defaultVisibility") ||
              HasNonDefaultSource(snapshot, "diffEditor.renderSideBySide") ||
              HasNonDefaultSource(snapshot, "diffEditor.ignoreTrimWhitespace") ||
              HasNonDefaultSource(snapshot, "diffEditor.overviewRulerWidth") ||
              HasNonDefaultSource(snapshot, "terminal.integrated.fontSize") ||
              HasNonDefaultSource(snapshot, "terminal.integrated.fontFamily") ||
              HasNonDefaultSource(snapshot, "terminal.integrated.cursorStyle") ||
              HasNonDefaultSource(snapshot, "terminal.integrated.cursorBlinking") ||
              HasNonDefaultSource(snapshot, "terminal.integrated.scrollback") ||
              HasNonDefaultSource(snapshot, "git.enabled") ||
              HasNonDefaultSource(snapshot, "git.inlineBlame.enabled") ||
              HasNonDefaultSource(snapshot, "git.repositoryScanMaxDepth");

        if (change is not null &&
            (change.AffectsConfiguration("terminal.integrated.cursorStyle") ||
             change.AffectsConfiguration("terminal.integrated.cursorBlinking")))
        {
            ApplyTerminalSettingsToOpenInstancesOnUi();
        }

        if (change is not null && change.AffectsConfiguration("git.enabled"))
        {
            OnGitEnabledSettingChangedOnUi();
        }

        if (change is not null && change.AffectsConfiguration("git.inlineBlame.enabled"))
        {
            OnGitInlineBlameSettingChangedOnUi();
        }

        if (change is not null && change.AffectsConfiguration("git.repositoryScanMaxDepth"))
        {
            TriggerRefreshGitStatus();
        }

        if (change is not null && change.AffectsConfiguration("window.zoomLevel"))
        {
            ClearLiveZoomOverrideOnUi();
        }

        if (change is null || change.AffectsConfiguration("workbench.startupEditor"))
        {
            TryOpenStartupReadmeIfConfiguredOnUi();
        }

        if (change is not null && change.AffectsConfiguration("debug.inlineValues"))
        {
            OnDebugInlineValuesSettingChangedOnUi();
        }

        if (change is not null && change.AffectsConfiguration("security.workspace.trust.enabled"))
        {
            bool trustEnabled = snapshot.Get<bool>("security.workspace.trust.enabled", fallback: true);
            var capturedEpoch = WorkspaceEpoch;
            if (!trustEnabled && !configuration.IsWorkspaceTrusted)
            {
                Tasks.Run(
                    DiagnosticCategories.Workspace,
                    "workspace_trust.setting_disabled",
                    ct => SetWorkspaceTrustedCoreAsync(isTrusted: true, persist: false, customTrustPath: null, ct),
                    epoch: capturedEpoch);
            }
            else if (trustEnabled && configuration.IsWorkspaceTrusted)
            {
                var currentRoot = GetCurrentWorkspaceTrustRoot(snapshot);
                bool stillTrusted = options.IsWorkspaceTrusted ||
                                    (currentRoot is not null && workspaceTrustStore.IsFolderTrusted(currentRoot));
                if (!stillTrusted)
                {
                    Tasks.Run(
                        DiagnosticCategories.Workspace,
                        "workspace_trust.setting_enabled",
                        ct => SetWorkspaceTrustedCoreAsync(isTrusted: false, persist: false, customTrustPath: null, ct),
                        epoch: capturedEpoch);
                }
            }
        }

        if (appearanceSettingChanged)
        {
            var themeId = snapshot.Get<string>("workbench.colorTheme", fallback: "Default Dark Modern") ?? "Default Dark Modern";
            var densityId = snapshot.Get<string>("workbench.layoutDensity", fallback: "compact") ?? "compact";
            var motionLvl = snapshot.Get<string>("awacode.motion.level", fallback: "full") ?? "full";
            SyncArcThemeForAppearanceOnUi(themeId, densityId, motionLvl);
            appearanceRevision.Value = appearanceRevision.Peek() + 1;
        }
        else if (shellVisibilityChanged)
        {
            appearanceRevision.Value = appearanceRevision.Peek() + 1;
        }

        // Update every open EditorTab with its per-resource, per-language resolved settings.
        var currentTabs = tabs.Peek();
        for (int i = 0; i < currentTabs.Length; i++)
        {
            var tab = currentTabs[i];
            if (tab.Session.IsDisposed)
                continue;

            var resolved = EditorSettingsResolver.ResolveForTab(snapshot, tab.Session.CanonicalUri, tab.Language);
            if (!Equals(tab.Settings.Peek(), resolved))
                tab.Settings.Value = resolved;
        }

        // Project resolved config.* context keys to P1-B's command/keybinding platform for when-clause evaluation.
        SyncConfigurationContextKeysForActiveTabOnUi(snapshot);
    }

    private void SyncConfigurationContextKeysForActiveTabOnUi(ConfigurationSnapshot? snapshot = null)
    {
        if (commandService is null)
            return;
        var active = current.Peek();
        var effectiveSnapshot = snapshot ?? configuration.Snapshot;
        ApplyConfigurationSnapshot(
            effectiveSnapshot,
            active is { Session.IsDisposed: false } ? active.Session.CanonicalUri : null,
            active is { Session.IsDisposed: false } ? active.Language : null);
    }

    private static bool HasNonDefaultSource(ConfigurationSnapshot snapshot, string key) =>
        snapshot.Inspect(key).Source is { Layer: not ConfigurationLayer.Default };

    private Task EnqueueHostConfigurationSyncAsync(
        ExtensionConfigurationSnapshot hostSnapshot,
        ExtensionConfigurationChange? hostChange,
        long expectedWorkspaceEpoch,
        CancellationToken cancellation)
    {
        Task next;
        lock (hostConfigSyncLock)
        {
            var prev = hostConfigSyncTail;
            next = RunHostConfigurationSyncStepAsync(prev, hostSnapshot, hostChange, expectedWorkspaceEpoch);
            hostConfigSyncTail = next;
        }

        return cancellation.CanBeCanceled ? next.WaitAsync(cancellation) : next;
    }

    private async Task RunHostConfigurationSyncStepAsync(
        Task previous,
        ExtensionConfigurationSnapshot hostSnapshot,
        ExtensionConfigurationChange? hostChange,
        long expectedWorkspaceEpoch)
    {
        try { await previous.ConfigureAwait(false); } catch { }

        if (!WindowScope.IsActive || WorkspaceEpoch != expectedWorkspaceEpoch)
            return;

        try
        {
            await extensions
                .SyncConfigurationChangedAsync(hostSnapshot, hostChange, WindowScope.LifetimeToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ExtensionHostDisconnectedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                DiagnosticCategories.ExtensionHost,
                "configuration.host_sync_failed",
                ex,
                WindowId.Value,
                expectedWorkspaceEpoch);
        }
    }

    private async Task<ConfigurationSnapshot?> UpdateConfigurationWorkspaceAsync(
        string fullPath,
        long targetWorkspaceEpoch,
        CancellationToken cancellation)
    {
        var target = ResolveWorkspaceConfigurationTarget(fullPath);
        Volatile.Write(ref activeWorkspaceTarget, target);
        await extensions.SyncWorkspaceTrustAsync().ConfigureAwait(false);
        bool nextWorkspaceTrusted = ComputeWorkspaceTrustForSwitch(target, configuration.Snapshot);
        var snapshot = await configuration
            .UpdateWorkspaceAsync(target, targetWorkspaceEpoch, nextWorkspaceTrusted, cancellation)
            .ConfigureAwait(false);

        if (!WindowScope.IsActive || WorkspaceEpoch != targetWorkspaceEpoch)
            return null;

        var hostSnap = ProjectHostConfigurationSnapshot(snapshot);
        extensions.SetConfigurationSnapshot(hostSnap);
        await EnqueueHostConfigurationSyncAsync(hostSnap, hostChange: null, targetWorkspaceEpoch, cancellation).ConfigureAwait(false);
        return snapshot;
    }

    internal static WorkspaceConfigurationTarget ResolveWorkspaceConfigurationTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return EmptyWorkspaceConfigurationTarget.Instance;

        var fullPath = Path.GetFullPath(path);
        if (IsCodeWorkspaceFile(fullPath) && File.Exists(fullPath))
            return new MultiRootWorkspaceFileConfigurationTarget(fullPath);

        if (Directory.Exists(fullPath))
            return new SingleFolderWorkspaceConfigurationTarget(Path.TrimEndingDirectorySeparator(fullPath));

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
            return new SingleFolderWorkspaceConfigurationTarget(Path.TrimEndingDirectorySeparator(dir));

        return EmptyWorkspaceConfigurationTarget.Instance;
    }

    internal static bool IsCodeWorkspaceFile(string path) =>
        path.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase);

    internal static string ResolveExplorerPathForWorkspace(string fullPath, ConfigurationSnapshot? snapshot)
    {
        if (IsCodeWorkspaceFile(fullPath) && File.Exists(fullPath))
        {
            if (snapshot is { WorkspaceFolders.Count: > 0 })
            {
                var firstFolder = snapshot.WorkspaceFolders[0].FullPath;
                if (Directory.Exists(firstFolder))
                    return firstFolder;
            }

            var parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                return parent;
        }

        return fullPath;
    }
}
