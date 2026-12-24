using System.Globalization;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Core.Workspace;
using AwA.Code.Desktop.Configuration;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Represents one root folder mounted inside a single-root or multi-root workspace.
/// </summary>
public sealed record WorkspaceRootFolder(
    string FullPath,
    string DisplayName,
    bool IsPrimary);

/// <summary>
/// True multi-root workspace coordinator for <see cref="Workbench"/>:
/// supports multiple folders from <c>.code-workspace</c> manifests or dynamic Add/Remove Folder
/// commands, per-root Explorer trees, multi-root file watchers, multi-root Search &amp; Quick Open,
/// and atomic <c>.code-workspace</c> persistence via <see cref="CodeWorkspaceFile.SaveToFileAsync"/>.
/// </summary>
public sealed partial class Workbench
{
    private readonly State<IReadOnlyList<WorkspaceRootFolder>> workspaceRoots =
        new(Array.Empty<WorkspaceRootFolder>());
    private readonly Dictionary<string, WorkspaceFileWatcher> additionalRootWatchers =
        new(Documents.PathComparer);

    internal State<IReadOnlyList<WorkspaceRootFolder>> WorkspaceRootsState => workspaceRoots;

    /// <summary>All root folders currently mounted in this workspace (1 for single folder, >=2 for multi-root).</summary>
    public IReadOnlyList<WorkspaceRootFolder> WorkspaceRoots => workspaceRoots.Peek();

    /// <summary>True when two or more workspace root folders are mounted simultaneously.</summary>
    public bool IsMultiRootWorkspace => workspaceRoots.Peek().Count > 1;

    /// <summary>Optional test hook bypassing OS folder picker for Add Folder to Workspace.</summary>
    internal Func<Task<string?>>? AddRootFolderOverrideForTesting { get; set; }

    /// <summary>Optional test hook bypassing OS save dialog for Save Workspace As.</summary>
    internal Func<string?, Task<string?>>? SaveWorkspaceAsOverrideForTesting { get; set; }

    internal void SyncWorkspaceRootsOnUi(string primaryFolder, CodeWorkspaceDocument? codeWorkspace)
    {
        List<WorkspaceRootFolder> next = [with(capacity: Math.Max(2, codeWorkspace?.Folders.Count ?? 1))];
        var seenReal = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        void TryAddRoot(string? path, string? explicitName)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!Directory.Exists(full))
                    return;

                var real = LanguageServerConfigParser.NormalizePathWithRealTarget(full);
                if (!seenReal.Add(real))
                    return;

