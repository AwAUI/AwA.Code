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
                NotifyActiveLanguageForExtensionHostOnUi();
                if (folder.Peek() is { Length: > 0 } loadedRoot)
                    ScheduleWorkspaceCSharpRecommendationCheckOnUi(loadedRoot);
            });
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                error.Value = L("extensions.loadConfigFailed", ex.Message);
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
            NotifyActiveLanguageForExtensionHostOnUi();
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
                L("extensions.installedDisabled", ext.ExtensionId, ext.Version);
            vsixInputPath.Value = "";
            showLocalVsixInput.Value = false;
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? L("extensions.installFailed", result.FailureCode);
        }
    }

    private void NotifyActiveLanguageForExtensionHostOnUi()
    {
        if (current.Peek() is { Session.IsDisposed: false } tab)
            extensions.NotifyLanguageEncountered(tab.Language);
    }

    private void ApplyEnableResultOnUi(VsixOperationResult result)
    {
        extensionCatalog.Value = extensions.ProjectDisplayCatalog(result.Snapshot);
        extensionHostStatus.Value = extensions.GetStatusSnapshot();
        SyncExtensionConfigurationSchemas(result.Snapshot);
        commandService?.SyncContributions();
        if (result.Succeeded)
        {
            ScheduleContributedViewActivationOnUi(result.Snapshot);
            NotifyActiveLanguageForExtensionHostOnUi();
        }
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
                extensionNotice.Value = L("extensions.trustedEnabled", ext.ExtensionId, ext.Version, ShortHash(ext.PackageSha256));
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? L("extensions.enableFailed", result.FailureCode);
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
            extensionNotice.Value = result.Extension?.IsLanguagePack == true ? L("languagePack.disabled", extensionId) : L("extensions.disabledNamed", extensionId);
            error.Value = null;
        }
        else
        {
            error.Value = result.FailureMessage ?? L("extensions.disableFailed", result.FailureCode);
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
                L("extensions.upgraded", ext.ExtensionId, ext.Version);
            upgradeTargetExtensionId.Value = null;
            vsixInputPath.Value = "";
            showLocalVsixInput.Value = false;
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? L("extensions.upgradeFailed", result.FailureCode);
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
            extensionNotice.Value = L("extensions.rolledBack", ext.ExtensionId, ext.Version);
            error.Value = null;
        }
        else if (!result.Succeeded)
        {
            error.Value = result.FailureMessage ?? L("extensions.rollbackFailed", result.FailureCode);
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
            extensionNotice.Value = wasLanguagePack ? L("languagePack.uninstalled", extensionId) : L("extensions.uninstalled", extensionId);
            error.Value = null;
        }
        else
        {
            error.Value = result.FailureMessage ?? L("extensions.uninstallFailed", result.FailureCode);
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
        extensions.StopHostAsync(L("extensions.hostStopped"), cancellation);

    /// <summary>Which runtime executes <paramref name="ext"/>: native host, Node host, or none (declarative).</summary>
    internal string ExtensionHostKindLabel(InstalledExtensionDescriptor ext) =>
        extensions.ShouldRunInNativeHost(ext) ? L("extensions.nativeHost")
        : ext.HasNodeMainEntry ? L("extensions.nodeHost")
        : L("extensions.declarative");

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

        if (ResolveSupportedStorageProviderOnUi() is not { } storage)
        {
            showLocalVsixInput.Value = true;
            if (targetExtensionId is not null)
            {
                upgradeTargetExtensionId.Value = targetExtensionId;
                extensionNotice.Value = L("extensions.enterUpgradePath", targetExtensionId);
            }
            else
            {
                error.Value = L("extensions.noFilePicker");
            }
            return;
        }

        RunExtensionAction<VsixOperationResult?>(
            async () =>
            {
                var picker = new FilePickerOptions
                {
                    Title = targetExtensionId is null ? L("extensions.chooseVsix") : L("extensions.chooseUpgradeVsix", targetExtensionId),
                };
                var vsixType = new FilePickerFileType(L("extensions.vsixFileType"));
                vsixType.Patterns.Add("*.vsix");
                picker.FileTypes.Add(vsixType);

                var picked = await OpenFileDialogOnUiAsync(storage, picker).ConfigureAwait(false);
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
            error.Value = L("extensions.enterVsixPath");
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
            return (L("extensions.statusDisabled"), "wb-ext-badge-muted");
        if (!trusted)
            return (L("extensions.statusUntrusted"), "wb-ext-badge-warn");
        return ext.Availability switch
        {
            ExtensionAvailabilityStatus.Available => (L("extensions.statusEnabled"), "wb-ext-badge-ok"),
            ExtensionAvailabilityStatus.Disabled => (L("extensions.statusDisabled"), "wb-ext-badge-muted"),
            ExtensionAvailabilityStatus.Incompatible => (L("extensions.statusIncompatible"), "wb-ext-badge-err"),
            ExtensionAvailabilityStatus.DependencyBlocked => (L("extensions.statusMissingDependency"), "wb-ext-badge-warn"),
            ExtensionAvailabilityStatus.ConflictBlocked => (L("extensions.statusCommandConflict"), "wb-ext-badge-err"),
            ExtensionAvailabilityStatus.Faulted => (L("extensions.statusFileError"), "wb-ext-badge-err"),
            _ => (ext.Availability.ToString(), "wb-ext-badge-muted"),
        };
    }

    private string DescribeReason(ExtensionAvailabilityReason reason) => reason.Code switch
    {
        ExtensionAvailabilityReasonCode.DisabledByProfile => L("extensions.reasonDisabled"),
        ExtensionAvailabilityReasonCode.EngineRangeInvalid => L("extensions.reasonEngineRange", reason.Message),
        ExtensionAvailabilityReasonCode.EngineIncompatible => L("extensions.reasonEngineIncompatible", reason.Message),
        ExtensionAvailabilityReasonCode.PlatformIncompatible => L("extensions.reasonPlatform", reason.Message),
        ExtensionAvailabilityReasonCode.ProposedApiUnsupported => L("extensions.reasonApi", reason.Message),
        ExtensionAvailabilityReasonCode.MissingDependency => L("extensions.reasonMissingDependency", reason.Message),
        ExtensionAvailabilityReasonCode.DependencyDisabled => L("extensions.reasonDependencyDisabled", reason.Message),
        ExtensionAvailabilityReasonCode.DependencyUnavailable => L("extensions.reasonDependencyUnavailable", reason.Message),
        ExtensionAvailabilityReasonCode.CyclicDependency => L("extensions.reasonCycle", reason.Message),
        ExtensionAvailabilityReasonCode.CommandConflict => L("extensions.reasonCommandConflict", reason.Message),
        ExtensionAvailabilityReasonCode.InstallFilesMissing => L("extensions.reasonMissingFiles", reason.Message),
        ExtensionAvailabilityReasonCode.EntryPointMissing => L("extensions.reasonMissingEntry", reason.Message),
        ExtensionAvailabilityReasonCode.ManifestCorrupted => L("extensions.reasonCorruptManifest", reason.Message),
        _ => reason.Message,
    };

    internal ExtensionHostStatusSnapshot ExtensionHostStatusSnapshotOnUi() => extensionHostStatus.Value;

    internal bool ShouldShowExtensionHostWarningOnUi(ExtensionHostStatusSnapshot host) =>
        !options.DisableExtensionHost && (!host.BundleAvailable || !string.IsNullOrWhiteSpace(host.ErrorMessage));

    internal string? ExtensionNoticeTextOnUi() =>
        string.IsNullOrWhiteSpace(extensionNotice.Value) ? null : extensionNotice.Value;

    internal void ClearExtensionNoticeOnUi() => extensionNotice.Value = null;

    internal void OpenExtensionHostOutputOnUi()
    {
        SelectOutputChannel(ExtensionHostOutputChannel);
        OpenBottomPanelTab(OutputBottomPanelTabId);
    }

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
                ["aria-label"] = upgrading is null ? L("extensions.vsixPathAria") : L("extensions.upgradePathAria", upgrading),
            };
            var input = new AwA.Arc.Input
            {
                Size = ControlSize.Small,
                Class = "wb-search-input",
                Value = vsixInputPath.Value,
                Placeholder = upgrading is null ? L("extensions.vsixPathPlaceholder") : L("extensions.upgradePathPlaceholder", upgrading),
                ValueChanged = text => vsixInputPath.Value = text,
                OnSubmit = _ => SubmitLocalVsixPath(),
                Rest = vsixInputAttrs,
            };
            var installBtnLabel = upgrading is null ? L("extensions.installLocal") : L("extensions.confirmUpgrade", upgrading);
            var installBtnText = upgrading is null ? L("extensions.installShort") : L("extensions.upgradeShort");

            var browseBtn = ActionButton(
                L("extensions.chooseVsixFile"),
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
                installRow.Add(ActionButton(L("extensions.cancelUpgrade"), "wb-ext-btn", () =>
                {
                    upgradeTargetExtensionId.Value = null;
                    showLocalVsixInput.Value = false;
                }, new Text(L("extensions.cancelShort"))));
            }
            else
            {
                installRow.Add(ActionButton(L("extensions.closeVsixBar"), "wb-close", () => showLocalVsixInput.Value = false, Glyph(ArcIcons.X, 12)));
            }

            var pathWrap = new Div { Class = "wb-ext-install", Children = installRow };
            pathWrap.Attributes["data-slot"] = "extensions-vsix-drawer";
            pathWrap.Attributes["aria-label"] = L("extensions.vsixPathAria");
            localVsixDrawerNode = pathWrap;
        }

        OpenVsxMarketplaceView.RenderSidebar(this, heading, body, localVsixDrawerNode);
    }

    /// <summary>Native extensions run a platform executable outside the Node sandbox: show exactly which one is being trusted.</summary>
    private string NativeExecutableTrustDetails(InstalledExtensionDescriptor ext)
    {
        if (ext.ResolvedNativeEntryPath is not { } path)
            return string.Empty;
        string size;
        try { size = ExtensionDetailEditorView.FormatByteSize(new FileInfo(path).Length); }
        catch (IOException) { size = "?"; }
        catch (UnauthorizedAccessException) { size = "?"; }
        return L("extensions.nativeEntryFile", path, ext.Manifest.TargetPlatform, size);
    }

    private Node TrustDialog(InstalledExtensionDescriptor ext)
    {
        var details = L("extensions.details", ext.ExtensionId, ext.Version, ext.PackageSha256, ext.EntryDirectory) +
                      (ext.ResolvedMainEntryPath is not null ? L("extensions.entryFile", ext.ResolvedMainEntryPath)
                          : ext.HasNativeMainEntry ? string.Empty : L("extensions.entryDeclarative")) +
                      NativeExecutableTrustDetails(ext);

        return new Dialog
        {
            Open = true,
            OnOpenChange = open => { if (!open) trustPrompt.Value = null; },
            Children = [new DialogContent
            {
                ShowCloseButton = false,
                Children =
                [
                    new DialogTitle { Children = [new Text(L("extensions.trustTitle", ext.DisplayName ?? ext.ExtensionId))] },
                    new DialogDescription { Children = [new Text(L("extensions.trustDescription"))] },
                    .. (ext.HasNativeMainEntry
                        ? [new Div { Class = "wb-ext-trust-native", Children = [new Text(L("extensions.trustNativeWarning"))] }]
                        : Array.Empty<Node>()),
                    new Div { Class = "wb-ext-trust-box", Children = [new Text(details)] },
                    new DialogFooter
                    {
                        Children =
                        [
                            ActionButton(L("extensions.confirmTrustEnable"), "wb-dialog-button wb-primary", () =>
                            {
                                var expectedId = ext.ExtensionId;
                                var expectedSha = ext.PackageSha256;
                                var expectedDir = ext.EntryDirectory;
                                trustPrompt.Value = null;
                                RunExtensionAction(
                                    () => extensions.TrustAndEnableAsync(expectedId, expectedSha, expectedDir),
                                    ApplyEnableResultOnUi);
                            }, new Text(L("extensions.confirmTrustEnable"))),
                            ActionButton(L("extensions.cancelTrust"), "wb-dialog-button", () => trustPrompt.Value = null, new Text(L("extensions.cancelShort"))),
                        ],
                    },
                ],
            }],
        };
    }
}
