using System.Text;
using System.Text.Json;
using AwA.Code.Core.Configuration;

namespace AwA.Code.Core.Commands;

/// <summary>
/// Stable identifiers and bounds for user <c>keybindings.json</c> overrides.
/// </summary>
public static class UserKeybindingsConstants
{
    public const string OwnerId = "user.keybindings";
    public const string FileName = "keybindings.json";
    public const int MaxFileBytes = 2 * 1024 * 1024;
}

/// <summary>
/// Parsed raw entry from a user <c>keybindings.json</c> JSONC array before/alongside rule compilation.
/// </summary>
public sealed record UserKeybindingRawEntry(
    int EntryIndex,
    string? Key,
    string? Mac,
    string? Win,
    string? Linux,
    string? Command,
    bool HasCommandProperty,
    string? When,
    string? RawArgsJson,
    IReadOnlyList<object?>? ParsedArguments);

/// <summary>
/// Pure result of parsing a VS Code-style <c>keybindings.json</c> JSONC payload.
/// <see cref="Succeeded"/> is <c>false</c> on document-level JSONC syntax errors or a non-array root,
/// signaling callers to preserve the previous valid snapshot.
/// </summary>
public sealed record UserKeybindingsParseResult(
    bool Succeeded,
    IReadOnlyList<UserKeybindingRawEntry> RawEntries,
    IReadOnlyList<KeybindingRule> Rules,
    IReadOnlyList<CommandDiagnostic> Diagnostics,
    int ValidRuleCount,
    int InvalidEntryCount);

/// <summary>
/// Outcome of applying (or reloading/clearing) user keybindings onto a <see cref="KeybindingPlatform"/>.
/// </summary>
public sealed record UserKeybindingsApplyResult(
    bool Applied,
    bool PreservedPreviousSnapshot,
    bool ClearedToDefaults,
    long Generation,
    int ActiveRuleCount,
    IReadOnlyList<CommandDiagnostic> Diagnostics);

/// <summary>
/// Immutable snapshot of the currently active user keybinding override generation.
/// </summary>
public sealed record UserKeybindingsSnapshot(
    long Generation,
    IReadOnlyList<KeybindingRule> Rules,
    IReadOnlyList<CommandDiagnostic> LastDiagnostics,
    bool HasUserOverrides)
{
    public static UserKeybindingsSnapshot Empty { get; } = new(0, [], [], false);
}

