using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Git;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Localization;
using AwA.Code.Core.Terminal;
using AwAUI;
using AwAUI.Svg;
using AwAUI.UI;

namespace AwA.Code.Desktop;

public enum SettingsScope
{
    User = 0,
    Workspace = 1,
}

public enum SettingControlKind
{
    Boolean = 0,
    Number = 1,
    Enum = 2,
    String = 3,
    Json = 4,
}

/// <summary>
/// Optional presentation hint layered on top of <see cref="SettingControlKind"/>. The value type and persistence stay
/// those of the control kind; the hint only adds an affordance (for example a font list next to a string input).
/// </summary>
public enum SettingInputHint
{
    None = 0,

    /// <summary>A comma-separated font family stack: free text plus a searchable list of installed fonts.</summary>
    FontFamily = 1,
}

public sealed record SettingOptionDescriptor(
    string Value,
    string Label,
    string? Description = null);

public sealed record SettingItemDescriptor(
    string Key,
    string Title,
    string Description,
    string Category,
    SettingControlKind ControlKind,
    IReadOnlyList<SettingOptionDescriptor>? Options = null,
    double? Minimum = null,
    double? Maximum = null,
    double Step = 1,
    bool IsInteger = false,
    JsonElement? FallbackDefaultValue = null,
    bool AllowsWorkspaceScope = true,
    string? CategoryId = null,
    string? EnglishTitle = null,
    string? CategoryPrefix = null,
    string? OwnerId = null,
    bool IsCommonlyUsed = false,
    string? Placeholder = null,
    IReadOnlyList<string>? SecondaryCategoryIds = null,
    SettingInputHint InputHint = SettingInputHint.None);

public sealed record SettingsWriteResult(
    bool Succeeded,
    SettingsScope Scope,
    string? FilePath,
    string? Key,
    string? ErrorMessage = null,
    bool FilePreserved = true)
{
    public static SettingsWriteResult Ok(SettingsScope scope, string filePath, string key) =>
        new(true, scope, filePath, key, null, true);

    public static SettingsWriteResult Failed(
        SettingsScope scope,
        string? filePath,
        string? key,
        string errorMessage,
        bool filePreserved = true) =>
        new(false, scope, filePath, key, errorMessage, filePreserved);
}

public sealed record WorkspaceFileOperationResult(
    bool Succeeded,
    string? TargetPath,
    string? PreviousPath = null,
    bool IsDirectory = false,
    string? ErrorMessage = null,
    string? ErrorCode = null)
{
    public static WorkspaceFileOperationResult Ok(
        string targetPath,
        bool isDirectory = false,
        string? previousPath = null) =>
        new(true, targetPath, previousPath, isDirectory, null, null);

    public static WorkspaceFileOperationResult Failed(
        string? targetPath,
        string errorMessage,
        string errorCode,
        string? previousPath = null,
        bool isDirectory = false) =>
        new(false, targetPath, previousPath, isDirectory, errorMessage, errorCode);
}

internal enum SettingsPresentationMode
{
    Sidebar = 0,
    Modal = 1,
    EditorTab = 2,
}

internal sealed record SettingsTocNode(
    string Id,
    string Label,
    IReadOnlyList<SettingsTocNode> Children,
    bool IsExtensionNode = false,
    string? ExtensionOwnerId = null);

internal sealed record SettingsFeedbackBanner(
    string Message,
    bool IsError,
    SettingsScope? OpenJsonScope = null);

internal sealed record SettingsItemViewModel(
    SettingItemDescriptor Descriptor,
    JsonElement? EffectiveValue,
    JsonElement? ScopeValue,
    JsonElement? DefaultValue,
    bool HasScopeOverride,
    bool IsModified,
    bool InheritedFromUserOverride,
    bool IsTrustRestricted,
    bool DisabledInCurrentScope = false);

internal sealed class ExplorerInlineCreateSession(bool isFolder, string? targetDirectory = null)
{
    public bool IsFolder { get; } = isFolder;
    public string? TargetDirectory { get; } = targetDirectory;
    public State<string> Text { get; } = new("");
    public State<string?> InlineError { get; } = new((string?)null);
    public State<bool> IsSubmitting { get; } = new(false);
}

internal sealed class ExplorerInlineRenameSession(string targetPath, bool isDirectory, string originalName)
{
    public string TargetPath { get; } = targetPath;
    public bool IsDirectory { get; } = isDirectory;
    public string OriginalName { get; } = originalName;
    public State<string> Text { get; } = new(originalName);
    public State<string?> InlineError { get; } = new((string?)null);
    public State<bool> IsSubmitting { get; } = new(false);
}

internal sealed record ExplorerFileClipboardEntry(string FullPath, bool IsCut);

