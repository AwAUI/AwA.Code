using AwA.Arc;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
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
    internal bool IsFirstRunImportOnboardingActiveOnUi => vsCodeImportDialogOpen.Peek() && vsCodeImportIsFirstRun.Peek();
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
    /// Evaluates first-run onboarding on initial workbench mount. When <see cref="WorkbenchOptions.EnableFirstRunImportPrompt"/>
    /// is enabled, <c>onboarding.json</c> has not yet been completed, and at least one compatible editor profile
    /// (VS Code, Cursor, Windsurf, Trae, Antigravity, Kiro, etc.) is detected locally, schedules the first-run
    /// import wizard and defers the Workspace Trust startup modal until the user completes or skips onboarding.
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

        if (GetFirstRunOnboardingStore().IsCompleted())
            return false;

        var detected = VsCodeProfileImporter.DetectInstalledEditorProfiles(
            customDirectory: null,
            platformConfigRootOverride: options.FirstRunImportConfigRootOverrideForTesting);
        if (detected.Count == 0)
            return false;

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
                    || IsWorkspaceTrustPromptOpenOnUi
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

                OpenImportWizardOnUi(explicitSourceDir: null, isFirstRun: true, preDetectedSources: detected);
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
                    platformConfigRootOverride: options.FirstRunImportConfigRootOverrideForTesting);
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
            initialDir = initialSelected?.UserDirectory ?? VsCodeProfileImporter.TryDetectVsCodeUserDirectory();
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
                ? "未自动检测到本地 VS Code / Cursor / Windsurf 等编辑器配置目录，可点击「选择其他目录...」手动指定。"
                : $"指定的配置目录不存在：{explicitSourceDir}";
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

        if (Root?.StorageProvider is not { } storage)
        {
            vsCodeImportStatus.Value = "当前平台没有可用的目录选择器。";
            return;
        }

        Run(
            async () =>
            {
                var pickerOptions = new FilePickerOptions
                {
                    Title = "选择编辑器用户配置目录（例如 Code/User 或 Cursor/User）",
                };
                return (await storage.OpenFolderAsync(pickerOptions))?.Path;
            },
            pickedPath =>
            {
                if (string.IsNullOrWhiteSpace(pickedPath) || !vsCodeImportDialogOpen.Peek())
                    return;

                var resolved = VsCodeProfileImporter.TryDetectVsCodeUserDirectory(pickedPath);
                if (string.IsNullOrWhiteSpace(resolved))
                {
                    vsCodeImportStatus.Value = $"所选目录不可用：{pickedPath}";
                    return;
                }

                var customDetected = VsCodeProfileImporter.DetectInstalledEditorProfiles(
                    customDirectory: resolved,
                    platformConfigRootOverride: "\0");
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

    private void StartInspectSelectedImportSourceOnUi(string sourceDirectory, string displayName)
    {
        vsCodeImportSettingsChecked.Value = true;
        vsCodeImportKeybindingsChecked.Value = true;
        vsCodeImportSnippetsChecked.Value = true;
        vsCodeImportBusy.Value = true;
        vsCodeImportStatus.Value = $"正在扫描 {displayName} 配置文件...";

        var inspectSeq = Interlocked.Increment(ref vsCodeImportInspectSequence);
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        var targetProfileDir = ProfileDirectory;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "vscode_import.inspect",
            async ct =>
            {
                VsCodeImportPreview? preview = null;
                string? errorMsg = null;
                try
                {
                    preview = await VsCodeProfileImporter.InspectAsync(sourceDirectory, targetProfileDir, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    errorMsg = $"扫描 {displayName} 配置失败：{ex.Message}";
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
                            vsCodeImportStatus.Value = errorMsg ?? $"扫描 {displayName} 配置失败。";
                            return;
                        }

                        vsCodeImportPreview.Value = preview;
                        vsCodeImportSettingsChecked.Value = preview.HasSettingsFile && preview.ImportableSettingsCount > 0;
                        vsCodeImportKeybindingsChecked.Value = preview.HasKeybindingsFile && preview.ImportableKeybindingsCount > 0;
                        vsCodeImportSnippetsChecked.Value = preview.ImportableSnippetFilesCount > 0;
                        vsCodeImportStatus.Value = preview.Warnings.Count > 0
                            ? string.Join("；", preview.Warnings)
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

        if (wasFirstRun)
        {
            GetFirstRunOnboardingStore().MarkCompleted(action: "skipped");
            FlushPendingPostOnboardingTrustEvaluation();
        }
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
        var sourceDir = vsCodeImportSourceDirectory ?? vsCodeImportPreview.Peek()?.SourceDirectory;
        var selectedSource = vsCodeImportSelectedSource.Peek();
        var displayName = selectedSource is { Kind: not EditorImportSourceKind.Custom }
            ? selectedSource.DisplayName
            : VsCodeProfileImporter.InferSourceDisplayName(sourceDir);
        var notificationSource = selectedSource is { Kind: not EditorImportSourceKind.Custom and not EditorImportSourceKind.VsCode and not EditorImportSourceKind.VsCodeInsiders }
            ? $"{selectedSource.DisplayName} 导入"
            : "VS Code 导入";

        if (string.IsNullOrWhiteSpace(sourceDir))
        {
            var missingResult = new VsCodeImportResult(false, 0, 0, 0, 0, "未找到可导入的编辑器用户配置目录。");
            ApplyVsCodeImportUiState(busy: false, status: missingResult.ErrorMessage, closeDialog: false);
            return missingResult;
        }

        if (vsCodeImportBusy.Peek())
        {
            return new VsCodeImportResult(false, 0, 0, 0, 0, "正在导入中，请稍候。");
        }

        var importOptions = new VsCodeImportOptions(
            ImportSettings: vsCodeImportSettingsChecked.Peek(),
            ImportKeybindings: vsCodeImportKeybindingsChecked.Peek(),
            OverwriteExistingSettings: vsCodeImportOverwriteChecked.Peek(),
            ImportSnippets: vsCodeImportSnippetsChecked.Peek());

        if (!importOptions.ImportSettings && !importOptions.ImportKeybindings && !importOptions.ImportSnippets)
        {
            var nothingResult = new VsCodeImportResult(false, 0, 0, 0, 0, "请至少选择一项要导入的配置（设置、快捷键或代码片段）。");
            ApplyVsCodeImportUiState(busy: false, status: nothingResult.ErrorMessage, closeDialog: false);
            return nothingResult;
        }

        ApplyVsCodeImportUiState(busy: true, status: $"正在从 {displayName} 导入配置...", closeDialog: false);

        VsCodeImportResult result;
        try
        {
            result = await VsCodeProfileImporter.ImportAsync(sourceDir, ProfileDirectory, importOptions, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ApplyVsCodeImportUiState(busy: false, status: "已取消导入。", closeDialog: false);
            throw;
        }
        catch (Exception ex)
        {
            result = new VsCodeImportResult(false, 0, 0, 0, 0, $"导入失败：{ex.Message}");
        }

        if (!result.Succeeded)
        {
            var errMsg = result.ErrorMessage ?? $"从 {displayName} 导入配置失败。";
            ApplyVsCodeImportUiState(busy: false, status: errMsg, closeDialog: false);
            ShowNotificationOnUi(
                NotificationSeverity.Error,
                errMsg,
                source: notificationSource,
                title: "配置导入失败");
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

        GetFirstRunOnboardingStore().MarkCompleted(
            action: "imported",
            importedFromId: selectedSource?.Id ?? "vscode",
            importedFromName: displayName,
            importedFromPath: sourceDir);

        var snippetSegment = result.ImportedSnippetFilesCount > 0 || result.SkippedSnippetFilesCount > 0
            ? $"，导入 {result.ImportedSnippetFilesCount} 个代码片段文件" +
              (result.SkippedSnippetFilesCount > 0 ? $"（跳过 {result.SkippedSnippetFilesCount} 个已有文件）" : string.Empty)
            : string.Empty;

        var summary =
            $"已导入 {result.ImportedSettingsCount} 项设置（跳过 {result.SkippedSettingsCount} 项），" +
            $"导入 {result.ImportedKeybindingsCount} 条快捷键（跳过 {result.SkippedKeybindingsCount} 条重复项）{snippetSegment}。";

        ApplyVsCodeImportUiState(busy: false, status: summary, closeDialog: true);
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            summary,
            source: notificationSource,
            title: $"已从 {displayName} 导入配置");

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

    private void ApplyVsCodeImportUiState(bool busy, string? status, bool closeDialog)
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
    internal Node? RenderVsCodeImportDialogOnUi()
    {
        if (!vsCodeImportDialogOpen.Value)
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

        Node headerLeadingIcon;
        if (isFirstRun && AppBranding.LogoImageSource is { } brandLogo)
        {
            headerLeadingIcon = new Image
            {
                Source = brandLogo,
                Alt = "AwA.Code",
                Width = 26,
                Height = 26,
                Style = "width:26px;height:26px;flex-shrink:0;",
            };
        }
        else
        {
            var iconNode = Glyph(ArcIcons.Download, 20);
            iconNode.Style = isHighContrast
                ? "width:20px;height:20px;flex-shrink:0;pointer-events:none;color:#6fc3df;"
                : "width:20px;height:20px;flex-shrink:0;pointer-events:none;color:#3794ff;";
            headerLeadingIcon = iconNode;
        }

        var headerTitle = isFirstRun ? "欢迎使用 AwA.Code" : "从 VS Code / Cursor 等导入配置";
        var headerChildren = new NodeList
        {
            headerLeadingIcon,
            new Text(headerTitle) { Class = "wb-ws-trust-title wb-vscode-import-title" },
        };
        if (isFirstRun)
        {
            var firstRunBadge = new Div
            {
                Class = "wb-import-first-run-pill",
                Style = isHighContrast ? "background:#000000;border:1px solid #6fc3df;color:#6fc3df;" : null,
                Children = [new Text("首次启动向导")],
            };
            firstRunBadge.Attributes["data-slot"] = "vscode-import-first-run-badge";
            headerChildren.Add(firstRunBadge);
        }

        var subtitleText = isFirstRun
            ? "检测到本机已安装兼容编辑器，您可以一键迁移用户设置（settings.json）、快捷键（keybindings.json）和代码片段（snippets），无缝开启开发。"
            : "选择本机已安装的 VS Code、Cursor、Windsurf、Trae、Antigravity、Kiro 或自定义目录，将设置、快捷键和代码片段安全合并到当前 AwA.Code。";

        var bodyChildren = new NodeList
        {
            new Div
            {
                Class = "wb-ws-trust-header wb-vscode-import-header",
                Children = headerChildren,
            },
            new Text(subtitleText)
            {
                Class = "wb-ws-trust-desc wb-vscode-import-desc",
            },
        };

        // ---- Multi-IDE Source Selector Grid ----
        var browseBtn = ActionButton(
            "选择其他目录...",
            "wb-button wb-import-browse-btn",
            BrowseCustomImportDirectoryOnUi,
            Glyph(ArcIcons.FolderOpen, 12),
            new Text("选择其他目录..."));
        browseBtn.Attributes["data-slot"] = "vscode-import-browse-custom";
        if (isBusy)
        {
            browseBtn.Attributes["aria-disabled"] = "true";
            browseBtn.Style = "opacity:0.5;pointer-events:none;";
        }

        var sourceHeaderLabel = detectedSources.Count > 0
            ? $"选择迁移来源（检测到 {detectedSources.Count} 个编辑器）"
            : "选择迁移来源";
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

        var sourceDisplay = preview?.SourceDirectory ?? vsCodeImportSourceDirectory ?? "未检测到目录";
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
                ? $"检测到 {preview.ImportableSettingsCount} 项设置（{newSettingsCount} 项新增，{preview.ConflictingSettingsCount} 项已存在）"
                : "未找到 settings.json";

            bodyChildren.Add(BuildImportOptionCheckboxRow(
                slot: "vscode-import-settings-checkbox",
                label: "导入用户设置（settings.json）",
                detail: settingsDetail,
                isChecked: settingsChecked,
                disabled: isBusy || !preview.HasSettingsFile || preview.ImportableSettingsCount == 0,
                isHighContrast: isHighContrast,
                onToggle: ToggleVsCodeImportSettingsOnUi));

            if (preview.HasSettingsFile && preview.PreviewSettingKeys.Count > 0)
            {
                var keysPreview = string.Join(", ", preview.PreviewSettingKeys.Take(6));
                if (preview.ImportableSettingsCount > 6)
                    keysPreview += $" 等共 {preview.ImportableSettingsCount} 项";

                var previewNote = new Div
                {
                    Class = "wb-ws-trust-note wb-vscode-import-preview-keys",
                    Style = isHighContrast ? "background:#000000;border:1px solid #6fc3df;color:#ffffff;" : null,
                    Children =
                    [
                        Glyph(ArcIcons.SlidersHorizontal, 12),
                        new Text($"预览键：{keysPreview}") { Class = "wb-ws-trust-note-text wb-truncate" },
                    ],
                };
                previewNote.Attributes["data-slot"] = "vscode-import-preview-keys";
                bodyChildren.Add(previewNote);
            }

            // Keybindings toggle row
            var kbDetail = preview.HasKeybindingsFile
                ? $"检测到 {preview.ImportableKeybindingsCount} 条新快捷键（{preview.DuplicateKeybindingsCount} 条重复项将自动跳过）"
                : "未找到 keybindings.json";

            bodyChildren.Add(BuildImportOptionCheckboxRow(
                slot: "vscode-import-keybindings-checkbox",
                label: "导入键盘快捷键（keybindings.json）",
                detail: kbDetail,
                isChecked: keybindingsChecked,
                disabled: isBusy || !preview.HasKeybindingsFile || preview.ImportableKeybindingsCount == 0,
                isHighContrast: isHighContrast,
                onToggle: ToggleVsCodeImportKeybindingsOnUi));

            // User snippets toggle row
            int newSnippetsCount = Math.Max(0, preview.ImportableSnippetFilesCount - preview.ExistingSnippetFilesCount);
            var snippetNames = preview.PreviewSnippetFiles is { Count: > 0 }
                ? $"：{string.Join(", ", preview.PreviewSnippetFiles.Take(4))}{(preview.ImportableSnippetFilesCount > 4 ? " 等" : string.Empty)}"
                : string.Empty;
            var snippetsDetail = preview.ImportableSnippetFilesCount > 0
                ? $"检测到 {preview.ImportableSnippetFilesCount} 个片段文件（{newSnippetsCount} 个新增，{preview.ExistingSnippetFilesCount} 个已存在）{snippetNames}"
                : "未找到用户代码片段（snippets/）";

            bodyChildren.Add(BuildImportOptionCheckboxRow(
                slot: "vscode-import-snippets-checkbox",
                label: "导入用户代码片段（snippets/）",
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
                    label: "覆盖当前 AwA.Code 中已存在的同名配置",
                    detail: overwriteChecked
                        ? $"将使用 {activeDisplayName} 的内容覆盖已存在的冲突设置/代码片段"
                        : $"默认保留当前 AwA.Code 已有的 {totalConflicts} 项配置",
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

        var cancelLabel = isFirstRun ? "跳过，从零开始" : "取消";
        var cancelBtn = ActionButton(
            cancelLabel,
            "wb-dialog-button wb-vscode-import-cancel",
            CloseVsCodeImportDialogOnUi,
            new Text(cancelLabel));
        cancelBtn.Attributes["data-slot"] = "vscode-import-cancel";
        if (isFirstRun)
            cancelBtn.Attributes["data-first-run-skip"] = "true";

        var confirmLabel = isBusy
            ? "导入中..."
            : (isFirstRun ? $"从 {activeDisplayName} 一键导入" : $"从 {activeDisplayName} 导入");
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

        var footerChildren = new NodeList();
        if (isFirstRun)
        {
            footerChildren.Add(new Text("稍后也可在「文件」菜单或设置齿轮中随时导入")
            {
                Class = "wb-import-footer-hint",
            });
        }
        footerChildren.Add(footerActions);

        bodyChildren.Add(new Div
        {
            Class = isFirstRun
                ? "wb-ws-trust-footer wb-vscode-import-footer wb-import-footer-split"
                : "wb-ws-trust-footer wb-vscode-import-footer",
            Children = footerChildren,
        });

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
        if (source.HasSettingsFile) tags.Add("设置");
        if (source.HasKeybindingsFile) tags.Add("快捷键");
        if (source.SnippetFileCount > 0) tags.Add($"片段 {source.SnippetFileCount}");
        var tagSummary = tags.Count > 0 ? string.Join(" · ", tags) : "配置目录";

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