/// <summary>
/// Pure, UI-free VS Code <c>keybindings.json</c> JSONC array parser.
/// Supports <c>//</c> and <c>/* */</c> comments, trailing commas, UTF-8 BOM, platform keys
/// (<c>key</c>/<c>mac</c>/<c>win</c>/<c>linux</c>), <c>when</c>, <c>args</c>, 1/2-step chords,
/// <c>-command</c> removal rules, empty-command <c>""</c> unbind rules, declaration order,
/// and per-entry + intra-file conflict diagnostics.
/// </summary>
public static class UserKeybindingsParser
{
    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 64,
    };

    public static UserKeybindingsParseResult Parse(
        string? jsoncText,
        CommandOwner? owner = null,
        KeybindingPlatformKind? targetPlatform = null)
    {
        var effectiveOwner = owner ?? CommandOwner.User(UserKeybindingsConstants.OwnerId, 1);
        effectiveOwner.Validate();
        var platform = targetPlatform ?? KeybindingPlatforms.Current();

        if (jsoncText is null)
        {
            return new UserKeybindingsParseResult(
                Succeeded: false,
                RawEntries: [],
                Rules: [],
                Diagnostics:
                [
                    new CommandDiagnostic(
                        CommandDiagnosticCode.UserKeybindingsParseError,
                        CommandDiagnosticSeverity.Error,
                        "keybindings.json content is null; expected a JSONC array.",
                        Position: 0,
                        Length: 0,
                        SourceId: UserKeybindingsConstants.FileName),
                ],
                ValidRuleCount: 0,
                InvalidEntryCount: 0);
        }

        var jsoncResult = JsoncParser.ParseArray(jsoncText, anonymousSourceId: UserKeybindingsConstants.FileName);
        if (!jsoncResult.Succeeded)
        {
            List<CommandDiagnostic> syntaxDiagnostics = [with(capacity: Math.Max(1, jsoncResult.Diagnostics.Count))];
            foreach (var d in jsoncResult.Diagnostics)
            {
                syntaxDiagnostics.Add(new CommandDiagnostic(
                    CommandDiagnosticCode.UserKeybindingsParseError,
                    CommandDiagnosticSeverity.Error,
                    $"Invalid JSONC syntax in keybindings.json (line {d.Line}, column {d.Column}: {d.Code}).",
                    Position: d.Offset,
                    Length: d.Length,
                    SourceId: UserKeybindingsConstants.FileName));
            }

            if (syntaxDiagnostics.Count == 0)
            {
                syntaxDiagnostics.Add(new CommandDiagnostic(
                    CommandDiagnosticCode.UserKeybindingsParseError,
                    CommandDiagnosticSeverity.Error,
                    "Invalid JSONC syntax in keybindings.json.",
                    Position: 0,
                    Length: 1,
                    SourceId: UserKeybindingsConstants.FileName));
            }

            return new UserKeybindingsParseResult(
                Succeeded: false,
                RawEntries: [],
                Rules: [],
                Diagnostics: syntaxDiagnostics,
                ValidRuleCount: 0,
                InvalidEntryCount: 0);
        }

        // Empty or comments-only keybindings.json is a valid empty override set in VS Code.
        if (jsoncResult.IsEmpty || jsoncResult.RootElement is not { } root)
        {
            return new UserKeybindingsParseResult(
                Succeeded: true,
                RawEntries: [],
                Rules: [],
                Diagnostics: [],
                ValidRuleCount: 0,
                InvalidEntryCount: 0);
        }

        if (root.ValueKind != JsonValueKind.Array)
        {
            return new UserKeybindingsParseResult(
                Succeeded: false,
                RawEntries: [],
                Rules: [],
                Diagnostics:
                [
                    new CommandDiagnostic(
                        CommandDiagnosticCode.UserKeybindingsParseError,
                        CommandDiagnosticSeverity.Error,
                        $"keybindings.json root must be a JSON array, found {root.ValueKind}.",
                        Position: 0,
                        Length: 1,
                        SourceId: UserKeybindingsConstants.FileName),
                ],
                ValidRuleCount: 0,
                InvalidEntryCount: 0);
        }

        var length = root.GetArrayLength();
        List<UserKeybindingRawEntry> rawEntries = [with(capacity: length)];
        List<KeybindingRule> rules = [with(capacity: length)];
        List<CommandDiagnostic> diagnostics = [];
        Dictionary<(KeyChordSequence Sequence, string WhenKey), int> seenPositiveBindings = [];

        int validCount = 0;
        int invalidCount = 0;
        int index = 0;

        foreach (var elem in root.EnumerateArray())
        {
            var entryIndex = index++;
            var entrySource = $"{UserKeybindingsConstants.FileName}[{entryIndex}]";
            var entryOffset = entryIndex < jsoncResult.TopLevelArrayElementLocations.Count
                ? jsoncResult.TopLevelArrayElementLocations[entryIndex].Offset
                : entryIndex;

            if (elem.ValueKind != JsonValueKind.Object)
            {
                invalidCount++;
                diagnostics.Add(new CommandDiagnostic(
                    CommandDiagnosticCode.InvalidKeybinding,
                    CommandDiagnosticSeverity.Error,
                    $"Entry [{entryIndex}] must be a JSON object, found {elem.ValueKind}.",
                    Position: entryOffset,
                    SourceId: entrySource));
                continue;
            }

            var entryDiagnostics = new List<CommandDiagnostic>();

            string? rawKey = ReadOptionalStringProperty(elem, "key", entryIndex, entryOffset, entrySource, entryDiagnostics);
            string? rawMac = ReadOptionalStringProperty(elem, "mac", entryIndex, entryOffset, entrySource, entryDiagnostics);
            string? rawWin = ReadOptionalStringProperty(elem, "win", entryIndex, entryOffset, entrySource, entryDiagnostics);
            string? rawLinux = ReadOptionalStringProperty(elem, "linux", entryIndex, entryOffset, entrySource, entryDiagnostics);
            string? rawWhen = ReadOptionalStringProperty(elem, "when", entryIndex, entryOffset, entrySource, entryDiagnostics);

            bool hasCommand = elem.TryGetProperty("command", out var cmdProp);
            string? rawCommand = null;
            if (!hasCommand)
            {
                entryDiagnostics.Add(new CommandDiagnostic(
                    CommandDiagnosticCode.InvalidKeybinding,
                    CommandDiagnosticSeverity.Error,
                    $"Entry [{entryIndex}] is missing required 'command' string property.",
                    Position: entryOffset,
                    SourceId: entrySource));
            }
            else if (cmdProp.ValueKind != JsonValueKind.String)
            {
                entryDiagnostics.Add(new CommandDiagnostic(
                    CommandDiagnosticCode.InvalidKeybinding,
                    CommandDiagnosticSeverity.Error,
                    $"Entry [{entryIndex}] property 'command' must be a string, found {cmdProp.ValueKind}.",
                    Position: entryOffset,
                    SourceId: entrySource));
            }
            else
            {
                rawCommand = cmdProp.GetString();
            }

            // Per Code OSS abstractKeybindingService.ts:393-396:
            // Only omitted 'args' (undefined) passes 0 arguments.
            // Any defined 'args' — including [1, 2], [], or explicit null — is passed as a single argument!
            string? rawArgsJson = null;
            IReadOnlyList<object?>? parsedArgs = null;
            if (elem.TryGetProperty("args", out var argsProp) && argsProp.ValueKind != JsonValueKind.Undefined)
            {
                rawArgsJson = argsProp.GetRawText();
                parsedArgs = ParseArgumentsElement(argsProp);
            }

            rawEntries.Add(new UserKeybindingRawEntry(
                EntryIndex: entryIndex,
                Key: rawKey,
                Mac: rawMac,
                Win: rawWin,
                Linux: rawLinux,
                Command: rawCommand,
                HasCommandProperty: hasCommand,
                When: rawWhen,
                RawArgsJson: rawArgsJson,
                ParsedArguments: parsedArgs));

            if (entryDiagnostics.Count > 0)
            {
                invalidCount++;
                diagnostics.AddRange(entryDiagnostics);
                continue;
            }

            var ruleId = $"{effectiveOwner.OwnerId}:{effectiveOwner.Generation}:entry:{entryIndex}";
            var rule = KeybindingRule.FromRaw(
                owner: effectiveOwner,
                rawCommandId: rawCommand!,
                key: rawKey,
                mac: rawMac,
                win: rawWin,
                linux: rawLinux,
                when: rawWhen,
                source: KeybindingSource.User,
                targetPlatform: platform,
                ruleId: ruleId,
                arguments: parsedArgs,
                rawArgsJson: rawArgsJson,
                allowEmptyCommandUnbind: true);

            if (!rule.IsValid)
            {
                invalidCount++;
                foreach (var diag in rule.ParseDiagnostics)
                    diagnostics.Add(diag with { SourceId = diag.SourceId ?? entrySource });
                continue;
            }

            // Record intra-file override/conflict diagnostics while keeping upstream later-wins order.
            if (!rule.IsRemoval && rule.Sequence is { } seq && KeybindingPlatforms.Matches(rule.Platform, platform))
            {
                var whenKey = rule.When.Source?.Trim() ?? string.Empty;
                var conflictKey = (seq, whenKey);
                if (seenPositiveBindings.TryGetValue(conflictKey, out var priorIndex))
                {
                    diagnostics.Add(new CommandDiagnostic(
                        CommandDiagnosticCode.KeybindingConflict,
                        CommandDiagnosticSeverity.Warning,
                        $"Entry [{entryIndex}] overrides earlier keybindings.json entry [{priorIndex}] on the same key and when clause; later declaration wins.",
                        Position: entryOffset,
                        SourceId: entrySource));
                }
                seenPositiveBindings[conflictKey] = entryIndex;
            }

            validCount++;
            rules.Add(rule);
        }

        return new UserKeybindingsParseResult(
            Succeeded: true,
            RawEntries: rawEntries,
            Rules: rules,
            Diagnostics: diagnostics,
            ValidRuleCount: validCount,
            InvalidEntryCount: invalidCount);
    }

    public static IReadOnlyList<object?>? ParseArgumentsJson(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(argsJson, JsoncOptions);
            return ParseArgumentsElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Preserves Code OSS <c>abstractKeybindingService.ts:393-396</c> single-argument semantics:
    /// whenever <c>args</c> is defined (including JSON arrays <c>[1, 2]</c>, empty array <c>[]</c>,
    /// objects, primitives, or explicit <c>null</c>), it is passed as a single argument <c>[args]</c>.
    /// </summary>
    private static IReadOnlyList<object?>? ParseArgumentsElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
            return null;

        return [element.Clone()];
    }

    private static string? ReadOptionalStringProperty(
        JsonElement obj,
        string propertyName,
        int entryIndex,
        int entryOffset,
        string entrySource,
        List<CommandDiagnostic> diagnostics)
    {
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (prop.ValueKind != JsonValueKind.String)
        {
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.InvalidKeybinding,
                CommandDiagnosticSeverity.Error,
                $"Entry [{entryIndex}] property '{propertyName}' must be a string, found {prop.ValueKind}.",
                Position: entryOffset,
                SourceId: entrySource));
            return null;
        }

        return prop.GetString();
    }
}

