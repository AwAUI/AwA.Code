using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop.LanguageFeatures;
using CoreTextRange = AwA.Code.Core.TextRange;
using TextRange = AwA.Arc.Editor.TextRange;

namespace AwA.Code.Desktop;

/// <summary>
/// Bridges Track 27B Extension Host capabilities (<c>MainThreadDiagnostics</c>,
/// <c>MainThreadLanguageFeatures</c>, and <c>MainThreadTextEditors</c> decorations) into
/// <see cref="Workbench"/>'s live <see cref="WorkspaceDiagnosticStore"/>, Problems panel,
/// editor squigglies, hover, definition, completions, CodeLens, inlay hints, code actions,
/// and document formatting pipelines.
/// </summary>
public sealed partial class Workbench
{
    private const string ExtensionDiagnosticProviderPrefix = "ext:";
    private int extensionLanguageBridgeInitialized;
    private long extensionDiagnosticPublishSequence;

    /// <summary>
    /// Raised when an extension updates text editor decorations or language feature registrations
    /// (e.g., Error Lens inline annotations, CodeLens, or Inlay Hints) so open editors refresh cleanly.
    /// </summary>
    internal event Action? ExtensionDecorationsOrFeaturesChanged;

    internal void InitializeExtensionLanguageBridge()
    {
        if (Interlocked.Exchange(ref extensionLanguageBridgeInitialized, 1) != 0)
            return;

        extensions.ExtensionDiagnosticsUpdated += OnExtensionDiagnosticsUpdated;
        extensions.ExtensionDiagnosticsCleared += OnExtensionDiagnosticsCleared;
        extensions.ExtensionDecorationsUpdated += OnExtensionDecorationsOrFeaturesUpdated;
        extensions.ExtensionLanguageFeaturesUpdated += OnExtensionDecorationsOrFeaturesUpdated;

        // Hydrate any diagnostics that arrived before the bridge attached.
        var existing = extensions.GetAllExtensionDiagnosticsSnapshot();
        foreach (var (owner, docs) in existing)
        {
            foreach (var (uri, markers) in docs)
                PublishExtensionDiagnosticsToStore(owner, uri, markers);
        }
    }

    internal void DetachExtensionLanguageBridgeOnTeardown()
    {
        if (Interlocked.Exchange(ref extensionLanguageBridgeInitialized, 0) == 0)
            return;

        extensions.ExtensionDiagnosticsUpdated -= OnExtensionDiagnosticsUpdated;
        extensions.ExtensionDiagnosticsCleared -= OnExtensionDiagnosticsCleared;
        extensions.ExtensionDecorationsUpdated -= OnExtensionDecorationsOrFeaturesUpdated;
        extensions.ExtensionLanguageFeaturesUpdated -= OnExtensionDecorationsOrFeaturesUpdated;
    }

