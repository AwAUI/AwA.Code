using System.Collections.Frozen;
using System.Text;

namespace AwA.Code.Core.Commands;

public enum KeybindingPlatformKind
{
    Any = 0,
    MacOS = 1,
    Windows = 2,
    Linux = 3,
}

public static class KeybindingPlatforms
{
    public static KeybindingPlatformKind Current()
    {
        if (OperatingSystem.IsMacOS())
            return KeybindingPlatformKind.MacOS;
        if (OperatingSystem.IsWindows())
            return KeybindingPlatformKind.Windows;
        return KeybindingPlatformKind.Linux;
    }

    public static bool Matches(KeybindingPlatformKind rulePlatform, KeybindingPlatformKind hostPlatform)
        => rulePlatform == KeybindingPlatformKind.Any || rulePlatform == hostPlatform;
}

[Flags]
public enum KeybindingModifiers
{
    None = 0,
    Ctrl = 1 << 0,
    Shift = 1 << 1,
    Alt = 1 << 2,
    Meta = 1 << 3,
}

/// <summary>
/// UI-free canonical key codes mapped from desktop physical/logical keys or VS Code keybinding strings.
/// </summary>
public enum KeyCode
{
    Unknown = 0,
    A, B, C, D, E, F, G, H, I, J, K, L, M,
    N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    Digit0, Digit1, Digit2, Digit3, Digit4, Digit5, Digit6, Digit7, Digit8, Digit9,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    F13, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
    Escape,
    Enter,
    Tab,
    Space,
    Backspace,
    Delete,
    Insert,
    Home,
    End,
    PageUp,
    PageDown,
    ArrowUp,
    ArrowDown,
    ArrowLeft,
    ArrowRight,
    Minus,
    Equal,
    BracketLeft,
    BracketRight,
    Backslash,
    Semicolon,
    Quote,
    Backquote,
    Comma,
    Period,
    Slash,
    Numpad0, Numpad1, Numpad2, Numpad3, Numpad4,
    Numpad5, Numpad6, Numpad7, Numpad8, Numpad9,
    NumpadAdd,
    NumpadSubtract,
    NumpadMultiply,
    NumpadDivide,
    NumpadDecimal,
    NumpadEnter,
}

public readonly record struct KeyStroke(KeybindingModifiers Modifiers, KeyCode Key)
{
    /// <summary>
    /// True when the stroke represents a printable character without Ctrl/Alt/Meta (i.e., None or Shift only).
    /// Such strokes must never become chord prefixes inside a text editor domain.
    /// </summary>
    public bool IsPrintableWithoutPrimaryModifier
        => (Modifiers & (KeybindingModifiers.Ctrl | KeybindingModifiers.Alt | KeybindingModifiers.Meta)) == KeybindingModifiers.None &&
           IsPrintableKey(Key);

    public static bool IsPrintableKey(KeyCode key) => key switch
    {
        >= KeyCode.A and <= KeyCode.Z => true,
        >= KeyCode.Digit0 and <= KeyCode.Digit9 => true,
        KeyCode.Space => true,
        KeyCode.Minus or KeyCode.Equal or KeyCode.BracketLeft or KeyCode.BracketRight or
        KeyCode.Backslash or KeyCode.Semicolon or KeyCode.Quote or KeyCode.Backquote or
        KeyCode.Comma or KeyCode.Period or KeyCode.Slash => true,
        >= KeyCode.Numpad0 and <= KeyCode.NumpadDecimal => true,
        _ => false,
    };

    public string Format(KeybindingPlatformKind platform)
    {
        var sb = new StringBuilder();
        if ((Modifiers & KeybindingModifiers.Ctrl) != 0)
            sb.Append("Ctrl+");
        if ((Modifiers & KeybindingModifiers.Alt) != 0)
            sb.Append(platform == KeybindingPlatformKind.MacOS ? "Option+" : "Alt+");
        if ((Modifiers & KeybindingModifiers.Shift) != 0)
            sb.Append("Shift+");
        if ((Modifiers & KeybindingModifiers.Meta) != 0)
            sb.Append(platform == KeybindingPlatformKind.MacOS ? "Cmd+" : platform == KeybindingPlatformKind.Windows ? "Win+" : "Super+");

        sb.Append(FormatKeyCode(Key));
        return sb.ToString();
    }

    public override string ToString() => Format(KeybindingPlatforms.Current());

    private static string FormatKeyCode(KeyCode key) => key switch
    {
        >= KeyCode.Digit0 and <= KeyCode.Digit9 => ((char)('0' + (key - KeyCode.Digit0))).ToString(),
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
        KeyCode.ArrowUp => "Up",
        KeyCode.ArrowDown => "Down",
        KeyCode.ArrowLeft => "Left",
        KeyCode.ArrowRight => "Right",
        KeyCode.Escape => "Esc",
        _ => key.ToString(),
    };
}