/// <summary>
/// Window-scoped pure manager that applies, atomically replaces, rolls back on syntax error,
/// and clears user <c>keybindings.json</c> rules on a <see cref="KeybindingPlatform"/>.
/// </summary>
public sealed class UserKeybindingsManager
{
    private readonly Lock gate = new();
    private readonly KeybindingPlatform keybindings;
    private long generation;
    private UserKeybindingsSnapshot snapshot = UserKeybindingsSnapshot.Empty;
    private UserKeybindingsApplyResult lastResult = new(
        Applied: false,
        PreservedPreviousSnapshot: false,
        ClearedToDefaults: false,
        Generation: 0,
        ActiveRuleCount: 0,
        Diagnostics: []);

    public UserKeybindingsManager(KeybindingPlatform keybindings)
    {
        this.keybindings = keybindings ?? throw new ArgumentNullException(nameof(keybindings));
    }

    public UserKeybindingsSnapshot Snapshot
    {
        get
        {
            lock (gate)
                return snapshot;
        }
    }

    public UserKeybindingsApplyResult LastApplyResult
    {
        get
        {
            lock (gate)
                return lastResult;
        }
    }

    public event Action<UserKeybindingsApplyResult>? Applied;

    /// <summary>
    /// Applies user <c>keybindings.json</c> JSONC text atomically.
    /// <list type="bullet">
    ///   <item><description><paramref name="jsoncText"/> is <c>null</c>: file missing/deleted — atomically clears user overrides and restores defaults.</description></item>
    ///   <item><description>Document parse error: preserves the previous valid snapshot untouched and returns diagnostics.</description></item>
    ///   <item><description>Valid JSONC array: atomically replaces prior user rules under a new generation and clears any pending chord.</description></item>
    /// </list>
    /// </summary>
    public UserKeybindingsApplyResult ApplyJsonc(string? jsoncText)
    {
        if (jsoncText is null)
            return ClearToDefaults();

        long nextGen;
        UserKeybindingsSnapshot priorSnapshot;
        lock (gate)
        {
            nextGen = generation + 1;
            priorSnapshot = snapshot;
        }

        var owner = CommandOwner.User(UserKeybindingsConstants.OwnerId, nextGen);
        var parsed = UserKeybindingsParser.Parse(jsoncText, owner, keybindings.HostPlatform);
        if (!parsed.Succeeded)
        {
            var preserved = new UserKeybindingsApplyResult(
                Applied: false,
                PreservedPreviousSnapshot: true,
                ClearedToDefaults: false,
                Generation: priorSnapshot.Generation,
                ActiveRuleCount: priorSnapshot.Rules.Count,
                Diagnostics: parsed.Diagnostics);

            lock (gate)
            {
                snapshot = snapshot with { LastDiagnostics = parsed.Diagnostics };
                lastResult = preserved;
            }

            NotifyApplied(preserved);
            return preserved;
        }

        UserKeybindingsApplyResult result;
        lock (gate)
        {
            nextGen = ++generation;
            var committedOwner = CommandOwner.User(UserKeybindingsConstants.OwnerId, nextGen);
            keybindings.ReplaceOwnerRules(committedOwner, parsed.Rules);

            var committedRules = parsed.Rules.Select(r => r with { Owner = committedOwner }).ToArray();
            snapshot = new UserKeybindingsSnapshot(
                Generation: nextGen,
                Rules: committedRules,
                LastDiagnostics: parsed.Diagnostics,
                HasUserOverrides: committedRules.Length > 0);

            result = new UserKeybindingsApplyResult(
                Applied: true,
                PreservedPreviousSnapshot: false,
                ClearedToDefaults: false,
                Generation: nextGen,
                ActiveRuleCount: committedRules.Length,
                Diagnostics: parsed.Diagnostics);
            lastResult = result;
        }

        NotifyApplied(result);
        return result;
    }

