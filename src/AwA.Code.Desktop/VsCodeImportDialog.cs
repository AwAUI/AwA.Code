using AwA.Arc;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Workspace;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// One-click VS Code User configuration importer modal dialog for <see cref="Workbench"/>.
/// Inspects <c>settings.json</c> &amp; <c>keybindings.json</c> via <see cref="VsCodeProfileImporter"/>,
/// merges selected items atomically, and live-reloads configuration + user keybindings.
/// </summary>
public sealed partial class Workbench
{
    private readonly State<bool> vsCodeImportDialogOpen = new(false);
    private readonly State<VsCodeImportPreview?> vsCodeImportPreview = new((VsCodeImportPreview?)null);
    private readonly State<bool> vsCodeImportSettingsChecked = new(true);
    private readonly State<bool> vsCodeImportKeybindingsChecked = new(true);
    private readonly State<bool> vsCodeImportOverwriteChecked = new(false);
    private readonly State<bool> vsCodeImportBusy = new(false);
    private readonly State<string?> vsCodeImportStatus = new((string?)null);

    private string? vsCodeImportSourceDirectory;
    private long vsCodeImportInspectSequence;

    internal bool IsVsCodeImportDialogOpenOnUi => vsCodeImportDialogOpen.Peek();
    internal State<bool> VsCodeImportDialogOpenState => vsCodeImportDialogOpen;
    internal State<VsCodeImportPreview?> VsCodeImportPreviewState => vsCodeImportPreview;
    internal State<bool> VsCodeImportSettingsCheckedState => vsCodeImportSettingsChecked;
    internal State<bool> VsCodeImportKeybindingsCheckedState => vsCodeImportKeybindingsChecked;
    internal State<bool> VsCodeImportOverwriteCheckedState => vsCodeImportOverwriteChecked;
    internal State<bool> VsCodeImportBusyState => vsCodeImportBusy;
    internal State<string?> VsCodeImportStatusState => vsCodeImportStatus;