/// <summary>
/// P7-SETTINGS-EXPLORER-UI coordinator for <see cref="Workbench"/>:
/// - Visual Settings UI state, safe JSON/JSONC read-modify-write for User &amp; Workspace <c>settings.json</c>,
///   and template creation/opening for <c>settings.json</c> / <c>keybindings.json</c>.
/// - Strict workspace-bounded Explorer file operations (create file/folder, rename, delete) with dirty-buffer
///   protection and compact inline creation bar state.
/// - Bounded-timeout LSP format-on-save (<c>editor.formatOnSave</c>) coordinator that never blocks user saves.
/// </summary>
public sealed partial class Workbench
{
    private const string SettingsUiSchemaOwnerId = "builtin.settingsUi";
    private const string KeyRenderWhitespace = "editor.renderWhitespace";
    private const string KeyFormatOnSave = "editor.formatOnSave";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions IndentedSettingsJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly StringComparison SettingsPathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static class FolderPlusIconHolder
    {
        internal static readonly SvgDocument Value = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" " +
            "fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.75\" stroke-linecap=\"round\" stroke-linejoin=\"round\">" +
            "<path d=\"M12 10v6 M9 13h6 M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z\"/></svg>");
    }

    private static class CuratedSettingsHolder
    {
        internal static readonly IReadOnlyList<SettingItemDescriptor> Catalog = BuildCuratedSettingsCatalog();
        internal static readonly HashSet<string> Keys = BuildCuratedKeySet(Catalog);
    }

    internal static SvgDocument FolderPlusIcon => FolderPlusIconHolder.Value;
    internal static IReadOnlyList<SettingItemDescriptor> CuratedSettingsCatalog => CuratedSettingsHolder.Catalog;
    private static HashSet<string> CuratedSettingKeys => CuratedSettingsHolder.Keys;

    private readonly State<SettingsScope> settingsScope = new(SettingsScope.User);
    private readonly State<string> settingsSearchQuery = new("");
    private readonly State<long> settingsUiRevision = new(0);
    private readonly State<SettingsFeedbackBanner?> settingsFeedback = new((SettingsFeedbackBanner?)null);
    private readonly State<bool> settingsWriting = new(false);
    private readonly State<bool> settingsModalOpen = new(false);
    private readonly State<bool> settingsModalMaximized = new(false);
    private readonly State<bool> settingsEditorTabOpen = new(false);
    private readonly State<string> settingsActiveCategory = new("editor");
    private readonly State<HashSet<string>> settingsExpandedTocNodes = new(new HashSet<string>(StringComparer.Ordinal) { "editor" });
    private readonly State<bool> settingsFilterMenuOpen = new(false);
    private readonly State<ExplorerInlineCreateSession?> explorerInlineCreate = new((ExplorerInlineCreateSession?)null);
    private readonly State<ExplorerInlineRenameSession?> explorerInlineRename = new((ExplorerInlineRenameSession?)null);
    private readonly State<ExplorerFileClipboardEntry?> explorerFileClipboard = new((ExplorerFileClipboardEntry?)null);
    private readonly State<string?> selectedFileForComparePath = new((string?)null);

    private readonly SemaphoreSlim settingsFileWriteGate = new(1, 1);
    private readonly SemaphoreSlim explorerFileOpGate = new(1, 1);

    private int settingsAndExplorerHooked;
    private int settingsAndExplorerDetached;
    private IDisposable? settingsExtraSchemaRegistration;

    internal TimeSpan FormatOnSaveTimeout { get; set; } = TimeSpan.FromSeconds(2);
    internal Action<string>? OsFileManagerRevealOverrideForTesting { get; set; }

    // ---- Internal reactive state accessors & Wave 10.2 / 13.2 hooks ----

    internal State<SettingsScope> SettingsScopeState => settingsScope;
    internal State<string> SettingsSearchQueryState => settingsSearchQuery;
    internal State<long> SettingsUiRevisionState => settingsUiRevision;
    internal State<SettingsFeedbackBanner?> SettingsFeedbackState => settingsFeedback;
    internal State<bool> SettingsWritingState => settingsWriting;
    internal State<bool> SettingsModalOpenState => settingsModalOpen;
    internal State<bool> SettingsModalMaximizedState => settingsModalMaximized;
    internal State<bool> SettingsEditorTabOpenState => settingsEditorTabOpen;
    internal State<string> SettingsActiveCategoryState => settingsActiveCategory;
    internal State<HashSet<string>> SettingsExpandedTocNodesState => settingsExpandedTocNodes;
    internal State<bool> SettingsFilterMenuOpenState => settingsFilterMenuOpen;
    internal State<string> ExplorerFolderState => folder;
    internal State<ExplorerInlineCreateSession?> ExplorerInlineCreateState => explorerInlineCreate;
    internal State<ExplorerInlineRenameSession?> ExplorerInlineRenameState => explorerInlineRename;
    internal State<ExplorerFileClipboardEntry?> ExplorerFileClipboardState => explorerFileClipboard;
    internal State<string?> SelectedFileForComparePathState => selectedFileForComparePath;

    internal Action<string, string, bool>? NotifySettingsEventOnUi { get; set; }

    internal string CurrentColorThemeId =>
        ConfigurationSnapshot.Get<string>("workbench.colorTheme", fallback: "Default Dark Modern") ?? "Default Dark Modern";

    internal string CurrentLayoutDensity =>
        ConfigurationSnapshot.Get<string>("workbench.layoutDensity", fallback: "compact") ?? "compact";

    internal bool CurrentBreadcrumbsEnabled =>
        ConfigurationSnapshot.Get<bool>("breadcrumbs.enabled", fallback: true);

    internal bool CurrentStatusBarVisible =>
        ConfigurationSnapshot.Get<bool>("workbench.statusBar.visible", fallback: true);

    internal string CurrentMotionLevel =>
        ConfigurationSnapshot.Get<string>("awacode.motion.level", fallback: "full") ?? "full";

    internal string CurrentSettingsOpenMode =>
        ConfigurationSnapshot.Get<string>("workbench.settings.openMode", fallback: "modal") ?? "modal";

    internal string CurrentSettingsEditor =>
        ConfigurationSnapshot.Get<string>("workbench.settings.editor", fallback: "ui") ?? "ui";

    internal string CurrentShowTabs =>
        ConfigurationSnapshot.Get<string>("workbench.editor.showTabs", fallback: "multiple") ?? "multiple";

    internal string CurrentStartupEditor =>
        ConfigurationSnapshot.Get<string>("workbench.startupEditor", fallback: "welcomePage") ?? "welcomePage";

    internal double CurrentZoomLevel =>
        Math.Clamp(ConfigurationSnapshot.Get<double>("window.zoomLevel", fallback: 0), -3, 3);

    // ---- Public Settings & Explorer status properties ----

    public SettingsScope ActiveSettingsScope => settingsScope.Peek();
    public string SettingsSearchQuery => settingsSearchQuery.Peek();
    public string? WorkspaceSettingsFilePath =>
        TryResolveWorkspaceRootForSettings() is { } root
            ? Path.Combine(root, ".vscode", "settings.json")
            : null;
    public bool HasWorkspaceSettingsScope => TryResolveWorkspaceRootForSettings() is not null;
    public string? SettingsFeedbackMessage => settingsFeedback.Peek()?.Message;
    public bool SettingsFeedbackIsError => settingsFeedback.Peek()?.IsError ?? false;

    public bool IsInlineExplorerCreateOpen => explorerInlineCreate.Peek() is not null;
    public bool IsInlineExplorerCreateFolder => explorerInlineCreate.Peek()?.IsFolder ?? false;
    public string? InlineExplorerCreateTargetDirectory => explorerInlineCreate.Peek()?.TargetDirectory;
    public string InlineExplorerCreateText => explorerInlineCreate.Peek()?.Text.Peek() ?? string.Empty;
    public string? InlineExplorerCreateError => explorerInlineCreate.Peek()?.InlineError.Peek();

    public bool IsInlineExplorerRenameOpen => explorerInlineRename.Peek() is not null;
    public string? InlineExplorerRenameTargetPath => explorerInlineRename.Peek()?.TargetPath;
    public string InlineExplorerRenameText => explorerInlineRename.Peek()?.Text.Peek() ?? string.Empty;
    public string? InlineExplorerRenameError => explorerInlineRename.Peek()?.InlineError.Peek();

    public bool HasExplorerFileClipboard => explorerFileClipboard.Peek() is not null;
    public string? ExplorerFileClipboardPath => explorerFileClipboard.Peek()?.FullPath;
    public bool IsExplorerFileClipboardCut => explorerFileClipboard.Peek()?.IsCut ?? false;
    public string? SelectedFileForComparePath => selectedFileForComparePath.Peek();
    public string? LastCopiedClipboardText { get; private set; }

    // ---- Wave 8 shell wiring internal entry points ----

    internal void RenderSettingsSidebarOnUi(NodeList heading, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(body);
        EnsureSettingsAndExplorerLifecycleHooked();

        SettingsView.RenderHeadingTools(this, heading);
        body.Add(new SettingsView(this, SettingsPresentationMode.Sidebar) { Key = "settings-view" });
    }

    // ---- Wave 10.2 Floating Settings Modal & Editor Tab Hooks ----

    internal void OpenSettingsModalOnUi(string? initialQuery = null, string? initialCategory = null)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        UpdateOnUiOrInline(() =>
        {
            if (initialQuery is not null)
                settingsSearchQuery.Value = initialQuery;

            if (!string.IsNullOrWhiteSpace(initialCategory))
                SelectSettingsCategoryInternalOnUi(initialCategory!);

            settingsFilterMenuOpen.Value = false;
            settingsModalOpen.Value = true;
        });
    }

    internal void CloseSettingsModalOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            settingsFilterMenuOpen.Value = false;
            settingsModalOpen.Value = false;
        });
    }

    internal void ToggleSettingsModalMaximizedOnUi()
    {
        UpdateOnUiOrInline(() => settingsModalMaximized.Value = !settingsModalMaximized.Peek());
    }

    internal void PopOutSettingsToEditorTabOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        UpdateOnUiOrInline(() =>
        {
            settingsFilterMenuOpen.Value = false;
            settingsModalOpen.Value = false;
            settingsEditorTabOpen.Value = true;
        });
    }

    internal void CloseSettingsEditorTabOnUi()
    {
        UpdateOnUiOrInline(() =>
        {
            settingsFilterMenuOpen.Value = false;
            settingsEditorTabOpen.Value = false;
        });
    }

    internal void SelectSettingsCategoryOnUi(string categoryId)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        if (string.IsNullOrWhiteSpace(categoryId))
            return;

        UpdateOnUiOrInline(() => SelectSettingsCategoryInternalOnUi(categoryId.Trim()));
    }

    private void SelectSettingsCategoryInternalOnUi(string categoryId)
    {
        settingsActiveCategory.Value = categoryId;
        var dotIndex = categoryId.IndexOf('.');
        if (dotIndex > 0)
        {
            var parentId = categoryId[..dotIndex];
            var currentExpanded = settingsExpandedTocNodes.Peek();
            if (!currentExpanded.Contains(parentId))
            {
                var next = new HashSet<string>(currentExpanded, StringComparer.Ordinal) { parentId };
                settingsExpandedTocNodes.Value = next;
            }
        }
    }

    internal void ToggleSettingsTocExpandOnUi(string categoryId)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        if (string.IsNullOrWhiteSpace(categoryId))
            return;

        UpdateOnUiOrInline(() =>
        {
            var currentExpanded = settingsExpandedTocNodes.Peek();
            var next = new HashSet<string>(currentExpanded, StringComparer.Ordinal);
            if (!next.Add(categoryId))
                next.Remove(categoryId);
            settingsExpandedTocNodes.Value = next;
        });
    }

    internal void ToggleSettingsFilterMenuOnUi()
    {
        UpdateOnUiOrInline(() => settingsFilterMenuOpen.Value = !settingsFilterMenuOpen.Peek());
    }

    internal void CloseSettingsFilterMenuOnUi()
    {
        UpdateOnUiOrInline(() => settingsFilterMenuOpen.Value = false);
    }

    internal void AppendSettingsSearchFilterTokenOnUi(string token)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        if (string.IsNullOrWhiteSpace(token))
            return;

        UpdateOnUiOrInline(() =>
        {
            var existing = settingsSearchQuery.Peek().Trim();
            string next;
            if (string.Equals(token, "@modified", StringComparison.OrdinalIgnoreCase))
            {
                var parts = existing.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
                var existingIdx = parts.FindIndex(static p => string.Equals(p, "@modified", StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                    parts.RemoveAt(existingIdx);
                else
                    parts.Insert(0, "@modified");
                next = string.Join(' ', parts);
            }
            else if (existing.Length == 0)
            {
                next = token;
            }
            else if (existing.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                next = existing;
            }
            else
            {
                next = $"{existing} {token}";
            }

            settingsSearchQuery.Value = next;
            settingsFilterMenuOpen.Value = false;
        });
    }

    internal Node? RenderSettingsModalOverlayOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        if (!settingsModalOpen.Value)
            return null;

        return new SettingsModalOverlay(this) { Key = "settings-modal-overlay" };
    }

    internal Node RenderSettingsEditorPageOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        return new SettingsView(this, SettingsPresentationMode.EditorTab) { Key = "settings-editor-page" };
    }

    internal void TriggerExportSettingsBackupFromUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "settings.export_backup",
            async ct => await ExportSettingsBackupAsync(ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    internal async Task<SettingsWriteResult> ExportSettingsBackupAsync(CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        var backupsDir = Path.Combine(ProfileDirectory, "backups");
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var backupPath = Path.Combine(backupsDir, $"settings-backup-{timestamp}.json");

        try
        {
            var (settingsNode, settingsRaw, settingsValid) = await ReadJsonFileForBackupAsync(UserSettingsFilePath, isArray: false, ct).ConfigureAwait(false);
            var (keybindingsNode, keybindingsRaw, keybindingsValid) = await ReadJsonFileForBackupAsync(UserKeybindingsFilePath, isArray: true, ct).ConfigureAwait(false);

            var payload = new JsonObject
            {
                ["version"] = 1,
                ["exportedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["userSettingsValid"] = settingsValid,
                ["userSettings"] = settingsNode,
                ["userKeybindingsValid"] = keybindingsValid,
                ["userKeybindings"] = keybindingsNode,
            };

            if (!settingsValid && settingsRaw is not null)
                payload["userSettingsRaw"] = settingsRaw;
            if (!keybindingsValid && keybindingsRaw is not null)
                payload["userKeybindingsRaw"] = keybindingsRaw;

            var serialized = payload.ToJsonString(IndentedSettingsJsonOptions) + "\n";
            await WriteUtf8NoBomAtomicallyAsync(backupPath, serialized, ct).ConfigureAwait(false);

            var fileName = Path.GetFileName(backupPath);
            var okMessage = L("settings.backupExported", fileName);
            SetSettingsFeedbackSafe(okMessage, isError: false);
            NotifySettingsEventSafe(L("settings.backupComplete"), L("settings.backupLocation", backupPath), isError: false);
            return SettingsWriteResult.Ok(SettingsScope.User, backupPath, "settings.backup");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var err = L("settings.backupExportError", ex.Message);
            SetSettingsFeedbackSafe(err, isError: true);
            NotifySettingsEventSafe(L("settings.backupFailed"), err, isError: true);
            return SettingsWriteResult.Failed(SettingsScope.User, backupPath, "settings.backup", err, filePreserved: true);
        }
    }

    private static async Task<(JsonNode ParsedNode, string? RawFallback, bool IsValid)> ReadJsonFileForBackupAsync(
        string path,
        bool isArray,
        CancellationToken ct)
    {
        if (!File.Exists(path))
            return (isArray ? new JsonArray() : new JsonObject(), null, true);

        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var parsed = JsoncParser.ParseBytes(bytes);
        if (!parsed.Succeeded)
            return (isArray ? new JsonArray() : new JsonObject(), Utf8NoBom.GetString(bytes), false);

        if (parsed.IsEmpty || parsed.RootElement is not { } root)
            return (isArray ? new JsonArray() : new JsonObject(), null, true);

        if (isArray && root.ValueKind == JsonValueKind.Array)
            return (JsonNode.Parse(root.GetRawText()) ?? new JsonArray(), null, true);

        if (!isArray && root.ValueKind == JsonValueKind.Object)
            return (BuildPreservedJsonObject(root), null, true);

        return (isArray ? new JsonArray() : new JsonObject(), Utf8NoBom.GetString(bytes), false);
    }

    private void NotifySettingsEventSafe(string title, string message, bool isError)
    {
        if (NotifySettingsEventOnUi is not { } handler)
            return;

        UpdateOnUiOrInline(() =>
        {
            try
            {
                handler(title, message, isError);
            }
            catch
            {
                // Keep notification callbacks isolated from settings persistence.
            }
        });
    }

    /// <summary>
    /// Appends "新建文件" and "新建文件夹" tool buttons to the Explorer heading and, when inline creation
    /// is active, adds the compact inline creation bar to <paramref name="body"/>.
    /// Call before <c>Tree(body, folder.Value, 0)</c> so the inline input renders at the top of the tree.
    /// </summary>
    internal void AppendExplorerCreationToolsOnUi(NodeList heading, NodeList body)
    {
        ArgumentNullException.ThrowIfNull(heading);
        ArgumentNullException.ThrowIfNull(body);
        EnsureSettingsAndExplorerLifecycleHooked();

        bool hasWorkspace = folder.Value.Length > 0;
        if (hasWorkspace)
        {
            var newFileBtn = ActionButton(
                L("explorer.createFile"),
                "wb-tool",
                () => StartInlineExplorerCreateOnUi(isFolder: false),
                Glyph(ArcIcons.FilePlus, 15));
            newFileBtn.Attributes["data-slot"] = "explorer-new-file";
            heading.Add(new Tooltip
            {
                Key = "explorer-new-file-tooltip",
                Content = L("explorer.createFile"),
                Side = AwAUI.Controls.Primitives.Side.Bottom,
                Children = [newFileBtn],
            });

            var newFolderBtn = ActionButton(
                L("explorer.createFolder"),
                "wb-tool",
                () => StartInlineExplorerCreateOnUi(isFolder: true),
                Glyph(FolderPlusIcon, 15));
            newFolderBtn.Attributes["data-slot"] = "explorer-new-folder";
            heading.Add(new Tooltip
            {
                Key = "explorer-new-folder-tooltip",
                Content = L("explorer.createFolder"),
                Side = AwAUI.Controls.Primitives.Side.Bottom,
                Children = [newFolderBtn],
            });
        }

        if (explorerInlineCreate.Value is { } session &&
            (string.IsNullOrEmpty(session.TargetDirectory) || !expanded.Value.ContainsKey(session.TargetDirectory)))
        {
            body.Add(new ExplorerInlineCreateBar(this, session)
            {
                Key = session,
            });
        }
    }

    internal void OpenSettingsJsonInEditorOnUi(bool workspaceScope)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        var scope = workspaceScope ? SettingsScope.Workspace : SettingsScope.User;
        if (!TryResolveSettingsFilePath(scope, out var targetPath, out var reason))
        {
            SetSettingsFeedbackOnUi(reason!, isError: true);
            error.Value = reason;
            return;
        }

        var ensured = EnsureJsonTemplateFileExists(targetPath!, "{}\n", out var ioError);
        if (!ensured)
        {
            SetSettingsFeedbackOnUi(ioError!, isError: true);
            error.Value = ioError;
            return;
        }

        settingsFeedback.Value = null;
        OpenFilePathSafelyOnUi(targetPath!);
    }

    internal void OpenKeybindingsJsonInEditorOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        var targetPath = UserKeybindingsFilePath;
        if (!EnsureJsonTemplateFileExists(targetPath, "[]\n", out var ioError))
        {
            SetSettingsFeedbackOnUi(ioError!, isError: true);
            error.Value = ioError;
            return;
        }

        settingsFeedback.Value = null;
        OpenFilePathSafelyOnUi(targetPath);
    }

    internal void StartInlineExplorerCreateOnUi(bool isFolder, string? targetDirectory = null)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        var wsRoot = TryResolveActiveWorkspaceRoot();
        if (wsRoot is null)
        {
            error.Value = L("explorer.openFolderToCreate");
            return;
        }

        string? resolvedSubfolder = null;
        string expandRoot = wsRoot;
        if (!string.IsNullOrWhiteSpace(targetDirectory))
        {
            if (!TryResolveWorkspaceDirectoryInAnyRoot(targetDirectory, out var owningRoot, out var resolvedDir, out var failReason, out _))
            {
                UpdateOnUiOrInline(() => error.Value = failReason);
                return;
            }

            expandRoot = owningRoot!;
            var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(owningRoot!);
            var realTarget = LanguageServerConfigParser.NormalizePathWithRealTarget(resolvedDir!);
            if (IsMultiRootWorkspace || !string.Equals(realTarget, realRoot, SettingsPathComparison))
                resolvedSubfolder = RebasePathOntoWorkspaceFolder(resolvedDir!, owningRoot!);
        }

        UpdateOnUiOrInline(() =>
        {
            explorerInlineRename.Value = null;
            if (resolvedSubfolder is not null)
            {
                ClearCustomActivityContainerOnUi();
                sidebar.Value = View.Files;
                ExpandWorkspaceDirectoryChainOnUi(resolvedSubfolder, expandRoot);
            }
            explorerInlineCreate.Value = new ExplorerInlineCreateSession(isFolder, resolvedSubfolder);
        });
    }

    /// <summary>
    /// Runs document formatting before saving <paramref name="tab"/> if and only if
    /// <c>editor.formatOnSave</c> is enabled for the tab's resource &amp; language. Follows the unified
    /// pipeline: ready LSP server supporting formatting → extension <c>DocumentFormattingEditProvider</c> →
    /// built-in <c>LocalDocumentFormatter</c>. Always enforces a bounded timeout and swallows
    /// timeout/provider errors so user saves are never blocked.
    /// </summary>
    internal async Task<bool> FormatTabBeforeSaveIfEnabledAsync(EditorTab tab, CancellationToken ct = default)
    {
        if (tab is null || tab.Session.IsDisposed || !WindowScope.IsActive || IsTeardownStarted)
            return false;

        var uri = tab.Session.CanonicalUri;
        var languageId = tab.Language;
        if (!ConfigurationSnapshot.Get<bool>(KeyFormatOnSave, uri, languageId, fallback: false))
            return false;

        bool hasLspFormatter = languageServices is { } mgr &&
            mgr.TryGetReadySessionStatusForDocument(tab.Session, out var status) &&
            status.SupportsFormatting;
        bool hasExtensionFormatter = HasExtensionDocumentFormattingProvider(uri, languageId);

        if (hasLspFormatter || hasExtensionFormatter)
        {
            var timeout = FormatOnSaveTimeout > TimeSpan.Zero ? FormatOnSaveTimeout : TimeSpan.FromSeconds(2);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(timeout);

            try
            {
                var result = await FormatDocumentWithLspAsync(uri, linkedCts.Token).ConfigureAwait(false);
                if (result.Applied && result.TotalEditCount > 0)
                    return true;
            }
            catch (OperationCanceledException)
            {
                Diagnostics.RecordEvent(
                    DiagnosticCategories.Workspace,
                    "editor.format_on_save.timeout",
                    AwA.Code.Core.Foundation.DiagnosticSeverity.Warning,
                    WindowId.Value,
                    WorkspaceEpoch,
                    anonymousTargetId: DiagnosticSanitizer.AnonymizePath(uri.IsFile ? uri.LocalPath : uri.ToString()));
                return false;
            }
            catch (Exception ex)
            {
                Diagnostics.RecordException(
                    DiagnosticCategories.Workspace,
                    "editor.format_on_save.failed",
                    ex,
                    WindowId.Value,
                    WorkspaceEpoch,
                    anonymousTargetId: DiagnosticSanitizer.AnonymizePath(uri.IsFile ? uri.LocalPath : uri.ToString()));
                return false;
            }
        }

        if (!AwA.Code.Core.Formatting.LocalDocumentFormatter.CanFormat(languageId, tab.Document.Path))
            return false;

        try
        {
            return await InvokeOnUiAsync(() =>
            {
                if (tab.Session.IsDisposed || !WindowScope.IsActive || IsTeardownStarted)
                    return false;
                return TryFormatTabLocallyOnUi(tab, out var localRes) && localRes.Changed;
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    // ---- Public Settings View & Safe Write APIs ----

    public void SetSettingsScope(SettingsScope scope)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        if (scope == SettingsScope.Workspace && !HasWorkspaceSettingsScope)
        {
            SetSettingsFeedbackSafe(L("settings.cannotSwitchWorkspace"), isError: true);
            return;
        }

        UpdateOnUiOrInline(() =>
        {
            settingsScope.Value = scope;
            settingsFeedback.Value = null;
        });
    }

    public void SetSettingsSearchQuery(string? queryText)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        var next = queryText ?? string.Empty;
        UpdateOnUiOrInline(() => settingsSearchQuery.Value = next);
    }

    public IReadOnlyList<SettingItemDescriptor> GetVisibleSettings(
        string? searchQuery = null,
        SettingsScope? scope = null)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        var effectiveScope = ResolveEffectiveSettingsScope(scope ?? settingsScope.Peek());
        var rawQuery = searchQuery ?? settingsSearchQuery.Peek();
        var items = BuildSettingsItemViewModels(effectiveScope, rawQuery);
        var result = new SettingItemDescriptor[items.Count];
        for (int i = 0; i < items.Count; i++)
            result[i] = items[i].Descriptor;
        return result;
    }

    public Task<SettingsWriteResult> UpdateSettingValueAsync<T>(
        string key,
        T value,
        SettingsScope? scope = null,
        CancellationToken ct = default)
    {
        var element = AotJson.ElementFromObject(value);
        return UpdateSettingValueAsync(key, element, scope, ct);
    }

    public Task<SettingsWriteResult> UpdateSettingValueAsync(
        string key,
        JsonElement value,
        SettingsScope? scope = null,
        CancellationToken ct = default) =>
        MutateSettingsFileAsync(
            key,
            scope ?? settingsScope.Peek(),
            remove: false,
            value: value.Clone(),
            ct: ct);

    public Task<SettingsWriteResult> ResetSettingToDefaultAsync(
        string key,
        SettingsScope? scope = null,
        CancellationToken ct = default) =>
        MutateSettingsFileAsync(
            key,
            scope ?? settingsScope.Peek(),
            remove: true,
            value: null,
            ct: ct);

    public async Task<WorkspaceFileOperationResult> OpenSettingsJsonAsync(
        SettingsScope scope,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        if (!TryResolveSettingsFilePath(scope, out var targetPath, out var reason))
        {
            SetSettingsFeedbackSafe(reason!, isError: true);
            return WorkspaceFileOperationResult.Failed(null, reason!, "no_workspace");
        }

        if (!EnsureJsonTemplateFileExists(targetPath!, "{}\n", out var ioError))
        {
            SetSettingsFeedbackSafe(ioError!, isError: true);
            return WorkspaceFileOperationResult.Failed(targetPath, ioError!, "io_error");
        }

        await OpenFileInWorkbenchAsync(targetPath!, ct).ConfigureAwait(false);
        SetSettingsFeedbackSafe(null, isError: false);
        return WorkspaceFileOperationResult.Ok(targetPath!, isDirectory: false);
    }

    public async Task<WorkspaceFileOperationResult> OpenKeybindingsJsonAsync(CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        var targetPath = UserKeybindingsFilePath;
        if (!EnsureJsonTemplateFileExists(targetPath, "[]\n", out var ioError))
        {
            SetSettingsFeedbackSafe(ioError!, isError: true);
            return WorkspaceFileOperationResult.Failed(targetPath, ioError!, "io_error");
        }

        await OpenFileInWorkbenchAsync(targetPath, ct).ConfigureAwait(false);
        SetSettingsFeedbackSafe(null, isError: false);
        return WorkspaceFileOperationResult.Ok(targetPath, isDirectory: false);
    }

    // ---- Internal SettingsView UI Helpers ----

    internal SettingsScope ResolveEffectiveSettingsScope(SettingsScope requested) =>
        requested == SettingsScope.Workspace && !HasWorkspaceSettingsScope
            ? SettingsScope.User
            : requested;

    internal IReadOnlyList<SettingsTocNode> BuildSettingsTocTree()
    {
        var extOwners = CollectExtensionSettingOwnerIds(ConfigurationSnapshot);
        var extChildren = new SettingsTocNode[extOwners.Count];
        for (int i = 0; i < extOwners.Count; i++)
        {
            var ownerId = extOwners[i];
            extChildren[i] = new SettingsTocNode(
                Id: $"extensions.{ownerId}",
                Label: ownerId,
                Children: [],
                IsExtensionNode: true,
                ExtensionOwnerId: ownerId);
        }

        return
        [
            new SettingsTocNode("commonlyUsed", L("settings.category.commonlyUsed"), []),
            new SettingsTocNode("editor", L("settings.category.editor"),
            [
                new SettingsTocNode("editor.cursor", L("settings.category.editor.cursor"), []),
                new SettingsTocNode("editor.find", L("settings.category.editor.find"), []),
                new SettingsTocNode("editor.font", L("settings.category.editor.font"), []),
                new SettingsTocNode("editor.formatting", L("settings.category.editor.formatting"), []),
                new SettingsTocNode("editor.diffEditor", L("settings.category.editor.diffEditor"), []),
                new SettingsTocNode("editor.minimap", L("settings.category.editor.minimap"), []),
                new SettingsTocNode("editor.suggest", L("settings.category.editor.suggest"), []),
                new SettingsTocNode("editor.files", L("settings.category.editor.files"), []),
            ]),
            new SettingsTocNode("workbench", L("settings.category.workbench"),
            [
                new SettingsTocNode("workbench.appearance", L("settings.category.workbench.appearance"), []),
                new SettingsTocNode("workbench.breadcrumbs", L("settings.category.workbench.breadcrumbs"), []),
                new SettingsTocNode("workbench.settings", L("settings.category.workbench.settings"), []),
            ]),
            new SettingsTocNode("window", L("settings.category.window"), []),
            new SettingsTocNode("features", L("settings.category.features"),
            [
                new SettingsTocNode("features.terminal", L("settings.category.features.terminal"), []),
                new SettingsTocNode("features.debug", L("settings.category.features.debug"), []),
                new SettingsTocNode("features.search", L("settings.category.features.search"), []),
                new SettingsTocNode("features.git", L("settings.category.features.git"), []),
                new SettingsTocNode("features.problems", L("settings.category.features.problems"), []),
            ]),
            new SettingsTocNode("application", L("settings.category.application"), []),
            new SettingsTocNode("security", L("settings.category.security"), []),
            new SettingsTocNode("extensions", L("settings.category.extensions"), extChildren),
        ];
    }

    internal string ResolveSettingsCategoryDisplayTitle(string categoryId, IReadOnlyList<SettingsTocNode> toc)
    {
        for (int i = 0; i < toc.Count; i++)
        {
            var node = toc[i];
            if (string.Equals(node.Id, categoryId, StringComparison.Ordinal))
                return node.Label;

            for (int j = 0; j < node.Children.Count; j++)
            {
                var child = node.Children[j];
                if (string.Equals(child.Id, categoryId, StringComparison.Ordinal))
                    return $"{node.Label} › {child.Label}";
            }
        }
        return L("settings.title");
    }

    internal IReadOnlyList<SettingsItemViewModel> BuildSettingsItemViewModels(
        SettingsScope scope,
        string rawQuery,
        string? categoryFilterId = null)
    {
        var snapshot = ConfigurationSnapshot;
        var wsRoot = TryResolveWorkspaceRootForSettings();
        var resourceUri = wsRoot is not null ? new Uri(wsRoot) : null;
        bool isMultiRoot = Volatile.Read(ref activeWorkspaceTarget)
            is MultiRootWorkspaceFileConfigurationTarget or MultiRootFoldersConfigurationTarget;

        var trimmed = rawQuery.Trim();
        bool modifiedOnly = false;
        string? extFilter = null;
        string? idFilter = null;
        string? featureFilter = null;
        var plainTokens = new List<string>();

        if (trimmed.Length > 0)
        {
            foreach (var rawToken in trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(rawToken, "@modified", StringComparison.OrdinalIgnoreCase))
                {
                    modifiedOnly = true;
                }
                else if (rawToken.StartsWith("@ext:", StringComparison.OrdinalIgnoreCase))
                {
                    extFilter = rawToken["@ext:".Length..].Trim();
                }
                else if (string.Equals(rawToken, "@ext", StringComparison.OrdinalIgnoreCase))
                {
                    extFilter = string.Empty;
                }
                else if (rawToken.StartsWith("@id:", StringComparison.OrdinalIgnoreCase))
                {
                    idFilter = rawToken["@id:".Length..].Trim();
                }
                else if (rawToken.StartsWith("@feature:", StringComparison.OrdinalIgnoreCase))
                {
                    featureFilter = rawToken["@feature:".Length..].Trim();
                }
                else
                {
                    plainTokens.Add(rawToken);
                }
            }
        }

        bool hasSearchQuery = trimmed.Length > 0;
        var allDescriptors = GetSettingsDescriptorEntries(snapshot.Schema, snapshot);
        var list = new List<SettingsItemViewModel>(allDescriptors.Length);

        for (int i = 0; i < allDescriptors.Length; i++)
        {
            var entry = allDescriptors[i];
            var desc = entry.Descriptor;

            if (!hasSearchQuery && !string.IsNullOrWhiteSpace(categoryFilterId) &&
                !MatchesCategoryFilter(desc, categoryFilterId!))
            {
                continue;
            }

            if (extFilter is not null && !MatchesExtensionFilter(desc, extFilter))
                continue;

            if (idFilter is not null && !MatchesIdFilter(desc, idFilter))
                continue;

            if (featureFilter is not null && !MatchesFeatureFilter(desc, featureFilter))
                continue;

            if (plainTokens.Count > 0 && !MatchesSearchTokens(desc, plainTokens, entry.EnglishDescription))
                continue;

            var inspection = snapshot.Inspect(desc.Key, resourceUri, languageId: null);
            var defaultValue = inspection.DefaultValue ?? desc.FallbackDefaultValue;

            JsonElement? scopeValue = scope == SettingsScope.User
                ? inspection.UserValue
                : (isMultiRoot
                    ? (inspection.WorkspaceFolderValue ?? inspection.WorkspaceValue)
                    : inspection.WorkspaceValue);

            JsonElement? displayedValue = scope == SettingsScope.User
                ? (scopeValue ?? defaultValue)
                : (scopeValue ?? inspection.WorkspaceValue ?? inspection.UserValue ?? defaultValue);

            bool hasScopeOverride = scopeValue is not null;
            bool differsFromDefault = !JsonElementsEqual(displayedValue, defaultValue);
            bool isModified = scope == SettingsScope.User
                ? hasScopeOverride && !JsonElementsEqual(scopeValue, defaultValue)
                : hasScopeOverride;
            bool inheritedFromUser = scope == SettingsScope.Workspace &&
                !hasScopeOverride &&
                inspection.UserValue is not null &&
                !JsonElementsEqual(inspection.UserValue, defaultValue);

            if (modifiedOnly && !isModified && !hasScopeOverride && !differsFromDefault)
                continue;

            bool allowsWorkspace = inspection.Definition?.AllowsWorkspaceOverride ?? desc.AllowsWorkspaceScope;
            bool disabledInCurrentScope = scope == SettingsScope.Workspace && !allowsWorkspace;

            list.Add(new SettingsItemViewModel(
                Descriptor: entry.Localized,
                EffectiveValue: displayedValue,
                ScopeValue: scopeValue,
                DefaultValue: defaultValue,
                HasScopeOverride: hasScopeOverride,
                IsModified: isModified,
                InheritedFromUserOverride: inheritedFromUser,
                IsTrustRestricted: inspection.IsRestrictedByUntrustedWorkspace,
                DisabledInCurrentScope: disabledInCurrentScope));
        }

        return list;
    }

    internal static bool MatchesWorkspaceTrustSearch(string rawQuery, string? categoryFilterId = null)
    {
        var trimmed = rawQuery.Trim();
        if (trimmed.Length == 0)
        {
            return string.IsNullOrWhiteSpace(categoryFilterId) ||
                string.Equals(categoryFilterId, "security", StringComparison.Ordinal);
        }

        var tokens = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (string.Equals(token, "@modified", StringComparison.OrdinalIgnoreCase))
                continue;
            if (token.StartsWith("@ext", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith("@feature:", StringComparison.OrdinalIgnoreCase))
                return false;
            if (token.StartsWith("@id:", StringComparison.OrdinalIgnoreCase))
            {
                var idVal = token["@id:".Length..].Trim();
                if (!"security.workspace.trust".Contains(idVal, StringComparison.OrdinalIgnoreCase))
                    return false;
                continue;
            }

            bool matched =
                "工作区信任".Contains(token, StringComparison.OrdinalIgnoreCase) ||
                "受限模式".Contains(token, StringComparison.OrdinalIgnoreCase) ||
                "security.workspace.trust".Contains(token, StringComparison.OrdinalIgnoreCase) ||
                "trust".Contains(token, StringComparison.OrdinalIgnoreCase) ||
                "安全".Contains(token, StringComparison.OrdinalIgnoreCase);

            if (!matched)
                return false;
        }

        return true;
    }

    internal void TriggerUpdateSettingFromUi(string key, JsonElement value, SettingsScope scope)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "settings.ui_write",
            async ct => await UpdateSettingValueAsync(key, value, scope, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    internal void TriggerResetSettingFromUi(string key, SettingsScope scope)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "settings.ui_reset",
            async ct => await ResetSettingToDefaultAsync(key, scope, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    internal void TriggerReloadSettingsFromUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "settings.ui_reload",
            async ct =>
            {
                await ReloadConfigurationAsync(ct).ConfigureAwait(false);
                BumpSettingsUiRevision();
            },
            epoch: WindowEpoch);
    }

    internal void TriggerSetWorkspaceTrustedFromUi(bool trusted)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        if (!HasWorkspaceSettingsScope)
            return;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "settings.ui_trust",
            async ct =>
            {
                await SetWorkspaceTrustedAsync(trusted, ct).ConfigureAwait(false);
                BumpSettingsUiRevision();
                SetSettingsFeedbackSafe(
                    trusted ? L("settings.workspaceTrusted") : L("settings.workspaceRestricted"),
                    isError: false);
            },
            epoch: WindowEpoch);
    }

    internal void DismissSettingsFeedbackOnUi()
    {
        UpdateOnUiOrInline(() => settingsFeedback.Value = null);
    }

    // ---- Safe settings.json Read / Validate / Atomic Write + Hot Reload ----

    private async Task<SettingsWriteResult> MutateSettingsFileAsync(
        string key,
        SettingsScope scope,
        bool remove,
        JsonElement? value,
        CancellationToken ct)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!IsValidSettingKeyFormat(key))
        {
            var err = L("settings.invalidKey", key);
            SetSettingsFeedbackSafe(err, isError: true);
            return SettingsWriteResult.Failed(scope, null, key, err, filePreserved: true);
        }

        if (!TryResolveSettingsFilePath(scope, out var filePath, out var scopeError))
        {
            SetSettingsFeedbackSafe(scopeError!, isError: true);
            return SettingsWriteResult.Failed(scope, null, key, scopeError!, filePreserved: true);
        }

        if (!remove)
        {
            if (value is not { } val)
            {
                var err = L("settings.emptyValue");
                SetSettingsFeedbackSafe(err, isError: true);
                return SettingsWriteResult.Failed(scope, filePath, key, err, filePreserved: true);
            }

            if (Configuration.SchemaRegistry.FindDefinition(key) is { } def)
            {
                if (scope == SettingsScope.Workspace && !def.AllowsWorkspaceOverride)
                {
                    var err = L("settings.userScopeRequired", key);
                    SetSettingsFeedbackSafe(err, isError: true);
                    return SettingsWriteResult.Failed(scope, filePath, key, err, filePreserved: true);
                }

                if (!def.TryValidate(val, out var failCode))
                {
                    var err = L("settings.invalidValue", key, failCode);
                    SetSettingsFeedbackSafe(err, isError: true);
                    return SettingsWriteResult.Failed(scope, filePath, key, err, filePreserved: true);
                }
            }
        }

        await settingsFileWriteGate.WaitAsync(ct).ConfigureAwait(false);
        SetSettingsWritingSafe(true);
        try
        {
            JsonObject rootObject;
            bool fileExisted = File.Exists(filePath!);

            if (!fileExisted)
            {
                if (remove)
                {
                    await ReloadConfigurationAsync(ct).ConfigureAwait(false);
                    BumpSettingsUiRevision();
                    SetSettingsFeedbackSafe(null, isError: false);
                    return SettingsWriteResult.Ok(scope, filePath!, key);
                }

                rootObject = new JsonObject();
            }
            else
            {
                byte[] existingBytes;
                try
                {
                    existingBytes = await File.ReadAllBytesAsync(filePath!, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var err = L("settings.cannotRead", ex.Message);
                    SetSettingsFeedbackSafe(err, isError: true, openJsonScope: scope);
                    return SettingsWriteResult.Failed(scope, filePath, key, err, filePreserved: true);
                }

                var parsed = JsoncParser.ParseBytes(existingBytes);
                if (!parsed.Succeeded)
                {
                    var locationHint = parsed.Diagnostics.Count > 0
                        ? L("settings.syntaxLocation", parsed.Diagnostics[0].Line, parsed.Diagnostics[0].Column, parsed.Diagnostics[0].Code)
                        : L("settings.invalidJson");
                    var err = L("settings.cannotSaveInvalidJson", locationHint);
                    SetSettingsFeedbackSafe(err, isError: true, openJsonScope: scope);
                    return SettingsWriteResult.Failed(scope, filePath, key, err, filePreserved: true);
                }

                if (parsed.IsEmpty)
                {
                    if (remove)
                    {
                        await ReloadConfigurationAsync(ct).ConfigureAwait(false);
                        BumpSettingsUiRevision();
                        SetSettingsFeedbackSafe(null, isError: false);
                        return SettingsWriteResult.Ok(scope, filePath!, key);
                    }

                    rootObject = new JsonObject();
                }
                else if (parsed.RootElement is not { ValueKind: JsonValueKind.Object } rootEl)
                {
                    var err = L("settings.invalidJsonRoot");
                    SetSettingsFeedbackSafe(err, isError: true, openJsonScope: scope);
                    return SettingsWriteResult.Failed(scope, filePath, key, err, filePreserved: true);
                }
                else
                {
                    rootObject = BuildPreservedJsonObject(rootEl);
                }
            }

            bool shouldWrite;
            if (remove)
            {
                shouldWrite = rootObject.Remove(key);
            }
            else
            {
                rootObject[key] = JsonNode.Parse(value!.Value.GetRawText());
                shouldWrite = true;
            }

            if (shouldWrite)
            {
                try
                {
                    var serialized = rootObject.ToJsonString(IndentedSettingsJsonOptions) + "\n";
                    await WriteUtf8NoBomAtomicallyAsync(filePath!, serialized, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var err = L("settings.cannotWrite", ex.Message);
                    SetSettingsFeedbackSafe(err, isError: true, openJsonScope: scope);
                    return SettingsWriteResult.Failed(scope, filePath, key, err, filePreserved: true);
                }
            }

            if (WindowScope.IsActive && !IsTeardownStarted)
                await ReloadConfigurationAsync(ct).ConfigureAwait(false);

            BumpSettingsUiRevision();
            SetSettingsFeedbackSafe(null, isError: false);
            return SettingsWriteResult.Ok(scope, filePath!, key);
        }
        finally
        {
            SetSettingsWritingSafe(false);
            settingsFileWriteGate.Release();
        }
    }

    private static JsonObject BuildPreservedJsonObject(JsonElement rootObject)
    {
        var result = new JsonObject();
        foreach (var prop in rootObject.EnumerateObject())
        {
            result[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        }
        return result;
    }

    private static async Task WriteUtf8NoBomAtomicallyAsync(
        string filePath,
        string content,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(
            directory ?? Environment.CurrentDirectory,
            $".{Path.GetFileName(fullPath)}.tmp.{Guid.NewGuid():N}");

        var bytes = Utf8NoBom.GetBytes(content);
        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                options: FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }
    }

    private bool EnsureJsonTemplateFileExists(string filePath, string templateContent, out string? errorMessage)
    {
        errorMessage = null;
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            if (File.Exists(fullPath))
                return true;

            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            try
            {
                using var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                var bytes = Utf8NoBom.GetBytes(templateContent);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
            }
            catch (IOException) when (File.Exists(fullPath))
            {
                // Another writer created the file concurrently; preserve it untouched.
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            errorMessage = L("misc.configFileCreateFailed", Path.GetFileName(filePath), ex.Message);
            return false;
        }
    }

    // ---- Explorer Safe Workspace File Operations (Strict Workspace Boundary) ----

    public Task<WorkspaceFileOperationResult> CreateWorkspaceFileAsync(
        string relativeOrAbsolutePath,
        bool openAfterCreate = true,
        CancellationToken ct = default) =>
        CreateWorkspaceFileCoreAsync(relativeOrAbsolutePath, baseDirectoryOverride: null, openAfterCreate, ct);

    private async Task<WorkspaceFileOperationResult> CreateWorkspaceFileCoreAsync(
        string relativeOrAbsolutePath,
        string? baseDirectoryOverride,
        bool openAfterCreate,
        CancellationToken ct)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                relativeOrAbsolutePath,
                baseDirectoryOverride: baseDirectoryOverride,
                allowTrailingDirectorySeparator: false,
                out var wsRoot,
                out var targetFull,
                out var failReason,
                out var failCode))
        {
            return WorkspaceFileOperationResult.Failed(relativeOrAbsolutePath, failReason!, failCode!, isDirectory: false);
        }

        await explorerFileOpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(targetFull!) || Directory.Exists(targetFull!))
            {
                return WorkspaceFileOperationResult.Failed(
                    targetFull,
                    L("explorer.pathAlreadyExists", Path.GetFileName(targetFull!)),
                    "already_exists",
                    isDirectory: false);
            }

            try
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var parentDir = Path.GetDirectoryName(targetFull!);
                    if (!string.IsNullOrWhiteSpace(parentDir))
                    {
                        EnsureDirectoryInsideWorkspace(parentDir, wsRoot!);
                        Directory.CreateDirectory(parentDir);
                    }

                    // Re-verify real path after parent directories exist (blocks symlink races).
                    EnsurePathStrictlyInsideWorkspace(targetFull!, wsRoot!);

                    using var fs = new FileStream(targetFull!, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    fs.Flush();
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException) when (File.Exists(targetFull!) || Directory.Exists(targetFull!))
            {
                return WorkspaceFileOperationResult.Failed(
                    targetFull,
                    L("explorer.pathAlreadyExists", Path.GetFileName(targetFull!)),
                    "already_exists",
                    isDirectory: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return WorkspaceFileOperationResult.Failed(
                    targetFull,
                    L("explorer.createFileFailed", ex.Message),
                    "io_error",
                    isDirectory: false);
            }

            await RefreshExplorerTreeAfterMutationAsync(
                wsRoot!,
                pathsToExpand: [Path.GetDirectoryName(targetFull!)!],
                ct: ct).ConfigureAwait(false);

            if (openAfterCreate)
                await OpenFileInWorkbenchAsync(targetFull!, ct).ConfigureAwait(false);

            return WorkspaceFileOperationResult.Ok(targetFull!, isDirectory: false);
        }
        finally
        {
            explorerFileOpGate.Release();
        }
    }

    public Task<WorkspaceFileOperationResult> CreateWorkspaceFolderAsync(
        string relativeOrAbsolutePath,
        CancellationToken ct = default) =>
        CreateWorkspaceFolderCoreAsync(relativeOrAbsolutePath, baseDirectoryOverride: null, ct);

    private async Task<WorkspaceFileOperationResult> CreateWorkspaceFolderCoreAsync(
        string relativeOrAbsolutePath,
        string? baseDirectoryOverride,
        CancellationToken ct)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                relativeOrAbsolutePath,
                baseDirectoryOverride: baseDirectoryOverride,
                allowTrailingDirectorySeparator: true,
                out var wsRoot,
                out var targetFull,
                out var failReason,
                out var failCode))
        {
            return WorkspaceFileOperationResult.Failed(relativeOrAbsolutePath, failReason!, failCode!, isDirectory: true);
        }

        await explorerFileOpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(targetFull!) || Directory.Exists(targetFull!))
            {
                return WorkspaceFileOperationResult.Failed(
                    targetFull,
                    L("explorer.folderAlreadyExists", Path.GetFileName(targetFull!)),
                    "already_exists",
                    isDirectory: true);
            }

            try
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var parentDir = Path.GetDirectoryName(targetFull!);
                    if (!string.IsNullOrWhiteSpace(parentDir))
                    {
                        EnsureDirectoryInsideWorkspace(parentDir, wsRoot!);
                        Directory.CreateDirectory(parentDir);
                    }

                    EnsurePathStrictlyInsideWorkspace(targetFull!, wsRoot!);
                    Directory.CreateDirectory(targetFull!);
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return WorkspaceFileOperationResult.Failed(
                    targetFull,
                    L("explorer.createFolderFailed", ex.Message),
                    "io_error",
                    isDirectory: true);
            }

            await RefreshExplorerTreeAfterMutationAsync(
                wsRoot!,
                pathsToExpand: [Path.GetDirectoryName(targetFull!)!],
                ct: ct).ConfigureAwait(false);

            return WorkspaceFileOperationResult.Ok(targetFull!, isDirectory: true);
        }
        finally
        {
            explorerFileOpGate.Release();
        }
    }

    public async Task<WorkspaceFileOperationResult> RenameWorkspaceEntryAsync(
        string sourcePath,
        string newNameOrRelativePath,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                sourcePath,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: true,
                out var wsRoot,
                out var sourceFull,
                out var srcReason,
                out var srcCode))
        {
            return WorkspaceFileOperationResult.Failed(sourcePath, srcReason!, srcCode!, previousPath: sourcePath);
        }

        bool isFile = File.Exists(sourceFull!);
        bool isDirectory = !isFile && Directory.Exists(sourceFull!);
        if (!isFile && !isDirectory)
        {
            return WorkspaceFileOperationResult.Failed(
                sourceFull,
                L("explorer.renameSourceMissing", Path.GetFileName(sourceFull!)),
                "not_found",
                previousPath: sourceFull);
        }

        var trimmedDest = newNameOrRelativePath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedDest))
        {
            return WorkspaceFileOperationResult.Failed(
                sourceFull,
                L("explorer.renameEmpty"),
                "invalid_name",
                previousPath: sourceFull,
                isDirectory: isDirectory);
        }

        if (trimmedDest is "." or "..")
        {
            return WorkspaceFileOperationResult.Failed(
                sourceFull,
                L("explorer.renameInvalid"),
                "invalid_name",
                previousPath: sourceFull,
                isDirectory: isDirectory);
        }

        bool isSimpleName = !Path.IsPathRooted(trimmedDest) &&
            trimmedDest.IndexOfAny(['/', '\\']) < 0;
        var destBaseDir = isSimpleName ? Path.GetDirectoryName(sourceFull!) : wsRoot;

        if (!TryResolveWorkspaceTargetPath(
                trimmedDest,
                baseDirectoryOverride: destBaseDir,
                allowTrailingDirectorySeparator: isDirectory,
                out _,
                out var destFull,
                out var destReason,
                out var destCode))
        {
            return WorkspaceFileOperationResult.Failed(
                newNameOrRelativePath,
                destReason!,
                destCode!,
                previousPath: sourceFull,
                isDirectory: isDirectory);
        }

        if (string.Equals(sourceFull!, destFull!, StringComparison.Ordinal))
        {
            return WorkspaceFileOperationResult.Failed(
                destFull,
                L("explorer.renameUnchanged"),
                "same_path",
                previousPath: sourceFull,
                isDirectory: isDirectory);
        }

        var sourceReal = LanguageServerConfigParser.NormalizePathWithRealTarget(sourceFull!);
        var destReal = LanguageServerConfigParser.NormalizePathWithRealTarget(destFull!);
        bool isCaseOnlyRename = !OperatingSystem.IsLinux() &&
            string.Equals(sourceFull!, destFull!, StringComparison.OrdinalIgnoreCase);

        if (isDirectory && !isCaseOnlyRename &&
            LanguageServerConfigParser.IsPathEqualOrUnderDirectory(destReal, sourceReal))
        {
            return WorkspaceFileOperationResult.Failed(
                destFull,
                L("explorer.renameIntoDescendant"),
                "invalid_target",
                previousPath: sourceFull,
                isDirectory: true);
        }

        await explorerFileOpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!isCaseOnlyRename && (File.Exists(destFull!) || Directory.Exists(destFull!)))
            {
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    L("explorer.renameCollision", Path.GetFileName(destFull!)),
                    "already_exists",
                    previousPath: sourceFull,
                    isDirectory: isDirectory);
            }

            // Inspect affected open sessions on UI thread: reject if any are dirty or have pending saves.
            var reopenPlans = new List<ReopenTabPlan>();
            var inspection = await PrepareAffectedOpenSessionsForMutationAsync(
                sourceFull!,
                isDirectory,
                destinationRootForRename: destFull!,
                reopenPlans,
                ct).ConfigureAwait(false);

            if (!inspection.Allowed)
            {
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    inspection.FailureMessage!,
                    inspection.FailureCode!,
                    previousPath: sourceFull,
                    isDirectory: isDirectory);
            }

            try
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var destParent = Path.GetDirectoryName(destFull!);
                    if (!string.IsNullOrWhiteSpace(destParent))
                    {
                        EnsureDirectoryInsideWorkspace(destParent, wsRoot!);
                        Directory.CreateDirectory(destParent);
                    }

                    EnsurePathStrictlyInsideWorkspace(destFull!, wsRoot!);

                    if (isCaseOnlyRename)
                    {
                        var tempSibling = Path.Combine(
                            Path.GetDirectoryName(sourceFull!)!,
                            $".awacode-rename-{Guid.NewGuid():N}");
                        if (isDirectory)
                        {
                            Directory.Move(sourceFull!, tempSibling);
                            Directory.Move(tempSibling, destFull!);
                        }
                        else
                        {
                            File.Move(sourceFull!, tempSibling);
                            File.Move(tempSibling, destFull!);
                        }
                    }
                    else
                    {
                        if (isDirectory)
                            Directory.Move(sourceFull!, destFull!);
                        else
                            File.Move(sourceFull!, destFull!);
                    }
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Best-effort restore clean tabs that were closed before the failed move.
                await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: false, ct).ConfigureAwait(false);
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    L("explorer.renameFailedWithReason", ex.Message),
                    "io_error",
                    previousPath: sourceFull,
                    isDirectory: isDirectory);
            }

            // Smoothly re-open clean tabs at their new paths preserving group, view state, and active selection.
            await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: true, ct).ConfigureAwait(false);
            SyncExplorerSelectionAfterPathMutation(sourceFull!, destFull!, isDirectory);

            await RefreshExplorerTreeAfterMutationAsync(
                wsRoot!,
                pathsToExpand: [Path.GetDirectoryName(destFull!)!],
                renamedDir: isDirectory ? (sourceFull!, destFull!) : null,
                ct: ct).ConfigureAwait(false);

            return WorkspaceFileOperationResult.Ok(destFull!, isDirectory: isDirectory, previousPath: sourceFull);
        }
        finally
        {
            explorerFileOpGate.Release();
        }
    }

    public async Task<WorkspaceFileOperationResult> DeleteWorkspaceEntryAsync(
        string targetPath,
        bool recursive = false,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                targetPath,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: true,
                out var wsRoot,
                out var targetFull,
                out var failReason,
                out var failCode,
                rejectRootAsProtected: true))
        {
            return WorkspaceFileOperationResult.Failed(targetPath, failReason!, failCode!);
        }

        // Extra defense-in-depth check against every known workspace root.
        var targetReal = LanguageServerConfigParser.NormalizePathWithRealTarget(targetFull!);
        if (IsProtectedWorkspaceRoot(targetReal))
        {
            return WorkspaceFileOperationResult.Failed(
                targetFull,
                L("explorer.rootDeleteForbidden"),
                "workspace_root_protected",
                isDirectory: true);
        }

        bool isFile = File.Exists(targetFull!);
        bool isDirectory = !isFile && Directory.Exists(targetFull!);
        if (!isFile && !isDirectory)
        {
            return WorkspaceFileOperationResult.Failed(
                targetFull,
                L("explorer.deleteMissing", Path.GetFileName(targetFull!)),
                "not_found");
        }

        await explorerFileOpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (isDirectory && !recursive)
            {
                bool hasChildren = await Task.Run(
                    () => Directory.EnumerateFileSystemEntries(targetFull!).Any(),
                    ct).ConfigureAwait(false);
                if (hasChildren)
                {
                    return WorkspaceFileOperationResult.Failed(
                        targetFull,
                        L("explorer.deleteNonEmpty", Path.GetFileName(targetFull!)),
                        "directory_not_empty",
                        isDirectory: true);
                }
            }

            // Refuse to delete any file (or directory containing a file) with unsaved dirty buffers.
            var inspection = await PrepareAffectedOpenSessionsForMutationAsync(
                targetFull!,
                isDirectory,
                destinationRootForRename: null,
                reopenPlans: null,
                ct).ConfigureAwait(false);

            if (!inspection.Allowed)
            {
                return WorkspaceFileOperationResult.Failed(
                    targetFull,
                    inspection.FailureMessage!,
                    inspection.FailureCode!,
                    isDirectory: isDirectory);
            }

            try
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    EnsurePathStrictlyInsideWorkspace(targetFull!, wsRoot!);
                    if (isDirectory)
                        Directory.Delete(targetFull!, recursive);
                    else
                        File.Delete(targetFull!);
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return WorkspaceFileOperationResult.Failed(
                    targetFull,
                    L("explorer.deleteFailed", ex.Message),
                    "io_error",
                    isDirectory: isDirectory);
            }

            SyncExplorerSelectionAfterPathMutation(targetFull!, null, isDirectory);

            await RefreshExplorerTreeAfterMutationAsync(
                wsRoot!,
                removedDirPath: isDirectory ? targetFull! : null,
                ct: ct).ConfigureAwait(false);

            return WorkspaceFileOperationResult.Ok(targetFull!, isDirectory: isDirectory);
        }
        finally
        {
            explorerFileOpGate.Release();
        }
    }

    // ---- Explorer Inline Create Input State Helpers ----

    public void SetInlineExplorerCreateText(string? text)
    {
        var session = explorerInlineCreate.Peek();
        if (session is null)
            return;

        UpdateOnUiOrInline(() =>
        {
            if (ReferenceEquals(explorerInlineCreate.Peek(), session))
            {
                session.Text.Value = text ?? string.Empty;
                session.InlineError.Value = null;
            }
        });
    }

    public void CancelInlineExplorerCreateOnUi()
    {
        UpdateOnUiOrInline(() => explorerInlineCreate.Value = null);
    }

    internal void TriggerCommitInlineExplorerCreateOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "explorer.inline_create",
            async ct => await CommitInlineExplorerCreateAsync(ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    public async Task<WorkspaceFileOperationResult> CommitInlineExplorerCreateAsync(CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        ExplorerInlineCreateSession? session = null;
        string inputText = string.Empty;

        var ready = await RunOnUiOrInlineAsync(() =>
        {
            var currentSession = explorerInlineCreate.Peek();
            if (currentSession is null || currentSession.IsSubmitting.Peek())
                return false;

            var candidate = currentSession.Text.Peek().Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                currentSession.InlineError.Value = currentSession.IsFolder
                    ? L("explorer.folderNameRequired")
                    : L("explorer.fileNameRequired");
                return false;
            }

            currentSession.InlineError.Value = null;
            currentSession.IsSubmitting.Value = true;
            session = currentSession;
            inputText = candidate;
            return true;
        }, ct).ConfigureAwait(false);

        if (!ready || session is null)
        {
            return WorkspaceFileOperationResult.Failed(
                null,
                L("explorer.noInlineCreate"),
                "invalid_state");
        }

        var result = session.IsFolder
            ? await CreateWorkspaceFolderCoreAsync(inputText, session.TargetDirectory, ct).ConfigureAwait(false)
            : await CreateWorkspaceFileCoreAsync(inputText, session.TargetDirectory, openAfterCreate: true, ct).ConfigureAwait(false);

        if (WindowScope.IsActive && !IsTeardownStarted)
        {
            await RunOnUiOrInlineAsync(() =>
            {
                if (!ReferenceEquals(explorerInlineCreate.Peek(), session))
                    return true;

                if (result.Succeeded)
                {
                    explorerInlineCreate.Value = null;
                    error.Value = null;
                }
                else
                {
                    session.IsSubmitting.Value = false;
                    session.InlineError.Value = result.ErrorMessage ?? L("explorer.createFailed");
                }
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    // ---- Explorer Inline Rename State Helpers (P13B) ----

    public void StartInlineExplorerRenameOnUi(string targetPath)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                targetPath,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: true,
                out var wsRoot,
                out var targetFull,
                out var failReason,
                out _,
                rejectRootAsProtected: true))
        {
            UpdateOnUiOrInline(() => error.Value = failReason);
            return;
        }

        bool isFile = File.Exists(targetFull!);
        bool isDirectory = !isFile && Directory.Exists(targetFull!);
        if (!isFile && !isDirectory)
        {
            UpdateOnUiOrInline(() => error.Value = L("explorer.deleteMissing", Path.GetFileName(targetFull!)));
            return;
        }

        var rebased = RebasePathOntoWorkspaceFolder(targetFull!, wsRoot!);
        var initialName = Path.GetFileName(rebased);
        var parentDir = Path.GetDirectoryName(rebased);

        UpdateOnUiOrInline(() =>
        {
            explorerInlineCreate.Value = null;
            ClearCustomActivityContainerOnUi();
            sidebar.Value = View.Files;
            if (!string.IsNullOrWhiteSpace(parentDir))
                ExpandWorkspaceDirectoryChainOnUi(parentDir, wsRoot!);
            explorerInlineRename.Value = new ExplorerInlineRenameSession(rebased, isDirectory, initialName);
        });
    }

    public void SetInlineExplorerRenameText(string? text)
    {
        var session = explorerInlineRename.Peek();
        if (session is null)
            return;

        var next = text ?? string.Empty;
        var validationError = ValidateInlineRenameInput(session, next);

        UpdateOnUiOrInline(() =>
        {
            if (ReferenceEquals(explorerInlineRename.Peek(), session))
            {
                session.Text.Value = next;
                session.InlineError.Value = validationError;
            }
        });
    }

    public void CancelInlineExplorerRenameOnUi()
    {
        UpdateOnUiOrInline(() => explorerInlineRename.Value = null);
    }

    internal void TriggerCommitInlineExplorerRenameOnUi()
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "explorer.inline_rename",
            async ct => await CommitInlineExplorerRenameAsync(ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    public async Task<WorkspaceFileOperationResult> CommitInlineExplorerRenameAsync(CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        ExplorerInlineRenameSession? session = null;
        string inputText = string.Empty;
        bool unchanged = false;

        var ready = await RunOnUiOrInlineAsync(() =>
        {
            var currentSession = explorerInlineRename.Peek();
            if (currentSession is null || currentSession.IsSubmitting.Peek())
                return false;

            var candidate = currentSession.Text.Peek().Trim();
            if (string.IsNullOrWhiteSpace(candidate))
            {
                currentSession.InlineError.Value = L("explorer.renameEmpty");
                return false;
            }

            if (string.Equals(candidate, currentSession.OriginalName, StringComparison.Ordinal))
            {
                session = currentSession;
                inputText = candidate;
                unchanged = true;
                explorerInlineRename.Value = null;
                return true;
            }

            var validationErr = ValidateInlineRenameInput(currentSession, candidate);
            if (!string.IsNullOrWhiteSpace(validationErr))
            {
                currentSession.InlineError.Value = validationErr;
                return false;
            }

            currentSession.InlineError.Value = null;
            currentSession.IsSubmitting.Value = true;
            session = currentSession;
            inputText = candidate;
            return true;
        }, ct).ConfigureAwait(false);

        if (!ready || session is null)
        {
            return WorkspaceFileOperationResult.Failed(
                explorerInlineRename.Peek()?.TargetPath,
                explorerInlineRename.Peek()?.InlineError.Peek() ?? L("explorer.noInlineRename"),
                "invalid_state");
        }

        if (unchanged)
        {
            return WorkspaceFileOperationResult.Ok(
                session.TargetPath,
                isDirectory: session.IsDirectory,
                previousPath: session.TargetPath);
        }

        var result = await RenameWorkspaceEntryAsync(session.TargetPath, inputText, ct).ConfigureAwait(false);

        if (WindowScope.IsActive && !IsTeardownStarted)
        {
            await RunOnUiOrInlineAsync(() =>
            {
                if (!ReferenceEquals(explorerInlineRename.Peek(), session))
                    return true;

                if (result.Succeeded)
                {
                    explorerInlineRename.Value = null;
                    error.Value = null;
                }
                else
                {
                    session.IsSubmitting.Value = false;
                    session.InlineError.Value = result.ErrorMessage ?? L("explorer.renameFailed");
                }
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    private string? ValidateInlineRenameInput(ExplorerInlineRenameSession session, string rawInput)
    {
        var trimmed = rawInput.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return L("explorer.renameEmpty");

        if (trimmed is "." or "..")
            return L("explorer.renameInvalid");

        if (string.Equals(trimmed, session.OriginalName, StringComparison.Ordinal))
            return null;

        bool isSimpleName = !Path.IsPathRooted(trimmed) && trimmed.IndexOfAny(['/', '\\']) < 0;
        var baseDir = isSimpleName
            ? Path.GetDirectoryName(session.TargetPath)
            : (TryFindOwningWorkspaceRoot(session.TargetPath, out var owningRoot) && owningRoot is not null
                ? owningRoot
                : TryResolveActiveWorkspaceRoot());

        if (!TryResolveWorkspaceTargetPath(
                trimmed,
                baseDirectoryOverride: baseDir,
                allowTrailingDirectorySeparator: session.IsDirectory,
                out _,
                out var destFull,
                out var failReason,
                out _))
        {
            return failReason;
        }

        bool isCaseOnly = !OperatingSystem.IsLinux() &&
            string.Equals(session.TargetPath, destFull!, StringComparison.OrdinalIgnoreCase);

        if (!isCaseOnly && (File.Exists(destFull!) || Directory.Exists(destFull!)))
            return L("explorer.nameTaken", Path.GetFileName(destFull!));

        return null;
    }

    // ---- Workspace-Bounded File Clipboard Cut / Copy / Paste (P13B) ----

    public void SetExplorerFileClipboardOnUi(string path, bool isCut)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                path,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: true,
                out var wsRoot,
                out var fullPath,
                out var failReason,
                out _,
                rejectRootAsProtected: true))
        {
            UpdateOnUiOrInline(() => error.Value = failReason);
            return;
        }

        if (!File.Exists(fullPath!) && !Directory.Exists(fullPath!))
        {
            UpdateOnUiOrInline(() => error.Value = L("explorer.sourceMissing", Path.GetFileName(fullPath!)));
            return;
        }

        var rebased = RebasePathOntoWorkspaceFolder(fullPath!, wsRoot!);
        UpdateOnUiOrInline(() =>
        {
            explorerFileClipboard.Value = new ExplorerFileClipboardEntry(rebased, isCut);
        });
    }

    public void ClearExplorerFileClipboardOnUi()
    {
        UpdateOnUiOrInline(() => explorerFileClipboard.Value = null);
    }

    internal void TriggerPasteExplorerFileClipboardOnUi(string targetDirectory)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "explorer.paste",
            async ct =>
            {
                var result = await PasteExplorerFileClipboardAsync(targetDirectory, ct).ConfigureAwait(false);
                if (!result.Succeeded && !string.IsNullOrWhiteSpace(result.ErrorMessage) && WindowScope.IsActive)
                {
                    UpdateOnUiOrInline(() =>
                    {
                        error.Value = result.ErrorMessage;
                        ShowNotificationOnUi(NotificationSeverity.Warning, result.ErrorMessage!, source: L("explorer.title"));
                    });
                }
            },
            epoch: WindowEpoch);
    }

    internal void TriggerDeleteWorkspaceEntryOnUi(string targetPath, bool isDirectory)
    {
        EnsureSettingsAndExplorerLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "explorer.delete",
            async ct =>
            {
                var result = await DeleteWorkspaceEntryAsync(targetPath, recursive: isDirectory, ct).ConfigureAwait(false);
                if (!result.Succeeded && !string.IsNullOrWhiteSpace(result.ErrorMessage) && WindowScope.IsActive)
                {
                    UpdateOnUiOrInline(() =>
                    {
                        error.Value = result.ErrorMessage;
                        ShowNotificationOnUi(NotificationSeverity.Warning, result.ErrorMessage!, source: L("explorer.title"));
                    });
                }
            },
            epoch: WindowEpoch);
    }

    public async Task<WorkspaceFileOperationResult> PasteExplorerFileClipboardAsync(
        string targetDirectory,
        CancellationToken ct = default)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        var clip = explorerFileClipboard.Peek();
        if (clip is null)
        {
            return WorkspaceFileOperationResult.Failed(
                targetDirectory,
                L("explorer.emptyClipboard"),
                "clipboard_empty");
        }

        var wsRoot = TryResolveActiveWorkspaceRoot();
        if (wsRoot is null)
        {
            return WorkspaceFileOperationResult.Failed(
                targetDirectory,
                L("explorer.noWorkspacePaste"),
                "no_workspace");
        }

        if (!TryResolveWorkspaceTargetPath(
                clip.FullPath,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: true,
                out var sourceRoot,
                out var sourceFull,
                out var srcReason,
                out var srcCode,
                rejectRootAsProtected: true))
        {
            return WorkspaceFileOperationResult.Failed(clip.FullPath, srcReason!, srcCode!, previousPath: clip.FullPath);
        }

        bool sourceIsFile = File.Exists(sourceFull!);
        bool sourceIsDir = !sourceIsFile && Directory.Exists(sourceFull!);
        if (!sourceIsFile && !sourceIsDir)
        {
            ClearExplorerFileClipboardOnUi();
            return WorkspaceFileOperationResult.Failed(
                sourceFull,
                L("explorer.clipboardSourceMissing", Path.GetFileName(sourceFull!)),
                "not_found",
                previousPath: sourceFull);
        }

        if (!TryResolveWorkspaceDirectoryInAnyRoot(targetDirectory, out var targetRoot, out var targetDirFull, out var targetReason, out var targetCode))
        {
            return WorkspaceFileOperationResult.Failed(
                targetDirectory,
                targetReason!,
                targetCode!,
                previousPath: sourceFull,
                isDirectory: sourceIsDir);
        }

        var effectiveSourceRoot = sourceRoot ?? wsRoot;
        var effectiveTargetRoot = targetRoot ?? wsRoot;

        var sourceReal = LanguageServerConfigParser.NormalizePathWithRealTarget(sourceFull!);
        var targetDirReal = LanguageServerConfigParser.NormalizePathWithRealTarget(targetDirFull!);
        var sourceParent = Path.GetDirectoryName(sourceFull!);
        var sourceParentReal = !string.IsNullOrWhiteSpace(sourceParent)
            ? LanguageServerConfigParser.NormalizePathWithRealTarget(sourceParent)
            : string.Empty;

        if (sourceIsDir && LanguageServerConfigParser.IsPathEqualOrUnderDirectory(targetDirReal, sourceReal))
        {
            return WorkspaceFileOperationResult.Failed(
                targetDirFull,
                L("explorer.pasteIntoDescendant"),
                "invalid_target",
                previousPath: sourceFull,
                isDirectory: true);
        }

        if (clip.IsCut && string.Equals(sourceParentReal, targetDirReal, SettingsPathComparison))
        {
            ClearExplorerFileClipboardOnUi();
            return WorkspaceFileOperationResult.Ok(sourceFull!, isDirectory: sourceIsDir, previousPath: sourceFull);
        }

        await explorerFileOpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sourceName = Path.GetFileName(sourceFull!);
            var destFull = ResolveUniquePasteDestinationPath(targetDirFull!, sourceName, sourceIsDir);
            var destReal = LanguageServerConfigParser.NormalizePathWithRealTarget(destFull);
            var rootReal = LanguageServerConfigParser.NormalizePathWithRealTarget(effectiveTargetRoot);

            if (string.Equals(destReal, rootReal, SettingsPathComparison) ||
                !LanguageServerConfigParser.IsPathEqualOrUnderDirectory(destReal, rootReal))
            {
                return WorkspaceFileOperationResult.Failed(
                    destFull,
                    L("explorer.pasteOutsideWorkspace"),
                    "outside_workspace",
                    previousPath: sourceFull,
                    isDirectory: sourceIsDir);
            }

            if (clip.IsCut)
            {
                var reopenPlans = new List<ReopenTabPlan>();
                var inspection = await PrepareAffectedOpenSessionsForMutationAsync(
                    sourceFull!,
                    sourceIsDir,
                    destinationRootForRename: destFull,
                    reopenPlans,
                    ct).ConfigureAwait(false);

                if (!inspection.Allowed)
                {
                    return WorkspaceFileOperationResult.Failed(
                        destFull,
                        inspection.FailureMessage!,
                        inspection.FailureCode!,
                        previousPath: sourceFull,
                        isDirectory: sourceIsDir);
                }

                try
                {
                    await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        EnsureDirectoryInsideWorkspace(targetDirFull!, effectiveTargetRoot);
                        EnsurePathStrictlyInsideWorkspace(destFull, effectiveTargetRoot);
                        if (sourceIsDir)
                            Directory.Move(sourceFull!, destFull);
                        else
                            File.Move(sourceFull!, destFull);
                    }, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: false, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: false, ct).ConfigureAwait(false);
                    return WorkspaceFileOperationResult.Failed(
                        destFull,
                        L("explorer.pasteMoveFailed", ex.Message),
                        "io_error",
                        previousPath: sourceFull,
                        isDirectory: sourceIsDir);
                }

                await RestoreTabsAfterRenameAsync(reopenPlans, useNewPath: true, ct).ConfigureAwait(false);
                UpdateOnUiOrInline(() =>
                {
                    if (ReferenceEquals(explorerFileClipboard.Peek(), clip))
                        explorerFileClipboard.Value = null;
                });
                SyncExplorerSelectionAfterPathMutation(sourceFull!, destFull, sourceIsDir);

                await RefreshExplorerTreeAfterMutationAsync(
                    effectiveTargetRoot,
                    pathsToExpand: [targetDirFull!],
                    renamedDir: sourceIsDir ? (sourceFull!, destFull) : null,
                    ct: ct).ConfigureAwait(false);

                return WorkspaceFileOperationResult.Ok(destFull, isDirectory: sourceIsDir, previousPath: sourceFull);
            }
            else
            {
                try
                {
                    await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        EnsureDirectoryInsideWorkspace(targetDirFull!, effectiveTargetRoot);
                        EnsurePathStrictlyInsideWorkspace(destFull, effectiveTargetRoot);
                        if (sourceIsDir)
                            CopyDirectorySafelyInsideWorkspace(sourceFull!, destFull, effectiveSourceRoot, effectiveTargetRoot, ct);
                        else
                            File.Copy(sourceFull!, destFull, overwrite: false);
                    }, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    return WorkspaceFileOperationResult.Failed(
                        destFull,
                        L("explorer.copyFailed", ex.Message),
                        "io_error",
                        previousPath: sourceFull,
                        isDirectory: sourceIsDir);
                }

                await RefreshExplorerTreeAfterMutationAsync(
                    effectiveTargetRoot,
                    pathsToExpand: [targetDirFull!],
                    ct: ct).ConfigureAwait(false);

                return WorkspaceFileOperationResult.Ok(destFull, isDirectory: sourceIsDir, previousPath: sourceFull);
            }
        }
        finally
        {
            explorerFileOpGate.Release();
        }
    }

    internal static string ResolveUniquePasteDestinationPath(string targetDirectory, string sourceName, bool isDirectory)
    {
        var initial = Path.Combine(targetDirectory, sourceName);
        if (!File.Exists(initial) && !Directory.Exists(initial))
            return initial;

        string stem;
        string extension;
        if (isDirectory)
        {
            stem = sourceName;
            extension = string.Empty;
        }
        else
        {
            var dotIdx = sourceName.LastIndexOf('.');
            if (dotIdx > 0)
            {
                stem = sourceName[..dotIdx];
                extension = sourceName[dotIdx..];
            }
            else
            {
                // Dotfiles such as ".gitignore" or extensionless files keep the full name as stem.
                stem = sourceName;
                extension = string.Empty;
            }
        }

        for (int index = 1; index <= 10000; index++)
        {
            var suffix = index == 1 ? " copy" : string.Create(CultureInfo.InvariantCulture, $" copy {index}");
            var candidate = Path.Combine(targetDirectory, stem + suffix + extension);
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }

        return Path.Combine(targetDirectory, $"{stem} copy {Guid.NewGuid():N}{extension}");
    }

    private void CopyDirectorySafelyInsideWorkspace(
        string sourceDir,
        string destDir,
        string sourceWorkspaceRoot,
        string destWorkspaceRoot,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsurePathStrictlyInsideWorkspace(sourceDir, sourceWorkspaceRoot);
        EnsurePathStrictlyInsideWorkspace(destDir, destWorkspaceRoot);
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                continue;

            EnsurePathStrictlyInsideWorkspace(file, sourceWorkspaceRoot);
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            EnsurePathStrictlyInsideWorkspace(destFile, destWorkspaceRoot);
            File.Copy(file, destFile, overwrite: false);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var attrs = File.GetAttributes(subDir);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                continue;

            var destSub = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectorySafelyInsideWorkspace(subDir, destSub, sourceWorkspaceRoot, destWorkspaceRoot, ct);
        }
    }

    // ---- Compare Selected Files in Native DiffEditor (P13B) ----

    public void SelectFileForCompareOnUi(string path)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        if (!TryResolveWorkspaceTargetPath(
                path,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: false,
                out var wsRoot,
                out var fullPath,
                out var failReason,
                out _,
                rejectRootAsProtected: true))
        {
            UpdateOnUiOrInline(() => error.Value = failReason);
            return;
        }

        if (!File.Exists(fullPath!))
        {
            UpdateOnUiOrInline(() => error.Value = L("explorer.compareSourceMissing", Path.GetFileName(fullPath!)));
            return;
        }

        var rebased = RebasePathOntoWorkspaceFolder(fullPath!, wsRoot!);
        UpdateOnUiOrInline(() =>
        {
            selectedFileForComparePath.Value = rebased;
        });
    }

    public void CompareFileWithSelectedOnUi(string otherPath)
    {
        EnsureSettingsAndExplorerLifecycleHooked();

        var selectedPath = selectedFileForComparePath.Peek();
        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            UpdateOnUiOrInline(() => error.Value = L("explorer.selectCompareFirst"));
            return;
        }

        if (!TryResolveWorkspaceTargetPath(
                selectedPath,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: false,
                out var wsRoot,
                out var leftFull,
                out var leftReason,
                out _,
                rejectRootAsProtected: true))
        {
            UpdateOnUiOrInline(() => error.Value = leftReason);
            return;
        }

        if (!TryResolveWorkspaceTargetPath(
                otherPath,
                baseDirectoryOverride: null,
                allowTrailingDirectorySeparator: false,
                out _,
                out var rightFull,
                out var rightReason,
                out _,
                rejectRootAsProtected: true))
        {
            UpdateOnUiOrInline(() => error.Value = rightReason);
            return;
        }

        if (!File.Exists(leftFull!) || !File.Exists(rightFull!))
        {
            UpdateOnUiOrInline(() => error.Value = L("explorer.compareFileMissing"));
            return;
        }

        var leftText = ReadFileTextForCompare(leftFull!, out bool leftBinary, out var leftErr);
        var rightText = ReadFileTextForCompare(rightFull!, out bool rightBinary, out var rightErr);

        var relLeft = Path.GetRelativePath(wsRoot!, leftFull!).Replace('\\', '/');
        var relRight = Path.GetRelativePath(wsRoot!, rightFull!).Replace('\\', '/');
        var leftName = Path.GetFileName(leftFull!);
        var rightName = Path.GetFileName(rightFull!);
        var warning = leftErr ?? rightErr;

        var snapshot = new GitDiffSnapshot(
            Kind: GitDiffKind.WorkingTree,
            RepositoryRoot: wsRoot!,
            RelativePath: $"{relLeft} ↔ {relRight}",
            FullPath: rightFull!,
            LanguageId: EditorTab.LanguageFor(rightFull!),
            Title: $"{leftName} ↔ {rightName}",
            LeftLabel: relLeft,
            RightLabel: relRight,
            LeftText: leftBinary ? string.Empty : leftText,
            RightText: rightBinary ? string.Empty : rightText,
            IsReadOnly: true,
            IsBinary: leftBinary || rightBinary,
            HasUnsavedBufferWarning: false,
            WarningMessage: warning);

        UpdateOnUiOrInline(() =>
        {
            if (settingsModalOpen.Peek())
                settingsModalOpen.Value = false;
            if (settingsEditorTabOpen.Peek())
                settingsEditorTabOpen.Value = false;
            comparison.Value = null;
            gitDiff.Value = snapshot;
        });
    }

    private string ReadFileTextForCompare(string fullPath, out bool isBinary, out string? errorMessage)
    {
        isBinary = false;
        errorMessage = null;

        try
        {
            var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(fullPath)));
            if (FindOpenSessionByUriCore(uri) is { IsDisposed: false } openSession)
                return openSession.Document.Text;
        }
        catch
        {
            // Fall through to disk read.
        }

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaxWorkingTreeDiffBytes)
            {
                isBinary = true;
                errorMessage = L("explorer.compareTooLarge", info.Name);
                return string.Empty;
            }

            var bytes = File.ReadAllBytes(fullPath);
            int checkLen = Math.Min(bytes.Length, 8192);
            for (int i = 0; i < checkLen; i++)
            {
                if (bytes[i] == 0)
                {
                    isBinary = true;
                    return string.Empty;
                }
            }

            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            errorMessage = L("explorer.readFailed", ex.Message);
            return string.Empty;
        }
    }

    // ---- Path Copy, OS File Manager Reveal, Integrated Terminal, Find in Folder & Reveal in Explorer (P13B) ----

    public void CopyPathToClipboardOnUi(string path, bool relative)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string fullPath;
        try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch { fullPath = path; }

        string textToCopy = fullPath;
        if (relative)
        {
            var wsRoot = TryFindOwningWorkspaceRoot(fullPath, out var owningRoot) && owningRoot is not null
                ? owningRoot
                : TryResolveActiveWorkspaceRoot();
            if (!string.IsNullOrWhiteSpace(wsRoot))
            {
                try
                {
                    var rel = Path.GetRelativePath(wsRoot, fullPath);
                    textToCopy = string.IsNullOrWhiteSpace(rel) ? "." : rel;
                }
                catch
                {
                    textToCopy = fullPath;
                }
            }
        }

        LastCopiedClipboardText = textToCopy;

        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(textToCopy);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }
    }

    /// <summary>
    /// Copies the active (or specified) editor's workspace-relative path (or full path when outside workspace)
    /// together with the current cursor line (<c>path/to/file.ext:10</c>) or multi-line selection range
    /// (<c>path/to/file.ext:10-25</c>) to the clipboard.
    /// </summary>
    internal EditorTab? ActiveEditorTabOnUi => current.Peek();

    internal string? CopyActiveEditorPathWithLineRangeOnUi(EditorTab? explicitTab = null)
    {
        var tab = explicitTab ?? current.Peek();
        if (tab is null || tab.Session.IsDisposed)
            return null;

        var rawPath = tab.Document.Path;
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;

        string displayPath = rawPath;
        if (!tab.Document.IsUntitled)
        {
            string fullPath;
            try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath)); }
            catch { fullPath = rawPath; }

            displayPath = fullPath;
            var wsRoot = TryFindOwningWorkspaceRoot(fullPath, out var owningRoot) && owningRoot is not null
                ? owningRoot
                : TryResolveActiveWorkspaceRoot();
            if (!string.IsNullOrWhiteSpace(wsRoot))
            {
                try
                {
                    var rel = Path.GetRelativePath(wsRoot, fullPath);
                    if (!string.IsNullOrWhiteSpace(rel) && !rel.StartsWith("..", StringComparison.Ordinal))
                        displayPath = rel.Replace('\\', '/');
                }
                catch
                {
                    displayPath = fullPath;
                }
            }
        }

        int startLine = 1;
        int endLine = 1;
        int endCol = 1;

        if (tab.View is { } liveEditor && liveEditor.GetSelection() is { } sel)
        {
            int sl = Math.Max(1, sel.StartLineNumber);
            int sc = Math.Max(1, sel.StartColumn);
            int el = Math.Max(1, sel.EndLineNumber);
            int ec = Math.Max(1, sel.EndColumn);
            if (el < sl || (el == sl && ec < sc))
            {
                (sl, el) = (el, sl);
                (sc, ec) = (ec, sc);
            }
            startLine = sl;
            endLine = el;
            endCol = ec;
        }
        else if (tab.View is { } livePosEditor && livePosEditor.GetPosition() is { } pos)
        {
            startLine = Math.Max(1, pos.LineNumber);
            endLine = startLine;
            endCol = Math.Max(1, pos.Column);
        }
        else if (tab.Selections is { Count: > 0 } cachedSels)
        {
            var s = cachedSels[0];
            int sl = Math.Max(1, s.SelectionStartLineNumber);
            int sc = Math.Max(1, s.SelectionStartColumn);
            int el = Math.Max(1, s.PositionLineNumber);
            int ec = Math.Max(1, s.PositionColumn);
            if (el < sl || (el == sl && ec < sc))
            {
                (sl, el) = (el, sl);
                (sc, ec) = (ec, sc);
            }
            startLine = sl;
            endLine = el;
            endCol = ec;
        }

        // Trailing newline selection ending at column 1 of the next line maps to the last included line.
        if (endLine > startLine && endCol <= 1)
            endLine--;

        var formatted = endLine > startLine
            ? string.Create(CultureInfo.InvariantCulture, $"{displayPath}:{startLine}-{endLine}")
            : string.Create(CultureInfo.InvariantCulture, $"{displayPath}:{startLine}");

        LastCopiedClipboardText = formatted;
        try
        {
            if (Root?.Input.Clipboard is { } clipboard)
                _ = clipboard.SetTextAsync(formatted);
        }
        catch
        {
            // Headless test hosts may not expose a native OS clipboard.
        }

        return formatted;
    }

    public void RevealInOsFileManagerOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string fullPath;
        try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex)
        {
            ShowNotificationOnUi(NotificationSeverity.Error, L("explorer.invalidPathWithReason", ex.Message), source: L("explorer.title"));
            return;
        }

        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            ShowNotificationOnUi(NotificationSeverity.Warning, L("explorer.pathMissing", fullPath), source: L("explorer.title"));
            return;
        }

        if (OsFileManagerRevealOverrideForTesting is { } testOverride)
        {
            testOverride(fullPath);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo { UseShellExecute = false };
            if (OperatingSystem.IsMacOS())
            {
                psi.FileName = "open";
                psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(fullPath);
            }
            else if (OperatingSystem.IsWindows())
            {
                psi.FileName = "explorer.exe";
                psi.ArgumentList.Add($"/select,{fullPath}");
            }
            else
            {
                var dir = Directory.Exists(fullPath) ? fullPath : (Path.GetDirectoryName(fullPath) ?? fullPath);
                psi.FileName = "xdg-open";
                psi.ArgumentList.Add(dir);
            }

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            ShowNotificationOnUi(NotificationSeverity.Error, L("explorer.revealFailed", ex.Message), source: L("explorer.title"));
        }
    }

    public void OpenDirectoryInIntegratedTerminalOnUi(string directoryPath)
    {
        var wsRoot = TryResolveActiveWorkspaceRoot();
        if (wsRoot is null)
        {
            UpdateOnUiOrInline(() => error.Value = L("explorer.noWorkspace"));
            return;
        }

        if (!TryResolveWorkspaceDirectoryInAnyRoot(directoryPath, out _, out var resolvedDir, out var failReason, out _))
        {
            UpdateOnUiOrInline(() => error.Value = failReason);
            return;
        }

        var targetDir = resolvedDir!;
        UpdateOnUiOrInline(() =>
        {
            OpenTerminalPanel();
            if (!WindowScope.IsActive || !uiDispatcher.IsAlive)
                return;

            Tasks.Track(
                UnixPtyTerminalSession.DiagnosticCategory,
                "explorer.open_in_terminal",
                OpenDirectoryTerminalCoreAsync(targetDir),
                WorkspaceEpoch);
        });
    }

    private async Task OpenDirectoryTerminalCoreAsync(string targetDir)
    {
        try
        {
            await CreateTerminalSessionAsync(
                new TerminalSessionOptions { WorkingDirectory = targetDir },
                WindowScope.LifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Diagnostics.RecordException(
                UnixPtyTerminalSession.DiagnosticCategory,
                "explorer.open_in_terminal.failed",
                ex,
                scopeId: WindowId.Value,
                epoch: WorkspaceEpoch);
            UpdateOnUiOrInline(() => error.Value = L("explorer.openTerminalFailed", ex.Message));
        }
    }

    public void FindInFolderOnUi(string directoryPath)
    {
        var wsRoot = TryResolveActiveWorkspaceRoot();
        if (wsRoot is null)
        {
            UpdateOnUiOrInline(() => error.Value = L("explorer.noWorkspace"));
            return;
        }

        if (!TryResolveWorkspaceDirectoryInAnyRoot(directoryPath, out var owningRoot, out var resolvedDir, out var failReason, out _))
        {
            UpdateOnUiOrInline(() => error.Value = failReason);
            return;
        }

        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(owningRoot!);
        var realDir = LanguageServerConfigParser.NormalizePathWithRealTarget(resolvedDir!);
        string includeGlob = string.Equals(realDir, realRoot, SettingsPathComparison)
            ? string.Empty
            : Path.GetRelativePath(realRoot, realDir).Replace('\\', '/');

        UpdateOnUiOrInline(() =>
        {
            ClearCustomActivityContainerOnUi();
            sidebar.Value = View.Search;
            workspaceSearchDetailsExpanded.Value = true;
            SetWorkspaceSearchOptions(includeGlob: includeGlob);
            FocusMountedSlotElementOnUi("search-query-input");
        });
    }

    public void RevealFileInExplorerOnUi(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        string fullPath;
        try { fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(filePath)); }
        catch { return; }

        var wsRoot = TryFindOwningWorkspaceRoot(fullPath, out var owningRoot) && owningRoot is not null
            ? owningRoot
            : TryResolveActiveWorkspaceRoot();
        if (wsRoot is null)
            return;

        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(wsRoot);
        var realTarget = LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath);
        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realTarget, realRoot))
            return;

        var rebased = RebasePathOntoWorkspaceFolder(fullPath, wsRoot);
        var dirToExpand = Path.GetDirectoryName(rebased) ?? wsRoot;

        UpdateOnUiOrInline(() =>
        {
            ClearCustomActivityContainerOnUi();
            sidebar.Value = View.Files;
            ExpandWorkspaceDirectoryChainOnUi(dirToExpand, wsRoot);
        });
    }

    // ---- Editor Tab Context Menu & Side-Open Actions (P13B) ----

    internal void OpenFileFromExplorerMenuOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        UpdateOnUiOrInline(() =>
        {
            if (gitDiff.Peek() is not null)
                CloseGitDiff();
            Open(path);
        });
    }

    internal void OpenFileToSideOnUi(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        var fullPath = Path.GetFullPath(path);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fullPath));

        UpdateOnUiOrInline(() =>
        {
            if (gitDiff.Peek() is not null)
                CloseGitDiff();

            if (FindOpenSessionByUriCore(uri) is { IsDisposed: false } existing)
            {
                var targetGroup = ResolveTargetGroup(ExtensionViewColumn.Beside);
                ShowSessionInGroupCore(existing, targetGroup, preserveFocus: false);
                return;
            }

            Tasks.Run(
                DiagnosticCategories.Workspace,
                "explorer.open_to_side",
                async ct => await ShowDocumentFromExtensionCoreAsync(
                    uri,
                    viewColumn: ExtensionViewColumn.Beside,
                    preserveFocus: false,
                    selection: null,
                    cancellation: ct).ConfigureAwait(false),
                epoch: WindowEpoch);
        });
    }

    internal void CloseOtherTabsOnUi(EditorTab keepTab)
    {
        ArgumentNullException.ThrowIfNull(keepTab);
        UpdateOnUiOrInline(() =>
        {
            var allTabs = tabs.Peek();
            List<EditorTab> siblings = [with(capacity: allTabs.Length)];
            for (int i = 0; i < allTabs.Length; i++)
            {
                var candidate = allTabs[i];
                if (ReferenceEquals(candidate.Group, keepTab.Group) &&
                    !ReferenceEquals(candidate, keepTab) &&
                    !IsTabPinnedOnUi(candidate))
                {
                    siblings.Add(candidate);
                }
            }
            for (int i = 0; i < siblings.Count; i++)
            {
                var status = CloseTabCore(siblings[i], discard: false);
                if (status is DocumentReleaseStatus.Dirty or DocumentReleaseStatus.SaveInProgress)
                    break;
            }

            if (tabs.Peek().Contains(keepTab))
                Activate(keepTab);
        });
    }

    internal void CloseTabsToRightOnUi(EditorTab anchorTab)
    {
        ArgumentNullException.ThrowIfNull(anchorTab);
        UpdateOnUiOrInline(() =>
        {
            var allTabs = tabs.Peek();
            List<EditorTab> groupTabs = [with(capacity: allTabs.Length)];
            int anchorIndex = -1;
            for (int i = 0; i < allTabs.Length; i++)
            {
                if (ReferenceEquals(allTabs[i].Group, anchorTab.Group))
                {
                    if (ReferenceEquals(allTabs[i], anchorTab))
                        anchorIndex = groupTabs.Count;
                    groupTabs.Add(allTabs[i]);
                }
            }
            if (anchorIndex < 0 || anchorIndex + 1 >= groupTabs.Count)
                return;

            for (int i = anchorIndex + 1; i < groupTabs.Count; i++)
            {
                if (IsTabPinnedOnUi(groupTabs[i]))
                    continue;
                var status = CloseTabCore(groupTabs[i], discard: false);
                if (status is DocumentReleaseStatus.Dirty or DocumentReleaseStatus.SaveInProgress)
                    break;
            }
        });
    }

    internal void CloseSavedTabsInGroupOnUi(EditorGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        UpdateOnUiOrInline(() =>
        {
            var allTabs = tabs.Peek();
            List<EditorTab> savedTabs = [with(capacity: allTabs.Length)];
            for (int i = 0; i < allTabs.Length; i++)
            {
                var t = allTabs[i];
                if (ReferenceEquals(t.Group, group) && !t.Session.IsDisposed && !t.Document.Dirty && !IsTabPinnedOnUi(t))
                    savedTabs.Add(t);
            }

            for (int i = 0; i < savedTabs.Count; i++)
            {
                CloseTabCore(savedTabs[i], discard: false);
            }
        });
    }

    internal void CloseAllTabsInGroupOnUi(EditorGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        UpdateOnUiOrInline(() => _ = CloseGroupNestedOnUi(group, discard: false));
    }

    internal void SplitTabRightOnUi(EditorTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        UpdateOnUiOrInline(() =>
        {
            if (tabs.Peek().Contains(tab) && !tab.Session.IsDisposed)
                Split(tab, Edge.Right);
        });
    }

    internal void SplitTabDownOnUi(EditorTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        UpdateOnUiOrInline(() =>
        {
            if (tabs.Peek().Contains(tab) && !tab.Session.IsDisposed)
                Split(tab, Edge.Bottom);
        });
    }

    // ---- Shared Workspace Directory & Selection Sync Helpers (P13B) ----

    internal bool IsPathInsideActiveWorkspace(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (TryFindOwningWorkspaceRoot(fullPath, out _))
                return true;

            var wsRoot = TryResolveActiveWorkspaceRoot();
            if (wsRoot is null)
                return false;

            var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(wsRoot);
            var realTarget = LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath);
            return LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realTarget, realRoot);
        }
        catch
        {
            return false;
        }
    }

    private bool TryResolveWorkspaceDirectoryInAnyRoot(
        string? rawPath,
        out string? owningRoot,
        out string? resolvedDir,
        out string? failureReason,
        out string? failureCode)
    {
        owningRoot = TryResolveActiveWorkspaceRoot();
        resolvedDir = null;
        failureReason = null;
        failureCode = null;

        if (owningRoot is null)
        {
            failureReason = L("explorer.noWorkspace");
            failureCode = "no_workspace";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            var trimmed = rawPath.Trim();
            if (trimmed.IndexOfAny(['\0', '\r', '\n']) < 0)
            {
                var normalized = trimmed.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(normalized))
                {
                    try
                    {
                        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized));
                        if (File.Exists(candidate))
                        {
                            var parent = Path.GetDirectoryName(candidate);
                            if (!string.IsNullOrWhiteSpace(parent))
                                candidate = Path.TrimEndingDirectorySeparator(parent);
                        }

                        if (TryFindOwningWorkspaceRoot(candidate, out var matched) && matched is not null)
                            owningRoot = matched;
                    }
                    catch
                    {
                        // Let TryResolveWorkspaceDirectoryInsideRoot report exact error.
                    }
                }
            }
        }

        return TryResolveWorkspaceDirectoryInsideRoot(rawPath, owningRoot, out resolvedDir, out failureReason, out failureCode);
    }

    private bool TryResolveWorkspaceDirectoryInsideRoot(
        string? rawPath,
        string wsRoot,
        out string? resolvedDir,
        out string? failureReason) =>
        TryResolveWorkspaceDirectoryInsideRoot(rawPath, wsRoot, out resolvedDir, out failureReason, out _);

    private bool TryResolveWorkspaceDirectoryInsideRoot(
        string? rawPath,
        string wsRoot,
        out string? resolvedDir,
        out string? failureReason,
        out string? failureCode)
    {
        resolvedDir = null;
        failureReason = null;
        failureCode = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            resolvedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wsRoot));
            return true;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            failureReason = L("explorer.invalidDirectoryChars");
            failureCode = "invalid_path";
            return false;
        }

        var normalized = trimmed.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string candidate;
        try
        {
            var combined = Path.IsPathRooted(normalized) ? normalized : Path.Combine(wsRoot, normalized);
            candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(combined));
        }
        catch
        {
            failureReason = L("explorer.invalidDirectoryPath");
            failureCode = "invalid_path";
            return false;
        }

        if (File.Exists(candidate))
        {
            var parent = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(parent))
                candidate = Path.TrimEndingDirectorySeparator(parent);
        }

        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(wsRoot);
        var realCandidate = LanguageServerConfigParser.NormalizePathWithRealTarget(candidate);

        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realCandidate, realRoot))
        {
            failureReason = L("explorer.directoryOutsideWorkspace");
            failureCode = "outside_workspace";
            return false;
        }

        if (!Directory.Exists(candidate))
        {
            failureReason = L("explorer.targetDirectoryMissing", Path.GetFileName(candidate));
            failureCode = "not_found";
            return false;
        }

        resolvedDir = RebasePathOntoWorkspaceFolder(candidate, wsRoot);
        return true;
    }

    internal static string RebasePathOntoWorkspaceFolder(string path, string workspaceRoot)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(fullRoot);
        var realPath = LanguageServerConfigParser.NormalizePathWithRealTarget(fullPath);

        if (string.Equals(realPath, realRoot, SettingsPathComparison))
            return fullRoot;

        if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realPath, realRoot))
        {
            var rel = Path.GetRelativePath(realRoot, realPath);
            if (!string.IsNullOrWhiteSpace(rel) && rel != ".")
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(fullRoot, rel)));
        }

        return fullPath;
    }

    private void ExpandWorkspaceDirectoryChainOnUi(string targetDirectory, string wsRoot)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(wsRoot));
        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(fullRoot);
        var currentDir = RebasePathOntoWorkspaceFolder(targetDirectory, fullRoot);

        var chain = new List<string>();
        while (!string.IsNullOrWhiteSpace(currentDir))
        {
            var curReal = LanguageServerConfigParser.NormalizePathWithRealTarget(currentDir);
            if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(curReal, realRoot))
                break;

            if (Directory.Exists(currentDir))
                chain.Add(currentDir);

            if (string.Equals(curReal, realRoot, SettingsPathComparison))
                break;

            var parent = Path.GetDirectoryName(currentDir);
            if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, currentDir, SettingsPathComparison))
                break;
            currentDir = parent;
        }

        if (chain.Count == 0)
            return;

        var next = new Dictionary<string, Entry[]>(expanded.Peek(), Documents.PathComparer);
        bool changed = false;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var dir = chain[i];
            if (!next.ContainsKey(dir))
            {
                try
                {
                    next[dir] = WorkspaceFiles.Children(dir);
                    changed = true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        if (changed)
            expanded.Value = next;
    }

    private void SyncExplorerSelectionAfterPathMutation(string oldPath, string? newPath, bool isDirectory)
    {
        var oldReal = LanguageServerConfigParser.NormalizePathWithRealTarget(oldPath);

        string? RemapIfAffected(string? existing)
        {
            if (string.IsNullOrWhiteSpace(existing))
                return existing;

            var existingReal = LanguageServerConfigParser.NormalizePathWithRealTarget(existing);
            bool matches = isDirectory
                ? LanguageServerConfigParser.IsPathEqualOrUnderDirectory(existingReal, oldReal)
                : string.Equals(existingReal, oldReal, SettingsPathComparison);

            if (!matches)
                return existing;

            if (newPath is null)
                return null;

            if (!isDirectory)
                return newPath;

            var rel = Path.GetRelativePath(oldReal, existingReal);
            return rel == "." ? newPath : Path.GetFullPath(Path.Combine(newPath, rel));
        }

        UpdateOnUiOrInline(() =>
        {
            var comparePath = selectedFileForComparePath.Peek();
            var nextCompare = RemapIfAffected(comparePath);
            if (!string.Equals(comparePath, nextCompare, StringComparison.Ordinal))
                selectedFileForComparePath.Value = nextCompare;

            if (explorerFileClipboard.Peek() is { } clip)
            {
                var nextClip = RemapIfAffected(clip.FullPath);
                if (nextClip is null)
                    explorerFileClipboard.Value = null;
                else if (!string.Equals(nextClip, clip.FullPath, StringComparison.Ordinal))
                    explorerFileClipboard.Value = clip with { FullPath = nextClip };
            }
        });
    }

    // ---- Internal Workspace Boundary, Open-Session Sync & Explorer Refresh Helpers ----

    private sealed record ReopenTabPlan(
        EditorGroup Group,
        string OldPath,
        string NewPath,
        bool WasActive,
        bool WasSelectedInGroup,
        EditorViewStateSnapshot ViewState);

    private readonly record struct OpenSessionMutationCheck(
        bool Allowed,
        string? FailureMessage = null,
        string? FailureCode = null);

    private async Task<OpenSessionMutationCheck> PrepareAffectedOpenSessionsForMutationAsync(
        string sourceFullPath,
        bool isDirectory,
        string? destinationRootForRename,
        List<ReopenTabPlan>? reopenPlans,
        CancellationToken ct)
    {
        if (!IsMounted || !uiDispatcher.IsAlive)
            return new OpenSessionMutationCheck(true);

        return await InvokeOnUiAsync(() =>
        {
            var sourceReal = LanguageServerConfigParser.NormalizePathWithRealTarget(sourceFullPath);
            var openSessions = GetAllOpenSessionsCore();
            var affectedSessions = new List<EditorSession>();

            for (int i = 0; i < openSessions.Count; i++)
            {
                var session = openSessions[i];
                if (session.IsDisposed)
                    continue;

                var sessionReal = LanguageServerConfigParser.NormalizePathWithRealTarget(session.Document.Path);
                bool matches = isDirectory
                    ? LanguageServerConfigParser.IsPathEqualOrUnderDirectory(sessionReal, sourceReal)
                    : string.Equals(sessionReal, sourceReal, SettingsPathComparison);

                if (!matches)
                    continue;

                if (session.Document.Dirty || session.HasPendingSaves)
                {
                    var actionLabel = destinationRootForRename is not null ? L("explorer.rename") : L("explorer.delete");
                    var msg = session.HasPendingSaves
                        ? L("explorer.saveBusy", session.Document.Name, actionLabel)
                        : L("explorer.saveFirst", session.Document.Name, actionLabel);
                    return new OpenSessionMutationCheck(false, msg, "dirty_document");
                }

                affectedSessions.Add(session);
            }

            if (affectedSessions.Count == 0)
                return new OpenSessionMutationCheck(true);

            var currentActiveTab = current.Peek();
            var affectedSet = new HashSet<EditorSession>(affectedSessions, ReferenceEqualityComparer.Instance);
            var tabsToClose = tabs.Peek().Where(t => affectedSet.Contains(t.Session)).ToArray();

            if (busy.Peek() && tabsToClose.Length > 0)
            {
                return new OpenSessionMutationCheck(
                    false,
                    L("explorer.workbenchBusy"),
                    "workbench_busy");
            }

            if (destinationRootForRename is not null && reopenPlans is not null)
            {
                for (int i = 0; i < tabsToClose.Length; i++)
                {
                    var tab = tabsToClose[i];
                    var oldPath = Path.GetFullPath(tab.Document.Path);
                    var newPath = isDirectory
                        ? Path.Combine(destinationRootForRename, Path.GetRelativePath(sourceFullPath, oldPath))
                        : destinationRootForRename;

                    reopenPlans.Add(new ReopenTabPlan(
                        Group: tab.Group,
                        OldPath: oldPath,
                        NewPath: Path.GetFullPath(newPath),
                        WasActive: ReferenceEquals(currentActiveTab, tab),
                        WasSelectedInGroup: ReferenceEquals(tab.Group.Selected.Peek(), tab),
                        ViewState: tab.CaptureViewState()));
                }
            }

            // Close all clean tabs and release any background leases for affected documents so file handles release cleanly.
            for (int i = 0; i < tabsToClose.Length; i++)
            {
                var status = CloseTabCore(tabsToClose[i], discard: false);
                if (status is DocumentReleaseStatus.Dirty or DocumentReleaseStatus.SaveInProgress)
                {
                    return new OpenSessionMutationCheck(
                        false,
                        L("explorer.operationCancelled", tabsToClose[i].Document.Name),
                        "dirty_document");
                }
            }

            var registry = EnsureDocumentSessionsInitialized();
            for (int i = 0; i < affectedSessions.Count; i++)
            {
                registry.ReleaseBackgroundLease(affectedSessions[i].CanonicalUri);
            }

            return new OpenSessionMutationCheck(true);
        }, ct).ConfigureAwait(false);
    }

    private async Task RestoreTabsAfterRenameAsync(
        List<ReopenTabPlan> plans,
        bool useNewPath,
        CancellationToken ct)
    {
        if (plans.Count == 0 || !WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        var registry = EnsureDocumentSessionsInitialized();
        EditorTab? tabToActivate = null;

        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            var pathToOpen = useNewPath ? plan.NewPath : plan.OldPath;
            if (!File.Exists(pathToOpen))
                continue;

            var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(pathToOpen));
            DocumentSessionLease lease;
            try
            {
                lease = await registry.OpenLeaseAsync(uri, DocumentLeaseKind.View, ct).ConfigureAwait(false);
            }
            catch
            {
                continue;
            }

            var openedTab = await InvokeOnUiAsync(() =>
            {
                if (registry.IsShuttingDown || lease.Session.IsDisposed)
                {
                    lease.Release(discard: false);
                    return (EditorTab?)null;
                }

                var liveGroup = groups.Peek().Contains(plan.Group) ? plan.Group : groups.Peek()[0];
                var tab = AttachLeaseToGroup(lease, liveGroup, preserveFocus: !plan.WasActive);
                tab.RestoreViewState(plan.ViewState);
                registry.ReleaseBackgroundLease(uri);
                return tab;
            }, ct).ConfigureAwait(false);

            if (plan.WasActive && openedTab is not null)
                tabToActivate = openedTab;
        }

        if (tabToActivate is not null && WindowScope.IsActive && uiDispatcher.IsAlive)
        {
            await InvokeOnUiAsync(() =>
            {
                if (!tabToActivate.Session.IsDisposed)
                    Activate(tabToActivate);
                return true;
            }, ct).ConfigureAwait(false);
        }
    }

    private async Task RefreshExplorerTreeAfterMutationAsync(
        string workspaceRoot,
        IEnumerable<string>? pathsToExpand = null,
        string? removedDirPath = null,
        (string OldDir, string NewDir)? renamedDir = null,
        CancellationToken ct = default)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        var expectedEpoch = WorkspaceEpoch;
        var currentKeys = await InvokeOnUiAsync(() =>
        {
            if (string.IsNullOrWhiteSpace(folder.Peek()))
                return Array.Empty<string>();
            return expanded.Peek().Keys.ToArray();
        }, ct).ConfigureAwait(false);

        if (currentKeys.Length == 0 && !Directory.Exists(workspaceRoot))
            return;

        var updatedMap = await Task.Run(() =>
        {
            var normalizedRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
            var removedReal = removedDirPath is not null
                ? LanguageServerConfigParser.NormalizePathWithRealTarget(removedDirPath)
                : null;
            var oldRenamedReal = renamedDir is { } ren
                ? LanguageServerConfigParser.NormalizePathWithRealTarget(ren.OldDir)
                : null;

            var targetDirs = new HashSet<string>(Documents.PathComparer);
            if (Directory.Exists(workspaceRoot))
                targetDirs.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot)));

            for (int i = 0; i < currentKeys.Length; i++)
            {
                var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentKeys[i]));
                var dirReal = LanguageServerConfigParser.NormalizePathWithRealTarget(dir);

                if (removedReal is not null &&
                    LanguageServerConfigParser.IsPathEqualOrUnderDirectory(dirReal, removedReal))
                {
                    continue;
                }

                if (renamedDir is { } r && oldRenamedReal is not null &&
                    LanguageServerConfigParser.IsPathEqualOrUnderDirectory(dirReal, oldRenamedReal))
                {
                    var rel = Path.GetRelativePath(r.OldDir, dir);
                    var remapped = rel == "."
                        ? RebasePathOntoWorkspaceFolder(r.NewDir, workspaceRoot)
                        : RebasePathOntoWorkspaceFolder(Path.Combine(r.NewDir, rel), workspaceRoot);
                    if (Directory.Exists(remapped))
                        targetDirs.Add(remapped);
                    continue;
                }

                if (Directory.Exists(dir))
                    targetDirs.Add(dir);
            }

            if (pathsToExpand is not null)
            {
                foreach (var p in pathsToExpand)
                {
                    if (string.IsNullOrWhiteSpace(p))
                        continue;

                    var cur = RebasePathOntoWorkspaceFolder(p, workspaceRoot);
                    while (!string.IsNullOrWhiteSpace(cur))
                    {
                        var curReal = LanguageServerConfigParser.NormalizePathWithRealTarget(cur);
                        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(curReal, normalizedRoot))
                            break;

                        if (Directory.Exists(cur))
                            targetDirs.Add(cur);

                        if (string.Equals(curReal, normalizedRoot, SettingsPathComparison))
                            break;

                        var parent = Path.GetDirectoryName(cur);
                        if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, cur, SettingsPathComparison))
                            break;
                        cur = parent;
                    }
                }
            }

            var nextExpanded = new Dictionary<string, Entry[]>(Documents.PathComparer);
            foreach (var dir in targetDirs)
            {
                try
                {
                    if (Directory.Exists(dir))
                        nextExpanded[dir] = WorkspaceFiles.Children(dir);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            return nextExpanded;
        }, ct).ConfigureAwait(false);

        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || WorkspaceEpoch != expectedEpoch)
            return;

        await InvokeOnUiAsync(() =>
        {
            if (WindowScope.IsActive && WorkspaceEpoch == expectedEpoch)
                expanded.Value = updatedMap;
            return true;
        }, ct).ConfigureAwait(false);
    }

    private bool TryResolveWorkspaceTargetPath(
        string? rawInput,
        string? baseDirectoryOverride,
        bool allowTrailingDirectorySeparator,
        out string? workspaceRoot,
        out string? resolvedFullPath,
        out string? failureReason,
        out string? failureCode,
        bool rejectRootAsProtected = false)
    {
        workspaceRoot = TryResolveActiveWorkspaceRoot();
        resolvedFullPath = null;
        failureReason = null;
        failureCode = null;

        if (workspaceRoot is null)
        {
            failureReason = L("explorer.noWorkspaceOperation");
            failureCode = "no_workspace";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            failureReason = rejectRootAsProtected ? L("explorer.noRootDeletion") : L("explorer.pathRequired");
            failureCode = rejectRootAsProtected ? "workspace_root_protected" : "invalid_path";
            return false;
        }

        var trimmed = rawInput.Trim();
        if (trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            failureReason = L("explorer.pathControlChars");
            failureCode = "invalid_path";
            return false;
        }

        if (!allowTrailingDirectorySeparator &&
            (trimmed.EndsWith('/') || trimmed.EndsWith('\\')))
        {
            failureReason = L("explorer.invalidTrailingSeparator");
            failureCode = "invalid_path";
            return false;
        }

        var normalizedInput = trimmed.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var baseDir = string.IsNullOrWhiteSpace(baseDirectoryOverride) ? workspaceRoot : baseDirectoryOverride;

        string candidateFull;
        try
        {
            var combined = Path.IsPathRooted(normalizedInput)
                ? normalizedInput
                : Path.Combine(baseDir, normalizedInput);
            candidateFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(combined));
        }
        catch (Exception)
        {
            failureReason = L("explorer.invalidPath");
            failureCode = "invalid_path";
            return false;
        }

        var realCandidate = LanguageServerConfigParser.NormalizePathWithRealTarget(candidateFull);
        if (TryFindOwningWorkspaceRoot(candidateFull, out var owningRoot) && owningRoot is not null)
            workspaceRoot = owningRoot;

        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);

        if (string.Equals(realCandidate, realRoot, SettingsPathComparison))
        {
            failureReason = rejectRootAsProtected
                ? L("explorer.rootDeleteForbidden")
                : L("explorer.cannotOperateOnRoot");
            failureCode = rejectRootAsProtected ? "workspace_root_protected" : "invalid_path";
            return false;
        }

        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realCandidate, realRoot))
        {
            failureReason = L("explorer.targetOutsideWorkspace");
            failureCode = "outside_workspace";
            return false;
        }

        var leafName = Path.GetFileName(candidateFull);
        if (string.IsNullOrWhiteSpace(leafName) || leafName is "." or ".." ||
            leafName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            failureReason = L("explorer.invalidName", leafName);
            failureCode = "invalid_name";
            return false;
        }

        resolvedFullPath = candidateFull;
        return true;
    }

    private bool IsProtectedWorkspaceRoot(string normalizedRealCandidate)
    {
        var activeRoot = TryResolveActiveWorkspaceRoot();
        if (activeRoot is not null &&
            string.Equals(
                normalizedRealCandidate,
                LanguageServerConfigParser.NormalizePathWithRealTarget(activeRoot),
                SettingsPathComparison))
        {
            return true;
        }

        if (WorkspaceScope?.WorkspaceRootPath is { Length: > 0 } scopeRoot &&
            string.Equals(
                normalizedRealCandidate,
                LanguageServerConfigParser.NormalizePathWithRealTarget(scopeRoot),
                SettingsPathComparison))
        {
            return true;
        }

        var mountedRoots = workspaceRoots.Peek();
        for (int i = 0; i < mountedRoots.Count; i++)
        {
            var mReal = LanguageServerConfigParser.NormalizePathWithRealTarget(mountedRoots[i].FullPath);
            if (string.Equals(normalizedRealCandidate, mReal, SettingsPathComparison))
                return true;
        }

        var folders = ConfigurationSnapshot.WorkspaceFolders;
        for (int i = 0; i < folders.Count; i++)
        {
            var fReal = LanguageServerConfigParser.NormalizePathWithRealTarget(folders[i].FullPath);
            if (string.Equals(normalizedRealCandidate, fReal, SettingsPathComparison))
                return true;
        }

        return false;
    }

    private void EnsureDirectoryInsideWorkspace(string directoryPath, string workspaceRoot)
    {
        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
        var realDir = LanguageServerConfigParser.NormalizePathWithRealTarget(directoryPath);
        if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realDir, realRoot))
            throw new InvalidOperationException(L("misc.directoryOutsideWorkspace"));
    }

    private void EnsurePathStrictlyInsideWorkspace(string targetPath, string workspaceRoot)
    {
        var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(workspaceRoot);
        var realTarget = LanguageServerConfigParser.NormalizePathWithRealTarget(targetPath);
        if (string.Equals(realTarget, realRoot, SettingsPathComparison) ||
            !LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realTarget, realRoot))
        {
            throw new InvalidOperationException(L("misc.pathOutsideWorkspace"));
        }
    }

    internal string? TryResolveWorkspaceRootForSettings()
    {
        if (Volatile.Read(ref activeWorkspaceTarget) is EmptyWorkspaceConfigurationTarget)
            return null;

        var currentFolder = folder.Peek();
        if (!string.IsNullOrWhiteSpace(currentFolder))
        {
            return Directory.Exists(currentFolder)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentFolder))
                : null;
        }

        // Before Mount / LoadWorkspace finishes, resolve from the active configuration target.
        if (!IsMounted)
        {
            if (Volatile.Read(ref activeWorkspaceTarget) is SingleFolderWorkspaceConfigurationTarget single &&
                !string.IsNullOrWhiteSpace(single.FolderPath) &&
                Directory.Exists(single.FolderPath))
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(single.FolderPath));
            }

            var snapshot = ConfigurationSnapshot;
            if (snapshot.WorkspaceFolders.Count > 0)
            {
                var first = snapshot.WorkspaceFolders[0].FullPath;
                if (!string.IsNullOrWhiteSpace(first) && Directory.Exists(first))
                    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
            }
        }

        return null;
    }

    private string? TryResolveActiveWorkspaceRoot() => TryResolveWorkspaceRootForSettings();

    private bool TryResolveSettingsFilePath(
        SettingsScope scope,
        out string? filePath,
        out string? errorMessage)
    {
        if (scope == SettingsScope.User)
        {
            filePath = UserSettingsFilePath;
            errorMessage = null;
            return true;
        }

        var wsRoot = TryResolveWorkspaceRootForSettings();
        if (wsRoot is null)
        {
            filePath = null;
            errorMessage = L("settings.noWorkspaceJson");
            return false;
        }

        filePath = Path.Combine(wsRoot, ".vscode", "settings.json");
        errorMessage = null;
        return true;
    }

    private void OpenFilePathSafelyOnUi(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(normalized));

        if (!busy.Peek() || FindOpenSessionByUriCore(uri) is not null)
        {
            OpenDocumentCore(normalized);
            return;
        }

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "settings.open_file",
            async ct => await ShowDocumentFromExtensionCoreAsync(uri, viewColumn: null, preserveFocus: false, selection: null, ct).ConfigureAwait(false),
            epoch: WindowEpoch);
    }

    private async Task OpenFileInWorkbenchAsync(string fullPath, CancellationToken ct)
    {
        if (!WindowScope.IsActive || !uiDispatcher.IsAlive || IsTeardownStarted)
            return;

        var normalized = Path.GetFullPath(fullPath);
        var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(normalized));
        await ShowDocumentFromExtensionCoreAsync(
            uri,
            viewColumn: null,
            preserveFocus: false,
            selection: null,
            cancellation: ct).ConfigureAwait(false);
    }

    // ---- Lifecycle Hooks & Reactive Refresh ----

    private void EnsureSettingsAndExplorerLifecycleHooked()
    {
        if (Volatile.Read(ref settingsAndExplorerDetached) != 0)
            return;

        if (Interlocked.Exchange(ref settingsAndExplorerHooked, 1) == 0)
        {
            if (Configuration is not null && Configuration.SchemaRegistry.FindDefinition(KeyRenderWhitespace) is null)
            {
                settingsExtraSchemaRegistration = Configuration.RegisterDefinitions(
                    SettingsUiSchemaOwnerId,
                    0,
                    [
                        new SettingDefinition(
                            Key: KeyRenderWhitespace,
                            ValueType: ConfigurationValueType.String,
                            DefaultValue: AotJson.Element("selection"),
                            Scope: ConfigurationScopeKind.LanguageOverridable,
                            EnumValues:
                            [
                                AotJson.Element("none"),
                                AotJson.Element("boundary"),
                                AotJson.Element("selection"),
                                AotJson.Element("trailing"),
                                AotJson.Element("all"),
                            ],
                            Description: "Controls how the editor should render whitespace characters."),
                    ]);
                WindowScope.RegisterDisposable(settingsExtraSchemaRegistration, "settings_ui_extra_schema");
            }

            ConfigurationChanged += OnSettingsUiConfigurationChanged;
            ConfigurationDiagnosticsChanged += OnSettingsUiDiagnosticsChanged;
            if (Configuration is not null)
                Configuration.SchemaRegistry.Changed += OnSettingsSchemaRegistryChanged;
            WindowScope.RegisterCleanup(DetachSettingsAndExplorerOnTeardown, "settings_and_explorer");
        }
    }

    private void DetachSettingsAndExplorerOnTeardown()
    {
        if (Interlocked.Exchange(ref settingsAndExplorerDetached, 1) != 0)
            return;

        ConfigurationChanged -= OnSettingsUiConfigurationChanged;
        ConfigurationDiagnosticsChanged -= OnSettingsUiDiagnosticsChanged;
        if (Configuration is not null)
            Configuration.SchemaRegistry.Changed -= OnSettingsSchemaRegistryChanged;
    }

    private void OnSettingsSchemaRegistryChanged()
    {
        if (Volatile.Read(ref settingsAndExplorerDetached) != 0)
            return;

        BumpSettingsUiRevision();
    }

    private void OnSettingsUiConfigurationChanged(ConfigurationChangeEvent change)
    {
        if (Volatile.Read(ref settingsAndExplorerDetached) != 0)
            return;

        BumpSettingsUiRevision();
    }

    private void OnSettingsUiDiagnosticsChanged(IReadOnlyList<ConfigurationDiagnostic> _)
    {
        if (Volatile.Read(ref settingsAndExplorerDetached) != 0)
            return;

        BumpSettingsUiRevision();
    }

    private void BumpSettingsUiRevision()
    {
        UpdateOnUiOrInline(() => settingsUiRevision.Value = settingsUiRevision.Peek() + 1);
    }

    private void SetSettingsWritingSafe(bool writing)
    {
        UpdateOnUiOrInline(() => settingsWriting.Value = writing);
    }

    private void SetSettingsFeedbackSafe(string? message, bool isError, SettingsScope? openJsonScope = null)
    {
        UpdateOnUiOrInline(() => SetSettingsFeedbackOnUi(message, isError, openJsonScope));
    }

    private void SetSettingsFeedbackOnUi(string? message, bool isError, SettingsScope? openJsonScope = null)
    {
        settingsFeedback.Value = string.IsNullOrWhiteSpace(message)
            ? null
            : new SettingsFeedbackBanner(message, isError, openJsonScope);
    }

    private void UpdateOnUiOrInline(Action action)
    {
        if (uiDispatcher.CheckAccess() || !IsMounted)
        {
            action();
        }
        else if (uiDispatcher.IsAlive)
        {
            Post(action);
        }
    }

    private Task<T> RunOnUiOrInlineAsync<T>(Func<T> func, CancellationToken ct)
    {
        if (uiDispatcher.CheckAccess() || !IsMounted || !uiDispatcher.IsAlive)
            return Task.FromResult(func());
        return InvokeOnUiAsync(func, ct);
    }

    // ---- Internal Test Helper (used by WorkbenchSettingsAndExplorerTests for no-workspace UI verification) ----

    internal void ClearWorkspaceForEmptySettingsScopeTestOnUi()
    {
        Volatile.Write(ref activeWorkspaceTarget, EmptyWorkspaceConfigurationTarget.Instance);
        if (tabs.Peek().Length == 0)
        {
            folder.Value = "";
            expanded.Value = new Dictionary<string, Entry[]>(Documents.PathComparer);
        }
        if (settingsScope.Peek() == SettingsScope.Workspace)
            settingsScope.Value = SettingsScope.User;
        settingsUiRevision.Value = settingsUiRevision.Peek() + 1;
    }

    // ---- Static Catalog, Dynamic Extension Projection & Search Matching Helpers ----

    private static HashSet<string> BuildCuratedKeySet(IReadOnlyList<SettingItemDescriptor> items)
    {
        var set = new HashSet<string>(items.Count, StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
            set.Add(items[i].Key);
        return set;
    }

    private static bool IsExtensionOwnedDefinition(SettingDefinition def) =>
        !string.IsNullOrWhiteSpace(def.OwnerId) &&
        !string.Equals(def.OwnerId, "builtin", StringComparison.Ordinal) &&
        !def.OwnerId.StartsWith("builtin.", StringComparison.Ordinal) &&
        !CuratedSettingKeys.Contains(def.Key);

    private static List<string> CollectExtensionSettingOwnerIds(ConfigurationSnapshot snapshot)
    {
        var owners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var def in snapshot.Schema.Definitions.Values)
        {
            if (IsExtensionOwnedDefinition(def))
                owners.Add(def.OwnerId);
        }

        var sorted = owners.ToList();
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }

    private sealed record SettingsDescriptorEntry(SettingItemDescriptor Descriptor, SettingItemDescriptor Localized, string? EnglishDescription);
    private sealed record SettingsDescriptorCache(ConfigurationSchemaSnapshot Schema, SettingsDescriptorEntry[] Entries);
    private SettingsDescriptorCache? settingsDescriptorCache;

    // Descriptors depend only on the immutable schema snapshot and the process-wide display locale. Settings
    // re-renders on every search keystroke and value write; without this each render re-projected every
    // extension setting (two formatted lookups each) and re-localized every curated setting.
    private SettingsDescriptorEntry[] GetSettingsDescriptorEntries(ConfigurationSchemaSnapshot schema, ConfigurationSnapshot snapshot)
    {
        if (Volatile.Read(ref settingsDescriptorCache) is { } cached && ReferenceEquals(cached.Schema, schema))
            return cached.Entries;

        var descriptors = BuildCombinedSettingsDescriptors(snapshot);
        var entries = new SettingsDescriptorEntry[descriptors.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var desc = descriptors[i];
            entries[i] = new(desc, LocalizeSettingsDescriptor(desc),
                CuratedSettingKeys.Contains(desc.Key) ? Localizer.GetEnglish($"settings.description.{desc.Key}") : null);
        }
        Volatile.Write(ref settingsDescriptorCache, new SettingsDescriptorCache(schema, entries));
        return entries;
    }

    private List<SettingItemDescriptor> BuildCombinedSettingsDescriptors(ConfigurationSnapshot snapshot)
    {
        var combined = new List<SettingItemDescriptor>(CuratedSettingsCatalog.Count + 16);
        combined.AddRange(CuratedSettingsCatalog);

        var dynamicDefs = new List<SettingDefinition>();
        foreach (var def in snapshot.Schema.Definitions.Values)
        {
            if (IsExtensionOwnedDefinition(def))
                dynamicDefs.Add(def);
        }

        if (dynamicDefs.Count > 0)
        {
            dynamicDefs.Sort(static (a, b) =>
            {
                int cmp = StringComparer.Ordinal.Compare(a.OwnerId, b.OwnerId);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Key, b.Key);
            });

            for (int i = 0; i < dynamicDefs.Count; i++)
                combined.Add(ProjectExtensionSettingDefinition(dynamicDefs[i]));
        }

        return combined;
    }

    private SettingItemDescriptor ProjectExtensionSettingDefinition(SettingDefinition def)
    {
        var controlKind = InferControlKind(def, out var options, out bool isInteger);
        var title = FormatDynamicSettingTitle(def.Key, def.OwnerId);
        var description = !string.IsNullOrWhiteSpace(def.Description)
            ? def.Description!
            : L("settings.contributed", def.OwnerId);

        return new SettingItemDescriptor(
            Key: def.Key,
            Title: title,
            Description: description,
            Category: L("settings.extensionCategory", def.OwnerId),
            ControlKind: controlKind,
            Options: options,
            Minimum: def.Minimum,
            Maximum: def.Maximum,
            Step: 1,
            IsInteger: isInteger,
            FallbackDefaultValue: def.DefaultValue,
            AllowsWorkspaceScope: def.AllowsWorkspaceOverride,
            CategoryId: $"extensions.{def.OwnerId}",
            EnglishTitle: title,
            CategoryPrefix: def.OwnerId,
            OwnerId: def.OwnerId,
            InputHint: InferInputHint(def.Key, controlKind));
    }

    /// <summary>
    /// Contributed string settings whose key ends in <c>fontFamily</c> (for example <c>markdown.preview.fontFamily</c>
    /// or <c>debug.console.fontFamily</c>) get the same font list as the built-in font settings.
    /// </summary>
    internal static SettingInputHint InferInputHint(string key, SettingControlKind controlKind) =>
        controlKind == SettingControlKind.String && key.EndsWith("fontFamily", StringComparison.OrdinalIgnoreCase)
            ? SettingInputHint.FontFamily
            : SettingInputHint.None;

    private static SettingControlKind InferControlKind(
        SettingDefinition def,
        out IReadOnlyList<SettingOptionDescriptor>? options,
        out bool isInteger)
    {
        options = null;
        isInteger = false;

        if (def.EnumValues is { Count: > 0 })
        {
            var list = new List<SettingOptionDescriptor>(def.EnumValues.Count);
            bool allStrings = true;
            for (int i = 0; i < def.EnumValues.Count; i++)
            {
                var el = def.EnumValues[i];
                if (el.ValueKind == JsonValueKind.String)
                {
                    var str = el.GetString() ?? string.Empty;
                    list.Add(new SettingOptionDescriptor(str, str));
                }
                else
                {
                    allStrings = false;
                    break;
                }
            }

            if (allStrings && list.Count > 0)
            {
                options = list;
                return SettingControlKind.Enum;
            }
        }

        var vt = def.ValueType;
        if (vt != ConfigurationValueType.Any)
        {
            var withoutNull = vt & ~ConfigurationValueType.Null;
            if (withoutNull == ConfigurationValueType.Boolean)
                return SettingControlKind.Boolean;

            if (withoutNull is ConfigurationValueType.Integer or ConfigurationValueType.Number or (ConfigurationValueType.Integer | ConfigurationValueType.Number))
            {
                isInteger = (withoutNull & ConfigurationValueType.Number) == 0;
                return SettingControlKind.Number;
            }

            if (withoutNull == ConfigurationValueType.String)
                return SettingControlKind.String;

            if ((withoutNull & (ConfigurationValueType.Object | ConfigurationValueType.Array)) != 0)
                return SettingControlKind.Json;
        }

        if (def.DefaultValue is { } dv)
        {
            return dv.ValueKind switch
            {
                JsonValueKind.True or JsonValueKind.False => SettingControlKind.Boolean,
                JsonValueKind.Number => SettingControlKind.Number,
                JsonValueKind.String => SettingControlKind.String,
                _ => SettingControlKind.Json,
            };
        }

        return SettingControlKind.Json;
    }

    internal static string FormatDynamicSettingTitle(string key, string? ownerId = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            return key ?? string.Empty;

        var relative = key;
        if (!string.IsNullOrWhiteSpace(ownerId))
        {
            var trimmedOwner = ownerId.Trim();
            if (relative.Length > trimmedOwner.Length + 1 &&
                relative.StartsWith(trimmedOwner, StringComparison.OrdinalIgnoreCase) &&
                relative[trimmedOwner.Length] == '.')
            {
                relative = relative[(trimmedOwner.Length + 1)..];
            }
            else
            {
                var ownerDot = trimmedOwner.LastIndexOf('.');
                var ownerShortName = ownerDot >= 0 && ownerDot + 1 < trimmedOwner.Length
                    ? trimmedOwner[(ownerDot + 1)..]
                    : trimmedOwner;
                if (relative.Length > ownerShortName.Length + 1 &&
                    relative.StartsWith(ownerShortName, StringComparison.OrdinalIgnoreCase) &&
                    relative[ownerShortName.Length] == '.')
                {
                    relative = relative[(ownerShortName.Length + 1)..];
                }
            }
        }

        var parts = relative.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return key;

        if (parts.Length == 1)
            return FormatDynamicSettingSegment(parts[0]);

        var result = new StringBuilder(relative.Length + parts.Length * 4);
        for (int p = 0; p < parts.Length; p++)
        {
            if (p > 0)
                result.Append(": ");
            result.Append(FormatDynamicSettingSegment(parts[p]));
        }
        return result.ToString();
    }

    private static string FormatDynamicSettingSegment(string segment)
    {
        var sb = new StringBuilder(segment.Length + 8);
        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (c is '_' or '-')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                    sb.Append(' ');
                continue;
            }

            if (i == 0 || (sb.Length > 0 && sb[^1] == ' '))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
            else if (char.IsUpper(c) && i > 0 && char.IsLower(segment[i - 1]))
            {
                sb.Append(' ');
                sb.Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static bool MatchesCategoryFilter(SettingItemDescriptor desc, string categoryFilterId)
    {
        if (string.Equals(categoryFilterId, "commonlyUsed", StringComparison.Ordinal))
            return desc.IsCommonlyUsed;

        var catId = desc.CategoryId ?? string.Empty;
        if (string.Equals(catId, categoryFilterId, StringComparison.Ordinal))
            return true;

        if (catId.StartsWith(categoryFilterId + ".", StringComparison.Ordinal))
            return true;

        if (desc.SecondaryCategoryIds is { Count: > 0 } secondary)
        {
            for (int i = 0; i < secondary.Count; i++)
            {
                if (string.Equals(secondary[i], categoryFilterId, StringComparison.Ordinal) ||
                    secondary[i].StartsWith(categoryFilterId + ".", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesExtensionFilter(SettingItemDescriptor desc, string extFilter)
    {
        var isExt = !string.IsNullOrWhiteSpace(desc.OwnerId) ||
            (desc.CategoryId is { } cid &&
             (string.Equals(cid, "extensions", StringComparison.Ordinal) ||
              cid.StartsWith("extensions.", StringComparison.Ordinal)));

        if (!isExt)
            return false;

        if (string.IsNullOrEmpty(extFilter))
            return !string.IsNullOrWhiteSpace(desc.OwnerId) || isExt;

        return (desc.OwnerId is not null && desc.OwnerId.Contains(extFilter, StringComparison.OrdinalIgnoreCase)) ||
            desc.Key.Contains(extFilter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesIdFilter(SettingItemDescriptor desc, string idFilter) =>
        string.IsNullOrEmpty(idFilter) ||
        string.Equals(desc.Key, idFilter, StringComparison.OrdinalIgnoreCase) ||
        desc.Key.Contains(idFilter, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesFeatureFilter(SettingItemDescriptor desc, string featureFilter)
    {
        if (string.IsNullOrEmpty(featureFilter))
            return desc.CategoryId?.StartsWith("features", StringComparison.Ordinal) == true;

        var normalized = featureFilter.ToLowerInvariant();
        if (desc.CategoryId is { } cid && cid.Equals($"features.{normalized}", StringComparison.OrdinalIgnoreCase))
            return true;

        return normalized switch
        {
            "terminal" => desc.Key.StartsWith("terminal.", StringComparison.OrdinalIgnoreCase),
            "debug" => desc.Key.StartsWith("debug.", StringComparison.OrdinalIgnoreCase),
            "search" => desc.Key.StartsWith("search.", StringComparison.OrdinalIgnoreCase),
            "git" or "scm" => desc.Key.StartsWith("git.", StringComparison.OrdinalIgnoreCase),
            "problems" => desc.Key.StartsWith("problems.", StringComparison.OrdinalIgnoreCase),
            "extensions" => desc.CategoryId?.StartsWith("extensions", StringComparison.OrdinalIgnoreCase) == true,
            _ => desc.Key.StartsWith(normalized + ".", StringComparison.OrdinalIgnoreCase) ||
                 (desc.CategoryId?.Contains(normalized, StringComparison.OrdinalIgnoreCase) == true),
        };
    }

    private SettingItemDescriptor LocalizeSettingsDescriptor(SettingItemDescriptor desc)
    {
        if (!CuratedSettingKeys.Contains(desc.Key) || DisplayLocale.EffectiveLanguage == UiLocaleResolver.SimplifiedChinese)
            return desc;

        var category = desc.Category;
        if (desc.CategoryId is { } id)
        {
            int dot = id.IndexOf('.');
            category = dot < 0 ? L($"settings.category.{id}") :
                $"{L($"settings.category.{id[..dot]}")} › {L($"settings.category.{id}")}";
        }
        IReadOnlyList<SettingOptionDescriptor>? options = desc.Options;
        if (options is not null)
        {
            var copy = new SettingOptionDescriptor[options.Count];
            for (int i = 0; i < options.Count; i++)
            {
                var option = options[i];
                var label = Localizer.Get($"settings.option.{desc.Key}.{option.Value}");
                copy[i] = label is null ? option : option with { Label = label };
            }
            options = copy;
        }
        return desc with
        {
            Title = desc.EnglishTitle ?? desc.Title,
            Description = Localizer.Get($"settings.description.{desc.Key}") ?? desc.Description,
            Category = category,
            Options = options,
        };
    }

    private static bool MatchesSearchTokens(SettingItemDescriptor desc, List<string> tokens, string? englishDescription)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            bool hit =
                desc.Key.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                desc.Title.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                (desc.EnglishTitle is not null && desc.EnglishTitle.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (desc.CategoryPrefix is not null && desc.CategoryPrefix.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (desc.CategoryId is not null && desc.CategoryId.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (desc.OwnerId is not null && desc.OwnerId.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                desc.Description.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                (englishDescription?.Contains(token, StringComparison.OrdinalIgnoreCase) ?? false) ||
                desc.Category.Contains(token, StringComparison.OrdinalIgnoreCase);

            if (!hit)
                return false;
        }
        return true;
    }

    private static bool IsValidSettingKeyFormat(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;
        if (key.StartsWith('[') && key.EndsWith(']'))
            return false;

        var span = key.AsSpan();
        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i == span.Length || span[i] == '.')
            {
                var segment = span.Slice(start, i - start);
                if (segment.Length == 0 ||
                    segment.SequenceEqual("__proto__") ||
                    segment.SequenceEqual("constructor") ||
                    segment.SequenceEqual("prototype"))
                {
                    return false;
                }
                start = i + 1;
            }
        }
        return true;
    }

    internal static bool JsonElementsEqual(JsonElement? a, JsonElement? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return JsonElementsEqual(a.Value, b.Value);
    }

    internal static bool JsonElementsEqual(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind)
            return false;

        return a.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.String => string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => a.TryGetDecimal(out var da) && b.TryGetDecimal(out var db)
                ? da == db
                : a.TryGetDouble(out var fa) && b.TryGetDouble(out var fb)
                    ? fa.Equals(fb)
                    : string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal),
            JsonValueKind.Array => ArraysEqual(a, b),
            JsonValueKind.Object => ObjectsEqual(a, b),
            _ => false,
        };

        static bool ArraysEqual(JsonElement x, JsonElement y)
        {
            int len = x.GetArrayLength();
            if (len != y.GetArrayLength()) return false;
            for (int i = 0; i < len; i++)
            {
                if (!JsonElementsEqual(x[i], y[i]))
                    return false;
            }
            return true;
        }

        static bool ObjectsEqual(JsonElement x, JsonElement y)
        {
            int countX = 0;
            foreach (var prop in x.EnumerateObject())
            {
                countX++;
                if (!y.TryGetProperty(prop.Name, out var yVal) || !JsonElementsEqual(prop.Value, yVal))
                    return false;
            }
            int countY = 0;
            foreach (var _ in y.EnumerateObject())
                countY++;
            return countX == countY;
        }
    }

    private static SettingItemDescriptor[] BuildCuratedSettingsCatalog() =>
    [
        // ---- 文本编辑器 / 视图与辅助 (editor) — top items mirror VS Code 1.150.0 #图2 ----
        new(
            Key: "editor.accessibilityPageSize",
            Title: "Accessibility Page Size",
            Description: "控制编辑器中可由屏幕阅读器一次读出的行数。我们检测到屏幕阅读器时，会自动将默认值设置为 500。警告: 如果行数大于默认值，可能会影响性能。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Number,
            Minimum: 1, Maximum: 10000, Step: 1, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(500),
            CategoryId: "editor", EnglishTitle: "Accessibility Page Size", CategoryPrefix: "Editor"),

        new(
            Key: "editor.accessibilitySupport",
            Title: "Accessibility Support",
            Description: "控制 UI 是否应在已针对屏幕阅读器进行优化的模式下运行。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Enum,
            Options: [new("auto", "auto"), new("on", "on"), new("off", "off")],
            FallbackDefaultValue: AotJson.Element("auto"),
            CategoryId: "editor", EnglishTitle: "Accessibility Support", CategoryPrefix: "Editor"),

        new(
            Key: "editor.allowVariableFonts",
            Title: "Allow Variable Fonts",
            Description: "控制是否允许在编辑器中使用可变字体。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor", EnglishTitle: "Allow Variable Fonts", CategoryPrefix: "Editor",
            SecondaryCategoryIds: ["editor.font"]),

        new(
            Key: "editor.allowVariableFontsInAccessibilityMode",
            Title: "Allow Variable Fonts In Accessibility Mode",
            Description: "控制是否允许在辅助功能模式下在编辑器中使用可变字体。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "editor", EnglishTitle: "Allow Variable Fonts In Accessibility Mode", CategoryPrefix: "Editor",
            SecondaryCategoryIds: ["editor.font"]),

        new(
            Key: "editor.allowVariableLineHeights",
            Title: "Allow Variable Line Heights",
            Description: "控制是否允许在编辑器中使用可变行高。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor", EnglishTitle: "Allow Variable Line Heights", CategoryPrefix: "Editor",
            SecondaryCategoryIds: ["editor.font"]),

        new(
            Key: "editor.lineNumbers",
            Title: "行号显示",
            Description: "控制编辑器左侧行号的显示样式。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Enum,
            Options: [new("on", "on"), new("off", "off"), new("relative", "relative"), new("interval", "interval")],
            FallbackDefaultValue: AotJson.Element("on"),
            CategoryId: "editor", EnglishTitle: "Line Numbers", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.wordWrap",
            Title: "自动换行",
            Description: "控制编辑器长行的折行方式。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("off", "off（关闭）"),
                new("on", "on（按视口宽度换行）"),
                new("wordWrapColumn", "wordWrapColumn（按列宽换行）"),
                new("bounded", "bounded（视口与列宽最小值）"),
            ],
            FallbackDefaultValue: AotJson.Element("off"),
            CategoryId: "editor", EnglishTitle: "Word Wrap", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.renderWhitespace",
            Title: "显示空白字符",
            Description: "控制编辑器如何呈现空格和制表符等空白字符。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("none", "none（不显示）"),
                new("boundary", "boundary（仅单词外空白）"),
                new("selection", "selection（仅选区空白）"),
                new("trailing", "trailing（仅行尾空白）"),
                new("all", "all（全部显示）"),
            ],
            FallbackDefaultValue: AotJson.Element("selection"),
            CategoryId: "editor", EnglishTitle: "Render Whitespace", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.stickyScroll.enabled",
            Title: "粘性滚动",
            Description: "在编辑器顶部显示嵌套的当前作用域。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor", EnglishTitle: "Sticky Scroll: Enabled", CategoryPrefix: "Editor"),

        new(
            Key: "editor.stickyScroll.maxLineCount",
            Title: "粘性滚动最大行数",
            Description: "定义要显示的粘性行的最大数量。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Number,
            Minimum: 1, Maximum: 20, Step: 1, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(5),
            CategoryId: "editor", EnglishTitle: "Sticky Scroll: Max Line Count", CategoryPrefix: "Editor"),

        new(
            Key: "editor.bracketPairColorization.enabled",
            Title: "括号对着色",
            Description: "控制是否启用括号对着色。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor", EnglishTitle: "Bracket Pair Colorization: Enabled", CategoryPrefix: "Editor"),

        new(
            Key: "editor.smoothScrolling",
            Title: "平滑滚动",
            Description: "控制编辑器是否使用动画滚动。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor", EnglishTitle: "Smooth Scrolling", CategoryPrefix: "Editor"),

        new(
            Key: "editor.codeLens",
            Title: "显示 CodeLens",
            Description: "控制编辑器是否显示 CodeLens 内联引用与操作提示。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor", EnglishTitle: "Code Lens", CategoryPrefix: "Editor"),

        new(
            Key: "editor.inlayHints.enabled",
            Title: "内嵌提示",
            Description: "控制在编辑器中是否启用内嵌提示（参数名、推断类型等）。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("on", "on"),
                new("off", "off"),
                new("offUnlessPressed", "offUnlessPressed"),
                new("onUnlessPressed", "onUnlessPressed"),
            ],
            FallbackDefaultValue: AotJson.Element("on"),
            CategoryId: "editor", EnglishTitle: "Inlay Hints: Enabled", CategoryPrefix: "Editor"),

        new(
            Key: "editor.hover.enabled",
            Title: "启用悬停提示",
            Description: "控制是否在鼠标悬停在符号上时显示悬停提示卡片。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor", EnglishTitle: "Hover: Enabled", CategoryPrefix: "Editor"),

        new(
            Key: "editor.hover.delay",
            Title: "悬停提示延迟",
            Description: "控制显示悬停提示前的延迟时间（毫秒）。",
            Category: "文本编辑器",
            ControlKind: SettingControlKind.Number,
            Minimum: 0, Maximum: 2000, Step: 50, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(300),
            CategoryId: "editor", EnglishTitle: "Hover: Delay", CategoryPrefix: "Editor"),

        // ---- 文本编辑器 / 光标 (editor.cursor) ----
        new(
            Key: "editor.cursorStyle",
            Title: "光标样式",
            Description: "控制编辑器的光标外观样式。",
            Category: "文本编辑器 › 光标",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("line", "line"),
                new("block", "block"),
                new("underline", "underline"),
                new("line-thin", "line-thin"),
                new("block-outline", "block-outline"),
                new("underline-thin", "underline-thin"),
            ],
            FallbackDefaultValue: AotJson.Element("line"),
            CategoryId: "editor.cursor", EnglishTitle: "Cursor Style", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.cursorBlinking",
            Title: "光标闪烁",
            Description: "控制光标动画样式。",
            Category: "文本编辑器 › 光标",
            ControlKind: SettingControlKind.Enum,
            Options: [new("blink", "blink"), new("smooth", "smooth"), new("phase", "phase"), new("expand", "expand"), new("solid", "solid")],
            FallbackDefaultValue: AotJson.Element("blink"),
            CategoryId: "editor.cursor", EnglishTitle: "Cursor Blinking", CategoryPrefix: "Editor"),

        new(
            Key: "editor.cursorSmoothCaretAnimation",
            Title: "平滑光标移动动画",
            Description: "控制是否启用平滑插入符号动画。",
            Category: "文本编辑器 › 光标",
            ControlKind: SettingControlKind.Enum,
            Options: [new("off", "off"), new("explicit", "explicit"), new("on", "on")],
            FallbackDefaultValue: AotJson.Element("off"),
            CategoryId: "editor.cursor", EnglishTitle: "Cursor Smooth Caret Animation", CategoryPrefix: "Editor"),

        // ---- 文本编辑器 / 查找 (editor.find) ----
        new(
            Key: "editor.find.seedSearchStringFromSelection",
            Title: "从选定内容填充查找词",
            Description: "控制是否从编辑器选定内容填充查找小组件中的搜索字符串。",
            Category: "文本编辑器 › 查找",
            ControlKind: SettingControlKind.Enum,
            Options: [new("never", "never"), new("always", "always"), new("selection", "selection")],
            FallbackDefaultValue: AotJson.Element("always"),
            CategoryId: "editor.find", EnglishTitle: "Find: Seed Search String From Selection", CategoryPrefix: "Editor"),

        new(
            Key: "editor.find.autoFindInSelection",
            Title: "自动在选定内容中查找",
            Description: "控制自动开启“在选定内容中查找”的条件。",
            Category: "文本编辑器 › 查找",
            ControlKind: SettingControlKind.Enum,
            Options: [new("never", "never"), new("always", "always"), new("multiline", "multiline")],
            FallbackDefaultValue: AotJson.Element("never"),
            CategoryId: "editor.find", EnglishTitle: "Find: Auto Find In Selection", CategoryPrefix: "Editor"),

        // ---- 文本编辑器 / 字体 (editor.font) ----
        new(
            Key: "editor.fontSize",
            Title: "字体大小",
            Description: "控制编辑器字体大小（像素）。",
            Category: "文本编辑器 › 字体",
            ControlKind: SettingControlKind.Number,
            Minimum: 8, Maximum: 72, Step: 1, IsInteger: false,
            FallbackDefaultValue: AotJson.Element(14),
            CategoryId: "editor.font", EnglishTitle: "Font Size", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.fontFamily",
            Title: "字体系列",
            Description: "控制编辑器使用的字体系列，多个字体使用逗号分隔。",
            Category: "文本编辑器 › 字体",
            ControlKind: SettingControlKind.String,
            FallbackDefaultValue: AotJson.Element(""),
            CategoryId: "editor.font", EnglishTitle: "Font Family", CategoryPrefix: "Editor", IsCommonlyUsed: true,
            Placeholder: "Menlo, Monaco, 'Courier New', monospace",
            InputHint: SettingInputHint.FontFamily),

        new(
            Key: "editor.lineHeight",
            Title: "行高",
            Description: "控制行高（像素）。使用 0 可根据字体大小自动计算行高。",
            Category: "文本编辑器 › 字体",
            ControlKind: SettingControlKind.Number,
            Minimum: 0, Maximum: 100, Step: 1, IsInteger: false,
            FallbackDefaultValue: AotJson.Element(0),
            CategoryId: "editor.font", EnglishTitle: "Line Height", CategoryPrefix: "Editor"),

        new(
            Key: "editor.fontLigatures",
            Title: "字体连字",
            Description: "启用或禁用字体连字（'calt' 和 'liga' 字体特性）。",
            Category: "文本编辑器 › 字体",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "editor.font", EnglishTitle: "Font Ligatures", CategoryPrefix: "Editor"),

        // ---- 文本编辑器 / 格式化 (editor.formatting) ----
        new(
            Key: "editor.formatOnSave",
            Title: "保存时格式化",
            Description: "在保存文件前自动调用可用的语言服务器或本地格式化器格式化文档。",
            Category: "文本编辑器 › 格式化",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "editor.formatting", EnglishTitle: "Format On Save", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "emmet.triggerExpansionOnTab",
            Title: "按 Tab 键展开 Emmet 缩写",
            Description: "启用后，在 HTML/JSX/TSX/XML/CSS 文件中按 Tab 键自动展开 Emmet 缩写。",
            Category: "文本编辑器 › 格式化",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.formatting", EnglishTitle: "Emmet: Trigger Expansion On Tab", CategoryPrefix: "Emmet"),

        new(
            Key: "editor.formatOnPaste",
            Title: "粘贴时格式化",
            Description: "控制编辑器是否自动格式化粘贴的内容。",
            Category: "文本编辑器 › 格式化",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "editor.formatting", EnglishTitle: "Format On Paste", CategoryPrefix: "Editor"),

        new(
            Key: "editor.tabSize",
            Title: "制表符宽度",
            Description: "一个制表符等于的空格数。",
            Category: "文本编辑器 › 格式化",
            ControlKind: SettingControlKind.Number,
            Minimum: 1, Maximum: 16, Step: 1, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(4),
            CategoryId: "editor.formatting", EnglishTitle: "Tab Size", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.insertSpaces",
            Title: "插入空格",
            Description: "按 Tab 键时插入空格而非制表符。",
            Category: "文本编辑器 › 格式化",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.formatting", EnglishTitle: "Insert Spaces", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.detectIndentation",
            Title: "自动检测缩进",
            Description: "控制是否在打开文件时根据文件内容自动检测 Tab Size 和 Insert Spaces。",
            Category: "文本编辑器 › 格式化",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.formatting", EnglishTitle: "Detect Indentation", CategoryPrefix: "Editor"),

        // ---- 文本编辑器 / 差异编辑器 (editor.diffEditor) ----
        new(
            Key: "diffEditor.renderSideBySide",
            Title: "并排显示差异",
            Description: "控制差异编辑器以并排还是内联方式显示差异。",
            Category: "文本编辑器 › 差异编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.diffEditor", EnglishTitle: "Render Side By Side", CategoryPrefix: "Diff Editor"),

        new(
            Key: "diffEditor.ignoreTrimWhitespace",
            Title: "忽略首尾空白差异",
            Description: "启用后，差异编辑器将忽略前导空格或尾随空格中的更改。",
            Category: "文本编辑器 › 差异编辑器",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.diffEditor", EnglishTitle: "Ignore Trim Whitespace", CategoryPrefix: "Diff Editor"),

        new(
            Key: "diffEditor.overviewRulerWidth",
            Title: "差异概览标尺宽度",
            Description: "差异编辑器右侧滚动条变更概览标尺的宽度（像素，10–36），用于展示新增、修改和删除色块。",
            Category: "文本编辑器 › 差异编辑器",
            ControlKind: SettingControlKind.Number,
            FallbackDefaultValue: AotJson.Element(DiffOverviewRuler.DefaultWidthPx),
            Minimum: DiffOverviewRuler.MinWidthPx,
            Maximum: DiffOverviewRuler.MaxWidthPx,
            CategoryId: "editor.diffEditor", EnglishTitle: "Overview Ruler Width", CategoryPrefix: "Diff Editor"),

        // ---- 文本编辑器 / 缩略图 (editor.minimap) ----
        new(
            Key: "editor.minimap.enabled",
            Title: "显示缩略图",
            Description: "控制是否在编辑器右侧显示代码缩略图。",
            Category: "文本编辑器 › 缩略图",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.minimap", EnglishTitle: "Minimap: Enabled", CategoryPrefix: "Editor", IsCommonlyUsed: true),

        new(
            Key: "editor.minimap.scale",
            Title: "缩略图比例",
            Description: "缩略图中绘制内容的比例：1、2 或 3。",
            Category: "文本编辑器 › 缩略图",
            ControlKind: SettingControlKind.Number,
            Minimum: 1, Maximum: 3, Step: 1, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(1),
            CategoryId: "editor.minimap", EnglishTitle: "Minimap: Scale", CategoryPrefix: "Editor"),

        new(
            Key: "editor.minimap.showSlider",
            Title: "显示缩略图滑块",
            Description: "控制何时显示缩略图滑块。",
            Category: "文本编辑器 › 缩略图",
            ControlKind: SettingControlKind.Enum,
            Options: [new("always", "always"), new("mouseover", "mouseover")],
            FallbackDefaultValue: AotJson.Element("always"),
            CategoryId: "editor.minimap", EnglishTitle: "Minimap: Show Slider", CategoryPrefix: "Editor"),

        new(
            Key: "editor.minimap.maxColumn",
            Title: "缩略图最大列宽",
            Description: "限制缩略图的宽度，控制其最多显示的列数。",
            Category: "文本编辑器 › 缩略图",
            ControlKind: SettingControlKind.Number,
            Minimum: 40, Maximum: 240, Step: 10, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(120),
            CategoryId: "editor.minimap", EnglishTitle: "Minimap: Max Column", CategoryPrefix: "Editor"),

        new(
            Key: "editor.minimap.renderCharacters",
            Title: "渲染缩略图字符",
            Description: "呈现某行上的实际字符，而不是色块。",
            Category: "文本编辑器 › 缩略图",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.minimap", EnglishTitle: "Minimap: Render Characters", CategoryPrefix: "Editor"),

        // ---- 文本编辑器 / 建议 (editor.suggest) ----
        new(
            Key: "editor.quickSuggestions",
            Title: "快速建议",
            Description: "控制在键入时是否自动显示建议。",
            Category: "文本编辑器 › 建议",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.suggest", EnglishTitle: "Quick Suggestions", CategoryPrefix: "Editor"),

        new(
            Key: "editor.suggestOnTriggerCharacters",
            Title: "触发字符自动建议",
            Description: "控制在键入触发字符后是否自动显示建议。",
            Category: "文本编辑器 › 建议",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "editor.suggest", EnglishTitle: "Suggest On Trigger Characters", CategoryPrefix: "Editor"),

        new(
            Key: "editor.acceptSuggestionOnEnter",
            Title: "按 Enter 接受建议",
            Description: "控制除了 Tab 以外，是否还可以通过 Enter 键接受建议。",
            Category: "文本编辑器 › 建议",
            ControlKind: SettingControlKind.Enum,
            Options: [new("on", "on"), new("smart", "smart"), new("off", "off")],
            FallbackDefaultValue: AotJson.Element("on"),
            CategoryId: "editor.suggest", EnglishTitle: "Accept Suggestion On Enter", CategoryPrefix: "Editor"),

        // ---- 文本编辑器 / 文件 (editor.files) ----
        new(
            Key: "files.autoSave",
            Title: "自动保存",
            Description: "控制脏编辑器的自动保存触发策略。",
            Category: "文本编辑器 › 文件",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("off", "off（关闭）"),
                new("afterDelay", "afterDelay（延迟后保存）"),
                new("onFocusChange", "onFocusChange（失去焦点时保存）"),
                new("onWindowChange", "onWindowChange（窗口失焦时保存）"),
            ],
            FallbackDefaultValue: AotJson.Element("off"),
            CategoryId: "editor.files", EnglishTitle: "Auto Save", CategoryPrefix: "Files", IsCommonlyUsed: true),

        new(
            Key: "files.autoSaveDelay",
            Title: "自动保存延迟",
            Description: "控制延迟（毫秒），在该延迟后会自动保存包含未保存更改的编辑器。",
            Category: "文本编辑器 › 文件",
            ControlKind: SettingControlKind.Number,
            Minimum: 100, Maximum: 60000, Step: 100, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(1000),
            CategoryId: "editor.files", EnglishTitle: "Auto Save Delay", CategoryPrefix: "Files"),

        new(
            Key: "files.eol",
            Title: "默认行尾字符",
            Description: "默认行尾字符（auto、LF 或 CRLF）。",
            Category: "文本编辑器 › 文件",
            ControlKind: SettingControlKind.Enum,
            Options: [new("auto", "auto（自动）"), new("\n", "LF (\\n)"), new("\r\n", "CRLF (\\r\\n)")],
            FallbackDefaultValue: AotJson.Element("auto"),
            CategoryId: "editor.files", EnglishTitle: "Eol", CategoryPrefix: "Files"),

        new(
            Key: "files.trimTrailingWhitespace",
            Title: "移除行尾空白",
            Description: "启用后在保存文件时自动删除每行末尾多余的空白字符。",
            Category: "文本编辑器 › 文件",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "editor.files", EnglishTitle: "Trim Trailing Whitespace", CategoryPrefix: "Files"),

        new(
            Key: "files.insertFinalNewline",
            Title: "末尾插入换行符",
            Description: "启用后在保存文件时确保文件以换行符结尾。",
            Category: "文本编辑器 › 文件",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "editor.files", EnglishTitle: "Insert Final Newline", CategoryPrefix: "Files"),

        new(
            Key: "files.encoding",
            Title: "默认文件编码",
            Description: "读取和写入文件时使用的默认字符集编码。",
            Category: "文本编辑器 › 文件",
            ControlKind: SettingControlKind.Enum,
            Options: [new("utf8", "utf8"), new("utf8bom", "utf8bom"), new("utf16le", "utf16le"), new("utf16be", "utf16be")],
            FallbackDefaultValue: AotJson.Element("utf8"),
            CategoryId: "editor.files", EnglishTitle: "Encoding", CategoryPrefix: "Files"),

        // ---- 工作台 (workbench) ----
        new(
            Key: "workbench.colorTheme",
            Title: "颜色主题",
            Description: "指定工作台使用的配色主题名称。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("Default Dark Modern", "Default Dark Modern"),
                new("Default Dark+", "Default Dark+"),
                new("One Dark Pro", "One Dark Pro"),
                new("GitHub Dark Default", "GitHub Dark Default"),
                new("Tokyo Night", "Tokyo Night"),
                new("Catppuccin Mocha", "Catppuccin Mocha"),
                new("Monokai Pro", "Monokai Pro"),
                new("Default Light Modern", "Default Light Modern"),
                new("Default High Contrast", "Default High Contrast"),
            ],
            FallbackDefaultValue: AotJson.Element("Default Dark Modern"),
            CategoryId: "workbench.appearance", EnglishTitle: "Color Theme", CategoryPrefix: "Workbench", IsCommonlyUsed: true),

        new(
            Key: "zenMode.centerLayout",
            Title: "禅模式: 居中布局",
            Description: "进入禅模式时自动启用居中编辑器布局。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "workbench.appearance", EnglishTitle: "Zen Mode: Center Layout", CategoryPrefix: "Zen Mode"),

        new(
            Key: "zenMode.hideStatusBar",
            Title: "禅模式: 隐藏状态栏",
            Description: "进入禅模式时自动隐藏底部状态栏。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "workbench.appearance", EnglishTitle: "Zen Mode: Hide Status Bar", CategoryPrefix: "Zen Mode"),

        new(
            Key: "workbench.layoutDensity",
            Title: "布局密度",
            Description: "控制工作台界面的控件间距与布局密度（紧凑 / 默认 / 宽松）。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Enum,
            Options: [new("compact", "compact（紧凑）"), new("default", "default（默认）"), new("comfortable", "comfortable（宽松）")],
            FallbackDefaultValue: AotJson.Element("compact"),
            AllowsWorkspaceScope: false,
            CategoryId: "workbench.appearance", EnglishTitle: "Layout Density", CategoryPrefix: "Workbench", IsCommonlyUsed: true),

        new(
            Key: "workbench.startupEditor",
            Title: "启动编辑器",
            Description: "控制在启动时显示的默认页面（若未恢复上一个会话）。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Enum,
            Options: [new("welcomePage", "welcomePage（欢迎页）"), new("none", "none（空白）"), new("readme", "readme（README 文件）")],
            FallbackDefaultValue: AotJson.Element("welcomePage"),
            AllowsWorkspaceScope: false,
            CategoryId: "workbench.appearance", EnglishTitle: "Startup Editor", CategoryPrefix: "Workbench"),

        new(
            Key: "workbench.statusBar.visible",
            Title: "显示状态栏",
            Description: "控制工作台底部状态栏的可见性。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "workbench.appearance", EnglishTitle: "Status Bar: Visible", CategoryPrefix: "Workbench"),

        new(
            Key: "workbench.editor.showTabs",
            Title: "显示编辑器标签页",
            Description: "控制打开的编辑器标签页栏的显示方式（multiple / single / none）。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("multiple", "multiple（多标签）"),
                new("single", "single（仅活动标签）"),
                new("none", "none（隐藏标签栏）"),
            ],
            FallbackDefaultValue: AotJson.Element("multiple"),
            CategoryId: "workbench.appearance", EnglishTitle: "Editor: Show Tabs", CategoryPrefix: "Workbench"),

        new(
            Key: "workbench.editor.enablePreview",
            Title: "启用预览标签页",
            Description: "控制资源管理器单击文件时是否以斜体预览标签页打开；双击、编辑或固定后自动转为常驻标签页。",
            Category: "工作台 › 外观",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "workbench.appearance", EnglishTitle: "Editor: Enable Preview", CategoryPrefix: "Workbench"),

        new(
            Key: "breadcrumbs.enabled",
            Title: "启用导航痕迹",
            Description: "启用或禁用编辑器顶部的导航痕迹（面包屑）。",
            Category: "工作台 › 导航痕迹",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "workbench.breadcrumbs", EnglishTitle: "Enabled", CategoryPrefix: "Breadcrumbs"),

        new(
            Key: "workbench.settings.editor",
            Title: "默认设置编辑器",
            Description: "确定默认使用图形界面还是 JSON 文本编辑器打开设置。",
            Category: "工作台 › 设置编辑器",
            ControlKind: SettingControlKind.Enum,
            Options: [new("ui", "ui（可视化编辑器）"), new("json", "json（settings.json）")],
            FallbackDefaultValue: AotJson.Element("ui"),
            CategoryId: "workbench.settings", EnglishTitle: "Settings: Editor", CategoryPrefix: "Workbench"),

        new(
            Key: "workbench.settings.openMode",
            Title: "设置打开方式",
            Description: "控制打开设置时默认使用居中悬浮模态窗口还是编辑器标签页。",
            Category: "工作台 › 设置编辑器",
            ControlKind: SettingControlKind.Enum,
            Options: [new("modal", "modal（悬浮模态窗口）"), new("tab", "tab（编辑器标签页）")],
            FallbackDefaultValue: AotJson.Element("modal"),
            AllowsWorkspaceScope: false,
            CategoryId: "workbench.settings", EnglishTitle: "Settings: Open Mode", CategoryPrefix: "Workbench"),

        // ---- 窗口 (window) ----
        new(
            Key: "window.restoreWindows",
            Title: "恢复窗口策略",
            Description: "控制重新启动后重新打开窗口的方式。",
            Category: "窗口",
            ControlKind: SettingControlKind.Enum,
            Options: [new("preserve", "preserve"), new("all", "all"), new("folders", "folders"), new("one", "one"), new("none", "none")],
            FallbackDefaultValue: AotJson.Element("all"),
            AllowsWorkspaceScope: false,
            CategoryId: "window", EnglishTitle: "Restore Windows", CategoryPrefix: "Window"),

        new(
            Key: "window.zoomLevel",
            Title: "窗口缩放级别",
            Description: "调整窗口的原始缩放级别（-3 至 3）。",
            Category: "窗口",
            ControlKind: SettingControlKind.Number,
            Minimum: -3, Maximum: 3, Step: 0.5, IsInteger: false,
            FallbackDefaultValue: AotJson.Element(0),
            CategoryId: "window", EnglishTitle: "Zoom Level", CategoryPrefix: "Window"),

        // ---- 功能 (features) ----
        new(
            Key: "terminal.integrated.fontSize",
            Title: "终端字体大小",
            Description: "控制集成终端的字体大小（像素）。",
            Category: "功能 › 终端",
            ControlKind: SettingControlKind.Number,
            Minimum: 8, Maximum: 36, Step: 1, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(13),
            CategoryId: "features.terminal", EnglishTitle: "Integrated: Font Size", CategoryPrefix: "Terminal"),

        new(
            Key: "terminal.integrated.fontFamily",
            Title: "终端字体系列",
            Description: "控制集成终端的字体系列，多个字体使用逗号分隔。留空时使用编辑器默认等宽字体。",
            Category: "功能 › 终端",
            ControlKind: SettingControlKind.String,
            FallbackDefaultValue: AotJson.Element(""),
            CategoryId: "features.terminal", EnglishTitle: "Integrated: Font Family", CategoryPrefix: "Terminal",
            Placeholder: "'JetBrains Mono', Menlo, monospace",
            InputHint: SettingInputHint.FontFamily),

        new(
            Key: "terminal.integrated.cursorStyle",
            Title: "终端光标样式",
            Description: "控制集成终端的光标样式。",
            Category: "功能 › 终端",
            ControlKind: SettingControlKind.Enum,
            Options: [new("block", "block"), new("line", "line"), new("underline", "underline")],
            FallbackDefaultValue: AotJson.Element("block"),
            CategoryId: "features.terminal", EnglishTitle: "Integrated: Cursor Style", CategoryPrefix: "Terminal"),

        new(
            Key: "terminal.integrated.cursorBlinking",
            Title: "终端光标闪烁",
            Description: "控制集成终端光标是否闪烁。",
            Category: "功能 › 终端",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "features.terminal", EnglishTitle: "Integrated: Cursor Blinking", CategoryPrefix: "Terminal"),

        new(
            Key: "terminal.integrated.scrollback",
            Title: "终端回滚行数",
            Description: "控制集成终端在其缓冲区中保留的最大行数。",
            Category: "功能 › 终端",
            ControlKind: SettingControlKind.Number,
            Minimum: 100, Maximum: 50000, Step: 100, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(1000),
            CategoryId: "features.terminal", EnglishTitle: "Integrated: Scrollback", CategoryPrefix: "Terminal"),

        new(
            Key: "debug.saveBeforeStart",
            Title: "启动调试前保存",
            Description: "控制在启动调试会话之前要保存哪些编辑器。",
            Category: "功能 › 调试",
            ControlKind: SettingControlKind.Enum,
            Options:
            [
                new("allEditorsInActiveGroup", "allEditorsInActiveGroup"),
                new("nonUntitledEditorsInActiveGroup", "nonUntitledEditorsInActiveGroup"),
                new("none", "none"),
            ],
            FallbackDefaultValue: AotJson.Element("allEditorsInActiveGroup"),
            CategoryId: "features.debug", EnglishTitle: "Save Before Start", CategoryPrefix: "Debug"),

        new(
            Key: "debug.inlineValues",
            Title: "内联显示调试变量值",
            Description: "在调试期间在编辑器中内联显示变量值。",
            Category: "功能 › 调试",
            ControlKind: SettingControlKind.Enum,
            Options: [new("auto", "auto"), new("on", "on"), new("off", "off")],
            FallbackDefaultValue: AotJson.Element("auto"),
            CategoryId: "features.debug", EnglishTitle: "Inline Values", CategoryPrefix: "Debug"),

        new(
            Key: "search.followSymlinks",
            Title: "搜索跟踪符号链接",
            Description: "控制在工作区搜索时是否跟踪符号链接。",
            Category: "功能 › 搜索",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "features.search", EnglishTitle: "Follow Symlinks", CategoryPrefix: "Search"),

        new(
            Key: "search.useIgnoreFiles",
            Title: "使用忽略文件",
            Description: "控制在搜索文件时是否遵守 .gitignore 和 .ignore 规则。",
            Category: "功能 › 搜索",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "features.search", EnglishTitle: "Use Ignore Files", CategoryPrefix: "Search"),

        new(
            Key: "search.smartCase",
            Title: "智能大小写搜索",
            Description: "如果模式全部为小写，则不区分大小写地搜索；否则区分大小写地搜索。",
            Category: "功能 › 搜索",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "features.search", EnglishTitle: "Smart Case", CategoryPrefix: "Search"),

        new(
            Key: "git.enabled",
            Title: "启用 Git 集成",
            Description: "是否启用内置 Git 源代码管理集成。",
            Category: "功能 › 源代码管理",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "features.git", EnglishTitle: "Enabled", CategoryPrefix: "Git"),

        new(
            Key: "git.autofetch",
            Title: "自动拉取远程变更",
            Description: "启用后，定期从当前 Git 仓库的远程仓库获取更改。",
            Category: "功能 › 源代码管理",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(false),
            CategoryId: "features.git", EnglishTitle: "Autofetch", CategoryPrefix: "Git"),

        new(
            Key: "git.inlineBlame.enabled",
            Title: "启用行内 Git Blame 注释",
            Description: "在当前光标所在行的行尾内联显示 Git 提交作者、时间与摘要信息。",
            Category: "功能 › 源代码管理",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "features.git", EnglishTitle: "Inline Blame", CategoryPrefix: "Git"),

        new(
            Key: "git.repositoryScanMaxDepth",
            Title: "仓库扫描最大深度",
            Description: "控制打开工作区时扫描子目录中 Git 仓库的最大深度（0 表示仅检测当前目录，-1 表示深度递归扫描）。",
            Category: "功能 › 源代码管理",
            ControlKind: SettingControlKind.Number,
            Minimum: -1, Maximum: 20, Step: 1, IsInteger: true,
            FallbackDefaultValue: AotJson.Element(1),
            CategoryId: "features.git", EnglishTitle: "Repository Scan Max Depth", CategoryPrefix: "Git"),

        new(
            Key: "problems.autoReveal",
            Title: "自动定位当前文件问题",
            Description: "控制打开文件时问题视图是否自动显示该文件的问题。",
            Category: "功能 › 问题",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            CategoryId: "features.problems", EnglishTitle: "Auto Reveal", CategoryPrefix: "Problems"),

        // ---- 应用程序 (application) ----
        new(
            Key: "update.mode",
            Title: "更新模式",
            Description: "配置是否接收自动更新（default：自动检查并后台下载；start：仅启动时检查；manual：仅手动检查；none：禁用）。",
            Category: "应用程序",
            ControlKind: SettingControlKind.Enum,
            Options: [new("default", "default"), new("start", "start"), new("manual", "manual"), new("none", "none")],
            FallbackDefaultValue: AotJson.Element("default"),
            AllowsWorkspaceScope: false,
            CategoryId: "application", EnglishTitle: "Mode", CategoryPrefix: "Update"),

        new(
            Key: "update.channel",
            Title: "更新通道",
            Description: "选择更新发布通道（stable：正式版；prerelease：包含预览版）。",
            Category: "应用程序",
            ControlKind: SettingControlKind.Enum,
            Options: [new("stable", "stable"), new("prerelease", "prerelease")],
            FallbackDefaultValue: AotJson.Element("stable"),
            AllowsWorkspaceScope: false,
            CategoryId: "application", EnglishTitle: "Channel", CategoryPrefix: "Update"),

        new(
            Key: "update.showReleaseNotes",
            Title: "显示发行说明",
            Description: "更新到新版本后自动提示查看发行说明。",
            Category: "应用程序",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            AllowsWorkspaceScope: false,
            CategoryId: "application", EnglishTitle: "Show Release Notes", CategoryPrefix: "Update"),

        new(
            Key: "update.feedUrl",
            Title: "自定义更新源 URL",
            Description: "可选的自定义更新源 URL（GitHub Releases API 或 update-manifest.json 地址，留空则使用官方 GitHub Releases）。",
            Category: "应用程序",
            ControlKind: SettingControlKind.String,
            FallbackDefaultValue: AotJson.Element(""),
            AllowsWorkspaceScope: false,
            CategoryId: "application", EnglishTitle: "Feed URL", CategoryPrefix: "Update"),

        new(
            Key: "telemetry.telemetryLevel",
            Title: "遥测级别",
            Description: "控制发送给应用程序维护者的遥测数据级别。",
            Category: "应用程序",
            ControlKind: SettingControlKind.Enum,
            Options: [new("off", "off"), new("error", "error"), new("crash", "crash"), new("all", "all")],
            FallbackDefaultValue: AotJson.Element("off"),
            AllowsWorkspaceScope: false,
            CategoryId: "application", EnglishTitle: "Telemetry Level", CategoryPrefix: "Telemetry"),

        // ---- 安全性 (security) ----
        new(
            Key: "security.workspace.trust.enabled",
            Title: "启用工作区信任",
            Description: "控制是否启用工作区信任。如果禁用，则默认信任所有工作区。",
            Category: "安全性",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            AllowsWorkspaceScope: false,
            CategoryId: "security", EnglishTitle: "Workspace Trust: Enabled", CategoryPrefix: "Security"),

        new(
            Key: "security.workspace.trust.startupPrompt",
            Title: "工作区信任启动提示",
            Description: "控制打开新工作区时何时显示工作区信任启动提示。",
            Category: "安全性",
            ControlKind: SettingControlKind.Enum,
            Options: [new("always", "always"), new("once", "once"), new("never", "never")],
            FallbackDefaultValue: AotJson.Element("once"),
            AllowsWorkspaceScope: false,
            CategoryId: "security", EnglishTitle: "Workspace Trust: Startup Prompt", CategoryPrefix: "Security"),

        // ---- 扩展 (extensions) ----
        new(
            Key: "extensions.autoUpdate",
            Title: "自动更新扩展",
            Description: "控制扩展的自动更新行为。",
            Category: "扩展",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            AllowsWorkspaceScope: false,
            CategoryId: "extensions", EnglishTitle: "Auto Update", CategoryPrefix: "Extensions"),

        new(
            Key: "extensions.autoCheckUpdates",
            Title: "自动检查扩展更新",
            Description: "启用后，自动检查已安装的扩展是否有新版本。",
            Category: "扩展",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            AllowsWorkspaceScope: false,
            CategoryId: "extensions", EnglishTitle: "Auto Check Updates", CategoryPrefix: "Extensions"),

        new(
            Key: "extensions.native.enabled",
            Title: "原生扩展宿主",
            Description: "为提供原生（C# NativeAOT）入口的扩展使用独立原生宿主运行；关闭后双入口扩展改用 Node 宿主。",
            Category: "扩展",
            ControlKind: SettingControlKind.Boolean,
            FallbackDefaultValue: AotJson.Element(true),
            AllowsWorkspaceScope: false,
            CategoryId: "extensions", EnglishTitle: "Native: Enabled", CategoryPrefix: "Extensions"),

        new(
            Key: "awacode.extensions.openVsxUrl",
            Title: "Open VSX 注册表地址",
            Description: "指定 Open VSX 扩展市场服务的基础 URL（仅用户级生效）。",
            Category: "扩展",
            ControlKind: SettingControlKind.String,
            FallbackDefaultValue: AotJson.Element("https://open-vsx.org"),
            AllowsWorkspaceScope: false,
            CategoryId: "extensions", EnglishTitle: "Open VSX Registry URL", CategoryPrefix: "AwA.Code"),

        new(
            Key: "awacode.extensions.officialFeedUrl",
            Title: "官方插件源地址",
            Description: "可选的官方扩展目录 URL（GitHub Releases API 或 catalog.json，留空则使用 AwAUI/AwA.Extensions 官方 GitHub Releases，仅用户级生效）。",
            Category: "扩展",
            ControlKind: SettingControlKind.String,
            FallbackDefaultValue: AotJson.Element(""),
            AllowsWorkspaceScope: false,
            CategoryId: "extensions", EnglishTitle: "Official Extensions Feed URL", CategoryPrefix: "AwA.Code"),

        new(
            Key: "awacode.motion.level",
            Title: "界面动效级别",
            Description: "控制界面过渡动效与弹簧动画的强度级别（full / reduced / off）。",
            Category: "扩展",
            ControlKind: SettingControlKind.Enum,
            Options: [new("full", "full（完整动效）"), new("reduced", "reduced（精简动效）"), new("off", "off（关闭动效）")],
            FallbackDefaultValue: AotJson.Element("full"),
            AllowsWorkspaceScope: false,
            CategoryId: "extensions", EnglishTitle: "Motion Level", CategoryPrefix: "AwA.Code"),
    ];
}