/// <summary>
/// A 1-step or 2-step key chord sequence.
/// </summary>
public readonly record struct KeyChordSequence(KeyStroke First, KeyStroke? Second = null)
{
    public bool IsChord => Second.HasValue;
    public int Length => Second.HasValue ? 2 : 1;

    public string Format(KeybindingPlatformKind platform)
        => Second.HasValue
            ? $"{First.Format(platform)} {Second.Value.Format(platform)}"
            : First.Format(platform);

    public override string ToString() => Format(KeybindingPlatforms.Current());

    /// <summary>
    /// Parses a VS Code-style 1- or 2-step keybinding string (e.g. <c>"f9"</c>, <c>"ctrl+\\"</c>,
    /// <c>"cmd+shift+p"</c>, <c>"ctrl+k ctrl+c"</c>).
    /// Rejects empty expressions, sequences longer than 2 chords, or unknown modifiers/keys with exact diagnostics.
    /// </summary>
    public static bool TryParse(
        string? expression,
        KeybindingPlatformKind platform,
        out KeyChordSequence sequence,
        out CommandDiagnostic? diagnostic)
    {
        sequence = default;
        diagnostic = null;

        if (string.IsNullOrWhiteSpace(expression))
        {
            diagnostic = new CommandDiagnostic(
                CommandDiagnosticCode.InvalidKeybinding,
                CommandDiagnosticSeverity.Error,
                "Keybinding sequence cannot be empty.",
                Position: 0,
                Length: expression?.Length ?? 0);
            return false;
        }

        var parts = SplitPartsWithPositions(expression);
        if (parts.Count == 0 || parts.Count > 2)
        {
            var errPos = parts.Count > 2 ? parts[2].Position : 0;
            var errLen = parts.Count > 2 ? parts[2].Text.Length : expression.Length;
            diagnostic = new CommandDiagnostic(
                CommandDiagnosticCode.InvalidKeybinding,
                CommandDiagnosticSeverity.Error,
                $"Keybinding sequence must contain 1 or 2 chords, found {parts.Count}.",
                Position: errPos,
                Length: errLen);
            return false;
        }

        if (!TryParseStroke(parts[0].Text, parts[0].Position, platform, out var first, out diagnostic))
            return false;

        if (parts.Count == 1)
        {
            sequence = new KeyChordSequence(first);
            return true;
        }

        if (!TryParseStroke(parts[1].Text, parts[1].Position, platform, out var second, out diagnostic))
            return false;

        sequence = new KeyChordSequence(first, second);
        return true;
    }

    private static List<(string Text, int Position)> SplitPartsWithPositions(string expression)
    {
        var result = new List<(string, int)>(2);
        int i = 0;
        while (i < expression.Length)
        {
            while (i < expression.Length && char.IsWhiteSpace(expression[i]))
                i++;
            if (i >= expression.Length)
                break;

            int start = i;
            while (i < expression.Length && !char.IsWhiteSpace(expression[i]))
                i++;

            result.Add((expression[start..i], start));
        }
        return result;
    }

    private static bool TryParseStroke(
        string rawStroke,
        int basePosition,
        KeybindingPlatformKind platform,
        out KeyStroke stroke,
        out CommandDiagnostic? diagnostic)
    {
        stroke = default;
        diagnostic = null;

        // Split on '+' while preserving a literal trailing '+' (e.g. "ctrl++")
        var segments = new List<(string Text, int Position)>();
        int start = 0;
        for (int i = 0; i < rawStroke.Length; i++)
        {
            if (rawStroke[i] == '+')
            {
                if (i == start && i == rawStroke.Length - 1)
                {
                    segments.Add(("+", basePosition + start));
                    start = rawStroke.Length;
                    break;
                }
                if (i == start)
                {
                    diagnostic = new CommandDiagnostic(
                        CommandDiagnosticCode.InvalidKeybinding,
                        CommandDiagnosticSeverity.Error,
                        $"Unexpected '+' in keybinding '{rawStroke}'.",
                        Position: basePosition + i,
                        Length: 1);
                    return false;
                }

                segments.Add((rawStroke[start..i], basePosition + start));
                start = i + 1;
            }
        }
        if (start < rawStroke.Length)
            segments.Add((rawStroke[start..], basePosition + start));

        if (segments.Count == 0)
        {
            diagnostic = new CommandDiagnostic(
                CommandDiagnosticCode.InvalidKeybinding,
                CommandDiagnosticSeverity.Error,
                $"Empty key stroke '{rawStroke}'.",
                Position: basePosition,
                Length: rawStroke.Length);
            return false;
        }

        var modifiers = KeybindingModifiers.None;
        KeyCode key = KeyCode.Unknown;

        for (int s = 0; s < segments.Count; s++)
        {
            var (seg, segPos) = segments[s];
            var isLast = s == segments.Count - 1;
            var lower = seg.ToLowerInvariant();

            if (!isLast)
            {
                if (!TryParseModifier(lower, platform, out var mod))
                {
                    diagnostic = new CommandDiagnostic(
                        CommandDiagnosticCode.InvalidKeybinding,
                        CommandDiagnosticSeverity.Error,
                        $"Unknown modifier '{seg}' in keybinding.",
                        Position: segPos,
                        Length: seg.Length);
                    return false;
                }
                modifiers |= mod;
            }
            else
            {
                if (!TryParseKeyCode(lower, out key))
                {
                    diagnostic = new CommandDiagnostic(
                        CommandDiagnosticCode.InvalidKeybinding,
                        CommandDiagnosticSeverity.Error,
                        $"Unknown key '{seg}' in keybinding.",
                        Position: segPos,
                        Length: seg.Length);
                    return false;
                }
            }
        }

        if (key == KeyCode.Unknown)
        {
            diagnostic = new CommandDiagnostic(
                CommandDiagnosticCode.InvalidKeybinding,
                CommandDiagnosticSeverity.Error,
                $"Keybinding '{rawStroke}' does not specify a key.",
                Position: basePosition,
                Length: rawStroke.Length);
            return false;
        }

        stroke = new KeyStroke(modifiers, key);
        return true;
    }

    private static bool TryParseModifier(string token, KeybindingPlatformKind platform, out KeybindingModifiers mod)
    {
        switch (token)
        {
            case "ctrl" or "control":
                mod = KeybindingModifiers.Ctrl;
                return true;
            case "shift":
                mod = KeybindingModifiers.Shift;
                return true;
            case "alt" or "option" or "opt":
                mod = KeybindingModifiers.Alt;
                return true;
            case "cmd" or "command" or "meta" or "win" or "super":
                mod = KeybindingModifiers.Meta;
                return true;
            case "primary" or "ctrlcmd":
                mod = platform == KeybindingPlatformKind.MacOS
                    ? KeybindingModifiers.Meta
                    : KeybindingModifiers.Ctrl;
                return true;
            default:
                mod = KeybindingModifiers.None;
                return false;
        }
    }

    private static bool TryParseKeyCode(string token, out KeyCode key)
    {
        // Support bracketed physical key notation such as "[KeyS]" or "[Backslash]"
        if (token.Length > 2 && token[0] == '[' && token[^1] == ']')
            token = token[1..^1];

        if (token.StartsWith("key", StringComparison.Ordinal) && token.Length == 4 && token[3] is >= 'a' and <= 'z')
        {
            key = KeyCode.A + (token[3] - 'a');
            return true;
        }

        if (token.Length == 1)
        {
            var ch = token[0];
            if (ch is >= 'a' and <= 'z')
            {
                key = KeyCode.A + (ch - 'a');
                return true;
            }
            if (ch is >= '0' and <= '9')
            {
                key = KeyCode.Digit0 + (ch - '0');
                return true;
            }
        }

        key = token switch
        {
            "digit0" => KeyCode.Digit0,
            "digit1" => KeyCode.Digit1,
            "digit2" => KeyCode.Digit2,
            "digit3" => KeyCode.Digit3,
            "digit4" => KeyCode.Digit4,
            "digit5" => KeyCode.Digit5,
            "digit6" => KeyCode.Digit6,
            "digit7" => KeyCode.Digit7,
            "digit8" => KeyCode.Digit8,
            "digit9" => KeyCode.Digit9,
            "f1" => KeyCode.F1,
            "f2" => KeyCode.F2,
            "f3" => KeyCode.F3,
            "f4" => KeyCode.F4,
            "f5" => KeyCode.F5,
            "f6" => KeyCode.F6,
            "f7" => KeyCode.F7,
            "f8" => KeyCode.F8,
            "f9" => KeyCode.F9,
            "f10" => KeyCode.F10,
            "f11" => KeyCode.F11,
            "f12" => KeyCode.F12,
            "f13" => KeyCode.F13,
            "f14" => KeyCode.F14,
            "f15" => KeyCode.F15,
            "f16" => KeyCode.F16,
            "f17" => KeyCode.F17,
            "f18" => KeyCode.F18,
            "f19" => KeyCode.F19,
            "f20" => KeyCode.F20,
            "f21" => KeyCode.F21,
            "f22" => KeyCode.F22,
            "f23" => KeyCode.F23,
            "f24" => KeyCode.F24,
            "escape" or "esc" => KeyCode.Escape,
            "enter" or "return" => KeyCode.Enter,
            "tab" => KeyCode.Tab,
            "space" or "spacebar" => KeyCode.Space,
            "backspace" => KeyCode.Backspace,
            "delete" or "del" => KeyCode.Delete,
            "insert" or "ins" => KeyCode.Insert,
            "home" => KeyCode.Home,
            "end" => KeyCode.End,
            "pageup" or "pgup" => KeyCode.PageUp,
            "pagedown" or "pgdn" => KeyCode.PageDown,
            "up" or "arrowup" => KeyCode.ArrowUp,
            "down" or "arrowdown" => KeyCode.ArrowDown,
            "left" or "arrowleft" => KeyCode.ArrowLeft,
            "right" or "arrowright" => KeyCode.ArrowRight,
            "-" or "minus" or "oem_minus" => KeyCode.Minus,
            "=" or "+" or "equal" or "plus" or "oem_plus" => KeyCode.Equal,
            "[" or "bracketleft" or "oem_4" => KeyCode.BracketLeft,
            "]" or "bracketright" or "oem_6" => KeyCode.BracketRight,
            "\\" or "backslash" or "oem_5" => KeyCode.Backslash,
            ";" or "semicolon" or "oem_1" => KeyCode.Semicolon,
            "'" or "quote" or "oem_7" => KeyCode.Quote,
            "`" or "backquote" or "oem_3" => KeyCode.Backquote,
            "," or "comma" or "oem_comma" => KeyCode.Comma,
            "." or "period" or "oem_period" => KeyCode.Period,
            "/" or "slash" or "oem_2" => KeyCode.Slash,
            "numpad0" => KeyCode.Numpad0,
            "numpad1" => KeyCode.Numpad1,
            "numpad2" => KeyCode.Numpad2,
            "numpad3" => KeyCode.Numpad3,
            "numpad4" => KeyCode.Numpad4,
            "numpad5" => KeyCode.Numpad5,
            "numpad6" => KeyCode.Numpad6,
            "numpad7" => KeyCode.Numpad7,
            "numpad8" => KeyCode.Numpad8,
            "numpad9" => KeyCode.Numpad9,
            "numpad_add" or "numpadadd" => KeyCode.NumpadAdd,
            "numpad_subtract" or "numpadsubtract" => KeyCode.NumpadSubtract,
            "numpad_multiply" or "numpadmultiply" => KeyCode.NumpadMultiply,
            "numpad_divide" or "numpaddivide" => KeyCode.NumpadDivide,
            "numpad_decimal" or "numpaddecimal" => KeyCode.NumpadDecimal,
            "numpad_enter" or "numpadenter" => KeyCode.NumpadEnter,
            _ => KeyCode.Unknown,
        };

        return key != KeyCode.Unknown;
    }
}

