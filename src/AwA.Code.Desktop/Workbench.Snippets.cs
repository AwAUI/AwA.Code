using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Languages;
using AwA.Code.Core.Snippets;
using AwA.Code.Desktop.Commanding;

namespace AwA.Code.Desktop;

public sealed partial class Workbench
{
    private const string SnippetsDiagnosticCategory = "workbench.snippets";

    private readonly Lock snippetCatalogGate = new();
    private readonly SnippetCatalogService snippetCatalogService = new();
    private bool snippetCatalogLoaded;
    private string? snippetCatalogProfileDir;
    private string? snippetCatalogWorkspaceRoot;
    private long snippetCatalogExtensionVersion = -1;
    private long snippetCatalogWorkspaceEpoch = -1;
    private long snippetCatalogDirectoryFingerprint;

    internal EditorTab? ActiveEditorTab => current.Peek();

    /// <summary>
    /// Queries LSP <c>textDocument/inlayHint</c> for <paramref name="documentUri"/> across the 1-based
    /// <paramref name="range"/>, converting coordinates cleanly to 0-based LSP positions.
    /// </summary>
    public Task<IReadOnlyList<LspInlayHint>> RequestLspInlayHintsAsync(
        Uri documentUri,
        AwA.Arc.Editor.TextRange range,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        if (languageServices is not { } mgr)
            return Task.FromResult<IReadOnlyList<LspInlayHint>>([]);

        var session = FindOpenSessionByCanonicalOrRealUri(documentUri);
        var filePath = session?.CanonicalUri.IsFile == true
            ? session.CanonicalUri.LocalPath
            : (documentUri.IsFile ? documentUri.LocalPath : null);
        if (string.IsNullOrWhiteSpace(filePath))
            return Task.FromResult<IReadOnlyList<LspInlayHint>>([]);

        var lspRange = new LspRange(
            new LspPosition(Math.Max(0, range.StartLineNumber - 1), Math.Max(0, range.StartColumn - 1)),
            new LspPosition(Math.Max(0, range.EndLineNumber - 1), Math.Max(0, range.EndColumn - 1)));
        return mgr.RequestInlayHintsAsync(filePath, lspRange, cancellation);
    }

    /// <summary>
    /// Returns all snippets applicable to <paramref name="languageId"/> in VS Code precedence order
    /// (User &gt; Workspace &gt; Enabled Extensions &gt; BuiltIn), caching the parsed catalog and
    /// automatically reloading when workspace, extension catalog, or snippet files change.
    /// </summary>
    public IReadOnlyList<CodeSnippetDefinition> GetSnippetsForLanguage(string languageId)
    {
        EnsureSnippetCatalogUpToDate();
        return snippetCatalogService.GetSnippetsForLanguage(languageId);
    }

    /// <summary>Invalidates the cached multi-layer snippet catalog so the next query reloads from disk.</summary>
    public void InvalidateSnippetCatalogCache()
    {
        lock (snippetCatalogGate)
        {
            snippetCatalogLoaded = false;
            snippetCatalogExtensionVersion = -1;
            snippetCatalogWorkspaceEpoch = -1;
            snippetCatalogDirectoryFingerprint = 0;
        }
    }

    /// <summary>
    /// Opens the VS Code-style <c>插入代码片段</c> QuickPick for the active (or targeted) editor tab,
    /// expanding VS Code variables and inserting the chosen snippet via <see cref="CodeEditor.InsertSnippet"/>.
    /// </summary>
    public void OpenInsertSnippetQuickPickOnUi(CommandTarget? target = null)
    {
        if (!WindowScope.IsActive)
            return;

        var tab = ResolveTabForTargetOnUi(target);
        if (tab is null ||
            comparison.Peek()?.Tab == tab ||
            tab.Session.IsDisposed ||
            tab.Session.Buffer.IsDisposed ||
            IsTabReadOnlyOnUi(tab))
        {
            return;
        }

        var epoch = WorkspaceEpoch;
        Tasks.Track(
            SnippetsDiagnosticCategory,
            "editor.insert_snippet_quickpick",
            OpenInsertSnippetQuickPickCoreAsync(tab, WindowScope.LifetimeToken),
            epoch);
    }

