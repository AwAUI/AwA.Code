using System.Text.Json;
using AwA.Code.Core.Commands;

namespace AwA.Code.Tests;

public sealed class UserKeybindingOverrideTests
{
    [Fact]
    public void Parser_SupportsJsoncCommentsTrailingCommasBomPlatformOverridesAndOrder()
    {
        const string jsonc = "\uFEFF" + """
            // User keybindings with comments and trailing commas
            [
              /* Platform override entry */
              {
                "key": "ctrl+alt+s",
                "mac": "cmd+alt+s",
                "win": "ctrl+alt+s",
                "linux": "ctrl+alt+s",
                "command": "workbench.action.files.save",
                "when": "editorTextFocus && !editorReadonly",
              },
              // Mac-only rule should not fail parsing on Windows/Linux
              {
                "mac": "cmd+k cmd+m",
                "command": "custom.macOnly",
                "when": "editorTextFocus",
              },
              // Later declaration on same key+when overrides earlier and emits conflict warning
              {
                "key": "ctrl+alt+s",
                "mac": "cmd+alt+s",
                "command": "custom.saveSecond",
                "when": "editorTextFocus && !editorReadonly",
              },
            ]
            """;

        var owner = CommandOwner.User(UserKeybindingsConstants.OwnerId, 1);

        // macOS
        var macParsed = UserKeybindingsParser.Parse(jsonc, owner, KeybindingPlatformKind.MacOS);
        Assert.True(macParsed.Succeeded);
        Assert.Equal(3, macParsed.ValidRuleCount);
        Assert.Equal(0, macParsed.InvalidEntryCount);
        Assert.Equal(new KeyStroke(KeybindingModifiers.Meta | KeybindingModifiers.Alt, KeyCode.S), macParsed.Rules[0].Sequence!.Value.First);
        Assert.True(macParsed.Rules[1].Sequence!.Value.IsChord);
        Assert.Contains(macParsed.Diagnostics, d => d.Code == CommandDiagnosticCode.KeybindingConflict);

        // Windows: mac-only entry is valid with MacOS platform and does NOT match Windows
        var winParsed = UserKeybindingsParser.Parse(jsonc, owner, KeybindingPlatformKind.Windows);
        Assert.True(winParsed.Succeeded);
        Assert.Equal(3, winParsed.ValidRuleCount);
        Assert.Equal(KeybindingPlatformKind.MacOS, winParsed.Rules[1].Platform);
        Assert.Equal(new KeyStroke(KeybindingModifiers.Ctrl | KeybindingModifiers.Alt, KeyCode.S), winParsed.Rules[0].Sequence!.Value.First);

        // Later declaration in array wins when applied via manager
        using var kb = new KeybindingPlatform(KeybindingPlatformKind.MacOS);
        var manager = new UserKeybindingsManager(kb);
        var apply = manager.ApplyJsonc(jsonc);
        Assert.True(apply.Applied);
        Assert.Equal(3, apply.ActiveRuleCount);

        using var ctx = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        ctx.Set(ContextKeyNames.EditorTextFocus, true);
        ctx.Set(ContextKeyNames.EditorReadonly, false);

        var res = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Meta | KeybindingModifiers.Alt, KeyCode.S),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);

        Assert.Equal(KeybindingResolutionStatus.Matched, res.Status);
        Assert.Equal("custom.saveSecond", res.MatchedRule!.CommandId);
    }

    [Fact]
    public async Task ArgsSemantics_FollowCodeOssSingleArgumentContract_ArrayEmptyArrayNullAndOmitted()
    {
        const string jsonc = """
            [
              { "key": "f2", "command": "test.capture" },
              { "key": "f3", "command": "test.capture", "args": [1, 2] },
              { "key": "f4", "command": "test.capture", "args": [] },
              { "key": "f5", "command": "test.capture", "args": null },
              { "key": "f6", "command": "test.capture", "args": { "direction": "reverse", "unique": true } },
              { "key": "f7", "command": "test.capture", "args": "single-string" }
            ]
            """;

        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var ctx = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        using var commands = new WindowCommandPlatform(lifetime, ctx);
        using var kb = new KeybindingPlatform(KeybindingPlatformKind.Windows);
        var manager = new UserKeybindingsManager(kb);

        var receivedArgs = new List<IReadOnlyList<object?>?>();
        commands.Register(
            new CommandDescriptor { Id = "test.capture", Owner = CommandOwner.Builtin(), Title = "Capture Args" },
            execCtx =>
            {
                receivedArgs.Add(execCtx.Invocation.Arguments);
                return ValueTask.FromResult<object?>(execCtx.Invocation.Arguments?.Count ?? 0);
            });

        var apply = manager.ApplyJsonc(jsonc);
        Assert.True(apply.Applied);
        Assert.Equal(6, apply.ActiveRuleCount);

        async Task DispatchKey(KeyCode keyCode)
        {
            var dispatch = await kb.ResolveAndDispatchAsync(
                new KeyInputEvent
                {
                    Stroke = new KeyStroke(KeybindingModifiers.None, keyCode),
                    InputDomain = KeybindingInputDomain.Editor,
                    WindowId = "win-1",
                    FocusEpoch = 1,
                },
                ctx,
                commands,
                workspaceEpoch: 1);
            Assert.Equal(KeybindingResolutionStatus.Matched, dispatch.Resolution.Status);
            Assert.Equal(CommandResultStatus.Completed, dispatch.ExecutionResult!.Status);
        }

        await DispatchKey(KeyCode.F2); // omitted args -> 0 arguments
        await DispatchKey(KeyCode.F3); // [1, 2] -> 1 argument (whole array, NOT spread!)
        await DispatchKey(KeyCode.F4); // [] -> 1 argument (empty array, NOT 0 arguments!)
        await DispatchKey(KeyCode.F5); // null -> 1 argument (explicit JsonValueKind.Null)
        await DispatchKey(KeyCode.F6); // object -> 1 argument
        await DispatchKey(KeyCode.F7); // string -> 1 argument

        Assert.Equal(6, receivedArgs.Count);

        // F2: omitted args -> null (0 args)
        Assert.Null(receivedArgs[0]);

        // F3: [1, 2] -> single JsonElement array of length 2
        var f3Args = Assert.Single(receivedArgs[1]!);
        var f3Elem = Assert.IsType<JsonElement>(f3Args);
        Assert.Equal(JsonValueKind.Array, f3Elem.ValueKind);
        Assert.Equal(2, f3Elem.GetArrayLength());
        Assert.Equal(1, f3Elem[0].GetInt32());
        Assert.Equal(2, f3Elem[1].GetInt32());

        // F4: [] -> single JsonElement empty array
        var f4Args = Assert.Single(receivedArgs[2]!);
        var f4Elem = Assert.IsType<JsonElement>(f4Args);
        Assert.Equal(JsonValueKind.Array, f4Elem.ValueKind);
        Assert.Equal(0, f4Elem.GetArrayLength());

        // F5: null -> single JsonElement Null
        var f5Args = Assert.Single(receivedArgs[3]!);
        var f5Elem = Assert.IsType<JsonElement>(f5Args);
        Assert.Equal(JsonValueKind.Null, f5Elem.ValueKind);

        // F6: object -> single JsonElement Object
        var f6Args = Assert.Single(receivedArgs[4]!);
        var f6Elem = Assert.IsType<JsonElement>(f6Args);
        Assert.Equal(JsonValueKind.Object, f6Elem.ValueKind);
        Assert.Equal("reverse", f6Elem.GetProperty("direction").GetString());

        // F7: string -> single JsonElement String
        var f7Args = Assert.Single(receivedArgs[5]!);
        var f7Elem = Assert.IsType<JsonElement>(f7Args);
        Assert.Equal(JsonValueKind.String, f7Elem.ValueKind);
        Assert.Equal("single-string", f7Elem.GetString());
    }

    [Fact]
    public void RemovalRule_MatchesCodeOssKeybindingResolver_PrefixWhenImplicationAndPreservesUserRebinding()
    {
        using var ctx = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        ctx.Set(ContextKeyNames.EditorTextFocus, true);
        ctx.Set(ContextKeyNames.EditorReadonly, false);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.Windows);
        var manager = new UserKeybindingsManager(kb);

        var extOwner = CommandOwner.Extension("ext.demo", 1);

        // Default 1: narrower when 'editorTextFocus && !editorReadonly' on F9
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "ext.narrowDefault", "f9", null, null, null, "editorTextFocus && !editorReadonly",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));

        // Default 2: broader when 'editorTextFocus' on F8
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "ext.broadDefault", "f8", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));

        // Default 3: 2-step chord 'ctrl+k ctrl+c' for ext.chordTarget
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "ext.chordTarget", "ctrl+k ctrl+c", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));

        // Default 4: unrelated sibling chord 'ctrl+k ctrl+u' for ext.unrelated
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "ext.unrelated", "ctrl+k ctrl+u", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));

        // User keybindings:
        // 1) Remove ext.narrowDefault with BROADER removalWhen 'editorTextFocus' -> defaultWhen => removalWhen HOLDS -> REMOVED!
        // 2) Try to remove ext.broadDefault with NARROWER removalWhen 'editorTextFocus && !editorReadonly' -> defaultWhen => removalWhen FAILS -> NOT REMOVED!
        // 3) Remove ext.chordTarget using 1-step PREFIX 'ctrl+k' -> removes 2-step 'ctrl+k ctrl+c' without touching ext.unrelated 'ctrl+k ctrl+u'!
        // 4) User re-binds F9 to ext.narrowDefault BEFORE '-ext.narrowDefault' -> '-ext.narrowDefault' must NEVER delete user's own positive binding!
        const string userJsonc = """
            [
              { "key": "f9", "command": "-ext.narrowDefault", "when": "editorTextFocus" },
              { "key": "f8", "command": "-ext.broadDefault", "when": "editorTextFocus && !editorReadonly" },
              { "key": "ctrl+k", "command": "-ext.chordTarget", "when": "editorTextFocus" }
            ]
            """;

        Assert.True(manager.ApplyJsonc(userJsonc).Applied);

        // 1. F9 narrow default WAS removed by broader removalWhen ('editorTextFocus && !editorReadonly' => 'editorTextFocus').
        var f9Res = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.NoMatch, f9Res.Status);
        Assert.Empty(kb.GetEffectiveBindingsForCommand("ext.narrowDefault", ctx));

        // 2. F8 broad default was NOT removed by narrower removalWhen ('editorTextFocus' =/=> 'editorTextFocus && !editorReadonly').
        var f8Res = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F8),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.Matched, f8Res.Status);
        Assert.Equal("ext.broadDefault", f8Res.MatchedRule!.CommandId);

        // 3. Prefix removal 'ctrl+k' removed ext.chordTarget ('ctrl+k ctrl+c'), while unrelated 'ctrl+k ctrl+u' still works!
        var k1 = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.ChordPending, k1.Status);

        var k2Removed = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.C),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.ChordNoMatch, k2Removed.Status);

        // Unrelated sibling chord 'ctrl+k ctrl+u' still resolves!
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx).Status);
        var k2Sibling = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.U),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.Matched, k2Sibling.Status);
        Assert.Equal("ext.unrelated", k2Sibling.MatchedRule!.CommandId);

        // 4. User positive re-binding placed BEFORE '-ext.narrowDefault' is NOT mistakenly deleted by '-ext.narrowDefault'!
        const string userRebindBeforeRemoval = """
            [
              { "key": "f9", "command": "ext.narrowDefault", "when": "editorTextFocus" },
              { "key": "f9", "command": "-ext.narrowDefault", "when": "editorTextFocus" }
            ]
            """;
        Assert.True(manager.ApplyJsonc(userRebindBeforeRemoval).Applied);
        var f9Rebound = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.Matched, f9Rebound.Status);
        Assert.Equal("ext.narrowDefault", f9Rebound.MatchedRule!.CommandId);
        Assert.Equal(KeybindingSource.User, f9Rebound.MatchedRule.Source);
    }

    [Fact]
    public void EmptyCommandUnbind_BlocksSingleAndTwoStepBindings_UpdatesEffectiveShortcuts_AndAllowsLaterOverride()
    {
        using var ctx = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        ctx.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.Windows);
        var manager = new UserKeybindingsManager(kb);

        var extOwner = CommandOwner.Extension("Tyriar.sort-lines", 1);
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "sortLines.sortLines", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "ext.chordA", "ctrl+k ctrl+a", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "ext.chordB", "ctrl+k ctrl+b", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));

        // Unbind F9 and ctrl+k ctrl+a using empty command ""
        const string unbindJsonc = """
            [
              { "key": "f9", "command": "", "when": "editorTextFocus" },
              { "key": "ctrl+k ctrl+a", "command": "", "when": "editorTextFocus" }
            ]
            """;
        Assert.True(manager.ApplyJsonc(unbindJsonc).Applied);

        // F9 is unbound: NoMatch, ShouldConsumeEvent=false, and shortcut hidden from GetEffectiveBindingsForCommand!
        var f9 = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.NoMatch, f9.Status);
        Assert.False(f9.ShouldConsumeEvent);
        Assert.Contains(f9.EffectiveCandidates, c => c.Disposition == KeybindingMatchDisposition.Unbound);
        Assert.Empty(kb.GetEffectiveBindingsForCommand("sortLines.sortLines", ctx));

        // ctrl+k ctrl+a is unbound, while sibling ctrl+k ctrl+b still works!
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx).Status);
        var chordA = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.A),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.ChordNoMatch, chordA.Status);

        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx).Status);
        var chordB = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.B),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.Matched, chordB.Status);
        Assert.Equal("ext.chordB", chordB.MatchedRule!.CommandId);

        // If BOTH chords on ctrl+k are unbound, pressing ctrl+k must NOT enter ChordPending!
        const string unbindBothChords = """
            [
              { "key": "ctrl+k ctrl+a", "command": "", "when": "editorTextFocus" },
              { "key": "ctrl+k ctrl+b", "command": "", "when": "editorTextFocus" }
            ]
            """;
        Assert.True(manager.ApplyJsonc(unbindBothChords).Applied);
        var ctrlKAfterBothUnbound = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.NoMatch, ctrlKAfterBothUnbound.Status);
        Assert.Null(kb.CurrentPendingChord);
    }

    [Fact]
    public void HotReload_SyntaxErrorPreservesPreviousSnapshot_DeleteRestoresDefaults_AndReloadClearsPendingChord()
    {
        using var ctx = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        ctx.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.Windows);
        var manager = new UserKeybindingsManager(kb);

        var extOwner = CommandOwner.Extension("Tyriar.sort-lines", 1);
        kb.Register(KeybindingRule.FromRaw(
            extOwner, "sortLines.sortLines", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));

        // 1. Apply valid v1 (2-step chord + override F9 to reverse + one invalid sibling entry that fails closed)
        var v1 = manager.ApplyJsonc("""
            [
              { "key": "f9", "command": "sortLines.sortLinesReverse", "when": "editorTextFocus" },
              { "key": "ctrl+k ctrl+s", "command": "sortLines.sortLines", "when": "editorTextFocus" },
              { "key": "ctrl+a ctrl+b ctrl+c", "command": "invalid.threeStep" }
            ]
            """);
        Assert.True(v1.Applied);
        Assert.Equal(1, v1.Generation);
        Assert.Equal(2, v1.ActiveRuleCount);
        Assert.Contains(v1.Diagnostics, d => d.Code == CommandDiagnosticCode.InvalidKeybinding);

        // Start a 2-step chord prefix
        var pending = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.ChordPending, pending.Status);
        Assert.NotNull(kb.CurrentPendingChord);

        // 2. Broken JSONC syntax -> MUST preserve v1 snapshot untouched!
        var badSyntax = manager.ApplyJsonc("[ { \"key\": \"f9\", ");
        Assert.False(badSyntax.Applied);
        Assert.True(badSyntax.PreservedPreviousSnapshot);
        Assert.Equal(1, badSyntax.Generation);
        Assert.Equal(2, badSyntax.ActiveRuleCount);
        Assert.Contains(badSyntax.Diagnostics, d => d.Code == CommandDiagnosticCode.UserKeybindingsParseError);

        // Non-array root {} -> MUST preserve v1 snapshot untouched!
        var nonArray = manager.ApplyJsonc("{ \"key\": \"f9\", \"command\": \"foo\" }");
        Assert.False(nonArray.Applied);
        Assert.True(nonArray.PreservedPreviousSnapshot);
        Assert.Equal(1, nonArray.Generation);

        // Verify v1 F9 override is still active after errors (clear pending chord first so F9 resolves cleanly)
        kb.ClearPendingChord();
        var f9StillV1 = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal("sortLines.sortLinesReverse", f9StillV1.MatchedRule!.CommandId);

        // 3. Re-enter chord prefix, then hot-reload valid v2 -> atomically replaces v1 AND clears pending chord!
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx).Status);

        var v2 = manager.ApplyJsonc("""
            [
              { "key": "f9", "command": "sortLines.sortLinesUnique", "when": "editorTextFocus" }
            ]
            """);
        Assert.True(v2.Applied);
        Assert.Equal(2, v2.Generation);
        Assert.Equal(1, v2.ActiveRuleCount);
        Assert.Null(kb.CurrentPendingChord); // Reload cleared pending chord!

        // Verify F9 now hits v2 (unique), and old v1 chord ctrl+k ctrl+s is gone!
        Assert.Equal("sortLines.sortLinesUnique", kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx).MatchedRule!.CommandId);

        // 4. Delete file (ApplyJsonc(null)) -> restores default extension F9 binding!
        var cleared = manager.ApplyJsonc(null);
        Assert.True(cleared.Applied);
        Assert.True(cleared.ClearedToDefaults);
        Assert.Equal(0, cleared.ActiveRuleCount);

        var f9Restored = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, ctx);
        Assert.Equal(KeybindingResolutionStatus.Matched, f9Restored.Status);
        Assert.Equal("sortLines.sortLines", f9Restored.MatchedRule!.CommandId);
    }
}
