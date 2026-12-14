using System.Text.Json;
using AwA.Code.Core.Commands;
using AwAUI.Platform;
using AwAUI.UI;

namespace AwA.Code.Desktop.Commanding;

internal static class DesktopKeyMapper
{
    public static bool TryToKeyStroke(KeyEvent e, out KeyStroke stroke)
    {
        ArgumentNullException.ThrowIfNull(e);

        var key = Shortcuts.ShortcutKey(e.PhysicalKey, e.Key);
        if (!TryMapKeyCode(key, out var code))
        {
            stroke = default;
            return false;
        }

        var mods = KeybindingModifiers.None;
        if (e.Modifiers.HasFlag(KeyModifiers.Control))
            mods |= KeybindingModifiers.Ctrl;
        if (e.Modifiers.HasFlag(KeyModifiers.Shift))
            mods |= KeybindingModifiers.Shift;
        if (e.Modifiers.HasFlag(KeyModifiers.Alt))
            mods |= KeybindingModifiers.Alt;
        if (e.Modifiers.HasFlag(KeyModifiers.Meta))
            mods |= KeybindingModifiers.Meta;

        stroke = new KeyStroke(mods, code);
        return true;
    }

    public static bool IsContextMenuShortcut(KeyEvent e)
    {
        if (e.PhysicalKey == PhysicalKey.ContextMenu && e.Modifiers == KeyModifiers.None)
            return true;
        if (e.PhysicalKey == PhysicalKey.F10 && e.Modifiers == KeyModifiers.Shift)
            return true;
        return false;
    }

    public static bool IsImeOrDeadKey(KeyEvent e) =>
        string.Equals(e.Key, "Process", StringComparison.Ordinal) ||
        string.Equals(e.Key, "Dead", StringComparison.Ordinal);

