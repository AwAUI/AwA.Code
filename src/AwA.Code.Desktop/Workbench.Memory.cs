using System.Globalization;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Terminal;

namespace AwA.Code.Desktop;

/// <summary>
/// Track P14D background-tab <see cref="AwA.Arc.CodeEditor.TrimMemoryCaches"/> automation,
/// window-scoped <see cref="MemoryTrimCoordinator"/> registration, and Developer memory commands.
/// </summary>
public sealed partial class Workbench
{
    private IDisposable? memoryTrimRegistration;
    private int memoryTrimRegistered;
    private long backgroundTabTrimCount;

    /// <summary>Total number of background-tab <c>CodeEditor.TrimMemoryCaches()</c> invocations performed by this window.</summary>
    internal long BackgroundTabTrimCount => Interlocked.Read(ref backgroundTabTrimCount);

    /// <summary>True while this window's trimmer is actively registered with <see cref="MemoryTrimCoordinator.Shared"/>.</summary>
    internal bool IsMemoryTrimmerRegistered => Volatile.Read(ref memoryTrimRegistration) is not null;

    internal void InitializeMemoryTrimCoordinatorOnMount()
    {
        if (Interlocked.Exchange(ref memoryTrimRegistered, 1) != 0 || !WindowScope.IsActive)
            return;

        var trimmerName = $"workbench:{WindowId.Value}";
        var registration = MemoryTrimCoordinator.Shared.RegisterTrimmer(trimmerName, TrimInactiveEditorCachesFromCoordinator);
        Volatile.Write(ref memoryTrimRegistration, registration);
        WindowScope.RegisterCleanup(UnregisterMemoryTrimmerOnTeardown, "memory_trim_coordinator");
    }

    internal void UnregisterMemoryTrimmerOnTeardown()
    {
        var registration = Interlocked.Exchange(ref memoryTrimRegistration, null);
        if (registration is null)
            return;

        try { registration.Dispose(); }
        catch { }
    }

    private void TrimInactiveEditorCachesFromCoordinator()
    {
        if (!WindowScope.IsActive || IsTeardownStarted)
            return;

        if (uiDispatcher.CheckAccess())
        {
            TrimInactiveEditorCachesOnUi();
            return;
        }

        if (uiDispatcher.IsAlive)
            Post(() => _ = TrimInactiveEditorCachesOnUi());
    }

    /// <summary>
    /// Trims transient render caches on all open <see cref="EditorTab"/> views that are currently hidden
    /// in every editor group, while never touching currently visible tabs in split groups and preserving
    /// underlying <c>TextModel</c> and <c>ViewState</c> 100%.
    /// </summary>
    internal int TrimInactiveEditorCachesOnUi()
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
            return 0;

        var allTabs = tabs.Peek();
        if (allTabs.Length == 0)
            return 0;

        var allGroups = groups.Peek();
        var visibleTabs = new HashSet<EditorTab>(allGroups.Length);
        var activeComparison = comparison.Peek();
        for (int i = 0; i < allGroups.Length; i++)
        {
            var selected = allGroups[i].Selected.Peek();
            if (selected is not null && activeComparison?.Tab != selected)
                visibleTabs.Add(selected);
        }

        int trimmed = 0;
        for (int i = 0; i < allTabs.Length; i++)
        {
            var tab = allTabs[i];
            if (tab.Session.IsDisposed || visibleTabs.Contains(tab) || tab.View is not { } editor)
                continue;

            try
            {
                editor.TrimMemoryCaches();
                trimmed++;
                Interlocked.Increment(ref backgroundTabTrimCount);
            }
            catch
            {
                // Never allow a transient view cache trim failure to disrupt tab switching.
            }
        }

        return trimmed;
    }

    internal RuntimeResourceCounts CaptureRuntimeResourceCounts()
    {
        int openDocs = GetAllOpenSessionsCore().Count;
        var allTabs = tabs.Peek();
        int openEditors = 0;
        for (int i = 0; i < allTabs.Length; i++)
        {
            if (!allTabs[i].Session.IsDisposed)
                openEditors++;
        }

        int runningLsp = 0;
        if (languageServices is { } lsp)
        {
            var statuses = lsp.GetStatuses();
            for (int i = 0; i < statuses.Count; i++)
            {
                if (statuses[i].State is LanguageServerSessionState.Starting
                    or LanguageServerSessionState.Initializing
                    or LanguageServerSessionState.Ready
                    or LanguageServerSessionState.Reconnecting)
                {
                    runningLsp++;
                }
            }
        }

        int runningTerminals = 0;
        var termSummaries = TerminalSessions;
        for (int i = 0; i < termSummaries.Count; i++)
        {
            if (termSummaries[i].State == TerminalSessionState.Running)
                runningTerminals++;
        }

        int runningDebugSessions = GetActiveDebugSessionCount();

        return new RuntimeResourceCounts(
            OpenDocumentCount: openDocs,
            OpenEditorCount: openEditors,
            RunningLanguageServerCount: runningLsp,
            RunningTerminalCount: runningTerminals,
            RunningDebugSessionCount: runningDebugSessions);
    }

    /// <summary>
    /// Captures a lightweight runtime memory and resource snapshot via <see cref="MemoryTrimCoordinator.Shared"/>.
    /// </summary>
    public RuntimeMemorySnapshot CaptureRuntimeMemorySnapshot() =>
        MemoryTrimCoordinator.Shared.CaptureSnapshot(CaptureRuntimeResourceCounts());

    /// <summary>
    /// Runs all registered memory trimmers via <see cref="MemoryTrimCoordinator.Shared"/> and returns a structured report.
    /// </summary>
    public MemoryTrimReport TrimMemoryNow(bool compactGc = false) =>
        MemoryTrimCoordinator.Shared.TrimNow(compactGc);

    internal RuntimeMemorySnapshot ShowMemoryStatusFromDeveloperCommandOnUi()
    {
        var snapshot = CaptureRuntimeMemorySnapshot();
        ShowNotificationOnUi(
            NotificationSeverity.Info,
            message: snapshot.FormatSummary(),
            source: "AwA.Code 内存监控",
            actions:
            [
                new WorkbenchNotificationAction(
                    Label: "立即释放内存缓存",
                    IsPrimary: true,
                    OnInvoke: () => TrimMemoryCachesFromDeveloperCommandOnUi()),
            ],
            title: "开发者: 性能与内存占用");
        return snapshot;
    }

    internal MemoryTrimReport TrimMemoryCachesFromDeveloperCommandOnUi()
    {
        var report = TrimMemoryNow(compactGc: true);
        double managedBeforeMiB = report.ManagedHeapBytesBefore / (1024.0 * 1024.0);
        double managedAfterMiB = report.ManagedHeapBytesAfter / (1024.0 * 1024.0);
        double wsBeforeMiB = report.WorkingSetBytesBefore / (1024.0 * 1024.0);
        double wsAfterMiB = report.WorkingSetBytesAfter / (1024.0 * 1024.0);

        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"已释放内存缓存（执行 {report.SucceededTrimmerCount}/{report.ExecutedTrimmerCount} 项修剪器）：托管堆 {managedBeforeMiB:F1} MiB → {managedAfterMiB:F1} MiB，工作集 {wsBeforeMiB:F1} MiB → {wsAfterMiB:F1} MiB");

        ShowNotificationOnUi(
            NotificationSeverity.Info,
            message: summary,
            source: "AwA.Code 内存监控",
            title: "开发者: 释放内存缓存");
        return report;
    }
}
