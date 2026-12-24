using System.Text;
using System.Text.Json;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Configuration;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

internal sealed record WalkthroughStepDefinition(
    string Id,
    string TitleKey,
    string DescriptionKey,
    string ActionLabelKey);

internal sealed record WalkthroughDefinition(
    string Id,
    string TitleKey,
    string SubtitleKey,
    string? BadgeKey,
    string IconColor,
    IReadOnlyList<WalkthroughStepDefinition> Steps);

public sealed partial class Workbench
{
    private const string WalkthroughProgressFileName = "walkthrough-progress.json";
    private const long TabStripDoubleClickWindowMs = 450;

    internal static readonly IReadOnlyList<WalkthroughDefinition> BuiltInWalkthroughs =
    [
        new(
            Id: "welcome-card-settings",
            TitleKey: "welcome.settingsCard",
            SubtitleKey: "welcome.settingsDetail",
            BadgeKey: null,
            IconColor: "#3794ff",
            Steps:
            [
                new("settings.theme", "walkthrough.settings.theme.title", "walkthrough.settings.theme.desc", "walkthrough.settings.theme.action"),
                new("settings.editor", "walkthrough.settings.editor.title", "walkthrough.settings.editor.desc", "walkthrough.settings.editor.action"),
                new("settings.language", "walkthrough.settings.language.title", "walkthrough.settings.language.desc", "walkthrough.settings.language.action"),
            ]),
        new(
            Id: "welcome-card-keybindings",
            TitleKey: "welcome.keybindingsCard",
            SubtitleKey: "welcome.keybindingsDetail",
            BadgeKey: "welcome.new",
            IconColor: "#4fc1ff",
            Steps:
            [
                new("keybindings.editor", "walkthrough.keybindings.editor.title", "walkthrough.keybindings.editor.desc", "walkthrough.keybindings.editor.action"),
                new("keybindings.import", "walkthrough.keybindings.import.title", "walkthrough.keybindings.import.desc", "walkthrough.keybindings.import.action"),
                new("keybindings.palette", "walkthrough.keybindings.palette.title", "walkthrough.keybindings.palette.desc", "walkthrough.keybindings.palette.action"),
            ]),
        new(
            Id: "welcome-card-openvsx",
            TitleKey: "welcome.extensionsCard",
            SubtitleKey: "welcome.extensionsDetail",
            BadgeKey: "welcome.updated",
            IconColor: "#cca700",
            Steps:
            [
                new("extensions.browse", "walkthrough.extensions.browse.title", "walkthrough.extensions.browse.desc", "walkthrough.extensions.browse.action"),
                new("extensions.install", "walkthrough.extensions.install.title", "walkthrough.extensions.install.desc", "walkthrough.extensions.install.action"),
                new("extensions.trust", "walkthrough.extensions.trust.title", "walkthrough.extensions.trust.desc", "walkthrough.extensions.trust.action"),
            ]),
        new(
            Id: "welcome-card-debug",
            TitleKey: "welcome.debugCard",
            SubtitleKey: "welcome.debugDetail",
            BadgeKey: "welcome.ready",
            IconColor: "#89d185",
            Steps:
            [
                new("debug.sidebar", "walkthrough.debug.sidebar.title", "walkthrough.debug.sidebar.desc", "walkthrough.debug.sidebar.action"),
                new("debug.terminal", "walkthrough.debug.terminal.title", "walkthrough.debug.terminal.desc", "walkthrough.debug.terminal.action"),
                new("debug.testing", "walkthrough.debug.testing.title", "walkthrough.debug.testing.desc", "walkthrough.debug.testing.action"),
            ]),
    ];

    private readonly State<bool> welcomeTabActive = new(false);
    private readonly State<bool> welcomeTabOpenedExplicitly = new(false);
    private readonly State<bool> welcomeDismissedWhenEmpty = new(false);
    private readonly State<string?> activeWalkthroughId = new((string?)null);
    private readonly State<string?> activeWalkthroughStepId = new((string?)null);
    private readonly State<int> walkthroughRevision = new(0);
    private readonly HashSet<string> completedWalkthroughStepIds = new(StringComparer.Ordinal);
    private bool walkthroughProgressHydrated;
    private long lastTabStripEmptyClickTicksMs;
    private EditorGroup? lastTabStripEmptyClickGroup;

    internal State<bool> WelcomeTabActiveState => welcomeTabActive;
    internal State<bool> WelcomeTabOpenedExplicitlyState => welcomeTabOpenedExplicitly;
    internal State<bool> WelcomeDismissedWhenEmptyState => welcomeDismissedWhenEmpty;
    internal State<string?> ActiveWalkthroughIdState => activeWalkthroughId;
    internal State<string?> ActiveWalkthroughStepIdState => activeWalkthroughStepId;
    internal State<int> WalkthroughRevisionState => walkthroughRevision;