    public static bool TryMapKeyCode(PhysicalKey physicalKey, out KeyCode code)
    {
        code = physicalKey switch
        {
            PhysicalKey.KeyA => KeyCode.A,
            PhysicalKey.KeyB => KeyCode.B,
            PhysicalKey.KeyC => KeyCode.C,
            PhysicalKey.KeyD => KeyCode.D,
            PhysicalKey.KeyE => KeyCode.E,
            PhysicalKey.KeyF => KeyCode.F,
            PhysicalKey.KeyG => KeyCode.G,
            PhysicalKey.KeyH => KeyCode.H,
            PhysicalKey.KeyI => KeyCode.I,
            PhysicalKey.KeyJ => KeyCode.J,
            PhysicalKey.KeyK => KeyCode.K,
            PhysicalKey.KeyL => KeyCode.L,
            PhysicalKey.KeyM => KeyCode.M,
            PhysicalKey.KeyN => KeyCode.N,
            PhysicalKey.KeyO => KeyCode.O,
            PhysicalKey.KeyP => KeyCode.P,
            PhysicalKey.KeyQ => KeyCode.Q,
            PhysicalKey.KeyR => KeyCode.R,
            PhysicalKey.KeyS => KeyCode.S,
            PhysicalKey.KeyT => KeyCode.T,
            PhysicalKey.KeyU => KeyCode.U,
            PhysicalKey.KeyV => KeyCode.V,
            PhysicalKey.KeyW => KeyCode.W,
            PhysicalKey.KeyX => KeyCode.X,
            PhysicalKey.KeyY => KeyCode.Y,
            PhysicalKey.KeyZ => KeyCode.Z,
            PhysicalKey.Digit0 => KeyCode.Digit0,
            PhysicalKey.Digit1 => KeyCode.Digit1,
            PhysicalKey.Digit2 => KeyCode.Digit2,
            PhysicalKey.Digit3 => KeyCode.Digit3,
            PhysicalKey.Digit4 => KeyCode.Digit4,
            PhysicalKey.Digit5 => KeyCode.Digit5,
            PhysicalKey.Digit6 => KeyCode.Digit6,
            PhysicalKey.Digit7 => KeyCode.Digit7,
            PhysicalKey.Digit8 => KeyCode.Digit8,
            PhysicalKey.Digit9 => KeyCode.Digit9,
            PhysicalKey.F1 => KeyCode.F1,
            PhysicalKey.F2 => KeyCode.F2,
            PhysicalKey.F3 => KeyCode.F3,
            PhysicalKey.F4 => KeyCode.F4,
            PhysicalKey.F5 => KeyCode.F5,
            PhysicalKey.F6 => KeyCode.F6,
            PhysicalKey.F7 => KeyCode.F7,
            PhysicalKey.F8 => KeyCode.F8,
            PhysicalKey.F9 => KeyCode.F9,
            PhysicalKey.F10 => KeyCode.F10,
            PhysicalKey.F11 => KeyCode.F11,
            PhysicalKey.F12 => KeyCode.F12,
            PhysicalKey.Escape => KeyCode.Escape,
            PhysicalKey.Enter => KeyCode.Enter,
            PhysicalKey.Tab => KeyCode.Tab,
            PhysicalKey.Space => KeyCode.Space,
            PhysicalKey.Backspace => KeyCode.Backspace,
            PhysicalKey.Delete => KeyCode.Delete,
            PhysicalKey.Insert => KeyCode.Insert,
            PhysicalKey.Home => KeyCode.Home,
            PhysicalKey.End => KeyCode.End,
            PhysicalKey.PageUp => KeyCode.PageUp,
            PhysicalKey.PageDown => KeyCode.PageDown,
            PhysicalKey.ArrowUp => KeyCode.ArrowUp,
            PhysicalKey.ArrowDown => KeyCode.ArrowDown,
            PhysicalKey.ArrowLeft => KeyCode.ArrowLeft,
            PhysicalKey.ArrowRight => KeyCode.ArrowRight,
            PhysicalKey.Minus => KeyCode.Minus,
            PhysicalKey.Equal => KeyCode.Equal,
            PhysicalKey.BracketLeft => KeyCode.BracketLeft,
            PhysicalKey.BracketRight => KeyCode.BracketRight,
            PhysicalKey.Backslash => KeyCode.Backslash,
            PhysicalKey.Semicolon => KeyCode.Semicolon,
            PhysicalKey.Quote => KeyCode.Quote,
            PhysicalKey.Backquote => KeyCode.Backquote,
            PhysicalKey.Comma => KeyCode.Comma,
            PhysicalKey.Period => KeyCode.Period,
            PhysicalKey.Slash => KeyCode.Slash,
            PhysicalKey.Numpad0 => KeyCode.Numpad0,
            PhysicalKey.Numpad1 => KeyCode.Numpad1,
            PhysicalKey.Numpad2 => KeyCode.Numpad2,
            PhysicalKey.Numpad3 => KeyCode.Numpad3,
            PhysicalKey.Numpad4 => KeyCode.Numpad4,
            PhysicalKey.Numpad5 => KeyCode.Numpad5,
            PhysicalKey.Numpad6 => KeyCode.Numpad6,
            PhysicalKey.Numpad7 => KeyCode.Numpad7,
            PhysicalKey.Numpad8 => KeyCode.Numpad8,
            PhysicalKey.Numpad9 => KeyCode.Numpad9,
            PhysicalKey.NumpadAdd => KeyCode.NumpadAdd,
            PhysicalKey.NumpadSubtract => KeyCode.NumpadSubtract,
            PhysicalKey.NumpadMultiply => KeyCode.NumpadMultiply,
            PhysicalKey.NumpadDivide => KeyCode.NumpadDivide,
            PhysicalKey.NumpadDecimal => KeyCode.NumpadDecimal,
            PhysicalKey.NumpadEnter => KeyCode.NumpadEnter,
            _ => KeyCode.Unknown,
        };

        return code != KeyCode.Unknown;
    }

    public static IReadOnlyList<object?>? ParseArgumentsJson(string? argsJson)
        => UserKeybindingsParser.ParseArgumentsJson(argsJson);
}
