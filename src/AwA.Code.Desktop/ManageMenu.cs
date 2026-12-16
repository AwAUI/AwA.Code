using System.Globalization;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private static readonly (string Id, string Label)[] ManageThemeOptions =
    [
        ("Default Dark Modern", "Default Dark Modern"),
        ("Default Dark+", "Default Dark+"),
        ("One Dark Pro", "One Dark Pro"),
        ("GitHub Dark Default", "GitHub Dark Default"),
        ("Tokyo Night", "Tokyo Night"),
        ("Catppuccin Mocha", "Catppuccin Mocha"),
        ("Monokai Pro", "Monokai Pro"),
        ("Default Light Modern", "Default Light Modern"),
        ("Default High Contrast", "Default High Contrast"),
        ("__picker__", "选择颜色主题 (实时预览)..."),
    ];

    private static readonly (string Id, string Label)[] ManageDensityOptions =
    [
        ("compact", "紧凑 (Compact)"),
        ("default", "默认 (Default)"),
        ("comfortable", "舒适 (Comfortable)"),
    ];

    private readonly State<bool> manageMenuOpen = new(false);
    private readonly State<string?> manageMenuActiveSubmenu = new((string?)null);

    public bool IsManageMenuOpen => manageMenuOpen.Peek();
    internal State<bool> ManageMenuOpenState => manageMenuOpen;
    internal State<string?> ManageMenuActiveSubmenuState => manageMenuActiveSubmenu;

    public void OpenManageMenuOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(OpenManageMenuOnUi);
            return;
        }

        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        notificationDrawerOpen.Value = false;
        manageMenuActiveSubmenu.Value = null;
        manageMenuOpen.Value = true;
    }

    public void ToggleManageMenuOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(ToggleManageMenuOnUi);
            return;
        }

        if (manageMenuOpen.Peek())
            CloseManageMenuOnUi();
        else
            OpenManageMenuOnUi();
    }

    public void CloseManageMenuOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(CloseManageMenuOnUi);
            return;
        }

        if (!manageMenuOpen.Peek() && manageMenuActiveSubmenu.Peek() is null)
            return;

        manageMenuActiveSubmenu.Value = null;
        manageMenuOpen.Value = false;
    }

    public void OpenSettingsOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(OpenSettingsOnUi);
            return;
        }

        CloseManageMenuOnUi();
        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        CloseKeybindingsEditorTabOnUi();
        CloseGitGraphOnUi();
        CloseExtensionDetailTabOnUi();
        if (string.Equals(CurrentSettingsEditor, "json", StringComparison.OrdinalIgnoreCase))
        {
            OpenSettingsJsonInEditorOnUi(workspaceScope: false);
            return;
        }
        if (string.Equals(CurrentSettingsOpenMode, "tab", StringComparison.OrdinalIgnoreCase))
            PopOutSettingsToEditorTabOnUi();
        else
            OpenSettingsModalOnUi();
    }

    internal void OpenSettingsEditorTabFromCommandOnUi()
    {
        CloseManageMenuOnUi();
        CloseEditorContextMenu(restoreFocus: false);
        CloseExplorerOrTabContextMenuOnUi();
        CloseKeybindingsEditorTabOnUi();
        CloseGitGraphOnUi();
        CloseExtensionDetailTabOnUi();
        PopOutSettingsToEditorTabOnUi();
    }

    internal void SetManageMenuActiveSubmenuOnUi(string? submenuId)
    {
        if (!string.Equals(manageMenuActiveSubmenu.Peek(), submenuId, StringComparison.Ordinal))
            manageMenuActiveSubmenu.Value = submenuId;
    }

    internal void ToggleManageMenuSubmenuOnUi(string submenuId)
    {
        var currentSub = manageMenuActiveSubmenu.Peek();
        manageMenuActiveSubmenu.Value = string.Equals(currentSub, submenuId, StringComparison.Ordinal)
            ? null
            : submenuId;
    }

    internal void SelectColorThemeFromManageMenuOnUi(string themeId)
    {
        CloseManageMenuOnUi();
        if (string.IsNullOrWhiteSpace(themeId))
            return;

        if (string.Equals(themeId, "__picker__", StringComparison.Ordinal))
        {
            OpenColorThemePickerOnUi();
            return;
        }

        ApplyLiveThemeOverrideOnUi(themeId);
        PersistUserSettingFromShellOnUi("workbench.colorTheme", themeId, L("manage.theme.changed", themeId));
    }

    internal void SelectLayoutDensityFromManageMenuOnUi(string densityId)
    {
        CloseManageMenuOnUi();
        if (string.IsNullOrWhiteSpace(densityId))
            return;

        ApplyLiveDensityOverrideOnUi(densityId);
        var label = densityId switch
        {
            "compact" => L("manage.density.compact"),
            "default" => L("manage.density.default"),
            "comfortable" => L("manage.density.comfortable"),
            _ => densityId,
        };
        PersistUserSettingFromShellOnUi("workbench.layoutDensity", densityId, L("manage.density.changed", label));
    }

    internal void ShowProfileInfoToastFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            L("manage.menu.profileDirectory", ProfileDirectory),
            source: L("workbench.profiles"),
            actions:
            [
                new WorkbenchNotificationAction(
                    Label: L("settings.openJson"),
                    IsPrimary: true,
                    OnInvoke: () => OpenSettingsJsonInEditorOnUi(workspaceScope: false)),
            ]);
    }

    internal void OpenUserSnippetsFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        var snippetsDir = Path.Combine(ProfileDirectory, "snippets");
        var snippetsFile = Path.Combine(snippetsDir, "global.code-snippets");
        try
        {
            Directory.CreateDirectory(snippetsDir);
            if (!File.Exists(snippetsFile))
            {
                File.WriteAllText(
                    snippetsFile,
                    "{\n  // Place your global snippets here.\n}\n",
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            Open(snippetsFile);
            ShowNotificationOnUi(
                NotificationSeverity.Info,
                L("manage.menu.snippetsOpened", snippetsFile),
                source: L("workbench.snippets"));
        }
        catch (Exception ex)
        {
            ShowNotificationOnUi(
                NotificationSeverity.Error,
                L("manage.menu.snippetsOpenFailed", ex.Message),
                source: L("workbench.snippets"));
        }
    }

    internal void CheckForUpdatesFromManageMenuOnUi()
    {
        TriggerPrimaryUpdateActionFromUi();
    }

    internal void RunTasksFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        DispatchUiCommand("workbench.action.tasks.runTask", CommandOrigin.Toolbar);
    }

    internal void OpenCommandPaletteFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        DispatchUiCommand("workbench.action.showCommands", CommandOrigin.Toolbar);
    }

    internal void OpenExtensionsFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        DispatchUiCommand("workbench.view.extensions", CommandOrigin.Toolbar);
    }

    internal void OpenKeybindingsFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        OpenKeybindingsEditorTabOnUi();
    }

    internal void OpenRecentFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        OpenRecentQuickPickOnUi();
    }

    internal void TriggerBackupFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        TriggerExportSettingsBackupFromUi();
    }

    internal void OpenVsCodeImportFromManageMenuOnUi()
    {
        CloseManageMenuOnUi();
        OpenVsCodeImportDialogOnUi();
    }

    private void PersistUserDoubleSettingFromShellOnUi(string key, double value)
    {
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        var jsonVal = AotJson.Element(value);
        Tasks.Run(
            DiagnosticCategories.Workspace,
            $"shell.persist.{key}",
            async ct =>
            {
                var result = await UpdateSettingValueAsync(key, jsonVal, SettingsScope.User, ct).ConfigureAwait(false);
                if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                    return;

                PostForEpoch(
                    capturedUiEpoch,
                    () =>
                    {
                        if (!result.Succeeded)
                            ClearLiveZoomOverrideOnUi();
                    },
                    DiagnosticCategories.Workspace,
                    $"shell.persist_result.{key}");
            },
            epoch: WindowEpoch);
    }

    private void PersistUserSettingFromShellOnUi(string key, string value, string? successToastMessage = null)
    {
        var capturedUiEpoch = uiDispatcher.CurrentEpoch;
        var jsonVal = AotJson.Element(value);
        Tasks.Run(
            DiagnosticCategories.Workspace,
            $"manage_menu.persist.{key}",
            async ct =>
            {
                var result = await UpdateSettingValueAsync(key, jsonVal, SettingsScope.User, ct).ConfigureAwait(false);
                if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                    return;

                PostForEpoch(
                    capturedUiEpoch,
                    () =>
                    {
                        if (!result.Succeeded)
                        {
                            ClearLiveAppearanceOverridesOnUi();
                            ShowNotificationOnUi(
                                NotificationSeverity.Error,
                                result.ErrorMessage ?? L("manage.menu.saveSettingFailed", key),
                                source: L("notifications.settingsSource"));
                            return;
                        }

                        ClearLiveAppearanceOverridesOnUi();
                        if (!string.IsNullOrWhiteSpace(successToastMessage))
                        {
                            ShowNotificationOnUi(
                                NotificationSeverity.Info,
                                successToastMessage!,
                                source: L("settings.category.workbench"));
                        }
                    },
                    DiagnosticCategories.Workspace,
                    $"manage_menu.persist_done.{key}");
            },
            epoch: WindowEpoch);
    }

    internal Node? RenderManageMenuOverlayOnUi()
    {
        if (!manageMenuOpen.Value)
            return null;

        return new ManageMenuOverlay(this) { Key = "manage-menu-overlay" };
    }

    internal static IReadOnlyList<(string Id, string Label)> GetManageThemeOptions() => ManageThemeOptions;
    internal static IReadOnlyList<(string Id, string Label)> GetManageDensityOptions() => ManageDensityOptions;
}

