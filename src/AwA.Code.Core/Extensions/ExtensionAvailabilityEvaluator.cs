using System.Collections.Frozen;

namespace AwA.Code.Core.Extensions;

internal static class ExtensionAvailabilityEvaluator
{
    /// <summary>
    /// Built-in VS Code extension IDs provided by AwA.Code's bundled Extension Host compatibility layer.
    /// Extensions declaring these in <c>extensionDependencies</c> are satisfied without a separate VSIX install.
    /// </summary>
    internal static readonly FrozenSet<string> ProvidedBuiltInExtensionIds = FrozenSet.ToFrozenSet(
        [
            "vscode.git",
            "vscode.git-base",
            "vscode.typescript-language-features",
        ],
        StringComparer.OrdinalIgnoreCase);
    private sealed class EvalState
    {
        public required PersistedExtensionRecord Record { get; init; }
        public required string InstallDirectory { get; init; }
        public required string EntryDirectory { get; init; }
        public string? ResolvedMainEntryPath { get; init; }
        public string? ResolvedBrowserEntryPath { get; init; }
        public string? ResolvedNativeEntryPath { get; init; }
        public InstalledExtensionRollbackInfo? RollbackInfo { get; init; }
        public ExtensionAvailabilityStatus Status { get; set; }
        public List<ExtensionAvailabilityReason> Reasons { get; } = [];
    }

