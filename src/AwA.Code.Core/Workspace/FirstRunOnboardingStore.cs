using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AwA.Code.Core.Workspace;

/// <summary>
/// Persisted first-run onboarding state snapshot stored under <c>&lt;ProfileDirectory&gt;/onboarding.json</c>.
/// </summary>
public sealed record FirstRunOnboardingSnapshot(
    bool Completed,
    string? Action,
    string? ImportedFromId,
    string? ImportedFromName,
    string? ImportedFromPath,
    DateTimeOffset? CompletedAtUtc);

/// <summary>
/// 100% Native AOT &amp; trimming-safe store tracking whether first-run editor configuration import
/// onboarding has been completed or skipped for an AwA.Code profile directory.
/// </summary>
public sealed class FirstRunOnboardingStore
{
    public const string StoreFileName = "onboarding.json";
    private const int CurrentSchemaVersion = 1;
    private const int MaxFileBytes = 256 * 1024;
    private static readonly byte[] NewlineBytes = "\n"u8.ToArray();

    private static readonly JsonWriterOptions IndentedWriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock gate = new();

    public string StoreFilePath { get; }

    public FirstRunOnboardingStore(string profileDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        StoreFilePath = Path.Combine(Path.GetFullPath(profileDirectory.Trim()), StoreFileName);
    }

    public bool IsCompleted() => TryLoadSnapshot()?.Completed == true;

    /// <summary>
    /// Reads the persisted onboarding snapshot cleanly, returning <see langword="null"/> when the file
    /// does not exist or is unreadable/corrupt (never throwing on malformed disk state).
    /// </summary>
    public FirstRunOnboardingSnapshot? TryLoadSnapshot()
    {
        lock (gate)
        {
            try
            {
                var info = new FileInfo(StoreFilePath);
                if (!info.Exists || info.Length == 0 || info.Length > MaxFileBytes)
                    return null;

                var bytes = File.ReadAllBytes(StoreFilePath);
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return null;

                bool completed = root.TryGetProperty("completed", out var completedEl)
                    && completedEl.ValueKind == JsonValueKind.True;
                string? action = ReadOptionalString(root, "action");
                string? sourceId = ReadOptionalString(root, "importedFromId");
                string? sourceName = ReadOptionalString(root, "importedFromName");
                string? sourcePath = ReadOptionalString(root, "importedFromPath");

                DateTimeOffset? completedAtUtc = null;
                var completedAtRaw = ReadOptionalString(root, "completedAtUtc");
                if (!string.IsNullOrWhiteSpace(completedAtRaw) &&
                    DateTimeOffset.TryParse(
                        completedAtRaw,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var parsedTs))
                {
                    completedAtUtc = parsedTs.ToUniversalTime();
                }

                return new FirstRunOnboardingSnapshot(
                    Completed: completed,
                    Action: action,
                    ImportedFromId: sourceId,
                    ImportedFromName: sourceName,
                    ImportedFromPath: sourcePath,
                    CompletedAtUtc: completedAtUtc);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Atomically persists completion state (<c>"imported"</c> or <c>"skipped"</c>) so future launches
    /// do not re-open the first-run import onboarding modal.
    /// </summary>
    public bool MarkCompleted(
        string action,
        string? importedFromId = null,
        string? importedFromName = null,
        string? importedFromPath = null)
    {
        var normalizedAction = string.IsNullOrWhiteSpace(action) ? "skipped" : action.Trim();
        var nowUtc = DateTimeOffset.UtcNow;

        lock (gate)
        {
            string? tempPath = null;
            try
            {
                var dir = Path.GetDirectoryName(StoreFilePath);
                if (string.IsNullOrWhiteSpace(dir))
                    return false;
                Directory.CreateDirectory(dir);

                tempPath = Path.Combine(dir, $".{StoreFileName}.{Guid.NewGuid():N}.tmp");
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var writer = new Utf8JsonWriter(stream, IndentedWriterOptions))
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
                        writer.WriteBoolean("completed", true);
                        writer.WriteString("action", normalizedAction);
                        if (!string.IsNullOrWhiteSpace(importedFromId))
                            writer.WriteString("importedFromId", importedFromId.Trim());
                        if (!string.IsNullOrWhiteSpace(importedFromName))
                            writer.WriteString("importedFromName", importedFromName.Trim());
                        if (!string.IsNullOrWhiteSpace(importedFromPath))
                            writer.WriteString("importedFromPath", importedFromPath.Trim());
                        writer.WriteString("completedAtUtc", nowUtc.ToString("O"));
                        writer.WriteEndObject();
                    }
                    stream.Write(NewlineBytes);
                    stream.Flush();
                }

                File.Move(tempPath, StoreFilePath, overwrite: true);
                tempPath = null;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (tempPath is not null)
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Ignore temp cleanup failures.
                    }
                }
            }
        }
    }

    public bool Reset()
    {
        lock (gate)
        {
            try
            {
                if (File.Exists(StoreFilePath))
                    File.Delete(StoreFilePath);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private static string? ReadOptionalString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            return null;
        var value = el.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