/// <summary>
/// Precedence tier for keybinding rules: User &gt; Extension &gt; Builtin.
/// </summary>
public enum KeybindingSource
{
    Builtin = 0,
    Extension = 1,
    User = 2,
}

/// <summary>
/// Input domain scoping where a key event originates.
/// </summary>
public enum KeybindingInputDomain
{
    Any = 0,
    Workbench = 1,
    Editor = 2,
    Terminal = 3,
    QuickInput = 4,
    ModalDialog = 5,
}

/// <summary>
/// Declarative keybinding rule (positive binding, <c>-commandId</c> removal rule,
/// or empty-command <c>""</c> unbinding rule).
/// </summary>
public sealed record KeybindingRule
{
    public required string RuleId { get; init; }
    public required CommandOwner Owner { get; init; }
    public required string CommandId { get; init; }
    public bool IsRemoval { get; init; }
    public bool IsUnbind { get; init; }
    public KeyChordSequence? Sequence { get; init; }
    public KeybindingPlatformKind Platform { get; init; } = KeybindingPlatformKind.Any;
    public WhenExpression When { get; init; } = WhenExpression.Always;
    public KeybindingSource Source { get; init; } = KeybindingSource.Builtin;
    public KeybindingInputDomain InputDomain { get; init; } = KeybindingInputDomain.Any;
    public IReadOnlyList<object?>? Arguments { get; init; }
    public string? RawArgsJson { get; init; }
    public bool AllowRepeat { get; init; }
    public long DeclarationOrder { get; init; }
    public IReadOnlyList<CommandDiagnostic> ParseDiagnostics { get; init; } = [];

    public bool IsValid =>
        ParseDiagnostics.Count == 0 &&
        When.IsValid &&
        (IsUnbind
            ? Sequence.HasValue
            : !string.IsNullOrWhiteSpace(CommandId) && (IsRemoval || Sequence.HasValue));

    /// <summary>
    /// Creates a normalized <see cref="KeybindingRule"/> from VS Code-style raw platform key strings
    /// (<c>key</c>, <c>mac</c>, <c>win</c>, <c>linux</c>) for the target host platform.
    /// Supports <c>-commandId</c> removal convention and (when <paramref name="allowEmptyCommandUnbind"/> is true)
    /// empty-command <c>""</c> unbinding rules. Invalid key or <c>when</c> strings produce
    /// a non-matching invalid rule carrying diagnostics (never throws).
    /// </summary>
    public static KeybindingRule FromRaw(
        CommandOwner owner,
        string rawCommandId,
        string? key,
        string? mac,
        string? win,
        string? linux,
        string? when,
        KeybindingSource source,
        KeybindingPlatformKind targetPlatform,
        string? ruleId = null,
        KeybindingInputDomain inputDomain = KeybindingInputDomain.Any,
        IReadOnlyList<object?>? arguments = null,
        string? rawArgsJson = null,
        bool allowRepeat = false,
        bool allowEmptyCommandUnbind = false)
    {
        ArgumentNullException.ThrowIfNull(owner);
        owner.Validate();

        var diagnostics = new List<CommandDiagnostic>();
        var trimmedCmd = rawCommandId?.Trim() ?? string.Empty;
        bool isUnbind = allowEmptyCommandUnbind && trimmedCmd.Length == 0;
        bool isRemoval = !isUnbind && trimmedCmd.StartsWith('-');
        var normalizedCmd = isRemoval ? trimmedCmd[1..].Trim() : trimmedCmd;

        if (!isUnbind && string.IsNullOrWhiteSpace(normalizedCmd))
        {
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.InvalidKeybinding,
                CommandDiagnosticSeverity.Error,
                isRemoval
                    ? "Keybinding removal rule '-' must specify a command identifier."
                    : "Keybinding rule command identifier cannot be empty."));
        }

        // Select platform-specific override if provided, otherwise fall back to generic 'key'.
        var platformOverride = targetPlatform switch
        {
            KeybindingPlatformKind.MacOS => mac,
            KeybindingPlatformKind.Windows => win,
            KeybindingPlatformKind.Linux => linux,
            _ => null,
        };

        var effectiveRawKey = !string.IsNullOrWhiteSpace(platformOverride) ? platformOverride : key;
        var effectivePlatform = !string.IsNullOrWhiteSpace(platformOverride) ? targetPlatform : KeybindingPlatformKind.Any;

        // If the rule targets only another OS (e.g., only 'mac' was specified on Windows), keep it valid
        // as a non-matching rule for that other platform rather than raising a false parse error.
        if (string.IsNullOrWhiteSpace(effectiveRawKey) && string.IsNullOrWhiteSpace(key))
        {
            var otherPlatform = !string.IsNullOrWhiteSpace(mac)
                ? KeybindingPlatformKind.MacOS
                : !string.IsNullOrWhiteSpace(win)
                    ? KeybindingPlatformKind.Windows
                    : !string.IsNullOrWhiteSpace(linux)
                        ? KeybindingPlatformKind.Linux
                        : KeybindingPlatformKind.Any;

            if (otherPlatform != KeybindingPlatformKind.Any && otherPlatform != targetPlatform)
            {
                var otherRawKey = otherPlatform switch
                {
                    KeybindingPlatformKind.MacOS => mac,
                    KeybindingPlatformKind.Windows => win,
                    KeybindingPlatformKind.Linux => linux,
                    _ => null,
                };

                KeyChordSequence? otherSeq = null;
                if (!string.IsNullOrWhiteSpace(otherRawKey))
                {
                    if (KeyChordSequence.TryParse(otherRawKey, otherPlatform, out var parsedOtherSeq, out var otherKeyDiag))
                    {
                        otherSeq = parsedOtherSeq;
                    }
                    else if (otherKeyDiag is not null)
                    {
                        diagnostics.Add(otherKeyDiag);
                    }
                }

                var otherWhen = WhenExpression.ParseOptional(when);
                if (!otherWhen.IsValid)
                    diagnostics.AddRange(otherWhen.ParseDiagnostics);

                return new KeybindingRule
                {
                    RuleId = string.IsNullOrWhiteSpace(ruleId)
                        ? $"{owner.OwnerId}:{owner.Generation}:{(isRemoval ? "-" : "")}{normalizedCmd}:{otherRawKey ?? "*"}"
                        : ruleId.Trim(),
                    Owner = owner,
                    CommandId = normalizedCmd,
                    IsRemoval = isRemoval,
                    IsUnbind = isUnbind,
                    Sequence = otherSeq,
                    Platform = otherPlatform,
                    When = otherWhen,
                    Source = source,
                    InputDomain = inputDomain,
                    Arguments = arguments,
                    RawArgsJson = rawArgsJson,
                    AllowRepeat = allowRepeat,
                    ParseDiagnostics = diagnostics,
                };
            }
        }

        KeyChordSequence? parsedSequence = null;
        if (!string.IsNullOrWhiteSpace(effectiveRawKey))
        {
            if (KeyChordSequence.TryParse(effectiveRawKey, targetPlatform, out var seq, out var keyDiag))
            {
                parsedSequence = seq;
            }
            else if (keyDiag is not null)
            {
                diagnostics.Add(keyDiag);
            }
        }
        else if (!isRemoval)
        {
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.InvalidKeybinding,
                CommandDiagnosticSeverity.Error,
                isUnbind
                    ? $"Empty-command unbind rule has no key sequence for platform {targetPlatform}."
                    : $"Keybinding rule for '{normalizedCmd}' has no key sequence for platform {targetPlatform}."));
        }

        var parsedWhen = WhenExpression.ParseOptional(when);
        if (!parsedWhen.IsValid)
            diagnostics.AddRange(parsedWhen.ParseDiagnostics);

        return new KeybindingRule
        {
            RuleId = string.IsNullOrWhiteSpace(ruleId)
                ? $"{owner.OwnerId}:{owner.Generation}:{(isUnbind ? "<unbind>" : isRemoval ? "-" + normalizedCmd : normalizedCmd)}:{effectiveRawKey ?? "*"}"
                : ruleId.Trim(),
            Owner = owner,
            CommandId = normalizedCmd,
            IsRemoval = isRemoval,
            IsUnbind = isUnbind,
            Sequence = parsedSequence,
            Platform = effectivePlatform,
            When = parsedWhen,
            Source = source,
            InputDomain = inputDomain,
            Arguments = arguments,
            RawArgsJson = rawArgsJson,
            AllowRepeat = allowRepeat,
            ParseDiagnostics = diagnostics,
        };
    }
}