    internal bool ShowWelcomeOnStartup =>
        !string.Equals(CurrentStartupEditor, "none", StringComparison.OrdinalIgnoreCase);

    internal bool IsWelcomeShownInGroupOnUi(EditorGroup group, EditorTab? active)
    {
        if (IsPrimaryOrActiveGroupForWelcome(group) && welcomeTabActive.Value)
            return true;

        if (active is null &&
            !welcomeDismissedWhenEmpty.Value &&
            ShowWelcomeOnStartup)
        {
            return true;
        }

        return false;
    }

    internal bool IsWelcomeTabPresentInGroupOnUi(EditorGroup group, EditorTab? active)
    {
        if (IsWelcomeShownInGroupOnUi(group, active))
            return true;

        return IsPrimaryOrActiveGroupForWelcome(group) && welcomeTabOpenedExplicitly.Value;
    }

    private bool IsPrimaryOrActiveGroupForWelcome(EditorGroup group)
    {
        var all = groups.Value;
        var activeGroup = current.Value?.Group ?? (all.Length > 0 ? all[0] : null);
        return ReferenceEquals(group, activeGroup);
    }

    internal string GetWelcomeTabTitleOnUi()
    {
        var wtId = activeWalkthroughId.Value;
        if (!string.IsNullOrWhiteSpace(wtId) && TryGetWalkthrough(wtId, out var wt))
            return L("welcome.walkthroughTabTitle", L(wt.TitleKey));
        return L("welcome.tabTitle");
    }