    private void OnExtensionDiagnosticsUpdated(
        string owner,
        Uri documentUri,
        IReadOnlyList<ExtensionDiagnosticMarker> markers)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        PublishExtensionDiagnosticsToStore(owner, documentUri, markers);
    }

    private void OnExtensionDiagnosticsCleared(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner))
            return;

        var providerId = FormatExtensionDiagnosticProviderId(owner);
        DiagnosticStore.ClearProvider(providerId);
    }

    private void OnExtensionDecorationsOrFeaturesUpdated()
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        ExtensionDecorationsOrFeaturesChanged?.Invoke();
    }

    private void PublishExtensionDiagnosticsToStore(
        string owner,
        Uri documentUri,
        IReadOnlyList<ExtensionDiagnosticMarker> markers)
    {
        if (string.IsNullOrWhiteSpace(owner) || documentUri is null)
            return;

        var providerId = FormatExtensionDiagnosticProviderId(owner);
        var gen = Interlocked.Increment(ref extensionDiagnosticPublishSequence);
        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        int? docVersion = session is { IsDisposed: false } ? session.Buffer.Version : null;

        WorkspaceDiagnosticEntry[] entries;
        if (markers.Count == 0)
        {
            entries = [];
        }
        else
        {
            entries = new WorkspaceDiagnosticEntry[markers.Count];
            for (int i = 0; i < markers.Count; i++)
            {
                var m = markers[i];
                var severity = m.Severity switch
                {
                    ExtensionDiagnosticSeverity.Error => WorkspaceDiagnosticSeverity.Error,
                    ExtensionDiagnosticSeverity.Warning => WorkspaceDiagnosticSeverity.Warning,
                    ExtensionDiagnosticSeverity.Info => WorkspaceDiagnosticSeverity.Information,
                    _ => WorkspaceDiagnosticSeverity.Hint,
                };
                int startLine = Math.Max(1, m.StartLineNumber);
                int startCol = Math.Max(1, m.StartColumn);
                int endLine = Math.Max(startLine, m.EndLineNumber);
                int endCol = endLine == startLine ? Math.Max(startCol, m.EndColumn) : Math.Max(1, m.EndColumn);

                entries[i] = new WorkspaceDiagnosticEntry(
                    StartLineNumber: startLine,
                    StartColumn: startCol,
                    EndLineNumber: endLine,
                    EndColumn: endCol,
                    Severity: severity,
                    Message: m.Message ?? string.Empty,
                    Source: string.IsNullOrWhiteSpace(m.Source) ? owner : m.Source,
                    Code: m.Code);
            }
        }

        DiagnosticStore.Publish(providerId, gen, documentUri, docVersion, entries);
    }

    internal static string FormatExtensionDiagnosticProviderId(string owner) =>
        owner.StartsWith(ExtensionDiagnosticProviderPrefix, StringComparison.Ordinal)
            ? owner
            : ExtensionDiagnosticProviderPrefix + owner.Trim();

    internal async Task<WorkspaceHoverResult?> QueryExtensionHoverAndDecorationHoverAsync(
        Uri documentUri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || documentUri is null)
            return null;

        List<string>? markdownParts = null;
        TextRange? hoverRange = null;

        // 1. Collect matching TextEditorDecoration hover messages at the cursor/mouse position.
        var decorations = extensions.GetDocumentDecorations(documentUri);
        for (int i = 0; i < decorations.Count; i++)
        {
            var range = decorations[i].Range;
            if (string.IsNullOrWhiteSpace(range.HoverMessage))
                continue;
            if (!IsPositionInsideDecorationRange(lineNumber, column, range))
                continue;

            markdownParts ??= [with(capacity: 4)];
            var trimmed = range.HoverMessage.Trim();
            if (!markdownParts.Contains(trimmed, StringComparer.Ordinal))
                markdownParts.Add(trimmed);
            hoverRange ??= new TextRange(
                Math.Max(1, range.StartLineNumber),
                Math.Max(1, range.StartColumn),
                Math.Max(1, range.EndLineNumber),
                Math.Max(1, range.EndColumn));
        }

        // 2. Query registered Extension Host hover providers when the host is running.
        if (extensions.HasLanguageFeatureHosts)
        {
            try
            {
                var extHover = await extensions.QueryExtensionHoverAsync(documentUri, languageId, lineNumber, column, ct)
                    .ConfigureAwait(false);
                if (extHover is { Contents.Count: > 0 })
                {
                    markdownParts ??= [with(capacity: extHover.Contents.Count + 2)];
                    for (int i = 0; i < extHover.Contents.Count; i++)
                    {
                        var part = extHover.Contents[i]?.Trim();
                        if (!string.IsNullOrWhiteSpace(part) && !markdownParts.Contains(part, StringComparer.Ordinal))
                            markdownParts.Add(part);
                    }

                    if (hoverRange is null && extHover.Range is { } r)
                    {
                        hoverRange = new TextRange(
                            Math.Max(1, r.StartLineNumber),
                            Math.Max(1, r.StartColumn),
                            Math.Max(1, r.EndLineNumber),
                            Math.Max(1, r.EndColumn));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore transient extension provider errors.
            }
        }

        if (markdownParts is null || markdownParts.Count == 0)
            return null;

        return new WorkspaceHoverResult(string.Join("\n\n", markdownParts), hoverRange, IsFromLsp: true);
    }

    internal async Task<IReadOnlyList<WorkspaceLocationLink>> QueryExtensionDefinitionsAsync(
        Uri documentUri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return [];

        try
        {
            var raw = await extensions.QueryExtensionDefinitionAsync(documentUri, languageId, lineNumber, column, ct)
                .ConfigureAwait(false);
            if (raw.Count == 0)
                return [];

            List<WorkspaceLocationLink> links = [with(capacity: raw.Count)];
            for (int i = 0; i < raw.Count; i++)
            {
                var loc = raw[i];
                var range = new TextRange(
                    Math.Max(1, loc.StartLineNumber),
                    Math.Max(1, loc.StartColumn),
                    Math.Max(1, loc.EndLineNumber),
                    Math.Max(1, loc.EndColumn));
                links.Add(new WorkspaceLocationLink(
                    TargetUri: loc.Uri,
                    TargetRange: range,
                    TargetSelectionRange: range,
                    OriginSelectionRange: null,
                    IsFromLsp: true));
            }
            return links;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal async Task<IReadOnlyList<CodeEditorCompletionItem>> QueryExtensionCompletionsAsync(
        Uri documentUri,
        string languageId,
        TextPosition position,
        TextRange replaceRange,
        string? triggerCharacter,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return [];

        try
        {
            var raw = await extensions.QueryExtensionCompletionsAsync(
                documentUri, languageId, position.LineNumber, position.Column, triggerCharacter, ct)
                .ConfigureAwait(false);
            if (raw.Count == 0)
                return [];

            List<CodeEditorCompletionItem> mapped = [with(capacity: raw.Count)];
            for (int i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                if (string.IsNullOrEmpty(item.Label))
                    continue;

                mapped.Add(new CodeEditorCompletionItem
                {
                    Label = item.Label,
                    InsertText = string.IsNullOrEmpty(item.InsertText) ? item.Label : item.InsertText,
                    Kind = MapExtensionCompletionKind(item.Kind),
                    Detail = item.Detail,
                    Documentation = item.Documentation,
                    FilterText = item.FilterText,
                    SortText = item.SortText,
                    Preselect = item.Preselect,
                    ReplaceRange = replaceRange,
                    IsSnippet = item.Kind == 27,
                    SourceTag = "extension",
                });
            }
            return mapped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal async Task<IReadOnlyList<CodeEditorCodeLens>> QueryExtensionCodeLensesAsync(
        Uri documentUri,
        string languageId,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return [];

        try
        {
            var raw = await extensions.QueryExtensionCodeLensesAsync(documentUri, languageId, ct)
                .ConfigureAwait(false);
            if (raw.Count == 0)
                return [];

            List<CodeEditorCodeLens> mapped = [with(capacity: raw.Count)];
            for (int i = 0; i < raw.Count; i++)
            {
                var lens = raw[i];
                if (string.IsNullOrWhiteSpace(lens.CommandTitle))
                    continue;

                var range = new TextRange(
                    Math.Max(1, lens.StartLineNumber),
                    Math.Max(1, lens.StartColumn),
                    Math.Max(1, lens.EndLineNumber),
                    Math.Max(1, lens.EndColumn));

                object?[]? args = ParseExtensionCommandArgumentsJson(lens.CommandArgumentsJson);
                mapped.Add(new CodeEditorCodeLens(
                    Range: range,
                    Command: new CodeEditorCommand(lens.CommandId ?? string.Empty, lens.CommandTitle!, args),
                    Id: $"ext-lens:{range.StartLineNumber}:{i}"));
            }
            return mapped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal async Task<IReadOnlyList<CodeEditorInlayHint>> QueryExtensionInlayHintsAndDecorationsAsync(
        EditorDocument document,
        TextRange range,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || document is null || document.IsDisposed)
            return [];

        var documentUri = document.Resource;
        int lineCount = Math.Max(1, document.LineCount);
        int rangeStartLine = Math.Min(range.StartLineNumber, range.EndLineNumber);
        int rangeEndLine = Math.Max(range.StartLineNumber, range.EndLineNumber);

        List<CodeEditorInlayHint>? results = null;

        // 1. Extension Host Inlay Hints providers.
        if (extensions.HasLanguageFeatureHosts)
        {
            try
            {
                var extHints = await extensions.QueryExtensionInlayHintsAsync(
                    documentUri,
                    document.LanguageId,
                    rangeStartLine,
                    Math.Max(1, range.StartColumn),
                    rangeEndLine,
                    Math.Max(1, range.EndColumn),
                    ct).ConfigureAwait(false);

                if (extHints.Count > 0)
                {
                    results = [with(capacity: extHints.Count + 4)];
                    for (int i = 0; i < extHints.Count; i++)
                    {
                        var h = extHints[i];
                        if (string.IsNullOrEmpty(h.Label))
                            continue;
                        int line = Math.Clamp(h.LineNumber, 1, lineCount);
                        int maxCol = Math.Max(1, document.GetLineMaxColumn(line));
                        int col = Math.Clamp(h.Column, 1, maxCol);
                        var kind = h.Kind switch
                        {
                            ExtensionInlayHintKind.Type => CodeEditorInlayHintKind.Type,
                            ExtensionInlayHintKind.Parameter => CodeEditorInlayHintKind.Parameter,
                            _ => CodeEditorInlayHintKind.Other,
                        };
                        results.Add(new CodeEditorInlayHint(
                            Position: new TextPosition(line, col),
                            Label: h.Label,
                            Kind: kind,
                            PaddingLeft: h.PaddingLeft,
                            PaddingRight: h.PaddingRight,
                            Tooltip: string.IsNullOrWhiteSpace(h.Tooltip) ? null : h.Tooltip));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore transient extension provider errors.
            }
        }

        // 2. TextEditorDecorationType inline attachments (Error Lens / GitLens / Tailwind style before/after contentText).
        var decorations = extensions.GetDocumentDecorations(documentUri);
        for (int i = 0; i < decorations.Count; i++)
        {
            var dec = decorations[i];
            var dr = dec.Range;

            if (!string.IsNullOrWhiteSpace(dr.Before?.ContentText))
            {
                int startLine = Math.Clamp(dr.StartLineNumber, 1, lineCount);
                if (startLine >= rangeStartLine && startLine <= rangeEndLine)
                {
                    int maxCol = Math.Max(1, document.GetLineMaxColumn(startLine));
                    int col = Math.Clamp(dr.StartColumn, 1, maxCol);
                    results ??= [with(capacity: 4)];
                    results.Add(new CodeEditorInlayHint(
                        Position: new TextPosition(startLine, col),
                        Label: dr.Before.ContentText!,
                        Kind: CodeEditorInlayHintKind.Other,
                        PaddingLeft: false,
                        PaddingRight: true,
                        Tooltip: string.IsNullOrWhiteSpace(dr.HoverMessage) ? null : dr.HoverMessage));
                }
            }

            if (!string.IsNullOrWhiteSpace(dr.After?.ContentText))
            {
                int endLine = Math.Clamp(dr.EndLineNumber, 1, lineCount);
                if (endLine >= rangeStartLine && endLine <= rangeEndLine)
                {
                    int maxCol = Math.Max(1, document.GetLineMaxColumn(endLine));
                    int col = dec.Options.IsWholeLine
                        ? maxCol
                        : Math.Clamp(dr.EndColumn, 1, maxCol);
                    results ??= [with(capacity: 4)];
                    results.Add(new CodeEditorInlayHint(
                        Position: new TextPosition(endLine, col),
                        Label: dr.After.ContentText!,
                        Kind: CodeEditorInlayHintKind.Other,
                        PaddingLeft: true,
                        PaddingRight: false,
                        Tooltip: string.IsNullOrWhiteSpace(dr.HoverMessage) ? null : dr.HoverMessage));
                }
            }
        }

        return results is not null ? results : Array.Empty<CodeEditorInlayHint>();
    }

    internal async Task<IReadOnlyList<LanguageClientCodeAction>> QueryExtensionCodeActionsAsync(
        Uri documentUri,
        string languageId,
        int startLine,
        int startColumn,
        int endLine,
        int endColumn,
        string? onlyKind,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return [];

        try
        {
            var raw = await extensions.QueryExtensionCodeActionsAsync(
                documentUri, languageId, startLine, startColumn, endLine, endColumn, ct).ConfigureAwait(false);
            if (raw.Count == 0)
                return [];

            List<LanguageClientCodeAction> mapped = [with(capacity: raw.Count)];
            for (int i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                if (string.IsNullOrWhiteSpace(item.Title))
                    continue;
                if (!string.IsNullOrWhiteSpace(onlyKind) &&
                    !string.IsNullOrWhiteSpace(item.Kind) &&
                    !item.Kind.StartsWith(onlyKind, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                LanguageClientWorkspaceEdit? edit = null;
                if (item.Edits is { Count: > 0 } extEdits)
                {
                    var grouped = new Dictionary<string, (Uri TargetUri, List<LanguageClientTextEdit> Edits)>(StringComparer.Ordinal);
                    for (int e = 0; e < extEdits.Count; e++)
                    {
                        var te = extEdits[e];
                        var targetUri = te.Uri ?? documentUri;
                        var key = WorkspaceEditTransactionCoordinator.CanonicalUriKey(targetUri);
                        if (!grouped.TryGetValue(key, out var bucket))
                        {
                            bucket = (targetUri, [with(capacity: 4)]);
                            grouped[key] = bucket;
                        }
                        bucket.Edits.Add(new LanguageClientTextEdit(
                            Math.Max(1, te.StartLineNumber),
                            Math.Max(1, te.StartColumn),
                            Math.Max(1, te.EndLineNumber),
                            Math.Max(1, te.EndColumn),
                            te.Text ?? string.Empty));
                    }

                    List<LanguageClientDocumentTextEdits> docEdits = [with(capacity: grouped.Count)];
                    foreach (var (_, bucket) in grouped)
                    {
                        docEdits.Add(new LanguageClientDocumentTextEdits(bucket.TargetUri, Version: null, bucket.Edits));
                    }
                    edit = new LanguageClientWorkspaceEdit(docEdits, []);
                }

                LanguageClientCommand? cmd = null;
                if (!string.IsNullOrWhiteSpace(item.CommandId))
                {
                    cmd = new LanguageClientCommand(
                        item.CommandId!,
                        item.CommandTitle ?? item.Title,
                        ParseExtensionCommandJsonElements(item.CommandArgumentsJson));
                }

                mapped.Add(new LanguageClientCodeAction(
                    Title: item.Title,
                    Kind: item.Kind,
                    IsPreferred: item.IsPreferred,
                    DisabledReason: item.DisabledReason,
                    Edit: edit,
                    Command: cmd,
                    NeedsResolve: false,
                    ResolveToken: "ext-code-action"));
            }

            return mapped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal bool HasExtensionDocumentFormattingProvider(Uri? documentUri, string languageId) =>
        !IsTeardownStarted &&
        WindowScope.IsActive &&
        documentUri is not null &&
        extensions.HasLanguageFeatureHosts &&
        extensions.HasLanguageFeatureProvider(ExtensionLanguageFeatureKind.DocumentFormatting, documentUri, languageId);

    internal async Task<IReadOnlyList<LanguageClientTextEdit>> QueryExtensionDocumentFormattingEditsAsync(
        Uri documentUri,
        string languageId,
        int tabSize,
        bool insertSpaces,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return [];

        try
        {
            var raw = await extensions.QueryExtensionDocumentFormattingEditsAsync(
                documentUri, languageId, tabSize, insertSpaces, ct).ConfigureAwait(false);
            if (raw.Count == 0)
                return [];

            var mapped = new LanguageClientTextEdit[raw.Count];
            for (int i = 0; i < raw.Count; i++)
            {
                var te = raw[i];
                mapped[i] = new LanguageClientTextEdit(
                    Math.Max(1, te.StartLineNumber),
                    Math.Max(1, te.StartColumn),
                    Math.Max(1, te.EndLineNumber),
                    Math.Max(1, te.EndColumn),
                    te.Text ?? string.Empty);
            }
            return mapped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal CodeEditorSemanticTokensLegend? ResolveExtensionSemanticTokensLegend(Uri? documentUri, string languageId)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || documentUri is null || !extensions.HasLanguageFeatureHosts)
            return null;

        var matches = extensions.GetMatchingLanguageFeatureRegistrations(
            ExtensionLanguageFeatureKind.DocumentSemanticTokens,
            documentUri,
            languageId);
        for (int i = 0; i < matches.Count; i++)
        {
            var legend = matches[i].SemanticTokensLegend;
            if (legend is null || legend.TokenTypes.Count == 0)
                continue;

            var mappedTypes = new string[legend.TokenTypes.Count];
            for (int t = 0; t < legend.TokenTypes.Count; t++)
                mappedTypes[t] = ResolveExtensionSemanticTokenType(legend.TokenTypes[t]);

            return new CodeEditorSemanticTokensLegend(mappedTypes, legend.TokenModifiers);
        }

        return null;
    }

    internal async Task<CodeEditorSemanticTokens?> QueryExtensionDocumentSemanticTokensForEditorAsync(
        Uri documentUri,
        string languageId,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return null;

        try
        {
            var result = await extensions.QueryExtensionDocumentSemanticTokensAsync(
                documentUri,
                languageId,
                ResolveExtensionSemanticTokenType,
                ct).ConfigureAwait(false);
            if (result is null || result.Data.Length < 5)
                return null;

            return new CodeEditorSemanticTokens(result.Data, result.ResultId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal async Task<IReadOnlyList<LanguageClientLocation>> QueryExtensionTypeDefinitionLocationsAsync(
        Uri documentUri, string languageId, int lineNumber, int column, CancellationToken ct = default) =>
        await QueryExtensionLocationFeatureAsync(
            documentUri,
            (u, token) => extensions.QueryExtensionTypeDefinitionAsync(u, languageId, lineNumber, column, token),
            ct).ConfigureAwait(false);

    internal async Task<IReadOnlyList<LanguageClientLocation>> QueryExtensionImplementationLocationsAsync(
        Uri documentUri, string languageId, int lineNumber, int column, CancellationToken ct = default) =>
        await QueryExtensionLocationFeatureAsync(
            documentUri,
            (u, token) => extensions.QueryExtensionImplementationAsync(u, languageId, lineNumber, column, token),
            ct).ConfigureAwait(false);

    internal async Task<IReadOnlyList<LanguageClientLocation>> QueryExtensionDeclarationLocationsAsync(
        Uri documentUri, string languageId, int lineNumber, int column, CancellationToken ct = default) =>
        await QueryExtensionLocationFeatureAsync(
            documentUri,
            (u, token) => extensions.QueryExtensionDeclarationAsync(u, languageId, lineNumber, column, token),
            ct).ConfigureAwait(false);

    internal async Task<IReadOnlyList<LanguageClientLocation>> QueryExtensionReferencesLocationsAsync(
        Uri documentUri, string languageId, int lineNumber, int column, bool includeDeclaration, CancellationToken ct = default) =>
        await QueryExtensionLocationFeatureAsync(
            documentUri,
            (u, token) => extensions.QueryExtensionReferencesAsync(u, languageId, lineNumber, column, includeDeclaration, token),
            ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<LanguageClientLocation>> QueryExtensionLocationFeatureAsync(
        Uri documentUri,
        Func<Uri, CancellationToken, Task<IReadOnlyList<ExtensionLocationItem>>> query,
        CancellationToken ct)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return [];

        try
        {
            var raw = await query(documentUri, ct).ConfigureAwait(false);
            if (raw.Count == 0)
                return [];

            var mapped = new LanguageClientLocation[raw.Count];
            for (int i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                mapped[i] = new LanguageClientLocation(
                    item.Uri,
                    Math.Max(1, item.StartLineNumber),
                    Math.Max(1, item.StartColumn),
                    Math.Max(1, item.EndLineNumber),
                    Math.Max(1, item.EndColumn));
            }
            return mapped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal async Task<IReadOnlyList<LanguageClientDocumentSymbol>> QueryExtensionDocumentSymbolsAsync(
        Uri documentUri,
        string languageId,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return [];

        try
        {
            var raw = await extensions.QueryExtensionDocumentSymbolsAsync(documentUri, languageId, ct).ConfigureAwait(false);
            if (raw.Count == 0)
                return [];
            return MapExtensionDocumentSymbols(raw);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    private static IReadOnlyList<LanguageClientDocumentSymbol> MapExtensionDocumentSymbols(
        IReadOnlyList<ExtensionDocumentSymbolItem> items)
    {
        if (items.Count == 0)
            return [];

        var mapped = new LanguageClientDocumentSymbol[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var s = items[i];
            mapped[i] = new LanguageClientDocumentSymbol(
                s.Name,
                s.Detail,
                s.Kind,
                s.StartLineNumber,
                s.StartColumn,
                s.EndLineNumber,
                s.EndColumn,
                s.SelectionStartLineNumber,
                s.SelectionStartColumn,
                s.SelectionEndLineNumber,
                s.SelectionEndColumn,
                MapExtensionDocumentSymbols(s.Children));
        }
        return mapped;
    }

    internal async Task<LanguageClientSignatureHelp?> QueryExtensionSignatureHelpAsync(
        Uri documentUri,
        string languageId,
        int lineNumber,
        int column,
        string? triggerCharacter,
        CancellationToken ct = default)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || !extensions.HasLanguageFeatureHosts || documentUri is null)
            return null;

        try
        {
            var raw = await extensions.QueryExtensionSignatureHelpAsync(
                documentUri, languageId, lineNumber, column, triggerCharacter, ct).ConfigureAwait(false);
            if (raw is null || raw.Signatures.Count == 0)
                return null;

            var sigs = new LanguageClientSignatureInformation[raw.Signatures.Count];
            for (int i = 0; i < raw.Signatures.Count; i++)
            {
                var s = raw.Signatures[i];
                sigs[i] = new LanguageClientSignatureInformation(s.Label, s.Documentation, s.Parameters);
            }
            return new LanguageClientSignatureHelp(sigs, raw.ActiveSignature, raw.ActiveParameter);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal bool HasExtensionRenameProvider(Uri? documentUri, string languageId) =>
        !IsTeardownStarted &&
        WindowScope.IsActive &&
        documentUri is not null &&
        extensions.HasLanguageFeatureHosts &&
        extensions.HasLanguageFeatureProvider(ExtensionLanguageFeatureKind.Rename, documentUri, languageId);

    internal async Task<LanguageClientPrepareRenameResult?> QueryExtensionPrepareRenameAsync(
        Uri documentUri,
        string languageId,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        if (!HasExtensionRenameProvider(documentUri, languageId))
            return null;

        try
        {
            var raw = await extensions.QueryExtensionPrepareRenameAsync(
                documentUri, languageId, lineNumber, column, ct).ConfigureAwait(false);
            if (raw is null)
                return null;

            return new LanguageClientPrepareRenameResult(
                CanRename: raw.CanRename,
                StartLineNumber: raw.StartLineNumber,
                StartColumn: raw.StartColumn,
                EndLineNumber: raw.EndLineNumber,
                EndColumn: raw.EndColumn,
                Placeholder: raw.Placeholder ?? string.Empty,
                RejectReason: raw.RejectReason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal async Task<LanguageClientRenameResult?> QueryExtensionRenameAsync(
        Uri documentUri,
        string languageId,
        int lineNumber,
        int column,
        string newName,
        CancellationToken ct = default)
    {
        if (!HasExtensionRenameProvider(documentUri, languageId))
            return null;

        try
        {
            var raw = await extensions.QueryExtensionRenameEditsAsync(
                documentUri, languageId, lineNumber, column, newName, ct).ConfigureAwait(false);
            if (raw is null)
                return null;

            if (!string.IsNullOrWhiteSpace(raw.RejectReason))
                return new LanguageClientRenameResult(Edit: null, RejectReason: raw.RejectReason);

            if (raw.Edits.Count == 0)
                return null;

            var byUri = new Dictionary<Uri, List<LanguageClientTextEdit>>();
            for (int i = 0; i < raw.Edits.Count; i++)
            {
                var te = raw.Edits[i];
                var targetUri = te.Uri ?? documentUri;
                if (!byUri.TryGetValue(targetUri, out var bucket))
                {
                    bucket = [];
                    byUri[targetUri] = bucket;
                }
                bucket.Add(new LanguageClientTextEdit(
                    Math.Max(1, te.StartLineNumber),
                    Math.Max(1, te.StartColumn),
                    Math.Max(1, te.EndLineNumber),
                    Math.Max(1, te.EndColumn),
                    te.Text ?? string.Empty));
            }

            List<LanguageClientDocumentTextEdits> docEdits = [with(capacity: byUri.Count)];
            foreach (var (targetUri, edits) in byUri)
            {
                var openSession = FindOpenSessionByCanonicalOrRealUri(targetUri);
                int? expectedVersion = openSession is { IsDisposed: false } ? openSession.Buffer.Version : null;
                docEdits.Add(new LanguageClientDocumentTextEdits(targetUri, expectedVersion, edits));
            }

            return new LanguageClientRenameResult(
                Edit: new LanguageClientWorkspaceEdit(docEdits, []),
                RejectReason: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPositionInsideDecorationRange(int lineNumber, int column, ExtensionDecorationRange range)
    {
        if (lineNumber < range.StartLineNumber || lineNumber > range.EndLineNumber)
            return false;
        if (lineNumber == range.StartLineNumber && column < range.StartColumn)
            return false;
        if (lineNumber == range.EndLineNumber && column > range.EndColumn)
            return false;
        return true;
    }

    private static CodeEditorCompletionKind MapExtensionCompletionKind(int kind) => kind switch
    {
        0 => CodeEditorCompletionKind.Method,
        1 => CodeEditorCompletionKind.Function,
        2 => CodeEditorCompletionKind.Constructor,
        3 => CodeEditorCompletionKind.Field,
        4 => CodeEditorCompletionKind.Variable,
        5 => CodeEditorCompletionKind.Class,
        6 => CodeEditorCompletionKind.Struct,
        7 => CodeEditorCompletionKind.Interface,
        8 => CodeEditorCompletionKind.Module,
        9 => CodeEditorCompletionKind.Property,
        10 => CodeEditorCompletionKind.Event,
        11 => CodeEditorCompletionKind.Operator,
        12 => CodeEditorCompletionKind.Unit,
        13 => CodeEditorCompletionKind.Value,
        14 => CodeEditorCompletionKind.Constant,
        15 => CodeEditorCompletionKind.Enum,
        16 => CodeEditorCompletionKind.EnumMember,
        17 => CodeEditorCompletionKind.Keyword,
        18 => CodeEditorCompletionKind.Text,
        19 => CodeEditorCompletionKind.Color,
        20 => CodeEditorCompletionKind.File,
        21 => CodeEditorCompletionKind.Reference,
        23 => CodeEditorCompletionKind.Folder,
        24 => CodeEditorCompletionKind.TypeParameter,
        27 => CodeEditorCompletionKind.Snippet,
        _ => CodeEditorCompletionKind.Text,
    };

    private static IReadOnlyList<JsonElement>? ParseExtensionCommandJsonElements(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            int len = doc.RootElement.GetArrayLength();
            if (len == 0)
                return null;

            var list = new JsonElement[len];
            int idx = 0;
            foreach (var elem in doc.RootElement.EnumerateArray())
                list[idx++] = elem.Clone();
            return list;
        }
        catch
        {
            return null;
        }
    }

    private static object?[]? ParseExtensionCommandArgumentsJson(string? argumentsJson)
    {
        var elements = ParseExtensionCommandJsonElements(argumentsJson);
        if (elements is null || elements.Count == 0)
            return null;

        var args = new object?[elements.Count];
        for (int i = 0; i < elements.Count; i++)
            args[i] = elements[i];
        return args;
    }
}
