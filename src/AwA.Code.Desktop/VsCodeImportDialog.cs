using AwA.Arc;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
using AwA.Code.Desktop.Localization;
using AwA.Code.Core.Workspace;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// First-run onboarding &amp; on-demand multi-IDE configuration importer modal dialog for <see cref="Workbench"/>.
/// Automatically detects installed VS Code, Cursor, Windsurf, Trae, Antigravity, Kiro, VS Code Insiders,
/// VSCodium, and Positron User profiles; inspects and atomically merges <c>settings.json</c>,
/// <c>keybindings.json</c>, and <c>snippets/</c>; persists first-run completion via
/// <see cref="FirstRunOnboardingStore"/>; and live-reloads configuration, keybindings, and snippets.
/// </summary>
public sealed partial class Workbench
{
    private readonly State<bool> vsCodeImportDialogOpen = new(false);
    private readonly State<bool> vsCodeImportIsFirstRun = new(false);
    private readonly State<IReadOnlyList<DetectedEditorProfile>> vsCodeImportDetectedSources =
        new(Array.Empty<DetectedEditorProfile>());
    private readonly State<DetectedEditorProfile?> vsCodeImportSelectedSource =
        new((DetectedEditorProfile?)null);
    private readonly State<VsCodeImportPreview?> vsCodeImportPreview = new((VsCodeImportPreview?)null);
    private readonly State<bool> vsCodeImportSettingsChecked = new(true);
    private readonly State<bool> vsCodeImportKeybindingsChecked = new(true);
    private readonly State<bool> vsCodeImportSnippetsChecked = new(true);
    private readonly State<bool> vsCodeImportOverwriteChecked = new(false);
    private readonly State<bool> vsCodeImportBusy = new(false);
    private readonly State<string?> vsCodeImportStatus = new((string?)null);

    private FirstRunOnboardingStore? firstRunOnboardingStore;
    private string? vsCodeImportSourceDirectory;
    private long vsCodeImportInspectSequence;
    private Action? pendingPostOnboardingTrustEvaluation;

    internal FirstRunOnboardingStore FirstRunOnboardingStore => GetFirstRunOnboardingStore();
    internal bool IsVsCodeImportDialogOpenOnUi => vsCodeImportDialogOpen.Peek();
    internal bool IsFirstRunImportOnboardingActiveOnUi => firstRunStep.Peek() == FirstRunStep.Import && vsCodeImportIsFirstRun.Peek();
    internal State<bool> VsCodeImportDialogOpenState => vsCodeImportDialogOpen;
    internal State<bool> VsCodeImportIsFirstRunState => vsCodeImportIsFirstRun;
    internal State<IReadOnlyList<DetectedEditorProfile>> VsCodeImportDetectedSourcesState => vsCodeImportDetectedSources;
    internal State<DetectedEditorProfile?> VsCodeImportSelectedSourceState => vsCodeImportSelectedSource;
    internal State<VsCodeImportPreview?> VsCodeImportPreviewState => vsCodeImportPreview;
    internal State<bool> VsCodeImportSettingsCheckedState => vsCodeImportSettingsChecked;
    internal State<bool> VsCodeImportKeybindingsCheckedState => vsCodeImportKeybindingsChecked;
    internal State<bool> VsCodeImportSnippetsCheckedState => vsCodeImportSnippetsChecked;
    internal State<bool> VsCodeImportOverwriteCheckedState => vsCodeImportOverwriteChecked;
    internal State<bool> VsCodeImportBusyState => vsCodeImportBusy;
    internal State<string?> VsCodeImportStatusState => vsCodeImportStatus;

    private FirstRunOnboardingStore GetFirstRunOnboardingStore()
    {
        if (firstRunOnboardingStore is { } existing)
            return existing;

        var created = new FirstRunOnboardingStore(ProfileDirectory);
        return Interlocked.CompareExchange(ref firstRunOnboardingStore, created, null) ?? created;
    }