/// <summary>
/// UI-free key input event fed into <see cref="KeybindingPlatform.Resolve"/>.
/// </summary>
public sealed record KeyInputEvent
{
    public required KeyStroke Stroke { get; init; }
    public KeybindingInputDomain InputDomain { get; init; } = KeybindingInputDomain.Workbench;
    public required string WindowId { get; init; }
    public required long FocusEpoch { get; init; }
    public bool IsDefaultPrevented { get; init; }
    public bool IsSystemReserved { get; init; }
    public bool IsImeComposing { get; init; }
    public bool IsRepeat { get; init; }
    public string? DispatchId { get; init; }
}

public enum KeybindingMatchDisposition
{
    Matched = 0,
    ChordPrefixMatched = 1,
    Shadowed = 2,
    RemovedByRule = 3,
    WhenFalse = 4,
    WhenInvalid = 5,
    PlatformMismatch = 6,
    InputDomainMismatch = 7,
    RepeatBlocked = 8,
    PrintablePrefixBlocked = 9,
    RuleInvalid = 10,
    Unbound = 11,
}

public sealed record KeybindingCandidateTrace(
    string RuleId,
    string CommandId,
    CommandOwner Owner,
    KeybindingSource Source,
    KeybindingMatchDisposition Disposition,
    string? Detail = null,
    IReadOnlyList<CommandDiagnostic>? Diagnostics = null);

public enum ChordClearReason
{
    None = 0,
    Completed = 1,
    NoMatch = 2,
    Escape = 3,
    Timeout = 4,
    FocusChanged = 5,
    WindowChanged = 6,
    ImeStarted = 7,
    RulesReloaded = 8,
    Explicit = 9,
}

public sealed record PendingChordState(
    KeyStroke FirstStroke,
    string WindowId,
    long FocusEpoch,
    DateTimeOffset StartedAt,
    DateTimeOffset ExpiresAt,
    long RulesVersion,
    string DisplayHint);

public enum KeybindingResolutionStatus
{
    Ignored = 0,
    NoMatch = 1,
    Matched = 2,
    ChordPending = 3,
    ChordCancelled = 4,
    ChordNoMatch = 5,
}

public sealed record KeybindingResolutionResult(
    KeybindingResolutionStatus Status,
    bool ShouldConsumeEvent,
    KeybindingRule? MatchedRule = null,
    PendingChordState? PendingChord = null,
    ChordClearReason ClearedChordReason = ChordClearReason.None,
    string? DispatchId = null,
    IReadOnlyList<KeybindingCandidateTrace>? Candidates = null)
{
    public IReadOnlyList<KeybindingCandidateTrace> EffectiveCandidates => Candidates ?? [];
}

public sealed record KeybindingDispatchResult(
    KeybindingResolutionResult Resolution,
    CommandResult? ExecutionResult);

/// <summary>
/// Window-scoped keybinding registry, priority/removal resolver, and 1/2-step chord state machine.
/// Pure rules with injected <see cref="TimeProvider"/> and zero UI dependencies.
/// </summary>
public sealed class KeybindingPlatform : IDisposable
{
    private const int MaxTrackedDispatchIds = 2048;

    private sealed record RuleEntry(KeybindingRule Rule, long Token);

    private readonly Lock gate = new();
    private readonly List<RuleEntry> rules = [];
    private readonly HashSet<string> dispatchIdSet = new(StringComparer.Ordinal);
    private readonly Queue<string> dispatchIdOrder = new();
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan chordTimeout;
    private readonly WhenEvaluationOptions? whenOptions;

    private long nextToken;
    private long nextDeclarationOrder;
    private long rulesVersion;
    private CompiledKeybindingIndex? compiledIndex;
    private long compiledIndexBuildCount;
    private PendingChordState? pendingChord;
    private bool disposed;

    public KeybindingPlatform(
        KeybindingPlatformKind? hostPlatform = null,
        TimeProvider? timeProvider = null,
        TimeSpan? chordTimeout = null,
        WhenEvaluationOptions? whenOptions = null,
        string scopeId = "keybindings")
    {
        ScopeId = string.IsNullOrWhiteSpace(scopeId) ? "keybindings" : scopeId.Trim();
        HostPlatform = hostPlatform ?? KeybindingPlatforms.Current();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.chordTimeout = chordTimeout ?? TimeSpan.FromMilliseconds(1500);
        if (this.chordTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(chordTimeout), this.chordTimeout, "Chord timeout must be positive.");
        this.whenOptions = whenOptions;
    }

    public string ScopeId { get; }
    public KeybindingPlatformKind HostPlatform { get; }
    public long RulesVersion => Volatile.Read(ref rulesVersion);
    internal long CompiledIndexBuildCount => Interlocked.Read(ref compiledIndexBuildCount);

    public event Action<long>? RulesChanged;

    public PendingChordState? CurrentPendingChord
    {
        get
        {
            lock (gate)
            {
                if (pendingChord is null)
                    return null;
                if (timeProvider.GetUtcNow() >= pendingChord.ExpiresAt || pendingChord.RulesVersion != rulesVersion)
                {
                    pendingChord = null;
                    return null;
                }
                return pendingChord;
            }
        }
    }

