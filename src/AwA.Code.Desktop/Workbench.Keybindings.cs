using System.Text.Json;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Desktop.Configuration;
using FoundationDiagnosticSeverity = AwA.Code.Core.Foundation.DiagnosticSeverity;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private long nextKeybindingsRevision;

    /// <summary>
    /// Canonical user keybindings override path inside the active profile directory.
    /// </summary>
    public string UserKeybindingsFilePath => Path.Combine(ProfileDirectory, UserKeybindingsConstants.FileName);

    /// <summary>
    /// Current immutable snapshot of active user keybindings overrides.
    /// </summary>
    public UserKeybindingsSnapshot UserKeybindingsSnapshot => CommandService.UserKeybindings.Snapshot;

    /// <summary>
    /// Result of the most recent user keybindings apply/reload/clear operation.
    /// </summary>
    public UserKeybindingsApplyResult LastUserKeybindingsApplyResult => CommandService.UserKeybindings.LastApplyResult;

    /// <summary>
    /// Diagnostics from the most recent user keybindings parse/apply operation (never contains raw file text or paths).
    /// </summary>
    public IReadOnlyList<CommandDiagnostic> UserKeybindingsDiagnostics => CommandService.UserKeybindings.Snapshot.LastDiagnostics;

    /// <summary>
    /// Applies user <c>keybindings.json</c> JSONC content atomically.
    /// Pass <c>null</c> when the file is absent or deleted to restore default and extension keybindings.
    /// Syntax errors or non-array roots preserve the previous valid snapshot untouched.
    /// </summary>
    public UserKeybindingsApplyResult ApplyUserKeybindingsJson(string? jsoncText)
    {
        var result = CommandService.UserKeybindings.ApplyJsonc(jsoncText);
        RecordUserKeybindingsApplyDiagnostic(result);
        return result;
    }

    /// <summary>
    /// Direct adapter entry called by P1-A's <see cref="ProfileKeybindingsWatcher"/> on initial load and hot-reload.
    /// </summary>
    internal UserKeybindingsApplyResult ApplyUserKeybindingsFileChange(UserKeybindingsFileChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return ApplyUserKeybindingsJson(change.Exists ? change.RawJsoncContent : null);
    }

    /// <summary>
    /// Reads and applies <c>profile/keybindings.json</c> (or an explicit path) on demand.
    /// Never creates or modifies the file; missing files clear user overrides back to defaults.
    /// </summary>
    public UserKeybindingsApplyResult ReloadUserKeybindingsFromDisk(string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? UserKeybindingsFilePath : filePath;
        var result = CommandService.UserKeybindings.ReloadFromFile(path);
        RecordUserKeybindingsApplyDiagnostic(result);
        return result;
    }

    /// <summary>
    /// Updates <c>config.*</c> context keys used by <c>when</c> clauses and refreshes reactive command UI.
    /// </summary>
    public void ApplyConfigurationContextKeys(IReadOnlyDictionary<string, ContextValue> configValues)
        => CommandService.ApplyConfigurationContextKeys(configValues);

    /// <summary>
    /// Updates <c>config.*</c> context keys from resolved JSON configuration elements.
    /// </summary>
    public void ApplyConfigurationContextKeys(IReadOnlyDictionary<string, JsonElement> configValues)
        => CommandService.ApplyConfigurationContextKeys(configValues);

    /// <summary>
    /// Updates <c>config.*</c> context keys from typed configuration values.
    /// </summary>
    public void ApplyConfigurationContextKeys(IReadOnlyDictionary<string, object?> configValues)
        => CommandService.ApplyConfigurationContextKeys(configValues);

    /// <summary>
    /// Projects a resolved <see cref="ConfigurationSnapshot"/> from Core Configuration into <c>config.*</c> context keys.
    /// </summary>
    public void ApplyConfigurationSnapshot(
        ConfigurationSnapshot snapshot,
        Uri? resource = null,
        string? languageId = null)
        => CommandService.ApplyConfigurationSnapshot(snapshot, resource, languageId);

    /// <summary>
    /// Returns the currently effective primary shortcut label for <paramref name="commandId"/> under the live UI context.
    /// Reflects user overrides, <c>-command</c> removals, empty-command unbinds, and shadowing.
    /// </summary>
    public string? GetEffectiveCommandShortcut(string commandId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        var svc = CommandService;
        svc.SyncContributions();
        var ctx = uiDispatcher.CheckAccess()
            ? svc.CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false)
            : (IContextKeyLookup)svc.ContextScope;
        return svc.GetPrimaryShortcutLabel(commandId, ctx);
    }

    internal void NotifyKeybindingsChanged()
    {
        var next = Interlocked.Increment(ref nextKeybindingsRevision);
        if (uiDispatcher.CheckAccess())
        {
            keybindingsRevision.Value = next;
        }
        else
        {
            Post(() => keybindingsRevision.Value = next);
        }
    }

    private void RecordUserKeybindingsApplyDiagnostic(UserKeybindingsApplyResult result)
    {
        var eventName = result.ClearedToDefaults
            ? "keybindings.user_cleared"
            : result.Applied
                ? "keybindings.user_applied"
                : "keybindings.user_preserved_on_error";

        var severity = result.PreservedPreviousSnapshot
            ? FoundationDiagnosticSeverity.Warning
            : result.Diagnostics.Any(static d => d.Severity == CommandDiagnosticSeverity.Error)
                ? FoundationDiagnosticSeverity.Warning
                : FoundationDiagnosticSeverity.Info;

        string? errorKind = result.Diagnostics.Count > 0 ? result.Diagnostics[0].Code.ToString() : null;

        Diagnostics.RecordEvent(
            DiagnosticCategories.Commands,
            eventName,
            severity,
            scopeId: WindowId.Value,
            epoch: WorkspaceEpoch,
            errorKind: errorKind,
            anonymousTargetId: UserKeybindingsConstants.OwnerId,
            count: result.ActiveRuleCount);
    }
}