    /// <summary>
    /// Atomically removes all user keybinding overrides (e.g., when <c>keybindings.json</c> is deleted),
    /// restores default/extension bindings, and clears any pending chord.
    /// </summary>
    public UserKeybindingsApplyResult ClearToDefaults()
    {
        UserKeybindingsApplyResult result;
        lock (gate)
        {
            var nextGen = ++generation;
            var owner = CommandOwner.User(UserKeybindingsConstants.OwnerId, nextGen);
            keybindings.ReplaceOwnerRules(owner, []);

            snapshot = new UserKeybindingsSnapshot(
                Generation: nextGen,
                Rules: [],
                LastDiagnostics: [],
                HasUserOverrides: false);

            result = new UserKeybindingsApplyResult(
                Applied: true,
                PreservedPreviousSnapshot: false,
                ClearedToDefaults: true,
                Generation: nextGen,
                ActiveRuleCount: 0,
                Diagnostics: []);
            lastResult = result;
        }

        NotifyApplied(result);
        return result;
    }

    /// <summary>
    /// Reads and applies a local <c>keybindings.json</c> file.
    /// Missing files clear overrides to defaults; unreadable or oversized files preserve the previous valid snapshot.
    /// </summary>
    public UserKeybindingsApplyResult ReloadFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
            return ClearToDefaults();

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > UserKeybindingsConstants.MaxFileBytes)
            {
                return PreserveWithIoDiagnostic(
                    $"keybindings.json exceeds maximum allowed size ({UserKeybindingsConstants.MaxFileBytes} bytes).");
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            return ApplyJsonc(text);
        }
        catch (FileNotFoundException)
        {
            return ClearToDefaults();
        }
        catch (DirectoryNotFoundException)
        {
            return ClearToDefaults();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PreserveWithIoDiagnostic($"Failed to read keybindings.json ({ex.GetType().Name}).");
        }
    }

    private UserKeybindingsApplyResult PreserveWithIoDiagnostic(string message)
    {
        CommandDiagnostic[] diags =
        [
            new CommandDiagnostic(
                CommandDiagnosticCode.UserKeybindingsIoError,
                CommandDiagnosticSeverity.Error,
                message,
                SourceId: UserKeybindingsConstants.FileName),
        ];

        UserKeybindingsApplyResult result;
        lock (gate)
        {
            snapshot = snapshot with { LastDiagnostics = diags };
            result = new UserKeybindingsApplyResult(
                Applied: false,
                PreservedPreviousSnapshot: true,
                ClearedToDefaults: false,
                Generation: snapshot.Generation,
                ActiveRuleCount: snapshot.Rules.Count,
                Diagnostics: diags);
            lastResult = result;
        }

        NotifyApplied(result);
        return result;
    }

    private void NotifyApplied(UserKeybindingsApplyResult result)
    {
        var handlers = Applied;
        if (handlers is null)
            return;

        foreach (Action<UserKeybindingsApplyResult> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(result);
            }
            catch
            {
                // Subscriber exceptions must not roll back committed user keybindings state.
            }
        }
    }
}
