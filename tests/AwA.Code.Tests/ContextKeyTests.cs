using AwA.Code.Core.Commands;

namespace AwA.Code.Tests;

public sealed class ContextKeyTests
{
    [Fact]
    public void HierarchicalScopes_ShadowFromApplicationToOverlay_AndRestoreOnClearOrDispose()
    {
        using var app = new ContextKeyScope("app", ContextScopeLayer.Application);
        using var workspace = app.CreateChild("ws", ContextScopeLayer.Workspace);
        using var window = workspace.CreateChild("win", ContextScopeLayer.Window);
        using var view = window.CreateChild("view-1", ContextScopeLayer.View);
        var overlay = view.CreateChild("overlay-quickpick", ContextScopeLayer.Overlay);

        app.Set(ContextKeyNames.IsMac, true);
        workspace.Set(ContextKeyNames.IsWorkspaceTrusted, true);
        window.Set(ContextKeyNames.ActiveEditor, "view-1");
        view.Set(ContextKeyNames.EditorTextFocus, true);
        view.Set(ContextKeyNames.EditorReadonly, false);

        // Overlay shadows editorTextFocus -> false while activeEditor remains visible from window layer.
        overlay.Set(ContextKeyNames.InQuickInput, true);
        overlay.Set(ContextKeyNames.EditorTextFocus, false);

        Assert.True(overlay.TryGetValue(ContextKeyNames.IsMac, out var isMac) && isMac.BoolValue);
        Assert.True(overlay.TryGetValue(ContextKeyNames.IsWorkspaceTrusted, out var trusted) && trusted.BoolValue);
        Assert.True(overlay.TryGetValue(ContextKeyNames.ActiveEditor, out var active) && active.StringValue == "view-1");
        Assert.True(overlay.TryGetValue(ContextKeyNames.EditorTextFocus, out var focusInOverlay) && !focusInOverlay.BoolValue);
        Assert.True(overlay.TryGetValue(ContextKeyNames.InQuickInput, out var inQuick) && inQuick.BoolValue);

        // Clearing transient focus keys on view does not touch parent layers.
        overlay.Dispose();
        Assert.True(view.TryGetValue(ContextKeyNames.EditorTextFocus, out var focusInView) && focusInView.BoolValue);
        Assert.False(view.TryGetValue(ContextKeyNames.InQuickInput, out _));

        view.Clear();
        Assert.False(view.TryGetValue(ContextKeyNames.EditorTextFocus, out _));
        Assert.True(view.TryGetValue(ContextKeyNames.ActiveEditor, out var activeAfterClear) && activeAfterClear.StringValue == "view-1");
    }

    [Fact]
    public void ContextKeyScope_RejectsShallowerChildLayer()
    {
        using var window = new ContextKeyScope("win", ContextScopeLayer.Window);
        Assert.Throws<ArgumentException>(() => window.CreateChild("ws", ContextScopeLayer.Workspace));
    }

    [Fact]
    public void ContextKeyScope_OwnerGenerationGuardedHandles_OldHandleCannotRevokeNewerGeneration()
    {
        using var window = new ContextKeyScope("win", ContextScopeLayer.Window);
        var ownerGen1 = CommandOwner.Extension("ext.sample", generation: 1);
        var ownerGen2 = CommandOwner.Extension("ext.sample", generation: 2);

        var handle1 = window.Set("sample.mode", "v1", ownerGen1);
        var handle2 = window.Set("sample.mode", "v2", ownerGen2);

        // Stale gen 1 handle disposal and stale write must not delete or overwrite gen 2.
        handle1.Dispose();
        handle1.Dispose(); // idempotent
        Assert.True(window.TryGetValue("sample.mode", out var val) && val.StringValue == "v2");

        var staleWrite = window.Set("sample.mode", "stale", ownerGen1);
        Assert.True(window.TryGetValue("sample.mode", out val) && val.StringValue == "v2");
        staleWrite.Dispose();
        Assert.True(window.TryGetValue("sample.mode", out val) && val.StringValue == "v2");

        // Revoking maxGeneration=1 leaves gen 2 untouched.
        Assert.Equal(0, window.RevokeOwner("ext.sample", maxGeneration: 1));
        Assert.True(window.TryGetValue("sample.mode", out val) && val.StringValue == "v2");

        // Disposing gen 2 handle removes the entry.
        handle2.Dispose();
        Assert.False(window.TryGetValue("sample.mode", out _));
    }