                var name = !string.IsNullOrWhiteSpace(explicitName)
                    ? explicitName.Trim()
                    : (Path.GetFileName(full) is { Length: > 0 } baseName ? baseName : full);
                next.Add(new WorkspaceRootFolder(full, name, IsPrimary: next.Count == 0));
            }
            catch
            {
                // Skip invalid or inaccessible folder entries cleanly.
            }
        }

        if (codeWorkspace is { Folders.Count: > 0 })
        {
            for (int i = 0; i < codeWorkspace.Folders.Count; i++)
            {
                var f = codeWorkspace.Folders[i];
                TryAddRoot(f.ResolvedPath, f.ExplicitName ?? f.DisplayName);
            }
        }

        if (next.Count == 0 && !string.IsNullOrWhiteSpace(primaryFolder))
            TryAddRoot(primaryFolder, explicitName: null);

        workspaceRoots.Value = next.Count == 0 ? Array.Empty<WorkspaceRootFolder>() : next.ToArray();
        SyncAdditionalRootWatchersOnUi();
        ExpandAdditionalWorkspaceRootsOnUi();
        InvalidateQuickOpenFileIndex();
    }

    /// <summary>
    /// Adds an additional root folder to the current workspace, mounting it in Explorer,
    /// starting a live file watcher, and including it in Quick Open and Workspace Search.
    /// </summary>
    public async Task<bool> AddFolderToWorkspaceAsync(
        string folderPath,
        string? displayName = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || IsTeardownStarted || !WindowScope.IsActive)
            return false;

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath.Trim()));
        }
        catch
        {
            return false;
        }

        if (!Directory.Exists(normalized))
            return false;

        // If no folder is open yet, open this folder as the primary workspace directly.
        if (string.IsNullOrWhiteSpace(folder.Peek()))
        {
            await SwitchWorkspaceAsync(normalized, ct).ConfigureAwait(false);
            return true;
        }

        (bool added, WorkspaceRootFolder[] updatedRoots) = await InvokeOnUiAsync(() =>
        {
            var currentRoots = workspaceRoots.Peek();
            var targetReal = LanguageServerConfigParser.NormalizePathWithRealTarget(normalized);
            var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

            List<WorkspaceRootFolder> updated = [with(capacity: currentRoots.Count + 1)];
            if (currentRoots.Count == 0 && folder.Peek() is { Length: > 0 } primary)
            {
                var pNorm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(primary));
                var pName = Path.GetFileName(pNorm) is { Length: > 0 } primaryBaseName ? primaryBaseName : pNorm;
                updated.Add(new WorkspaceRootFolder(pNorm, pName, IsPrimary: true));
            }
            else
            {
                for (int i = 0; i < currentRoots.Count; i++)
                    updated.Add(currentRoots[i]);
            }

            for (int i = 0; i < updated.Count; i++)
            {
                var existingReal = LanguageServerConfigParser.NormalizePathWithRealTarget(updated[i].FullPath);
                if (comparer.Equals(existingReal, targetReal))
                    return (false, Array.Empty<WorkspaceRootFolder>());
            }

            var resolvedName = !string.IsNullOrWhiteSpace(displayName)
                ? displayName.Trim()
                : (Path.GetFileName(normalized) is { Length: > 0 } bn ? bn : normalized);
            updated.Add(new WorkspaceRootFolder(normalized, resolvedName, IsPrimary: updated.Count == 0));

            var snapshot = updated.ToArray();
            workspaceRoots.Value = snapshot;
            SyncAdditionalRootWatchersOnUi();
            ExpandAdditionalWorkspaceRootsOnUi();
            InvalidateQuickOpenFileIndex();
            sidebar.Value = View.Files;
            return (true, snapshot);
        }, ct).ConfigureAwait(false);

        if (added)
        {
            await SyncDynamicWorkspaceRootsSubsystemsAsync(
                updatedRoots,
                savedWorkspaceFilePath: null,
                ct).ConfigureAwait(false);
        }

        return added;
    }

    /// <summary>
    /// Removes a root folder from a multi-root workspace. When the primary folder is removed while
    /// another folder remains, the next folder is cleanly promoted to primary.
    /// </summary>
    public bool RemoveFolderFromWorkspaceOnUi(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || IsTeardownStarted)
            return false;

        var currentRoots = workspaceRoots.Peek();
        if (currentRoots.Count <= 1)
            return false;

        string targetReal;
        try
        {
            targetReal = LanguageServerConfigParser.NormalizePathWithRealTarget(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath.Trim())));
        }
        catch
        {
            return false;
        }

        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        List<WorkspaceRootFolder> remaining = [with(capacity: currentRoots.Count - 1)];
        bool removed = false;
        bool removedPrimary = false;
        string? removedPath = null;

        for (int i = 0; i < currentRoots.Count; i++)
        {
            var r = currentRoots[i];
            var real = LanguageServerConfigParser.NormalizePathWithRealTarget(r.FullPath);
            if (!removed && comparer.Equals(real, targetReal))
            {
                removed = true;
                removedPrimary = r.IsPrimary;
                removedPath = r.FullPath;
                continue;
            }
            remaining.Add(r with { IsPrimary = remaining.Count == 0 });
        }

        if (!removed || remaining.Count == 0)
            return false;

        var remainingSnapshot = remaining.ToArray();
        workspaceRoots.Value = remainingSnapshot;

        // Prune expanded directory entries rooted inside the removed folder.
        if (removedPath is not null)
        {
            var map = expanded.Peek();
            var nextMap = new Dictionary<string, Entry[]>(map.Count, Documents.PathComparer);
            foreach (var kv in map)
            {
                var kvReal = LanguageServerConfigParser.NormalizePathWithRealTarget(kv.Key);
                if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(kvReal, targetReal))
                    nextMap[kv.Key] = kv.Value;
            }
            expanded.Value = nextMap;
        }

        if (removedPrimary)
        {
            var newPrimary = remainingSnapshot[0].FullPath;
            folder.Value = newPrimary;
            StartWorkspaceFileWatcherOnUi(newPrimary);
        }

        SyncAdditionalRootWatchersOnUi();
        InvalidateQuickOpenFileIndex();
        ScheduleDynamicWorkspaceRootsSync(remainingSnapshot, savedWorkspaceFilePath: null);
        return true;
    }

    /// <summary>
    /// Removes a root folder from a multi-root workspace and awaits full synchronization across
    /// Configuration, Workspace Trust, Extension Host, and Language Services.
    /// </summary>
    public async Task<bool> RemoveFolderFromWorkspaceAsync(string folderPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || IsTeardownStarted || !WindowScope.IsActive)
            return false;

        (bool removed, WorkspaceRootFolder[] remaining) = await InvokeOnUiAsync(() =>
        {
            if (!RemoveFolderFromWorkspaceCoreOnUi(folderPath, out var nextRoots))
                return (false, Array.Empty<WorkspaceRootFolder>());
            return (true, nextRoots);
        }, ct).ConfigureAwait(false);

        if (!removed)
            return false;

        await SyncDynamicWorkspaceRootsSubsystemsAsync(
            remaining,
            savedWorkspaceFilePath: null,
            ct).ConfigureAwait(false);
        return true;
    }

    private bool RemoveFolderFromWorkspaceCoreOnUi(string folderPath, out WorkspaceRootFolder[] remainingSnapshot)
    {
        remainingSnapshot = Array.Empty<WorkspaceRootFolder>();
        if (string.IsNullOrWhiteSpace(folderPath) || IsTeardownStarted)
            return false;

        var currentRoots = workspaceRoots.Peek();
        if (currentRoots.Count <= 1)
            return false;

        string targetReal;
        try
        {
            targetReal = LanguageServerConfigParser.NormalizePathWithRealTarget(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath.Trim())));
        }
        catch
        {
            return false;
        }

        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        List<WorkspaceRootFolder> remaining = [with(capacity: currentRoots.Count - 1)];
        bool removed = false;
        bool removedPrimary = false;
        string? removedPath = null;

        for (int i = 0; i < currentRoots.Count; i++)
        {
            var r = currentRoots[i];
            var real = LanguageServerConfigParser.NormalizePathWithRealTarget(r.FullPath);
            if (!removed && comparer.Equals(real, targetReal))
            {
                removed = true;
                removedPrimary = r.IsPrimary;
                removedPath = r.FullPath;
                continue;
            }
            remaining.Add(r with { IsPrimary = remaining.Count == 0 });
        }

        if (!removed || remaining.Count == 0)
            return false;

        remainingSnapshot = remaining.ToArray();
        workspaceRoots.Value = remainingSnapshot;

        if (removedPath is not null)
        {
            var map = expanded.Peek();
            var nextMap = new Dictionary<string, Entry[]>(map.Count, Documents.PathComparer);
            foreach (var kv in map)
            {
                var kvReal = LanguageServerConfigParser.NormalizePathWithRealTarget(kv.Key);
                if (!LanguageServerConfigParser.IsPathEqualOrUnderDirectory(kvReal, targetReal))
                    nextMap[kv.Key] = kv.Value;
            }
            expanded.Value = nextMap;
        }

        if (removedPrimary)
        {
            var newPrimary = remainingSnapshot[0].FullPath;
            folder.Value = newPrimary;
            StartWorkspaceFileWatcherOnUi(newPrimary);
        }

        SyncAdditionalRootWatchersOnUi();
        InvalidateQuickOpenFileIndex();
        return true;
    }

    /// <summary>
    /// Saves the current multi-root (or single-root) workspace folders to a VS Code
    /// <c>.code-workspace</c> manifest file via <see cref="CodeWorkspaceFile.SaveToFileAsync"/>.
    /// </summary>
    public async Task<CodeWorkspaceDocument?> SaveWorkspaceAsAsync(
        string targetWorkspaceFilePath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetWorkspaceFilePath);
        ct.ThrowIfCancellationRequested();

        if (IsTeardownStarted || !WindowScope.IsActive)
            return null;

        var destPath = Path.GetFullPath(targetWorkspaceFilePath.Trim());
        if (!destPath.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase))
            destPath += ".code-workspace";

        var destDir = Path.GetDirectoryName(destPath) ?? string.Empty;
        var roots = await InvokeOnUiAsync(() => GetEffectiveWorkspaceRootsOnUi(), ct).ConfigureAwait(false);
        if (roots.Count == 0)
            return null;

        List<CodeWorkspaceFolderEntry> entries = [with(capacity: roots.Count)];
        for (int i = 0; i < roots.Count; i++)
        {
            var r = roots[i];
            string rawPath = r.FullPath;
            if (!string.IsNullOrEmpty(destDir))
            {
                try
                {
                    var rel = Path.GetRelativePath(destDir, r.FullPath);
                    if (!string.IsNullOrEmpty(rel) && !Path.IsPathRooted(rel))
                        rawPath = rel.Replace('\\', '/');
                }
                catch
                {
                    rawPath = r.FullPath;
                }
            }

            var defaultBaseName = Path.GetFileName(r.FullPath);
            string? explicitName = !string.Equals(r.DisplayName, defaultBaseName, StringComparison.Ordinal)
                ? r.DisplayName
                : null;

            entries.Add(new CodeWorkspaceFolderEntry(
                RawPath: rawPath,
                ResolvedPath: r.FullPath,
                DisplayName: r.DisplayName,
                ExplicitName: explicitName));
        }

        var existing = CurrentCodeWorkspace;
        var doc = new CodeWorkspaceDocument(
            FilePath: destPath,
            Folders: entries,
            SettingsRawJson: existing?.SettingsRawJson,
            LaunchRawJson: existing?.LaunchRawJson,
            TasksRawJson: existing?.TasksRawJson,
            Extensions: existing?.Extensions ?? CodeWorkspaceExtensionsSection.Empty,
            Diagnostics: []);

        await CodeWorkspaceFile.SaveToFileAsync(doc, destPath, ct).ConfigureAwait(false);

        Volatile.Write(ref activeCodeWorkspace, doc);
        if (uiDispatcher.IsAlive && WindowScope.IsActive)
        {
            await InvokeOnUiAsync(() =>
            {
                currentCodeWorkspace.Value = doc;
                return true;
            }, ct).ConfigureAwait(false);
        }

        await SyncDynamicWorkspaceRootsSubsystemsAsync(
            roots,
            savedWorkspaceFilePath: destPath,
            ct).ConfigureAwait(false);

        try
        {
            await RecordWorkspaceOrFileOpenedAsync(destPath, RecentEntryKind.WorkspaceFile, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best-effort recent workspace recording.
        }

        return doc;
    }

    internal IReadOnlyList<WorkspaceRootFolder> GetEffectiveWorkspaceRootsOnUi()
    {
        var roots = workspaceRoots.Peek();
        if (roots.Count > 0)
            return roots;

        var primary = folder.Peek();
        if (string.IsNullOrWhiteSpace(primary))
            return Array.Empty<WorkspaceRootFolder>();

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(primary));
        var name = Path.GetFileName(full) is { Length: > 0 } bn ? bn : full;
        return [new WorkspaceRootFolder(full, name, IsPrimary: true)];
    }

    internal bool TryFindOwningWorkspaceRoot(string candidateFullPath, out string? matchedRoot)
    {
        matchedRoot = null;
        if (string.IsNullOrWhiteSpace(candidateFullPath))
            return false;

        string realCandidate;
        try
        {
            realCandidate = LanguageServerConfigParser.NormalizePathWithRealTarget(candidateFullPath);
        }
        catch
        {
            return false;
        }

        string? best = null;
        int bestLen = -1;

        void Consider(string? rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
                return;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
                var realRoot = LanguageServerConfigParser.NormalizePathWithRealTarget(full);
                if (LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realCandidate, realRoot) &&
                    realRoot.Length > bestLen)
                {
                    best = full;
                    bestLen = realRoot.Length;
                }
            }
            catch
            {
            }
        }

        var roots = workspaceRoots.Peek();
        for (int i = 0; i < roots.Count; i++)
            Consider(roots[i].FullPath);

        if (configuration is not null)
        {
            var configFolders = configuration.Snapshot.WorkspaceFolders;
            for (int i = 0; i < configFolders.Count; i++)
                Consider(configFolders[i].FullPath);
        }

        Consider(folder.Peek());

        if (best is not null)
        {
            matchedRoot = best;
            return true;
        }

        return false;
    }

    internal void PickAndAddFolderToWorkspaceOnUi()
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        if (AddRootFolderOverrideForTesting is { } testPicker)
        {
            Tasks.Run(
                DiagnosticCategories.Workspace,
                "workspace.add_root_folder",
                async ct =>
                {
                    var picked = await testPicker().ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(picked))
                        await AddFolderToWorkspaceAsync(picked, displayName: null, ct).ConfigureAwait(false);
                },
                epoch: WorkspaceEpoch);
            return;
        }

        if (ResolveSupportedStorageProviderOnUi() is not { } storage)
            return;

        var folderDialogTask = storage.OpenFolderAsync(
            new FilePickerOptions
            {
                Title = L("multiRoot.addFolderTitle"),
            });
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.add_root_folder",
            async ct =>
            {
                var picked = (await folderDialogTask.ConfigureAwait(false))?.Path;

                if (!string.IsNullOrWhiteSpace(picked))
                    await AddFolderToWorkspaceAsync(picked, displayName: null, ct).ConfigureAwait(false);
            },
            epoch: WorkspaceEpoch);
    }

    internal void PickAndSaveWorkspaceAsOnUi()
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        var defaultDir = CurrentCodeWorkspace is { FilePath.Length: > 0 } cw
            ? Path.GetDirectoryName(cw.FilePath)
            : (folder.Peek() is { Length: > 0 } currentDir ? currentDir : null);

        if (SaveWorkspaceAsOverrideForTesting is { } testPicker)
        {
            Tasks.Run(
                DiagnosticCategories.Workspace,
                "workspace.save_as",
                async ct =>
                {
                    var dest = await testPicker(defaultDir).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(dest))
                    {
                        var saved = await SaveWorkspaceAsAsync(dest, ct).ConfigureAwait(false);
                        if (saved is not null)
                        {
                            Post(() => ShowNotificationOnUi(
                                NotificationSeverity.Info,
                                L("multiRoot.savedWorkspaceFile", Path.GetFileName(saved.FilePath)),
                                source: L("workbench.workspace")));
                        }
                    }
                },
                epoch: WorkspaceEpoch);
            return;
        }

        if (ResolveSupportedStorageProviderOnUi() is not { } storage)
            return;

        var suggestedName = FolderName is { Length: > 0 } fn ? fn + ".code-workspace" : "workspace.code-workspace";
        var saveDialogTask = storage.SaveFileAsync(
            new FilePickerOptions
            {
                Title = L("multiRoot.saveWorkspaceAsTitle"),
                SuggestedFileName = suggestedName,
                DefaultExtension = "code-workspace",
            });
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.save_as",
            async ct =>
            {
                var dest = (await saveDialogTask.ConfigureAwait(false))?.Path;

                if (!string.IsNullOrWhiteSpace(dest))
                {
                    var saved = await SaveWorkspaceAsAsync(dest, ct).ConfigureAwait(false);
                    if (saved is not null)
                    {
                        Post(() => ShowNotificationOnUi(
                            NotificationSeverity.Info,
                            L("multiRoot.savedWorkspaceFile", Path.GetFileName(saved.FilePath)),
                            source: L("workbench.workspace")));
                    }
                }
            },
            epoch: WorkspaceEpoch);
    }

    internal void OpenRemoveRootFolderQuickPickOnUi()
    {
        var roots = workspaceRoots.Peek();
        if (roots.Count <= 1)
        {
            ShowNotificationOnUi(NotificationSeverity.Info, L("multiRoot.cannotRemoveOnlyFolder"), source: L("workbench.workspace"));
            return;
        }

        var snapshot = roots.ToArray();
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.remove_root_folder_pick",
            async ct =>
            {
                var items = new ExtensionQuickPickItem[snapshot.Length];
                for (int i = 0; i < snapshot.Length; i++)
                {
                    var r = snapshot[i];
                    items[i] = new ExtensionQuickPickItem(
                        Handle: i + 1,
                        Label: r.DisplayName,
                        Description: r.FullPath);
                }

                var pick = await ShowQuickPickAsync(
                    new ExtensionQuickPickOptions(
                        Title: L("multiRoot.removeFolderTitle"),
                        PlaceHolder: L("multiRoot.removeFolderPlaceholder")),
                    Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                    ct).ConfigureAwait(false);

                if (pick is not { SelectedHandles: { Count: > 0 } handles })
                    return;

                var idx = handles[0] - 1;
                if (idx < 0 || idx >= snapshot.Length)
                    return;

                var chosen = snapshot[idx];
                bool removed = await RemoveFolderFromWorkspaceAsync(chosen.FullPath, ct).ConfigureAwait(false);
                if (removed && WindowScope.IsActive && !IsTeardownStarted)
                {
                    Post(() => ShowNotificationOnUi(
                        NotificationSeverity.Info,
                        L("multiRoot.removedFolder", chosen.DisplayName),
                        source: L("workbench.workspace")));
                }
            },
            epoch: WorkspaceEpoch);
    }

    private void ExpandAdditionalWorkspaceRootsOnUi()
    {
        var roots = workspaceRoots.Peek();
        if (roots.Count <= 1)
            return;

        var currentMap = expanded.Peek();
        Dictionary<string, Entry[]>? nextMap = null;
        for (int i = 0; i < roots.Count; i++)
        {
            var rootPath = roots[i].FullPath;
            if (currentMap.ContainsKey(rootPath))
                continue;

            nextMap ??= new Dictionary<string, Entry[]>(currentMap, Documents.PathComparer);
            try
            {
                nextMap[rootPath] = WorkspaceFiles.Children(rootPath);
            }
            catch
            {
                nextMap[rootPath] = [];
            }
        }

        if (nextMap is not null)
            expanded.Value = nextMap;
    }

    private void SyncAdditionalRootWatchersOnUi()
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
        {
            StopAllAdditionalRootWatchers();
            return;
        }

        var roots = workspaceRoots.Peek();
        var desired = new HashSet<string>(Documents.PathComparer);
        for (int i = 1; i < roots.Count; i++)
            desired.Add(roots[i].FullPath);

        List<WorkspaceFileWatcher>? toDispose = null;
        long capturedWorkspaceEpoch = WorkspaceEpoch;
        long capturedUiEpoch = uiDispatcher.CurrentEpoch;

        lock (fileWatcherGate)
        {
            List<string>? staleKeys = null;
            foreach (var kv in additionalRootWatchers)
            {
                if (!desired.Contains(kv.Key))
                {
                    staleKeys ??= [with(capacity: 4)];
                    staleKeys.Add(kv.Key);
                    toDispose ??= [with(capacity: 4)];
                    toDispose.Add(kv.Value);
                }
            }

            if (staleKeys is not null)
            {
                for (int i = 0; i < staleKeys.Count; i++)
                    additionalRootWatchers.Remove(staleKeys[i]);
            }

            for (int i = 1; i < roots.Count; i++)
            {
                var rootPath = roots[i].FullPath;
                if (additionalRootWatchers.ContainsKey(rootPath) || !Directory.Exists(rootPath))
                    continue;

                var watcher = new WorkspaceFileWatcher(rootPath);
                var capturedRoot = rootPath;
                watcher.BatchReady += batch =>
                {
                    if (IsTeardownStarted || !WindowScope.IsActive || !uiDispatcher.IsAlive)
                        return;

                    PostForEpoch(
                        capturedUiEpoch,
                        () => HandleWorkspaceFileWatchBatchOnUi(batch, capturedRoot, capturedWorkspaceEpoch, capturedUiEpoch),
                        DiagnosticCategories.Workspace,
                        "workspace.multi_root_fsw_batch");
                };

                if (watcher.Start())
                {
                    additionalRootWatchers[rootPath] = watcher;
                }
                else
                {
                    try { watcher.Dispose(); } catch { }
                }
            }
        }

        if (toDispose is not null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                try { toDispose[i].Dispose(); } catch { }
            }
        }
    }

    internal void StopAllAdditionalRootWatchers()
    {
        List<WorkspaceFileWatcher>? toDispose = null;
        lock (fileWatcherGate)
        {
            if (additionalRootWatchers.Count > 0)
            {
                toDispose = [with(capacity: additionalRootWatchers.Count)];
                foreach (var w in additionalRootWatchers.Values)
                    toDispose.Add(w);
                additionalRootWatchers.Clear();
            }
        }

        if (toDispose is not null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                try { toDispose[i].Dispose(); } catch { }
            }
        }
    }

    private void ScheduleDynamicWorkspaceRootsSync(
        IReadOnlyList<WorkspaceRootFolder> roots,
        string? savedWorkspaceFilePath)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.sync_multi_root",
            ct => SyncDynamicWorkspaceRootsSubsystemsAsync(roots, savedWorkspaceFilePath, ct),
            epoch: WorkspaceEpoch);
    }

    internal async Task SyncDynamicWorkspaceRootsSubsystemsAsync(
        IReadOnlyList<WorkspaceRootFolder> roots,
        string? savedWorkspaceFilePath,
        CancellationToken ct = default)
    {
        InvalidateQuickOpenFileIndex();

        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        var expectedEpoch = WorkspaceEpoch;
        WorkspaceConfigurationTarget target;
        if (!string.IsNullOrWhiteSpace(savedWorkspaceFilePath) && File.Exists(savedWorkspaceFilePath))
        {
            target = new MultiRootWorkspaceFileConfigurationTarget(Path.GetFullPath(savedWorkspaceFilePath));
        }
        else if (roots.Count == 0)
        {
            target = EmptyWorkspaceConfigurationTarget.Instance;
        }
        else if (roots.Count == 1)
        {
            target = new SingleFolderWorkspaceConfigurationTarget(roots[0].FullPath);
        }
        else
        {
            var descriptors = new WorkspaceFolderDescriptor[roots.Count];
            for (int i = 0; i < roots.Count; i++)
                descriptors[i] = new WorkspaceFolderDescriptor(new Uri(roots[i].FullPath), roots[i].FullPath, roots[i].DisplayName);

            var existingFile = CurrentCodeWorkspace?.FilePath;
            target = new MultiRootFoldersConfigurationTarget(
                descriptors,
                !string.IsNullOrWhiteSpace(existingFile) && File.Exists(existingFile) ? existingFile : null);
        }

        Volatile.Write(ref activeWorkspaceTarget, target);
        bool nextTrusted = ComputeWorkspaceTrustForTargetAndRoots(target, roots, configuration.Snapshot);

        var snapshot = await configuration
            .UpdateWorkspaceAsync(target, expectedEpoch, nextTrusted, ct)
            .ConfigureAwait(false);

        if (!WindowScope.IsActive || IsTeardownStarted || WorkspaceEpoch != expectedEpoch)
            return;

        await extensions.SyncWorkspaceTrustAsync().ConfigureAwait(false);

        var hostSnap = ProjectHostConfigurationSnapshot(snapshot);
        extensions.SetConfigurationSnapshot(hostSnap);

        var hostFolders = ConfigurationHostProjector.ToExtensionWorkspaceFolders(snapshot);
        await extensions.SyncWorkspaceFoldersAsync(hostFolders, ct).ConfigureAwait(false);
        await EnqueueHostConfigurationSyncAsync(hostSnap, hostChange: null, expectedEpoch, ct).ConfigureAwait(false);

        if (uiDispatcher.IsAlive && WindowScope.IsActive)
        {
            var uiEpoch = uiDispatcher.CurrentEpoch;
            try
            {
                await InvokeOnUiForEpochAsync(
                    uiEpoch,
                    () =>
                    {
                        ApplyConfigurationToUiOnUiThread(snapshot, change: null, forceApplyWindowGlobals: false);
                        workspaceTrustRevision.Value = workspaceTrustRevision.Peek() + 1;
                        BumpSettingsUiRevision();
                        return true;
                    },
                    ct,
                    DiagnosticCategories.Workspace,
                    "workspace.multi_root_config_apply").ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Window unmounted or epoch advanced.
            }
        }

        NotifyLanguageServicesConfigurationOrTrustChanged();
    }

    private void InvalidateQuickOpenFileIndex()
    {
        lock (quickOpenGate)
        {
            cachedQuickOpenWorkspaceFiles = [];
            cachedQuickOpenFileIndexEpoch = -1;
        }
    }

    internal void TriggerRefreshAllWorkspaceRootsOnUi()
    {
        var roots = GetEffectiveWorkspaceRootsOnUi();
        if (roots.Count <= 1)
        {
            LoadWorkspace(folder.Peek());
            return;
        }

        var nextMap = new Dictionary<string, Entry[]>(Documents.PathComparer);
        var prev = expanded.Peek();
        for (int i = 0; i < roots.Count; i++)
        {
            var rPath = roots[i].FullPath;
            try { nextMap[rPath] = WorkspaceFiles.Children(rPath); }
            catch { nextMap[rPath] = []; }
        }

        foreach (var kv in prev)
        {
            if (nextMap.ContainsKey(kv.Key))
                continue;
            if (!Directory.Exists(kv.Key))
                continue;
            try { nextMap[kv.Key] = WorkspaceFiles.Children(kv.Key); }
            catch { }
        }

        expanded.Value = nextMap;
        InvalidateQuickOpenFileIndex();
    }
}
