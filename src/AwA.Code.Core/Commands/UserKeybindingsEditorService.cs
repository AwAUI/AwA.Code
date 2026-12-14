using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.Commands;

/// <summary>
/// Origin category displayed in the Keyboard Shortcuts visual editor and matched by <c>@source:*</c> filters.
/// </summary>
public enum KeybindingSourceKind
{
    Default = 0,
    User = 1,
    Extension = 2,
}

/// <summary>
/// Projected catalog row for the Keyboard Shortcuts editor combining command metadata with
/// effective/default keybindings, <c>when</c> clause, origin, and user modification status.
/// </summary>
public sealed record KeybindingCatalogEntry(
    string CommandId,
    string Title,
    string? Category,
    string? EffectiveKey,
    string? DefaultKey,
    string? When,
    KeybindingSourceKind Source,
    bool IsUserModified,
    bool IsRemovedByUser,
    string? OwnerId);

/// <summary>
/// Lightweight reflection-free DTO representing a rule read from or written to user <c>keybindings.json</c>.
/// </summary>
public sealed record UserKeybindingRuleDto(
    string Key,
    string Command,
    string? When);

/// <summary>
/// Conflicting command entry currently bound to the same normalized key chord.
/// </summary>
public sealed record KeybindingConflictInfo(
    string CommandId,
    string Title,
    string Key,
    string? When);

/// <summary>
/// Outcome of an atomic <c>keybindings.json</c> mutation operation.
/// </summary>
public sealed record KeybindingMutationResult(
    bool Succeeded,
    string? ErrorMessage,
    string? NormalizedKey,
    IReadOnlyList<UserKeybindingRuleDto> Rules)
{
    public static KeybindingMutationResult Success(
        string? normalizedKey,
        IReadOnlyList<UserKeybindingRuleDto> rules) =>
        new(true, null, normalizedKey, rules);

    public static KeybindingMutationResult Failure(
        string errorMessage,
        IReadOnlyList<UserKeybindingRuleDto>? rules = null) =>
        new(false, errorMessage, null, rules ?? []);
}

/// <summary>
/// Reflection-free Core engine for the visual Keyboard Shortcuts editor:
/// catalog projection, VS Code-compatible search filtering (<c>@source:*</c>, <c>@assigned</c>,
/// <c>@unassigned</c>, quoted chord queries), chord conflict detection, and atomic JSONC-tolerant
/// mutations on <c>keybindings.json</c>.
/// </summary>
public static class UserKeybindingsEditorService
{
    private static readonly JsonDocumentOptions JsoncReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    private static readonly JsonWriterOptions JsonWriteOptions = new()
    {
        Indented = true,
    };

    /// <summary>
    /// Validates and normalizes a raw key chord string (such as <c>"primary+k primary+s"</c> or <c>"ctrl+shift+p"</c>)
    /// into canonical JSON form and platform display form.
    /// </summary>
    public static bool TryNormalizeKeyChord(
        string? keyChord,
        KeybindingPlatformKind? platform,
        out string normalizedJsonKey,
        out string displayKey,
        out string? errorMessage)
    {
        var targetPlatform = platform ?? KeybindingPlatforms.Current();
        if (!KeyChordSequence.TryParse(keyChord, targetPlatform, out var seq, out var diag))
        {
            normalizedJsonKey = string.Empty;
            displayKey = string.Empty;
            errorMessage = diag?.Message ?? "Invalid keybinding chord.";
            return false;
        }

        normalizedJsonKey = FormatChordForJson(seq, targetPlatform);
        displayKey = seq.Format(targetPlatform);
        errorMessage = null;
        return true;
    }

    /// <summary>
    /// Projects all registered commands and active/user keybinding rules from a command catalog and keybinding platform.
    /// </summary>
    public static IReadOnlyList<KeybindingCatalogEntry> BuildCatalog(
        ICommandCatalog commandCatalog,
        KeybindingPlatform keybindingPlatform,
        IReadOnlyList<KeybindingRule>? userRules = null)
    {
        ArgumentNullException.ThrowIfNull(commandCatalog);
        ArgumentNullException.ThrowIfNull(keybindingPlatform);

        return BuildCatalog(
            commandCatalog.Snapshot(),
            keybindingPlatform.Snapshot(),
            userRules,
            keybindingPlatform.HostPlatform);
    }

    /// <summary>
    /// Projects all registered <see cref="CommandDescriptor"/> items together with active <see cref="KeybindingRule"/>s
    /// and optional explicit user rules into a sorted Keyboard Shortcuts catalog (including unassigned commands).
    /// </summary>
    public static IReadOnlyList<KeybindingCatalogEntry> BuildCatalog(
        IReadOnlyList<CommandDescriptor> commands,
        IReadOnlyList<KeybindingRule> activeRules,
        IReadOnlyList<KeybindingRule>? userRules = null,
        KeybindingPlatformKind? platform = null)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(activeRules);

        var targetPlatform = platform ?? KeybindingPlatforms.Current();

        // Collect all valid platform-matching rules. When explicit userRules are supplied,
        // replace any User-tier rules inside activeRules so there is never duplicate counting.
        var combined = new List<KeybindingRule>(activeRules.Count + (userRules?.Count ?? 0));
        long maxBaseOrder = 0;

        for (int i = 0; i < activeRules.Count; i++)
        {
            var r = activeRules[i];
            if (!r.IsValid || !KeybindingPlatforms.Matches(r.Platform, targetPlatform))
                continue;
            if (userRules is not null && r.Source == KeybindingSource.User)
                continue;

            long order = r.DeclarationOrder > 0 ? r.DeclarationOrder : (i + 1);
            if (order > maxBaseOrder)
                maxBaseOrder = order;
            combined.Add(r.DeclarationOrder > 0 ? r : r with { DeclarationOrder = order });
        }

