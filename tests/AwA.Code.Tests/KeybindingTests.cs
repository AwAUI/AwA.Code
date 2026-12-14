using AwA.Code.Core.Commands;

namespace AwA.Code.Tests;

public sealed class KeybindingTests
{
    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset now = startUtc;

        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now += delta;
    }

    [Fact]
    public void Parser_HandlesPlatformModifiers_SingleAndTwoStepChords_AndRejectsInvalidWithDiagnostics()
    {
        Assert.True(KeyChordSequence.TryParse("f9", KeybindingPlatformKind.MacOS, out var f9, out var err));
        Assert.Null(err);
        Assert.Equal(new KeyStroke(KeybindingModifiers.None, KeyCode.F9), f9.First);
        Assert.False(f9.IsChord);

        Assert.True(KeyChordSequence.TryParse("primary+s", KeybindingPlatformKind.MacOS, out var macSave, out _));
        Assert.Equal(new KeyStroke(KeybindingModifiers.Meta, KeyCode.S), macSave.First);

        Assert.True(KeyChordSequence.TryParse("primary+s", KeybindingPlatformKind.Windows, out var winSave, out _));
        Assert.Equal(new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.S), winSave.First);

        Assert.True(KeyChordSequence.TryParse("ctrl+k ctrl+c", KeybindingPlatformKind.Linux, out var chord, out _));
        Assert.True(chord.IsChord);
        Assert.Equal(new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K), chord.First);
        Assert.Equal(new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.C), chord.Second);

        Assert.True(KeyChordSequence.TryParse("cmd+\\", KeybindingPlatformKind.MacOS, out var split, out _));
        Assert.Equal(new KeyStroke(KeybindingModifiers.Meta, KeyCode.Backslash), split.First);

        // Invalid: 3-chord sequence, unknown key, unknown modifier, empty
        Assert.False(KeyChordSequence.TryParse("ctrl+k ctrl+c ctrl+d", KeybindingPlatformKind.MacOS, out _, out var threeDiag));
        Assert.Equal(CommandDiagnosticCode.InvalidKeybinding, threeDiag?.Code);
        Assert.True(threeDiag!.Position > 0);

        Assert.False(KeyChordSequence.TryParse("hyper+s", KeybindingPlatformKind.MacOS, out _, out var modDiag));
        Assert.Equal(CommandDiagnosticCode.InvalidKeybinding, modDiag?.Code);

        Assert.False(KeyChordSequence.TryParse("ctrl+notakey", KeybindingPlatformKind.MacOS, out _, out var keyDiag));
        Assert.Equal(CommandDiagnosticCode.InvalidKeybinding, keyDiag?.Code);
    }

    [Fact]
    public void PriorityAndPrecedence_UserBeatsExtensionBeatsBuiltin_AndLaterDeclarationWinsSameSource()
    {
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.MacOS);

        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "builtin.first", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Builtin, KeybindingPlatformKind.MacOS, ruleId: "b1"));
        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "builtin.later", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Builtin, KeybindingPlatformKind.MacOS, ruleId: "b2"));

        var input = new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        };

        // Later declaration in Builtin wins and shadows b1.
        var r1 = kb.Resolve(input, context);
        Assert.Equal(KeybindingResolutionStatus.Matched, r1.Status);
        Assert.Equal("builtin.later", r1.MatchedRule!.CommandId);
        Assert.Contains(r1.EffectiveCandidates, c => c.RuleId == "b1" && c.Disposition == KeybindingMatchDisposition.Shadowed);

        // Extension overrides Builtin.
        var extHandle = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Extension("Tyriar.sort-lines", 1), "sortLines.sortLines", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.MacOS, ruleId: "ext1"));

        var r2 = kb.Resolve(input, context);
        Assert.Equal("sortLines.sortLines", r2.MatchedRule!.CommandId);

        // User overrides Extension.
        var userHandle = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.User(), "user.customSort", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.User, KeybindingPlatformKind.MacOS, ruleId: "usr1"));

        var r3 = kb.Resolve(input, context);
        Assert.Equal("user.customSort", r3.MatchedRule!.CommandId);
        Assert.Contains(r3.EffectiveCandidates, c => c.RuleId == "ext1" && c.Disposition == KeybindingMatchDisposition.Shadowed);

        // Uninstalling/revoking user + extension restores Builtin.
        userHandle.Dispose();
        extHandle.Dispose();
        var r4 = kb.Resolve(input, context);
        Assert.Equal("builtin.later", r4.MatchedRule!.CommandId);
    }

    [Fact]
    public void RemovalRule_SuppressesTargetRuleWithoutUnregisteringCommand_AndRestoresWhenRevoked()
    {
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.MacOS);
        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "workbench.action.files.save", "ctrl+s", "cmd+s", null, null, "editorTextFocus",
            KeybindingSource.Builtin, KeybindingPlatformKind.MacOS, ruleId: "builtin-save"));

        var saveKey = new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Meta, KeyCode.S),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        };

        Assert.Equal("workbench.action.files.save", kb.Resolve(saveKey, context).MatchedRule!.CommandId);

        // User removal rule '-workbench.action.files.save' suppresses default Cmd+S.
        var removalHandle = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.User(), "-workbench.action.files.save", "ctrl+s", "cmd+s", null, null, "editorTextFocus",
            KeybindingSource.User, KeybindingPlatformKind.MacOS, ruleId: "user-remove-save"));

        var suppressed = kb.Resolve(saveKey, context);
        Assert.Equal(KeybindingResolutionStatus.NoMatch, suppressed.Status);
        Assert.False(suppressed.ShouldConsumeEvent);
        Assert.Contains(suppressed.EffectiveCandidates, c => c.RuleId == "builtin-save" && c.Disposition == KeybindingMatchDisposition.RemovedByRule);
        Assert.Empty(kb.GetEffectiveBindingsForCommand("workbench.action.files.save", context));

        // Revoking removal rule makes default Cmd+S reachable again!
        removalHandle.Dispose();
        var restored = kb.Resolve(saveKey, context);
        Assert.Equal(KeybindingResolutionStatus.Matched, restored.Status);
        Assert.Equal("workbench.action.files.save", restored.MatchedRule!.CommandId);
        Assert.Single(kb.GetEffectiveBindingsForCommand("workbench.action.files.save", context));
    }

    [Fact]
    public void TwoStepChord_Timeout_FocusChange_Escape_InvalidSecondKey_Ime_AndReloadClearPrefix()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero));
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(
            KeybindingPlatformKind.Windows,
            timeProvider: clock,
            chordTimeout: TimeSpan.FromMilliseconds(1500));

        var owner = CommandOwner.Extension("ext.chords", 1);
        kb.Register(KeybindingRule.FromRaw(
            owner, "ext.comment", "ctrl+k ctrl+c", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));
        kb.Register(KeybindingRule.FromRaw(
            owner, "ext.singleX", "ctrl+x", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows));

        KeyInputEvent Key(KeybindingModifiers mods, KeyCode code, long focusEpoch = 1, bool ime = false) => new()
        {
            Stroke = new KeyStroke(mods, code),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = focusEpoch,
            IsImeComposing = ime,
        };

        // 1. Happy path within 1500ms
        var first = kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.K), context);
        Assert.Equal(KeybindingResolutionStatus.ChordPending, first.Status);
        Assert.True(first.ShouldConsumeEvent);
        Assert.NotNull(first.PendingChord);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        var second = kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.C), context);
        Assert.Equal(KeybindingResolutionStatus.Matched, second.Status);
        Assert.Equal("ext.comment", second.MatchedRule!.CommandId);
        Assert.Null(kb.CurrentPendingChord);

        // 2. Timeout >= 1500ms clears prefix and resolves next key independently
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.K), context).Status);
        clock.Advance(TimeSpan.FromMilliseconds(1500));
        var afterTimeout = kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.X), context);
        Assert.Equal(KeybindingResolutionStatus.Matched, afterTimeout.Status);
        Assert.Equal("ext.singleX", afterTimeout.MatchedRule!.CommandId);
        Assert.Equal(ChordClearReason.Timeout, afterTimeout.ClearedChordReason);

        // 3. Focus change clears prefix; next key resolves fresh
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.K, focusEpoch: 1), context).Status);
        var afterFocusChange = kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.X, focusEpoch: 2), context);
        Assert.Equal(KeybindingResolutionStatus.Matched, afterFocusChange.Status);
        Assert.Equal("ext.singleX", afterFocusChange.MatchedRule!.CommandId);
        Assert.Equal(ChordClearReason.FocusChanged, afterFocusChange.ClearedChordReason);

        // 4. Escape cancels pending chord
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.K), context).Status);
        var esc = kb.Resolve(Key(KeybindingModifiers.None, KeyCode.Escape), context);
        Assert.Equal(KeybindingResolutionStatus.ChordCancelled, esc.Status);
        Assert.True(esc.ShouldConsumeEvent);
        Assert.Equal(ChordClearReason.Escape, esc.ClearedChordReason);
        Assert.Null(kb.CurrentPendingChord);

        // 5. Invalid second key consumes without replaying first key
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.K), context).Status);
        var invalidSecond = kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.Z), context);
        Assert.Equal(KeybindingResolutionStatus.ChordNoMatch, invalidSecond.Status);
        Assert.True(invalidSecond.ShouldConsumeEvent);
        Assert.Null(kb.CurrentPendingChord);

        // 6. IME composition clears pending chord and does not consume key
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.K), context).Status);
        var imeRes = kb.Resolve(Key(KeybindingModifiers.None, KeyCode.Enter, ime: true), context);
        Assert.Equal(KeybindingResolutionStatus.Ignored, imeRes.Status);
        Assert.False(imeRes.ShouldConsumeEvent);
        Assert.Equal(ChordClearReason.ImeStarted, imeRes.ClearedChordReason);

        // 7. Rule reload / revocation clears pending chord
        Assert.Equal(KeybindingResolutionStatus.ChordPending, kb.Resolve(Key(KeybindingModifiers.Ctrl, KeyCode.K), context).Status);
        kb.RevokeOwner("ext.chords");
        Assert.Null(kb.CurrentPendingChord);
    }

    [Fact]
    public void EditorDomain_BlocksUnmodifiedPrintableChordPrefix_AndRespectsDomainAndGuards()
    {
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.Windows);

        // Unmodified printable chord 'a b' must NOT become a chord prefix in Editor domain.
        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Extension("ext.bad", 1), "ext.badChord", "a b", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows, ruleId: "bad-chord"));

        var printableRes = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.A),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, context);

        Assert.Equal(KeybindingResolutionStatus.NoMatch, printableRes.Status);
        Assert.False(printableRes.ShouldConsumeEvent);
        Assert.Null(kb.CurrentPendingChord);
        Assert.Contains(printableRes.EffectiveCandidates, c => c.RuleId == "bad-chord" && c.Disposition == KeybindingMatchDisposition.PrintablePrefixBlocked);

        // Domain isolation: Terminal Ctrl+C vs Editor Ctrl+C
        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "terminal.interrupt", "ctrl+c", null, null, null, null,
            KeybindingSource.Builtin, KeybindingPlatformKind.Windows, inputDomain: KeybindingInputDomain.Terminal));
        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "editor.copy", "ctrl+c", null, null, null, "editorTextFocus",
            KeybindingSource.Builtin, KeybindingPlatformKind.Windows, inputDomain: KeybindingInputDomain.Editor));

        var termHit = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.C),
            InputDomain = KeybindingInputDomain.Terminal,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, context);
        Assert.Equal("terminal.interrupt", termHit.MatchedRule!.CommandId);

        var editorHit = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.C),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, context);
        Assert.Equal("editor.copy", editorHit.MatchedRule!.CommandId);

        // DefaultPrevented / SystemReserved / Repeat blocked
        var prevented = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.C),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
            IsDefaultPrevented = true,
        }, context);
        Assert.Equal(KeybindingResolutionStatus.Ignored, prevented.Status);
        Assert.False(prevented.ShouldConsumeEvent);

        var repeated = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.C),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
            IsRepeat = true,
        }, context);
        Assert.Equal(KeybindingResolutionStatus.NoMatch, repeated.Status);
        Assert.Contains(repeated.EffectiveCandidates, c => c.Disposition == KeybindingMatchDisposition.RepeatBlocked);
    }

    [Fact]
    public async Task ResolveAndDispatchAsync_EnforcesSingleDispatch_AndUninstallRevokesBindings()
    {
        using var lifetime = new MutableCommandWindowLifetime("win-1");
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var commands = new WindowCommandPlatform(lifetime, context);
        using var kb = new KeybindingPlatform(KeybindingPlatformKind.MacOS);

        int executions = 0;
        var owner = CommandOwner.Extension("Tyriar.sort-lines", 1);
        commands.Register(
            new CommandDescriptor { Id = "sortLines.sortLines", Owner = owner, Title = "Sort Lines" },
            _ =>
            {
                executions++;
                return ValueTask.FromResult<object?>("sorted");
            });

        kb.Register(KeybindingRule.FromRaw(
            owner, "sortLines.sortLines", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.MacOS));

        var keyEvt = new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
            DispatchId = "keydown-100",
        };

        var first = await kb.ResolveAndDispatchAsync(keyEvt, context, commands, workspaceEpoch: 1);
        Assert.Equal(KeybindingResolutionStatus.Matched, first.Resolution.Status);
        Assert.Equal(CommandResultStatus.Completed, first.ExecutionResult!.Status);
        Assert.Equal(1, executions);

        // Same DispatchId must NOT dispatch a second time!
        var second = await kb.ResolveAndDispatchAsync(keyEvt, context, commands, workspaceEpoch: 1);
        Assert.Equal(KeybindingResolutionStatus.Ignored, second.Resolution.Status);
        Assert.Null(second.ExecutionResult);
        Assert.Equal(1, executions);

        // Uninstalling owner revokes both keybinding and command.
        kb.RevokeOwner("Tyriar.sort-lines");
        commands.RevokeOwner("Tyriar.sort-lines");

        var afterUninstall = await kb.ResolveAndDispatchAsync(
            keyEvt with { DispatchId = "keydown-101" },
            context,
            commands,
            workspaceEpoch: 1);
        Assert.Equal(KeybindingResolutionStatus.NoMatch, afterUninstall.Resolution.Status);
        Assert.Null(afterUninstall.ExecutionResult);
    }

    [Fact]
    public void SingleStepVsChordPrecedence_AndOwnerGenerationHandleProtection()
    {
        using var context = new ContextKeyScope("win-1", ContextScopeLayer.Window);
        context.Set(ContextKeyNames.EditorTextFocus, true);

        using var kb = new KeybindingPlatform(KeybindingPlatformKind.Windows);

        // Builtin 2-step chord vs User 1-step binding -> User 1-step executes immediately!
        kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Builtin(), "builtin.chord", "ctrl+k ctrl+c", null, null, null, "editorTextFocus",
            KeybindingSource.Builtin, KeybindingPlatformKind.Windows));
        var userSingle = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.User(), "user.immediate", "ctrl+k", null, null, null, "editorTextFocus",
            KeybindingSource.User, KeybindingPlatformKind.Windows));

        var ctrlK = new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.Ctrl, KeyCode.K),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        };

        var immediate = kb.Resolve(ctrlK, context);
        Assert.Equal(KeybindingResolutionStatus.Matched, immediate.Status);
        Assert.Equal("user.immediate", immediate.MatchedRule!.CommandId);
        Assert.Null(kb.CurrentPendingChord);

        // Removing user 1-step lets Builtin 2-step chord become pending prefix.
        userSingle.Dispose();
        var pending = kb.Resolve(ctrlK, context);
        Assert.Equal(KeybindingResolutionStatus.ChordPending, pending.Status);
        kb.ClearPendingChord();

        // Owner generation upgrade: old handle disposal MUST NOT revoke newer generation!
        var gen1 = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Extension("ext.gen", 1), "ext.gen.cmd", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows, ruleId: "gen1"));
        var gen2 = kb.Register(KeybindingRule.FromRaw(
            CommandOwner.Extension("ext.gen", 2), "ext.gen.cmd", "f9", null, null, null, "editorTextFocus",
            KeybindingSource.Extension, KeybindingPlatformKind.Windows, ruleId: "gen2"));

        gen1.Dispose();
        var f9Res = kb.Resolve(new KeyInputEvent
        {
            Stroke = new KeyStroke(KeybindingModifiers.None, KeyCode.F9),
            InputDomain = KeybindingInputDomain.Editor,
            WindowId = "win-1",
            FocusEpoch = 1,
        }, context);
        Assert.Equal(KeybindingResolutionStatus.Matched, f9Res.Status);
        Assert.Equal("gen2", f9Res.MatchedRule!.RuleId);
        Assert.Equal(2, f9Res.MatchedRule.Owner.Generation);
        gen2.Dispose();
    }
}
