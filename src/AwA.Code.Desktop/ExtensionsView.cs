using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;
using AwAUI.Platform;
using AwAUI.UI;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private readonly State<ExtensionCatalogSnapshot> extensionCatalog;
    private readonly State<ExtensionHostStatusSnapshot> extensionHostStatus;
    private readonly State<string> vsixInputPath = new("");
    private readonly State<bool> showLocalVsixInput = new(false);
    private readonly State<string?> extensionNotice = new((string?)null);
    private readonly State<bool> extensionBusy = new(false);
    private readonly State<InstalledExtensionDescriptor?> trustPrompt = new((InstalledExtensionDescriptor?)null);
    private readonly State<string?> upgradeTargetExtensionId = new((string?)null);
    private bool extensionCatalogLoadedOnMount;

    public bool IsExtensionBusy => extensionBusy.Peek();
    internal State<bool> ShowLocalVsixInputState => showLocalVsixInput;

    internal void ToggleLocalVsixInputOnUi()
    {
        if (showLocalVsixInput.Peek() && upgradeTargetExtensionId.Peek() is not null)
            upgradeTargetExtensionId.Value = null;
        showLocalVsixInput.Value = !showLocalVsixInput.Peek();
    }

    private async Task LoadExtensionsCatalogOnMountAsync()
    {
        try
        {
            var snapshot = extensions.ProjectDisplayCatalog(await extensions.InitializeAsync().ConfigureAwait(false));
            Post(() =>
            {
                extensionCatalogLoadedOnMount = true;
                extensionCatalog.Value = snapshot;
                extensionHostStatus.Value = extensions.GetStatusSnapshot();
                SyncExtensionConfigurationSchemas(snapshot);
                commandService?.SyncContributions();
                ScheduleContributedViewActivationOnUi(snapshot);
                if (folder.Peek() is { Length: > 0 } loadedRoot)
                    ScheduleWorkspaceCSharpRecommendationCheckOnUi(loadedRoot);
            });
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                error.Value = $"加载扩展配置失败：{ex.Message}";
                extensionHostStatus.Value = extensions.GetStatusSnapshot();
            });
        }
    }

    // ---- Public async APIs (also used by integration/E2E tests) ----

    public async Task<ExtensionCatalogSnapshot> ReloadExtensionsAsync(CancellationToken cancellation = default)
    {
        var snapshot = extensions.ProjectDisplayCatalog(await extensions.InitializeAsync(cancellation).ConfigureAwait(false));
        await InvokeOnUiAsync(() =>
        {
            extensionCatalog.Value = snapshot;
            extensionHostStatus.Value = extensions.GetStatusSnapshot();
            SyncExtensionConfigurationSchemas(snapshot);
            commandService?.SyncContributions();
            return true;
        }, cancellation).ConfigureAwait(false);
        return snapshot;
    }

    public async Task<VsixOperationResult> InstallVsixAsync(string vsixPath, CancellationToken cancellation = default)
    {
        var result = await extensions.InstallLocalVsixAsync(vsixPath, cancellation).ConfigureAwait(false);
        await InvokeOnUiAsync(() =>
        {
            ApplyInstallResultOnUi(result);
            return true;
        }, cancellation).ConfigureAwait(false);
        return result;
    }

    public Task<VsixOperationResult> TrustAndEnableExtensionAsync(string extensionId, CancellationToken cancellation = default) =>
        TrustAndEnableExtensionCoreAsync(extensionId, expectedPackageSha256: null, expectedEntryDirectory: null, cancellation);

    public Task<VsixOperationResult> TrustAndEnableExtensionAsync(
        string extensionId,
        string expectedPackageSha256,
        string expectedEntryDirectory,
        CancellationToken cancellation = default) =>
        TrustAndEnableExtensionCoreAsync(extensionId, expectedPackageSha256, expectedEntryDirectory, cancellation);

    private async Task<VsixOperationResult> TrustAndEnableExtensionCoreAsync(
        string extensionId,
        string? expectedPackageSha256,
        string? expectedEntryDirectory,
        CancellationToken cancellation)
    {
        var result = await extensions
            .TrustAndEnableAsync(extensionId, expectedPackageSha256, expectedEntryDirectory, cancellation)
            .ConfigureAwait(false);
        await InvokeOnUiAsync(() =>
        {
            ApplyEnableResultOnUi(result);
            return true;
        }, cancellation).ConfigureAwait(false);
        return result;
    }

    public async Task<VsixOperationResult> DisableExtensionAsync(string extensionId, CancellationToken cancellation = default)
    {
        var result = await extensions.DisableAsync(extensionId, cancellation).ConfigureAwait(false);
        await InvokeOnUiAsync(() =>
        {
            ApplyDisableResultOnUi(extensionId, result);
            return true;
        }, cancellation).ConfigureAwait(false);
        return result;
    }

    public async Task<VsixOperationResult> UpgradeExtensionAsync(
        string extensionId,
        string vsixPath,
        CancellationToken cancellation = default)
    {
        var result = await extensions.UpgradeAsync(extensionId, vsixPath, cancellation).ConfigureAwait(false);
        await InvokeOnUiAsync(() =>
        {
            ApplyUpgradeResultOnUi(result);
            return true;
        }, cancellation).ConfigureAwait(false);
        return result;
    }

    public async Task<VsixOperationResult> RollbackExtensionAsync(string extensionId, CancellationToken cancellation = default)
    {
        var result = await extensions.RollbackAsync(extensionId, cancellation).ConfigureAwait(false);
        await InvokeOnUiAsync(() =>
        {
            ApplyRollbackResultOnUi(result);
            return true;
        }, cancellation).ConfigureAwait(false);
        return result;
    }

    public async Task<VsixOperationResult> UninstallExtensionAsync(string extensionId, CancellationToken cancellation = default)
    {
        var result = await extensions.UninstallAsync(extensionId, cancellation).ConfigureAwait(false);
        await InvokeOnUiAsync(() =>
        {
            ApplyUninstallResultOnUi(extensionId, result);
            return true;
        }, cancellation).ConfigureAwait(false);
        return result;
    }

    private void ApplyInstallResultOnUi(VsixOperationResult result)
    {
        extensionCatalog.Value = extensions.ProjectDisplayCatalog(result.Snapshot);
        extensionHostStatus.Value = extensions.GetStatusSnapshot();
        SyncExtensionConfigurationSchemas(result.Snapshot);
        commandService?.SyncContributions();
        if (result.Succeeded)
            ScheduleContributedViewActivationOnUi(result.Snapshot);
        if (result.Succeeded && result.Extension is { } ext)
        {
            extensionNotice.Value = ext.IsLanguagePack ? L("languagePack.installed", ext.ExtensionId) :
                $"已安装 {ext.ExtensionId} v{ext.Version}（默认禁用，需显式信任后启用）。";
            vsixInputPath.Value = "";
            showLocalVsixInput.Value = false;
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? $"安装 VSIX 失败（{result.FailureCode}）。";
        }
    }

    private void ApplyEnableResultOnUi(VsixOperationResult result)
    {
        extensionCatalog.Value = extensions.ProjectDisplayCatalog(result.Snapshot);
        extensionHostStatus.Value = extensions.GetStatusSnapshot();
        SyncExtensionConfigurationSchemas(result.Snapshot);
        commandService?.SyncContributions();
        if (result.Succeeded)
            ScheduleContributedViewActivationOnUi(result.Snapshot);
        if (result.Succeeded && result.Extension is { } ext)
        {
            if (ext.IsLanguagePack)
            {
                string message = L("languagePack.enabled", ext.ExtensionId);
                extensionNotice.Value = message;
                ShowNotificationOnUi(NotificationSeverity.Info, message, source: L("languagePack.enable"), actions:
                    [new WorkbenchNotificationAction(L("locale.title"), IsPrimary: true, OnInvoke: OpenDisplayLanguagePickerOnUi)]);
            }
            else
                extensionNotice.Value = $"已信任并启用 {ext.ExtensionId} v{ext.Version}（摘要 {ShortHash(ext.PackageSha256)}）。";
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? $"启用扩展失败（{result.FailureCode}）。";
        }
    }

    private void ApplyDisableResultOnUi(string extensionId, VsixOperationResult result)
    {
        extensionCatalog.Value = extensions.ProjectDisplayCatalog(result.Snapshot);
        extensionHostStatus.Value = extensions.GetStatusSnapshot();
        SyncExtensionConfigurationSchemas(result.Snapshot);
        commandService?.SyncContributions();
        if (result.Succeeded)
            ScheduleContributedViewActivationOnUi(result.Snapshot);
        if (result.Succeeded)
        {
            extensionNotice.Value = result.Extension?.IsLanguagePack == true ? L("languagePack.disabled", extensionId) : $"已禁用 {extensionId}。";
            error.Value = null;
        }
        else
        {
            error.Value = result.FailureMessage ?? $"禁用扩展失败（{result.FailureCode}）。";
        }
    }

    private void ApplyUpgradeResultOnUi(VsixOperationResult result)
    {
        extensionCatalog.Value = extensions.ProjectDisplayCatalog(result.Snapshot);
        extensionHostStatus.Value = extensions.GetStatusSnapshot();
        SyncExtensionConfigurationSchemas(result.Snapshot);
        commandService?.SyncContributions();
        if (result.Succeeded)
            ScheduleContributedViewActivationOnUi(result.Snapshot);
        if (result.Succeeded && result.Extension is { } ext)
        {
            extensionNotice.Value = ext.IsLanguagePack ? L(ext.IsEnabled ? "languagePack.enabled" : "languagePack.updated", ext.ExtensionId) :
                $"已将 {ext.ExtensionId} 升级至 v{ext.Version}（新包摘要需重新信任）。";
            upgradeTargetExtensionId.Value = null;
            vsixInputPath.Value = "";
            showLocalVsixInput.Value = false;
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? $"升级扩展失败（{result.FailureCode}）。";
        }
    }

    private void ApplyRollbackResultOnUi(VsixOperationResult result)
    {
        extensionCatalog.Value = extensions.ProjectDisplayCatalog(result.Snapshot);
        extensionHostStatus.Value = extensions.GetStatusSnapshot();
        SyncExtensionConfigurationSchemas(result.Snapshot);
        commandService?.SyncContributions();
        if (result.Succeeded)
            ScheduleContributedViewActivationOnUi(result.Snapshot);
        if (result.Succeeded && result.Extension is { } ext)
        {
            extensionNotice.Value = $"已将 {ext.ExtensionId} 回退至 v{ext.Version}。";
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? $"回退扩展失败（{result.FailureCode}）。";
        }
    }

    private void ApplyUninstallResultOnUi(string extensionId, VsixOperationResult result)
    {
        bool wasLanguagePack = extensionCatalog.Peek().FindExtension(extensionId)?.IsLanguagePack == true;
        extensionCatalog.Value = extensions.ProjectDisplayCatalog(result.Snapshot);
        extensionHostStatus.Value = extensions.GetStatusSnapshot();
        SyncExtensionConfigurationSchemas(result.Snapshot);
        commandService?.SyncContributions();
        if (result.Succeeded)
            ScheduleContributedViewActivationOnUi(result.Snapshot);
        if (result.Succeeded)
        {
            extensionNotice.Value = wasLanguagePack ? L("languagePack.uninstalled", extensionId) : $"已卸载 {extensionId}。";
            error.Value = null;
        }
        else
        {
            error.Value = result.FailureMessage ?? $"卸载扩展失败（{result.FailureCode}）。";
        }
    }

    public Task<ExtensionCommandResult> ExecuteExtensionCommandAsync(
        string commandId,
        object?[]? args = null,
        CancellationToken cancellation = default) =>
        extensions.ExecuteExtensionCommandAsync(commandId, args, cancellation);

    public Task FlushExtensionHostSyncAsync(CancellationToken cancellation = default) =>
        extensions.FlushActiveHostSyncAsync(cancellation);

    public Task StopExtensionHostAsync(CancellationToken cancellation = default) =>
        extensions.StopHostAsync("扩展宿主已停止。", cancellation);

    public bool IsExtensionTrusted(string extensionId) =>
        extensionCatalog.Peek().FindExtension(extensionId) is { } ext && extensions.IsTrusted(ext);

    // ---- UI action helpers ----

    /// <summary>
    /// Runs an extension management operation off the UI thread and clears <see cref="extensionBusy"/>
    /// atomically in the exact same UI callback that publishes the updated catalog snapshot,
    /// so newly rendered action buttons can never race against a stale busy flag.
    /// </summary>
    private void RunExtensionAction<TResult>(Func<Task<TResult>> backgroundWork, Action<TResult> applyOnUi)
    {
        if (extensionBusy.Peek()) return;
        extensionBusy.Value = true;
        error.Value = null;
        _ = Complete();

        async Task Complete()
        {
            try
            {
                var result = await backgroundWork().ConfigureAwait(false);
                Post(() =>
                {
                    extensionBusy.Value = false;
                    applyOnUi(result);
                });
            }
            catch (Exception ex)
            {
                Post(() =>
                {
                    extensionBusy.Value = false;
                    error.Value = ex.Message;
                    extensionHostStatus.Value = extensions.GetStatusSnapshot();
                });
            }
        }
    }

    private void PickVsixPackage(string? targetExtensionId = null)
    {
        var typedPath = vsixInputPath.Peek().Trim();
        if (targetExtensionId is not null && !string.IsNullOrEmpty(typedPath))
        {
            RunExtensionAction(() => extensions.UpgradeAsync(targetExtensionId, typedPath), ApplyUpgradeResultOnUi);
            return;
        }

        if (Root?.StorageProvider is not { } storage)
        {
            showLocalVsixInput.Value = true;
            if (targetExtensionId is not null)
            {
                upgradeTargetExtensionId.Value = targetExtensionId;
                extensionNotice.Value = $"请在上方输入 {targetExtensionId} 的新版本 .vsix 路径后点击升级。";
            }
            else
            {
                error.Value = "当前平台没有可用的文件选择器，请直接在输入框填写本地 .vsix 路径。";
            }
            return;
        }

        RunExtensionAction<VsixOperationResult?>(
            async () =>
            {
                var picker = new FilePickerOptions
                {
                    Title = targetExtensionId is null ? "选择本地 VSIX 扩展包" : $"选择 {targetExtensionId} 的升级 VSIX 包",
                };
                var vsixType = new FilePickerFileType("VS Code 扩展包 (*.vsix)");
                vsixType.Patterns.Add("*.vsix");
                picker.FileTypes.Add(vsixType);

                var picked = await storage.OpenFileAsync(picker).ConfigureAwait(false);
                if (picked is null || string.IsNullOrWhiteSpace(picked.Path))
                    return null;

                return targetExtensionId is null
                    ? await extensions.InstallLocalVsixAsync(picked.Path).ConfigureAwait(false)
                    : await extensions.UpgradeAsync(targetExtensionId, picked.Path).ConfigureAwait(false);
            },
            result =>
            {
                if (result is null)
                {
                    extensionHostStatus.Value = extensions.GetStatusSnapshot();
                    return;
                }
                if (targetExtensionId is null)
                    ApplyInstallResultOnUi(result);
                else
                    ApplyUpgradeResultOnUi(result);
            });
    }

    private void SubmitLocalVsixPath()
    {
        var path = vsixInputPath.Peek().Trim();
        if (string.IsNullOrEmpty(path))
        {
            error.Value = "请先选择或输入本地 .vsix 文件路径。";
            return;
        }

        var upgradeId = upgradeTargetExtensionId.Peek();
        if (!string.IsNullOrEmpty(upgradeId))
            RunExtensionAction(() => extensions.UpgradeAsync(upgradeId, path), ApplyUpgradeResultOnUi);
        else
            RunExtensionAction(() => extensions.InstallLocalVsixAsync(path), ApplyInstallResultOnUi);
    }

    private static string ShortHash(string sha256) =>
        sha256.Length > 12 ? sha256[..12] : sha256;

    private (string Label, string CssClass) DescribeStatus(InstalledExtensionDescriptor ext, bool trusted)
    {
        if (!ext.IsEnabled)
            return ("已禁用", "wb-ext-badge-muted");
        if (!trusted)
            return ("未信任", "wb-ext-badge-warn");
        return ext.Availability switch
        {
            ExtensionAvailabilityStatus.Available => ("已启用", "wb-ext-badge-ok"),
            ExtensionAvailabilityStatus.Disabled => ("已禁用", "wb-ext-badge-muted"),
            ExtensionAvailabilityStatus.Incompatible => ("不兼容", "wb-ext-badge-err"),
            ExtensionAvailabilityStatus.DependencyBlocked => ("缺依赖", "wb-ext-badge-warn"),
            ExtensionAvailabilityStatus.ConflictBlocked => ("命令冲突", "wb-ext-badge-err"),
            ExtensionAvailabilityStatus.Faulted => ("文件异常", "wb-ext-badge-err"),
            _ => (ext.Availability.ToString(), "wb-ext-badge-muted"),
        };
    }

    private static string DescribeReason(ExtensionAvailabilityReason reason) => reason.Code switch
    {
        ExtensionAvailabilityReasonCode.DisabledByProfile => "默认禁用，需显式信任并启用。",
        ExtensionAvailabilityReasonCode.EngineRangeInvalid => $"引擎版本范围无效：{reason.Message}",
        ExtensionAvailabilityReasonCode.EngineIncompatible => $"宿主版本不兼容：{reason.Message}",
        ExtensionAvailabilityReasonCode.PlatformIncompatible => $"目标平台不兼容：{reason.Message}",
        ExtensionAvailabilityReasonCode.ProposedApiUnsupported => $"包含未受支持的实验性 API：{reason.Message}",
        ExtensionAvailabilityReasonCode.MissingDependency => $"缺少依赖扩展：{reason.Message}",
        ExtensionAvailabilityReasonCode.DependencyDisabled => $"依赖扩展未启用：{reason.Message}",
        ExtensionAvailabilityReasonCode.DependencyUnavailable => $"依赖扩展不可用：{reason.Message}",
        ExtensionAvailabilityReasonCode.CyclicDependency => $"检测到循环依赖：{reason.Message}",
        ExtensionAvailabilityReasonCode.CommandConflict => $"命令 ID 冲突：{reason.Message}",
        ExtensionAvailabilityReasonCode.InstallFilesMissing => $"安装目录缺失：{reason.Message}",
        ExtensionAvailabilityReasonCode.EntryPointMissing => $"入口文件缺失：{reason.Message}",
        ExtensionAvailabilityReasonCode.ManifestCorrupted => $"清单损坏：{reason.Message}",
        _ => reason.Message,
    };

    internal ExtensionHostStatusSnapshot ExtensionHostStatusSnapshotOnUi() => extensionHostStatus.Value;

    internal bool ShouldShowExtensionHostWarningOnUi(ExtensionHostStatusSnapshot host) =>
        !options.DisableExtensionHost && (!host.BundleAvailable || !string.IsNullOrWhiteSpace(host.ErrorMessage));

    internal string? ExtensionNoticeTextOnUi() =>
        string.IsNullOrWhiteSpace(extensionNotice.Value) ? null : extensionNotice.Value;

    internal void ClearExtensionNoticeOnUi() => extensionNotice.Value = null;

    private void ExtensionsSidebar(NodeList heading, NodeList body)
    {
        var upgrading = upgradeTargetExtensionId.Value;
        bool vsixDrawerOpen = showLocalVsixInput.Value || upgrading is not null;

        Node? localVsixDrawerNode = null;
        if (vsixDrawerOpen)
        {
            var vsixInputAttrs = new AttributeDictionary
            {
                ["data-slot"] = "extensions-vsix-input",
                ["aria-label"] = upgrading is null ? "本地 .vsix 文件路径" : $"升级 {upgrading} 的 .vsix 文件路径",
            };
            var input = new AwA.Arc.Input
            {
                Size = ControlSize.Small,
                Class = "wb-search-input",
                Value = vsixInputPath.Value,
                Placeholder = upgrading is null ? "本地 .vsix 路径…" : $"升级 {upgrading} 的 .vsix 路径…",
                ValueChanged = text => vsixInputPath.Value = text,
                OnSubmit = _ => SubmitLocalVsixPath(),
                Rest = vsixInputAttrs,
            };
            var installBtnLabel = upgrading is null ? "安装本地 VSIX" : $"确认升级 {upgrading}";
            var installBtnText = upgrading is null ? "安装" : "升级";

            var browseBtn = ActionButton(
                "选择 VSIX 文件",
                "wb-tool",
                () => PickVsixPackage(upgrading),
                Glyph(ArcIcons.FolderOpen, 13));
            browseBtn.Attributes["data-slot"] = "extensions-vsix-browse";

            var installRow = new NodeList
            {
                new Div { Class = "wb-ext-input-wrap", Children = [input] },
                browseBtn,
                ActionButton(installBtnLabel, "wb-ext-btn wb-ext-btn-primary", SubmitLocalVsixPath, new Text(installBtnText)),
            };
            if (upgrading is not null)
            {
                installRow.Add(ActionButton("取消升级", "wb-ext-btn", () =>
                {
                    upgradeTargetExtensionId.Value = null;
                    showLocalVsixInput.Value = false;
                }, new Text("取消")));
            }
            else
            {
                installRow.Add(ActionButton("关闭本地 VSIX 安装栏", "wb-close", () => showLocalVsixInput.Value = false, Glyph(ArcIcons.X, 12)));
            }

            var pathWrap = new Div { Class = "wb-ext-install", Children = installRow };
            pathWrap.Attributes["data-slot"] = "extensions-vsix-drawer";
            pathWrap.Attributes["aria-label"] = "本地 VSIX 路径";
            localVsixDrawerNode = pathWrap;
        }

        OpenVsxMarketplaceView.RenderSidebar(this, heading, body, localVsixDrawerNode);
    }

    private Node TrustDialog(InstalledExtensionDescriptor ext)
    {
        var details = $"扩展 ID：{ext.ExtensionId}\n" +
                      $"版本：v{ext.Version}\n" +
                      $"包摘要 (SHA-256)：{ext.PackageSha256}\n" +
                      $"可执行目录：{ext.EntryDirectory}" +
                      (ext.ResolvedMainEntryPath is not null ? $"\n入口文件：{ext.ResolvedMainEntryPath}" : "\n入口类型：声明式扩展（无 Node 入口）");

        return new Dialog
        {
            Open = true,
            OnOpenChange = open => { if (!open) trustPrompt.Value = null; },
            Children = [new DialogContent
            {
                ShowCloseButton = false,
                Children =
                [
                    new DialogTitle { Children = [new Text($"信任并启用“{ext.DisplayName ?? ext.ExtensionId}”？")] },
                    new DialogDescription { Children = [new Text("仅当前校验通过的包摘要与目录会被允许进入真实扩展宿主。升级版本后需重新确认信任。")] },
                    new Div { Class = "wb-ext-trust-box", Children = [new Text(details)] },
                    new DialogFooter
                    {
                        Children =
                        [
                            ActionButton("确认信任并启用", "wb-dialog-button wb-primary", () =>
                            {
                                var expectedId = ext.ExtensionId;
                                var expectedSha = ext.PackageSha256;
                                var expectedDir = ext.EntryDirectory;
                                trustPrompt.Value = null;
                                RunExtensionAction(
                                    () => extensions.TrustAndEnableAsync(expectedId, expectedSha, expectedDir),
                                    ApplyEnableResultOnUi);
                            }, new Text("确认信任并启用")),
                            ActionButton("取消信任", "wb-dialog-button", () => trustPrompt.Value = null, new Text("取消")),
                        ],
                    },
                ],
            }],
        };
    }
}
