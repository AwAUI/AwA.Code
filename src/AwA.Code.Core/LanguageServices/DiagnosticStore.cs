using System.Collections.Frozen;
using AwA.Code.Core.Editing;

namespace AwA.Code.Core.LanguageServices;

public enum WorkspaceDiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4,
}

public sealed record WorkspaceDiagnosticEntry(
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    WorkspaceDiagnosticSeverity Severity,
    string Message,
    string? Source = null,
    string? Code = null);

public sealed record WorkspaceDiagnosticItem(
    Uri DocumentUri,
    string CanonicalUriKey,
    string ProviderId,
    long SessionGeneration,
    int? DocumentVersion,
    bool IsVersionVerified,
    int StartLineNumber,
    int StartColumn,
    int EndLineNumber,
    int EndColumn,
    WorkspaceDiagnosticSeverity Severity,
    string Message,
    string? Source,
    string? Code);

public sealed record WorkspaceDiagnosticCounts(
    int Errors,
    int Warnings,
    int Information,
    int Hints)
{
    public static WorkspaceDiagnosticCounts Empty { get; } = new(0, 0, 0, 0);
    public int Total => Errors + Warnings + Information + Hints;
}

public sealed record WorkspaceDiagnosticFilter(
    string? SearchText = null,
    bool IncludeErrors = true,
    bool IncludeWarnings = true,
    bool IncludeInformation = true,
    bool IncludeHints = true,
    Uri? CurrentFileOnlyUri = null);

public sealed record WorkspaceDiagnosticFileGroup(
    Uri DocumentUri,
    string CanonicalUriKey,
    IReadOnlyList<WorkspaceDiagnosticItem> Items,
    WorkspaceDiagnosticCounts Counts);

public sealed record WorkspaceDiagnosticSnapshot(
    long Revision,
    WorkspaceDiagnosticCounts TotalCounts,
    WorkspaceDiagnosticCounts FilteredCounts,
    IReadOnlyList<WorkspaceDiagnosticFileGroup> FileGroups,
    IReadOnlyList<WorkspaceDiagnosticItem> FlatItems);

public enum WorkspaceDiagnosticChangeKind
{
    Published = 0,
    DocumentCleared = 1,
    ProviderCleared = 2,
    ClearedAll = 3,
}

public sealed record WorkspaceDiagnosticChangeEvent(
    long Revision,
    WorkspaceDiagnosticChangeKind Kind,
    string? ProviderId,
    Uri? DocumentUri,
    WorkspaceDiagnosticCounts TotalCounts,
    IReadOnlyList<Uri>? AffectedDocumentUris = null);