    /// <summary>
    /// Registers a keybinding rule under its owner and generation.
    /// Returns an idempotent handle that only revokes this exact registration token.
    /// Clears any pending chord because the rule table changed.
    /// </summary>
    public ICommandRegistration Register(KeybindingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(rule.Owner);
        rule.Owner.Validate();

        long token;
        long newVersion = 0;
        bool registered = false;
        lock (gate)
        {
            if (disposed)
                return new GuardedRegistration(ScopeId, rule.RuleId, rule.Owner, 0, static () => { });

            // Ignore stale registration from the same owner when a strictly newer generation already owns the same binding key.
            bool hasNewerFromSameOwner = rules.Any(e =>
                e.Rule.Owner.HasSameOwnerId(rule.Owner) &&
                string.Equals(e.Rule.CommandId, rule.CommandId, StringComparison.Ordinal) &&
                e.Rule.IsRemoval == rule.IsRemoval &&
                e.Rule.IsUnbind == rule.IsUnbind &&
                Nullable.Equals(e.Rule.Sequence, rule.Sequence) &&
                e.Rule.Platform == rule.Platform &&
                e.Rule.Owner.Generation > rule.Owner.Generation);

            if (hasNewerFromSameOwner)
                return new GuardedRegistration(ScopeId, rule.RuleId, rule.Owner, 0, static () => { });

            // Upgrade: replace older generations from the same owner for the same binding key.
            rules.RemoveAll(e =>
                e.Rule.Owner.HasSameOwnerId(rule.Owner) &&
                string.Equals(e.Rule.CommandId, rule.CommandId, StringComparison.Ordinal) &&
                e.Rule.IsRemoval == rule.IsRemoval &&
                e.Rule.IsUnbind == rule.IsUnbind &&
                Nullable.Equals(e.Rule.Sequence, rule.Sequence) &&
                e.Rule.Platform == rule.Platform &&
                e.Rule.Owner.Generation < rule.Owner.Generation);

            token = ++nextToken;
            var order = rule.DeclarationOrder > 0 ? rule.DeclarationOrder : ++nextDeclarationOrder;
            if (order > nextDeclarationOrder)
                nextDeclarationOrder = order;

            var stored = rule with { DeclarationOrder = order };
            rules.Add(new RuleEntry(stored, token));
            Volatile.Write(ref compiledIndex, null);
            newVersion = Interlocked.Increment(ref rulesVersion);
            pendingChord = null;
            registered = true;
        }

        if (registered)
            NotifyRulesChanged(newVersion);

        var capturedToken = token;
        return new GuardedRegistration(ScopeId, rule.RuleId, rule.Owner, capturedToken, () => RevokeByToken(capturedToken));
    }

    /// <summary>
    /// Atomically replaces all rules owned by <paramref name="newOwner"/> (with generation &lt;= <c>newOwner.Generation</c>)
    /// with <paramref name="newRules"/> in exact list order, clearing any pending chord and incrementing <see cref="RulesVersion"/> once.
    /// Stale generations (&lt; active generation for the same owner) are ignored without mutating the rule table.
    /// </summary>
    public ICommandRegistration ReplaceOwnerRules(
        CommandOwner newOwner,
        IReadOnlyList<KeybindingRule> newRules)
    {
        ArgumentNullException.ThrowIfNull(newOwner);
        ArgumentNullException.ThrowIfNull(newRules);
        newOwner.Validate();

        long batchToken;
        long newVersion = 0;
        bool applied = false;

        lock (gate)
        {
            if (disposed)
                return new GuardedRegistration(ScopeId, $"{newOwner.OwnerId}:batch", newOwner, 0, static () => { });

            bool hasNewer = rules.Any(e =>
                e.Rule.Owner.HasSameOwnerId(newOwner) &&
                e.Rule.Owner.Generation > newOwner.Generation);

            if (hasNewer)
                return new GuardedRegistration(ScopeId, $"{newOwner.OwnerId}:batch", newOwner, 0, static () => { });

            rules.RemoveAll(e =>
                e.Rule.Owner.HasSameOwnerId(newOwner) &&
                e.Rule.Owner.Generation <= newOwner.Generation);

            batchToken = ++nextToken;
            for (int i = 0; i < newRules.Count; i++)
            {
                var incoming = newRules[i];
                var order = ++nextDeclarationOrder;
                var stored = incoming with
                {
                    Owner = newOwner,
                    DeclarationOrder = order,
                };
                rules.Add(new RuleEntry(stored, batchToken));
            }

            Volatile.Write(ref compiledIndex, null);
            newVersion = Interlocked.Increment(ref rulesVersion);
            pendingChord = null;
            applied = true;
        }

        if (applied)
            NotifyRulesChanged(newVersion);

        var capturedBatchToken = batchToken;
        return new GuardedRegistration(
            ScopeId,
            $"{newOwner.OwnerId}:gen:{newOwner.Generation}",
            newOwner,
            capturedBatchToken,
            () => RevokeByToken(capturedBatchToken));
    }

    /// <summary>
    /// Revokes all keybinding rules belonging to <paramref name="ownerId"/> with generation &lt;= <paramref name="maxGeneration"/>.
    /// Clears any pending chord if rules changed.
    /// </summary>
    public int RevokeOwner(string ownerId, long? maxGeneration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var normalizedOwner = ownerId.Trim();

        int removed;
        long newVersion = 0;
        lock (gate)
        {
            removed = rules.RemoveAll(entry =>
                entry.Rule.Owner.HasSameOwnerId(normalizedOwner) &&
                (!maxGeneration.HasValue || entry.Rule.Owner.Generation <= maxGeneration.Value));

            if (removed > 0)
            {
                Volatile.Write(ref compiledIndex, null);
                newVersion = Interlocked.Increment(ref rulesVersion);
                pendingChord = null;
            }
        }

        if (removed > 0)
            NotifyRulesChanged(newVersion);

        return removed;
    }

    /// <summary>
    /// Explicitly clears any active 2-step chord prefix (e.g., on focus change, IME start, or reload).
    /// </summary>
    public bool ClearPendingChord(ChordClearReason reason = ChordClearReason.Explicit)
    {
        lock (gate)
        {
            if (pendingChord is null)
                return false;
            pendingChord = null;
            return true;
        }
    }

    public IReadOnlyList<KeybindingRule> Snapshot()
    {
        lock (gate)
        {
            return rules.Select(static r => r.Rule).ToArray();
        }
    }

    /// <summary>
    /// Returns effective (non-removed, valid, platform-matching) keybindings for <paramref name="commandId"/>
    /// in highest-priority order, suitable for displaying shortcuts in menus and the command palette.
    /// </summary>
    public IReadOnlyList<KeybindingRule> GetEffectiveBindingsForCommand(
        string commandId,
        IContextKeyLookup? context = null)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return [];

        var normalizedCommand = commandId.Trim();
        var index = GetOrBuildCompiledIndex();
        if (!index.EffectiveByCommand.TryGetValue(normalizedCommand, out var cmdRules) || cmdRules.Length == 0)
            return [];

        HashSet<KeyChordSequence>? emittedSequences = null;
        KeyChordSequence? singleEmittedSeq = null;
        List<KeybindingRule>? result = null;