    /// <summary>
    /// Opens the VS Code one-click import modal dialog and asynchronously inspects the detected
    /// (or <paramref name="explicitSourceDir"/>) VS Code User directory.
    /// </summary>
    internal void OpenVsCodeImportDialogOnUi(string? explicitSourceDir = null)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => OpenVsCodeImportDialogOnUi(explicitSourceDir));
            return;
        }

        CloseManageMenuOnUi();
        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        current.Peek()?.View?.HideSuggest();
        current.Peek()?.View?.HideHover();

        var detectedDir = VsCodeProfileImporter.TryDetectVsCodeUserDirectory(explicitSourceDir);
        vsCodeImportSourceDirectory = detectedDir;
        vsCodeImportDialogOpen.Value = true;
        vsCodeImportPreview.Value = null;
        vsCodeImportOverwriteChecked.Value = false;

        if (string.IsNullOrWhiteSpace(detectedDir))
        {
            vsCodeImportSettingsChecked.Value = false;
            vsCodeImportKeybindingsChecked.Value = false;
            vsCodeImportBusy.Value = false;
            vsCodeImportStatus.Value = string.IsNullOrWhiteSpace(explicitSourceDir)
                ? "未检测到本地 VS Code（或 VS Code Insiders）用户配置目录。"
                : $"指定的 VS Code 配置目录不存在：{explicitSourceDir}";
            return;
        }

        vsCodeImportSettingsChecked.Value = true;
        vsCodeImportKeybindingsChecked.Value = true;
        vsCodeImportBusy.Value = true;
        vsCodeImportStatus.Value = "正在扫描 VS Code 配置文件...";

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
                    preview = await VsCodeProfileImporter.InspectAsync(detectedDir, targetProfileDir, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    errorMsg = $"扫描 VS Code 配置失败：{ex.Message}";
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
                            vsCodeImportStatus.Value = errorMsg ?? "扫描 VS Code 配置失败。";
                            return;
                        }

                        vsCodeImportPreview.Value = preview;
                        vsCodeImportSettingsChecked.Value = preview.HasSettingsFile && preview.ImportableSettingsCount > 0;
                        vsCodeImportKeybindingsChecked.Value = preview.HasKeybindingsFile && preview.ImportableKeybindingsCount > 0;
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

        Interlocked.Increment(ref vsCodeImportInspectSequence);
        vsCodeImportDialogOpen.Value = false;
        vsCodeImportStatus.Value = null;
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
    /// Executes the configured VS Code import via <see cref="VsCodeProfileImporter.ImportAsync"/>,
    /// reloads live settings &amp; user keybindings, and shows a Workbench toast notification.
    /// </summary>
    internal async Task<VsCodeImportResult> ExecuteVsCodeImportAsync(CancellationToken ct = default)
    {
        var sourceDir = vsCodeImportSourceDirectory ?? vsCodeImportPreview.Peek()?.SourceDirectory;
        if (string.IsNullOrWhiteSpace(sourceDir))
        {
            var missingResult = new VsCodeImportResult(false, 0, 0, 0, 0, "未找到可导入的 VS Code 用户配置目录。");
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
            OverwriteExistingSettings: vsCodeImportOverwriteChecked.Peek());

        if (!importOptions.ImportSettings && !importOptions.ImportKeybindings)
        {
            var nothingResult = new VsCodeImportResult(false, 0, 0, 0, 0, "请至少选择一项要导入的配置（设置或快捷键）。");
            ApplyVsCodeImportUiState(busy: false, status: nothingResult.ErrorMessage, closeDialog: false);
            return nothingResult;
        }

        ApplyVsCodeImportUiState(busy: true, status: "正在导入 VS Code 配置...", closeDialog: false);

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
            var errMsg = result.ErrorMessage ?? "导入 VS Code 配置失败。";
            ApplyVsCodeImportUiState(busy: false, status: errMsg, closeDialog: false);
            ShowNotificationOnUi(
                NotificationSeverity.Error,
                errMsg,
                source: "VS Code 导入",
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
        }

        var summary =
            $"已导入 {result.ImportedSettingsCount} 项设置（跳过 {result.SkippedSettingsCount} 项），" +
            $"导入 {result.ImportedKeybindingsCount} 条快捷键（跳过 {result.SkippedKeybindingsCount} 条重复项）。";

        ApplyVsCodeImportUiState(busy: false, status: summary, closeDialog: true);
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            summary,
            source: "VS Code 导入",
            title: "已从 VS Code 导入配置");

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
                vsCodeImportDialogOpen.Value = false;
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Apply();
        else if (uiDispatcher.IsAlive)
            Post(Apply);
    }

    /// <summary>
    /// Renders the centered VS Code One-Click Config Importer modal dialog when open.
    /// Theme-aware across Dark Modern, Light Modern, and High Contrast Dark themes.
    /// </summary>
    internal Node? RenderVsCodeImportDialogOnUi()
    {
        if (!vsCodeImportDialogOpen.Value)
            return null;

        var preview = vsCodeImportPreview.Value;
        bool settingsChecked = vsCodeImportSettingsChecked.Value;
        bool keybindingsChecked = vsCodeImportKeybindingsChecked.Value;
        bool overwriteChecked = vsCodeImportOverwriteChecked.Value;
        bool isBusy = vsCodeImportBusy.Value;
        var status = vsCodeImportStatus.Value;
        var themeId = EffectiveColorThemeIdOnUi;
        bool isHighContrast = themeId.Contains("High Contrast", StringComparison.OrdinalIgnoreCase)
            || themeId.Contains("hc", StringComparison.OrdinalIgnoreCase);

        var headerIcon = Glyph(ArcIcons.Download, 20);
        headerIcon.Style = isHighContrast
            ? "width:20px;height:20px;flex-shrink:0;pointer-events:none;color:#6fc3df;"
            : "width:20px;height:20px;flex-shrink:0;pointer-events:none;color:#3794ff;";

        var bodyChildren = new NodeList
        {
            new Div
            {
                Class = "wb-ws-trust-header wb-vscode-import-header",
                Children =
                [
                    headerIcon,
                    new Text("从 VS Code 导入配置") { Class = "wb-ws-trust-title wb-vscode-import-title" },
                ],
            },
            new Text("一键将现有 VS Code 的用户设置（settings.json）和自定义快捷键（keybindings.json）安全合并到当前 AwA.Code 配置目录。")
            {
                Class = "wb-ws-trust-desc wb-vscode-import-desc",
            },
        };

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

            if (preview.HasSettingsFile && preview.ConflictingSettingsCount > 0)
            {
                bodyChildren.Add(BuildImportOptionCheckboxRow(
                    slot: "vscode-import-overwrite-checkbox",
                    label: "覆盖当前 AwA.Code 中已存在的同名设置",
                    detail: overwriteChecked
                        ? $"将使用 VS Code 的值覆盖 {preview.ConflictingSettingsCount} 项冲突设置"
                        : $"默认保留当前 AwA.Code 的 {preview.ConflictingSettingsCount} 项已有设置",
                    isChecked: overwriteChecked,
                    disabled: isBusy || !settingsChecked,
                    isHighContrast: isHighContrast,
                    onToggle: ToggleVsCodeImportOverwriteOnUi));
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
                || (keybindingsChecked && preview.HasKeybindingsFile && preview.ImportableKeybindingsCount > 0));

        var cancelBtn = ActionButton(
            "取消",
            "wb-dialog-button wb-vscode-import-cancel",
            CloseVsCodeImportDialogOnUi,
            new Text("取消"));
        cancelBtn.Attributes["data-slot"] = "vscode-import-cancel";

        var confirmLabel = isBusy ? "导入中..." : "开始导入";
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

        bodyChildren.Add(new Div
        {
            Class = "wb-ws-trust-footer wb-vscode-import-footer",
            Children = [cancelBtn, confirmBtn],
        });

        var card = new Div
        {
            Key = "vscode-import-dialog-card",
            TabIndex = 0,
            Class = "wb-ws-trust-modal wb-vscode-import-dialog wb-popover-enter",
            Style = isHighContrast ? "background:#000000;border:1px solid #6fc3df;color:#ffffff;" : null,
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = bodyChildren,
        };
        card.Attributes["data-slot"] = "vscode-import-dialog";
        card.Attributes["data-theme"] = themeId;
        card.Attributes["role"] = "dialog";
        card.Attributes["aria-modal"] = "true";
        card.Attributes["aria-label"] = "从 VS Code 导入配置";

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