    public static ExtensionCatalogSnapshot BuildSnapshot(
        string profileDirectory,
        ProfileStateDocument state,
        VsixHostEnvironment hostEnvironment,
        IReadOnlyList<string>? recoveryNotices = null)
    {
        var fullProfileDir = Path.GetFullPath(profileDirectory);
        var byId = new Dictionary<string, EvalState>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: Disk integrity, host compatibility, and explicit enablement.
        foreach (var record in state.Extensions)
        {
            var eval = CreateInitialEvaluation(fullProfileDir, record, hostEnvironment);
            byId[record.ExtensionId] = eval;
        }

        // Pass 2 & 3: Fixed-point resolution of dependency graph + command/submenu ID conflicts.
        // Loop converges quickly because statuses only transition monotonically away from Available.
        Dictionary<string, string> finalCommandOwners = new(StringComparer.Ordinal);
        Dictionary<string, string> finalSubmenuOwners = new(StringComparer.Ordinal);
        bool changed = true;
        while (changed)
        {
            changed = false;

            // 2a. Detect dependency cycles and missing/disabled/unavailable dependencies for enabled candidates.
            foreach (var eval in byId.Values)
            {
                if (eval.Status != ExtensionAvailabilityStatus.Available)
                    continue;

                var depReasons = EvaluateDependencies(eval, byId);
                if (depReasons.Count > 0)
                {
                    eval.Status = ExtensionAvailabilityStatus.DependencyBlocked;
                    eval.Reasons.AddRange(depReasons);
                    changed = true;
                }
            }

            // 2b. Command & submenu ID conflict detection in deterministic first-owner priority order.
            var commandOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            var submenuOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            var orderedCandidates = byId.Values
                .Where(static e => e.Status == ExtensionAvailabilityStatus.Available)
                .OrderBy(static e => e.Record.EnableOrder)
                .ThenBy(static e => e.Record.ExtensionId, StringComparer.Ordinal)
                .ToList();

            foreach (var eval in orderedCandidates)
            {
                var conflicts = new List<ExtensionAvailabilityReason>();
                foreach (var cmd in eval.Record.Manifest.Commands)
                {
                    if (commandOwners.TryGetValue(cmd.CommandId, out var existingOwner) &&
                        !string.Equals(existingOwner, eval.Record.ExtensionId, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new ExtensionAvailabilityReason(
                            ExtensionAvailabilityReasonCode.CommandConflict,
                            $"Command '{cmd.CommandId}' conflicts with already active extension '{existingOwner}'.",
                            RelatedExtensionIds: [existingOwner, eval.Record.ExtensionId],
                            Detail: cmd.CommandId));
                    }
                }

                foreach (var submenu in eval.Record.Manifest.Submenus)
                {
                    if (submenuOwners.TryGetValue(submenu.SubmenuId, out var existingOwner) &&
                        !string.Equals(existingOwner, eval.Record.ExtensionId, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new ExtensionAvailabilityReason(
                            ExtensionAvailabilityReasonCode.SubmenuConflict,
                            $"Submenu '{submenu.SubmenuId}' conflicts with already active extension '{existingOwner}'.",
                            RelatedExtensionIds: [existingOwner, eval.Record.ExtensionId],
                            Detail: submenu.SubmenuId));
                    }
                }

                if (conflicts.Count > 0)
                {
                    eval.Status = ExtensionAvailabilityStatus.ConflictBlocked;
                    eval.Reasons.AddRange(conflicts);
                    changed = true;
                }
                else
                {
                    foreach (var cmd in eval.Record.Manifest.Commands)
                        commandOwners[cmd.CommandId] = eval.Record.ExtensionId;
                    foreach (var submenu in eval.Record.Manifest.Submenus)
                        submenuOwners[submenu.SubmenuId] = eval.Record.ExtensionId;
                }
            }

            finalCommandOwners = commandOwners;
            finalSubmenuOwners = submenuOwners;
        }

        var enableOrderById = byId.ToDictionary(
            static kv => kv.Key,
            static kv => kv.Value.Record.EnableOrder,
            StringComparer.OrdinalIgnoreCase);

        // Build immutable descriptors sorted by canonical ExtensionId, stamping live OwnerGeneration on all contributions.
        var descriptors = byId.Values
            .OrderBy(static e => e.Record.ExtensionId, StringComparer.Ordinal)
            .Select(static e =>
            {
                long generation = e.Record.Generation;
                var stampedCommands = e.Record.Manifest.Commands
                    .Select(c => c with { OwnerGeneration = generation })
                    .ToArray();
                var stampedKeybindings = e.Record.Manifest.Keybindings
                    .Select(k => k with { OwnerGeneration = generation })
                    .ToArray();
                var stampedMenus = e.Record.Manifest.Menus
                    .Select(m => m with { OwnerGeneration = generation })
                    .ToArray();
                Array.Sort(stampedMenus, static (a, b) => CompareMenuItems(a, b, 0, 0));
                var stampedSubmenus = e.Record.Manifest.Submenus
                    .Select(s => s with { OwnerGeneration = generation })
                    .ToArray();

                return new InstalledExtensionDescriptor(
                    ExtensionId: e.Record.ExtensionId,
                    Publisher: e.Record.Manifest.Publisher,
                    Name: e.Record.Manifest.Name,
                    Version: e.Record.Version,
                    DisplayName: e.Record.Manifest.DisplayName,
                    PackageSha256: e.Record.PackageSha256,
                    InstallDirectory: e.InstallDirectory,
                    EntryDirectory: e.EntryDirectory,
                    ResolvedMainEntryPath: e.ResolvedMainEntryPath,
                    ResolvedBrowserEntryPath: e.ResolvedBrowserEntryPath,
                    EntryPointKind: e.Record.Manifest.EntryPointKind,
                    Manifest: e.Record.Manifest,
                    Commands: stampedCommands,
                    IsEnabled: e.Record.IsEnabled,
                    Generation: generation,
                    Availability: e.Status,
                    AvailabilityReasons: e.Reasons.ToArray(),
                    RollbackTarget: e.RollbackInfo,
                    InstalledAtUtc: e.Record.InstalledAtUtc,
                    UpdatedAtUtc: e.Record.UpdatedAtUtc,
                    Keybindings: stampedKeybindings,
                    Menus: stampedMenus,
                    Submenus: stampedSubmenus)
                {
                    ResolvedNativeEntryPath = e.ResolvedNativeEntryPath,
                };
            })
            .ToArray();

        var available = descriptors.Where(static d => d.IsAvailable).ToArray();
        var activatableNode = SortTopologically(available.Where(static d => d.CanActivateInNodeHost).ToArray());

        var availableCommands = available
            .SelectMany(static d => d.Commands)
            .Where(cmd => finalCommandOwners.TryGetValue(cmd.CommandId, out var owner) &&
                          string.Equals(owner, cmd.ExtensionId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static c => c.ExtensionId, StringComparer.Ordinal)
            .ThenBy(static c => c.CommandId, StringComparer.Ordinal)
            .ToArray();

        var availableKeybindings = available
            .OrderBy(d => enableOrderById.GetValueOrDefault(d.ExtensionId))
            .ThenBy(static d => d.ExtensionId, StringComparer.Ordinal)
            .SelectMany(static d => d.Keybindings.OrderBy(static k => k.DeclarationOrder))
            .ToArray();

        var availableMenus = available
            .SelectMany(static d => d.Menus)
            .ToArray();
        Array.Sort(availableMenus, (a, b) => CompareMenuItems(
            a,
            b,
            enableOrderById.GetValueOrDefault(a.ExtensionId),
            enableOrderById.GetValueOrDefault(b.ExtensionId)));

        var availableSubmenus = available
            .SelectMany(static d => d.Submenus)
            .Where(sub => finalSubmenuOwners.TryGetValue(sub.SubmenuId, out var owner) &&
                          string.Equals(owner, sub.ExtensionId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static s => s.ExtensionId, StringComparer.Ordinal)
            .ThenBy(static s => s.DeclarationOrder)
            .ThenBy(static s => s.SubmenuId, StringComparer.Ordinal)
            .ToArray();

        return new ExtensionCatalogSnapshot(
            ProfileDirectory: fullProfileDir,
            CatalogVersion: state.CatalogVersion,
            HostEnvironment: hostEnvironment,
            Extensions: descriptors,
            AvailableExtensions: available,
            ActivatableNodeExtensions: activatableNode,
            AvailableCommands: availableCommands,
            RecoveryNotices: recoveryNotices is null ? [] : recoveryNotices.ToArray(),
            AvailableKeybindings: availableKeybindings,
            AvailableMenus: availableMenus,
            AvailableSubmenus: availableSubmenus);
    }

    private static EvalState CreateInitialEvaluation(
        string profileDirectory,
        PersistedExtensionRecord record,
        VsixHostEnvironment hostEnvironment)
    {
        var installDir = ProfileStateStore.ResolveContainedDirectory(profileDirectory, record.RelativeInstallDirectory)
            ?? Path.GetFullPath(Path.Combine(profileDirectory, record.RelativeInstallDirectory));
        var entryDir = Path.GetFullPath(Path.Combine(installDir, "extension"));

        string? resolvedMain = record.RelativeMainEntry is null
            ? null
            : VsixPackageInspector.ResolveAndVerifyInside(entryDir, record.RelativeMainEntry);

        string? resolvedBrowser = record.RelativeBrowserEntry is null
            ? null
            : VsixPackageInspector.ResolveAndVerifyInside(entryDir, record.RelativeBrowserEntry);

        var nativeExecutable = record.Manifest.NativeMain?.ResolveFor(hostEnvironment.TargetPlatform);
        string? resolvedNative = nativeExecutable is null
            ? null
            : VsixPackageInspector.ResolveNativeExecutableInside(entryDir, nativeExecutable.RelativePath, hostEnvironment.TargetPlatform);

        InstalledExtensionRollbackInfo? rollbackInfo = null;
        if (record.RollbackTarget is not null)
        {
            var rbInstallDir = ProfileStateStore.ResolveContainedDirectory(profileDirectory, record.RollbackTarget.RelativeInstallDirectory);
            if (rbInstallDir is not null)
            {
                var rbEntryDir = Path.GetFullPath(Path.Combine(rbInstallDir, "extension"));
                if (Directory.Exists(rbEntryDir) && File.Exists(Path.Combine(rbEntryDir, "package.json")))
                {
                    rollbackInfo = new InstalledExtensionRollbackInfo(
                        record.RollbackTarget.Version,
                        record.RollbackTarget.PackageSha256,
                        rbInstallDir,
                        rbEntryDir,
                        record.RollbackTarget.WasEnabled,
                        record.RollbackTarget.InstalledAtUtc);
                }
            }
        }

        var eval = new EvalState
        {
            Record = record,
            InstallDirectory = installDir,
            EntryDirectory = entryDir,
            ResolvedMainEntryPath = resolvedMain,
            ResolvedBrowserEntryPath = resolvedBrowser,
            ResolvedNativeEntryPath = resolvedNative is not null && File.Exists(resolvedNative) ? resolvedNative : null,
            RollbackInfo = rollbackInfo,
            Status = ExtensionAvailabilityStatus.Available,
        };

        // Check installed files integrity on disk.
        var manifestPath = Path.Combine(entryDir, "package.json");
        if (!Directory.Exists(installDir) || !Directory.Exists(entryDir) || !File.Exists(manifestPath))
        {
            eval.Status = ExtensionAvailabilityStatus.Faulted;
            eval.Reasons.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.InstallFilesMissing,
                $"Installed extension files or package.json are missing at '{entryDir}'.",
                Detail: entryDir));
            return eval;
        }

        if (record.RelativeMainEntry is not null && (resolvedMain is null || !File.Exists(resolvedMain)))
        {
            eval.Status = ExtensionAvailabilityStatus.Faulted;
            eval.Reasons.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.EntryPointMissing,
                $"Declared main entry '{record.Manifest.Main}' is missing on disk.",
                Detail: record.Manifest.Main));
            return eval;
        }

        if (record.RelativeBrowserEntry is not null && (resolvedBrowser is null || !File.Exists(resolvedBrowser)))
        {
            eval.Status = ExtensionAvailabilityStatus.Faulted;
            eval.Reasons.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.EntryPointMissing,
                $"Declared browser entry '{record.Manifest.Browser}' is missing on disk.",
                Detail: record.Manifest.Browser));
            return eval;
        }

        if (nativeExecutable is not null && (resolvedNative is null || !File.Exists(resolvedNative)))
        {
            eval.Status = ExtensionAvailabilityStatus.Faulted;
            eval.Reasons.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.EntryPointMissing,
                $"Declared awa.nativeMain executable '{nativeExecutable.RelativePath}' is missing on disk.",
                Detail: nativeExecutable.RelativePath));
            return eval;
        }

        // Check host compatibility.
        var compatIssues = VsixPackageInspector.EvaluateHostCompatibility(record.Manifest, hostEnvironment);
        if (compatIssues.Count > 0)
        {
            eval.Status = ExtensionAvailabilityStatus.Incompatible;
            eval.Reasons.AddRange(compatIssues);
            if (!record.IsEnabled)
            {
                eval.Reasons.Add(new ExtensionAvailabilityReason(
                    ExtensionAvailabilityReasonCode.DisabledByProfile,
                    $"Extension '{record.ExtensionId}' is disabled in this profile."));
            }
            return eval;
        }

        // Check explicit profile enablement.
        if (!record.IsEnabled)
        {
            eval.Status = ExtensionAvailabilityStatus.Disabled;
            eval.Reasons.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.DisabledByProfile,
                $"Extension '{record.ExtensionId}' is installed but disabled in this profile."));
        }

        return eval;
    }

    private static List<ExtensionAvailabilityReason> EvaluateDependencies(
        EvalState eval,
        Dictionary<string, EvalState> byId)
    {
        var reasons = new List<ExtensionAvailabilityReason>();
        var deps = eval.Record.Manifest.ExtensionDependencies;
        if (deps.Count == 0)
            return reasons;

        // First check if this extension participates in a dependency cycle.
        var cycle = FindCycleStartingAt(eval.Record.ExtensionId, byId);
        if (cycle is not null)
        {
            reasons.Add(new ExtensionAvailabilityReason(
                ExtensionAvailabilityReasonCode.CyclicDependency,
                $"Cyclic dependency detected: {string.Join(" -> ", cycle)}.",
                RelatedExtensionIds: cycle,
                Detail: string.Join(" -> ", cycle)));
            return reasons;
        }

        foreach (var depId in deps)
        {
            if (!byId.TryGetValue(depId, out var depState))
            {
                if (ProvidedBuiltInExtensionIds.Contains(depId))
                    continue;

                reasons.Add(new ExtensionAvailabilityReason(
                    ExtensionAvailabilityReasonCode.MissingDependency,
                    $"Required dependency '{depId}' is not installed in this profile.",
                    RelatedExtensionIds: [depId],
                    Detail: depId));
                continue;
            }

            if (!depState.Record.IsEnabled)
            {
                reasons.Add(new ExtensionAvailabilityReason(
                    ExtensionAvailabilityReasonCode.DependencyDisabled,
                    $"Required dependency '{depId}' is disabled in this profile.",
                    RelatedExtensionIds: [depId],
                    Detail: depId));
                continue;
            }

            if (depState.Status != ExtensionAvailabilityStatus.Available)
            {
                reasons.Add(new ExtensionAvailabilityReason(
                    ExtensionAvailabilityReasonCode.DependencyUnavailable,
                    $"Required dependency '{depId}' is unavailable ({depState.Status}).",
                    RelatedExtensionIds: [depId],
                    Detail: $"{depId}:{depState.Status}"));
            }
        }

        return reasons;
    }

    private static IReadOnlyList<string>? FindCycleStartingAt(string startId, Dictionary<string, EvalState> byId)
    {
        var path = new List<string> { startId };
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { startId };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool Dfs(string currentId, out List<string>? foundCycle)
        {
            foundCycle = null;
            if (!byId.TryGetValue(currentId, out var current))
                return false;

            foreach (var depId in current.Record.Manifest.ExtensionDependencies)
            {
                if (string.Equals(depId, startId, StringComparison.OrdinalIgnoreCase))
                {
                    foundCycle = [.. path, depId];
                    return true;
                }

                if (visiting.Contains(depId))
                {
                    int idx = path.FindIndex(id => string.Equals(id, depId, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                    {
                        foundCycle = [.. path[idx..], depId];
                        return true;
                    }
                }

                if (visited.Contains(depId) || !byId.ContainsKey(depId))
                    continue;

                visiting.Add(depId);
                path.Add(depId);
                if (Dfs(depId, out foundCycle))
                    return true;
                path.RemoveAt(path.Count - 1);
                visiting.Remove(depId);
            }

            visited.Add(currentId);
            return false;
        }

        return Dfs(startId, out var cycle) ? cycle : null;
    }

    private static IReadOnlyList<InstalledExtensionDescriptor> SortTopologically(
        IReadOnlyList<InstalledExtensionDescriptor> items)
    {
        if (items.Count <= 1)
            return items;

        var byId = items.ToDictionary(static d => d.ExtensionId, StringComparer.OrdinalIgnoreCase);
        var inDegree = items.ToDictionary(static d => d.ExtensionId, static _ => 0, StringComparer.OrdinalIgnoreCase);
        var dependents = items.ToDictionary(static d => d.ExtensionId, static _ => new List<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            foreach (var depId in item.Manifest.ExtensionDependencies)
            {
                if (byId.ContainsKey(depId))
                {
                    dependents[depId].Add(item.ExtensionId);
                    inDegree[item.ExtensionId]++;
                }
            }
        }

        var ready = new SortedSet<string>(
            inDegree.Where(static kv => kv.Value == 0).Select(static kv => kv.Key),
            StringComparer.Ordinal);

        var ordered = new List<InstalledExtensionDescriptor>(items.Count);
        while (ready.Count > 0)
        {
            var nextId = ready.Min!;
            ready.Remove(nextId);
            ordered.Add(byId[nextId]);

            foreach (var dependentId in dependents[nextId])
            {
                inDegree[dependentId]--;
                if (inDegree[dependentId] == 0)
                    ready.Add(dependentId);
            }
        }

        // Fallback for any remaining nodes (should not occur since cycles are blocked).
        if (ordered.Count < items.Count)
        {
            var placed = ordered.Select(static d => d.ExtensionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items.OrderBy(static d => d.ExtensionId, StringComparer.Ordinal))
            {
                if (placed.Add(item.ExtensionId))
                    ordered.Add(item);
            }
        }

        return ordered;
    }

    private static int CompareMenuItems(
        ExtensionMenuContribution left,
        ExtensionMenuContribution right,
        long leftEnableOrder,
        long rightEnableOrder)
    {
        int cmp = string.CompareOrdinal(left.MenuId, right.MenuId);
        if (cmp != 0)
            return cmp;

        cmp = CompareGroupName(left.GroupName, right.GroupName);
        if (cmp != 0)
            return cmp;

        // Numeric sort within group: items with numeric GroupOrder precede unordered items.
        if (left.GroupOrder.HasValue && right.GroupOrder.HasValue)
        {
            cmp = left.GroupOrder.Value.CompareTo(right.GroupOrder.Value);
            if (cmp != 0)
                return cmp;
        }
        else if (left.GroupOrder.HasValue != right.GroupOrder.HasValue)
        {
            return left.GroupOrder.HasValue ? -1 : 1;
        }

        cmp = leftEnableOrder.CompareTo(rightEnableOrder);
        if (cmp != 0)
            return cmp;

        cmp = string.CompareOrdinal(left.ExtensionId, right.ExtensionId);
        if (cmp != 0)
            return cmp;

        cmp = left.DeclarationOrder.CompareTo(right.DeclarationOrder);
        if (cmp != 0)
            return cmp;

        return string.CompareOrdinal(left.TargetId, right.TargetId);
    }

    private static int CompareGroupName(string? left, string? right)
    {
        int leftRank = GetGroupRank(left);
        int rightRank = GetGroupRank(right);
        if (leftRank != rightRank)
            return leftRank.CompareTo(rightRank);

        if (leftRank != 1)
            return 0;

        int cmp = string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        return cmp != 0 ? cmp : string.CompareOrdinal(left, right);
    }

    private static int GetGroupRank(string? groupName)
    {
        if (string.IsNullOrEmpty(groupName))
            return 2;
        if (string.Equals(groupName, "navigation", StringComparison.OrdinalIgnoreCase))
            return 0;
        return 1;
    }
}
