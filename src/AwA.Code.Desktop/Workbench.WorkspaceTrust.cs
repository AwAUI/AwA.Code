using AwA.Arc;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Active VS Code-style Workspace Trust modal prompt request.
/// </summary>
internal sealed record WorkspaceTrustPromptRequest(
    string WorkspaceFolderPath,
    string? ParentFolderPath,
    string? ActionReason = null,
    Action? OnTrustedAction = null,
    Action? OnDismissedAction = null);

/// <summary>
/// Official VS Code-style Workspace Trust UX for <see cref="Workbench"/>:
/// owns <see cref="WorkspaceTrustStore"/> (<c>workspace-trust.json</c>), startup &amp; workspace-switch
/// trust policy evaluation, centered modal dialog, status bar Restricted Mode badge, and slim top banner.
/// Strictly independent from <c>ExtensionTrustStore</c> (<c>state.json</c>).
/// </summary>
public sealed partial class Workbench
{
    private WorkspaceTrustStore workspaceTrustStore = null!;
    private string TrustText(string key, params ReadOnlySpan<object?> args) => BuiltInMessage(DisplayLocale.EffectiveLanguage, key, args);

    private readonly State<WorkspaceTrustPromptRequest?> workspaceTrustPrompt = new((WorkspaceTrustPromptRequest?)null);
    private readonly State<bool> workspaceTrustParentChecked = new(false);
    private readonly State<bool> restrictedBannerDismissed = new(false);
    private readonly State<bool> workspaceTrustBannerRequested = new(false);
    private readonly State<int> workspaceTrustRevision = new(0);

    public WorkspaceTrustStore WorkspaceTrustStore => workspaceTrustStore;

    internal bool IsWorkspaceTrustPromptOpenOnUi => workspaceTrustPrompt.Peek() is not null;
    internal State<WorkspaceTrustPromptRequest?> WorkspaceTrustPromptState => workspaceTrustPrompt;
    internal State<bool> WorkspaceTrustParentCheckedState => workspaceTrustParentChecked;
    internal State<bool> RestrictedBannerDismissedState => restrictedBannerDismissed;
    internal State<int> WorkspaceTrustRevisionState => workspaceTrustRevision;

    /// <summary>
    /// Initializes <see cref="WorkspaceTrustStore"/> from <see cref="ProfileDirectory"/> BEFORE
    /// <see cref="ConfigurationService"/> is constructed, returning the frame-0 workspace trust state.
    /// </summary>
    internal bool InitializeWorkspaceTrust(WorkspaceConfigurationTarget initialTarget)
    {
        workspaceTrustStore = new WorkspaceTrustStore(ProfileDirectory);
        var initialRoot = ResolveWorkspaceTrustRoot(initialTarget, snapshot: null);
        return options.IsWorkspaceTrusted ||
               (initialRoot is not null && workspaceTrustStore.IsFolderTrusted(initialRoot));
    }

    internal string? GetCurrentWorkspaceTrustRoot(ConfigurationSnapshot? snapshot = null) =>
        ResolveWorkspaceTrustRoot(Volatile.Read(ref activeWorkspaceTarget), snapshot ?? configuration?.Snapshot);

    internal string? ResolveWorkspaceTrustRoot(
        WorkspaceConfigurationTarget target,
        ConfigurationSnapshot? snapshot)
    {
        if (target is EmptyWorkspaceConfigurationTarget)
            return null;

        string? raw = null;
        switch (target)
        {
            case SingleFolderWorkspaceConfigurationTarget single when !string.IsNullOrWhiteSpace(single.FolderPath):
                raw = single.FolderPath;
                break;

            case MultiRootWorkspaceFileConfigurationTarget multi:
                if (snapshot is { WorkspaceFolders.Count: > 0 } &&
                    !string.IsNullOrWhiteSpace(snapshot.WorkspaceFolders[0].FullPath))
                {
                    raw = snapshot.WorkspaceFolders[0].FullPath;
                }
                else
                {
                    raw = Path.GetDirectoryName(multi.WorkspaceFilePath);
                }
                break;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            var currentFolder = folder.Peek();
            if (!string.IsNullOrWhiteSpace(currentFolder) && Directory.Exists(currentFolder))
                raw = currentFolder;
        }

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try { return WorkspaceTrustStore.CanonicalizeFolderPath(raw); }
        catch { return null; }
    }

