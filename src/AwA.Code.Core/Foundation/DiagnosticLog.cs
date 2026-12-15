using System.Diagnostics;

namespace AwA.Code.Core.Foundation;

public enum DiagnosticSeverity
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3,
}

public static class DiagnosticCategories
{
    public const string Lifetime = "lifetime";
    public const string Composition = "composition";
    public const string UiDispatcher = "ui.dispatcher";
    public const string TaskRunner = "task.runner";
    public const string Contribution = "contribution";
    public const string Activation = "activation";
    public const string Workspace = "workspace";
    public const string Window = "window";
    public const string Close = "window.close";
    public const string Document = "document";
    public const string ExtensionHost = "extension.host";
    public const string Commands = "commands";
    public const string Updates = "updates";
}

/// <summary>
/// Sanitized, structured diagnostic record containing only category, severity, event name,
/// anonymous identifiers, epoch, duration, count, and error classification.
/// </summary>
public sealed record DiagnosticEntry(
    DateTimeOffset Timestamp,
    string Category,
    DiagnosticSeverity Severity,
    string EventName,
    string OperationId,
    string? ScopeId = null,
    long? Epoch = null,
    TimeSpan? Duration = null,
    string? ErrorKind = null,
    string? AnonymousTargetId = null,
    int? Count = null);

public interface IDiagnosticSink
{
    void Record(DiagnosticEntry entry);
    IReadOnlyList<DiagnosticEntry> Snapshot();
}

public sealed class NullDiagnosticSink : IDiagnosticSink
{
    public static NullDiagnosticSink Instance { get; } = new();
    private NullDiagnosticSink() { }
    public void Record(DiagnosticEntry entry) { }
    public IReadOnlyList<DiagnosticEntry> Snapshot() => [];
}

/// <summary>
/// Thread-safe bounded in-memory diagnostic sink that enforces token sanitization on every recorded entry.
/// </summary>
public sealed class InMemoryDiagnosticSink : IDiagnosticSink
{
    private readonly Lock gate = new();
    private readonly Queue<DiagnosticEntry> entries;
    private readonly int maxEntries;

    public InMemoryDiagnosticSink(int maxEntries = 2048)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        this.maxEntries = maxEntries;
        entries = new Queue<DiagnosticEntry>(Math.Min(maxEntries, 256));
    }

    public int Count
    {
        get
        {
            lock (gate)
                return entries.Count;
        }
    }

    public void Record(DiagnosticEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var sanitized = entry with
        {
            Category = DiagnosticSanitizer.SanitizeToken(entry.Category) ?? "unknown",
            EventName = DiagnosticSanitizer.SanitizeToken(entry.EventName) ?? "event",
            OperationId = DiagnosticSanitizer.SanitizeToken(entry.OperationId) ?? OperationId.CreateNew().Value,
            ScopeId = DiagnosticSanitizer.SanitizeToken(entry.ScopeId),
            ErrorKind = DiagnosticSanitizer.SanitizeToken(entry.ErrorKind),
            AnonymousTargetId = DiagnosticSanitizer.SanitizeToken(entry.AnonymousTargetId),
        };

        lock (gate)
        {
            while (entries.Count >= maxEntries)
                entries.Dequeue();
            entries.Enqueue(sanitized);
        }
    }

    public IReadOnlyList<DiagnosticEntry> Snapshot()
    {
        lock (gate)
            return entries.ToArray();
    }

    public void Clear()
    {
        lock (gate)
            entries.Clear();
    }
}

public static class DiagnosticSinkExtensions
{
    public static void RecordEvent(
        this IDiagnosticSink sink,
        string category,
        string eventName,
        DiagnosticSeverity severity = DiagnosticSeverity.Info,
        string? scopeId = null,
        long? epoch = null,
        TimeSpan? duration = null,
        string? errorKind = null,
        string? anonymousTargetId = null,
        int? count = null,
        string? operationId = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        sink.Record(new DiagnosticEntry(
            DateTimeOffset.UtcNow,
            category,
            severity,
            eventName,
            operationId ?? OperationId.CreateNew().Value,
            scopeId,
            epoch,
            duration,
            errorKind,
            anonymousTargetId,
            count));
    }

    public static void RecordException(
        this IDiagnosticSink sink,
        string category,
        string eventName,
        Exception exception,
        string? scopeId = null,
        long? epoch = null,
        TimeSpan? duration = null,
        string? anonymousTargetId = null,
        string? operationId = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(exception);
        sink.Record(new DiagnosticEntry(
            DateTimeOffset.UtcNow,
            category,
            exception is OperationCanceledException ? DiagnosticSeverity.Info : DiagnosticSeverity.Error,
            eventName,
            operationId ?? OperationId.CreateNew().Value,
            scopeId,
            epoch,
            duration,
            DiagnosticSanitizer.ClassifyError(exception),
            anonymousTargetId));
    }

    public static TimedDiagnosticOperation BeginTimed(
        this IDiagnosticSink sink,
        string category,
        string eventName,
        string? scopeId = null,
        long? epoch = null,
        string? anonymousTargetId = null) =>
        new(sink, category, eventName, scopeId, epoch, anonymousTargetId);
}

public readonly struct TimedDiagnosticOperation
{
    private readonly IDiagnosticSink sink;
    private readonly string category;
    private readonly string eventName;
    private readonly string? scopeId;
    private readonly long? epoch;
    private readonly string? anonymousTargetId;
    private readonly long startTimestamp;

    public string OperationId { get; }

    internal TimedDiagnosticOperation(
        IDiagnosticSink sink,
        string category,
        string eventName,
        string? scopeId,
        long? epoch,
        string? anonymousTargetId)
    {
        this.sink = sink;
        this.category = category;
        this.eventName = eventName;
        this.scopeId = scopeId;
        this.epoch = epoch;
        this.anonymousTargetId = anonymousTargetId;
        OperationId = Foundation.OperationId.CreateNew().Value;
        startTimestamp = Stopwatch.GetTimestamp();
    }

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(startTimestamp);

    public void Complete(DiagnosticSeverity severity = DiagnosticSeverity.Info, int? count = null) =>
        sink.RecordEvent(category, eventName, severity, scopeId, epoch, Elapsed, null, anonymousTargetId, count, OperationId);

    public void Fail(Exception exception) =>
        sink.RecordException(category, eventName, exception, scopeId, epoch, Elapsed, anonymousTargetId, OperationId);
}
