using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core.Configuration;

namespace AwA.Code.Desktop.LanguageFeatures;

/// <summary>
/// Document-scoped <see cref="ICodeEditorInlayHintsProvider"/> bridging <see cref="CodeEditor"/> to
/// <see cref="Workbench.RequestLspInlayHintsAsync"/> while respecting <c>editor.inlayHints.enabled</c>
/// (<c>"on"</c>, <c>"off"</c>, <c>"offUnlessPressed"</c>, <c>"onUnlessPressed"</c>).
/// </summary>
internal sealed class WorkspaceInlayHintsProvider : ICodeEditorInlayHintsProvider, IDisposable
{
    public const string InlayHintsEnabledSettingKey = "editor.inlayHints.enabled";
    public const string DebugInlineValuesSettingKey = "debug.inlineValues";
    public const int DefaultLspTimeoutMs = 1200;
    private const int MaxDebugInlineValueDisplayLength = 80;

    private readonly Workbench owner;
    private readonly int lspTimeoutMs;
    private readonly Func<Uri, TextRange, CancellationToken, Task<IReadOnlyList<LspInlayHint>>>? queryOverride;
    private int disposed;

    public WorkspaceInlayHintsProvider(
        Workbench owner,
        int lspTimeoutMs = DefaultLspTimeoutMs,
        Func<Uri, TextRange, CancellationToken, Task<IReadOnlyList<LspInlayHint>>>? queryOverride = null)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.lspTimeoutMs = Math.Max(100, lspTimeoutMs);
        this.queryOverride = queryOverride;
        this.owner.ConfigurationChanged += OnOwnerConfigurationChanged;
        this.owner.DebugInlineValuesChanged += OnDebugInlineValuesChanged;
        this.owner.ExtensionDecorationsOrFeaturesChanged += OnDebugInlineValuesChanged;
    }

    public event Action? Changed;

    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>
    /// Evaluates <c>editor.inlayHints.enabled</c> for <paramref name="document"/> without reflection.
    /// Defaults to enabled (<c>"on"</c>) when unset; disables hints for <c>"off"</c> and <c>"offUnlessPressed"</c>.
    /// </summary>
    public bool IsEnabledForDocument(EditorDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (IsDisposed || document.IsDisposed)
            return false;

        var snapshot = owner.Configuration?.Snapshot;
        if (snapshot is null)
            return true;

        return IsInlayHintsEnabledInSnapshot(snapshot, document.Resource, document.LanguageId);
    }

    internal static bool IsInlayHintsEnabledInSnapshot(
        ConfigurationSnapshot snapshot,
        Uri? resource,
        string? languageId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.TryGetRaw(InlayHintsEnabledSettingKey, out var raw, resource, languageId))
            return true;

        return raw.ValueKind switch
        {
            JsonValueKind.False => false,
            JsonValueKind.True => true,
            JsonValueKind.String => EvaluateInlayHintsMode(raw.GetString()),
            _ => true,
        };
    }

    private static bool EvaluateInlayHintsMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return true;

        var trimmed = mode.Trim();
        if (string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "offUnlessPressed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // "on" and "onUnlessPressed" both show inlay hints by default.
        return true;
    }

    public async ValueTask<IReadOnlyList<CodeEditorInlayHint>?> ProvideInlayHintsAsync(
        EditorDocument document,
        TextRange range,
        CancellationToken cancellationToken)
    {
        if (IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
            return [];

        IReadOnlyList<LspInlayHint> rawHints = [];
        if (IsEnabledForDocument(document))
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(lspTimeoutMs);
                rawHints = (queryOverride is not null
                    ? await queryOverride(document.Resource, range, timeoutCts.Token).ConfigureAwait(false)
                    : await owner.RequestLspInlayHintsAsync(document.Resource, range, timeoutCts.Token).ConfigureAwait(false))
                    ?? [];
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return [];
            }
            catch (OperationCanceledException)
            {
                // Bounded LSP timeout expired: still return live debug inline values when paused.
                rawHints = [];
            }
            catch
            {
                rawHints = [];
            }
        }

        if (IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
            return [];

        // Debug inline values are controlled independently by `debug.inlineValues` (NOT `editor.inlayHints.enabled`).
        var debugEntries = owner.GetDebugInlineValuesForUri(document.Resource);
        IReadOnlyList<CodeEditorInlayHint> extensionHints = [];
        try
        {
            using var extCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            extCts.CancelAfter(lspTimeoutMs);
            extensionHints = await owner.QueryExtensionInlayHintsAndDecorationsAsync(document, range, extCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch
        {
            extensionHints = [];
        }

        if (rawHints.Count == 0 && debugEntries.Count == 0 && extensionHints.Count == 0)
            return [];

        int lineCount = Math.Max(1, document.LineCount);
        var mapped = new List<CodeEditorInlayHint>(rawHints.Count + debugEntries.Count + extensionHints.Count);
        for (int i = 0; i < rawHints.Count; i++)
        {
            var hint = rawHints[i];
            if (hint is null || string.IsNullOrEmpty(hint.Label))
                continue;

            int lineNumber = Math.Clamp(hint.Position.Line + 1, 1, lineCount);
            int maxColumn = Math.Max(1, document.GetLineMaxColumn(lineNumber));
            int column = Math.Clamp(hint.Position.Character + 1, 1, maxColumn);

            var kind = hint.Kind switch
            {
                1 => CodeEditorInlayHintKind.Type,
                2 => CodeEditorInlayHintKind.Parameter,
                _ => CodeEditorInlayHintKind.Other,
            };

            mapped.Add(new CodeEditorInlayHint(
                Position: new TextPosition(lineNumber, column),
                Label: hint.Label,
                Kind: kind,
                PaddingLeft: hint.PaddingLeft,
                PaddingRight: hint.PaddingRight,
                Tooltip: string.IsNullOrWhiteSpace(hint.Tooltip) ? null : hint.Tooltip));
        }

        int rangeStartLine = Math.Min(range.StartLineNumber, range.EndLineNumber);
        int rangeEndLine = Math.Max(range.StartLineNumber, range.EndLineNumber);
        for (int i = 0; i < debugEntries.Count; i++)
        {
            var entry = debugEntries[i];
            if (entry is null || string.IsNullOrWhiteSpace(entry.Text))
                continue;

            int lineNumber = Math.Clamp(entry.LineNumber, 1, lineCount);
            if (lineNumber < rangeStartLine || lineNumber > rangeEndLine)
                continue;

            int col = Math.Max(1, document.GetLineMaxColumn(lineNumber));
            var displayText = FormatDebugInlineValueDisplayText(entry.Text);
            if (displayText.Length == 0)
                continue;

            mapped.Add(new CodeEditorInlayHint(
                Position: new TextPosition(lineNumber, col),
                Label: "  " + displayText,
                Kind: CodeEditorInlayHintKind.Other,
                PaddingLeft: true,
                PaddingRight: false,
                Tooltip: entry.Text));
        }

        for (int i = 0; i < extensionHints.Count; i++)
            mapped.Add(extensionHints[i]);

        return mapped;
    }

    private static string FormatDebugInlineValueDisplayText(string text)
    {
        var normalized = text.Trim();
        if (normalized.IndexOfAny(['\r', '\n']) >= 0)
        {
            normalized = normalized
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
        }

        if (normalized.Length <= MaxDebugInlineValueDisplayLength)
            return normalized;

        int cutLength = MaxDebugInlineValueDisplayLength - 3;
        if (cutLength > 0 && char.IsHighSurrogate(normalized[cutLength - 1]))
            cutLength--;
        return string.Concat(normalized.AsSpan(0, cutLength), "...");
    }

    internal void NotifyChanged()
    {
        if (!IsDisposed)
            Changed?.Invoke();
    }

    private void OnDebugInlineValuesChanged()
    {
        if (!IsDisposed)
            Changed?.Invoke();
    }

    private void OnOwnerConfigurationChanged(ConfigurationChangeEvent change)
    {
        if (IsDisposed)
            return;

        if (change.AffectedKeys.Count == 0 ||
            change.AffectsConfiguration(InlayHintsEnabledSettingKey) ||
            change.AffectsConfiguration("editor.inlayHints") ||
            change.AffectsConfiguration("awacode.csharp") ||
            change.AffectsConfiguration("csharp") ||
            change.AffectsConfiguration(DebugInlineValuesSettingKey))
        {
            Changed?.Invoke();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        owner.ConfigurationChanged -= OnOwnerConfigurationChanged;
        owner.DebugInlineValuesChanged -= OnDebugInlineValuesChanged;
        owner.ExtensionDecorationsOrFeaturesChanged -= OnDebugInlineValuesChanged;
        Changed = null;
    }
}

/// <summary>
/// Dual-engine <see cref="ICodeEditorSignatureHelpProvider"/> (Parameter Hints): queries real LSP
/// <c>textDocument/signatureHelp</c> first with a bounded timeout, then falls back instantaneously to
/// local/open-document method, function, and constructor signature analysis.
/// </summary>
internal sealed class WorkspaceSignatureHelpProvider : ICodeEditorSignatureHelpProvider
{
    public const int DefaultLspTimeoutMs = 1200;

    private static readonly string[] DefaultTriggerCharacters = ["(", ","];
    private static readonly string[] DefaultRetriggerCharacters = [",", ")"];

    private static readonly FrozenSet<string> NonCallableKeywords = new[]
    {
        "if", "else", "elif", "for", "foreach", "while", "do", "switch", "case",
        "catch", "except", "finally", "lock", "using", "with", "return", "yield",
        "throw", "typeof", "sizeof", "nameof", "default", "fixed", "checked",
        "unchecked", "when", "await", "new", "delete", "in", "is", "as", "and", "or", "not",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> NonCallableKeywordsLookup =
        NonCallableKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> StatementStarterKeywords = new[]
    {
        "return", "await", "throw", "new", "yield", "case", "typeof", "nameof", "sizeof",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> StatementStarterKeywordsLookup =
        StatementStarterKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private readonly Workbench owner;
    private readonly int lspTimeoutMs;
    private readonly Func<Uri, int, int, string?, CancellationToken, Task<LanguageClientSignatureHelp?>>? lspQueryOverride;

    public WorkspaceSignatureHelpProvider(
        Workbench owner,
        int lspTimeoutMs = DefaultLspTimeoutMs,
        Func<Uri, int, int, string?, CancellationToken, Task<LanguageClientSignatureHelp?>>? lspQueryOverride = null)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.lspTimeoutMs = Math.Max(100, lspTimeoutMs);
        this.lspQueryOverride = lspQueryOverride;
    }

    public IReadOnlyList<string>? TriggerCharacters => DefaultTriggerCharacters;

    public IReadOnlyList<string>? RetriggerCharacters => DefaultRetriggerCharacters;

    public async ValueTask<CodeEditorSignatureHelp?> ProvideSignatureHelpAsync(
        EditorDocument document,
        TextPosition position,
        string? triggerCharacter,
        bool isRetrigger,
        CancellationToken cancellationToken)
    {
        if (document.IsDisposed || cancellationToken.IsCancellationRequested)
            return null;

        // 1. Try real LSP textDocument/signatureHelp first (bounded timeout) WITHOUT snapshotting open documents.
        // Resume on caller's SynchronizationContext so any local fallback reads open sessions safely on UI thread.
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(lspTimeoutMs);
            var lspHelp = lspQueryOverride is not null
                ? await lspQueryOverride(
                    document.Resource,
                    position.LineNumber,
                    position.Column,
                    triggerCharacter,
                    timeoutCts.Token)
                : await owner.RequestLspSignatureHelpAsync(
                    document.Resource,
                    position.LineNumber,
                    position.Column,
                    triggerCharacter,
                    timeoutCts.Token);

            if (lspHelp is { Signatures.Count: > 0 })
                return MapLspSignatureHelp(lspHelp);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Bounded LSP timeout expired: fall through cleanly to instant local analysis.
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // Non-fatal LSP error: fall through to instant local analysis.
        }

        if (document.IsDisposed || cancellationToken.IsCancellationRequested)
            return null;

        // 2. Lazily snapshot current & compatible open documents ONLY when LSP returned null/empty.
        return TryBuildLocalSignatureHelp(document, position, owner);
    }

    private static CodeEditorSignatureHelp MapLspSignatureHelp(LanguageClientSignatureHelp lspHelp)
    {
        var sigs = new List<CodeEditorSignatureInformation>(lspHelp.Signatures.Count);
        for (int i = 0; i < lspHelp.Signatures.Count; i++)
        {
            var s = lspHelp.Signatures[i];
            if (string.IsNullOrWhiteSpace(s.Label))
                continue;

            CodeEditorParameterInformation[]? parameters = null;
            if (s.Parameters is { Count: > 0 })
            {
                parameters = new CodeEditorParameterInformation[s.Parameters.Count];
                for (int p = 0; p < s.Parameters.Count; p++)
                    parameters[p] = new CodeEditorParameterInformation(s.Parameters[p]);
            }

            sigs.Add(new CodeEditorSignatureInformation(
                Label: s.Label,
                Documentation: string.IsNullOrWhiteSpace(s.Documentation) ? null : s.Documentation,
                Parameters: parameters));
        }

        if (sigs.Count == 0)
            return new CodeEditorSignatureHelp([]);

        int activeSig = Math.Clamp(lspHelp.ActiveSignature, 0, sigs.Count - 1);
        int paramCount = sigs[activeSig].Parameters?.Count ?? 0;
        int activeParam = paramCount == 0 ? 0 : Math.Clamp(lspHelp.ActiveParameter, 0, paramCount - 1);
        return new CodeEditorSignatureHelp(sigs, activeSig, activeParam);
    }

    internal static CodeEditorSignatureHelp? TryBuildLocalSignatureHelp(
        EditorDocument document,
        TextPosition position,
        Workbench owner)
    {
        if (document.IsDisposed)
            return null;

        if (!TryFindEnclosingCall(document, position, out var calleeName, out int activeParameterIndex, out bool isConstructorCall))
            return null;

        var languageId = document.LanguageId ?? string.Empty;
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);
        var collected = new List<CodeEditorSignatureInformation>(4);

        // Search current document first.
        var currentText = document.GetText();
        CollectCallableSignaturesFromText(currentText, calleeName, languageId, isConstructorCall, seenLabels, collected);

        // Also scan other open documents lazily (skip large/incompatible files before materializing GetText()).
        bool targetIsPython = IsPythonLanguage(languageId);
        bool targetIsJsTs = IsJsTsLanguage(languageId);
        var openSessions = owner.GetAllOpenSessionsCore();
        int scannedOthers = 0;
        for (int i = 0; i < openSessions.Count && scannedOthers < 20; i++)
        {
            var session = openSessions[i];
            if (session.IsDisposed || session.Buffer.IsDisposed || ReferenceEquals(session.Buffer, document))
                continue;
            if (session.Document.IsLargeFileReadOnly || session.Document.TextLength == 0 || session.Document.TextLength > 512 * 1024)
                continue;

            var otherLang = session.Buffer.LanguageId ?? languageId;
            if (IsPythonLanguage(otherLang) != targetIsPython || IsJsTsLanguage(otherLang) != targetIsJsTs)
                continue;

            var otherText = session.Buffer.GetText();
            if (otherText.Length == 0 || otherText.Length > 512 * 1024)
                continue;

            scannedOthers++;
            if (!otherText.Contains(calleeName, StringComparison.Ordinal))
                continue;

            CollectCallableSignaturesFromText(
                otherText,
                calleeName,
                otherLang,
                isConstructorCall,
                seenLabels,
                collected);
        }

        if (collected.Count == 0)
            return null;

        // Pick best matching overload for the current argument index.
        int bestSigIndex = 0;
        for (int i = 0; i < collected.Count; i++)
        {
            var pCount = collected[i].Parameters?.Count ?? 0;
            if (activeParameterIndex < pCount)
            {
                bestSigIndex = i;
                break;
            }
            if (pCount > (collected[bestSigIndex].Parameters?.Count ?? 0))
                bestSigIndex = i;
        }

        int bestParamCount = collected[bestSigIndex].Parameters?.Count ?? 0;
        int clampedParam = bestParamCount == 0 ? 0 : Math.Clamp(activeParameterIndex, 0, bestParamCount - 1);
        return new CodeEditorSignatureHelp(collected, bestSigIndex, clampedParam);
    }

    internal static bool TryFindEnclosingCall(
        EditorDocument document,
        TextPosition position,
        out string calleeName,
        out int activeParameterIndex,
        out bool isConstructorCall)
    {
        calleeName = string.Empty;
        activeParameterIndex = 0;
        isConstructorCall = false;

        int lineCount = document.LineCount;
        if (lineCount <= 0 || position.LineNumber < 1 || position.LineNumber > lineCount)
            return false;

        int minLine = Math.Max(1, position.LineNumber - 32);
        var sb = new StringBuilder(512);
        for (int ln = minLine; ln <= position.LineNumber; ln++)
        {
            var line = document.GetLineContent(ln);
            if (ln == position.LineNumber)
            {
                int take = Math.Clamp(position.Column - 1, 0, line.Length);
                sb.Append(line, 0, take);
            }
            else
            {
                sb.Append(line);
                sb.Append('\n');
            }
        }

        var prefix = sb.ToString();
        if (prefix.Length == 0)
            return false;

        bool isPython = IsPythonLanguage(document.LanguageId);
        // Strip comments and string literal contents forward so backward scanning is exact and immune to quotes/comments.
        var masked = MaskStringsAndComments(prefix, isPython);

        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;
        int commaCount = 0;
        int openParenIndex = -1;

        scanLoop: for (int i = masked.Length - 1; i >= 0; i--)
        {
            char ch = masked[i];
            switch (ch)
            {
                case ')':
                    parenDepth++;
                    break;
                case '(':
                    if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
                    {
                        openParenIndex = i;
                        break scanLoop;
                    }
                    if (parenDepth > 0)
                        parenDepth--;
                    break;
                case ']':
                    bracketDepth++;
                    break;
                case '[':
                    if (bracketDepth > 0)
                        bracketDepth--;
                    else
                        return false;
                    break;
                case '}':
                    braceDepth++;
                    break;
                case '{':
                    if (braceDepth > 0)
                        braceDepth--;
                    else
                        return false;
                    break;
                case ';':
                    if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
                        return false;
                    break;
                case ',':
                    if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
                        commaCount++;
                    break;
            }
        }

        if (openParenIndex < 0)
            return false;

        int idx = openParenIndex - 1;
        while (idx >= 0 && char.IsWhiteSpace(masked[idx]))
            idx--;

        // Skip optional generic type arguments: Foo<int, string>(
        if (idx >= 0 && masked[idx] == '>')
        {
            int angleDepth = 1;
            idx--;
            while (idx >= 0 && angleDepth > 0)
            {
                char c = masked[idx];
                if (c == '>') angleDepth++;
                else if (c == '<') angleDepth--;
                else if (c == ';' || c == '{' || c == '}') return false;
                idx--;
            }
            while (idx >= 0 && char.IsWhiteSpace(masked[idx]))
                idx--;
        }

        if (idx < 0 || !IsIdentPart(prefix[idx]))
            return false;

        int nameEnd = idx + 1;
        while (idx >= 0 && IsIdentPart(prefix[idx]))
            idx--;

        int nameStart = idx + 1;
        if (nameStart >= nameEnd || !IsIdentStart(prefix[nameStart]))
            return false;

        var candidate = prefix.Substring(nameStart, nameEnd - nameStart);
        if (NonCallableKeywords.Contains(candidate))
            return false;

        // Check if preceded by `new ` (constructor invocation).
        int beforeIdent = nameStart - 1;
        while (beforeIdent >= 0 && char.IsWhiteSpace(prefix[beforeIdent]))
            beforeIdent--;
        if (beforeIdent >= 2 &&
            prefix[beforeIdent] == 'w' &&
            prefix[beforeIdent - 1] == 'e' &&
            prefix[beforeIdent - 2] == 'n' &&
            (beforeIdent - 3 < 0 || !IsIdentPart(prefix[beforeIdent - 3])))
        {
            isConstructorCall = true;
        }

        calleeName = candidate;
        activeParameterIndex = commaCount;
        return true;
    }

    private static string MaskStringsAndComments(string text, bool isPython)
    {
        var chars = text.ToCharArray();
        int i = 0;
        while (i < chars.Length)
        {
            char c = chars[i];
            if (!isPython && c == '/' && i + 1 < chars.Length && chars[i + 1] == '/')
            {
                while (i < chars.Length && chars[i] != '\n')
                    chars[i++] = ' ';
                continue;
            }

            if (!isPython && c == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
            {
                chars[i++] = ' ';
                chars[i++] = ' ';
                while (i < chars.Length)
                {
                    if (chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')
                    {
                        chars[i++] = ' ';
                        chars[i++] = ' ';
                        break;
                    }
                    if (chars[i] != '\n')
                        chars[i] = ' ';
                    i++;
                }
                continue;
            }

            if (isPython && c == '#')
            {
                while (i < chars.Length && chars[i] != '\n')
                    chars[i++] = ' ';
                continue;
            }

            if (c is '"' or '\'' or '`')
            {
                char quote = c;
                bool isVerbatim = !isPython && quote == '"' && i > 0 && chars[i - 1] == '@';
                bool isTriple = isPython && quote != '`' && i + 2 < chars.Length && chars[i + 1] == quote && chars[i + 2] == quote;
                chars[i++] = ' ';
                if (isTriple)
                {
                    chars[i++] = ' ';
                    chars[i++] = ' ';
                    while (i < chars.Length)
                    {
                        if (chars[i] == quote && i + 2 < chars.Length && chars[i + 1] == quote && chars[i + 2] == quote)
                        {
                            chars[i++] = ' ';
                            chars[i++] = ' ';
                            chars[i++] = ' ';
                            break;
                        }
                        if (chars[i] != '\n')
                            chars[i] = ' ';
                        i++;
                    }
                    continue;
                }

                while (i < chars.Length)
                {
                    if (chars[i] == '\n' && quote != '`' && !isVerbatim)
                        break;
                    if (!isVerbatim && chars[i] == '\\' && i + 1 < chars.Length)
                    {
                        chars[i++] = ' ';
                        if (chars[i] != '\n')
                            chars[i++] = ' ';
                        continue;
                    }
                    if (isVerbatim && chars[i] == '"' && i + 1 < chars.Length && chars[i + 1] == '"')
                    {
                        chars[i++] = ' ';
                        chars[i++] = ' ';
                        continue;
                    }
                    if (chars[i] == quote)
                    {
                        chars[i++] = ' ';
                        break;
                    }
                    if (chars[i] != '\n')
                        chars[i] = ' ';
                    i++;
                }
                continue;
            }

            i++;
        }

        return new string(chars);
    }

    private static void CollectCallableSignaturesFromText(
        string text,
        string calleeName,
        string languageId,
        bool isConstructorCall,
        HashSet<string> seenLabels,
        List<CodeEditorSignatureInformation> target)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(calleeName))
            return;
        if (!text.AsSpan().Contains(calleeName.AsSpan(), StringComparison.Ordinal))
            return;

        var normalized = text.IndexOf('\r') >= 0
            ? text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            : text;
        var lines = normalized.Split('\n');
        bool isPython = IsPythonLanguage(languageId);
        bool isTsJs = IsJsTsLanguage(languageId);

        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var rawLine = lines[lineIdx];
            if (!rawLine.Contains(calleeName, StringComparison.Ordinal))
                continue;

            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal) ||
                trimmed.StartsWith("/*", StringComparison.Ordinal) || trimmed.StartsWith("*", StringComparison.Ordinal) ||
                (isPython && trimmed.StartsWith('#')) ||
                trimmed.StartsWith("using ", StringComparison.Ordinal) ||
                trimmed.StartsWith("import ", StringComparison.Ordinal))
            {
                continue;
            }

            if (isPython)
            {
                TryParsePythonDef(lines, lineIdx, calleeName, seenLabels, target);
                continue;
            }

            if (isTsJs)
            {
                TryParseJsTsFunction(lines, lineIdx, calleeName, seenLabels, target);
                continue;
            }

            TryParseCLikeCallable(lines, lineIdx, calleeName, isConstructorCall, seenLabels, target);
        }
    }

    private static void TryParsePythonDef(
        string[] lines,
        int lineIdx,
        string calleeName,
        HashSet<string> seenLabels,
        List<CodeEditorSignatureInformation> target)
    {
        var trimmed = lines[lineIdx].TrimStart();
        ReadOnlySpan<char> rest;
        if (trimmed.StartsWith("async def ", StringComparison.Ordinal))
            rest = trimmed.AsSpan("async def ".Length);
        else if (trimmed.StartsWith("def ", StringComparison.Ordinal))
            rest = trimmed.AsSpan("def ".Length);
        else
            return;

        rest = rest.TrimStart();
        if (!rest.StartsWith(calleeName.AsSpan(), StringComparison.Ordinal))
            return;

        var afterName = rest.Slice(calleeName.Length).TrimStart();
        if (afterName.IsEmpty || afterName[0] != '(')
            return;

        if (!TryCaptureHeaderSignature(lines, lineIdx, out var combinedHeader, out int openParen, out int closeParen))
            return;

        var rawParams = combinedHeader.Substring(openParen + 1, closeParen - openParen - 1).Trim();
        var paramList = SplitParameters(rawParams);
        // Strip Python implicit self/cls first parameter for instance/class methods.
        if (paramList.Count > 0 &&
            (string.Equals(paramList[0], "self", StringComparison.Ordinal) ||
             string.Equals(paramList[0], "cls", StringComparison.Ordinal)))
        {
            paramList.RemoveAt(0);
        }

        // Extract optional return type annotation (`-> RetType`) before `:`.
        string returnSuffix = string.Empty;
        var afterClose = combinedHeader.AsSpan(closeParen + 1).Trim();
        int colonIdx = afterClose.IndexOf(':');
        if (colonIdx >= 0)
            afterClose = afterClose.Slice(0, colonIdx).Trim();
        if (afterClose.StartsWith("->", StringComparison.Ordinal))
            returnSuffix = " " + afterClose.ToString();

        var normalizedParams = string.Join(", ", paramList);
        var label = $"def {calleeName}({normalizedParams}){returnSuffix}";
        if (!seenLabels.Add(label))
            return;

        var doc = ExtractPythonDocstring(lines, lineIdx);
        target.Add(BuildSignatureInformation(label, doc, paramList));
    }

    private static void TryParseJsTsFunction(
        string[] lines,
        int lineIdx,
        string calleeName,
        HashSet<string> seenLabels,
        List<CodeEditorSignatureInformation> target)
    {
        var trimmed = lines[lineIdx].Trim();
        int namePos = FindIdentifierToken(trimmed, calleeName, 0);
        while (namePos >= 0)
        {
            var before = trimmed.AsSpan(0, namePos).TrimEnd();
            var after = trimmed.AsSpan(namePos + calleeName.Length).TrimStart();

            // Case A: `const foo = (a: number, b: string) =>`
            bool isArrowVar = false;
            if (!after.IsEmpty && after[0] == '=')
            {
                var rhs = after.Slice(1).TrimStart();
                if (rhs.StartsWith("async ", StringComparison.Ordinal))
                    rhs = rhs.Slice("async ".Length).TrimStart();
                if (!rhs.IsEmpty && rhs[0] == '(' &&
                    (before.EndsWith("const", StringComparison.Ordinal) ||
                     before.EndsWith("let", StringComparison.Ordinal) ||
                     before.EndsWith("var", StringComparison.Ordinal)))
                {
                    isArrowVar = true;
                }
            }

            // Skip optional generic `<T>` after name.
            if (!isArrowVar && !after.IsEmpty && after[0] == '<')
            {
                int closeAngle = FindMatchingDelimiter(after, '<', '>');
                if (closeAngle > 0)
                    after = after.Slice(closeAngle + 1).TrimStart();
            }

            bool isFuncDecl = !isArrowVar && !after.IsEmpty && after[0] == '(' &&
                (before.EndsWith("function", StringComparison.Ordinal) ||
                 before.EndsWith("function*", StringComparison.Ordinal) ||
                 LooksLikeJsTsMethodPrefix(before));

            if (isFuncDecl || isArrowVar)
            {
                if (TryCaptureHeaderSignature(lines, lineIdx, out var combinedHeader, out int openParen, out int closeParen))
                {
                    // Guard against call sites: require `{`, `=>`, or return type `: ...` / `function` keyword.
                    var tail = combinedHeader.AsSpan(closeParen + 1).Trim();
                    bool hasBodyOrDeclMarker =
                        before.EndsWith("function", StringComparison.Ordinal) ||
                        isArrowVar ||
                        tail.Contains('{') ||
                        tail.Contains("=>", StringComparison.Ordinal) ||
                        tail.StartsWith(":", StringComparison.Ordinal);

                    if (hasBodyOrDeclMarker)
                    {
                        var rawParams = combinedHeader.Substring(openParen + 1, closeParen - openParen - 1).Trim();
                        var paramList = SplitParameters(rawParams);
                        var returnPart = ExtractJsTsReturnAnnotation(tail);
                        var label = $"function {calleeName}({string.Join(", ", paramList)}){returnPart}";
                        if (seenLabels.Add(label))
                        {
                            var doc = ExtractLeadingDocComment(lines, lineIdx);
                            target.Add(BuildSignatureInformation(label, doc, paramList));
                        }
                        return;
                    }
                }
            }

            namePos = FindIdentifierToken(trimmed, calleeName, namePos + calleeName.Length);
        }
    }

    private static void TryParseCLikeCallable(
        string[] lines,
        int lineIdx,
        string calleeName,
        bool isConstructorCall,
        HashSet<string> seenLabels,
        List<CodeEditorSignatureInformation> target)
    {
        var trimmed = lines[lineIdx].Trim();
        int namePos = FindIdentifierToken(trimmed, calleeName, 0);
        while (namePos >= 0)
        {
            var before = trimmed.AsSpan(0, namePos).TrimEnd();
            var after = trimmed.AsSpan(namePos + calleeName.Length).TrimStart();

            // Skip generic type parameter list `<T, U>` on declaration.
            string genericSuffix = string.Empty;
            if (!after.IsEmpty && after[0] == '<')
            {
                int closeAngle = FindMatchingDelimiter(after, '<', '>');
                if (closeAngle > 0)
                {
                    genericSuffix = after.Slice(0, closeAngle + 1).ToString();
                    after = after.Slice(closeAngle + 1).TrimStart();
                }
            }

            if (!after.IsEmpty && after[0] == '(' && LooksLikeCLikeDeclarationPrefix(before, isConstructorCall))
            {
                if (TryCaptureHeaderSignature(lines, lineIdx, out var combinedHeader, out int openParen, out int closeParen))
                {
                    var tail = combinedHeader.AsSpan(closeParen + 1).Trim();
                    if (LooksLikeCLikeDeclarationSuffix(lines, lineIdx, before, tail))
                    {
                        var rawParams = combinedHeader.Substring(openParen + 1, closeParen - openParen - 1).Trim();
                        var paramList = SplitParameters(rawParams);

                        // Clean compact signature label: `<prefix> <name><generics>(<params>)`
                        var prefixText = NormalizeWhitespace(before.ToString());
                        var normalizedParams = string.Join(", ", paramList);
                        var label = string.IsNullOrEmpty(prefixText)
                            ? $"{calleeName}{genericSuffix}({normalizedParams})"
                            : $"{prefixText} {calleeName}{genericSuffix}({normalizedParams})";

                        if (seenLabels.Add(label))
                        {
                            var doc = ExtractLeadingDocComment(lines, lineIdx);
                            target.Add(BuildSignatureInformation(label, doc, paramList));
                        }
                        return;
                    }
                }
            }

            namePos = FindIdentifierToken(trimmed, calleeName, namePos + calleeName.Length);
        }
    }

    private static bool LooksLikeJsTsMethodPrefix(ReadOnlySpan<char> before)
    {
        if (before.IsEmpty)
            return true;

        char last = before[^1];
        if (last is '=' or '.' or '(' or ',' or '+' or '-' or '*' or '/' or '?' or ':' or '&' or '|' or '!' or '>')
            return false;

        var lastWord = ExtractTrailingWordSpan(before);
        if (StatementStarterKeywordsLookup.Contains(lastWord) || NonCallableKeywordsLookup.Contains(lastWord))
            return false;

        return true;
    }

    private static bool LooksLikeCLikeDeclarationPrefix(ReadOnlySpan<char> before, bool isConstructorCall)
    {
        if (before.IsEmpty)
            return false; // Bare `Foo(...)` with no return type or modifier is almost always a call site!

        char last = before[^1];
        // Reject call-site prefixes like `var x = Foo(`, `obj.Foo(`, `a + Foo(`, `Foo(Bar(`.
        if (last is '=' or '.' or '(' or ',' or '+' or '-' or '*' or '/' or '&' or '|' or '!' or ';')
            return false;

        var lastWord = ExtractTrailingWordSpan(before);
        if (!lastWord.IsEmpty && (StatementStarterKeywordsLookup.Contains(lastWord) || NonCallableKeywordsLookup.Contains(lastWord)))
            return false;

        // `fn name(` (Rust), `func ... name(` (Go), `class/record/struct name(` (C# primary ctor),
        // `public/private/protected/internal ... Type name(` or `public TypeName(`.
        if (isConstructorCall)
        {
            return true;
        }

        // Must end with a type/modifier identifier, `>`, `]`, `?`, `*`, `)` (Go receiver), or `::` (C++).
        return IsIdentPart(last) || last is '>' or ']' or '?' or '*' or ')' or ':';
    }

    private static bool LooksLikeCLikeDeclarationSuffix(
        string[] lines,
        int lineIdx,
        ReadOnlySpan<char> before,
        ReadOnlySpan<char> tail)
    {
        if (tail.StartsWith("{", StringComparison.Ordinal) ||
            tail.StartsWith("=>", StringComparison.Ordinal) ||
            tail.StartsWith("where ", StringComparison.Ordinal) ||
            tail.StartsWith("->", StringComparison.Ordinal) || // Rust / C++ trailing return
            tail.StartsWith(":", StringComparison.Ordinal)) // C# ctor `: base(...)` / `: this(...)` or C++ init list
        {
            return true;
        }

        if (tail.IsEmpty)
        {
            // Next non-empty line often starts with `{`, `where`, `=>`, or `:` in Allman-style C# / C++.
            for (int next = lineIdx + 1; next < Math.Min(lines.Length, lineIdx + 12); next++)
            {
                var nextTrim = lines[next].Trim();
                if (nextTrim.Length == 0)
                    continue;
                return nextTrim.StartsWith('{') ||
                       nextTrim.StartsWith("=>", StringComparison.Ordinal) ||
                       nextTrim.StartsWith("where ", StringComparison.Ordinal) ||
                       nextTrim.StartsWith(':');
            }
            return false;
        }

        // Interface / abstract / extern / partial / record primary constructor ending with `;`
        if (tail.StartsWith(";", StringComparison.Ordinal))
        {
            var beforeStr = before.ToString();
            return beforeStr.Contains("record ", StringComparison.Ordinal) ||
                   beforeStr.Contains("abstract ", StringComparison.Ordinal) ||
                   beforeStr.Contains("extern ", StringComparison.Ordinal) ||
                   beforeStr.Contains("partial ", StringComparison.Ordinal) ||
                   beforeStr.Contains("virtual ", StringComparison.Ordinal) ||
                   beforeStr.Contains("public ", StringComparison.Ordinal) ||
                   beforeStr.Contains("internal ", StringComparison.Ordinal) ||
                   beforeStr.Contains("protected ", StringComparison.Ordinal);
        }

        // Go return type after `)`: e.g. `func Foo(a int) error {`
        if (before.Contains("func", StringComparison.Ordinal) && tail.Contains('{'))
            return true;

        return false;
    }

    private static bool TryCaptureHeaderSignature(
        string[] lines,
        int startLineIdx,
        out string combined,
        out int openParenIndex,
        out int closeParenIndex)
    {
        combined = string.Empty;
        openParenIndex = -1;
        closeParenIndex = -1;

        var sb = new StringBuilder(160);
        int depth = 0;
        bool started = false;
        int maxLine = Math.Min(lines.Length - 1, startLineIdx + 10);

        for (int ln = startLineIdx; ln <= maxLine; ln++)
        {
            var piece = lines[ln].Trim();
            if (sb.Length > 0)
                sb.Append(' ');

            int baseOffset = sb.Length;
            sb.Append(piece);

            for (int i = 0; i < piece.Length; i++)
            {
                char ch = piece[i];
                if (ch == '(')
                {
                    if (!started)
                    {
                        started = true;
                        openParenIndex = baseOffset + i;
                    }
                    depth++;
                }
                else if (ch == ')' && started)
                {
                    depth--;
                    if (depth == 0)
                    {
                        closeParenIndex = baseOffset + i;
                        combined = sb.ToString();
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static List<string> SplitParameters(string rawParams)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(rawParams))
            return result;

        int paren = 0;
        int angle = 0;
        int bracket = 0;
        int brace = 0;
        char quote = '\0';
        int start = 0;

        for (int i = 0; i < rawParams.Length; i++)
        {
            char c = rawParams[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < rawParams.Length)
                {
                    i++;
                    continue;
                }
                if (c == quote)
                    quote = '\0';
                continue;
            }

            switch (c)
            {
                case '"':
                case '\'':
                case '`':
                    quote = c;
                    break;
                case '(':
                    paren++;
                    break;
                case ')':
                    if (paren > 0) paren--;
                    break;
                case '<':
                    angle++;
                    break;
                case '>':
                    if (angle > 0) angle--;
                    break;
                case '[':
                    bracket++;
                    break;
                case ']':
                    if (bracket > 0) bracket--;
                    break;
                case '{':
                    brace++;
                    break;
                case '}':
                    if (brace > 0) brace--;
                    break;
                case ',':
                    if (paren == 0 && angle == 0 && bracket == 0 && brace == 0)
                    {
                        var segment = NormalizeWhitespace(rawParams.Substring(start, i - start));
                        if (segment.Length > 0)
                            result.Add(segment);
                        start = i + 1;
                    }
                    break;
            }
        }

        var tail = NormalizeWhitespace(rawParams.Substring(start));
        if (tail.Length > 0)
            result.Add(tail);

        return result;
    }

    private static CodeEditorSignatureInformation BuildSignatureInformation(
        string label,
        string? documentation,
        List<string> paramList)
    {
        var parameters = new CodeEditorParameterInformation[paramList.Count];
        for (int i = 0; i < paramList.Count; i++)
            parameters[i] = new CodeEditorParameterInformation(paramList[i]);

        return new CodeEditorSignatureInformation(
            Label: label,
            Documentation: string.IsNullOrWhiteSpace(documentation) ? null : documentation,
            Parameters: parameters);
    }

    private static string? ExtractLeadingDocComment(string[] lines, int declLineIdx)
    {
        if (declLineIdx <= 0)
            return null;

        int i = declLineIdx - 1;
        // Skip attributes / decorators right above the declaration.
        while (i >= 0)
        {
            var t = lines[i].Trim();
            if (t.Length == 0 || t.StartsWith('[') || t.StartsWith('@'))
            {
                i--;
                continue;
            }
            break;
        }

        if (i < 0)
            return null;

        var endTrim = lines[i].Trim();
        // XML doc comments (`///`)
        if (endTrim.StartsWith("///", StringComparison.Ordinal))
        {
            var docLines = new List<string>();
            while (i >= 0 && lines[i].TrimStart().StartsWith("///", StringComparison.Ordinal))
            {
                docLines.Add(lines[i].TrimStart().Substring(3).TrimStart());
                i--;
            }
            docLines.Reverse();
            return WorkspaceSymbolNavigationAnalyzer.FormatXmlDocToMarkdown(string.Join('\n', docLines));
        }

        // JSDoc / block doc comments (`/** ... */`)
        if (endTrim.EndsWith("*/", StringComparison.Ordinal))
        {
            var blockLines = new List<string>();
            while (i >= 0)
            {
                var lineTrim = lines[i].Trim();
                blockLines.Add(lineTrim);
                if (lineTrim.StartsWith("/**", StringComparison.Ordinal) || lineTrim.StartsWith("/*", StringComparison.Ordinal))
                    break;
                i--;
            }
            blockLines.Reverse();
            var sb = new StringBuilder();
            for (int b = 0; b < blockLines.Count; b++)
            {
                var s = blockLines[b]
                    .Replace("/**", string.Empty, StringComparison.Ordinal)
                    .Replace("/*", string.Empty, StringComparison.Ordinal)
                    .Replace("*/", string.Empty, StringComparison.Ordinal)
                    .TrimStart('*', ' ');
                if (s.Length > 0)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(s);
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        return null;
    }

    private static string? ExtractPythonDocstring(string[] lines, int defLineIdx)
    {
        int next = defLineIdx + 1;
        if (next >= lines.Length)
            return null;

        var trimmed = lines[next].Trim();
        string? delim = trimmed.StartsWith("\"\"\"", StringComparison.Ordinal) ? "\"\"\""
            : trimmed.StartsWith("'''", StringComparison.Ordinal) ? "'''"
            : null;
        if (delim is null)
            return null;

        var rest = trimmed.Substring(3);
        int endSameLine = rest.IndexOf(delim, StringComparison.Ordinal);
        if (endSameLine >= 0)
            return rest.Substring(0, endSameLine).Trim();

        var sb = new StringBuilder(rest.Trim());
        for (int i = next + 1; i < Math.Min(lines.Length, next + 12); i++)
        {
            var l = lines[i].Trim();
            int endIdx = l.IndexOf(delim, StringComparison.Ordinal);
            if (endIdx >= 0)
            {
                var piece = l.Substring(0, endIdx).Trim();
                if (piece.Length > 0)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(piece);
                }
                break;
            }
            if (l.Length > 0)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(l);
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static string ExtractJsTsReturnAnnotation(ReadOnlySpan<char> tail)
    {
        if (tail.IsEmpty || tail[0] != ':')
            return string.Empty;

        int end = tail.IndexOfAny('{', ';');
        int arrow = tail.IndexOf("=>", StringComparison.Ordinal);
        if (arrow >= 0 && (end < 0 || arrow < end))
            end = arrow;

        var slice = (end >= 0 ? tail.Slice(0, end) : tail).Trim();
        return slice.Length > 1 ? slice.ToString() : string.Empty;
    }

    private static int FindIdentifierToken(string text, string identifier, int startIndex)
    {
        int idx = startIndex;
        while (idx >= 0 && idx < text.Length)
        {
            int found = text.IndexOf(identifier, idx, StringComparison.Ordinal);
            if (found < 0)
                return -1;

            bool leftOk = found == 0 || !IsIdentPart(text[found - 1]);
            int end = found + identifier.Length;
            bool rightOk = end >= text.Length || !IsIdentPart(text[end]);
            if (leftOk && rightOk)
                return found;

            idx = found + 1;
        }
        return -1;
    }

    private static int FindMatchingDelimiter(ReadOnlySpan<char> span, char open, char close)
    {
        int depth = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] == open) depth++;
            else if (span[i] == close)
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static ReadOnlySpan<char> ExtractTrailingWordSpan(ReadOnlySpan<char> span)
    {
        int end = span.Length;
        while (end > 0 && char.IsWhiteSpace(span[end - 1]))
            end--;
        int start = end;
        while (start > 0 && IsIdentPart(span[start - 1]))
            start--;
        return start < end ? span.Slice(start, end - start) : ReadOnlySpan<char>.Empty;
    }

    private static string NormalizeWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length);
        bool prevWs = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsWhiteSpace(c))
            {
                if (!prevWs && sb.Length > 0)
                    sb.Append(' ');
                prevWs = true;
            }
            else
            {
                sb.Append(c);
                prevWs = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static bool IsPythonLanguage(string? languageId) =>
        string.Equals(languageId, "python", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(languageId, "py", StringComparison.OrdinalIgnoreCase);

    private static bool IsJsTsLanguage(string? languageId) =>
        string.Equals(languageId, "javascript", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(languageId, "javascriptreact", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(languageId, "typescript", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(languageId, "typescriptreact", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(languageId, "js", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(languageId, "ts", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_' || c == '$';

    private static bool IsIdentPart(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';
}