        if (userRules is not null)
        {
            long nextUserOrder = maxBaseOrder;
            for (int i = 0; i < userRules.Count; i++)
            {
                var r = userRules[i];
                if (!r.IsValid || !KeybindingPlatforms.Matches(r.Platform, targetPlatform))
                    continue;

                nextUserOrder++;
                combined.Add(r with
                {
                    Source = KeybindingSource.User,
                    DeclarationOrder = nextUserOrder,
                });
            }
        }

        // Order highest precedence first: Source descending (User > Extension > Builtin), then DeclarationOrder descending.
        combined.Sort(static (a, b) =>
        {
            int srcCmp = b.Source.CompareTo(a.Source);
            if (srcCmp != 0)
                return srcCmp;
            return b.DeclarationOrder.CompareTo(a.DeclarationOrder);
        });

        var removals = new List<KeybindingRule>();
        var userUnbinds = new List<KeybindingRule>();
        var userPositivesByCmd = new Dictionary<string, List<KeybindingRule>>(StringComparer.Ordinal);
        var basePositivesByCmd = new Dictionary<string, List<KeybindingRule>>(StringComparer.Ordinal);

        for (int i = 0; i < combined.Count; i++)
        {
            var rule = combined[i];
            if (rule.IsRemoval)
            {
                removals.Add(rule);
                continue;
            }

            if (rule.IsUnbind)
            {
                if (rule.Source == KeybindingSource.User && rule.Sequence.HasValue)
                    userUnbinds.Add(rule);
                continue;
            }

            if (!rule.Sequence.HasValue || string.IsNullOrWhiteSpace(rule.CommandId))
                continue;

            var bucket = rule.Source == KeybindingSource.User ? userPositivesByCmd : basePositivesByCmd;
            if (!bucket.TryGetValue(rule.CommandId, out var list))
                bucket[rule.CommandId] = list = [];
            list.Add(rule);
        }

        var result = new List<KeybindingCatalogEntry>(commands.Count);
        var seenCommands = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (cmd is null || string.IsNullOrWhiteSpace(cmd.Id))
                continue;

            var commandId = cmd.Id.Trim();
            if (!seenCommands.Add(commandId))
                continue;

            basePositivesByCmd.TryGetValue(commandId, out var baseRules);
            userPositivesByCmd.TryGetValue(commandId, out var cmdUserRules);

            KeybindingRule? primaryBase = baseRules is { Count: > 0 } ? baseRules[0] : null;
            string? defaultKey = primaryBase?.Sequence is { } defSeq ? defSeq.Format(targetPlatform) : null;

            KeybindingRule? activeBase = null;
            KeybindingRule? suppressedByUserRule = null;

            if (baseRules is not null)
            {
                for (int b = 0; b < baseRules.Count; b++)
                {
                    var candidate = baseRules[b];
                    var removing = FindSuppressingRemoval(candidate, removals);
                    if (removing is not null)
                    {
                        if (removing.Source == KeybindingSource.User && suppressedByUserRule is null)
                            suppressedByUserRule = removing;
                        continue;
                    }

                    var unbinding = FindSuppressingUnbind(candidate, userUnbinds);
                    if (unbinding is not null)
                    {
                        suppressedByUserRule ??= unbinding;
                        continue;
                    }

                    activeBase ??= candidate;
                }
            }

            KeybindingRule? activeUser = cmdUserRules is { Count: > 0 } ? cmdUserRules[0] : null;

