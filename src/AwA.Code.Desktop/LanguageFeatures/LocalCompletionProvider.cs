using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Code.Core.Languages;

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