/// <summary>
/// VS Code 1.150.0 bottom-left Manage Gear popover menu (#图1) anchored beside the Activity Bar gear button.
/// Supports inline Theme and Layout Density submenus, backdrop click and Escape dismissal, and Arc spring entry.
/// </summary>
internal sealed class ManageMenuOverlay(Workbench owner) : Component
{
    private readonly Ref<Element> menuRef = new();
    private Workbench owner = owner;

    protected override bool CanAdoptProps(Component other) =>
        other is ManageMenuOverlay o && ReferenceEquals(owner, o.owner);

    protected override void AdoptProps(Component other) =>
        owner = ((ManageMenuOverlay)other).owner;

    protected override void OnMount() => menuRef.Current?.Focus();

    private void OnKeyDownCapture(KeyEvent e)
    {
        if (e.IsRepeat)
            return;

        if (e.PhysicalKey == PhysicalKey.Escape)
        {
            e.PreventDefault();
            e.StopPropagation();
            if (owner.ManageMenuActiveSubmenuState.Peek() is not null)
                owner.SetManageMenuActiveSubmenuOnUi(null);
            else
                owner.CloseManageMenuOnUi();
        }
    }

    protected override Node Build()
    {
        _ = owner.SettingsUiRevisionState.Value;
        _ = owner.AppUpdateStateState.Value;
        var activeSubmenu = owner.ManageMenuActiveSubmenuState.Value;
        var updateMenuLabel = owner.GetUpdateMenuActionLabelOnUi();
        var currentTheme = owner.EffectiveColorThemeIdOnUi;
        var currentDensity = owner.EffectiveLayoutDensityOnUi;

        bool isMac = OperatingSystem.IsMacOS();
        var cmdPaletteShortcut = isMac ? "⇧⌘P" : "Ctrl+Shift+P";
        var openRecentShortcut = isMac ? "^R" : "Ctrl+R";
        var settingsShortcut = isMac ? "⌘," : "Ctrl+,";
        var extensionsShortcut = isMac ? "⇧⌘X" : "Ctrl+Shift+X";
        var keybindingsLabel = owner.L("manage.keybindings", isMac ? "⌘K ⌘S" : "Ctrl+K Ctrl+S");

        var items = new NodeList
        {
            BuildActionRow("command-palette", owner.L("palette.open"), cmdPaletteShortcut, owner.OpenCommandPaletteFromManageMenuOnUi),
            BuildActionRow("open-recent", owner.L("workbench.recent"), openRecentShortcut, owner.OpenRecentFromManageMenuOnUi),
            BuildDivider(),
            BuildActionRow("profiles", owner.L("workbench.profiles"), null, owner.ShowProfileInfoToastFromManageMenuOnUi),
            BuildActionRow("settings", owner.L("settings.title"), settingsShortcut, owner.OpenSettingsOnUi, isPrimaryDefaultHighlight: false),
            BuildActionRow("display-language", owner.L("locale.title"), null, owner.OpenDisplayLanguagePickerOnUi),
            BuildActionRow("extensions", owner.L("workbench.extensions"), extensionsShortcut, owner.OpenExtensionsFromManageMenuOnUi),
            BuildActionRow("keybindings", keybindingsLabel, null, owner.OpenKeybindingsFromManageMenuOnUi),
            BuildActionRow("snippets", owner.L("workbench.snippets"), null, owner.OpenUserSnippetsFromManageMenuOnUi),
            BuildActionRow("tasks", owner.L("workbench.tasks"), null, owner.RunTasksFromManageMenuOnUi),
            BuildActionRow("manage-trust", owner.L("workbench.manageTrust"), null, owner.ManageWorkspaceTrustFromUi),
            BuildSubmenuRow("theme", owner.L("workbench.theme"), activeSubmenu == "theme"),
            BuildSubmenuRow("density", owner.L("workbench.density"), activeSubmenu == "density"),
            BuildDivider(),
            BuildActionRow("backup", owner.L("workbench.backup"), null, owner.TriggerBackupFromManageMenuOnUi),
            BuildActionRow("import-vscode", owner.L("workbench.import"), null, owner.OpenVsCodeImportFromManageMenuOnUi),
            BuildDivider(),
            BuildActionRow("check-updates", updateMenuLabel, null, owner.CheckForUpdatesFromManageMenuOnUi),
        };

        var mainMenu = new Div
        {
            Ref = menuRef,
            TabIndex = 0,
            Class = "wb-manage-menu wb-popover-enter",
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = items,
        };
        mainMenu.Attributes["data-slot"] = "manage-menu";
        mainMenu.Attributes["role"] = "menu";
        mainMenu.Attributes["aria-label"] = owner.L("workbench.manageMenu");

        var overlayChildren = new NodeList { mainMenu };

        if (activeSubmenu == "theme")
        {
            overlayChildren.Add(BuildSubmenuCard(
                submenuId: "theme",
                bottomOffsetPx: 108,
                options: Workbench.GetManageThemeOptions(),
                activeValue: currentTheme,
                onSelect: owner.SelectColorThemeFromManageMenuOnUi));
        }
        else if (activeSubmenu == "density")
        {
            overlayChildren.Add(BuildSubmenuCard(
                submenuId: "density",
                bottomOffsetPx: 80,
                options: Workbench.GetManageDensityOptions(),
                activeValue: currentDensity,
                onSelect: owner.SelectLayoutDensityFromManageMenuOnUi));
        }

        var backdrop = new Div
        {
            Class = "wb-manage-backdrop",
            OnClick = _ => owner.CloseManageMenuOnUi(),
            OnKeyDownCapture = OnKeyDownCapture,
            Children = overlayChildren,
        };
        backdrop.Attributes["data-slot"] = "manage-menu-backdrop";
        return backdrop;
    }