        for (int i = 0; i < cmdRules.Length; i++)
        {
            var candidate = cmdRules[i];
            var rule = candidate.Rule;
            var seq = rule.Sequence!.Value;

            if (context is not null && !rule.When.Evaluate(context, whenOptions).IsMatch)
                continue;

            if (singleEmittedSeq.HasValue)
            {
                if (emittedSequences is not null)
                {
                    if (emittedSequences.Contains(seq))
                        continue;
                }
                else if (singleEmittedSeq.Value == seq)
                {
                    continue;
                }
            }

            bool shadowed = false;
            if (index.ActiveBySequence.TryGetValue(seq, out var seqRules))
            {
                for (int j = 0; j < seqRules.Length; j++)
                {
                    var other = seqRules[j];
                    if (other.PrecedenceRank >= candidate.PrecedenceRank)
                        break;

                    var otherRule = other.Rule;
                    if (!otherRule.IsUnbind && string.Equals(otherRule.CommandId, normalizedCommand, StringComparison.Ordinal))
                        continue;

                    bool otherMatches = context is null
                        ? otherRule.When.IsAlways
                        : otherRule.When.Evaluate(context, whenOptions).IsMatch;

                    if (otherMatches)
                    {
                        shadowed = true;
                        break;
                    }
                }
            }

            if (shadowed)
                continue;

            if (!singleEmittedSeq.HasValue)
            {
                singleEmittedSeq = seq;
            }
            else
            {
                emittedSequences ??= [singleEmittedSeq.Value];
                emittedSequences.Add(seq);
            }

            result ??= [with(capacity: cmdRules.Length)];
            result.Add(rule);
        }

