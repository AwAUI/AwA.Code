using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Debug;

/// <summary>
/// Workspace-owned breakpoint intent anchored to a canonicalized file path and 1-based line number.
/// </summary>
public sealed record WorkspaceBreakpoint(
    string Id,
    string FilePath,
    int Line,
    int? Column = null,
    bool Enabled = true,
    string? Condition = null,
    string? HitCondition = null,
    string? LogMessage = null)
{
    public DapSourceBreakpoint ToProtocolBreakpoint() =>
        new(Line, Column, Condition, HitCondition, LogMessage);
}

/// <summary>
/// Combined projection of a workspace breakpoint intent together with session-isolated adapter verification state.
/// Multiple split editors displaying the same document observe identical projections.
/// </summary>
public sealed record BreakpointProjection(
    WorkspaceBreakpoint Intent,
    bool? IsVerified,
    int? VerifiedLine,
    int? AdapterBreakpointId,
    string? VerificationMessage,
    DebugSessionId? SessionId);

public enum BreakpointChangeKind
{
    IntentsChanged = 0,
    VerificationChanged = 1,
    Cleared = 2,
}

public sealed record BreakpointStoreChangedEventArgs(
    IReadOnlyList<string> AffectedFiles,
    BreakpointChangeKind Kind,
    DebugSessionId? SessionId = null);