            if (activeUser is not null)
            {
                result.Add(new KeybindingCatalogEntry(
                    CommandId: commandId,
                    Title: cmd.Title,
                    Category: cmd.Category,
                    EffectiveKey: activeUser.Sequence!.Value.Format(targetPlatform),
                    DefaultKey: defaultKey,
                    When: NormalizeWhenText(activeUser.When),
                    Source: KeybindingSourceKind.User,
                    IsUserModified: true,
                    IsRemovedByUser: false,
                    OwnerId: activeUser.Owner.OwnerId));
            }
            else if (activeBase is not null)
            {
                result.Add(new KeybindingCatalogEntry(
                    CommandId: commandId,
                    Title: cmd.Title,
                    Category: cmd.Category,
                    EffectiveKey: activeBase.Sequence!.Value.Format(targetPlatform),
                    DefaultKey: defaultKey,
                    When: NormalizeWhenText(activeBase.When),
                    Source: MapSourceKind(activeBase.Source),
                    IsUserModified: false,
                    IsRemovedByUser: false,
                    OwnerId: activeBase.Owner.OwnerId));
            }
            else if (primaryBase is not null && suppressedByUserRule is not null)
            {
                result.Add(new KeybindingCatalogEntry(
                    CommandId: commandId,
                    Title: cmd.Title,
                    Category: cmd.Category,
                    EffectiveKey: null,
                    DefaultKey: defaultKey,
                    When: NormalizeWhenText(primaryBase.When),
                    Source: KeybindingSourceKind.User,
                    IsUserModified: true,
                    IsRemovedByUser: true,
                    OwnerId: suppressedByUserRule.Owner.OwnerId));
            }
            else
            {
                var defaultSource = cmd.Owner.Source == CommandSourceKind.Extension
                    ? KeybindingSourceKind.Extension
                    : KeybindingSourceKind.Default;

                result.Add(new KeybindingCatalogEntry(
                    CommandId: commandId,
                    Title: cmd.Title,
                    Category: cmd.Category,
                    EffectiveKey: null,
                    DefaultKey: null,
                    When: null,
                    Source: defaultSource,
                    IsUserModified: false,
                    IsRemovedByUser: false,
                    OwnerId: cmd.Owner.OwnerId));
            }
        }

        result.Sort(static (a, b) =>
        {
            int catCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Category ?? string.Empty, b.Category ?? string.Empty);
            if (catCmp != 0)
                return catCmp;

            int titleCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
            if (titleCmp != 0)
                return titleCmp;

            return StringComparer.Ordinal.Compare(a.CommandId, b.CommandId);
        });

        return result.AsReadOnly();
    }

    /// <summary>
    /// Filters a keybinding catalog using VS Code Keyboard Shortcuts query semantics:
    /// <list type="bullet">
    ///   <item><c>@source:user</c>, <c>@source:default</c>, <c>@source:extension</c></item>
    ///   <item><c>@assigned</c>, <c>@unassigned</c></item>
    ///   <item>Quoted keybinding filters such as <c>"ctrl+k"</c> or <c>"primary+p"</c></item>
    ///   <item>Plain multi-token substring search across <c>CommandId</c>, <c>Title</c>, <c>Category</c>, <c>EffectiveKey</c>, and <c>When</c></item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<KeybindingCatalogEntry> FilterCatalog(
        IReadOnlyList<KeybindingCatalogEntry> catalog,
        string? query,
        KeybindingPlatformKind? platform = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        if (catalog.Count == 0 || string.IsNullOrWhiteSpace(query))
            return catalog;

        var targetPlatform = platform ?? KeybindingPlatforms.Current();
        var tokens = TokenizeFilterQuery(query);
        if (tokens.Count == 0)
            return catalog;

        var parsedFilters = new List<FilterPredicate>(tokens.Count);
        for (int i = 0; i < tokens.Count; i++)
            parsedFilters.Add(CompileFilterToken(tokens[i], targetPlatform));

        var matched = new List<KeybindingCatalogEntry>(catalog.Count);
        for (int i = 0; i < catalog.Count; i++)
        {
            var entry = catalog[i];
            KeyChordSequence? parsedEntrySeq = null;
            bool parsedEntryAttempted = false;
            bool allMatched = true;

            for (int f = 0; f < parsedFilters.Count; f++)
            {
                if (!MatchesFilter(entry, parsedFilters[f], targetPlatform, ref parsedEntrySeq, ref parsedEntryAttempted))
                {
                    allMatched = false;
                    break;
                }
            }

            if (allMatched)
                matched.Add(entry);
        }

        return matched.AsReadOnly();
    }

    /// <summary>
    /// Normalizes <paramref name="keyChord"/> and finds all other catalog entries currently bound
    /// to the exact same key chord sequence.
    /// </summary>
    public static IReadOnlyList<KeybindingConflictInfo> FindConflicts(
        IReadOnlyList<KeybindingCatalogEntry> catalog,
        string keyChord,
        string? excludeCommandId = null,
        KeybindingPlatformKind? platform = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        if (catalog.Count == 0 || string.IsNullOrWhiteSpace(keyChord))
            return [];

        var targetPlatform = platform ?? KeybindingPlatforms.Current();
        if (!KeyChordSequence.TryParse(keyChord.Trim(), targetPlatform, out var targetSeq, out _))
            return [];

        var excluded = string.IsNullOrWhiteSpace(excludeCommandId) ? null : excludeCommandId.Trim();
        var conflicts = new List<KeybindingConflictInfo>();

        for (int i = 0; i < catalog.Count; i++)
        {
            var entry = catalog[i];
            if (excluded is not null && string.Equals(entry.CommandId, excluded, StringComparison.Ordinal))
                continue;
            if (string.IsNullOrWhiteSpace(entry.EffectiveKey))
                continue;

            if (KeyChordSequence.TryParse(entry.EffectiveKey, targetPlatform, out var entrySeq, out _) &&
                entrySeq == targetSeq)
            {
                conflicts.Add(new KeybindingConflictInfo(
                    CommandId: entry.CommandId,
                    Title: entry.Title,
                    Key: entry.EffectiveKey,
                    When: entry.When));
            }
        }

        conflicts.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.CommandId, b.CommandId);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.CommandId, b.CommandId);
        });

        return conflicts.AsReadOnly();
    }

    /// <summary>
    /// Reads user keybinding rules from <paramref name="keybindingsFilePath"/>, tolerating JSONC comments
    /// and trailing commas and returning an empty list when the file is missing or unreadable.
    /// </summary>
    public static async Task<IReadOnlyList<UserKeybindingRuleDto>> ReadUserRulesAsync(
        string keybindingsFilePath,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keybindingsFilePath);
        ct.ThrowIfCancellationRequested();

        var platform = KeybindingPlatforms.Current();
        var read = await ReadEditableEntriesAsync(keybindingsFilePath, ct).ConfigureAwait(false);
        if (!read.Succeeded || read.Entries.Count == 0)
            return [];

        return ToDtos(read.Entries, platform);
    }

    /// <summary>
    /// Validates <paramref name="newKeyChord"/>, removes stale positive user rules for <paramref name="commandId"/>,
    /// inserts a <c>-commandId</c> suppression rule when <paramref name="defaultKeyToSuppress"/> is non-empty and
    /// differs from <paramref name="newKeyChord"/>, appends the new positive rule, and writes <c>keybindings.json</c> atomically.
    /// </summary>
    public static Task<KeybindingMutationResult> SetKeybindingAsync(
        string keybindingsFilePath,
        string commandId,
        string newKeyChord,
        string? when,
        string? defaultKeyToSuppress,
        CancellationToken ct = default) =>
        SetKeybindingAsync(
            keybindingsFilePath,
            commandId,
            newKeyChord,
            when,
            defaultKeyToSuppress,
            KeybindingPlatforms.Current(),
            ct);

    /// <summary>
    /// Platform-explicit overload of <see cref="SetKeybindingAsync(string, string, string, string?, string?, CancellationToken)"/>.
    /// </summary>
    public static async Task<KeybindingMutationResult> SetKeybindingAsync(
        string keybindingsFilePath,
        string commandId,
        string newKeyChord,
        string? when,
        string? defaultKeyToSuppress,
        KeybindingPlatformKind platform,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keybindingsFilePath);
        ct.ThrowIfCancellationRequested();

        var normalizedCmd = commandId?.Trim() ?? string.Empty;
        if (normalizedCmd.Length == 0 || normalizedCmd.StartsWith('-'))
            return KeybindingMutationResult.Failure("Command ID must be a non-empty positive command identifier.");

        if (!KeyChordSequence.TryParse(newKeyChord, platform, out var newSeq, out var keyDiag))
            return KeybindingMutationResult.Failure(keyDiag?.Message ?? "Invalid keybinding chord.");

        var normalizedWhen = string.IsNullOrWhiteSpace(when) ? null : when.Trim();
        if (normalizedWhen is not null)
        {
            var parsedWhen = WhenExpression.ParseOptional(normalizedWhen);
            if (!parsedWhen.IsValid)
            {
                return KeybindingMutationResult.Failure(
                    parsedWhen.ParseDiagnostics.Count > 0
                        ? parsedWhen.ParseDiagnostics[0].Message
                        : "Invalid when expression.");
            }
        }

        var read = await ReadEditableEntriesAsync(keybindingsFilePath, ct).ConfigureAwait(false);
        if (!read.Succeeded)
            return KeybindingMutationResult.Failure(read.ErrorMessage ?? "Failed to parse existing keybindings.json.");

        var entries = read.Entries;
        var normalizedNewKey = FormatChordForJson(newSeq, platform);
        var removalCommand = "-" + normalizedCmd;

        // Remove stale positive user rules for commandId (matching when or general/all when normalizedWhen is null).
        entries.RemoveAll(e =>
            string.Equals(e.Command, normalizedCmd, StringComparison.Ordinal) &&
            (normalizedWhen is null ||
             string.IsNullOrWhiteSpace(e.When) ||
             string.Equals(e.When.Trim(), normalizedWhen, StringComparison.Ordinal)));

        // If defaultKeyToSuppress is provided and differs from newKeyChord, insert a '-commandId' suppression rule.
        if (!string.IsNullOrWhiteSpace(defaultKeyToSuppress) &&
            KeyChordSequence.TryParse(defaultKeyToSuppress, platform, out var defaultSeq, out _) &&
            defaultSeq != newSeq)
        {
            var normalizedDefaultKey = FormatChordForJson(defaultSeq, platform);
            bool alreadySuppressed = entries.Any(e =>
                string.Equals(e.Command, removalCommand, StringComparison.Ordinal) &&
                MatchesEntryKey(e, defaultSeq, platform));

            if (!alreadySuppressed)
            {
                entries.Add(new EditableRuleEntry(
                    Key: normalizedDefaultKey,
                    Mac: null,
                    Win: null,
                    Linux: null,
                    Command: removalCommand,
                    When: null,
                    RawArgsJson: null));
            }
        }

        // Remove any prior '-commandId' entry that targeted the newly assigned chord so the file stays clean.
        entries.RemoveAll(e =>
            string.Equals(e.Command, removalCommand, StringComparison.Ordinal) &&
            MatchesEntryKey(e, newSeq, platform));

        entries.Add(new EditableRuleEntry(
            Key: normalizedNewKey,
            Mac: null,
            Win: null,
            Linux: null,
            Command: normalizedCmd,
            When: normalizedWhen,
            RawArgsJson: null));

        await WriteEditableEntriesAtomicallyAsync(keybindingsFilePath, entries, ct).ConfigureAwait(false);
        return KeybindingMutationResult.Success(normalizedNewKey, ToDtos(entries, platform));
    }

    /// <summary>
    /// Removes user positive rules for <paramref name="commandId"/> and, when <paramref name="hasDefaultBinding"/>
    /// is true, writes a <c>-commandId</c> removal rule so the default binding is truly disabled in <c>keybindings.json</c>.
    /// </summary>
    public static Task<KeybindingMutationResult> RemoveKeybindingAsync(
        string keybindingsFilePath,
        string commandId,
        string? activeKey,
        string? when,
        bool hasDefaultBinding,
        CancellationToken ct = default) =>
        RemoveKeybindingAsync(
            keybindingsFilePath,
            commandId,
            activeKey,
            when,
            hasDefaultBinding,
            KeybindingPlatforms.Current(),
            ct);

    /// <summary>
    /// Platform-explicit overload of <see cref="RemoveKeybindingAsync(string, string, string?, string?, bool, CancellationToken)"/>.
    /// </summary>
    public static async Task<KeybindingMutationResult> RemoveKeybindingAsync(
        string keybindingsFilePath,
        string commandId,
        string? activeKey,
        string? when,
        bool hasDefaultBinding,
        KeybindingPlatformKind platform,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keybindingsFilePath);
        ct.ThrowIfCancellationRequested();

        var normalizedCmd = commandId?.Trim() ?? string.Empty;
        if (normalizedCmd.Length == 0 || normalizedCmd.StartsWith('-'))
            return KeybindingMutationResult.Failure("Command ID must be a non-empty positive command identifier.");

        var normalizedWhen = string.IsNullOrWhiteSpace(when) ? null : when.Trim();
        var read = await ReadEditableEntriesAsync(keybindingsFilePath, ct).ConfigureAwait(false);
        if (!read.Succeeded)
            return KeybindingMutationResult.Failure(read.ErrorMessage ?? "Failed to parse existing keybindings.json.");

        var entries = read.Entries;
        var removalCommand = "-" + normalizedCmd;

        // Remove positive user rules for commandId.
        entries.RemoveAll(e =>
            string.Equals(e.Command, normalizedCmd, StringComparison.Ordinal) &&
            (normalizedWhen is null ||
             string.IsNullOrWhiteSpace(e.When) ||
             string.Equals(e.When.Trim(), normalizedWhen, StringComparison.Ordinal)));

        if (hasDefaultBinding)
        {
            string? normalizedRemovalKey = null;
            KeyChordSequence? parsedActiveSeq = null;
            if (!string.IsNullOrWhiteSpace(activeKey))
            {
                if (KeyChordSequence.TryParse(activeKey, platform, out var seq, out _))
                {
                    parsedActiveSeq = seq;
                    normalizedRemovalKey = FormatChordForJson(seq, platform);
                }
                else
                {
                    normalizedRemovalKey = activeKey.Trim();
                }
            }

            bool alreadyHasRemoval = entries.Any(e =>
                string.Equals(e.Command, removalCommand, StringComparison.Ordinal) &&
                (e.EffectiveKey(platform) is null ||
                 (parsedActiveSeq.HasValue && MatchesEntryKey(e, parsedActiveSeq.Value, platform)) ||
                 (!parsedActiveSeq.HasValue && string.Equals(e.EffectiveKey(platform), normalizedRemovalKey, StringComparison.OrdinalIgnoreCase))));

            if (!alreadyHasRemoval)
            {
                entries.Add(new EditableRuleEntry(
                    Key: normalizedRemovalKey,
                    Mac: null,
                    Win: null,
                    Linux: null,
                    Command: removalCommand,
                    When: null,
                    RawArgsJson: null));
            }
        }
        else
        {
            // No default binding exists, so clean up any lingering removal entries for this command too.
            entries.RemoveAll(e => string.Equals(e.Command, removalCommand, StringComparison.Ordinal));
        }

        await WriteEditableEntriesAtomicallyAsync(keybindingsFilePath, entries, ct).ConfigureAwait(false);
        return KeybindingMutationResult.Success(null, ToDtos(entries, platform));
    }

    /// <summary>
    /// Removes all user positive (<c>commandId</c>) and negative (<c>-commandId</c>) rules for
    /// <paramref name="commandId"/>, restoring default keybindings cleanly.
    /// </summary>
    public static async Task<KeybindingMutationResult> ResetKeybindingAsync(
        string keybindingsFilePath,
        string commandId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keybindingsFilePath);
        ct.ThrowIfCancellationRequested();

        var normalizedCmd = commandId?.Trim() ?? string.Empty;
        if (normalizedCmd.Length == 0 || normalizedCmd.StartsWith('-'))
            return KeybindingMutationResult.Failure("Command ID must be a non-empty positive command identifier.");

        var platform = KeybindingPlatforms.Current();
        var read = await ReadEditableEntriesAsync(keybindingsFilePath, ct).ConfigureAwait(false);
        if (!read.Succeeded)
            return KeybindingMutationResult.Failure(read.ErrorMessage ?? "Failed to parse existing keybindings.json.");

        var entries = read.Entries;
        var removalCommand = "-" + normalizedCmd;

        int removedCount = entries.RemoveAll(e =>
            string.Equals(e.Command, normalizedCmd, StringComparison.Ordinal) ||
            string.Equals(e.Command, removalCommand, StringComparison.Ordinal));

        if (removedCount > 0 || File.Exists(keybindingsFilePath))
            await WriteEditableEntriesAtomicallyAsync(keybindingsFilePath, entries, ct).ConfigureAwait(false);

        return KeybindingMutationResult.Success(null, ToDtos(entries, platform));
    }

    private static KeybindingSourceKind MapSourceKind(KeybindingSource source) => source switch
    {
        KeybindingSource.User => KeybindingSourceKind.User,
        KeybindingSource.Extension => KeybindingSourceKind.Extension,
        _ => KeybindingSourceKind.Default,
    };

    private static string? NormalizeWhenText(WhenExpression expression) =>
        expression.IsAlways || string.IsNullOrWhiteSpace(expression.Source)
            ? null
            : expression.Source.Trim();

    private static KeybindingRule? FindSuppressingRemoval(
        KeybindingRule candidate,
        List<KeybindingRule> removals)
    {
        if (candidate.Source == KeybindingSource.User)
            return null;

        for (int i = 0; i < removals.Count; i++)
        {
            var removal = removals[i];
            if (!string.Equals(removal.CommandId, candidate.CommandId, StringComparison.Ordinal))
                continue;
            if (removal.Source < candidate.Source)
                continue;
            if (removal.Source == candidate.Source && removal.DeclarationOrder <= candidate.DeclarationOrder)
                continue;
            if (!SequencePrefixMatches(removal.Sequence, candidate.Sequence))
                continue;
            if (!candidate.When.Implies(removal.When))
                continue;

            return removal;
        }

        return null;
    }

    private static KeybindingRule? FindSuppressingUnbind(
        KeybindingRule candidate,
        List<KeybindingRule> userUnbinds)
    {
        if (candidate.Source == KeybindingSource.User || !candidate.Sequence.HasValue)
            return null;

        for (int i = 0; i < userUnbinds.Count; i++)
        {
            var unbind = userUnbinds[i];
            if (!unbind.Sequence.HasValue)
                continue;
            if (unbind.Sequence.Value != candidate.Sequence.Value)
                continue;
            if (!candidate.When.Implies(unbind.When))
                continue;

            return unbind;
        }

        return null;
    }

    private static bool SequencePrefixMatches(KeyChordSequence? removalSequence, KeyChordSequence? candidateSequence)
    {
        if (!removalSequence.HasValue)
            return true;
        if (!candidateSequence.HasValue)
            return false;

        var removal = removalSequence.Value;
        var candidate = candidateSequence.Value;
        if (removal.First != candidate.First)
            return false;
        if (!removal.IsChord)
            return true;
        return candidate.IsChord && removal.Second == candidate.Second;
    }

    private static List<RawFilterToken> TokenizeFilterQuery(string query)
    {
        var tokens = new List<RawFilterToken>();
        int i = 0;
        while (i < query.Length)
        {
            while (i < query.Length && char.IsWhiteSpace(query[i]))
                i++;
            if (i >= query.Length)
                break;

            if (query[i] == '"')
            {
                i++; // skip opening quote
                int start = i;
                while (i < query.Length && query[i] != '"')
                    i++;
                var content = query[start..i].Trim();
                if (i < query.Length && query[i] == '"')
                    i++; // skip closing quote
                if (content.Length > 0)
                    tokens.Add(new RawFilterToken(content, IsQuoted: true));
            }
            else
            {
                int start = i;
                while (i < query.Length && !char.IsWhiteSpace(query[i]) && query[i] != '"')
                    i++;
                var content = query[start..i].Trim();
                if (content.Length > 0)
                    tokens.Add(new RawFilterToken(content, IsQuoted: false));
            }
        }

        return tokens;
    }

    private static FilterPredicate CompileFilterToken(RawFilterToken token, KeybindingPlatformKind platform)
    {
        if (token.IsQuoted)
        {
            KeyChordSequence? chord = KeyChordSequence.TryParse(token.Text, platform, out var seq, out _) ? seq : null;
            string normalizedFallback = NormalizePartialKeyFilter(token.Text, platform);
            return new FilterPredicate(FilterPredicateKind.QuotedKey, token.Text, normalizedFallback, chord);
        }

        if (token.Text.StartsWith('@'))
        {
            var lower = token.Text.ToLowerInvariant();
            if (lower is "@source:user")
                return new FilterPredicate(FilterPredicateKind.SourceUser, token.Text, string.Empty, null);
            if (lower is "@source:default" or "@source:system")
                return new FilterPredicate(FilterPredicateKind.SourceDefault, token.Text, string.Empty, null);
            if (lower is "@source:extension")
                return new FilterPredicate(FilterPredicateKind.SourceExtension, token.Text, string.Empty, null);
            if (lower is "@assigned")
                return new FilterPredicate(FilterPredicateKind.Assigned, token.Text, string.Empty, null);
            if (lower is "@unassigned")
                return new FilterPredicate(FilterPredicateKind.Unassigned, token.Text, string.Empty, null);
        }

        KeyChordSequence? optionalChord = KeyChordSequence.TryParse(token.Text, platform, out var plainSeq, out _) ? plainSeq : null;
        return new FilterPredicate(FilterPredicateKind.Text, token.Text, NormalizePartialKeyFilter(token.Text, platform), optionalChord);
    }

    private static bool MatchesFilter(
        KeybindingCatalogEntry entry,
        FilterPredicate predicate,
        KeybindingPlatformKind platform,
        ref KeyChordSequence? parsedEntrySeq,
        ref bool parsedEntryAttempted)
    {
        switch (predicate.Kind)
        {
            case FilterPredicateKind.SourceUser:
                return entry.Source == KeybindingSourceKind.User || entry.IsUserModified;
            case FilterPredicateKind.SourceDefault:
                return entry.Source == KeybindingSourceKind.Default;
            case FilterPredicateKind.SourceExtension:
                return entry.Source == KeybindingSourceKind.Extension;
            case FilterPredicateKind.Assigned:
                return !string.IsNullOrWhiteSpace(entry.EffectiveKey);
            case FilterPredicateKind.Unassigned:
                return string.IsNullOrWhiteSpace(entry.EffectiveKey);
            case FilterPredicateKind.QuotedKey:
            {
                if (string.IsNullOrWhiteSpace(entry.EffectiveKey))
                    return false;

                var entrySeq = EnsureParsedEntrySequence(entry.EffectiveKey, platform, ref parsedEntrySeq, ref parsedEntryAttempted);
                if (predicate.ParsedChord.HasValue && entrySeq.HasValue)
                    return ChordMatchesFilter(entrySeq.Value, predicate.ParsedChord.Value);

                if (entry.EffectiveKey.Contains(predicate.Text, StringComparison.OrdinalIgnoreCase) ||
                    entry.EffectiveKey.Contains(predicate.NormalizedKeyFallback, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (entrySeq.HasValue)
                {
                    var jsonKey = FormatChordForJson(entrySeq.Value, platform);
                    if (jsonKey.Contains(predicate.NormalizedKeyFallback, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                return false;
            }
            default:
            {
                if (entry.CommandId.Contains(predicate.Text, StringComparison.OrdinalIgnoreCase) ||
                    entry.Title.Contains(predicate.Text, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(entry.Category) && entry.Category.Contains(predicate.Text, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(entry.When) && entry.When.Contains(predicate.Text, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(entry.EffectiveKey) && entry.EffectiveKey.Contains(predicate.Text, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }

                if (predicate.ParsedChord.HasValue && !string.IsNullOrWhiteSpace(entry.EffectiveKey))
                {
                    var entrySeq = EnsureParsedEntrySequence(entry.EffectiveKey, platform, ref parsedEntrySeq, ref parsedEntryAttempted);
                    if (entrySeq.HasValue && ChordMatchesFilter(entrySeq.Value, predicate.ParsedChord.Value))
                        return true;
                }

                return false;
            }
        }
    }

    private static KeyChordSequence? EnsureParsedEntrySequence(
        string effectiveKey,
        KeybindingPlatformKind platform,
        ref KeyChordSequence? cached,
        ref bool attempted)
    {
        if (!attempted)
        {
            attempted = true;
            cached = KeyChordSequence.TryParse(effectiveKey, platform, out var seq, out _) ? seq : null;
        }
        return cached;
    }

    private static bool ChordMatchesFilter(KeyChordSequence entrySeq, KeyChordSequence querySeq)
    {
        if (querySeq.IsChord)
            return entrySeq == querySeq;

        return entrySeq.First == querySeq.First ||
            (entrySeq.Second.HasValue && entrySeq.Second.Value == querySeq.First);
    }

    private static string NormalizePartialKeyFilter(string raw, KeybindingPlatformKind platform)
    {
        var primaryAlias = platform == KeybindingPlatformKind.MacOS ? "cmd" : "ctrl";
        var normalized = raw.Trim();
        normalized = normalized.Replace("primary", primaryAlias, StringComparison.OrdinalIgnoreCase);
        normalized = normalized.Replace("ctrlcmd", primaryAlias, StringComparison.OrdinalIgnoreCase);
        return normalized;
    }

    private static string FormatChordForJson(KeyChordSequence sequence, KeybindingPlatformKind platform) =>
        sequence.Second.HasValue
            ? $"{FormatStrokeForJson(sequence.First, platform)} {FormatStrokeForJson(sequence.Second.Value, platform)}"
            : FormatStrokeForJson(sequence.First, platform);

    private static string FormatStrokeForJson(KeyStroke stroke, KeybindingPlatformKind platform)
    {
        var sb = new StringBuilder(24);
        if ((stroke.Modifiers & KeybindingModifiers.Ctrl) != 0)
            sb.Append("ctrl+");
        if ((stroke.Modifiers & KeybindingModifiers.Alt) != 0)
            sb.Append("alt+");
        if ((stroke.Modifiers & KeybindingModifiers.Shift) != 0)
            sb.Append("shift+");
        if ((stroke.Modifiers & KeybindingModifiers.Meta) != 0)
        {
            sb.Append(platform switch
            {
                KeybindingPlatformKind.MacOS => "cmd+",
                KeybindingPlatformKind.Windows => "win+",
                _ => "meta+",
            });
        }

        sb.Append(FormatKeyCodeForJson(stroke.Key));
        return sb.ToString();
    }

    private static string FormatKeyCodeForJson(KeyCode key) => key switch
    {
        >= KeyCode.A and <= KeyCode.Z => ((char)('a' + (key - KeyCode.A))).ToString(),
        >= KeyCode.Digit0 and <= KeyCode.Digit9 => ((char)('0' + (key - KeyCode.Digit0))).ToString(),
        KeyCode.F1 => "f1",
        KeyCode.F2 => "f2",
        KeyCode.F3 => "f3",
        KeyCode.F4 => "f4",
        KeyCode.F5 => "f5",
        KeyCode.F6 => "f6",
        KeyCode.F7 => "f7",
        KeyCode.F8 => "f8",
        KeyCode.F9 => "f9",
        KeyCode.F10 => "f10",
        KeyCode.F11 => "f11",
        KeyCode.F12 => "f12",
        KeyCode.F13 => "f13",
        KeyCode.F14 => "f14",
        KeyCode.F15 => "f15",
        KeyCode.F16 => "f16",
        KeyCode.F17 => "f17",
        KeyCode.F18 => "f18",
        KeyCode.F19 => "f19",
        KeyCode.F20 => "f20",
        KeyCode.F21 => "f21",
        KeyCode.F22 => "f22",
        KeyCode.F23 => "f23",
        KeyCode.F24 => "f24",
        KeyCode.Escape => "escape",
        KeyCode.Enter => "enter",
        KeyCode.Tab => "tab",
        KeyCode.Space => "space",
        KeyCode.Backspace => "backspace",
        KeyCode.Delete => "delete",
        KeyCode.Insert => "insert",
        KeyCode.Home => "home",
        KeyCode.End => "end",
        KeyCode.PageUp => "pageup",
        KeyCode.PageDown => "pagedown",
        KeyCode.ArrowUp => "up",
        KeyCode.ArrowDown => "down",
        KeyCode.ArrowLeft => "left",
        KeyCode.ArrowRight => "right",
        KeyCode.Minus => "-",
        KeyCode.Equal => "=",
        KeyCode.BracketLeft => "[",
        KeyCode.BracketRight => "]",
        KeyCode.Backslash => "\\",
        KeyCode.Semicolon => ";",
        KeyCode.Quote => "'",
        KeyCode.Backquote => "`",
        KeyCode.Comma => ",",
        KeyCode.Period => ".",
        KeyCode.Slash => "/",
        KeyCode.Numpad0 => "numpad0",
        KeyCode.Numpad1 => "numpad1",
        KeyCode.Numpad2 => "numpad2",
        KeyCode.Numpad3 => "numpad3",
        KeyCode.Numpad4 => "numpad4",
        KeyCode.Numpad5 => "numpad5",
        KeyCode.Numpad6 => "numpad6",
        KeyCode.Numpad7 => "numpad7",
        KeyCode.Numpad8 => "numpad8",
        KeyCode.Numpad9 => "numpad9",
        KeyCode.NumpadAdd => "numpad_add",
        KeyCode.NumpadSubtract => "numpad_subtract",
        KeyCode.NumpadMultiply => "numpad_multiply",
        KeyCode.NumpadDivide => "numpad_divide",
        KeyCode.NumpadDecimal => "numpad_decimal",
        KeyCode.NumpadEnter => "numpad_enter",
        _ => key.ToString().ToLowerInvariant(),
    };

    private static bool MatchesEntryKey(
        EditableRuleEntry entry,
        KeyChordSequence expectedSequence,
        KeybindingPlatformKind platform)
    {
        var raw = entry.EffectiveKey(platform);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        return KeyChordSequence.TryParse(raw, platform, out var parsed, out _) && parsed == expectedSequence;
    }

    private static async Task<EditableReadResult> ReadEditableEntriesAsync(
        string keybindingsFilePath,
        CancellationToken ct)
    {
        if (!File.Exists(keybindingsFilePath))
            return new EditableReadResult(true, [], null);

        string text;
        try
        {
            using var stream = new FileStream(
                keybindingsFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16384,
                FileOptions.Asynchronous);

            if (stream.Length > UserKeybindingsConstants.MaxFileBytes)
                return new EditableReadResult(false, [], $"keybindings.json exceeds maximum allowed size ({UserKeybindingsConstants.MaxFileBytes} bytes).");

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return new EditableReadResult(true, [], null);
        }
        catch (DirectoryNotFoundException)
        {
            return new EditableReadResult(true, [], null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new EditableReadResult(false, [], $"Failed to read keybindings.json ({ex.GetType().Name}).");
        }

        if (string.IsNullOrWhiteSpace(text))
            return new EditableReadResult(true, [], null);

        try
        {
            using var doc = JsonDocument.Parse(text, JsoncReadOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return new EditableReadResult(false, [], $"keybindings.json root must be a JSON array, found {doc.RootElement.ValueKind}.");

            var entries = new List<EditableRuleEntry>(doc.RootElement.GetArrayLength());
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;

                var command = TryGetOptionalString(elem, "command");
                if (command is null)
                    continue;

                var key = TryGetOptionalString(elem, "key");
                var mac = TryGetOptionalString(elem, "mac");
                var win = TryGetOptionalString(elem, "win");
                var linux = TryGetOptionalString(elem, "linux");
                var when = TryGetOptionalString(elem, "when");
                string? rawArgsJson = elem.TryGetProperty("args", out var argsProp) &&
                    argsProp.ValueKind != JsonValueKind.Undefined
                    ? argsProp.GetRawText()
                    : null;

                entries.Add(new EditableRuleEntry(
                    Key: key,
                    Mac: mac,
                    Win: win,
                    Linux: linux,
                    Command: command.Trim(),
                    When: string.IsNullOrWhiteSpace(when) ? null : when.Trim(),
                    RawArgsJson: rawArgsJson));
            }

            return new EditableReadResult(true, entries, null);
        }
        catch (JsonException ex)
        {
            // Comments-only JSONC files fail JsonDocument.Parse because no root value token exists.
            if (IsCommentsOnlyJsonc(text))
                return new EditableReadResult(true, [], null);

            return new EditableReadResult(false, [], $"Invalid JSONC syntax in keybindings.json: {ex.Message}");
        }
    }

    private static bool IsCommentsOnlyJsonc(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    i += 2;
                    while (i < text.Length && text[i] is not '\n' and not '\r')
                        i++;
                    continue;
                }

                if (text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/'))
                        i++;
                    if (i + 1 >= text.Length)
                        return false;
                    i += 2;
                    continue;
                }
            }

            return false;
        }

        return true;
    }

    private static string? TryGetOptionalString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static async Task WriteEditableEntriesAtomicallyAsync(
        string keybindingsFilePath,
        IReadOnlyList<EditableRuleEntry> entries,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(keybindingsFilePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(
            directory ?? Path.GetTempPath(),
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16384,
                FileOptions.Asynchronous))
            {
                await using (var writer = new Utf8JsonWriter(fs, JsonWriteOptions))
                {
                    writer.WriteStartArray();
                    for (int i = 0; i < entries.Count; i++)
                    {
                        var entry = entries[i];
                        writer.WriteStartObject();
                        if (entry.Key is not null)
                            writer.WriteString("key", entry.Key);
                        if (entry.Mac is not null)
                            writer.WriteString("mac", entry.Mac);
                        if (entry.Win is not null)
                            writer.WriteString("win", entry.Win);
                        if (entry.Linux is not null)
                            writer.WriteString("linux", entry.Linux);
                        writer.WriteString("command", entry.Command);
                        if (!string.IsNullOrWhiteSpace(entry.When))
                            writer.WriteString("when", entry.When);
                        if (!string.IsNullOrWhiteSpace(entry.RawArgsJson))
                        {
                            using var argsDoc = JsonDocument.Parse(entry.RawArgsJson, JsoncReadOptions);
                            writer.WritePropertyName("args");
                            argsDoc.RootElement.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
        }
    }

    private static IReadOnlyList<UserKeybindingRuleDto> ToDtos(
        IReadOnlyList<EditableRuleEntry> entries,
        KeybindingPlatformKind platform)
    {
        var list = new UserKeybindingRuleDto[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            list[i] = new UserKeybindingRuleDto(
                Key: e.EffectiveKey(platform) ?? string.Empty,
                Command: e.Command,
                When: e.When);
        }
        return list;
    }

    private readonly record struct RawFilterToken(string Text, bool IsQuoted);

    private enum FilterPredicateKind : byte
    {
        Text = 0,
        QuotedKey = 1,
        SourceUser = 2,
        SourceDefault = 3,
        SourceExtension = 4,
        Assigned = 5,
        Unassigned = 6,
    }

    private readonly record struct FilterPredicate(
        FilterPredicateKind Kind,
        string Text,
        string NormalizedKeyFallback,
        KeyChordSequence? ParsedChord);

    private sealed record EditableRuleEntry(
        string? Key,
        string? Mac,
        string? Win,
        string? Linux,
        string Command,
        string? When,
        string? RawArgsJson)
    {
        public string? EffectiveKey(KeybindingPlatformKind platform)
        {
            var platformSpecific = platform switch
            {
                KeybindingPlatformKind.MacOS => Mac,
                KeybindingPlatformKind.Windows => Win,
                KeybindingPlatformKind.Linux => Linux,
                _ => null,
            };
            return !string.IsNullOrWhiteSpace(platformSpecific) ? platformSpecific : Key;
        }
    }

    private readonly record struct EditableReadResult(
        bool Succeeded,
        List<EditableRuleEntry> Entries,
        string? ErrorMessage);
}