    internal void TriggerParameterHintsOnTargetTabFromCommandOnUi(CommandTarget? target)
    {
        if (ResolveTabForTargetOnUi(target) is not { } tab ||
            comparison.Peek()?.Tab == tab ||
            tab.Session.IsDisposed ||
            tab.Session.Buffer.IsDisposed)
        {
            return;
        }

        if (tab.View is { } editor)
        {
            editor.FocusEditor();
            _ = editor.TriggerParameterHintsAsync();
        }
    }

    internal string FormatSnippetSourceBadge(SnippetSourceKind source) => source switch
    {
        SnippetSourceKind.User => L("keybindings.sourceUser"),
        SnippetSourceKind.Workspace => L("settings.workspace"),
        SnippetSourceKind.Extension => L("keybindings.sourceExtension"),
        _ => L("snippets.sourceBuiltIn"),
    };

    internal static SnippetVariableContext BuildSnippetVariableContext(
        EditorDocument document,
        int lineNumber,
        string? selectedText = null,
        DateTimeOffset? now = null)
    {
        string? filePath = document.Resource.IsFile ? document.Resource.LocalPath : null;
        return new SnippetVariableContext(
            FilePath: filePath,
            SelectedText: selectedText,
            LineNumber: Math.Max(1, lineNumber),
            LineComment: ResolveLineCommentForLanguage(document.LanguageId),
            Now: now ?? DateTimeOffset.Now);
    }

