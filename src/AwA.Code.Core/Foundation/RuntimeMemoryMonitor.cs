using System.Diagnostics;
using System.Globalization;
using System.Runtime;

namespace AwA.Code.Core.Foundation;

/// <summary>
/// Lightweight value-type container of live workbench resource counts supplied to
/// <see cref="MemoryTrimCoordinator.CaptureSnapshot"/> and <see cref="RuntimeMemoryMonitor.CaptureSnapshot"/>.
/// </summary>
public readonly record struct RuntimeResourceCounts(
    int OpenDocumentCount = 0,
    int OpenEditorCount = 0,
    int RunningLanguageServerCount = 0,
    int RunningTerminalCount = 0,
    int RunningDebugSessionCount = 0)
{
    public static RuntimeResourceCounts Empty => default;
}

/// <summary>
/// Reflection-free runtime memory and active resource snapshot for
/// "开发者: 性能与内存监控" and structured diagnostics.
/// </summary>
public sealed record RuntimeMemorySnapshot(
    DateTimeOffset TimestampUtc,
    long WorkingSetBytes,
    long ManagedHeapBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    int OpenDocumentCount,
    int OpenEditorCount,
    int RunningLanguageServerCount,
    int RunningTerminalCount,
    int RunningDebugSessionCount,
    long TrimInvocationCount,
    DateTimeOffset? LastTrimUtc)
{
    public double WorkingSetMiB => WorkingSetBytes / (1024.0 * 1024.0);
    public double ManagedHeapMiB => ManagedHeapBytes / (1024.0 * 1024.0);

    /// <summary>
    /// Formats a concise human-readable diagnostic summary without reflection.
    /// </summary>
    public string FormatSummary() => string.Create(
        CultureInfo.InvariantCulture,
        $"WS={WorkingSetMiB:F1} MiB | Managed={ManagedHeapMiB:F1} MiB | GC=({Gen0Collections}/{Gen1Collections}/{Gen2Collections}) | Docs={OpenDocumentCount} Editors={OpenEditorCount} LSP={RunningLanguageServerCount} Term={RunningTerminalCount} Debug={RunningDebugSessionCount} | Trims={TrimInvocationCount}");
}

/// <summary>
/// Sanitized error record captured when an individual memory trim participant throws.
/// </summary>
public sealed record MemoryTrimFailure(
    string TrimmerName,
    string ErrorKind);

/// <summary>
/// Structured outcome produced by <see cref="MemoryTrimCoordinator.TrimNow"/>.
/// </summary>
public sealed record MemoryTrimReport(
    DateTimeOffset TimestampUtc,
    TimeSpan Duration,
    bool CompactGcRequested,
    int ExecutedTrimmerCount,
    int SucceededTrimmerCount,
    int FailedTrimmerCount,
    long ManagedHeapBytesBefore,
    long ManagedHeapBytesAfter,
    long WorkingSetBytesBefore,
    long WorkingSetBytesAfter,
    IReadOnlyList<string> ExecutedTrimmers,
    IReadOnlyList<MemoryTrimFailure> Failures)
{
    public long ManagedHeapBytesDelta => ManagedHeapBytesAfter - ManagedHeapBytesBefore;
    public long ManagedHeapBytesReclaimed => Math.Max(0L, ManagedHeapBytesBefore - ManagedHeapBytesAfter);
    public long WorkingSetBytesDelta => WorkingSetBytesAfter - WorkingSetBytesBefore;
    public long WorkingSetBytesReclaimed => Math.Max(0L, WorkingSetBytesBefore - WorkingSetBytesAfter);
}

/// <summary>
/// Static zero-lock helper for capturing runtime process and GC memory snapshots.
/// </summary>
public static class RuntimeMemoryMonitor
{
    public static RuntimeMemorySnapshot CaptureSnapshot(
        RuntimeResourceCounts counts = default,
        long trimInvocationCount = 0,
        DateTimeOffset? lastTrimUtc = null)
    {
        return new RuntimeMemorySnapshot(
            TimestampUtc: DateTimeOffset.UtcNow,
            WorkingSetBytes: ReadWorkingSetBytes(),
            ManagedHeapBytes: GC.GetTotalMemory(forceFullCollection: false),
            Gen0Collections: GC.CollectionCount(0),
            Gen1Collections: GC.CollectionCount(1),
            Gen2Collections: GC.CollectionCount(2),
            OpenDocumentCount: Math.Max(0, counts.OpenDocumentCount),
            OpenEditorCount: Math.Max(0, counts.OpenEditorCount),
            RunningLanguageServerCount: Math.Max(0, counts.RunningLanguageServerCount),
            RunningTerminalCount: Math.Max(0, counts.RunningTerminalCount),
            RunningDebugSessionCount: Math.Max(0, counts.RunningDebugSessionCount),
            TrimInvocationCount: Math.Max(0L, trimInvocationCount),
            LastTrimUtc: lastTrimUtc);
    }

    internal static long ReadWorkingSetBytes()
    {
        long workingSet = Environment.WorkingSet;
        if (workingSet > 0)
            return workingSet;

        try
        {
            using var current = Process.GetCurrentProcess();
            return Math.Max(0L, current.WorkingSet64);
        }
        catch
        {
            return 0L;
        }
    }
}

