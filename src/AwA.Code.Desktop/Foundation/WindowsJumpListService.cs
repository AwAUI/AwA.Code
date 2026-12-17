using System.Runtime.InteropServices;
using System.Text;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Desktop.Foundation;

internal sealed record JumpListItemSpec(
    string Title,
    string Description,
    string ExecutablePath,
    string Arguments,
    string IconPath,
    int IconIndex = 0);

internal sealed record JumpListSnapshot(
    string AppUserModelId,
    string RecentCategoryTitle,
    IReadOnlyList<JumpListItemSpec> RecentItems,
    IReadOnlyList<JumpListItemSpec> Tasks);

/// <summary>
/// Native AOT-safe Windows Taskbar Jump List synchronizer backed by raw COM vtable calls
/// (<c>ICustomDestinationList</c>, <c>IObjectCollection</c>, <c>IShellLinkW</c>, <c>IPropertyStore</c>).
/// Populates the taskbar right-click menu with recently opened folders/workspaces from
/// <see cref="RecentWorkspacesStore"/> and a "New Window" task.
/// </summary>
internal static unsafe partial class WindowsJumpListService
{
    internal const string AppUserModelId = "com.awa.code";
    internal const int DefaultMaxRecentItems = 10;

    private const uint ClsCtxInProcServer = 0x1;
    private const ushort VtLpwstr = 31;

    private static readonly Guid ClsidDestinationList = new("77f10cf0-3db5-4966-b520-b7c54fd35ed6");
    private static readonly Guid IidICustomDestinationList = new("6332debf-87b5-4670-90c0-5e57b408a49e");
    private static readonly Guid ClsidEnumerableObjectCollection = new("2d3468c1-36a7-43b6-ac24-d3f02fd9607a");
    private static readonly Guid IidIObjectCollection = new("5632b1a4-e38a-400a-928a-d4cd63230295");
    private static readonly Guid IidIObjectArray = new("92ca9dcd-5622-4bba-a805-5e9f541bd8c9");
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidIPropertyStore = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
    private static readonly Guid FmtIdSummaryInformation = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9");
    private const uint PidTitle = 2;

    private static readonly Lock SyncGate = new();
    private static JumpListSnapshot? pendingSnapshot;
    private static bool workerRunning;