    internal void OpenWelcomeTabOnUi(string? walkthroughId = null)
    {
        EnsureWalkthroughProgressHydrated();
        UpdateOnUiOrInline(() =>
        {
            CloseManageMenuOnUi();
            CloseEditorContextMenu(restoreFocus: false);
            CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus: false);
            if (settingsModalOpen.Peek())
                settingsModalOpen.Value = false;
            if (settingsEditorTabOpen.Peek())
                settingsEditorTabOpen.Value = false;
            if (KeybindingsEditorTabOpenState.Peek())
                CloseKeybindingsEditorTabOnUi();
            if (GitGraphOpenState.Peek())
                CloseGitGraphOnUi();
            if (ExtensionDetailTabOpenState.Peek())
                CloseExtensionDetailTabOnUi();
            if (gitDiff.Peek() is not null)
                CloseGitDiff();

            welcomeDismissedWhenEmpty.Value = false;
            welcomeTabOpenedExplicitly.Value = true;
            welcomeTabActive.Value = true;
            if (!string.IsNullOrWhiteSpace(walkthroughId) && TryGetWalkthrough(walkthroughId, out var wt))
            {
                activeWalkthroughId.Value = wt.Id;
                activeWalkthroughStepId.Value = PickInitialStepId(wt);
            }
            else if (walkthroughId is null)
            {
                activeWalkthroughId.Value = null;
                activeWalkthroughStepId.Value = null;
            }
        });
    }

    internal void ActivateWelcomeTabOnUi()
    {
        EnsureWalkthroughProgressHydrated();
        UpdateOnUiOrInline(() =>
        {
            if (gitDiff.Peek() is not null)
                CloseGitDiff();
            if (settingsEditorTabOpen.Peek())
                CloseSettingsEditorTabOnUi();
            if (KeybindingsEditorTabOpenState.Peek())
                CloseKeybindingsEditorTabOnUi();
            if (GitGraphOpenState.Peek())
                CloseGitGraphOnUi();
            if (ExtensionDetailTabOpenState.Peek())
                CloseExtensionDetailTabOnUi();

            welcomeDismissedWhenEmpty.Value = false;
            welcomeTabOpenedExplicitly.Value = true;
            welcomeTabActive.Value = true;
        });
    }

    internal void DeactivateWelcomeTabOnUi()
    {
        if (welcomeTabActive.Peek())
            welcomeTabActive.Value = false;
        if (activeWalkthroughId.Peek() is not null)
        {
            activeWalkthroughId.Value = null;
            activeWalkthroughStepId.Value = null;
        }
    }

    internal void CloseWelcomeTabOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            welcomeTabActive.Value = false;
            welcomeTabOpenedExplicitly.Value = false;
            activeWalkthroughId.Value = null;
            activeWalkthroughStepId.Value = null;
            if (tabs.Peek().Length == 0)
                welcomeDismissedWhenEmpty.Value = true;
        });
    }

    internal void HandleTabStripEmptyPointerDownOnUi(EditorGroup group, PointerEvent e)
    {
        if (e.Button != PointerButtons.Left)
            return;

        long now = Environment.TickCount64;
        bool isDoubleClick = ReferenceEquals(lastTabStripEmptyClickGroup, group) &&
                             now - lastTabStripEmptyClickTicksMs <= TabStripDoubleClickWindowMs;
        if (isDoubleClick)
        {
            lastTabStripEmptyClickTicksMs = 0;
            lastTabStripEmptyClickGroup = null;
            e.PreventDefault();
            e.StopPropagation();
            CreateNewUntitledFileOnUi();
            return;
        }

        lastTabStripEmptyClickGroup = group;
        lastTabStripEmptyClickTicksMs = now;
    }

    internal void ToggleShowWelcomeOnStartupOnUi()
    {
        var nextValue = ShowWelcomeOnStartup ? "none" : "welcomePage";
        TriggerUpdateSettingFromUi("workbench.startupEditor", AotJson.Element(nextValue), SettingsScope.User);
    }

    internal static bool TryGetWalkthrough(string? id, out WalkthroughDefinition walkthrough)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            for (int i = 0; i < BuiltInWalkthroughs.Count; i++)
            {
                if (string.Equals(BuiltInWalkthroughs[i].Id, id, StringComparison.Ordinal))
                {
                    walkthrough = BuiltInWalkthroughs[i];
                    return true;
                }
            }
        }

        walkthrough = null!;
        return false;
    }

    internal (int Completed, int Total, int Percent) GetWalkthroughProgressOnUi(string walkthroughId)
    {
        EnsureWalkthroughProgressHydrated();
        _ = walkthroughRevision.Value;

        if (!TryGetWalkthrough(walkthroughId, out var wt) || wt.Steps.Count == 0)
            return (0, 0, 0);

        int completed = 0;
        for (int i = 0; i < wt.Steps.Count; i++)
        {
            if (completedWalkthroughStepIds.Contains(wt.Steps[i].Id))
                completed++;
        }

        int percent = (int)Math.Round(completed * 100.0 / wt.Steps.Count);
        return (completed, wt.Steps.Count, Math.Clamp(percent, 0, 100));
    }

    internal bool IsWalkthroughStepCompletedOnUi(string stepId)
    {
        EnsureWalkthroughProgressHydrated();
        _ = walkthroughRevision.Value;
        return completedWalkthroughStepIds.Contains(stepId);
    }

    internal void OpenWalkthroughDetailOnUi(string walkthroughId)
    {
        EnsureWalkthroughProgressHydrated();
        if (!TryGetWalkthrough(walkthroughId, out var wt))
            return;

        UpdateOnUiOrInline(() =>
        {
            welcomeDismissedWhenEmpty.Value = false;
            welcomeTabOpenedExplicitly.Value = true;
            welcomeTabActive.Value = true;
            activeWalkthroughId.Value = wt.Id;
            activeWalkthroughStepId.Value = PickInitialStepId(wt);
        });
    }

    internal void CloseWalkthroughDetailOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            activeWalkthroughId.Value = null;
            activeWalkthroughStepId.Value = null;
        });
    }

    internal void SelectWalkthroughStepOnUi(string stepId)
    {
        UpdateOnUiOrInline(() => activeWalkthroughStepId.Value = stepId);
    }

    internal void NavigateNextWalkthroughOnUi(string currentWalkthroughId)
    {
        for (int i = 0; i < BuiltInWalkthroughs.Count; i++)
        {
            if (string.Equals(BuiltInWalkthroughs[i].Id, currentWalkthroughId, StringComparison.Ordinal))
            {
                var next = BuiltInWalkthroughs[(i + 1) % BuiltInWalkthroughs.Count];
                OpenWalkthroughDetailOnUi(next.Id);
                return;
            }
        }
    }

    internal void HandleWalkthroughCardClickOnUi(string walkthroughId)
    {
        EnsureWalkthroughProgressHydrated();
        switch (walkthroughId)
        {
            case "welcome-card-keybindings":
                SetWalkthroughStepCompletedOnUi("keybindings.editor", completed: true);
                OpenKeybindingsEditorTabOnUi();
                break;

            case "welcome-card-debug":
                SetWalkthroughStepCompletedOnUi("debug.sidebar", completed: true);
                OpenDebugSidebarFromCommandOnUi();
                OpenWalkthroughDetailOnUi(walkthroughId);
                break;

            case "welcome-card-openvsx":
                SetWalkthroughStepCompletedOnUi("extensions.browse", completed: true);
                ShowExtensionsSidebarFromCommandOnUi();
                OpenWalkthroughDetailOnUi(walkthroughId);
                break;

            case "welcome-card-settings":
            default:
                OpenWalkthroughDetailOnUi(walkthroughId);
                break;
        }
    }

    internal void ExecuteWalkthroughStepActionOnUi(string stepId)
    {
        SetWalkthroughStepCompletedOnUi(stepId, completed: true);
        switch (stepId)
        {
            case "settings.theme":
                OpenColorThemePickerOnUi();
                break;
            case "settings.editor":
                OpenSettingsOnUi();
                break;
            case "settings.language":
                OpenDisplayLanguagePickerOnUi();
                break;
            case "keybindings.editor":
                OpenKeybindingsEditorTabOnUi();
                break;
            case "keybindings.import":
                OpenVsCodeImportDialogOnUi();
                break;
            case "keybindings.palette":
                OpenCommandPaletteOnUi();
                break;
            case "extensions.browse":
            case "extensions.install":
                ShowExtensionsSidebarFromCommandOnUi();
                break;
            case "extensions.trust":
                OpenSettingsOnUi();
                break;
            case "debug.sidebar":
                OpenDebugSidebarFromCommandOnUi();
                break;
            case "debug.terminal":
                DispatchWelcomeCommandOnUi("workbench.action.terminal.toggleTerminal");
                break;
            case "debug.testing":
                DispatchWelcomeCommandOnUi("workbench.view.testing.focus");
                break;
        }
    }

    internal void ApplyColorThemeFromWalkthroughOnUi(string themeId)
    {
        if (string.IsNullOrWhiteSpace(themeId))
            return;

        ApplyLiveThemeOverrideOnUi(themeId);
        ApplyThemeDescriptorToArcAndTerminalsOnUi(themeId);
        TriggerUpdateSettingFromUi("workbench.colorTheme", AotJson.Element(themeId), SettingsScope.User);
        SetWalkthroughStepCompletedOnUi("settings.theme", completed: true);
    }

    internal void ToggleWalkthroughStepCompletedOnUi(string stepId)
    {
        EnsureWalkthroughProgressHydrated();
        bool next = !completedWalkthroughStepIds.Contains(stepId);
        SetWalkthroughStepCompletedOnUi(stepId, next);
    }

    internal void SetWalkthroughStepCompletedOnUi(string stepId, bool completed)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            return;

        EnsureWalkthroughProgressHydrated();
        bool changed = completed
            ? completedWalkthroughStepIds.Add(stepId)
            : completedWalkthroughStepIds.Remove(stepId);

        if (!changed)
            return;

        PersistWalkthroughProgressSafe();
        UpdateOnUiOrInline(() => walkthroughRevision.Value = walkthroughRevision.Peek() + 1);
    }

    internal void MarkWalkthroughAllCompletedOnUi(string walkthroughId, bool completed)
    {
        EnsureWalkthroughProgressHydrated();
        if (!TryGetWalkthrough(walkthroughId, out var wt))
            return;

        bool changed = false;
        for (int i = 0; i < wt.Steps.Count; i++)
        {
            var id = wt.Steps[i].Id;
            changed |= completed
                ? completedWalkthroughStepIds.Add(id)
                : completedWalkthroughStepIds.Remove(id);
        }

        if (!changed)
            return;

        PersistWalkthroughProgressSafe();
        UpdateOnUiOrInline(() => walkthroughRevision.Value = walkthroughRevision.Peek() + 1);
    }

    private string PickInitialStepId(WalkthroughDefinition wt)
    {
        for (int i = 0; i < wt.Steps.Count; i++)
        {
            if (!completedWalkthroughStepIds.Contains(wt.Steps[i].Id))
                return wt.Steps[i].Id;
        }
        return wt.Steps.Count > 0 ? wt.Steps[0].Id : string.Empty;
    }

    private string ResolveWalkthroughProgressPath()
    {
        var profile = string.IsNullOrWhiteSpace(options.ProfileDirectory)
            ? WorkbenchOptions.DefaultApplicationProfileDirectory
            : options.ProfileDirectory;
        return Path.Combine(profile, WalkthroughProgressFileName);
    }

    private void EnsureWalkthroughProgressHydrated()
    {
        if (walkthroughProgressHydrated)
            return;
        walkthroughProgressHydrated = true;

        try
        {
            var path = ResolveWalkthroughProgressPath();
            if (!File.Exists(path))
                return;

            var json = File.ReadAllText(path, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("completedSteps", out var stepsEl) &&
                stepsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in stepsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                        completedWalkthroughStepIds.Add(id);
                }
            }
        }
        catch
        {
            // Walkthrough progress persistence is strictly best-effort.
        }
    }

    private void PersistWalkthroughProgressSafe()
    {
        try
        {
            var path = ResolveWalkthroughProgressPath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            using var stream = new MemoryStream(256);
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("completedSteps");
                foreach (var id in completedWalkthroughStepIds)
                    writer.WriteStringValue(id);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            File.WriteAllBytes(path, stream.ToArray());
        }
        catch
        {
            // Best-effort persistence.
        }
    }
}