/// <summary>
/// Thread-safe, workspace-owned breakpoint store grouped by canonical real file path / URI,
/// paired with session-isolated verification projections so multiple split editors show identical
/// breakpoint intent and live adapter verification state without sessions interfering with each other.
/// </summary>
public sealed class BreakpointStore
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly Lock gate = new();
    private readonly Dictionary<string, List<WorkspaceBreakpoint>> intentsByFile = new(PathComparer);
    private readonly Dictionary<DebugSessionId, Dictionary<string, IReadOnlyList<DapVerifiedBreakpoint>>> verificationBySession = new();
    private readonly List<string> enabledExceptionFilters = [];
    private long nextBreakpointSequence;

    /// <summary>
    /// Raised when workspace breakpoint intents are added, updated, toggled, enabled/disabled, or cleared.
    /// </summary>
    public event Action<BreakpointStoreChangedEventArgs>? BreakpointsChanged;

    /// <summary>
    /// Raised when session-isolated adapter verification states change or are cleared.
    /// </summary>
    public event Action<BreakpointStoreChangedEventArgs>? VerificationChanged;

    /// <summary>
    /// Raised when enabled exception breakpoint filter IDs change (e.g., <c>raised</c>, <c>uncaught</c>, <c>userUnhandled</c>).
    /// </summary>
    public event Action<IReadOnlyList<string>>? ExceptionFiltersChanged;

    /// <summary>
    /// Normalizes a filesystem path or <c>file://</c> URI to a canonical real filesystem path key.
    /// </summary>
    public static string NormalizeSourceKey(string filePathOrUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePathOrUri);
        var trimmed = filePathOrUri.Trim();

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
            trimmed = uri.LocalPath;

        return LanguageServerConfigParser.NormalizePathWithRealTarget(trimmed);
    }

    public WorkspaceBreakpoint? ToggleBreakpoint(string filePathOrUri, int line, int? column = null)
    {
        ValidateLine(line);
        var key = NormalizeSourceKey(filePathOrUri);
        WorkspaceBreakpoint? result;

        lock (gate)
        {
            if (intentsByFile.TryGetValue(key, out var list))
            {
                int existingIndex = FindBreakpointIndex(list, line, column);
                if (existingIndex >= 0)
                {
                    list.RemoveAt(existingIndex);
                    if (list.Count == 0)
                        intentsByFile.Remove(key);
                    result = null;
                }
                else
                {
                    result = CreateBreakpointLocked(key, line, enabled: true, column, null, null, null);
                    list.Add(result);
                    SortBreakpoints(list);
                }
            }
            else
            {
                result = CreateBreakpointLocked(key, line, enabled: true, column, null, null, null);
                intentsByFile[key] = [result];
            }
        }

        RaiseBreakpointsChanged([key], BreakpointChangeKind.IntentsChanged);
        return result;
    }

    public WorkspaceBreakpoint AddOrUpdateBreakpoint(
        string filePathOrUri,
        int line,
        bool enabled = true,
        int? column = null,
        string? condition = null,
        string? hitCondition = null,
        string? logMessage = null)
    {
        ValidateLine(line);
        var key = NormalizeSourceKey(filePathOrUri);
        WorkspaceBreakpoint updated;

        lock (gate)
        {
            if (!intentsByFile.TryGetValue(key, out var list))
            {
                list = [];
                intentsByFile[key] = list;
            }

            int existingIndex = FindBreakpointIndex(list, line, column);
            if (existingIndex >= 0)
            {
                var existing = list[existingIndex];
                updated = existing with
                {
                    Column = column ?? existing.Column,
                    Enabled = enabled,
                    Condition = condition,
                    HitCondition = hitCondition,
                    LogMessage = logMessage,
                };
                list[existingIndex] = updated;
            }
            else
            {
                updated = CreateBreakpointLocked(key, line, enabled, column, condition, hitCondition, logMessage);
                list.Add(updated);
            }

            SortBreakpoints(list);
        }

        RaiseBreakpointsChanged([key], BreakpointChangeKind.IntentsChanged);
        return updated;
    }

    public bool RemoveBreakpoint(string filePathOrUri, int line, int? column = null)
    {
        ValidateLine(line);
        var key = NormalizeSourceKey(filePathOrUri);
        bool removed = false;

        lock (gate)
        {
            if (intentsByFile.TryGetValue(key, out var list))
            {
                int index = FindBreakpointIndex(list, line, column);
                if (index >= 0)
                {
                    list.RemoveAt(index);
                    if (list.Count == 0)
                        intentsByFile.Remove(key);
                    removed = true;
                }
            }
        }

        if (removed)
            RaiseBreakpointsChanged([key], BreakpointChangeKind.IntentsChanged);

        return removed;
    }

    public bool RemoveBreakpointById(string breakpointId)
    {
        if (string.IsNullOrWhiteSpace(breakpointId))
            return false;

        string? affectedFile = null;
        lock (gate)
        {
            foreach (var (file, list) in intentsByFile)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i].Id, breakpointId, StringComparison.Ordinal))
                    {
                        list.RemoveAt(i);
                        if (list.Count == 0)
                            intentsByFile.Remove(file);
                        affectedFile = file;
                        break;
                    }
                }
                if (affectedFile is not null)
                    break;
            }
        }

        if (affectedFile is not null)
        {
            RaiseBreakpointsChanged([affectedFile], BreakpointChangeKind.IntentsChanged);
            return true;
        }

        return false;
    }

    public bool SetBreakpointEnabled(string filePathOrUri, int line, bool enabled, int? column = null)
    {
        ValidateLine(line);
        var key = NormalizeSourceKey(filePathOrUri);
        bool changed = false;

        lock (gate)
        {
            if (intentsByFile.TryGetValue(key, out var list))
            {
                int index = FindBreakpointIndex(list, line, column);
                if (index >= 0 && list[index].Enabled != enabled)
                {
                    list[index] = list[index] with { Enabled = enabled };
                    changed = true;
                }
            }
        }

        if (changed)
            RaiseBreakpointsChanged([key], BreakpointChangeKind.IntentsChanged);

        return changed;
    }

    public bool SetBreakpointEnabledById(string breakpointId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(breakpointId))
            return false;

        string? affectedFile = null;
        lock (gate)
        {
            foreach (var (file, list) in intentsByFile)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i].Id, breakpointId, StringComparison.Ordinal))
                    {
                        if (list[i].Enabled == enabled)
                            return false;
                        list[i] = list[i] with { Enabled = enabled };
                        affectedFile = file;
                        break;
                    }
                }
                if (affectedFile is not null)
                    break;
            }
        }

        if (affectedFile is not null)
        {
            RaiseBreakpointsChanged([affectedFile], BreakpointChangeKind.IntentsChanged);
            return true;
        }

        return false;
    }

    public WorkspaceBreakpoint? SetBreakpointDetails(
        string filePath,
        int line,
        string? condition,
        string? hitCondition,
        string? logMessage,
        bool? enabled = null)
    {
        ValidateLine(line);
        var key = NormalizeSourceKey(filePath);
        string? normalizedCondition = string.IsNullOrWhiteSpace(condition) ? null : condition.Trim();
        string? normalizedHitCondition = string.IsNullOrWhiteSpace(hitCondition) ? null : hitCondition.Trim();
        string? normalizedLogMessage = string.IsNullOrEmpty(logMessage) ? null : logMessage;
        WorkspaceBreakpoint? updated = null;

        lock (gate)
        {
            if (intentsByFile.TryGetValue(key, out var list))
            {
                int index = FindBreakpointIndex(list, line, column: null);
                if (index >= 0)
                {
                    var existing = list[index];
                    updated = existing with
                    {
                        Enabled = enabled ?? existing.Enabled,
                        Condition = normalizedCondition,
                        HitCondition = normalizedHitCondition,
                        LogMessage = normalizedLogMessage,
                    };
                    list[index] = updated;
                }
            }
        }

        if (updated is not null)
            RaiseBreakpointsChanged([key], BreakpointChangeKind.IntentsChanged);

        return updated;
    }

    public bool SetExceptionFilterEnabled(string filterId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        var normalized = filterId.Trim();
        bool changed = false;
        string[]? snapshot = null;

        lock (gate)
        {
            int existingIndex = -1;
            for (int i = 0; i < enabledExceptionFilters.Count; i++)
            {
                if (string.Equals(enabledExceptionFilters[i], normalized, StringComparison.Ordinal))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (enabled && existingIndex < 0)
            {
                enabledExceptionFilters.Add(normalized);
                changed = true;
            }
            else if (!enabled && existingIndex >= 0)
            {
                enabledExceptionFilters.RemoveAt(existingIndex);
                changed = true;
            }

            if (changed)
                snapshot = enabledExceptionFilters.ToArray();
        }

        if (changed && snapshot is not null)
            ExceptionFiltersChanged?.Invoke(snapshot);

        return changed;
    }

    public IReadOnlyList<string> GetEnabledExceptionFilters()
    {
        lock (gate)
            return enabledExceptionFilters.Count == 0 ? [] : enabledExceptionFilters.ToArray();
    }

    public IReadOnlyList<string> SetAllBreakpointsEnabled(bool enabled)
    {
        List<string>? affected = null;

        lock (gate)
        {
            foreach (var (file, list) in intentsByFile)
            {
                bool fileChanged = false;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Enabled != enabled)
                    {
                        list[i] = list[i] with { Enabled = enabled };
                        fileChanged = true;
                    }
                }

                if (fileChanged)
                {
                    affected ??= [];
                    affected.Add(file);
                }
            }
        }

        if (affected is { Count: > 0 })
        {
            var affectedArray = affected.ToArray();
            RaiseBreakpointsChanged(affectedArray, BreakpointChangeKind.IntentsChanged);
            return affectedArray;
        }

        return [];
    }

    public IReadOnlyList<string> RemoveAllBreakpoints() => ClearAll();

    public IReadOnlyList<string> ClearAll()
    {
        string[] affected;
        lock (gate)
        {
            if (intentsByFile.Count == 0)
                return [];
            affected = [.. intentsByFile.Keys];
            intentsByFile.Clear();
        }

        RaiseBreakpointsChanged(affected, BreakpointChangeKind.Cleared);
        return affected;
    }

    /// <summary>
    /// Serializes all workspace breakpoints and enabled exception filters to reflection-free UTF-8 JSON.
    /// </summary>
    public string SerializeToJson()
    {
        KeyValuePair<string, WorkspaceBreakpoint[]>[] fileSnapshots;
        string[] filterSnapshot;

        lock (gate)
        {
            fileSnapshots = new KeyValuePair<string, WorkspaceBreakpoint[]>[intentsByFile.Count];
            int idx = 0;
            foreach (var (file, list) in intentsByFile)
                fileSnapshots[idx++] = new KeyValuePair<string, WorkspaceBreakpoint[]>(file, list.ToArray());
            Array.Sort(fileSnapshots, static (a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));
            filterSnapshot = enabledExceptionFilters.ToArray();
        }

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);

            writer.WriteStartArray("breakpoints");
            for (int i = 0; i < fileSnapshots.Length; i++)
            {
                var bps = fileSnapshots[i].Value;
                for (int j = 0; j < bps.Length; j++)
                {
                    var bp = bps[j];
                    writer.WriteStartObject();
                    writer.WriteString("filePath", bp.FilePath);
                    writer.WriteNumber("line", bp.Line);
                    if (bp.Column is { } col)
                        writer.WriteNumber("column", col);
                    writer.WriteBoolean("enabled", bp.Enabled);
                    if (bp.Condition is not null)
                        writer.WriteString("condition", bp.Condition);
                    if (bp.HitCondition is not null)
                        writer.WriteString("hitCondition", bp.HitCondition);
                    if (bp.LogMessage is not null)
                        writer.WriteString("logMessage", bp.LogMessage);
                    writer.WriteEndObject();
                }
            }
            writer.WriteEndArray();

            writer.WriteStartArray("exceptionFilters");
            for (int i = 0; i < filterSnapshot.Length; i++)
                writer.WriteStringValue(filterSnapshot[i]);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Restores workspace breakpoints and enabled exception filters from reflection-free JSON,
    /// triggering live sync notifications for any affected files and exception filters.
    /// </summary>
    public void LoadFromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Breakpoints persistence payload must be a JSON object.");

        var parsedByFile = new Dictionary<string, List<(int Line, int? Column, bool Enabled, string? Condition, string? HitCondition, string? LogMessage)>>(PathComparer);
        if (root.TryGetProperty("breakpoints", out var bpsProp) && bpsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in bpsProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var filePath = DapJsonHelpers.GetString(item, "filePath");
                int line = DapJsonHelpers.GetInt32(item, "line");
                if (string.IsNullOrWhiteSpace(filePath) || line <= 0)
                    continue;

                var key = NormalizeSourceKey(filePath);
                int? column = DapJsonHelpers.GetNullableInt32(item, "column");
                bool enabled = DapJsonHelpers.GetBool(item, "enabled", defaultValue: true);
                var condition = DapJsonHelpers.GetString(item, "condition");
                if (string.IsNullOrWhiteSpace(condition))
                    condition = null;
                var hitCondition = DapJsonHelpers.GetString(item, "hitCondition");
                if (string.IsNullOrWhiteSpace(hitCondition))
                    hitCondition = null;
                var logMessage = DapJsonHelpers.GetString(item, "logMessage");
                if (string.IsNullOrEmpty(logMessage))
                    logMessage = null;

                if (!parsedByFile.TryGetValue(key, out var entries))
                {
                    entries = [];
                    parsedByFile[key] = entries;
                }

                int dupIndex = -1;
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i].Line == line && entries[i].Column == column)
                    {
                        dupIndex = i;
                        break;
                    }
                }

                var entry = (line, column, enabled, condition, hitCondition, logMessage);
                if (dupIndex >= 0)
                    entries[dupIndex] = entry;
                else
                    entries.Add(entry);
            }
        }

        var parsedFilters = new List<string>();
        HashSet<string> seenFilters = [with(StringComparer.Ordinal)];
        if (root.TryGetProperty("exceptionFilters", out var filtersProp) && filtersProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filtersProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                var filterId = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(filterId) && seenFilters.Add(filterId))
                    parsedFilters.Add(filterId);
            }
        }

        string[] affectedFiles;
        bool filtersChanged;
        string[] filtersSnapshot;

        lock (gate)
        {
            HashSet<string> affectedSet = [with(PathComparer)];
            foreach (var existingFile in intentsByFile.Keys)
                affectedSet.Add(existingFile);

            intentsByFile.Clear();
            foreach (var (file, entries) in parsedByFile)
            {
                var bpList = new List<WorkspaceBreakpoint>(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    bpList.Add(CreateBreakpointLocked(
                        file,
                        e.Line,
                        e.Enabled,
                        e.Column,
                        e.Condition,
                        e.HitCondition,
                        e.LogMessage));
                }
                SortBreakpoints(bpList);
                intentsByFile[file] = bpList;
                affectedSet.Add(file);
            }

            affectedFiles = [.. affectedSet];

            filtersChanged = enabledExceptionFilters.Count != parsedFilters.Count;
            if (!filtersChanged)
            {
                for (int i = 0; i < parsedFilters.Count; i++)
                {
                    if (!string.Equals(enabledExceptionFilters[i], parsedFilters[i], StringComparison.Ordinal))
                    {
                        filtersChanged = true;
                        break;
                    }
                }
            }

            enabledExceptionFilters.Clear();
            enabledExceptionFilters.AddRange(parsedFilters);
            filtersSnapshot = enabledExceptionFilters.ToArray();
        }

        if (affectedFiles.Length > 0)
            RaiseBreakpointsChanged(affectedFiles, BreakpointChangeKind.IntentsChanged);
        if (filtersChanged)
            ExceptionFiltersChanged?.Invoke(filtersSnapshot);
    }

    /// <summary>
    /// Atomically persists workspace breakpoints and exception filters to disk using a temporary file and atomic rename.
    /// </summary>
    public async Task SaveToFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var json = SerializeToJson();
        var bytes = Encoding.UTF8.GetBytes(json);

        var targetDir = string.IsNullOrEmpty(directory) ? Environment.CurrentDirectory : directory;
        var tempPath = Path.Combine(targetDir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await fs.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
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
            }
            throw;
        }
    }

    /// <summary>
    /// Loads workspace breakpoints and exception filters from a persisted JSON file.
    /// Returns <see langword="false"/> if the file does not exist.
    /// </summary>
    public async Task<bool> LoadFromFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            return false;

        var json = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        LoadFromJson(json);
        return true;
    }

    public IReadOnlyList<WorkspaceBreakpoint> GetBreakpointsForFile(string filePathOrUri)
    {
        var key = NormalizeSourceKey(filePathOrUri);
        lock (gate)
        {
            if (!intentsByFile.TryGetValue(key, out var list) || list.Count == 0)
                return [];
            return list.ToArray();
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<WorkspaceBreakpoint>> GetAllBreakpoints()
    {
        lock (gate)
        {
            var snapshot = new Dictionary<string, IReadOnlyList<WorkspaceBreakpoint>>(intentsByFile.Count, PathComparer);
            foreach (var (file, list) in intentsByFile)
                snapshot[file] = list.ToArray();
            return snapshot;
        }
    }

    public IReadOnlyList<DapSourceBreakpoint> GetEnabledProtocolBreakpointsForFile(string filePathOrUri)
    {
        var key = NormalizeSourceKey(filePathOrUri);
        lock (gate)
        {
            if (!intentsByFile.TryGetValue(key, out var list) || list.Count == 0)
                return [];

            var enabled = new List<DapSourceBreakpoint>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Enabled)
                    enabled.Add(list[i].ToProtocolBreakpoint());
            }
            return enabled;
        }
    }

    public void SetSessionVerification(
        DebugSessionId sessionId,
        string filePathOrUri,
        IReadOnlyList<DapVerifiedBreakpoint> verifiedList)
    {
        ArgumentNullException.ThrowIfNull(verifiedList);
        var key = NormalizeSourceKey(filePathOrUri);
        var copy = verifiedList.ToArray();

        lock (gate)
        {
            if (!verificationBySession.TryGetValue(sessionId, out var perFile))
            {
                perFile = new Dictionary<string, IReadOnlyList<DapVerifiedBreakpoint>>(PathComparer);
                verificationBySession[sessionId] = perFile;
            }

            if (copy.Length == 0)
                perFile.Remove(key);
            else
                perFile[key] = copy;
        }

        RaiseVerificationChanged([key], sessionId);
    }

    public void UpdateSessionBreakpointEvent(DebugSessionId sessionId, DapBreakpointEvent breakpointEvent)
    {
        ArgumentNullException.ThrowIfNull(breakpointEvent);
        var bp = breakpointEvent.Breakpoint;
        string? affectedKey = null;

        lock (gate)
        {
            if (!verificationBySession.TryGetValue(sessionId, out var perFile))
            {
                if (string.IsNullOrWhiteSpace(bp.SourcePath) ||
                    string.Equals(breakpointEvent.Reason, "removed", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                perFile = new Dictionary<string, IReadOnlyList<DapVerifiedBreakpoint>>(PathComparer);
                verificationBySession[sessionId] = perFile;
            }

            if (!string.IsNullOrWhiteSpace(bp.SourcePath))
                affectedKey = NormalizeSourceKey(bp.SourcePath);

            // If event omitted source.path, locate the file by adapter breakpoint id.
            if (affectedKey is null && bp.Id is { } targetId)
            {
                foreach (var (file, list) in perFile)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i].Id == targetId)
                        {
                            affectedKey = file;
                            break;
                        }
                    }
                    if (affectedKey is not null)
                        break;
                }
            }

            if (affectedKey is null)
                return;

            var existing = perFile.TryGetValue(affectedKey, out var current)
                ? new List<DapVerifiedBreakpoint>(current)
                : new List<DapVerifiedBreakpoint>();

            int matchIndex = -1;
            if (bp.Id is { } id)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    if (existing[i].Id == id)
                    {
                        matchIndex = i;
                        break;
                    }
                }
            }
            if (matchIndex < 0 && bp.Line is { } line)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    if (existing[i].Line == line)
                    {
                        matchIndex = i;
                        break;
                    }
                }
            }

            if (string.Equals(breakpointEvent.Reason, "removed", StringComparison.OrdinalIgnoreCase))
            {
                if (matchIndex >= 0)
                    existing.RemoveAt(matchIndex);
            }
            else if (matchIndex >= 0)
            {
                existing[matchIndex] = bp with { SourcePath = bp.SourcePath ?? affectedKey };
            }
            else
            {
                existing.Add(bp with { SourcePath = bp.SourcePath ?? affectedKey });
            }

            if (existing.Count == 0)
                perFile.Remove(affectedKey);
            else
                perFile[affectedKey] = existing.ToArray();
        }

        if (affectedKey is not null)
            RaiseVerificationChanged([affectedKey], sessionId);
    }

    public void ClearSessionVerification(DebugSessionId sessionId)
    {
        string[] affected;
        lock (gate)
        {
            if (!verificationBySession.Remove(sessionId, out var perFile) || perFile.Count == 0)
                return;
            affected = [.. perFile.Keys];
        }

        RaiseVerificationChanged(affected, sessionId);
    }

    public IReadOnlyList<DapVerifiedBreakpoint> GetSessionVerification(
        DebugSessionId sessionId,
        string filePathOrUri)
    {
        var key = NormalizeSourceKey(filePathOrUri);
        lock (gate)
        {
            if (verificationBySession.TryGetValue(sessionId, out var perFile) &&
                perFile.TryGetValue(key, out var verified))
            {
                return verified;
            }
            return [];
        }
    }

    /// <summary>
    /// Returns a consistent projection of workspace breakpoint intents merged with session-isolated
    /// verification results for the requested file (and optional session).
    /// </summary>
    public IReadOnlyList<BreakpointProjection> GetProjectedBreakpointsForFile(
        string filePathOrUri,
        DebugSessionId? sessionId = null)
    {
        var key = NormalizeSourceKey(filePathOrUri);
        lock (gate)
        {
            if (!intentsByFile.TryGetValue(key, out var intents) || intents.Count == 0)
                return [];

            IReadOnlyList<DapVerifiedBreakpoint>? verifiedList = null;
            if (sessionId is { } sid &&
                verificationBySession.TryGetValue(sid, out var perFile) &&
                perFile.TryGetValue(key, out var found))
            {
                verifiedList = found;
            }

            // Count enabled intents to leverage DAP's 1-to-1 positional setBreakpoints response correspondence.
            int enabledCount = 0;
            for (int i = 0; i < intents.Count; i++)
            {
                if (intents[i].Enabled)
                    enabledCount++;
            }

            bool positionalMatch = verifiedList is not null && verifiedList.Count == enabledCount;
            var projections = new List<BreakpointProjection>(intents.Count);
            int enabledIndex = 0;

            for (int i = 0; i < intents.Count; i++)
            {
                var intent = intents[i];
                if (!intent.Enabled || verifiedList is null)
                {
                    projections.Add(new BreakpointProjection(
                        Intent: intent,
                        IsVerified: null,
                        VerifiedLine: null,
                        AdapterBreakpointId: null,
                        VerificationMessage: null,
                        SessionId: sessionId));
                    continue;
                }

                DapVerifiedBreakpoint? match = null;
                if (positionalMatch)
                {
                    match = verifiedList[enabledIndex];
                }
                else
                {
                    for (int j = 0; j < verifiedList.Count; j++)
                    {
                        if (verifiedList[j].Line == intent.Line)
                        {
                            match = verifiedList[j];
                            break;
                        }
                    }
                }
                enabledIndex++;

                projections.Add(new BreakpointProjection(
                    Intent: intent,
                    IsVerified: match?.Verified,
                    VerifiedLine: match?.Line,
                    AdapterBreakpointId: match?.Id,
                    VerificationMessage: match?.Message,
                    SessionId: sessionId));
            }

            return projections;
        }
    }

    private WorkspaceBreakpoint CreateBreakpointLocked(
        string normalizedPath,
        int line,
        bool enabled,
        int? column,
        string? condition,
        string? hitCondition,
        string? logMessage)
    {
        long seq = ++nextBreakpointSequence;
        return new WorkspaceBreakpoint(
            Id: $"bp-{seq}",
            FilePath: normalizedPath,
            Line: line,
            Column: column,
            Enabled: enabled,
            Condition: condition,
            HitCondition: hitCondition,
            LogMessage: logMessage);
    }

    private static int FindBreakpointIndex(List<WorkspaceBreakpoint> list, int line, int? column)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Line != line)
                continue;
            if (column is null || list[i].Column == column)
                return i;
        }
        return -1;
    }

    private static void SortBreakpoints(List<WorkspaceBreakpoint> list)
    {
        list.Sort(static (a, b) =>
        {
            int cmp = a.Line.CompareTo(b.Line);
            if (cmp != 0)
                return cmp;
            return (a.Column ?? 0).CompareTo(b.Column ?? 0);
        });
    }

    private static void ValidateLine(int line)
    {
        if (line <= 0)
            throw new ArgumentOutOfRangeException(nameof(line), line, "Breakpoint line number must be 1-based (>= 1).");
    }

    private void RaiseBreakpointsChanged(IReadOnlyList<string> affectedFiles, BreakpointChangeKind kind)
    {
        if (affectedFiles.Count == 0)
            return;
        BreakpointsChanged?.Invoke(new BreakpointStoreChangedEventArgs(affectedFiles, kind));
    }

    private void RaiseVerificationChanged(IReadOnlyList<string> affectedFiles, DebugSessionId sessionId)
    {
        if (affectedFiles.Count == 0)
            return;
        VerificationChanged?.Invoke(
            new BreakpointStoreChangedEventArgs(affectedFiles, BreakpointChangeKind.VerificationChanged, sessionId));
    }
}