    [Fact]
    public void ContextKeyScope_ChangedEvent_ReportsOnlyChangedUnshadowedKeys_ForSelectiveRecomputation()
    {
        using var window = new ContextKeyScope("win", ContextScopeLayer.Window);
        using var view = window.CreateChild("view", ContextScopeLayer.View);

        var viewChanges = new List<ContextKeyChange>();
        view.Changed += change => viewChanges.Add(change);

        var ruleEditor = WhenExpression.Parse("editorTextFocus && !editorReadonly");
        var ruleSidebar = WhenExpression.Parse("sideBarVisible");

        window.Set(ContextKeyNames.SideBarVisible, true);
        Assert.Single(viewChanges);
        Assert.Contains(ContextKeyNames.SideBarVisible, viewChanges[0].ChangedKeys);
        Assert.True(ruleSidebar.DependsOnAny(viewChanges[0].ChangedKeys));
        Assert.False(ruleEditor.DependsOnAny(viewChanges[0].ChangedKeys));

        // Shadow sideBarVisible in view; changing parent key should not propagate to view.
        view.Set(ContextKeyNames.SideBarVisible, false);
        viewChanges.Clear();
        window.Set(ContextKeyNames.SideBarVisible, false);
        Assert.Empty(viewChanges);
    }

    [Fact]
    public void WhenExpression_SupportsPrecedenceNegationParenthesesEqualityAndMissingKeys()
    {
        using var scope = new ContextKeyScope("win", ContextScopeLayer.Window);
        scope.Set(ContextKeyNames.EditorTextFocus, true);
        scope.Set(ContextKeyNames.EditorLangId, "csharp");
        scope.Set(ContextKeyNames.ResourceExtname, ".cs");
        scope.Set("editorTabCount", 3);

        // Missing key editorReadonly behaves as unset: existence is false, !editorReadonly is true.
        var sortExpr = WhenExpression.Parse("editorTextFocus && !editorReadonly");
        Assert.True(sortExpr.IsValid);
        Assert.Equal(new[] { "editorReadonly", "editorTextFocus" }, sortExpr.ReferencedKeys.OrderBy(x => x, StringComparer.Ordinal));
        Assert.True(sortExpr.Evaluate(scope).IsMatch);

        // Precedence: false || true && true == true; (false || false) && true == false
        var prec1 = WhenExpression.Parse("missingKey || editorTextFocus && editorLangId == 'csharp'");
        Assert.True(prec1.Evaluate(scope).IsMatch);

        var prec2 = WhenExpression.Parse("(missingKey || editorReadonly) && editorTextFocus");
        Assert.False(prec2.Evaluate(scope).IsMatch);

        // Unquoted extension literal and numeric equality
        var extExpr = WhenExpression.Parse("resourceExtname == .cs && editorTabCount == 3 && editorLangId != 'python'");
        Assert.True(extExpr.Evaluate(scope).IsMatch);

        // Missing key comparisons: == is false, != is true (not a type error)
        var missingEq = WhenExpression.Parse("missingKey == 'abc'");
        var missingEqRes = missingEq.Evaluate(scope);
        Assert.False(missingEqRes.IsMatch);
        Assert.False(missingEqRes.HasErrors);

        var missingNeq = WhenExpression.Parse("missingKey != 'abc'");
        var missingNeqRes = missingNeq.Evaluate(scope);
        Assert.True(missingNeqRes.IsMatch);
        Assert.False(missingNeqRes.HasErrors);

        // Double negation & literal false (used in commandPalette hiding)
        Assert.True(WhenExpression.Parse("!!editorTextFocus").Evaluate(scope).IsMatch);
        Assert.False(WhenExpression.Parse("false").Evaluate(scope).IsMatch);
        Assert.True(WhenExpression.ParseOptional(null).Evaluate(scope).IsMatch);
    }

