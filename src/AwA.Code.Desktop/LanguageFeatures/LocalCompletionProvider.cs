using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core.Languages;
using AwA.Code.Core.Snippets;

namespace AwA.Code.Desktop.LanguageFeatures;

/// <summary>
/// Document-scoped offline completion provider backed by <see cref="LocalCompletionEngine"/>.
/// Produces language keywords and nearby document words tagged as <see cref="CodeEditorCompletionSources.Local"/>
/// with low-priority <c>SortText</c> so real LSP suggestions always rank ahead with intact type information.
/// </summary>
internal sealed class LocalCompletionProvider : ICodeEditorCompletionProvider
{
    public const string Id = "awacode.localCompletion";

    public static LocalCompletionProvider Instance { get; } = new();

    private LocalCompletionProvider()
    {
    }

    public string ProviderId => Id;

    public IReadOnlyList<string>? TriggerCharacters => null;

    public ValueTask<IReadOnlyList<CodeEditorCompletionItem>?> ProvideCompletionsAsync(
        EditorDocument document,
        CodeEditorCompletionContext context,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || document.IsDisposed || document.IsReadOnly)
        {
            return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(null);
        }

        if (context.TriggerKind == CodeEditorCompletionTriggerKind.TriggerCharacter)
        {
            return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(null);
        }

        int lineCount = document.LineCount;
        var request = new LocalCompletionRequest(
            LanguageId: context.LanguageId,
            WordPrefix: context.WordUntilPosition,
            CursorLineNumber: context.Position.LineNumber,
            CursorWordStartColumn: context.WordStartColumn,
            CursorColumn: context.Position.Column,
            IsTriggerCharacter: false,
            TriggerCharacter: context.TriggerCharacter,
            LineCount: lineCount,
            GetLine: lineNumber => document.IsDisposed ? string.Empty : document.GetLineContent(lineNumber));

        var candidates = LocalCompletionEngine.Compute(request);
        if (candidates.Count == 0)
        {
            return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(null);
        }

        var replaceRange = new TextRange(
            context.Position.LineNumber,
            context.WordStartColumn,
            context.Position.LineNumber,
            context.Position.Column);

        var items = new List<CodeEditorCompletionItem>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            items.Add(new CodeEditorCompletionItem
            {
                Label = c.Label,
                InsertText = c.InsertText,
                Kind = c.Kind == LocalCompletionCandidateKind.Keyword
                    ? CodeEditorCompletionKind.Keyword
                    : CodeEditorCompletionKind.Text,
                Detail = null,
                Documentation = null,
                SortText = c.SortText,
                FilterText = c.FilterText,
                Preselect = false,
                ReplaceRange = replaceRange,
                IsSnippet = false,
                SourceTag = CodeEditorCompletionSources.Local,
            });
        }

        return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(items);
    }
}

/// <summary>
/// Document-scoped snippet completion provider backed by <see cref="Workbench.GetSnippetsForLanguage"/>.
/// Emits multi-layer VS Code snippets (User &gt; Workspace &gt; Extension &gt; BuiltIn) with
/// <see cref="CodeEditorCompletionKind.Snippet"/> and <c>IsSnippet = true</c> so accepting an item expands
/// VS Code variables and enters interactive tab-stop mode cleanly.
/// </summary>
internal sealed class SnippetCompletionProvider : ICodeEditorCompletionProvider
{
    public const string Id = "awacode.snippets";

    private readonly Workbench owner;

    public SnippetCompletionProvider(Workbench owner)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public string ProviderId => Id;

    public IReadOnlyList<string>? TriggerCharacters => null;

    public ValueTask<IReadOnlyList<CodeEditorCompletionItem>?> ProvideCompletionsAsync(
        EditorDocument document,
        CodeEditorCompletionContext context,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || document.IsDisposed || document.IsReadOnly)
            return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(null);

        if (context.TriggerKind == CodeEditorCompletionTriggerKind.TriggerCharacter)
            return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(null);

        var snippets = owner.GetSnippetsForLanguage(context.LanguageId);
        if (snippets.Count == 0)
            return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(null);

        var word = context.WordUntilPosition ?? string.Empty;
        var varContext = Workbench.BuildSnippetVariableContext(document, context.Position.LineNumber);
        var replaceRange = new TextRange(
            context.Position.LineNumber,
            context.WordStartColumn,
            context.Position.LineNumber,
            context.Position.Column);

        var items = new List<CodeEditorCompletionItem>(snippets.Count);
        for (int i = 0; i < snippets.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(null);

            var snippet = snippets[i];
            if (snippet.Prefixes.Count == 0)
                continue;

            string? expandedBody = null;
            string? plainPreview = null;
            string? detail = null;
            var sourceSortTier = snippet.Source switch
            {
                SnippetSourceKind.User => "\uFFFF0_0_",
                SnippetSourceKind.Workspace => "\uFFFF0_1_",
                SnippetSourceKind.Extension => "\uFFFF1z_2_",
                _ => "\uFFFF1z_3_",
            };

            for (int p = 0; p < snippet.Prefixes.Count; p++)
            {
                var prefix = snippet.Prefixes[p];
                if (string.IsNullOrWhiteSpace(prefix))
                    continue;

                if (word.Length > 0 && !MatchesWordFilter(word, prefix))
                    continue;

                expandedBody ??= SnippetCatalogService.ExpandVariables(snippet.Body, varContext);
                plainPreview ??= SnippetCatalogService.StripPlaceholdersForPlainPreview(expandedBody);
                if (detail is null)
                {
                    var badge = Workbench.FormatSnippetSourceBadge(snippet.Source);
                    detail = string.IsNullOrWhiteSpace(snippet.Description)
                        ? $"{snippet.Name} ({badge})"
                        : $"{snippet.Name} · {snippet.Description} ({badge})";
                }

                items.Add(new CodeEditorCompletionItem
                {
                    Label = prefix,
                    InsertText = expandedBody,
                    Kind = CodeEditorCompletionKind.Snippet,
                    Detail = detail,
                    Documentation = plainPreview,
                    SortText = string.Concat(sourceSortTier, prefix),
                    FilterText = prefix,
                    Preselect = false,
                    ReplaceRange = replaceRange,
                    IsSnippet = true,
                    SourceTag = CodeEditorCompletionSources.Local,
                });
            }
        }

        return ValueTask.FromResult<IReadOnlyList<CodeEditorCompletionItem>?>(items.Count > 0 ? items : null);
    }

    private static bool MatchesWordFilter(string word, string prefix)
    {
        if (prefix.Contains(word, StringComparison.OrdinalIgnoreCase))
            return true;

        int wi = 0;
        for (int pi = 0; pi < prefix.Length && wi < word.Length; pi++)
        {
            if (char.ToUpperInvariant(prefix[pi]) == char.ToUpperInvariant(word[wi]))
                wi++;
        }
        return wi == word.Length;
    }
}