/// <summary>
/// Thread-safe, UI-free workspace diagnostic store keyed by <c>(ProviderId, CanonicalUriKey)</c>.
/// Supports whole-batch replacement per provider/URI, stale generation and stale version rejection,
/// unverified-version tagging, isolated per-provider clearing, deterministic sorting/filtering for
/// Problems views and status-bar counters, and circular <c>F8</c> / <c>Shift+F8</c> navigation.
/// </summary>
public sealed class WorkspaceDiagnosticStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<SlotKey, DiagnosticSlot> slots = [];
    private readonly Dictionary<string, List<DiagnosticSlot>> slotsByUri = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> providerClearedMaxGeneration = new(StringComparer.OrdinalIgnoreCase);

    private long revision;
    private int totalErrors;
    private int totalWarnings;
    private int totalInformation;
    private int totalHints;
    private WorkspaceDiagnosticSnapshot? cachedUnfilteredSnapshot;
    private FrozenDictionary<string, (int Errors, int Warnings)>? cachedPerFileCounts;
    private long cachedPerFileCountsRevision = -1;

    public event Action<WorkspaceDiagnosticChangeEvent>? Changed;

    internal int SlotCount
    {
        get
        {
            lock (gate)
                return slots.Count;
        }
    }

    public long Revision
    {
        get
        {
            lock (gate)
                return revision;
        }
    }

    public static string NormalizeUriKey(Uri documentUri)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(documentUri);
        if (!canonical.IsFile)
            return WorkspaceEditTransactionCoordinator.CanonicalUriKey(canonical);

        var realPath = LanguageServerConfigParser.NormalizePathWithRealTarget(canonical.LocalPath);
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? realPath.ToLowerInvariant()
            : realPath;
    }

    /// <summary>
    /// Replaces all diagnostics for <c>(providerId, documentUri)</c>. An empty list clears the slot's diagnostics.
    /// Rejects stale generations (<paramref name="sessionGeneration"/> older than the latest accepted or cleared generation)
    /// and stale versions (same generation with <paramref name="documentVersion"/> lower than the latest accepted version).
    /// Returns <c>true</c> if accepted, <c>false</c> if rejected as stale.
    /// </summary>
    public bool Publish(
        string providerId,
        long sessionGeneration,
        Uri documentUri,
        int? documentVersion,
        IReadOnlyList<WorkspaceDiagnosticEntry> diagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(diagnostics);

        var trimmedProvider = providerId.Trim();
        var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(documentUri);
        var uriKey = NormalizeUriKey(canonicalUri);
        var slotKey = new SlotKey(trimmedProvider, uriKey);

        WorkspaceDiagnosticChangeEvent? changeEvent = null;

        lock (gate)
        {
            if (providerClearedMaxGeneration.TryGetValue(trimmedProvider, out var clearedMaxGen) &&
                sessionGeneration <= clearedMaxGen)
            {
                return false;
            }

            if (slots.TryGetValue(slotKey, out var existing))
            {
                if (sessionGeneration < existing.LatestGeneration)
                    return false;

                if (sessionGeneration == existing.LatestGeneration &&
                    documentVersion.HasValue &&
                    existing.LatestVersion.HasValue &&
                    documentVersion.Value < existing.LatestVersion.Value)
                {
                    return false;
                }
            }

            bool isVersionVerified = documentVersion.HasValue;
            WorkspaceDiagnosticItem[] newItems;
            if (diagnostics.Count == 0)
            {
                newItems = [];
            }
            else
            {
                newItems = new WorkspaceDiagnosticItem[diagnostics.Count];
                for (int i = 0; i < diagnostics.Count; i++)
                {
                    var entry = diagnostics[i] ?? throw new ArgumentNullException(nameof(diagnostics), $"Diagnostic entry at index {i} is null.");
                    newItems[i] = new WorkspaceDiagnosticItem(
                        DocumentUri: canonicalUri,
                        CanonicalUriKey: uriKey,
                        ProviderId: trimmedProvider,
                        SessionGeneration: sessionGeneration,
                        DocumentVersion: documentVersion,
                        IsVersionVerified: isVersionVerified,
                        StartLineNumber: entry.StartLineNumber,
                        StartColumn: entry.StartColumn,
                        EndLineNumber: entry.EndLineNumber,
                        EndColumn: entry.EndColumn,
                        Severity: entry.Severity,
                        Message: entry.Message ?? string.Empty,
                        Source: entry.Source,
                        Code: entry.Code);
                }

                Array.Sort(newItems, CompareItemsWithinDocument);
            }

            int? nextLatestVersion = existing is not null && sessionGeneration == existing.LatestGeneration
                ? documentVersion ?? existing.LatestVersion
                : documentVersion;

            var previousItems = existing?.Items ?? [];
            bool itemsChanged = !ItemsSequenceEqual(previousItems, newItems);

            // Evict empty versionless slots so clean workspace files never leak DiagnosticSlot instances.
            if (newItems.Length == 0 && nextLatestVersion is null)
            {
                if (existing is not null)
                {
                    slots.Remove(slotKey);
                    RemoveSlotFromUriIndexLocked(uriKey, existing);
                }
            }
            else if (existing is null)
            {
                var created = new DiagnosticSlot(
                    canonicalUri,
                    trimmedProvider,
                    sessionGeneration,
                    nextLatestVersion,
                    newItems);
                slots[slotKey] = created;
                AddSlotToUriIndexLocked(uriKey, created);
            }
            else
            {
                existing.DocumentUri = canonicalUri;
                existing.ProviderId = trimmedProvider;
                existing.LatestGeneration = sessionGeneration;
                existing.LatestVersion = nextLatestVersion;
                existing.Items = newItems;
            }

            if (itemsChanged)
            {
                AdjustTotals(previousItems, delta: -1);
                AdjustTotals(newItems, delta: +1);
                revision++;
                InvalidateCachesLocked();
                changeEvent = new WorkspaceDiagnosticChangeEvent(
                    Revision: revision,
                    Kind: WorkspaceDiagnosticChangeKind.Published,
                    ProviderId: trimmedProvider,
                    DocumentUri: canonicalUri,
                    TotalCounts: BuildCountsLocked(),
                    AffectedDocumentUris: [canonicalUri]);
            }
        }

        if (changeEvent is not null)
            Changed?.Invoke(changeEvent);

        return true;
    }

    /// <summary>
    /// Clears diagnostics for <paramref name="documentUri"/> across all providers, or only for
    /// <paramref name="providerId"/> when specified. Resets the document's version watermark so a
    /// subsequently reopened document starting at version 1 is accepted cleanly.
    /// </summary>
    public bool ClearDocument(Uri documentUri, string? providerId = null)
    {
        ArgumentNullException.ThrowIfNull(documentUri);

        var canonicalUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(documentUri);
        var uriKey = NormalizeUriKey(canonicalUri);
        string? normalizedProvider = string.IsNullOrWhiteSpace(providerId) ? null : providerId.Trim();

        WorkspaceDiagnosticChangeEvent? changeEvent = null;

        lock (gate)
        {
            bool removedActiveItems = false;

            if (normalizedProvider is not null)
            {
                var key = new SlotKey(normalizedProvider, uriKey);
                if (slots.TryGetValue(key, out var slot))
                {
                    slots.Remove(key);
                    RemoveSlotFromUriIndexLocked(uriKey, slot);
                    if (slot.Items.Length > 0)
                    {
                        AdjustTotals(slot.Items, delta: -1);
                        removedActiveItems = true;
                    }
                }
            }
            else if (slotsByUri.Remove(uriKey, out var uriSlots))
            {
                for (int i = 0; i < uriSlots.Count; i++)
                {
                    var slot = uriSlots[i];
                    slots.Remove(new SlotKey(slot.ProviderId, uriKey));
                    if (slot.Items.Length > 0)
                    {
                        AdjustTotals(slot.Items, delta: -1);
                        removedActiveItems = true;
                    }
                }
            }

            if (removedActiveItems)
            {
                revision++;
                InvalidateCachesLocked();
                changeEvent = new WorkspaceDiagnosticChangeEvent(
                    Revision: revision,
                    Kind: WorkspaceDiagnosticChangeKind.DocumentCleared,
                    ProviderId: normalizedProvider,
                    DocumentUri: canonicalUri,
                    TotalCounts: BuildCountsLocked(),
                    AffectedDocumentUris: [canonicalUri]);
            }
        }

        if (changeEvent is not null)
        {
            Changed?.Invoke(changeEvent);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Clears diagnostics owned by <paramref name="providerId"/> (and, when <paramref name="maxGeneration"/> is set,
    /// only generations <c>&lt;= maxGeneration</c> while blocking late messages from those retired generations).
    /// Never removes or modifies diagnostics owned by any other provider.
    /// </summary>
    public bool ClearProvider(string providerId, long? maxGeneration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var trimmedProvider = providerId.Trim();

        WorkspaceDiagnosticChangeEvent? changeEvent = null;

        lock (gate)
        {
            if (maxGeneration is { } maxGen)
            {
                if (!providerClearedMaxGeneration.TryGetValue(trimmedProvider, out var existingMax) || maxGen > existingMax)
                    providerClearedMaxGeneration[trimmedProvider] = maxGen;
            }
            else
            {
                providerClearedMaxGeneration.Remove(trimmedProvider);
            }

            List<SlotKey>? toRemove = null;
            List<Uri>? affectedUris = null;
            HashSet<string>? seenAffectedKeys = null;
            bool removedActiveItems = false;

            foreach (var (key, slot) in slots)
            {
                if (!string.Equals(key.ProviderId, trimmedProvider, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (maxGeneration.HasValue && slot.LatestGeneration > maxGeneration.Value)
                    continue;

                toRemove ??= [];
                toRemove.Add(key);

                if (slot.Items.Length > 0)
                {
                    AdjustTotals(slot.Items, delta: -1);
                    removedActiveItems = true;
                    seenAffectedKeys ??= [with(StringComparer.Ordinal)];
                    if (seenAffectedKeys.Add(key.CanonicalUriKey))
                    {
                        affectedUris ??= [];
                        affectedUris.Add(slot.DocumentUri);
                    }
                }
            }

            if (toRemove is not null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    var key = toRemove[i];
                    if (slots.Remove(key, out var removedSlot))
                        RemoveSlotFromUriIndexLocked(key.CanonicalUriKey, removedSlot);
                }
            }

            if (removedActiveItems)
            {
                revision++;
                InvalidateCachesLocked();
                changeEvent = new WorkspaceDiagnosticChangeEvent(
                    Revision: revision,
                    Kind: WorkspaceDiagnosticChangeKind.ProviderCleared,
                    ProviderId: trimmedProvider,
                    DocumentUri: null,
                    TotalCounts: BuildCountsLocked(),
                    AffectedDocumentUris: affectedUris);
            }
        }

        if (changeEvent is not null)
        {
            Changed?.Invoke(changeEvent);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Clears all diagnostics and generation watermarks (e.g. when switching workspaces).
    /// </summary>
    public bool ClearAll()
    {
        WorkspaceDiagnosticChangeEvent? changeEvent = null;

        lock (gate)
        {
            bool hadActiveItems = totalErrors > 0 || totalWarnings > 0 || totalInformation > 0 || totalHints > 0;
            List<Uri>? affectedUris = null;

            if (hadActiveItems)
            {
                HashSet<string> seenKeys = [with(StringComparer.Ordinal)];
                affectedUris = [];
                foreach (var (key, slot) in slots)
                {
                    if (slot.Items.Length > 0 && seenKeys.Add(key.CanonicalUriKey))
                        affectedUris.Add(slot.DocumentUri);
                }
            }

            slots.Clear();
            slotsByUri.Clear();
            providerClearedMaxGeneration.Clear();
            totalErrors = 0;
            totalWarnings = 0;
            totalInformation = 0;
            totalHints = 0;
            InvalidateCachesLocked();

            if (hadActiveItems)
            {
                revision++;
                changeEvent = new WorkspaceDiagnosticChangeEvent(
                    Revision: revision,
                    Kind: WorkspaceDiagnosticChangeKind.ClearedAll,
                    ProviderId: null,
                    DocumentUri: null,
                    TotalCounts: WorkspaceDiagnosticCounts.Empty,
                    AffectedDocumentUris: affectedUris);
            }
        }

        if (changeEvent is not null)
        {
            Changed?.Invoke(changeEvent);
            return true;
        }

        return false;
    }

    public WorkspaceDiagnosticCounts GetCounts()
    {
        lock (gate)
            return BuildCountsLocked();
    }

    /// <summary>
    /// Returns a revision-cached immutable map from canonical document URI key (<see cref="NormalizeUriKey"/>)
    /// to aggregate <c>(Errors, Warnings)</c> counts across all providers for O(1) UI badge lookups.
    /// </summary>
    public FrozenDictionary<string, (int Errors, int Warnings)> GetPerFileCountsSnapshot()
    {
        lock (gate)
        {
            if (cachedPerFileCounts is not null && cachedPerFileCountsRevision == revision)
                return cachedPerFileCounts;

            if (slotsByUri.Count == 0 || (totalErrors == 0 && totalWarnings == 0))
            {
                cachedPerFileCounts = FrozenDictionary<string, (int Errors, int Warnings)>.Empty;
                cachedPerFileCountsRevision = revision;
                return cachedPerFileCounts;
            }

            var counts = new Dictionary<string, (int Errors, int Warnings)>(slotsByUri.Count, StringComparer.Ordinal);
            foreach (var (uriKey, uriSlots) in slotsByUri)
            {
                int errs = 0;
                int warns = 0;
                for (int s = 0; s < uriSlots.Count; s++)
                {
                    var items = uriSlots[s].Items;
                    for (int i = 0; i < items.Length; i++)
                    {
                        switch (items[i].Severity)
                        {
                            case WorkspaceDiagnosticSeverity.Error: errs++; break;
                            case WorkspaceDiagnosticSeverity.Warning: warns++; break;
                        }
                    }
                }

                if (errs > 0 || warns > 0)
                    counts[uriKey] = (errs, warns);
            }

            cachedPerFileCounts = counts.Count > 0
                ? counts.ToFrozenDictionary(StringComparer.Ordinal)
                : FrozenDictionary<string, (int Errors, int Warnings)>.Empty;
            cachedPerFileCountsRevision = revision;
            return cachedPerFileCounts;
        }
    }

    public IReadOnlyList<WorkspaceDiagnosticItem> GetDocumentDiagnostics(Uri documentUri, string? providerId = null)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        var uriKey = NormalizeUriKey(documentUri);
        string? normalizedProvider = string.IsNullOrWhiteSpace(providerId) ? null : providerId.Trim();

        WorkspaceDiagnosticItem[]? singleSlotItems = null;
        List<WorkspaceDiagnosticItem>? collected = null;
        lock (gate)
        {
            if (normalizedProvider is not null)
            {
                if (slots.TryGetValue(new SlotKey(normalizedProvider, uriKey), out var slot) && slot.Items.Length > 0)
                    return slot.Items;
                return [];
            }

            if (!slotsByUri.TryGetValue(uriKey, out var uriSlots) || uriSlots.Count == 0)
                return [];

            for (int i = 0; i < uriSlots.Count; i++)
            {
                var items = uriSlots[i].Items;
                if (items.Length == 0)
                    continue;

                if (singleSlotItems is null && collected is null)
                {
                    singleSlotItems = items;
                }
                else
                {
                    if (collected is null)
                    {
                        collected = new List<WorkspaceDiagnosticItem>(singleSlotItems!.Length + items.Length);
                        collected.AddRange(singleSlotItems);
                        singleSlotItems = null;
                    }
                    collected.AddRange(items);
                }
            }
        }

        if (singleSlotItems is not null)
            return singleSlotItems;

        if (collected is null || collected.Count == 0)
            return [];

        collected.Sort(CompareItemsWithinDocument);
        return collected;
    }

    /// <summary>
    /// Returns an immutable, deterministically ordered snapshot sorted by
    /// <c>CanonicalUriKey -&gt; StartLineNumber -&gt; StartColumn -&gt; Severity -&gt; Message</c>.
    /// Unfiltered snapshots are cached by <see cref="Revision"/> for O(1) repeated queries.
    /// </summary>
    public WorkspaceDiagnosticSnapshot GetSnapshot(WorkspaceDiagnosticFilter? filter = null)
    {
        bool isUnfiltered = IsUnfiltered(filter);
        long snapRevision;
        WorkspaceDiagnosticCounts totalCounts;
        Dictionary<string, (Uri Uri, List<WorkspaceDiagnosticItem> Items)>? groupedByUri = null;

        string? currentFileOnlyKey = filter?.CurrentFileOnlyUri is not null
            ? NormalizeUriKey(filter.CurrentFileOnlyUri)
            : null;
        string? searchQuery = string.IsNullOrWhiteSpace(filter?.SearchText)
            ? null
            : filter.SearchText.Trim();

        lock (gate)
        {
            if (isUnfiltered && cachedUnfilteredSnapshot is { } cached && cached.Revision == revision)
                return cached;

            snapRevision = revision;
            totalCounts = BuildCountsLocked();

            if (currentFileOnlyKey is not null)
            {
                if (slotsByUri.TryGetValue(currentFileOnlyKey, out var uriSlots))
                {
                    for (int s = 0; s < uriSlots.Count; s++)
                        CollectFilteredSlotItems(currentFileOnlyKey, uriSlots[s], filter, searchQuery, ref groupedByUri);
                }
            }
            else
            {
                foreach (var (uriKey, uriSlots) in slotsByUri)
                {
                    for (int s = 0; s < uriSlots.Count; s++)
                        CollectFilteredSlotItems(uriKey, uriSlots[s], filter, searchQuery, ref groupedByUri);
                }
            }
        }

        WorkspaceDiagnosticSnapshot snapshot;
        if (groupedByUri is null || groupedByUri.Count == 0)
        {
            snapshot = new WorkspaceDiagnosticSnapshot(
                Revision: snapRevision,
                TotalCounts: totalCounts,
                FilteredCounts: WorkspaceDiagnosticCounts.Empty,
                FileGroups: [],
                FlatItems: []);
        }
        else
        {
            var orderedKeys = groupedByUri.Keys.ToArray();
            Array.Sort(orderedKeys, StringComparer.Ordinal);

            var fileGroups = new WorkspaceDiagnosticFileGroup[orderedKeys.Length];
            var flatItems = new List<WorkspaceDiagnosticItem>();
            int filteredErrors = 0;
            int filteredWarnings = 0;
            int filteredInfo = 0;
            int filteredHints = 0;

            for (int g = 0; g < orderedKeys.Length; g++)
            {
                var uriKey = orderedKeys[g];
                var (uri, items) = groupedByUri[uriKey];
                items.Sort(CompareItemsWithinDocument);

                int fErr = 0, fWarn = 0, fInfo = 0, fHint = 0;
                for (int i = 0; i < items.Count; i++)
                {
                    switch (items[i].Severity)
                    {
                        case WorkspaceDiagnosticSeverity.Error: fErr++; break;
                        case WorkspaceDiagnosticSeverity.Warning: fWarn++; break;
                        case WorkspaceDiagnosticSeverity.Information: fInfo++; break;
                        case WorkspaceDiagnosticSeverity.Hint: fHint++; break;
                    }
                }

                filteredErrors += fErr;
                filteredWarnings += fWarn;
                filteredInfo += fInfo;
                filteredHints += fHint;

                var groupCounts = new WorkspaceDiagnosticCounts(fErr, fWarn, fInfo, fHint);
                fileGroups[g] = new WorkspaceDiagnosticFileGroup(uri, uriKey, items, groupCounts);
                flatItems.AddRange(items);
            }

            snapshot = new WorkspaceDiagnosticSnapshot(
                Revision: snapRevision,
                TotalCounts: totalCounts,
                FilteredCounts: new WorkspaceDiagnosticCounts(filteredErrors, filteredWarnings, filteredInfo, filteredHints),
                FileGroups: fileGroups,
                FlatItems: flatItems);
        }

        if (isUnfiltered)
        {
            lock (gate)
            {
                if (revision == snapRevision)
                    cachedUnfilteredSnapshot = snapshot;
            }
        }

        return snapshot;
    }

    /// <summary>
    /// Finds the next (or previous, when <paramref name="backwards"/> is <c>true</c>) diagnostic for
    /// <c>F8</c> / <c>Shift+F8</c> navigation: traverses the current document first and wraps across
    /// files (or wraps within the current file when <paramref name="currentFileOnly"/> is <c>true</c>).
    /// </summary>
    public WorkspaceDiagnosticItem? FindNextDiagnostic(
        Uri? currentDocumentUri,
        int currentLine,
        int currentColumn,
        bool backwards = false,
        bool currentFileOnly = false,
        WorkspaceDiagnosticFilter? filter = null)
    {
        if (currentFileOnly && currentDocumentUri is null)
            return null;

        WorkspaceDiagnosticFilter? effectiveFilter = currentFileOnly
            ? (filter ?? new WorkspaceDiagnosticFilter()) with { CurrentFileOnlyUri = currentDocumentUri }
            : filter;

        var snapshot = GetSnapshot(effectiveFilter);
        if (snapshot.FlatItems.Count == 0)
            return null;

        if (currentDocumentUri is null)
            return backwards ? snapshot.FlatItems[^1] : snapshot.FlatItems[0];

        var currentKey = NormalizeUriKey(currentDocumentUri);
        var groups = snapshot.FileGroups;

        int currentGroupIndex = -1;
        for (int i = 0; i < groups.Count; i++)
        {
            if (string.Equals(groups[i].CanonicalUriKey, currentKey, StringComparison.Ordinal))
            {
                currentGroupIndex = i;
                break;
            }
        }

        if (currentGroupIndex >= 0)
        {
            var items = groups[currentGroupIndex].Items;
            if (!backwards)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (IsStrictlyAfter(items[i], currentLine, currentColumn))
                        return items[i];
                }

                // Wrap within current file when single-file mode (or only 1 file group); otherwise move to next file group.
                var nextGroup = groups[(currentGroupIndex + 1) % groups.Count];
                return nextGroup.Items[0];
            }
            else
            {
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    if (IsStrictlyBefore(items[i], currentLine, currentColumn))
                        return items[i];
                }

                var prevGroup = groups[(currentGroupIndex - 1 + groups.Count) % groups.Count];
                return prevGroup.Items[^1];
            }
        }

        // Current file has no matching diagnostics.
        if (currentFileOnly)
            return null;

        if (!backwards)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                if (StringComparer.Ordinal.Compare(groups[i].CanonicalUriKey, currentKey) > 0)
                    return groups[i].Items[0];
            }
            return groups[0].Items[0];
        }
        else
        {
            for (int i = groups.Count - 1; i >= 0; i--)
            {
                if (StringComparer.Ordinal.Compare(groups[i].CanonicalUriKey, currentKey) < 0)
                    return groups[i].Items[^1];
            }
            return groups[^1].Items[^1];
        }
    }

    private void AddSlotToUriIndexLocked(string uriKey, DiagnosticSlot slot)
    {
        if (!slotsByUri.TryGetValue(uriKey, out var list))
        {
            list = [with(capacity: 2)];
            slotsByUri[uriKey] = list;
        }
        list.Add(slot);
    }

    private void RemoveSlotFromUriIndexLocked(string uriKey, DiagnosticSlot slot)
    {
        if (!slotsByUri.TryGetValue(uriKey, out var list))
            return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i], slot))
            {
                list.RemoveAt(i);
                break;
            }
        }

        if (list.Count == 0)
            slotsByUri.Remove(uriKey);
    }

    private void InvalidateCachesLocked()
    {
        cachedUnfilteredSnapshot = null;
        cachedPerFileCounts = null;
        cachedPerFileCountsRevision = -1;
    }

    private static bool IsUnfiltered(WorkspaceDiagnosticFilter? filter) =>
        filter is null ||
        (string.IsNullOrWhiteSpace(filter.SearchText) &&
         filter.IncludeErrors &&
         filter.IncludeWarnings &&
         filter.IncludeInformation &&
         filter.IncludeHints &&
         filter.CurrentFileOnlyUri is null);

    private static void CollectFilteredSlotItems(
        string uriKey,
        DiagnosticSlot slot,
        WorkspaceDiagnosticFilter? filter,
        string? searchQuery,
        ref Dictionary<string, (Uri Uri, List<WorkspaceDiagnosticItem> Items)>? groupedByUri)
    {
        var items = slot.Items;
        if (items.Length == 0)
            return;

        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (filter is not null && !MatchesFilter(item, filter, searchQuery))
                continue;

            groupedByUri ??= new Dictionary<string, (Uri Uri, List<WorkspaceDiagnosticItem> Items)>(StringComparer.Ordinal);
            if (!groupedByUri.TryGetValue(uriKey, out var bucket))
            {
                bucket = (slot.DocumentUri, [with(capacity: items.Length)]);
                groupedByUri[uriKey] = bucket;
            }

            bucket.Items.Add(item);
        }
    }

    private WorkspaceDiagnosticCounts BuildCountsLocked() =>
        totalErrors == 0 && totalWarnings == 0 && totalInformation == 0 && totalHints == 0
            ? WorkspaceDiagnosticCounts.Empty
            : new WorkspaceDiagnosticCounts(totalErrors, totalWarnings, totalInformation, totalHints);

    private void AdjustTotals(WorkspaceDiagnosticItem[] items, int delta)
    {
        for (int i = 0; i < items.Length; i++)
        {
            switch (items[i].Severity)
            {
                case WorkspaceDiagnosticSeverity.Error: totalErrors += delta; break;
                case WorkspaceDiagnosticSeverity.Warning: totalWarnings += delta; break;
                case WorkspaceDiagnosticSeverity.Information: totalInformation += delta; break;
                case WorkspaceDiagnosticSeverity.Hint: totalHints += delta; break;
            }
        }
    }

    private static bool MatchesFilter(
        WorkspaceDiagnosticItem item,
        WorkspaceDiagnosticFilter filter,
        string? searchQuery)
    {
        bool severityOk = item.Severity switch
        {
            WorkspaceDiagnosticSeverity.Error => filter.IncludeErrors,
            WorkspaceDiagnosticSeverity.Warning => filter.IncludeWarnings,
            WorkspaceDiagnosticSeverity.Information => filter.IncludeInformation,
            WorkspaceDiagnosticSeverity.Hint => filter.IncludeHints,
            _ => true,
        };

        if (!severityOk)
            return false;

        if (searchQuery is null)
            return true;

        return item.Message.Contains(searchQuery, StringComparison.OrdinalIgnoreCase)
            || (item.Source is not null && item.Source.Contains(searchQuery, StringComparison.OrdinalIgnoreCase))
            || (item.Code is not null && item.Code.Contains(searchQuery, StringComparison.OrdinalIgnoreCase))
            || item.ProviderId.Contains(searchQuery, StringComparison.OrdinalIgnoreCase)
            || item.CanonicalUriKey.Contains(searchQuery, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStrictlyAfter(WorkspaceDiagnosticItem item, int line, int column) =>
        item.StartLineNumber > line || (item.StartLineNumber == line && item.StartColumn > column);

    private static bool IsStrictlyBefore(WorkspaceDiagnosticItem item, int line, int column) =>
        item.StartLineNumber < line || (item.StartLineNumber == line && item.StartColumn < column);

    private static int CompareItemsWithinDocument(WorkspaceDiagnosticItem a, WorkspaceDiagnosticItem b)
    {
        int cmp = a.StartLineNumber.CompareTo(b.StartLineNumber);
        if (cmp != 0) return cmp;

        cmp = a.StartColumn.CompareTo(b.StartColumn);
        if (cmp != 0) return cmp;

        cmp = ((int)a.Severity).CompareTo((int)b.Severity);
        if (cmp != 0) return cmp;

        cmp = StringComparer.Ordinal.Compare(a.Message, b.Message);
        if (cmp != 0) return cmp;

        cmp = a.EndLineNumber.CompareTo(b.EndLineNumber);
        if (cmp != 0) return cmp;

        cmp = a.EndColumn.CompareTo(b.EndColumn);
        if (cmp != 0) return cmp;

        cmp = StringComparer.Ordinal.Compare(a.Source, b.Source);
        if (cmp != 0) return cmp;

        cmp = StringComparer.Ordinal.Compare(a.Code, b.Code);
        if (cmp != 0) return cmp;

        return StringComparer.Ordinal.Compare(a.ProviderId, b.ProviderId);
    }

    private static bool ItemsSequenceEqual(WorkspaceDiagnosticItem[] left, WorkspaceDiagnosticItem[] right)
    {
        if (left.Length != right.Length)
            return false;

        for (int i = 0; i < left.Length; i++)
        {
            if (!Equals(left[i], right[i]))
                return false;
        }

        return true;
    }

    private readonly struct SlotKey(string providerId, string canonicalUriKey) : IEquatable<SlotKey>
    {
        public string ProviderId { get; } = providerId;
        public string CanonicalUriKey { get; } = canonicalUriKey;

        public bool Equals(SlotKey other) =>
            string.Equals(ProviderId, other.ProviderId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(CanonicalUriKey, other.CanonicalUriKey, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is SlotKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(ProviderId),
                StringComparer.Ordinal.GetHashCode(CanonicalUriKey));
    }

    private sealed class DiagnosticSlot(
        Uri documentUri,
        string providerId,
        long latestGeneration,
        int? latestVersion,
        WorkspaceDiagnosticItem[] items)
    {
        public Uri DocumentUri { get; set; } = documentUri;
        public string ProviderId { get; set; } = providerId;
        public long LatestGeneration { get; set; } = latestGeneration;
        public int? LatestVersion { get; set; } = latestVersion;
        public WorkspaceDiagnosticItem[] Items { get; set; } = items;
    }
}