    [Fact]
    public void WhenExpression_TypeMismatch_FailsClosedWithDiagnosticsEvenForNotEqualsOrShortCircuitOr()
    {
        using var scope = new ContextKeyScope("win", ContextScopeLayer.Window);
        scope.Set(ContextKeyNames.EditorTextFocus, true); // Boolean
        scope.Set(ContextKeyNames.EditorLangId, "csharp"); // String

        // Boolean key compared to String literal -> TypeError, fail-closed!
        var eqMismatch = WhenExpression.Parse("editorTextFocus == 'true'");
        var eqRes = eqMismatch.Evaluate(scope);
        Assert.False(eqRes.IsMatch);
        Assert.True(eqRes.HasErrors);
        Assert.Contains(eqRes.Diagnostics, d => d.Code == CommandDiagnosticCode.WhenTypeError && d.Position == 0 && d.Length > 0);

        // Crucially, != with mismatched types MUST ALSO fail closed (false), NOT true!
        var neqMismatch = WhenExpression.Parse("editorTextFocus != 'false'");
        var neqRes = neqMismatch.Evaluate(scope);
        Assert.False(neqRes.IsMatch);
        Assert.True(neqRes.HasErrors);
        Assert.Contains(neqRes.Diagnostics, d => d.Code == CommandDiagnosticCode.WhenTypeError);

        // Even with 'true || (...)', a type error on the RHS invalidates the entire rule.
        var maskedOr = WhenExpression.Parse("true || editorLangId == 42");
        var maskedRes = maskedOr.Evaluate(scope);
        Assert.False(maskedRes.IsMatch);
        Assert.True(maskedRes.HasErrors);
        Assert.Contains(maskedRes.Diagnostics, d => d.Code == CommandDiagnosticCode.WhenTypeError);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("editorLangId =~ /unterminated")]
    [InlineData("editorLangId =~ /[invalid/")]
    [InlineData("editorLangId =~ /foo/z")]
    [InlineData("editorLangId =~ foo")]
    [InlineData("editorLangId in")]
    [InlineData("editorLangId not supportedLangs")]
    [InlineData("editorTextFocus === true")]
    [InlineData("editorTextFocus !== false")]
    [InlineData("count > 1")]
    [InlineData("eval('1+1')")]
    [InlineData("foo()")]
    [InlineData("editorLangId == 'unterminated")]
    [InlineData("(editorTextFocus && !editorReadonly")]
    [InlineData("()")]
    [InlineData("editorTextFocus editorReadonly")]
    [InlineData("a == b == c")]
    [InlineData("editorTextFocus & !editorReadonly")]
    [InlineData("editorTextFocus | !editorReadonly")]
    public void WhenExpression_RejectsUnknownOrInvalidSyntax_FailClosedWithPositionDiagnostic(string invalidExpression)
    {
        var parsed = WhenExpression.Parse(invalidExpression);
        Assert.False(parsed.IsValid);
        Assert.NotEmpty(parsed.ParseDiagnostics);
        Assert.All(parsed.ParseDiagnostics, d =>
        {
            Assert.Equal(CommandDiagnosticCode.InvalidWhenExpression, d.Code);
            Assert.True(d.Position >= 0);
        });

        using var scope = new ContextKeyScope("win", ContextScopeLayer.Window);
        scope.Set(ContextKeyNames.EditorTextFocus, true);
        var eval = parsed.Evaluate(scope);
        Assert.False(eval.IsMatch);
        Assert.True(eval.HasErrors);
    }