    /// <summary>
    /// Sets the explicit process AppUserModelID on Windows so running windows, pinned shortcuts,
    /// and the taskbar Jump List share one identity. Safe no-op on non-Windows platforms.
    /// </summary>
    internal static void InitializeProcessAppUserModelId()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch
        {
            // Best-effort OS shell integration; never block startup.
        }
    }

    /// <summary>
    /// Builds a platform-independent Jump List snapshot from <see cref="RecentWorkspacesStore"/> entries.
    /// Includes recent folders and <c>.code-workspace</c> files (preserving pinned/recency order) plus a
    /// "New Window" taskbar task.
    /// </summary>
    internal static JumpListSnapshot BuildSnapshot(
        IReadOnlyList<RecentWorkspaceEntry> entries,
        string executablePath,
        string recentCategoryTitle,
        string newWindowTitle,
        int maxRecentItems = DefaultMaxRecentItems,
        Func<string, RecentEntryKind, bool>? pathExists = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int limit = Math.Clamp(maxRecentItems, 1, 20);
        string category = string.IsNullOrWhiteSpace(recentCategoryTitle) ? "Recent" : recentCategoryTitle.Trim();
        string newWindow = string.IsNullOrWhiteSpace(newWindowTitle) ? "New Window" : newWindowTitle.Trim();

        List<JumpListItemSpec> recentItems = [with(capacity: Math.Min(entries.Count, limit))];
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count && recentItems.Count < limit; i++)
            {
                var entry = entries[i];
                if (entry.Kind is not (RecentEntryKind.Folder or RecentEntryKind.WorkspaceFile))
                    continue;
                if (string.IsNullOrWhiteSpace(entry.Path))
                    continue;

                var path = entry.Path.Trim();
                if (!seen.Add(path))
                    continue;
                if (pathExists is not null && !pathExists(path, entry.Kind))
                    continue;

                string title = !string.IsNullOrWhiteSpace(entry.DisplayName)
                    ? entry.DisplayName.Trim()
                    : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(title))
                    title = path;

                recentItems.Add(new JumpListItemSpec(
                    Title: title,
                    Description: path,
                    ExecutablePath: executablePath,
                    Arguments: QuoteWindowsCommandLineArgument(path),
                    IconPath: executablePath,
                    IconIndex: 0));
            }
        }

        JumpListItemSpec[] tasks = string.IsNullOrWhiteSpace(executablePath)
            ? []
            : [
                new JumpListItemSpec(
                    Title: newWindow,
                    Description: newWindow,
                    ExecutablePath: executablePath,
                    Arguments: "--new-window",
                    IconPath: executablePath,
                    IconIndex: 0),
            ];

        return new JumpListSnapshot(AppUserModelId, category, recentItems, tasks);
    }

    /// <summary>
    /// Quotes a single argument following Windows <c>CommandLineToArgvW</c> rules (including trailing
    /// backslashes such as drive roots like <c>C:\</c>).
    /// </summary>
    internal static string QuoteWindowsCommandLineArgument(string argument)
    {
        if (string.IsNullOrEmpty(argument))
            return "\"\"";

        var sb = new StringBuilder(argument.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        for (int i = 0; i < argument.Length; i++)
        {
            char c = argument[i];
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// Coalesces and applies the Jump List on a background STA thread on Windows. Safe no-op on macOS/Linux.
    /// </summary>
    internal static void ScheduleSync(
        IReadOnlyList<RecentWorkspaceEntry> entries,
        string recentCategoryTitle,
        string newWindowTitle)
    {
        if (!OperatingSystem.IsWindows())
            return;

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return;

        // Avoid polluting the Windows taskbar when invoked under dotnet.exe / testhost.exe.
        string exeName = Path.GetFileName(exePath);
        if (exeName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase))
            return;

        var snapshot = BuildSnapshot(
            entries,
            exePath,
            recentCategoryTitle,
            newWindowTitle,
            DefaultMaxRecentItems,
            static (path, kind) => kind == RecentEntryKind.Folder ? Directory.Exists(path) : File.Exists(path));

        bool startWorker = false;
        lock (SyncGate)
        {
            pendingSnapshot = snapshot;
            if (!workerRunning)
            {
                workerRunning = true;
                startWorker = true;
            }
        }

        if (!startWorker)
            return;

        var thread = new Thread(RunStaWorker)
        {
            IsBackground = true,
            Name = "awacode-win-jumplist",
        };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void RunStaWorker()
    {
        while (true)
        {
            JumpListSnapshot? next;
            lock (SyncGate)
            {
                next = pendingSnapshot;
                pendingSnapshot = null;
                if (next is null)
                {
                    workerRunning = false;
                    return;
                }
            }

            try
            {
                ApplySnapshotOnSta(next);
            }
            catch
            {
                // Best-effort Windows Shell integration; never crash the workbench.
            }
        }
    }

    private static void ApplySnapshotOnSta(JumpListSnapshot snapshot)
    {
        if (!OperatingSystem.IsWindows())
            return;

        IntPtr destList = IntPtr.Zero;
        IntPtr removedArray = IntPtr.Zero;
        IntPtr recentCollection = IntPtr.Zero;
        IntPtr recentArray = IntPtr.Zero;
        IntPtr tasksCollection = IntPtr.Zero;
        IntPtr tasksArray = IntPtr.Zero;
        bool listBegun = false;

        try
        {
            Guid clsid = ClsidDestinationList;
            Guid iid = IidICustomDestinationList;
            if (CoCreateInstance(&clsid, IntPtr.Zero, ClsCtxInProcServer, &iid, &destList) < 0 || destList == IntPtr.Zero)
                return;

            fixed (char* appIdPtr = snapshot.AppUserModelId)
            {
                if (InvokeSetAppId(destList, appIdPtr) < 0)
                    return;
            }

            uint minSlots = 0;
            Guid iidArray = IidIObjectArray;
            if (InvokeBeginList(destList, &minSlots, &iidArray, &removedArray) < 0)
                return;
            listBegun = true;

            int maxSlots = minSlots > 0 ? Math.Clamp((int)minSlots, DefaultMaxRecentItems, 20) : DefaultMaxRecentItems;
            if (snapshot.RecentItems.Count > 0)
            {
                recentCollection = CreateObjectCollection(snapshot.RecentItems, maxSlots);
                if (recentCollection != IntPtr.Zero &&
                    QueryInterface(recentCollection, IidIObjectArray, out recentArray) &&
                    recentArray != IntPtr.Zero)
                {
                    fixed (char* categoryPtr = snapshot.RecentCategoryTitle)
                    {
                        _ = InvokeAppendCategory(destList, categoryPtr, recentArray);
                    }
                }
            }

            if (snapshot.Tasks.Count > 0)
            {
                tasksCollection = CreateObjectCollection(snapshot.Tasks, snapshot.Tasks.Count);
                if (tasksCollection != IntPtr.Zero &&
                    QueryInterface(tasksCollection, IidIObjectArray, out tasksArray) &&
                    tasksArray != IntPtr.Zero)
                {
                    _ = InvokeAddUserTasks(destList, tasksArray);
                }
            }

            if (InvokeCommitList(destList) >= 0)
                listBegun = false;
        }
        finally
        {
            if (listBegun && destList != IntPtr.Zero)
                _ = InvokeAbortList(destList);

            Release(tasksArray);
            Release(tasksCollection);
            Release(recentArray);
            Release(recentCollection);
            Release(removedArray);
            Release(destList);
        }
    }

    private static IntPtr CreateObjectCollection(IReadOnlyList<JumpListItemSpec> items, int maxItems)
    {
        IntPtr collection = IntPtr.Zero;
        Guid clsid = ClsidEnumerableObjectCollection;
        Guid iid = IidIObjectCollection;
        if (CoCreateInstance(&clsid, IntPtr.Zero, ClsCtxInProcServer, &iid, &collection) < 0 || collection == IntPtr.Zero)
            return IntPtr.Zero;

        int added = 0;
        int count = Math.Min(items.Count, maxItems);
        for (int i = 0; i < count; i++)
        {
            IntPtr link = CreateShellLink(items[i]);
            if (link == IntPtr.Zero)
                continue;
            try
            {
                if (InvokeAddObject(collection, link) >= 0)
                    added++;
            }
            finally
            {
                Release(link);
            }
        }

        if (added == 0)
        {
            Release(collection);
            return IntPtr.Zero;
        }
        return collection;
    }

    private static IntPtr CreateShellLink(JumpListItemSpec item)
    {
        IntPtr link = IntPtr.Zero;
        IntPtr propStore = IntPtr.Zero;
        try
        {
            Guid clsid = ClsidShellLink;
            Guid iid = IidIShellLinkW;
            if (CoCreateInstance(&clsid, IntPtr.Zero, ClsCtxInProcServer, &iid, &link) < 0 || link == IntPtr.Zero)
                return IntPtr.Zero;

            fixed (char* exePtr = item.ExecutablePath)
            {
                if (InvokeShellLinkSetPath(link, exePtr) < 0)
                    goto Fail;
            }
            fixed (char* argsPtr = item.Arguments)
            {
                if (InvokeShellLinkSetArguments(link, argsPtr) < 0)
                    goto Fail;
            }
            fixed (char* descPtr = item.Description)
            {
                _ = InvokeShellLinkSetDescription(link, descPtr);
            }
            fixed (char* iconPtr = item.IconPath)
            {
                _ = InvokeShellLinkSetIconLocation(link, iconPtr, item.IconIndex);
            }

            if (!QueryInterface(link, IidIPropertyStore, out propStore) || propStore == IntPtr.Zero)
                goto Fail;

            var key = new PropertyKey { FormatId = FmtIdSummaryInformation, PropertyId = PidTitle };
            var value = new PropVariant
            {
                Vt = VtLpwstr,
                Value = Marshal.StringToCoTaskMemUni(item.Title),
            };
            try
            {
                if (InvokePropertyStoreSetValue(propStore, &key, &value) < 0)
                    goto Fail;
                if (InvokePropertyStoreCommit(propStore) < 0)
                    goto Fail;
            }
            finally
            {
                _ = PropVariantClear(&value);
            }

            IntPtr result = link;
            link = IntPtr.Zero;
            return result;
        }
        finally
        {
            Release(propStore);
            Release(link);
        }

    Fail:
        Release(propStore);
        Release(link);
        return IntPtr.Zero;
    }

    // ---- Raw COM vtable helpers (Native AOT & Trimming safe) ----

    private static IntPtr* VTable(IntPtr obj) => *(IntPtr**)obj;

    private static bool QueryInterface(IntPtr obj, Guid iid, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (obj == IntPtr.Zero) return false;
        IntPtr outPtr = IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VTable(obj)[0];
        int hr = fn(obj, &iid, &outPtr);
        if (hr < 0 || outPtr == IntPtr.Zero) return false;
        result = outPtr;
        return true;
    }

    private static void Release(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)VTable(obj)[2];
        _ = fn(obj);
    }

    private static int InvokeSetAppId(IntPtr destList, char* appId) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)VTable(destList)[3])(destList, appId);

    private static int InvokeBeginList(IntPtr destList, uint* minSlots, Guid* riid, IntPtr* ppv) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint*, Guid*, IntPtr*, int>)VTable(destList)[4])(destList, minSlots, riid, ppv);

    private static int InvokeAppendCategory(IntPtr destList, char* category, IntPtr objectArray) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, int>)VTable(destList)[5])(destList, category, objectArray);

    private static int InvokeAddUserTasks(IntPtr destList, IntPtr objectArray) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VTable(destList)[7])(destList, objectArray);

    private static int InvokeCommitList(IntPtr destList) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(destList)[8])(destList);

    private static int InvokeAbortList(IntPtr destList) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(destList)[11])(destList);

    private static int InvokeAddObject(IntPtr collection, IntPtr item) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VTable(collection)[5])(collection, item);

    private static int InvokeShellLinkSetDescription(IntPtr link, char* desc) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)VTable(link)[7])(link, desc);

    private static int InvokeShellLinkSetArguments(IntPtr link, char* args) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)VTable(link)[11])(link, args);

    private static int InvokeShellLinkSetIconLocation(IntPtr link, char* iconPath, int iconIndex) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)VTable(link)[17])(link, iconPath, iconIndex);

    private static int InvokeShellLinkSetPath(IntPtr link, char* path) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)VTable(link)[20])(link, path);

    private static int InvokePropertyStoreSetValue(IntPtr propStore, PropertyKey* key, PropVariant* value) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, PropertyKey*, PropVariant*, int>)VTable(propStore)[6])(propStore, key, value);

    private static int InvokePropertyStoreCommit(IntPtr propStore) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(propStore)[7])(propStore);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Value;
        public IntPtr Padding;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* rclsid, IntPtr pUnkOuter, uint dwClsContext, Guid* riid, IntPtr* ppv);

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(PropVariant* pvar);
}