/// <summary>
/// Thread-safe coordinator of named memory-trim participants (such as background editor caches,
/// search caches, or transient language buffers) plus zero-lock runtime memory snapshotting.
/// </summary>
public sealed class MemoryTrimCoordinator
{
    private readonly Lock gate = new();
    private readonly List<TrimmerEntry> trimmers = [];
    private readonly IDiagnosticSink? diagnostics;
    private long nextTrimmerId;
    private long trimInvocationCount;
    private long lastTrimUtcTicks;

    public static MemoryTrimCoordinator Shared { get; } = new();

    public MemoryTrimCoordinator(IDiagnosticSink? diagnostics = null)
    {
        this.diagnostics = diagnostics;
    }

    public int RegisteredTrimmerCount
    {
        get
        {
            lock (gate)
                return trimmers.Count;
        }
    }

    public long TrimInvocationCount => Interlocked.Read(ref trimInvocationCount);

    public DateTimeOffset? LastTrimUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref lastTrimUtcTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }

    /// <summary>
    /// Registers a named memory trim participant and returns an idempotent <see cref="IDisposable"/>
    /// handle that removes the registration when disposed.
    /// </summary>
    public IDisposable RegisterTrimmer(string name, Action trimAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(trimAction);

        var entry = new TrimmerEntry(
            Id: Interlocked.Increment(ref nextTrimmerId),
            Name: name.Trim(),
            TrimAction: trimAction);

        lock (gate)
            trimmers.Add(entry);

        return new TrimmerRegistration(this, entry.Id);
    }

    /// <summary>
    /// Executes all currently registered memory trimmers outside the registry lock, isolating
    /// exceptions so a faulty participant never prevents other trimmers from running, and
    /// records before/after managed heap and working set measurements.
    /// </summary>
    public MemoryTrimReport TrimNow(bool compactGc = false)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        long managedBefore = GC.GetTotalMemory(forceFullCollection: false);
        long workingSetBefore = RuntimeMemoryMonitor.ReadWorkingSetBytes();

        TrimmerEntry[] snapshot;
        lock (gate)
            snapshot = trimmers.Count == 0 ? [] : [.. trimmers];

        var executedNames = snapshot.Length == 0 ? Array.Empty<string>() : new string[snapshot.Length];
        List<MemoryTrimFailure>? failures = null;
        int succeeded = 0;

        for (int i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            executedNames[i] = entry.Name;
            try
            {
                entry.TrimAction();
                succeeded++;
            }
            catch (Exception ex)
            {
                failures ??= new List<MemoryTrimFailure>(2);
                failures.Add(new MemoryTrimFailure(entry.Name, DiagnosticSanitizer.ClassifyError(ex)));
                diagnostics?.RecordException(
                    DiagnosticCategories.Lifetime,
                    "memory.trim.participant_failed",
                    ex,
                    anonymousTargetId: DiagnosticSanitizer.SanitizeToken(entry.Name));
            }
        }

        if (compactGc)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        long managedAfter = GC.GetTotalMemory(forceFullCollection: false);
        long workingSetAfter = RuntimeMemoryMonitor.ReadWorkingSetBytes();
        var completedUtc = DateTimeOffset.UtcNow;
        var duration = Stopwatch.GetElapsedTime(startTimestamp);

        Interlocked.Increment(ref trimInvocationCount);
        Interlocked.Exchange(ref lastTrimUtcTicks, completedUtc.UtcTicks);

        int failedCount = failures?.Count ?? 0;
        diagnostics?.RecordEvent(
            DiagnosticCategories.Lifetime,
            compactGc ? "memory.trim.completed_gc" : "memory.trim.completed",
            severity: failedCount > 0 ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info,
            duration: duration,
            count: snapshot.Length);

        return new MemoryTrimReport(
            TimestampUtc: completedUtc,
            Duration: duration,
            CompactGcRequested: compactGc,
            ExecutedTrimmerCount: snapshot.Length,
            SucceededTrimmerCount: succeeded,
            FailedTrimmerCount: failedCount,
            ManagedHeapBytesBefore: managedBefore,
            ManagedHeapBytesAfter: managedAfter,
            WorkingSetBytesBefore: workingSetBefore,
            WorkingSetBytesAfter: workingSetAfter,
            ExecutedTrimmers: executedNames,
            Failures: failures is null ? [] : failures.AsReadOnly());
    }

    /// <summary>
    /// Captures a lightweight zero-lock snapshot of current process working set, managed heap,
    /// GC collection counts, active workbench resource counts, and trim history.
    /// </summary>
    public RuntimeMemorySnapshot CaptureSnapshot(RuntimeResourceCounts counts = default) =>
        RuntimeMemoryMonitor.CaptureSnapshot(counts, TrimInvocationCount, LastTrimUtc);

    private void Unregister(long trimmerId)
    {
        lock (gate)
        {
            for (int i = trimmers.Count - 1; i >= 0; i--)
            {
                if (trimmers[i].Id == trimmerId)
                {
                    trimmers.RemoveAt(i);
                    break;
                }
            }
        }
    }

    private readonly record struct TrimmerEntry(long Id, string Name, Action TrimAction);

    private sealed class TrimmerRegistration(MemoryTrimCoordinator owner, long trimmerId) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                owner.Unregister(trimmerId);
        }
    }
}