    [Fact]
    public void WhenExpression_RejectsUndeclaredCapabilitiesWithPositionDiagnostic()
    {
        using var scope = new ContextKeyScope("win", ContextScopeLayer.Window);
        scope.Set(ContextKeyNames.EditorTextFocus, true);
        scope.Set("capability.secretTool", true);

        var expr = WhenExpression.Parse("editorTextFocus || capability.secretTool");
        Assert.True(expr.IsValid);

        // Without declaring capability.secretTool, entire rule fails closed even though editorTextFocus is true.
        var denied = expr.Evaluate(scope);
        Assert.False(denied.IsMatch);
        Assert.True(denied.HasErrors);
        var diag = Assert.Single(denied.Diagnostics);
        Assert.Equal(CommandDiagnosticCode.WhenUndeclaredCapability, diag.Code);
        Assert.Equal("editorTextFocus || ".Length, diag.Position);
        Assert.Equal("capability.secretTool".Length, diag.Length);

        // Once declared, rule evaluates normally.
        var allowed = expr.Evaluate(scope, new WhenEvaluationOptions
        {
            DeclaredCapabilities = new HashSet<string>(StringComparer.Ordinal) { "secretTool" },
        });
        Assert.True(allowed.IsMatch);
        Assert.False(allowed.HasErrors);
    }

    [Fact]
    public void WhenExpression_SupportsRegexMatchAndInMembershipOperatorsSafely()
    {
        using var scope = new ContextKeyScope("win", ContextScopeLayer.Window);
        scope.Set(ContextKeyNames.EditorLangId, "sas");
        scope.Set(ContextKeyNames.ResourceScheme, "file");
        scope.Set(ContextKeyNames.ResourceExtname, ".CSPROJ");
        scope.Set(ContextKeyNames.Resource, "file:///work/F1.sas");
        scope.Set("claude-vscode.changesTabs", ContextValue.FromCollection(["file:///work/F1.sas", "file:///work/Other.cs"]));
        scope.Set(ContextKeyNames.EditorTextFocus, true);

        // Exact SAS.sas-lsp editor/title/run when clause
        var sasExpr = WhenExpression.Parse("(editorLangId == sas || (editorLangId =~ /^(python|r|sql)$/ && resourceScheme =~ /^sas(Content|Server).*/)) && !SAS.hideRunMenuItem");
        Assert.True(sasExpr.IsValid);
        Assert.True(sasExpr.Evaluate(scope).IsMatch);

        scope.Set(ContextKeyNames.EditorLangId, "python");
        Assert.False(sasExpr.Evaluate(scope).IsMatch);

        scope.Set(ContextKeyNames.ResourceScheme, "sasServer");
        Assert.True(sasExpr.Evaluate(scope).IsMatch);

        scope.Set("SAS.hideRunMenuItem", true);
        Assert.False(sasExpr.Evaluate(scope).IsMatch);

        // Case-insensitive regex flag (/i)
        var csprojExpr = WhenExpression.Parse(@"resourceExtname =~ /^\.csproj$/i");
        Assert.True(csprojExpr.IsValid);
        Assert.True(csprojExpr.Evaluate(scope).IsMatch);

        // Non-string key with =~ fails closed with type error
        var badTypeRegex = WhenExpression.Parse("editorTextFocus =~ /true/");
        Assert.True(badTypeRegex.IsValid);
        var badTypeRes = badTypeRegex.Evaluate(scope);
        Assert.False(badTypeRes.IsMatch);
        Assert.True(badTypeRes.HasErrors);
        Assert.Contains(badTypeRes.Diagnostics, d => d.Code == CommandDiagnosticCode.WhenTypeError);

        // Membership 'in' and 'not in'
        var inExpr = WhenExpression.Parse("resource in claude-vscode.changesTabs");
        Assert.True(inExpr.IsValid);
        Assert.True(inExpr.Evaluate(scope).IsMatch);

        var notInExpr = WhenExpression.Parse("resource not in claude-vscode.changesTabs");
        Assert.True(notInExpr.IsValid);
        Assert.False(notInExpr.Evaluate(scope).IsMatch);

        scope.Set(ContextKeyNames.Resource, "file:///work/Missing.sas");
        Assert.False(inExpr.Evaluate(scope).IsMatch);
        Assert.True(notInExpr.Evaluate(scope).IsMatch);
    }
}