    /// <summary>
    /// Schedules first-run setup for a profile without a completion marker. Workspace Trust
    /// remains deferred until the user leaves setup; configuration import is optional.
    /// </summary>
    internal async Task<bool> TryScheduleFirstRunImportOnboardingAsync(
        ConfigurationSnapshot snapshot,
        long expectedWorkspaceEpoch,
        long expectedUiEpoch,
        CancellationToken ct)
    {
        if (!options.EnableFirstRunImportPrompt
            || IsTeardownStarted
            || !WindowScope.IsActive
            || !uiDispatcher.IsAlive
            || WorkspaceEpoch != expectedWorkspaceEpoch
            || ct.IsCancellationRequested)
        {
            return false;
        }

        // An explicit file open (including Explorer/Finder associations) should show the file,
        // not take over the window. Setup stays pending until an ordinary launch.
        if ((File.Exists(initialPath) && !IsCodeWorkspaceFile(initialPath))
            || Volatile.Read(ref externalFileActivated) != 0
            || GetFirstRunOnboardingStore().IsCompleted())
            return false;

        var detected = VsCodeProfileImporter.DetectInstalledEditorProfiles(
            customDirectory: null,
            platformConfigRootOverride: options.FirstRunImportConfigRootOverrideForTesting);
        string languageSelection = UiLocalePreferenceStore.Read(ProfileDirectory).Selection ?? UiLocaleResolver.Auto;
        string systemLanguage = UiLocaleResolver.Resolve(null, default, SystemUiLanguages.GetPreferred(),
            WorkbenchCatalog.Instance.Languages).EffectiveLanguage;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ctReg = ct.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false), tcs);
        using var lifeReg = WindowScope.LifetimeToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(false), tcs);

        PostForEpoch(
            expectedUiEpoch,
            () =>
            {
                if (!WindowScope.IsActive
                    || IsTeardownStarted
                    || WorkspaceEpoch != expectedWorkspaceEpoch
                    || Volatile.Read(ref externalFileActivated) != 0
                    || IsWorkspaceTrustPromptOpenOnUi
                    || IsFirstRunWelcomeOpenOnUi
                    || vsCodeImportDialogOpen.Peek()
                    || GetFirstRunOnboardingStore().IsCompleted())
                {
                    tcs.TrySetResult(false);
                    return;
                }

                // Defer Workspace Trust startup prompt so two centered modals never stack on top of each other.
                Interlocked.Exchange(
                    ref pendingPostOnboardingTrustEvaluation,
                    () => TriggerDeferredWorkspaceTrustAfterOnboarding(snapshot, expectedWorkspaceEpoch, expectedUiEpoch));

                OpenFirstRunWelcomeOnUi(detected, languageSelection, systemLanguage);
                tcs.TrySetResult(true);
            },
            DiagnosticCategories.Workspace,
            "onboarding.first_run_import_open");

        return await tcs.Task.ConfigureAwait(false);
    }

    private void TriggerDeferredWorkspaceTrustAfterOnboarding(
        ConfigurationSnapshot initialSnapshot,
        long expectedWorkspaceEpoch,
        long expectedUiEpoch)
    {
        if (!WindowScope.IsActive || IsTeardownStarted || WorkspaceEpoch != expectedWorkspaceEpoch)
            return;

        var liveSnapshot = configuration?.Snapshot ?? initialSnapshot;
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "onboarding.post_trust_eval",
            async ct =>
            {
                await EvaluateWorkspaceTrustPolicyAfterConfigLoadAsync(
                    liveSnapshot,
                    expectedWorkspaceEpoch,
                    expectedUiEpoch,
                    isInteractiveFolderSwitch: false,
                    ct).ConfigureAwait(false);
            },
            epoch: WindowEpoch);
    }

    private void FlushPendingPostOnboardingTrustEvaluation()
    {
        var pending = Interlocked.Exchange(ref pendingPostOnboardingTrustEvaluation, null);
        pending?.Invoke();
    }

    /// <summary>
    /// Opens the multi-IDE one-click configuration import modal dialog and asynchronously inspects the
    /// detected (or <paramref name="explicitSourceDir"/>) User directory.
    /// </summary>
    internal void OpenVsCodeImportDialogOnUi(string? explicitSourceDir = null) =>
        OpenImportWizardOnUi(explicitSourceDir, isFirstRun: false, preDetectedSources: null);

    internal void OpenImportWizardOnUi(
        string? explicitSourceDir,
        bool isFirstRun,
        IReadOnlyList<DetectedEditorProfile>? preDetectedSources)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => OpenImportWizardOnUi(explicitSourceDir, isFirstRun, preDetectedSources));
            return;
        }

        if (!isFirstRun && IsFirstRunWelcomeOpenOnUi)
            return;

        CloseManageMenuOnUi();
        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        current.Peek()?.View?.HideSuggest();
        current.Peek()?.View?.HideHover();

        IReadOnlyList<DetectedEditorProfile> sources;
        DetectedEditorProfile? initialSelected = null;
        string? initialDir = null;

        if (!string.IsNullOrWhiteSpace(explicitSourceDir))
        {
            var resolvedExplicit = VsCodeProfileImporter.TryDetectVsCodeUserDirectory(explicitSourceDir);
            if (!string.IsNullOrWhiteSpace(resolvedExplicit))
            {
                var explicitList = VsCodeProfileImporter.DetectInstalledEditorProfiles(
                    customDirectory: resolvedExplicit,
                    platformConfigRootOverride: options.FirstRunImportConfigRootOverrideForTesting,
                    localizer: CreateImportLocalizer(isFirstRun));
                sources = explicitList;
                initialSelected = explicitList.Count > 0 ? explicitList[0] : null;
                initialDir = initialSelected?.UserDirectory ?? resolvedExplicit;
            }
            else
            {
                sources = [];
                initialSelected = null;
                initialDir = null;
            }
        }
        else
        {
            sources = preDetectedSources ?? VsCodeProfileImporter.DetectInstalledEditorProfiles(
                customDirectory: null,
                platformConfigRootOverride: options.FirstRunImportConfigRootOverrideForTesting);
            initialSelected = sources.Count > 0 ? sources[0] : null;
            initialDir = initialSelected?.UserDirectory ?? (preDetectedSources is null ? VsCodeProfileImporter.TryDetectVsCodeUserDirectory() : null);
        }

        vsCodeImportIsFirstRun.Value = isFirstRun;
        vsCodeImportDetectedSources.Value = sources;
        vsCodeImportSelectedSource.Value = initialSelected;
        vsCodeImportSourceDirectory = initialDir;
        vsCodeImportDialogOpen.Value = true;
        vsCodeImportPreview.Value = null;
        vsCodeImportOverwriteChecked.Value = false;

        if (string.IsNullOrWhiteSpace(initialDir))
        {
            vsCodeImportSettingsChecked.Value = false;
            vsCodeImportKeybindingsChecked.Value = false;
            vsCodeImportSnippetsChecked.Value = false;
            vsCodeImportBusy.Value = false;
            vsCodeImportStatus.Value = string.IsNullOrWhiteSpace(explicitSourceDir)
                ? null : ImportText("import.preview.error", explicitSourceDir);
            return;
        }

        StartInspectSelectedImportSourceOnUi(initialDir, initialSelected?.DisplayName ?? VsCodeProfileImporter.InferSourceDisplayName(initialDir));
    }

    internal void SelectImportSourceOnUi(DetectedEditorProfile source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SelectImportSourceOnUi(source));
            return;
        }

        if (vsCodeImportBusy.Peek() || !vsCodeImportDialogOpen.Peek())
            return;

        if (vsCodeImportSelectedSource.Peek() is { } currentSelected &&
            string.Equals(currentSelected.UserDirectory, source.UserDirectory, StringComparison.OrdinalIgnoreCase) &&
            vsCodeImportPreview.Peek() is not null)
        {
            return;
        }

        vsCodeImportSelectedSource.Value = source;
        vsCodeImportSourceDirectory = source.UserDirectory;
        vsCodeImportPreview.Value = null;
        vsCodeImportOverwriteChecked.Value = false;
        StartInspectSelectedImportSourceOnUi(source.UserDirectory, source.DisplayName);
    }

    internal void BrowseCustomImportDirectoryOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(BrowseCustomImportDirectoryOnUi);
            return;
        }

        if (vsCodeImportBusy.Peek())
            return;

        if (ResolveSupportedStorageProviderOnUi() is not { } storage)
        {
            vsCodeImportStatus.Value = ImportText("import.pickerUnavailable");
            return;
        }

        Run(
            async () =>
            {
                var pickerOptions = new FilePickerOptions
                {
                    Title = ImportText("import.pickerTitle"),
                };
                return (await OpenFolderDialogOnUiAsync(storage, pickerOptions).ConfigureAwait(false))?.Path;
            },
            pickedPath =>
            {
                if (string.IsNullOrWhiteSpace(pickedPath) || !vsCodeImportDialogOpen.Peek())
                    return;

                var resolved = VsCodeProfileImporter.TryDetectVsCodeUserDirectory(pickedPath);
                if (string.IsNullOrWhiteSpace(resolved))
                {
                    vsCodeImportStatus.Value = ImportText("import.preview.error", pickedPath);
                    return;
                }

                var customDetected = VsCodeProfileImporter.DetectInstalledEditorProfiles(
                    customDirectory: resolved,
                    platformConfigRootOverride: "\0",
                    localizer: CreateImportLocalizer(vsCodeImportIsFirstRun.Peek()));
                var pickedProfile = customDetected.Count > 0
                    ? customDetected[0]
                    : new DetectedEditorProfile(
                        Kind: EditorImportSourceKind.Custom,
                        Id: "custom",
                        DisplayName: VsCodeProfileImporter.InferSourceDisplayName(resolved),
                        ShortBadge: "DIR",
                        AccentHex: "#3794ff",
                        UserDirectory: resolved,
                        HasSettingsFile: File.Exists(Path.Combine(resolved, "settings.json")),
                        HasKeybindingsFile: File.Exists(Path.Combine(resolved, "keybindings.json")),
                        SnippetFileCount: 0,
                        LastModifiedUtc: null);

                var existing = vsCodeImportDetectedSources.Peek();
                var pathCmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                List<DetectedEditorProfile> updated = [with(capacity: existing.Count + 1)];
                bool replaced = false;
                for (int i = 0; i < existing.Count; i++)
                {
                    if (string.Equals(existing[i].UserDirectory, pickedProfile.UserDirectory, pathCmp))
                    {
                        updated.Add(pickedProfile);
                        replaced = true;
                    }
                    else
                    {
                        updated.Add(existing[i]);
                    }
                }
                if (!replaced)
                    updated.Add(pickedProfile);

                vsCodeImportDetectedSources.Value = updated;
                vsCodeImportSelectedSource.Value = pickedProfile;
                vsCodeImportSourceDirectory = pickedProfile.UserDirectory;
                vsCodeImportPreview.Value = null;
                vsCodeImportOverwriteChecked.Value = false;
                StartInspectSelectedImportSourceOnUi(pickedProfile.UserDirectory, pickedProfile.DisplayName);
            });
    }

    // Core importer warnings/errors follow the same language as ImportText (first-run preview language or the display
    // locale) and, like ImportText, resolve only against the shipped catalog.
    private static UiLocalizer CreateBuiltInImportLocalizer(string language) =>
        new(new UiLocaleSnapshot(language, language, language, UiLocaleSource.Profile, UiLocaleFallback.None),
            WorkbenchCatalog.Instance);

    private UiLocalizer CreateImportLocalizer(bool isFirstRun) =>
        CreateBuiltInImportLocalizer(isFirstRun ? FirstRunPreviewLanguage : DisplayLocale.EffectiveLanguage);

    private void StartInspectSelectedImportSourceOnUi(string sourceDirectory, string displayName)
    {
        vsCodeImportSettingsChecked.Value = true;
        vsCodeImportKeybindingsChecked.Value = true;
        vsCodeImportSnippetsChecked.Value = true;
        vsCodeImportBusy.Value = true;
        vsCodeImportStatus.Value = ImportText("import.preview.loading", displayName);

        var inspectSeq = Interlocked.Increment(ref vsCodeImportInspectSequence);
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        var targetProfileDir = ProfileDirectory;
        var importLocalizer = CreateImportLocalizer(vsCodeImportIsFirstRun.Peek());

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "vscode_import.inspect",
            async ct =>
            {
                VsCodeImportPreview? preview = null;
                string? errorMsg = null;
                try
                {
                    preview = await VsCodeProfileImporter.InspectAsync(sourceDirectory, targetProfileDir, ct, importLocalizer)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    errorMsg = ImportText("import.preview.error", ex.Message);
                }

                PostForEpoch(
                    capturedUiEpoch,
                    () =>
                    {
                        if (!WindowScope.IsActive
                            || Interlocked.Read(ref vsCodeImportInspectSequence) != inspectSeq
                            || !vsCodeImportDialogOpen.Peek())
                        {
                            return;
                        }

                        vsCodeImportBusy.Value = false;
                        if (errorMsg is not null || preview is null)
                        {
                            vsCodeImportPreview.Value = null;
                            vsCodeImportStatus.Value = errorMsg ?? ImportText("import.error.source", displayName);
                            return;
                        }

                        vsCodeImportPreview.Value = preview;
                        vsCodeImportSettingsChecked.Value = preview.HasSettingsFile && preview.ImportableSettingsCount > 0;
                        vsCodeImportKeybindingsChecked.Value = preview.HasKeybindingsFile && preview.ImportableKeybindingsCount > 0;
                        vsCodeImportSnippetsChecked.Value = preview.ImportableSnippetFilesCount > 0;
                        vsCodeImportStatus.Value = preview.Warnings.Count > 0
                            ? string.Join(ImportText("import.warningSeparator"), preview.Warnings)
                            : null;
                    },
                    DiagnosticCategories.Workspace,
                    "vscode_import.inspect_apply");
            },
            epoch: WorkspaceEpoch);
    }

    internal void CloseVsCodeImportDialogOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(CloseVsCodeImportDialogOnUi);
            return;
        }

        if (vsCodeImportBusy.Peek())
            return;

        bool wasFirstRun = vsCodeImportIsFirstRun.Peek();
        Interlocked.Increment(ref vsCodeImportInspectSequence);
        vsCodeImportDialogOpen.Value = false;
        vsCodeImportIsFirstRun.Value = false;
        vsCodeImportStatus.Value = null;

        if (IsTeardownStarted || !WindowScope.IsActive)
        {
            Interlocked.Exchange(ref pendingPostOnboardingTrustEvaluation, null);
            return;
        }

        if (wasFirstRun && firstRunStep.Peek() == FirstRunStep.Import)
            ShowFirstRunStepOnUi(FirstRunStep.Ready);
    }

    internal void ToggleVsCodeImportSettingsOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleVsCodeImportSettingsOnUi);
            return;
        }

        if (!vsCodeImportBusy.Peek())
            vsCodeImportSettingsChecked.Value = !vsCodeImportSettingsChecked.Peek();
    }

    internal void ToggleVsCodeImportKeybindingsOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleVsCodeImportKeybindingsOnUi);
            return;
        }

        if (!vsCodeImportBusy.Peek())
            vsCodeImportKeybindingsChecked.Value = !vsCodeImportKeybindingsChecked.Peek();
    }

    internal void ToggleVsCodeImportSnippetsOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleVsCodeImportSnippetsOnUi);
            return;
        }

        if (!vsCodeImportBusy.Peek())
            vsCodeImportSnippetsChecked.Value = !vsCodeImportSnippetsChecked.Peek();
    }

    internal void ToggleVsCodeImportOverwriteOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleVsCodeImportOverwriteOnUi);
            return;
        }

        if (!vsCodeImportBusy.Peek())
            vsCodeImportOverwriteChecked.Value = !vsCodeImportOverwriteChecked.Peek();
    }

    /// <summary>
    /// Executes the configured profile import via <see cref="VsCodeProfileImporter.ImportAsync"/>,
    /// reloads live settings, user keybindings &amp; snippets, persists first-run onboarding completion,
    /// and shows a Workbench toast notification.
    /// </summary>
    internal async Task<VsCodeImportResult> ExecuteVsCodeImportAsync(CancellationToken ct = default)
    {
        bool fromFirstRun = IsFirstRunImportOnboardingActiveOnUi;
        var sourceDir = vsCodeImportSourceDirectory ?? vsCodeImportPreview.Peek()?.SourceDirectory;
        var selectedSource = vsCodeImportSelectedSource.Peek();
        var displayName = selectedSource is { Kind: not EditorImportSourceKind.Custom }
            ? selectedSource.DisplayName
            : VsCodeProfileImporter.InferSourceDisplayName(sourceDir);
        var notificationSource = selectedSource is { Kind: not EditorImportSourceKind.Custom and not EditorImportSourceKind.VsCode and not EditorImportSourceKind.VsCodeInsiders }
            ? ImportText("vscodeImport.sourceNamed", selectedSource.DisplayName)
            : ImportText("vscodeImport.sourceVsCode");

        if (string.IsNullOrWhiteSpace(sourceDir))
        {
            var missingResult = new VsCodeImportResult(false, 0, 0, 0, 0, ImportText("import.error.folder"));
            ApplyVsCodeImportUiState(busy: false, status: missingResult.ErrorMessage, closeDialog: false);
            return missingResult;
        }

        if (vsCodeImportBusy.Peek())
        {
            return new VsCodeImportResult(false, 0, 0, 0, 0, ImportText("import.busy"));
        }

        var importOptions = new VsCodeImportOptions(
            ImportSettings: vsCodeImportSettingsChecked.Peek(),
            ImportKeybindings: vsCodeImportKeybindingsChecked.Peek(),
            OverwriteExistingSettings: vsCodeImportOverwriteChecked.Peek(),
            ImportSnippets: vsCodeImportSnippetsChecked.Peek());

        if (!importOptions.ImportSettings && !importOptions.ImportKeybindings && !importOptions.ImportSnippets)
        {
            var nothingResult = new VsCodeImportResult(false, 0, 0, 0, 0, ImportText("import.error.selection"));
            ApplyVsCodeImportUiState(busy: false, status: nothingResult.ErrorMessage, closeDialog: false);
            return nothingResult;
        }

        ApplyVsCodeImportUiState(busy: true, status: ImportText("import.sourceProgress", displayName), closeDialog: false);

        VsCodeImportResult result;
        try
        {
            result = await VsCodeProfileImporter.ImportAsync(
                    sourceDir, ProfileDirectory, importOptions, ct, CreateImportLocalizer(vsCodeImportIsFirstRun.Peek()))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ApplyVsCodeImportUiState(busy: false, status: ImportText("import.cancelled"), closeDialog: false);
            throw;
        }
        catch (Exception ex)
        {
            result = new VsCodeImportResult(false, 0, 0, 0, 0, ImportText("import.error.detail", ex.Message));
        }

        if (!result.Succeeded)
        {
            var errMsg = result.ErrorMessage ?? ImportText("import.error.source", displayName);
            ApplyVsCodeImportUiState(busy: false, status: errMsg, closeDialog: false);
            ShowNotificationOnUi(
                NotificationSeverity.Error,
                errMsg,
                source: notificationSource,
                title: ImportText("import.error.title"));
            return result;
        }

        if (WindowScope.IsActive)
        {
            try
            {
                await ReloadConfigurationAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort live config reload; file is already persisted on disk.
            }

            try
            {
                ReloadUserKeybindingsFromDisk();
                await ReloadUserKeybindingsAsync(ct).ConfigureAwait(false);
                NotifyKeybindingsChanged();
            }
            catch
            {
                // Best-effort live keybinding reload.
            }

            try
            {
                InvalidateSnippetCatalogCache();
            }
            catch
            {
                // Best-effort snippet catalog refresh.
            }
        }

        if (fromFirstRun)
        {
            ApplyVsCodeImportUiState(busy: false, status: null, closeDialog: true, afterApply: () =>
            {
                if (firstRunStep.Peek() != FirstRunStep.Import || !WindowScope.IsActive || IsTeardownStarted)
                    return;
                firstRunImport = (selectedSource?.Id ?? "vscode", displayName, sourceDir);
                ShowFirstRunStepOnUi(FirstRunStep.Ready);
            });
            return result;
        }

        GetFirstRunOnboardingStore().MarkCompleted(
            action: "imported",
            importedFromId: selectedSource?.Id ?? "vscode",
            importedFromName: displayName,
            importedFromPath: sourceDir);

        var snippetSegment = result.ImportedSnippetFilesCount > 0 || result.SkippedSnippetFilesCount > 0
            ? ImportText("vscodeImport.snippetSegment", result.ImportedSnippetFilesCount) +
              (result.SkippedSnippetFilesCount > 0 ? ImportText("vscodeImport.snippetSkipped", result.SkippedSnippetFilesCount) : string.Empty)
            : string.Empty;

        var summary = ImportText(
            "vscodeImport.summary",
            result.ImportedSettingsCount,
            result.SkippedSettingsCount,
            result.ImportedKeybindingsCount,
            result.SkippedKeybindingsCount,
            snippetSegment);

        ApplyVsCodeImportUiState(busy: false, status: summary, closeDialog: true);
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            summary,
            source: notificationSource,
            title: ImportText("onboarding.summary.imported", displayName));

        FlushPendingPostOnboardingTrustEvaluation();
        return result;
    }

    private void TriggerVsCodeImportFromUi()
    {
        var capturedEpoch = WorkspaceEpoch;
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "vscode_import.execute",
            async ct =>
            {
                await ExecuteVsCodeImportAsync(ct).ConfigureAwait(false);
            },
            epoch: capturedEpoch);
    }

    private void ApplyVsCodeImportUiState(bool busy, string? status, bool closeDialog, Action? afterApply = null)
    {
        void Apply()
        {
            vsCodeImportBusy.Value = busy;
            vsCodeImportStatus.Value = status;
            if (closeDialog)
            {
                vsCodeImportDialogOpen.Value = false;
                vsCodeImportIsFirstRun.Value = false;
            }
            afterApply?.Invoke();
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Apply();
        else if (uiDispatcher.IsAlive)
            Post(Apply);
    }

    /// <summary>
    /// Renders the centered First-Run &amp; Multi-IDE Configuration Importer modal dialog when open.
    /// Theme-aware across Dark Modern, Light Modern, and High Contrast Dark themes.
    /// </summary>
    internal Node? RenderVsCodeImportDialogOnUi(bool embedded = false)
    {
        if (!vsCodeImportDialogOpen.Value || embedded != vsCodeImportIsFirstRun.Value)
            return null;

        bool isFirstRun = vsCodeImportIsFirstRun.Value;
        var detectedSources = vsCodeImportDetectedSources.Value;
        var selectedSource = vsCodeImportSelectedSource.Value;
        var preview = vsCodeImportPreview.Value;
        bool settingsChecked = vsCodeImportSettingsChecked.Value;
        bool keybindingsChecked = vsCodeImportKeybindingsChecked.Value;
        bool snippetsChecked = vsCodeImportSnippetsChecked.Value;
        bool overwriteChecked = vsCodeImportOverwriteChecked.Value;
        bool isBusy = vsCodeImportBusy.Value;
        var status = vsCodeImportStatus.Value;
        var themeId = EffectiveColorThemeIdOnUi;
        bool isHighContrast = themeId.Contains("High Contrast", StringComparison.OrdinalIgnoreCase)
            || themeId.Contains("hc", StringComparison.OrdinalIgnoreCase);

        var activeDisplayName = selectedSource is { Kind: not EditorImportSourceKind.Custom }
            ? selectedSource.DisplayName
            : (preview?.SourceDisplayName ?? "VS Code");

        string headerTitle = ImportText("import.title");
        var bodyChildren = new NodeList();
        if (!embedded)
        {
            bodyChildren.Add(new Div
            {
                Class = "wb-ws-trust-header",
                Children = [Glyph(ArcIcons.Download, 18), new Text(headerTitle) { Class = "wb-ws-trust-title" }],
            });
            bodyChildren.Add(new Text(ImportText("import.description")) { Class = "wb-ws-trust-desc wb-vscode-import-desc" });
        }

        // ---- Multi-IDE Source Selector Grid ----
        var browseBtn = ActionButton(
            ImportText("import.browse"),
            "wb-button wb-import-browse-btn",
            BrowseCustomImportDirectoryOnUi,
            Glyph(ArcIcons.FolderOpen, 12),
            new Text(ImportText("import.browse")));
        browseBtn.Attributes["data-slot"] = "vscode-import-browse-custom";
        if (isBusy)
        {
            browseBtn.Attributes["aria-disabled"] = "true";
            browseBtn.Style = "opacity:0.5;pointer-events:none;";
        }

        var sourceHeaderLabel = ImportText("import.sources");
        bodyChildren.Add(new Div
        {
            Class = "wb-import-section-row",
            Children =
            [
                new Text(sourceHeaderLabel) { Class = "wb-import-section-label" },
                browseBtn,
            ],
        });

        if (detectedSources.Count > 0)
        {
            var sourceCards = new NodeList(detectedSources.Count);
            var pathCmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            for (int i = 0; i < detectedSources.Count; i++)
            {
                var src = detectedSources[i];
                bool isSelected = selectedSource is not null
                    && string.Equals(selectedSource.UserDirectory, src.UserDirectory, pathCmp);
                sourceCards.Add(BuildImportSourceCard(src, isSelected, isBusy, isHighContrast));
            }

            var sourceGrid = new Div
            {
                Class = "wb-import-source-grid",
                Children = sourceCards,
            };
            sourceGrid.Attributes["data-slot"] = "vscode-import-source-list";
            bodyChildren.Add(sourceGrid);
        }

        if (embedded && detectedSources.Count == 0 && preview is null)
            bodyChildren.Add(new Text(FirstRunText("onboarding.sources.none")) { Class = "wb-first-run-choice-detail" });

        var sourceDisplay = preview?.SourceDirectory ?? vsCodeImportSourceDirectory ?? ImportText("import.noDirectory");
        var pathBox = new Div
        {
            Class = "wb-ws-trust-path-box wb-vscode-import-path-box",
            Style = isHighContrast ? "background:#000000;border:1px solid #6fc3df;color:#ffffff;" : null,
            Children =
            [
                Glyph(ArcIcons.FolderOpen, 14),
                new Text(sourceDisplay) { Class = "wb-ws-trust-path-text wb-truncate" },
            ],
        };
        pathBox.Attributes["data-slot"] = "vscode-import-source-path";
        pathBox.Attributes["title"] = sourceDisplay;
        bodyChildren.Add(pathBox);

        if (preview is not null)
        {
            // Settings toggle row
            int newSettingsCount = Math.Max(0, preview.ImportableSettingsCount - preview.ConflictingSettingsCount);
            var settingsDetail = preview.HasSettingsFile
                ? ImportText("import.settings.count", preview.ImportableSettingsCount, newSettingsCount, preview.ConflictingSettingsCount)
                : ImportText("import.settings.none");

            bodyChildren.Add(BuildImportOptionCheckboxRow(
                slot: "vscode-import-settings-checkbox",
                label: ImportText("import.settings"),
                detail: settingsDetail,
                isChecked: settingsChecked,
                disabled: isBusy || !preview.HasSettingsFile || preview.ImportableSettingsCount == 0,
                isHighContrast: isHighContrast,
                onToggle: ToggleVsCodeImportSettingsOnUi));

            if (preview.HasSettingsFile && preview.PreviewSettingKeys.Count > 0)
            {
                var keysPreview = string.Join(", ", preview.PreviewSettingKeys.Take(6));
                if (preview.ImportableSettingsCount > 6)
                    keysPreview += ImportText("import.settings.total", preview.ImportableSettingsCount);

                var previewNote = new Div
                {
                    Class = "wb-ws-trust-note wb-vscode-import-preview-keys",
                    Style = isHighContrast ? "background:#000000;border:1px solid #6fc3df;color:#ffffff;" : null,
                    Children =
                    [
                        Glyph(ArcIcons.SlidersHorizontal, 12),
                        new Text(ImportText("import.settings.keys", keysPreview)) { Class = "wb-ws-trust-note-text wb-truncate" },
                    ],
                };
                previewNote.Attributes["data-slot"] = "vscode-import-preview-keys";
                bodyChildren.Add(previewNote);
            }

            // Keybindings toggle row
            var kbDetail = preview.HasKeybindingsFile
                ? ImportText("import.keys.count", preview.ImportableKeybindingsCount, preview.DuplicateKeybindingsCount)
                : ImportText("import.keys.none");

            bodyChildren.Add(BuildImportOptionCheckboxRow(
                slot: "vscode-import-keybindings-checkbox",
                label: ImportText("import.keys"),
                detail: kbDetail,
                isChecked: keybindingsChecked,
                disabled: isBusy || !preview.HasKeybindingsFile || preview.ImportableKeybindingsCount == 0,
                isHighContrast: isHighContrast,
                onToggle: ToggleVsCodeImportKeybindingsOnUi));

            // User snippets toggle row
            int newSnippetsCount = Math.Max(0, preview.ImportableSnippetFilesCount - preview.ExistingSnippetFilesCount);
            var snippetNames = preview.PreviewSnippetFiles is { Count: > 0 }
                ? $": {string.Join(", ", preview.PreviewSnippetFiles.Take(4))}{(preview.ImportableSnippetFilesCount > 4 ? ImportText("import.snippets.more") : string.Empty)}"
                : string.Empty;
            var snippetsDetail = preview.ImportableSnippetFilesCount > 0
                ? ImportText("import.snippets.count", preview.ImportableSnippetFilesCount, newSnippetsCount, preview.ExistingSnippetFilesCount, snippetNames)
                : ImportText("import.snippets.none");

            bodyChildren.Add(BuildImportOptionCheckboxRow(
                slot: "vscode-import-snippets-checkbox",
                label: ImportText("import.snippets"),
                detail: snippetsDetail,
                isChecked: snippetsChecked,
                disabled: isBusy || preview.ImportableSnippetFilesCount == 0,
                isHighContrast: isHighContrast,
                onToggle: ToggleVsCodeImportSnippetsOnUi));

            // Overwrite conflicts toggle (shown when conflicting settings or existing snippet files are present)
            int totalConflicts = preview.ConflictingSettingsCount + preview.ExistingSnippetFilesCount;
            if (totalConflicts > 0)
            {
                bodyChildren.Add(BuildImportOptionCheckboxRow(
                    slot: "vscode-import-overwrite-checkbox",
                    label: ImportText("import.overwrite"),
                    detail: overwriteChecked
                        ? ImportText("import.overwrite.enabled", activeDisplayName)
                        : ImportText("import.overwrite.disabled", totalConflicts),
                    isChecked: overwriteChecked,
                    disabled: isBusy || (!settingsChecked && !snippetsChecked),
                    isHighContrast: isHighContrast,
                    onToggle: ToggleVsCodeImportOverwriteOnUi));
            }
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var statusNote = new Div
            {
                Class = "wb-ws-trust-note wb-vscode-import-status",
                Style = isHighContrast ? "background:#000000;border:1px solid #f38518;color:#ffffff;" : null,
                Children =
                [
                    Glyph(ArcIcons.Info, 13),
                    new Text(status) { Class = "wb-ws-trust-note-text" },
                ],
            };
            statusNote.Attributes["data-slot"] = "vscode-import-status";
            bodyChildren.Add(statusNote);
        }

        bool canConfirm = !isBusy
            && preview is not null
            && ((settingsChecked && preview.HasSettingsFile && preview.ImportableSettingsCount > 0)
                || (keybindingsChecked && preview.HasKeybindingsFile && preview.ImportableKeybindingsCount > 0)
                || (snippetsChecked && preview.ImportableSnippetFilesCount > 0));

        var cancelLabel = ImportText(isFirstRun ? "onboarding.skipImport" : "import.cancel");
        var cancelBtn = ActionButton(
            cancelLabel,
            "wb-dialog-button wb-vscode-import-cancel",
            CloseVsCodeImportDialogOnUi,
            new Text(cancelLabel));
        cancelBtn.Attributes["data-slot"] = "vscode-import-cancel";
        cancelBtn.Disabled = isBusy;
        if (isFirstRun)
            cancelBtn.Attributes["data-first-run-skip"] = "true";

        var confirmLabel = isBusy ? ImportText("import.inProgress") : ImportText("import.confirm", activeDisplayName);
        var confirmBtn = ActionButton(
            confirmLabel,
            canConfirm ? "wb-dialog-button wb-primary wb-vscode-import-confirm" : "wb-dialog-button wb-vscode-import-confirm",
            () =>
            {
                if (canConfirm)
                    TriggerVsCodeImportFromUi();
            },
            new Text(confirmLabel));
        confirmBtn.Attributes["data-slot"] = "vscode-import-confirm";
        confirmBtn.Disabled = !canConfirm;
        if (!canConfirm)
        {
            confirmBtn.Attributes["aria-disabled"] = "true";
            confirmBtn.Style = "opacity:0.5;pointer-events:none;";
        }

        var footerActions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;",
            Children = [cancelBtn, confirmBtn],
        };

        if (embedded)
        {
            bodyChildren.Add(new Div
            {
                Class = "wb-first-run-footer wb-first-run-footer-split",
                Children =
                [
                    FirstRunAction("onboarding.back", "first-run-import-back", BackFromFirstRunImportOnUi, primary: false, disabled: isBusy),
                    footerActions,
                ],
            });
            var inline = new Div { Class = "wb-first-run-content wb-first-run-import", Children = bodyChildren };
            inline.Attributes["data-slot"] = "vscode-import-dialog";
            inline.Attributes["data-first-run"] = "true";
            return inline;
        }

        bodyChildren.Add(new Div { Class = "wb-ws-trust-footer wb-vscode-import-footer", Children = [footerActions] });

        var card = new Div
        {
            Key = "vscode-import-dialog-card",
            TabIndex = 0,
            Class = "wb-ws-trust-modal wb-vscode-import-dialog wb-popover-enter",
            Style = isHighContrast
                ? "width:580px;max-height:calc(100vh - 48px);overflow-y:auto;background:#000000;border:1px solid #6fc3df;color:#ffffff;"
                : "width:580px;max-height:calc(100vh - 48px);overflow-y:auto;",
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = bodyChildren,
        };
        card.Attributes["data-slot"] = "vscode-import-dialog";
        card.Attributes["data-first-run"] = isFirstRun ? "true" : "false";
        card.Attributes["data-theme"] = themeId;
        card.Attributes["role"] = "dialog";
        card.Attributes["aria-modal"] = "true";
        card.Attributes["aria-label"] = headerTitle;

        var backdrop = new Div
        {
            Key = "vscode-import-backdrop",
            Class = "wb-ws-trust-backdrop wb-vscode-import-backdrop",
            OnClick = _ => CloseVsCodeImportDialogOnUi(),
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    CloseVsCodeImportDialogOnUi();
                }
            },
            Children = [card],
        };
        backdrop.Attributes["data-slot"] = "vscode-import-backdrop";
        return backdrop;
    }

    private Button BuildImportSourceCard(
        DetectedEditorProfile source,
        bool isSelected,
        bool isBusy,
        bool isHighContrast)
    {
        var tags = new List<string>(3);
        if (source.HasSettingsFile) tags.Add(ImportText("import.tag.settings"));
        if (source.HasKeybindingsFile) tags.Add(ImportText("import.tag.shortcuts"));
        if (source.SnippetFileCount > 0) tags.Add(ImportText("import.tag.snippets", source.SnippetFileCount));
        var tagSummary = tags.Count > 0 ? string.Join(" · ", tags) : ImportText("import.tag.folder");

        Node logoNode;
        if (AppBranding.TryGetEditorLogoImageSource(source.Kind) is { } rasterLogo)
        {
            var img = new Image
            {
                Source = rasterLogo,
                Alt = source.DisplayName,
                Width = 28,
                Height = 28,
                Class = "wb-import-source-logo",
            };
            img.Attributes["data-slot"] = $"vscode-import-source-logo-{source.Id}";
            logoNode = img;
        }
        else if (AppBranding.TryGetEditorLogoSvg(source.Kind) is { } svgLogo)
        {
            var svgNode = new Svg
            {
                Document = svgLogo,
                Width = 28,
                Height = 28,
                Class = "wb-import-source-logo",
            };
            svgNode.Attributes["data-slot"] = $"vscode-import-source-logo-{source.Id}";
            logoNode = svgNode;
        }
        else if (source.Kind == EditorImportSourceKind.Custom)
        {
            var folderBadge = new Div
            {
                Class = "wb-import-source-badge",
                Style = $"background:{source.AccentHex};color:#ffffff;",
                Children = [Glyph(ArcIcons.FolderOpen, 15)],
            };
            folderBadge.Attributes["data-slot"] = $"vscode-import-source-logo-{source.Id}";
            logoNode = folderBadge;
        }
        else
        {
            var fallbackBadge = new Div
            {
                Class = "wb-import-source-badge",
                Style = $"background:{source.AccentHex};color:#ffffff;",
                Children = [new Text(source.ShortBadge)],
            };
            fallbackBadge.Attributes["data-slot"] = $"vscode-import-source-logo-{source.Id}";
            logoNode = fallbackBadge;
        }

        var cardCopyChildren = new NodeList(2)
        {
            new Text(source.DisplayName) { Class = "wb-import-source-name wb-truncate" },
            new Text(tagSummary) { Class = "wb-import-source-meta wb-truncate" },
        };

        var cardChildren = new NodeList(3)
        {
            logoNode,
            new Div
            {
                Style = "display:flex;flex-direction:column;gap:1px;flex:1;min-width:0;",
                Children = cardCopyChildren,
            },
        };

        if (isSelected)
        {
            var check = Glyph(ArcIcons.Check, 13);
            check.Style = isHighContrast
                ? "width:13px;height:13px;flex-shrink:0;color:#6fc3df;"
                : "width:13px;height:13px;flex-shrink:0;color:#3794ff;";
            cardChildren.Add(check);
        }

        var cardBtn = new Button
        {
            Class = isSelected
                ? "wb-button wb-import-source-card wb-import-source-card-active"
                : "wb-button wb-import-source-card",
            Style = isHighContrast
                ? (isSelected
                    ? "background:#000000;border:1px solid #f38518;color:#ffffff;"
                    : "background:#000000;border:1px solid #6fc3df;color:#e0e0e0;")
                : (isBusy ? "opacity:0.7;" : null),
            OnClick = e =>
            {
                e.StopPropagation();
                if (!isBusy)
                    SelectImportSourceOnUi(source);
            },
            Children = cardChildren,
        };
        cardBtn.Attributes["type"] = "button";
        cardBtn.Attributes["aria-pressed"] = isSelected ? "true" : "false";
        cardBtn.Attributes["data-slot"] = $"vscode-import-source-{source.Id}";
        cardBtn.Attributes["title"] = source.UserDirectory;
        return cardBtn;
    }

    private static Button BuildImportOptionCheckboxRow(
        string slot,
        string label,
        string detail,
        bool isChecked,
        bool disabled,
        bool isHighContrast,
        Action onToggle)
    {
        var checkBoxMark = new Div
        {
            Class = isChecked ? "wb-ws-trust-check wb-ws-trust-check-on" : "wb-ws-trust-check",
            Children = isChecked ? [Glyph(ArcIcons.Check, 11)] : [],
        };

        var row = new Button
        {
            Class = "wb-button wb-ws-trust-parent-row wb-vscode-import-option",
            Style = isHighContrast
                ? (disabled ? "background:#000000;border:1px solid #6fc3df;color:#a0a0a0;opacity:0.6;" : "background:#000000;border:1px solid #6fc3df;color:#ffffff;")
                : (disabled ? "opacity:0.55;" : null),
            OnClick = e =>
            {
                e.StopPropagation();
                if (!disabled)
                    onToggle();
            },
            Children =
            [
                checkBoxMark,
                new Div
                {
                    Class = "wb-ws-trust-parent-copy",
                    Children =
                    [
                        new Text(label) { Class = "wb-ws-trust-parent-label" },
                        new Text(detail) { Class = "wb-ws-trust-parent-path wb-truncate" },
                    ],
                },
            ],
        };
        row.Attributes["type"] = "button";
        row.Attributes["role"] = "checkbox";
        row.Attributes["aria-checked"] = isChecked ? "true" : "false";
        if (disabled)
            row.Attributes["aria-disabled"] = "true";
        row.Attributes["data-slot"] = slot;
        return row;
    }
}
