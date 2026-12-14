namespace AwA.Code.Core.Snippets;

/// <summary>
/// Precedence tier of a code snippet definition (User &gt; Workspace &gt; Extension &gt; BuiltIn).
/// </summary>
public enum SnippetSourceKind
{
    BuiltIn = 0,
    Extension = 1,
    Workspace = 2,
    User = 3,
}

/// <summary>
/// Immutable VS Code-compatible code snippet definition.
/// Empty <see cref="Scopes"/> indicates a global snippet applicable to all languages.
/// </summary>
public sealed record CodeSnippetDefinition(
    string Name,
    IReadOnlyList<string> Prefixes,
    string Body,
    string? Description,
    IReadOnlyList<string> Scopes,
    SnippetSourceKind Source,
    string? SourceLabel = null)
{
    public bool IsGlobalScope => Scopes.Count == 0;
}

/// <summary>
/// Snippet file contribution discovered from an enabled extension's <c>package.json</c>.
/// </summary>
public sealed record ExtensionSnippetContribution(
    string ExtensionId,
    string? LanguageId,
    string SnippetFilePath);

/// <summary>
/// Context values used when expanding VS Code snippet variables (such as <c>$TM_FILENAME_BASE</c>
/// or <c>$CURRENT_YEAR</c>) prior to inserting a snippet into an editor.
/// </summary>
public sealed record SnippetVariableContext(
    string? FilePath = null,
    string? SelectedText = null,
    string? ClipboardText = null,
    int? LineNumber = null,
    string? LineComment = null,
    DateTimeOffset? Now = null)
{
    public static SnippetVariableContext Empty { get; } = new();
}
