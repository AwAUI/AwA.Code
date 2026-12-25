using System.Collections.Concurrent;
using System.Text;
using AwA.Arc.Terminal;
using AwA.Arc.Tests;
using AwA.Code.Core.Terminal;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Issue76TerminalInputTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<string> tempDirs = [];

    private string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static KeyEvent CaptureRealKeyEvent(
        RawKeyEventType type,
        PhysicalKey pk,
        KeyModifiers mods,
        string? logicalKey,
        string? text = null)
    {
        KeyEvent? captured = null;
        void Capture(KeyEvent e)
        {
            captured = e;
            e.PreventDefault();
            e.StopPropagation();
        }

        using var host = new ArcTestHost(200, 100);
        host.Mount(new Div
        {
            TabIndex = 0,
            OnKeyDownCapture = Capture,
            OnKeyUpCapture = Capture,
        });
        host.Root.RootElement.Children[0].Focus();
        var raw = new RawKeyEvent(type, pk, mods, false, 0, TimeSpan.Zero, logicalKey);
        host.Root.Input.DispatchKey(raw, text);
        Assert.NotNull(captured);
        return captured!;
    }

    [Fact]
    public void BareModifierKeys_AreClassifiedAndDroppedByGuardAndBridge_NeverEmitAtSign()
    {
        var modifierEvents = new KeyEvent[]
        {
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ShiftLeft, KeyModifiers.Shift, "Shift"),
            CaptureRealKeyEvent(RawKeyEventType.Up, PhysicalKey.ShiftLeft, KeyModifiers.None, "Shift"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ShiftRight, KeyModifiers.Shift, "Shift"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ControlLeft, KeyModifiers.Control, "Control"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ControlRight, KeyModifiers.Control, "Control"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.AltLeft, KeyModifiers.Alt, "Alt"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.AltRight, KeyModifiers.AltGraph, "AltGraph"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.MetaLeft, KeyModifiers.Meta, "Meta"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.MetaRight, KeyModifiers.Meta, "Meta"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.CapsLock, KeyModifiers.None, "CapsLock"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.NumLock, KeyModifiers.None, "NumLock"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ScrollLock, KeyModifiers.None, "ScrollLock"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Unknown, KeyModifiers.None, "ShiftLeft"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Unknown, KeyModifiers.None, "ShiftRight"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Unknown, KeyModifiers.None, "Process"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Unknown, KeyModifiers.None, "Dead"),
        };

        foreach (var ev in modifierEvents)
            Assert.True(TerminalPanel.IsBareModifierKey(ev), $"Expected bare modifier key: {ev.PhysicalKey}/{ev.Key}");

        // Non-modifier keys and shifted printable/navigation keys must NOT be classified as bare modifiers.
        var nonModifierEvents = new KeyEvent[]
        {
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyA, KeyModifiers.None, "a"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Digit2, KeyModifiers.Shift, "@"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Quote, KeyModifiers.Shift, "\""),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Tab, KeyModifiers.Shift, "Tab"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Enter, KeyModifiers.Shift, "Enter"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyC, KeyModifiers.Control, "c"),
            CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ArrowUp, KeyModifiers.None, "ArrowUp"),
        };

        foreach (var ev in nonModifierEvents)
            Assert.False(TerminalPanel.IsBareModifierKey(ev), $"Did not expect bare modifier key: {ev.PhysicalKey}/{ev.Key}");

        // Win32 Input Mode CSI sequences for bare modifiers (especially VK_LSHIFT=160 and VK_RSHIFT=161) must be dropped.
        var guard = new TerminalPanel.TerminalInputGuard();
        string[] modifierWin32Sequences =
        [
            "\x1b[160;42;0;1;16;1_", // VK_LSHIFT down (caused '@' in PowerShell/PSReadLine)
            "\x1b[160;42;0;0;0;1_",  // VK_LSHIFT up
            "\x1b[161;54;0;1;16;1_", // VK_RSHIFT down
            "\x1b[16;42;0;1;16;1_",  // VK_SHIFT down
            "\x1b[162;29;0;1;8;1_",  // VK_LCONTROL down
            "\x1b[163;29;0;1;8;1_",  // VK_RCONTROL down
            "\x1b[164;56;0;1;2;1_",  // VK_LMENU down
            "\x1b[165;56;0;1;2;1_",  // VK_RMENU down
            "\x1b[20;58;0;1;0;1_",   // VK_CAPITAL down
            "\x1b[91;91;0;1;0;1_",   // VK_LWIN down
            "\x1b[144;69;0;1;0;1_",  // VK_NUMLOCK down
            "\x1b[145;70;0;1;0;1_",  // VK_SCROLL down
        ];

        foreach (var seq in modifierWin32Sequences)
        {
            var bytes = Encoding.ASCII.GetBytes(seq);
            Assert.False(guard.FilterTerminalViewData(bytes, nowTicksMs: 1000), $"Expected guard to drop {seq}");
            Assert.False(guard.AcceptDirectKeyData(bytes, isComposing: false, nowTicksMs: 1000), $"Expected direct guard to drop {seq}");
        }

        // Non-modifier Win32 CSI sequences (ArrowUp, Enter, Shift+Tab, Ctrl+C) must pass through.
        string[] allowedWin32Sequences =
        [
            "\x1b[38;72;0;1;0;1_",   // ArrowUp
            "\x1b[13;28;13;1;0;1_",  // Enter
            "\x1b[9;15;9;1;16;1_",   // Shift+Tab
            "\x1b[67;46;3;1;8;1_",   // Ctrl+C
        ];

        foreach (var seq in allowedWin32Sequences)
            Assert.True(guard.FilterTerminalViewData(Encoding.ASCII.GetBytes(seq), nowTicksMs: 2000), $"Expected guard to allow {seq}");
    }

    [Fact]
    public void TerminalInputGuard_DeduplicatesWin32CsiAndWmCharInBothOrderings_IncludingOver60Ms_WhilePreservingRepeatsAndCjk()
    {
        var guard = new TerminalPanel.TerminalInputGuard();
        var emitted = new List<string>();

        void FeedOnData(string payload, long tick)
        {
            var bytes = Utf8NoBom.GetBytes(payload);
            if (guard.FilterTerminalViewData(bytes, tick))
                emitted.Add(payload);
        }

        // 1. Standard Windows ordering: Win32 CSI KeyDown first, then WM_CHAR Commit (including >60ms jitter).
        FeedOnData("\x1b[65;30;97;1;0;1_", 1000); // 'a' KeyDown
        FeedOnData("a", 1002);                     // 'a' WM_CHAR -> suppressed
        FeedOnData("\x1b[65;30;97;0;0;1_", 1010); // 'a' KeyUp

        FeedOnData("\x1b[49;2;49;1;0;1_", 1100);  // '1' KeyDown
        FeedOnData("1", 1185);                     // '1' WM_CHAR 85ms later (>60ms) -> still suppressed!

        FeedOnData("\x1b[222;40;34;1;16;1_", 1300); // '"' (Shift+') KeyDown
        FeedOnData("\"", 1305);                      // '"' WM_CHAR -> suppressed

        FeedOnData("\x1b[49;2;33;1;16;1_", 1400);  // '!' (Shift+1) KeyDown
        FeedOnData("!", 1404);                      // '!' WM_CHAR -> suppressed

        FeedOnData("\x1b[50;3;64;1;16;1_", 1500);  // '@' (Shift+2) KeyDown
        FeedOnData("@", 1504);                      // '@' WM_CHAR -> suppressed

        Assert.Equal(
            [
                "\x1b[65;30;97;1;0;1_",
                "\x1b[65;30;97;0;0;1_",
                "\x1b[49;2;49;1;0;1_",
                "\x1b[222;40;34;1;16;1_",
                "\x1b[49;2;33;1;16;1_",
                "\x1b[50;3;64;1;16;1_",
            ],
            emitted);

        // 2. Reversed ordering: WM_CHAR Commit arrives BEFORE Win32 CSI KeyDown.
        emitted.Clear();
        FeedOnData("b", 2000);                     // Commit arrives first -> emitted
        FeedOnData("\x1b[66;48;98;1;0;1_", 2003); // Delayed KeyDown -> suppressed!
        FeedOnData("\"", 2100);                    // '"' Commit arrives first -> emitted
        FeedOnData("\x1b[222;40;34;1;16;1_", 2170); // Delayed KeyDown 70ms later -> suppressed!
        Assert.Equal(["b", "\""], emitted);

        // 3. Rapid intentional repeated presses ("aa") in BOTH Commit-only mode and dual-event mode.
        emitted.Clear();
        FeedOnData("a", 3000);
        FeedOnData("a", 3012);
        Assert.Equal(["a", "a"], emitted);

        emitted.Clear();
        FeedOnData("\x1b[65;30;97;1;0;1_", 3300);
        FeedOnData("a", 3302);
        FeedOnData("\x1b[65;30;97;1;0;1_", 3315);
        FeedOnData("a", 3317);
        Assert.Equal(["\x1b[65;30;97;1;0;1_", "\x1b[65;30;97;1;0;1_"], emitted);

        // 4. Full-width characters and CJK commits must never be dropped or doubled.
        emitted.Clear();
        FeedOnData("ａ", 4000);
        FeedOnData("ａ", 4010);
        FeedOnData("ｂ", 4020);
        FeedOnData("你好", 4050);
        Assert.Equal(["ａ", "ａ", "ｂ", "你好"], emitted);
    }

    [Fact]
    public void TerminalSurfaceImeBridge_HandlesBothOrderings_ShiftedSymbols_Win32Csi_AndRapidRepeats()
    {
        var emitted = new List<string>();
        var bridge = new TerminalPanel.TerminalSurfaceImeBridge(
            terminalId: "term-issue76-bridge",
            enqueueRawInput: bytes => emitted.Add(Utf8NoBom.GetString(bytes)),
            onPreeditChanged: (_, _) => { });

        void SendDirect(string payload, long tick)
        {
            var bytes = Utf8NoBom.GetBytes(payload);
            if (bridge.AcceptDirectTerminalData(bytes, tick))
                emitted.Add(payload);
        }

        // Bare Shift Win32 CSI dropped completely.
        SendDirect("\x1b[160;42;0;1;16;1_", 1000);
        Assert.Empty(emitted);

        // Normal ordering: Win32 CSI KeyDown -> WM_CHAR Commit (shifted '"' at +95ms > 60ms).
        SendDirect("\x1b[222;40;34;1;16;1_", 1100);
        bridge.CommitAtTick("\"", 1195);
        Assert.Equal(["\x1b[222;40;34;1;16;1_"], emitted);

        // Reversed ordering: Commit arrives BEFORE plain OnData (e.g. '!' and '@').
        emitted.Clear();
        bridge.CommitAtTick("!", 2000);
        SendDirect("!", 2005);
        bridge.ReplaceRangeAtTick(new TextInputRange(0, 0), "@", 2100);
        SendDirect("\x1b[50;3;64;1;16;1_", 2140);
        Assert.Equal(["!", "@"], emitted);

        // Rapid intentional repeated key presses ("aa") via Commit-only and via dual OnData+Commit.
        emitted.Clear();
        bridge.CommitAtTick("a", 3000);
        bridge.CommitAtTick("a", 3010);
        Assert.Equal(["a", "a"], emitted);

        emitted.Clear();
        SendDirect("a", 3100);
        bridge.CommitAtTick("a", 3102);
        SendDirect("a", 3115);
        bridge.CommitAtTick("a", 3117);
        Assert.Equal(["a", "a"], emitted);

        // CJK IME composition -> commit + full-width input.
        emitted.Clear();
        bridge.SetComposition("nihao", new TextInputRange(5, 5));
        bridge.CommitAtTick("你好", 4000);
        bridge.CommitAtTick("ａ", 4020);
        bridge.CommitAtTick("ｂ", 4030);
        Assert.Equal(["你好", "ａ", "ｂ"], emitted);
    }

    [Fact]
    public void PlainPrintableKeyClassification_CoversNonEmptyText_AndCodeStyleKeyNames()
    {
        // Plain letters, digits, shifted symbols, space.
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyA, KeyModifiers.None, "a")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Digit1, KeyModifiers.None, "1")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Quote, KeyModifiers.Shift, "\"")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Digit2, KeyModifiers.Shift, "@")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Space, KeyModifiers.None, " ")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Space, KeyModifiers.None, "Space")));

        // Non-empty e.Text on KeyDown and multi-char code-style e.Key names ("Digit1", "KeyA", "Quote", "Semicolon").
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyA, KeyModifiers.None, "a", text: "a")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Digit1, KeyModifiers.None, "Digit1", text: "1")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Digit1, KeyModifiers.None, "Digit1")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyA, KeyModifiers.None, "KeyA")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Quote, KeyModifiers.Shift, "Quote")));
        Assert.True(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Semicolon, KeyModifiers.None, "Semicolon")));

        // Control/Alt/Meta combos, navigation, function keys, Enter/Tab/Backspace/Escape, and bare modifiers are NOT plain printable.
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyC, KeyModifiers.Control, "c")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyB, KeyModifiers.Alt, "b")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyV, KeyModifiers.Meta, "v")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Enter, KeyModifiers.None, "Enter")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Tab, KeyModifiers.Shift, "Tab")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Backspace, KeyModifiers.None, "Backspace")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, "Escape")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ArrowLeft, KeyModifiers.None, "ArrowLeft")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.F5, KeyModifiers.None, "F5")));
        Assert.False(TerminalPanel.IsPlainPrintableKeyEvent(CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ShiftLeft, KeyModifiers.Shift, "Shift")));
    }

    [Fact]
    public Task MountedTerminalPanel_Windows11Win32InputMode_NoShiftAtSign_NoDoubleEcho_CjkAndRepeatsWork() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateTempDir("awacode-issue76-prof-");
            var wsDir = CreateTempDir("awacode-issue76-ws-");
            File.WriteAllText(Path.Combine(wsDir, "Program.cs"), "class Program {}\n");

            FakeWin32TerminalSession? fakeSession = null;
            using var host = new ArcTestHost(1360, 814);
            var textInputMethod = new FakeWin32TextInputMethod();
            host.Root.Input.TextInputMethod = textInputMethod;

            var shell = new Workbench(new WorkbenchOptions
            {
                ProfileDirectory = profileDir,
                InitialPath = wsDir,
                IsWorkspaceTrusted = true,
                DisableExtensionHost = true,
                DisableConfigurationWatching = true,
            });
            shell.ConfigureTerminalSessionFactory(opts =>
            {
                fakeSession = new FakeWin32TerminalSession(opts);
                return fakeSession;
            });

            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            shell.OpenTerminalPanel();
            await ui.DrainUiAsync(host, shell);

            var terminalId = await shell.CreateTerminalSessionAsync(new TerminalSessionOptions
            {
                ShellPath = "powershell.exe",
                Title = "pwsh",
            });
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(fakeSession);
            var surface = Assert.Single(host.FindAllBySlot("arc-terminal-surface"));
            surface.Focus();
            await ui.DrainUiAsync(host, shell);

            // Simulate Windows 11 ConPTY enabling Win32 Input Mode (?9001h) at startup.
            fakeSession!.EmitOutput("\x1b[?9001hPS C:\\Users\\test\\Desktop> ");
            await ui.DrainUiAsync(host, shell);

            var activeInstance = shell.GetActiveTerminalInstance();
            Assert.NotNull(activeInstance);
            Assert.True(activeInstance!.Backend.InputModes.Win32InputMode, "Expected ?9001h to enable Win32InputMode.");
            Assert.NotNull(textInputMethod.Client);

            void DispatchKey(RawKeyEventType type, PhysicalKey pk, KeyModifiers mods, string? logicalKey, string? text = null)
            {
                var raw = new RawKeyEvent(type, pk, mods, false, 0, TimeSpan.Zero, logicalKey);
                host.Root.Input.DispatchKey(raw, text);
            }

            void SimulateWin32PrintablePress(PhysicalKey pk, KeyModifiers mods, string logicalKey, string wmChar, string? keyDownText = null)
            {
                DispatchKey(RawKeyEventType.Down, pk, mods, logicalKey, keyDownText);
                textInputMethod.Client!.Commit(wmChar);
                DispatchKey(RawKeyEventType.Up, pk, mods, logicalKey, keyDownText);
            }

            // 1. Bare Shift press & release (e.g. toggling IME or holding Shift before symbols) -> MUST emit zero bytes (no '@').
            DispatchKey(RawKeyEventType.Down, PhysicalKey.ShiftLeft, KeyModifiers.Shift, "Shift");
            DispatchKey(RawKeyEventType.Up, PhysicalKey.ShiftLeft, KeyModifiers.None, "Shift");
            DispatchKey(RawKeyEventType.Down, PhysicalKey.ShiftRight, KeyModifiers.Shift, "Shift");
            DispatchKey(RawKeyEventType.Up, PhysicalKey.ShiftRight, KeyModifiers.None, "Shift");
            DispatchKey(RawKeyEventType.Down, PhysicalKey.ControlLeft, KeyModifiers.Control, "Control");
            DispatchKey(RawKeyEventType.Up, PhysicalKey.ControlLeft, KeyModifiers.None, "Control");
            DispatchKey(RawKeyEventType.Down, PhysicalKey.AltLeft, KeyModifiers.Alt, "Alt");
            DispatchKey(RawKeyEventType.Up, PhysicalKey.AltLeft, KeyModifiers.None, "Alt");
            DispatchKey(RawKeyEventType.Down, PhysicalKey.CapsLock, KeyModifiers.None, "CapsLock");
            DispatchKey(RawKeyEventType.Up, PhysicalKey.CapsLock, KeyModifiers.None, "CapsLock");

            await Task.Delay(30);
            Assert.Empty(fakeSession.DrainWrittenStrings());

            // 2. Half-width letters, digits, shifted symbols ('"', '!', '@'), non-empty KeyDown text, and code-style key names.
            SimulateWin32PrintablePress(PhysicalKey.KeyA, KeyModifiers.None, "a", "a");
            SimulateWin32PrintablePress(PhysicalKey.KeyB, KeyModifiers.None, "b", "b", keyDownText: "b");
            SimulateWin32PrintablePress(PhysicalKey.Digit1, KeyModifiers.None, "Digit1", "1");
            SimulateWin32PrintablePress(PhysicalKey.Digit2, KeyModifiers.None, "2", "2");

            // Hold Shift -> type '"', '!', '@' -> release Shift (exact Windows 11 sequence from Issue #76 screenshot).
            DispatchKey(RawKeyEventType.Down, PhysicalKey.ShiftLeft, KeyModifiers.Shift, "Shift");
            SimulateWin32PrintablePress(PhysicalKey.Quote, KeyModifiers.Shift, "\"", "\"");
            SimulateWin32PrintablePress(PhysicalKey.Digit1, KeyModifiers.Shift, "!", "!");
            SimulateWin32PrintablePress(PhysicalKey.Digit2, KeyModifiers.Shift, "@", "@");
            DispatchKey(RawKeyEventType.Up, PhysicalKey.ShiftLeft, KeyModifiers.None, "Shift");

            // Rapid intentional repeated key press ("aa").
            SimulateWin32PrintablePress(PhysicalKey.KeyA, KeyModifiers.None, "a", "a");
            SimulateWin32PrintablePress(PhysicalKey.KeyA, KeyModifiers.None, "a", "a");

            // Full-width input (VK_PROCESSKEY ignored by Win32Window -> direct IME commit).
            textInputMethod.Client!.Commit("ａ");
            textInputMethod.Client!.Commit("ｂ");

            // CJK IME composition -> commit (raw KeyDown while composing must be suppressed).
            textInputMethod.Client!.SetComposition("nihao", new TextInputRange(5, 5));
            DispatchKey(RawKeyEventType.Down, PhysicalKey.Enter, KeyModifiers.None, "Enter");
            textInputMethod.Client!.Commit("你好");

            // Final bare Shift tap (switching IME mode after full-width/CJK) -> still zero bytes!
            DispatchKey(RawKeyEventType.Down, PhysicalKey.ShiftLeft, KeyModifiers.Shift, "Shift");
            DispatchKey(RawKeyEventType.Up, PhysicalKey.ShiftLeft, KeyModifiers.None, "Shift");

            var written = await fakeSession.WaitForConcatenatedTextAsync("ab12\"!@aaａｂ你好", TimeSpan.FromSeconds(3));
            Assert.Equal("ab12\"!@aaａｂ你好", written);

            // 3. Special & control keys (Enter, Shift+Tab, Ctrl+C) still encode via Win32 Input Mode!
            fakeSession.DrainWrittenStrings();
            DispatchKey(RawKeyEventType.Down, PhysicalKey.Enter, KeyModifiers.None, "Enter");
            DispatchKey(RawKeyEventType.Down, PhysicalKey.Tab, KeyModifiers.Shift, "Tab");
            DispatchKey(RawKeyEventType.Down, PhysicalKey.KeyC, KeyModifiers.Control, "c");

            var controlOutput = await fakeSession.WaitForSubstringAsync("\x1b[67;", TimeSpan.FromSeconds(3));
            Assert.Contains("\x1b[13;28;13;1;0;1_", controlOutput, StringComparison.Ordinal);
            Assert.Contains("\x1b[9;15;9;1;16;1_", controlOutput, StringComparison.Ordinal);
            Assert.Contains("\x1b[67;46;3;1;8;1_", controlOutput, StringComparison.Ordinal);

            // Verify Viewport EncodeKeyForViewport fallback also ignores bare modifiers.
            var shiftEvent = CaptureRealKeyEvent(RawKeyEventType.Down, PhysicalKey.ShiftLeft, KeyModifiers.Shift, "Shift");
            Assert.Empty(activeInstance.EncodeKeyForViewport(shiftEvent));

            await shell.BeginTeardownAsync();
            Assert.Equal(terminalId, activeInstance.TerminalId);
        });

    private sealed class FakeWin32TextInputMethod : TextInputMethod
    {
        protected override void OnClientChanged(ITextInputClient? previous, ITextInputClient? current)
        {
        }
    }

    private sealed class FakeWin32TerminalSession(TerminalSessionOptions options) : ITerminalSession
    {
        private readonly Lock gate = new();
        private readonly ConcurrentQueue<string> writtenChunks = new();
        private readonly StringBuilder cumulativeWritten = new();
        private TerminalSessionState state = TerminalSessionState.Created;
        private int? exitCode;

        public string TerminalId { get; } = options.TerminalId ?? $"fake-win32-{Guid.NewGuid():N}";
        public string Title { get; } = options.Title ?? "pwsh";
        public string WorkingDirectory { get; } = options.WorkingDirectory ?? Environment.CurrentDirectory;
        public bool IsPty => true;
        public int? ProcessId => 42424;
        public int Columns { get; private set; } = options.InitialColumns;
        public int Rows { get; private set; } = options.InitialRows;

        public TerminalSessionState State
        {
            get { lock (gate) return state; }
        }

        public int? ExitCode
        {
            get { lock (gate) return exitCode; }
        }

        public event Action<ReadOnlyMemory<byte>>? OutputReceived;
        public event Action<int>? Exited;

        public Task StartAsync(CancellationToken ct = default)
        {
            lock (gate) state = TerminalSessionState.Running;
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct = default)
        {
            var text = Utf8NoBom.GetString(utf8Bytes.Span);
            writtenChunks.Enqueue(text);
            lock (gate) cumulativeWritten.Append(text);
            return ValueTask.CompletedTask;
        }

        public void Resize(int columns, int rows)
        {
            Columns = columns;
            Rows = rows;
        }

        public void EmitOutput(string text) => OutputReceived?.Invoke(Utf8NoBom.GetBytes(text));

        public List<string> DrainWrittenStrings()
        {
            var items = new List<string>();
            while (writtenChunks.TryDequeue(out var chunk))
                items.Add(chunk);
            lock (gate) cumulativeWritten.Clear();
            return items;
        }

        public async Task<string> WaitForConcatenatedTextAsync(string expected, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                string snapshot;
                lock (gate) snapshot = cumulativeWritten.ToString();
                if (snapshot.Length >= expected.Length)
                    return snapshot;
                await Task.Delay(10);
            }

            lock (gate) return cumulativeWritten.ToString();
        }

        public async Task<string> WaitForSubstringAsync(string substring, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                string snapshot;
                lock (gate) snapshot = cumulativeWritten.ToString();
                if (snapshot.Contains(substring, StringComparison.Ordinal))
                    return snapshot;
                await Task.Delay(10);
            }

            lock (gate) return cumulativeWritten.ToString();
        }

        public Task KillAsync(CancellationToken ct = default)
        {
            bool notify = false;
            lock (gate)
            {
                if (state == TerminalSessionState.Running)
                {
                    state = TerminalSessionState.Exited;
                    exitCode = 0;
                    notify = true;
                }
            }
            if (notify) Exited?.Invoke(0);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (gate) state = TerminalSessionState.Disposed;
            return ValueTask.CompletedTask;
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiHarness, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var queue = new BlockingCollection<Action>();
            var dispatcher = new SingleThreadQueueDispatcher(Thread.CurrentThread.ManagedThreadId, queue);
            var prevSyncCtx = SynchronizationContext.Current;
            var prevDefault = Reactive.DefaultDispatcher;
            var prevThread = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(new QueueSynchronizationContext(queue));
            Reactive.DefaultDispatcher = dispatcher;
            Reactive.CurrentThreadDispatcher = dispatcher;
            var harness = new UiHarness(queue);
            try
            {
                var task = body(harness);
                while (!task.IsCompleted)
                {
                    if (queue.TryTake(out var work, millisecondsTimeout: 10))
                        work();
                }
                while (queue.TryTake(out var leftover))
                    leftover();
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Reactive.CurrentThreadDispatcher = prevThread;
                Reactive.DefaultDispatcher = prevDefault;
            }
        })
        {
            IsBackground = true,
            Name = "AwACode-Issue76-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try { queue.Add(() => d(state)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    private sealed class SingleThreadQueueDispatcher(int uiThreadId, BlockingCollection<Action> queue) : IDispatcher
    {
        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;
        public void Post(Action action)
        {
            try { queue.Add(action); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    private sealed class UiHarness(BlockingCollection<Action> queue)
    {
        public void DrainQueue()
        {
            while (queue.TryTake(out var work))
                work();
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            for (int i = 0; i < 4; i++)
            {
                DrainQueue();
                host.Frame();
                await Task.Yield();
            }
            DrainQueue();
            host.Frame();
        }
    }
}