    private async Task OpenInsertSnippetQuickPickCoreAsync(EditorTab tab, CancellationToken ct)
    {
        try
        {
            var captured = await InvokeOnUiAsync(() =>
            {
                if (!WindowScope.IsActive || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || IsTabReadOnlyOnUi(tab))
                    return ((string LanguageId, SnippetVariableContext Context)?)null;

                var editor = tab.View;
                var pos = editor?.GetPosition() ?? new TextPosition(1, 1);
                var selectedText = TryCaptureSelectedText(tab.Session.Buffer, editor);
                var context = BuildSnippetVariableContext(tab.Session.Buffer, pos.LineNumber, selectedText);
                return (tab.Language, context);
            }, ct).ConfigureAwait(false);

            if (captured is not { } info)
                return;

            var snippets = GetSnippetsForLanguage(info.LanguageId);
            if (snippets.Count == 0)
            {
                Post(() => ShowNotificationOnUi(NotificationSeverity.Info, L("snippets.noneForLanguage"), source: L("workbench.snippets")));
                return;
            }

            var items = new ExtensionQuickPickItem[snippets.Count];
            for (int i = 0; i < snippets.Count; i++)
            {
                var snippet = snippets[i];
                var primaryPrefix = snippet.Prefixes.Count > 0 ? snippet.Prefixes[0] : snippet.Name;
                var label = string.Equals(primaryPrefix, snippet.Name, StringComparison.OrdinalIgnoreCase)
                    ? snippet.Name
                    : $"{primaryPrefix} — {snippet.Name}";

                var sourceBadge = FormatSnippetSourceBadge(snippet.Source);
                var description = snippet.Prefixes.Count > 1
                    ? $"{sourceBadge} · {string.Join(", ", snippet.Prefixes)}"
                    : sourceBadge;

                var preview = SnippetCatalogService.StripPlaceholdersForPlainPreview(snippet.Body, info.Context);
                var detail = FormatSingleLineSnippetDetail(snippet.Description, preview);

                items[i] = new ExtensionQuickPickItem(
                    Handle: i,
                    Label: label,
                    Description: description,
                    Detail: detail);
            }

            var options = new ExtensionQuickPickOptions(
                Title: L("snippets.insertTitle"),
                PlaceHolder: L("snippets.insertPlaceholder", info.LanguageId),
                MatchOnDescription: true,
                MatchOnDetail: true);

            var pick = await ShowQuickPickAsync(
                options,
                Task.FromResult<IReadOnlyList<ExtensionQuickPickItem>>(items),
                ct).ConfigureAwait(false);

            if (!pick.Accepted || pick.SelectedHandle is not { } handle || handle < 0 || handle >= snippets.Count)
                return;

            var chosen = snippets[handle];
            await InvokeOnUiAsync(() =>
            {
                if (!WindowScope.IsActive || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed || IsTabReadOnlyOnUi(tab))
                    return false;

                var editor = tab.View ?? ActiveEditor;
                if (editor is null)
                    return false;

                var livePos = editor.GetPosition() ?? new TextPosition(1, 1);
                var liveSelected = TryCaptureSelectedText(tab.Session.Buffer, editor);
                var liveContext = BuildSnippetVariableContext(tab.Session.Buffer, livePos.LineNumber, liveSelected);
                var expanded = SnippetCatalogService.ExpandVariables(chosen.Body, liveContext);

                editor.FocusEditor();
                return editor.InsertSnippet(expanded);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diagnostics.RecordException(SnippetsDiagnosticCategory, "snippets.insert_quickpick_failed", ex, WindowId.Value, WorkspaceEpoch);
        }
    }

    private void EnsureSnippetCatalogUpToDate()
    {
        var profileDir = ProfileDirectory;
        var workspaceRoot = WorkspaceFolderPath;
        var catalog = ExtensionCatalog;
        var extVersion = catalog.CatalogVersion;
        var wsEpoch = WorkspaceEpoch;
        var dirFingerprint = ComputeSnippetDirectoriesFingerprint(profileDir, workspaceRoot);

        lock (snippetCatalogGate)
        {
            if (snippetCatalogLoaded &&
                extVersion == snippetCatalogExtensionVersion &&
                wsEpoch == snippetCatalogWorkspaceEpoch &&
                dirFingerprint == snippetCatalogDirectoryFingerprint &&
                string.Equals(profileDir, snippetCatalogProfileDir, StringComparison.Ordinal) &&
                string.Equals(workspaceRoot, snippetCatalogWorkspaceRoot, StringComparison.Ordinal))
            {
                return;
            }
        }

        List<ExtensionSnippetContribution>? extensionSnippets = null;
        if (catalog.Extensions.Count > 0)
        {
            for (int i = 0; i < catalog.Extensions.Count; i++)
            {
                var ext = catalog.Extensions[i];
                if (!ext.IsEnabled)
                    continue;

                var rootDir = !string.IsNullOrWhiteSpace(ext.EntryDirectory) && File.Exists(Path.Combine(ext.EntryDirectory, "package.json"))
                    ? ext.EntryDirectory
                    : ext.InstallDirectory;
                if (string.IsNullOrWhiteSpace(rootDir))
                    continue;

                var discovered = SnippetCatalogService.DiscoverExtensionSnippetFiles(rootDir, ext.ExtensionId);
                if (discovered.Count > 0)
                {
                    extensionSnippets ??= [];
                    extensionSnippets.AddRange(discovered);
                }
            }
        }

        lock (snippetCatalogGate)
        {
            snippetCatalogService.LoadCatalog(profileDir, workspaceRoot, extensionSnippets);
            snippetCatalogLoaded = true;
            snippetCatalogProfileDir = profileDir;
            snippetCatalogWorkspaceRoot = workspaceRoot;
            snippetCatalogExtensionVersion = extVersion;
            snippetCatalogWorkspaceEpoch = wsEpoch;
            snippetCatalogDirectoryFingerprint = dirFingerprint;
        }
    }

    private static long ComputeSnippetDirectoriesFingerprint(string? profileDir, string? workspaceRoot)
    {
        var hash = new HashCode();
        if (!string.IsNullOrWhiteSpace(profileDir))
            HashSnippetDirectory(ref hash, Path.Combine(profileDir.Trim(), "snippets"), includeJson: true);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            HashSnippetDirectory(ref hash, Path.Combine(workspaceRoot.Trim(), ".vscode"), includeJson: false);
        return hash.ToHashCode();
    }

    private static void HashSnippetDirectory(ref HashCode hash, string directoryPath, bool includeJson)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                hash.Add(0);
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directoryPath))
            {
                bool matches = file.EndsWith(".code-snippets", StringComparison.OrdinalIgnoreCase) ||
                    (includeJson && file.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                if (!matches)
                    continue;

                var info = new FileInfo(file);
                hash.Add(info.Name, StringComparer.OrdinalIgnoreCase);
                hash.Add(info.Length);
                hash.Add(info.LastWriteTimeUtc.Ticks);
            }
        }
        catch
        {
            // Ignore unreadable directories cleanly.
        }
    }

    private static string? TryCaptureSelectedText(EditorDocument buffer, CodeEditor? editor)
    {
        if (editor is null || buffer.IsDisposed)
            return null;

        var selection = editor.GetSelection();
        if (selection is null || selection.Value.IsEmpty)
            return null;

        var sel = selection.Value;
        try
        {
            int lineCount = buffer.LineCount;
            int startLine = Math.Clamp(sel.StartLineNumber, 1, Math.Max(1, lineCount));
            int endLine = Math.Clamp(sel.EndLineNumber, startLine, Math.Max(1, lineCount));
            if (startLine == endLine)
            {
                var line = buffer.GetLineContent(startLine);
                int startIdx = Math.Clamp(sel.StartColumn - 1, 0, line.Length);
                int endIdx = Math.Clamp(sel.EndColumn - 1, startIdx, line.Length);
                return line.Substring(startIdx, endIdx - startIdx);
            }

            var sb = new StringBuilder();
            for (int ln = startLine; ln <= endLine; ln++)
            {
                var line = buffer.GetLineContent(ln);
                if (ln == startLine)
                {
                    int startIdx = Math.Clamp(sel.StartColumn - 1, 0, line.Length);
                    sb.Append(line, startIdx, line.Length - startIdx);
                }
                else if (ln == endLine)
                {
                    sb.Append('\n');
                    int endIdx = Math.Clamp(sel.EndColumn - 1, 0, line.Length);
                    sb.Append(line, 0, endIdx);
                }
                else
                {
                    sb.Append('\n');
                    sb.Append(line);
                }
            }
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSingleLineSnippetDetail(string? description, string preview)
    {
        var singleLinePreview = preview
            .Replace("\r\n", " ↵ ", StringComparison.Ordinal)
            .Replace("\n", " ↵ ", StringComparison.Ordinal)
            .Replace("\r", " ↵ ", StringComparison.Ordinal)
            .Trim();
        if (singleLinePreview.Length > 100)
            singleLinePreview = singleLinePreview[..100] + "…";

        if (string.IsNullOrWhiteSpace(description))
            return singleLinePreview;

        return string.IsNullOrWhiteSpace(singleLinePreview)
            ? description.Trim()
            : $"{description.Trim()} · {singleLinePreview}";
    }

    private static string? ResolveLineCommentForLanguage(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return null;

        var normalized = LanguageRegistry.NormalizeLanguageId(languageId);
        return normalized switch
        {
            "csharp" or "typescript" or "typescriptreact" or "javascript" or "javascriptreact"
                or "cpp" or "c" or "java" or "go" or "rust" or "swift" or "kotlin" or "jsonc" => "//",
            "python" or "yaml" or "shellscript" or "bash" or "toml" or "dockerfile" or "ruby" or "powershell" => "#",
            "sql" or "lua" => "--",
            _ => null,
        };
    }
}