    internal bool ComputeWorkspaceTrustForSwitch(
        WorkspaceConfigurationTarget target,
        ConfigurationSnapshot? currentSnapshot)
    {
        if (target is EmptyWorkspaceConfigurationTarget)
            return true;

        bool trustEnabled = currentSnapshot?.Get<bool>("security.workspace.trust.enabled", fallback: true) ?? true;
        if (!trustEnabled)
            return true;

        if (options.IsWorkspaceTrusted)
            return true;

        var root = ResolveWorkspaceTrustRoot(target, snapshot: null);
        return root is not null && workspaceTrustStore.IsFolderTrusted(root);
    }

    /// <summary>
    /// Evaluates <c>security.workspace.trust.enabled</c> and <c>security.workspace.trust.startupPrompt</c>
    /// after initial configuration load or workspace switch, applying auto-trust or opening the modal prompt.
    /// </summary>
    internal async Task EvaluateWorkspaceTrustPolicyAfterConfigLoadAsync(
        ConfigurationSnapshot snapshot,
        long expectedWorkspaceEpoch,
        long expectedUiEpoch,
        bool isInteractiveFolderSwitch,
        CancellationToken cancellation)
    {
        if (!WindowScope.IsActive || WorkspaceEpoch != expectedWorkspaceEpoch)
            return;

        var workspaceRoot = ResolveWorkspaceTrustRoot(Volatile.Read(ref activeWorkspaceTarget), snapshot);
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return;

        bool trustEnabled = snapshot.Get<bool>("security.workspace.trust.enabled", fallback: true);
        var startupPrompt = (snapshot.Get<string>("security.workspace.trust.startupPrompt", fallback: "once") ?? "once")
            .Trim()
            .ToLowerInvariant();

        if (!trustEnabled)
        {
            if (!configuration.IsWorkspaceTrusted)
            {
                await SetWorkspaceTrustedCoreAsync(
                    isTrusted: true,
                    persist: false,
                    customTrustPath: null,
                    cancellation).ConfigureAwait(false);
            }
            return;
        }

        bool trustedByStore = workspaceTrustStore.IsFolderTrusted(workspaceRoot);
        if (trustedByStore || options.IsWorkspaceTrusted)
        {
            if (!configuration.IsWorkspaceTrusted)
            {
                await SetWorkspaceTrustedCoreAsync(
                    isTrusted: true,
                    persist: false,
                    customTrustPath: null,
                    cancellation).ConfigureAwait(false);
            }
            return;
        }

        if (configuration.IsWorkspaceTrusted)
        {
            await SetWorkspaceTrustedCoreAsync(
                isTrusted: false,
                persist: false,
                customTrustPath: null,
                cancellation).ConfigureAwait(false);
        }

        bool allowPrompt = isInteractiveFolderSwitch ||
                           (options.EnableWorkspaceTrustStartupPrompt && IsInitialWorkspaceFolderLaunch());
        if (!allowPrompt)
            return;

        bool shouldPrompt = startupPrompt switch
        {
            "always" => true,
            "never" => false,
            _ => !workspaceTrustStore.IsFolderDismissed(workspaceRoot),
        };

        if (!shouldPrompt)
            return;

        PostForEpoch(
            expectedUiEpoch,
            () =>
            {
                if (WindowScope.IsActive &&
                    WorkspaceEpoch == expectedWorkspaceEpoch &&
                    !IsWorkspaceTrusted &&
                    workspaceTrustPrompt.Peek() is null)
                {
                    OpenWorkspaceTrustPromptOnUi(actionReason: null, onTrustedAction: null, onDismissedAction: null);
                }
            },
            DiagnosticCategories.Workspace,
            "workspace_trust.startup_prompt");
    }