        return result is null ? [] : result;
    }

    /// <summary>
    /// Resolves a key input event against the active rule set, context keys, and 1/2-step chord state machine.
    /// </summary>
    public KeybindingResolutionResult Resolve(KeyInputEvent input, IContextKeyLookup context)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(context);

        if (!TryClaimDispatchId(input.DispatchId))
        {
            return new KeybindingResolutionResult(
                KeybindingResolutionStatus.Ignored,
                ShouldConsumeEvent: false,
                DispatchId: input.DispatchId);
        }

        if (input.IsDefaultPrevented || input.IsSystemReserved)
        {
            return new KeybindingResolutionResult(
                KeybindingResolutionStatus.Ignored,
                ShouldConsumeEvent: false,
                DispatchId: input.DispatchId);
        }

        var now = timeProvider.GetUtcNow();
        PendingChordState? activePending = null;
        ChordClearReason clearedReason = ChordClearReason.None;
        CompiledKeybindingIndex? indexSnapshot = null;
        KeybindingRule[]? rawRulesForBuild = null;
        long currentVersion;

        lock (gate)
        {
            if (disposed)
            {
                return new KeybindingResolutionResult(
                    KeybindingResolutionStatus.Ignored,
                    ShouldConsumeEvent: false,
                    DispatchId: input.DispatchId);
            }

            currentVersion = rulesVersion;

            if (input.IsImeComposing)
            {
                if (pendingChord is not null)
                {
                    pendingChord = null;
                    clearedReason = ChordClearReason.ImeStarted;
                }
                return new KeybindingResolutionResult(
                    KeybindingResolutionStatus.Ignored,
                    ShouldConsumeEvent: false,
                    ClearedChordReason: clearedReason,
                    DispatchId: input.DispatchId);
            }

            if (pendingChord is not null)
            {
                if (now >= pendingChord.ExpiresAt)
                {
                    pendingChord = null;
                    clearedReason = ChordClearReason.Timeout;
                }
                else if (pendingChord.RulesVersion != currentVersion)
                {
                    pendingChord = null;
                    clearedReason = ChordClearReason.RulesReloaded;
                }
                else if (!string.Equals(pendingChord.WindowId, input.WindowId, StringComparison.Ordinal))
                {
                    pendingChord = null;
                    clearedReason = ChordClearReason.WindowChanged;
                }
                else if (pendingChord.FocusEpoch != input.FocusEpoch)
                {
                    pendingChord = null;
                    clearedReason = ChordClearReason.FocusChanged;
                }
                else
                {
                    activePending = pendingChord;
                }
            }

            if (compiledIndex is not null && compiledIndex.Version == currentVersion)
                indexSnapshot = compiledIndex;
            else
                rawRulesForBuild = CopyRulesLocked();
        }

        if (indexSnapshot is null)
        {
            indexSnapshot = BuildAndCacheCompiledIndex(currentVersion, rawRulesForBuild!);
        }

        // Handle active 2-step chord continuation.
        if (activePending is not null)
        {
            lock (gate)
            {
                pendingChord = null;
            }

            if (input.Stroke.Modifiers == KeybindingModifiers.None && input.Stroke.Key == KeyCode.Escape)
            {
                return new KeybindingResolutionResult(
                    KeybindingResolutionStatus.ChordCancelled,
                    ShouldConsumeEvent: true,
                    ClearedChordReason: ChordClearReason.Escape,
                    DispatchId: input.DispatchId);
            }

            var chordMatch = MatchRules(
                indexSnapshot,
                input,
                context,
                firstStroke: activePending.FirstStroke,
                secondStroke: input.Stroke,
                out var chordCandidates);

            if (chordMatch is not null && !chordMatch.IsUnbind)
            {
                return new KeybindingResolutionResult(
                    KeybindingResolutionStatus.Matched,
                    ShouldConsumeEvent: true,
                    MatchedRule: chordMatch,
                    ClearedChordReason: ChordClearReason.Completed,
                    DispatchId: input.DispatchId,
                    Candidates: chordCandidates);
            }

            // Invalid or explicitly unbound second key consumes the chord attempt and NEVER replays the first key.
            return new KeybindingResolutionResult(
                KeybindingResolutionStatus.ChordNoMatch,
                ShouldConsumeEvent: true,
                ClearedChordReason: ChordClearReason.NoMatch,
                DispatchId: input.DispatchId,
                Candidates: chordCandidates);
        }

        // Resolve fresh 1-step match vs 2-step chord prefix.
        var winner = MatchRules(
            indexSnapshot,
            input,
            context,
            firstStroke: input.Stroke,
            secondStroke: null,
            out var candidates);

        if (winner is null || winner.IsUnbind)
        {
            return new KeybindingResolutionResult(
                KeybindingResolutionStatus.NoMatch,
                ShouldConsumeEvent: false,
                ClearedChordReason: clearedReason,
                DispatchId: input.DispatchId,
                Candidates: candidates);
        }

        if (winner.Sequence!.Value.IsChord)
        {
            var hint = $"({input.Stroke.Format(HostPlatform)}) was pressed. Waiting for second key of chord...";
            var nextPending = new PendingChordState(
                FirstStroke: input.Stroke,
                WindowId: input.WindowId,
                FocusEpoch: input.FocusEpoch,
                StartedAt: now,
                ExpiresAt: now + chordTimeout,
                RulesVersion: currentVersion,
                DisplayHint: hint);

            lock (gate)
            {
                if (!disposed && rulesVersion == currentVersion)
                    pendingChord = nextPending;
            }

            return new KeybindingResolutionResult(
                KeybindingResolutionStatus.ChordPending,
                ShouldConsumeEvent: true,
                PendingChord: nextPending,
                ClearedChordReason: clearedReason,
                DispatchId: input.DispatchId,
                Candidates: candidates);
        }

        return new KeybindingResolutionResult(
            KeybindingResolutionStatus.Matched,
            ShouldConsumeEvent: true,
            MatchedRule: winner,
            ClearedChordReason: clearedReason,
            DispatchId: input.DispatchId,
            Candidates: candidates);
    }

    /// <summary>
    /// Resolves a key input event and, when a binding matches, dispatches it once through
    /// <see cref="WindowCommandPlatform"/> with <see cref="CommandOrigin.Keybinding"/>.
    /// </summary>
    public async ValueTask<KeybindingDispatchResult> ResolveAndDispatchAsync(
        KeyInputEvent input,
        IContextKeyLookup context,
        WindowCommandPlatform commands,
        long workspaceEpoch,
        CommandTarget? target = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commands);

        var resolution = Resolve(input, context);
        if (resolution.Status != KeybindingResolutionStatus.Matched || resolution.MatchedRule is null)
            return new KeybindingDispatchResult(resolution, null);

        var matched = resolution.MatchedRule;
        var invocation = new CommandInvocation
        {
            CommandId = matched.CommandId,
            Origin = CommandOrigin.Keybinding,
            WindowId = input.WindowId,
            WorkspaceEpoch = workspaceEpoch,
            Target = target,
            Arguments = matched.Arguments,
            ContextOverride = context,
            DispatchId = input.DispatchId,
            CancellationToken = cancellationToken,
        };

        var execResult = await commands.ExecuteAsync(invocation).ConfigureAwait(false);
        return new KeybindingDispatchResult(resolution, execResult);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            rules.Clear();
            Volatile.Write(ref compiledIndex, null);
            pendingChord = null;
            Interlocked.Increment(ref rulesVersion);
        }
    }

    private KeybindingRule? MatchRules(
        CompiledKeybindingIndex index,
        KeyInputEvent input,
        IContextKeyLookup context,
        KeyStroke firstStroke,
        KeyStroke? secondStroke,
        out IReadOnlyList<KeybindingCandidateTrace> candidates)
    {
        if (!index.ByFirstStroke.TryGetValue(firstStroke, out var entries) || entries.Length == 0)
        {
            candidates = Array.Empty<KeybindingCandidateTrace>();
            return null;
        }

        List<KeybindingCandidateTrace>? traceList = null;
        HashSet<KeyChordSequence>? unboundTwoStepChords = null;
        KeybindingRule? winner = null;

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly var entry = ref entries[i];
            var rule = entry.Rule;
            var seq = rule.Sequence!.Value;

            if (secondStroke.HasValue && (!seq.IsChord || seq.Second != secondStroke.Value))
                continue;

            if (entry.IsInvalid)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.RuleInvalid,
                    "Rule has parse diagnostics.",
                    rule.ParseDiagnostics));
                continue;
            }

            if (entry.IsPlatformMismatch)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.PlatformMismatch,
                    $"Rule platform {rule.Platform} does not match host {HostPlatform}."));
                continue;
            }

            // Check input domain compatibility.
            if (rule.InputDomain != KeybindingInputDomain.Any && rule.InputDomain != input.InputDomain)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.InputDomainMismatch,
                    $"Rule domain {rule.InputDomain} does not match input domain {input.InputDomain}."));
                continue;
            }

            // Unmodified printable keys cannot become chord prefixes inside a text editor.
            if (!secondStroke.HasValue &&
                seq.IsChord &&
                input.InputDomain == KeybindingInputDomain.Editor &&
                firstStroke.IsPrintableWithoutPrimaryModifier)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.PrintablePrefixBlocked,
                    "Unmodified printable key cannot start a chord prefix in the editor domain."));
                continue;
            }

            // Check repeat gate.
            if (input.IsRepeat && !rule.AllowRepeat)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.RepeatBlocked,
                    "Key repeat ignored because rule does not allow repeat."));
                continue;
            }

            // Static '-commandId' removal suppression was pre-evaluated once when building the compiled index.
            if (entry.SuppressingRemoval is { } removingRule)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.RemovedByRule,
                    $"Removed by rule '{removingRule.RuleId}'."));
                continue;
            }

            // If a higher-priority 2-step empty-command unbind already blocked this exact 2-step chord, suppress it.
            if (!secondStroke.HasValue && seq.IsChord && unboundTwoStepChords is not null && unboundTwoStepChords.Contains(seq))
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.Shadowed,
                    "Chord sequence unbound by higher-precedence empty-command rule."));
                continue;
            }

            // Evaluate when expression.
            var whenResult = rule.When.Evaluate(context, whenOptions);
            if (whenResult.HasErrors)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.WhenInvalid,
                    "When expression failed evaluation.",
                    whenResult.Diagnostics));
                continue;
            }

            if (!whenResult.IsMatch)
            {
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.WhenFalse,
                    "When condition evaluated to false."));
                continue;
            }

            // On first stroke, a 2-step empty-command unbind suppresses only that exact 2-step chord
            // without blocking sibling chords that share the same prefix.
            if (!secondStroke.HasValue && rule.IsUnbind && seq.IsChord)
            {
                unboundTwoStepChords ??= [];
                unboundTwoStepChords.Add(seq);
                traceList ??= [with(capacity: entries.Length)];
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.Unbound,
                    "Unbound 2-step chord sequence."));
                continue;
            }

            traceList ??= [with(capacity: entries.Length)];
            if (winner is null)
            {
                winner = rule;
                var disposition = rule.IsUnbind
                    ? KeybindingMatchDisposition.Unbound
                    : !secondStroke.HasValue && seq.IsChord
                        ? KeybindingMatchDisposition.ChordPrefixMatched
                        : KeybindingMatchDisposition.Matched;
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    disposition));
            }
            else
            {
                traceList.Add(new KeybindingCandidateTrace(
                    rule.RuleId,
                    rule.CommandId,
                    rule.Owner,
                    rule.Source,
                    KeybindingMatchDisposition.Shadowed,
                    $"Shadowed by higher-precedence rule '{winner.RuleId}'."));
            }
        }

        candidates = traceList is null ? Array.Empty<KeybindingCandidateTrace>() : traceList;
        return winner;
    }

    private CompiledKeybindingIndex GetOrBuildCompiledIndex()
    {
        long version = Volatile.Read(ref rulesVersion);
        var cached = Volatile.Read(ref compiledIndex);
        if (cached is not null && cached.Version == version)
            return cached;

        KeybindingRule[] snapshot;
        lock (gate)
        {
            version = rulesVersion;
            if (compiledIndex is not null && compiledIndex.Version == version)
                return compiledIndex;

            snapshot = CopyRulesLocked();
        }

        return BuildAndCacheCompiledIndex(version, snapshot);
    }

    private CompiledKeybindingIndex BuildAndCacheCompiledIndex(long version, KeybindingRule[] snapshot)
    {
        var built = CompiledKeybindingIndex.Build(version, snapshot, HostPlatform);
        Interlocked.Increment(ref compiledIndexBuildCount);

        lock (gate)
        {
            if (rulesVersion == version)
                Volatile.Write(ref compiledIndex, built);
        }

        return built;
    }

    private KeybindingRule[] CopyRulesLocked()
    {
        if (rules.Count == 0)
            return [];

        var snapshot = new KeybindingRule[rules.Count];
        for (int i = 0; i < rules.Count; i++)
            snapshot[i] = rules[i].Rule;
        return snapshot;
    }

    private readonly record struct IndexedStrokeEntry(
        KeybindingRule Rule,
        KeybindingRule? SuppressingRemoval,
        bool IsInvalid,
        bool IsPlatformMismatch);

    private readonly record struct RankedEffectiveRule(
        KeybindingRule Rule,
        int PrecedenceRank);

    private sealed class CompiledKeybindingIndex(
        long version,
        FrozenDictionary<KeyStroke, IndexedStrokeEntry[]> byFirstStroke,
        FrozenDictionary<string, RankedEffectiveRule[]> effectiveByCommand,
        FrozenDictionary<KeyChordSequence, RankedEffectiveRule[]> activeBySequence)
    {
        public long Version { get; } = version;
        public FrozenDictionary<KeyStroke, IndexedStrokeEntry[]> ByFirstStroke { get; } = byFirstStroke;
        public FrozenDictionary<string, RankedEffectiveRule[]> EffectiveByCommand { get; } = effectiveByCommand;
        public FrozenDictionary<KeyChordSequence, RankedEffectiveRule[]> ActiveBySequence { get; } = activeBySequence;

        public static CompiledKeybindingIndex Build(
            long version,
            KeybindingRule[] snapshot,
            KeybindingPlatformKind hostPlatform)
        {
            if (snapshot.Length == 0)
            {
                return new CompiledKeybindingIndex(
                    version,
                    FrozenDictionary<KeyStroke, IndexedStrokeEntry[]>.Empty,
                    FrozenDictionary<string, RankedEffectiveRule[]>.Empty,
                    FrozenDictionary<KeyChordSequence, RankedEffectiveRule[]>.Empty);
            }

            // Precedence: Source descending (User > Extension > Builtin), then DeclarationOrder descending (later wins).
            Array.Sort(snapshot, static (a, b) =>
            {
                var srcCmp = b.Source.CompareTo(a.Source);
                if (srcCmp != 0)
                    return srcCmp;

                return b.DeclarationOrder.CompareTo(a.DeclarationOrder);
            });

            List<KeybindingRule>? activeRemovals = null;
            var byFirstStroke = new Dictionary<KeyStroke, List<IndexedStrokeEntry>>();
            var effectiveByCommand = new Dictionary<string, List<RankedEffectiveRule>>(StringComparer.Ordinal);
            var activeBySequence = new Dictionary<KeyChordSequence, List<RankedEffectiveRule>>();

            for (int rank = 0; rank < snapshot.Length; rank++)
            {
                var rule = snapshot[rank];
                if (!rule.IsValid)
                {
                    if (rule.Sequence is { } invalidSeq)
                    {
                        AddStrokeEntry(byFirstStroke, invalidSeq.First, new IndexedStrokeEntry(
                            rule, SuppressingRemoval: null, IsInvalid: true, IsPlatformMismatch: false));
                    }
                    continue;
                }

                if (!KeybindingPlatforms.Matches(rule.Platform, hostPlatform))
                {
                    if (rule.Sequence is { } mismatchSeq)
                    {
                        AddStrokeEntry(byFirstStroke, mismatchSeq.First, new IndexedStrokeEntry(
                            rule, SuppressingRemoval: null, IsInvalid: false, IsPlatformMismatch: true));
                    }
                    continue;
                }

                if (rule.IsRemoval)
                {
                    activeRemovals ??= [with(capacity: 4)];
                    activeRemovals.Add(rule);
                    continue;
                }

                if (rule.Sequence is not { } seq)
                    continue;

                KeybindingRule? suppressingRemoval = !rule.IsUnbind && activeRemovals is not null
                    ? FindSuppressingRemoval(rule, activeRemovals)
                    : null;

                AddStrokeEntry(byFirstStroke, seq.First, new IndexedStrokeEntry(
                    rule, suppressingRemoval, IsInvalid: false, IsPlatformMismatch: false));

                if (suppressingRemoval is null)
                {
                    var ranked = new RankedEffectiveRule(rule, rank);
                    if (!activeBySequence.TryGetValue(seq, out var seqBucket))
                    {
                        seqBucket = [with(capacity: 2)];
                        activeBySequence[seq] = seqBucket;
                    }
                    seqBucket.Add(ranked);

                    if (!rule.IsUnbind)
                    {
                        if (!effectiveByCommand.TryGetValue(rule.CommandId, out var cmdBucket))
                        {
                            cmdBucket = [with(capacity: 2)];
                            effectiveByCommand[rule.CommandId] = cmdBucket;
                        }
                        cmdBucket.Add(ranked);
                    }
                }
            }

            return new CompiledKeybindingIndex(
                version,
                byFirstStroke.Count > 0
                    ? byFirstStroke.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray())
                    : FrozenDictionary<KeyStroke, IndexedStrokeEntry[]>.Empty,
                effectiveByCommand.Count > 0
                    ? effectiveByCommand.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.Ordinal)
                    : FrozenDictionary<string, RankedEffectiveRule[]>.Empty,
                activeBySequence.Count > 0
                    ? activeBySequence.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray())
                    : FrozenDictionary<KeyChordSequence, RankedEffectiveRule[]>.Empty);
        }

        private static void AddStrokeEntry(
            Dictionary<KeyStroke, List<IndexedStrokeEntry>> map,
            KeyStroke firstStroke,
            in IndexedStrokeEntry entry)
        {
            if (!map.TryGetValue(firstStroke, out var list))
            {
                list = [with(capacity: 2)];
                map[firstStroke] = list;
            }
            list.Add(entry);
        }
    }

    private static KeybindingRule? FindSuppressingRemoval(KeybindingRule candidate, List<KeybindingRule> activeRemovals)
    {
        // Per Code OSS keybindingResolver.ts:92-118, '-command' removal rules only remove default/extension rules
        // and never delete user positive re-bindings.
        if (candidate.Source == KeybindingSource.User)
            return null;

        foreach (var removal in activeRemovals)
        {
            if (!string.Equals(removal.CommandId, candidate.CommandId, StringComparison.Ordinal))
                continue;

            // Removal rules only suppress lower-precedence rules.
            if (removal.Source < candidate.Source)
                continue;
            if (removal.Source == candidate.Source && removal.DeclarationOrder <= candidate.DeclarationOrder)
                continue;

            // Key sequence prefix matching (omitted sequence removes all sequences for that command;
            // 1-step removal matches 1-step or 2-step defaults sharing the same first stroke;
            // 2-step removal matches only the exact 2-step default).
            if (!SequencePrefixMatches(removal.Sequence, candidate.Sequence))
                continue;

            // When implication matching: defaultWhen => removalWhen (e.g., editorTextFocus && !editorReadonly
            // is removed by editorTextFocus, whereas editorTextFocus is NOT removed by editorTextFocus && !editorReadonly).
            if (!candidate.When.Implies(removal.When))
                continue;

            return removal;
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

    private bool TryClaimDispatchId(string? dispatchId)
    {
        if (string.IsNullOrWhiteSpace(dispatchId))
            return true;

        var normalized = dispatchId.Trim();
        lock (gate)
        {
            if (!dispatchIdSet.Add(normalized))
                return false;

            dispatchIdOrder.Enqueue(normalized);
            while (dispatchIdOrder.Count > MaxTrackedDispatchIds)
            {
                var evicted = dispatchIdOrder.Dequeue();
                dispatchIdSet.Remove(evicted);
            }
            return true;
        }
    }

    private void RevokeByToken(long token)
    {
        long newVersion = 0;
        bool changed = false;
        lock (gate)
        {
            int removed = rules.RemoveAll(entry => entry.Token == token);
            if (removed > 0)
            {
                Volatile.Write(ref compiledIndex, null);
                newVersion = Interlocked.Increment(ref rulesVersion);
                pendingChord = null;
                changed = true;
            }
        }

        if (changed)
            NotifyRulesChanged(newVersion);
    }

    private void NotifyRulesChanged(long version)
    {
        var handlers = RulesChanged;
        if (handlers is null)
            return;

        foreach (Action<long> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(version);
            }
            catch
            {
                // Subscriber exceptions must never roll back committed keybinding updates.
            }
        }
    }
}