    private Node BuildActionRow(
        string actionId,
        string label,
        string? shortcut,
        Action onInvoke,
        bool isPrimaryDefaultHighlight = false)
    {
        var children = new NodeList
        {
            new Text(label) { Class = "wb-manage-label wb-truncate" },
        };
        if (!string.IsNullOrEmpty(shortcut))
        {
            children.Add(new Text(shortcut!) { Class = "wb-manage-shortcut" });
        }

        var btn = new Button
        {
            Key = $"manage:{actionId}",
            Class = isPrimaryDefaultHighlight ? "wb-button wb-manage-item wb-manage-item-active" : "wb-button wb-manage-item",
            OnPointerEnter = _ => owner.SetManageMenuActiveSubmenuOnUi(null),
            OnClick = e =>
            {
                e.StopPropagation();
                onInvoke();
            },
            Children = children,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "menuitem";
        btn.Attributes["data-slot"] = "manage-menu-item";
        btn.Attributes["data-action-id"] = actionId;
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private Node BuildSubmenuRow(string submenuId, string label, bool isOpen)
    {
        var chevron = Workbench.Glyph(ArcIcons.ChevronRight, 13);
        chevron.Style = "width:13px;height:13px;flex-shrink:0;pointer-events:none;opacity:0.85;";

        var btn = new Button
        {
            Key = $"manage:sub:{submenuId}",
            Class = isOpen ? "wb-button wb-manage-item wb-manage-item-active" : "wb-button wb-manage-item",
            OnPointerEnter = _ => owner.SetManageMenuActiveSubmenuOnUi(submenuId),
            OnClick = e =>
            {
                e.StopPropagation();
                owner.SetManageMenuActiveSubmenuOnUi(submenuId);
            },
            Children =
            [
                new Text(label) { Class = "wb-manage-label wb-truncate" },
                chevron,
            ],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["role"] = "menuitem";
        btn.Attributes["aria-haspopup"] = "menu";
        btn.Attributes["aria-expanded"] = isOpen ? "true" : "false";
        btn.Attributes["data-slot"] = "manage-menu-item";
        btn.Attributes["data-action-id"] = submenuId;
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private Node BuildSubmenuCard(
        string submenuId,
        int bottomOffsetPx,
        IReadOnlyList<(string Id, string Label)> options,
        string activeValue,
        Action<string> onSelect)
    {
        var rows = new NodeList();
        for (int i = 0; i < options.Count; i++)
        {
            var opt = options[i];
            bool selected = string.Equals(activeValue, opt.Id, StringComparison.OrdinalIgnoreCase);

            Node checkSlot = selected
                ? Workbench.Glyph(ArcIcons.Check, 13)
                : new Div { Style = "width:13px;height:13px;flex-shrink:0;" };

            string label = LocalizeManageOption(submenuId, opt);
            var btn = new Button
            {
                Key = $"manage:sub:{submenuId}:{opt.Id}",
                Class = selected ? "wb-button wb-manage-item wb-manage-sub-item wb-manage-item-checked" : "wb-button wb-manage-item wb-manage-sub-item",
                OnClick = e =>
                {
                    e.StopPropagation();
                    onSelect(opt.Id);
                },
                Children =
                [
                    checkSlot,
                    new Text(label) { Class = "wb-manage-label wb-truncate" },
                ],
            };
            btn.Attributes["type"] = "button";
            btn.Attributes["role"] = "menuitemradio";
            btn.Attributes["aria-checked"] = selected ? "true" : "false";
            btn.Attributes["data-slot"] = "manage-submenu-item";
            btn.Attributes["data-submenu-id"] = submenuId;
            btn.Attributes["data-value"] = opt.Id;
            btn.Attributes["data-selected"] = selected ? "true" : "false";
            btn.Attributes["aria-label"] = label;
            rows.Add(btn);
        }

        var card = new Div
        {
            Key = $"manage-submenu:{submenuId}",
            Class = "wb-manage-submenu wb-popover-enter",
            Style = string.Create(CultureInfo.InvariantCulture, $"bottom:{bottomOffsetPx}px;"),
            OnClick = e => e.StopPropagation(),
            OnPointerDown = e => e.StopPropagation(),
            Children = rows,
        };
        card.Attributes["data-slot"] = "manage-submenu";
        card.Attributes["data-submenu-id"] = submenuId;
        card.Attributes["role"] = "menu";
        return card;
    }

    private string LocalizeManageOption(string submenuId, (string Id, string Label) option) => submenuId switch
    {
        "theme" when option.Id == "__picker__" => owner.L("manage.theme.picker"),
        "density" when option.Id == "compact" => owner.L("manage.density.compact"),
        "density" when option.Id == "default" => owner.L("manage.density.default"),
        "density" when option.Id == "comfortable" => owner.L("manage.density.comfortable"),
        _ => option.Label,
    };

    private static Node BuildDivider() => new Div { Class = "wb-manage-divider" };
}