    internal void OpenWorkspaceTrustPromptOnUi(
        string? actionReason = null,
        Action? onTrustedAction = null,
        Action? onDismissedAction = null)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => OpenWorkspaceTrustPromptOnUi(actionReason, onTrustedAction, onDismissedAction));
            return;
        }

        var workspaceRoot = GetCurrentWorkspaceTrustRoot();
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return;

        CloseManageMenuOnUi();
        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        current.Peek()?.View?.HideSuggest();
        current.Peek()?.View?.HideHover();

        var parentPath = TryResolveTrustableParentFolder(workspaceRoot);
        workspaceTrustParentChecked.Value = false;
        workspaceTrustPrompt.Value = new WorkspaceTrustPromptRequest(
            WorkspaceFolderPath: workspaceRoot,
            ParentFolderPath: parentPath,
            ActionReason: string.IsNullOrWhiteSpace(actionReason) ? null : actionReason.Trim(),
            OnTrustedAction: onTrustedAction,
            OnDismissedAction: onDismissedAction);
    }

    internal void CloseWorkspaceTrustPromptOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(CloseWorkspaceTrustPromptOnUi);
            return;
        }

        if (workspaceTrustPrompt.Peek() is not null)
            workspaceTrustPrompt.Value = null;
        if (workspaceTrustParentChecked.Peek())
            workspaceTrustParentChecked.Value = false;
    }

    internal void ToggleWorkspaceTrustParentCheckboxOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleWorkspaceTrustParentCheckboxOnUi);
            return;
        }

        workspaceTrustParentChecked.Value = !workspaceTrustParentChecked.Peek();
    }

    internal void ConfirmWorkspaceTrustPromptOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ConfirmWorkspaceTrustPromptOnUi);
            return;
        }

        var active = workspaceTrustPrompt.Peek();
        if (active is null)
            return;

        bool trustParent = workspaceTrustParentChecked.Peek() && !string.IsNullOrWhiteSpace(active.ParentFolderPath);
        string trustPath = trustParent ? active.ParentFolderPath! : active.WorkspaceFolderPath;
        var continuation = active.OnTrustedAction;
        var capturedEpoch = WorkspaceEpoch;
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;

        workspaceTrustPrompt.Value = null;
        workspaceTrustParentChecked.Value = false;
        restrictedBannerDismissed.Value = false;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace_trust.confirm",
            async ct =>
            {
                await SetWorkspaceTrustedCoreAsync(
                    isTrusted: true,
                    persist: true,
                    customTrustPath: trustPath,
                    ct).ConfigureAwait(false);

                if (continuation is not null && WindowScope.IsActive && WorkspaceEpoch == capturedEpoch)
                {
                    PostForEpoch(
                        capturedUiEpoch,
                        () =>
                        {
                            if (WindowScope.IsActive && WorkspaceEpoch == capturedEpoch && IsWorkspaceTrusted)
                                continuation();
                        },
                        DiagnosticCategories.Workspace,
                        "workspace_trust.continue_action");
                }
            },
            epoch: capturedEpoch);
    }

    internal void DismissWorkspaceTrustPromptOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(DismissWorkspaceTrustPromptOnUi);
            return;
        }

        var active = workspaceTrustPrompt.Peek();
        if (active is null)
            return;

        var dismissedPath = active.WorkspaceFolderPath;
        var onDismissed = active.OnDismissedAction;
        workspaceTrustPrompt.Value = null;
        workspaceTrustParentChecked.Value = false;
        workspaceTrustBannerRequested.Value = true;
        restrictedBannerDismissed.Value = false;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace_trust.dismiss",
            async ct =>
            {
                try
                {
                    await workspaceTrustStore.MarkFolderDismissedAsync(dismissedPath, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort persistence for dismissed folder.
                }
            },
            epoch: WorkspaceEpoch);

        onDismissed?.Invoke();
    }

    internal void DismissRestrictedModeBannerOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(DismissRestrictedModeBannerOnUi);
            return;
        }

        restrictedBannerDismissed.Value = true;
    }

    internal void ManageWorkspaceTrustFromUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ManageWorkspaceTrustFromUi);
            return;
        }

        CloseManageMenuOnUi();
        var workspaceRoot = GetCurrentWorkspaceTrustRoot();
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && !IsWorkspaceTrusted)
        {
            OpenWorkspaceTrustPromptOnUi();
            return;
        }

        OpenSettingsModalOnUi(initialQuery: "security.workspace.trust");
    }

    internal void OpenWorkspaceTrustSettingsFromBannerOnUi()
    {
        OpenSettingsModalOnUi(initialQuery: "security.workspace.trust");
    }

    internal void TriggerRemoveTrustedFolderFromUi(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return;

        var capturedEpoch = WorkspaceEpoch;
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace_trust.remove_trusted_folder",
            async ct =>
            {
                await workspaceTrustStore.RemoveTrustedFolderAsync(folderPath, ct).ConfigureAwait(false);

                var currentRoot = GetCurrentWorkspaceTrustRoot();
                bool trustEnabled = ConfigurationSnapshot.Get<bool>("security.workspace.trust.enabled", fallback: true);
                bool stillTrusted = !trustEnabled ||
                                    options.IsWorkspaceTrusted ||
                                    (currentRoot is not null && workspaceTrustStore.IsFolderTrusted(currentRoot));

                if (!stillTrusted && configuration.IsWorkspaceTrusted)
                {
                    await SetWorkspaceTrustedCoreAsync(
                        isTrusted: false,
                        persist: false,
                        customTrustPath: null,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    NotifyWorkspaceTrustUiChanged();
                }
            },
            epoch: capturedEpoch);
    }

    internal void NotifyWorkspaceTrustUiChanged()
    {
        void Apply()
        {
            workspaceTrustRevision.Value = workspaceTrustRevision.Peek() + 1;
            BumpSettingsUiRevision();
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Apply();
        else if (uiDispatcher.IsAlive)
            Post(Apply);
    }

    internal void ResetWorkspaceTrustBannerForSwitchOnUi(bool isInteractiveFolderSwitch = false)
    {
        restrictedBannerDismissed.Value = false;
        if (isInteractiveFolderSwitch)
            workspaceTrustBannerRequested.Value = true;
        workspaceTrustRevision.Value = workspaceTrustRevision.Peek() + 1;
    }

    private static string? TryResolveTrustableParentFolder(string canonicalWorkspaceRoot)
    {
        try
        {
            var parent = Directory.GetParent(canonicalWorkspaceRoot);
            if (parent is null || string.IsNullOrWhiteSpace(parent.FullName) || !Directory.Exists(parent.FullName))
                return null;

            var canonicalParent = WorkspaceTrustStore.CanonicalizeFolderPath(parent.FullName);
            if (string.Equals(
                canonicalParent,
                canonicalWorkspaceRoot,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var pathRoot = Path.GetPathRoot(canonicalParent);
            if (!string.IsNullOrEmpty(pathRoot))
            {
                var trimmedParent = canonicalParent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var trimmedRoot = pathRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(
                    trimmedParent,
                    trimmedRoot,
                    OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            return canonicalParent;
        }
        catch
        {
            return null;
        }
    }

    private bool IsInitialWorkspaceFolderLaunch()
    {
        if (IsWorkspaceExplicitlyClosed || string.IsNullOrWhiteSpace(initialPath))
            return false;
        try
        {
            var full = Path.GetFullPath(initialPath);
            return Directory.Exists(full) || (IsCodeWorkspaceFile(full) && File.Exists(full));
        }
        catch
        {
            return false;
        }
    }

    // ---- UI Renderers (Status Bar Badge, Slim Restricted Banner, Centered Modal Dialog) ----

    internal Node BuildStatusBarWorkspaceTrustBadgeOnUi()
    {
        _ = workspaceTrustRevision.Value;
        _ = SettingsUiRevisionState.Value;
        _ = folder.Value;

        var workspaceRoot = GetCurrentWorkspaceTrustRoot();
        bool showRestricted = !string.IsNullOrWhiteSpace(workspaceRoot) && !IsWorkspaceTrusted;
        if (!showRestricted)
        {
            var hidden = new Div { Class = "wb-hidden" };
            hidden.Attributes["data-slot"] = "status-workspace-trust-hidden";
            return hidden;
        }

        var icon = Glyph(ArcIcons.Shield, 13);
        icon.Style = "width:13px;height:13px;flex-shrink:0;pointer-events:none;color:#cca700;";

        var btn = ActionButton(
            TrustText("trust.status"),
            "wb-status-restricted",
            () => OpenWorkspaceTrustPromptOnUi(),
            icon,
            new Text(TrustText("trust.restricted")));
        btn.Attributes["data-slot"] = "status-workspace-trust";
        btn.Attributes["data-trusted"] = "false";
        return btn;
    }

    internal Node? BuildRestrictedModeBannerOnUi()
    {
        _ = workspaceTrustRevision.Value;
        _ = SettingsUiRevisionState.Value;
        _ = folder.Value;

        if (restrictedBannerDismissed.Value)
            return null;

        bool enabledForSession =
            workspaceTrustBannerRequested.Value ||
            (options.EnableWorkspaceTrustStartupPrompt && IsInitialWorkspaceFolderLaunch());
        if (!enabledForSession)
            return null;

        var workspaceRoot = GetCurrentWorkspaceTrustRoot();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || IsWorkspaceTrusted)
            return null;

        var shieldIcon = Glyph(ArcIcons.Shield, 14);
        shieldIcon.Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:#cca700;";

        var trustBtn = ActionButton(
            TrustText("trust.thisWorkspace"),
            "wb-restricted-banner-btn wb-restricted-banner-primary",
            () => OpenWorkspaceTrustPromptOnUi(),
            new Text(TrustText("trust.thisWorkspace")));
        trustBtn.Attributes["data-slot"] = "restricted-banner-trust";

        var manageBtn = ActionButton(
            TrustText("trust.manageLabel"),
            "wb-restricted-banner-btn",
            OpenWorkspaceTrustSettingsFromBannerOnUi,
            new Text(TrustText("trust.manage")));
        manageBtn.Attributes["data-slot"] = "restricted-banner-manage";

        var dismissBtn = ActionButton(
            TrustText("trust.bannerDismiss"),
            "wb-tool wb-restricted-banner-close",
            DismissRestrictedModeBannerOnUi,
            Glyph(ArcIcons.X, 13));
        dismissBtn.Attributes["data-slot"] = "restricted-banner-dismiss";

        var banner = new Div
        {
            Key = "restricted-mode-banner",
            Class = "wb-restricted-banner",
            Children =
            [
                shieldIcon,
                new Text(TrustText("trust.banner")) { Class = "wb-restricted-banner-text wb-truncate" },
                trustBtn,
                manageBtn,
                new Div { Class = "wb-fill" },
                dismissBtn,
            ],
        };
        banner.Attributes["data-slot"] = "restricted-mode-banner";
        banner.Attributes["role"] = "region";
        banner.Attributes["aria-label"] = TrustText("trust.bannerLabel");
        return banner;
    }

    internal Node? RenderWorkspaceTrustDialogOnUi()
    {
        var req = workspaceTrustPrompt.Value;
        if (req is null)
            return null;

        bool parentChecked = workspaceTrustParentChecked.Value;
        bool isActionTriggered = !string.IsNullOrWhiteSpace(req.ActionReason);

        var shieldIcon = Glyph(ArcIcons.Shield, 22);
        shieldIcon.Style = isActionTriggered
            ? "width:22px;height:22px;flex-shrink:0;pointer-events:none;color:#cca700;"
            : "width:22px;height:22px;flex-shrink:0;pointer-events:none;color:#3794ff;";

        var titleText = isActionTriggered
            ? TrustText("trust.actionTitle")
            : TrustText("trust.startupTitle");

        var descriptionText = isActionTriggered
            ? req.ActionReason!
            : TrustText("trust.description");

        var pathBox = new Div
        {
            Class = "wb-ws-trust-path-box",
            Children =
            [
                Glyph(ArcIcons.FolderOpen, 14),
                new Text(req.WorkspaceFolderPath) { Class = "wb-ws-trust-path-text wb-truncate" },
            ],
        };
        pathBox.Attributes["data-slot"] = "workspace-trust-folder-path";
        pathBox.Attributes["title"] = req.WorkspaceFolderPath;

        var restrictedNote = new Div
        {
            Class = "wb-ws-trust-note",
            Children =
            [
                Glyph(ArcIcons.Info, 13),
                new Text(TrustText("trust.restrictions"))
                {
                    Class = "wb-ws-trust-note-text",
                },
            ],
        };

        var bodyChildren = new NodeList
        {
            new Div
            {
                Class = "wb-ws-trust-header",
                Children =
                [
                    shieldIcon,
                    new Text(titleText) { Class = "wb-ws-trust-title" },
                ],
            },
            new Text(descriptionText) { Class = "wb-ws-trust-desc" },
            pathBox,
            restrictedNote,
        };

        if (!string.IsNullOrWhiteSpace(req.ParentFolderPath))
        {
            var parentPath = req.ParentFolderPath!;
            var parentName = Path.GetFileName(parentPath);
            if (string.IsNullOrWhiteSpace(parentName))
                parentName = parentPath;

            var checkBoxMark = new Div
            {
                Class = parentChecked ? "wb-ws-trust-check wb-ws-trust-check-on" : "wb-ws-trust-check",
                Children = parentChecked ? [Glyph(ArcIcons.Check, 11)] : [],
            };

            var parentCheckboxBtn = new Button
            {
                Class = "wb-button wb-ws-trust-parent-row",
                OnClick = e =>
                {
                    e.StopPropagation();
                    ToggleWorkspaceTrustParentCheckboxOnUi();
                },
                Children =
                [
                    checkBoxMark,
                    new Div
                    {
                        Class = "wb-ws-trust-parent-copy",
                        Children =
                        [
                            new Text(TrustText("trust.parent", parentName)) { Class = "wb-ws-trust-parent-label" },
                            new Text(parentPath) { Class = "wb-ws-trust-parent-path wb-truncate" },
                        ],
                    },
                ],
            };
            parentCheckboxBtn.Attributes["type"] = "button";
            parentCheckboxBtn.Attributes["role"] = "checkbox";
            parentCheckboxBtn.Attributes["aria-checked"] = parentChecked ? "true" : "false";
            parentCheckboxBtn.Attributes["data-slot"] = "workspace-trust-parent-checkbox";
            parentCheckboxBtn.Attributes["data-parent-path"] = parentPath;
            bodyChildren.Add(parentCheckboxBtn);
        }

        var confirmLabel = isActionTriggered ? TrustText("trust.confirmAction") : TrustText("trust.confirm");
        var denyLabel = isActionTriggered ? TrustText("trust.denyAction") : TrustText("trust.deny");

        var confirmBtn = ActionButton(
            confirmLabel,
            "wb-dialog-button wb-primary",
            ConfirmWorkspaceTrustPromptOnUi,
            new Text(confirmLabel));
        confirmBtn.Attributes["data-slot"] = "workspace-trust-confirm";

        var denyBtn = ActionButton(
            denyLabel,
            "wb-dialog-button",
            DismissWorkspaceTrustPromptOnUi,
            new Text(denyLabel));
        denyBtn.Attributes["data-slot"] = "workspace-trust-deny";

        var footer = new Div
        {
            Class = "wb-ws-trust-footer",
            Children = [denyBtn, confirmBtn],
        };
        bodyChildren.Add(footer);

        var card = new Div
        {
            Key = "workspace-trust-dialog-card",
            TabIndex = 0,
            Class = "wb-ws-trust-modal wb-popover-enter",
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = bodyChildren,
        };
        card.Attributes["data-slot"] = "workspace-trust-dialog";
        card.Attributes["role"] = "dialog";
        card.Attributes["aria-modal"] = "true";
        card.Attributes["aria-label"] = titleText;

        var backdrop = new Div
        {
            Key = "workspace-trust-backdrop",
            Class = "wb-ws-trust-backdrop",
            OnClick = _ => DismissWorkspaceTrustPromptOnUi(),
            OnKeyDownCapture = e =>
            {
                if (e.PhysicalKey == PhysicalKey.Escape)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    DismissWorkspaceTrustPromptOnUi();
                }
            },
            Children = [card],
        };
        backdrop.Attributes["data-slot"] = "workspace-trust-backdrop";
        return backdrop;
    }
}
