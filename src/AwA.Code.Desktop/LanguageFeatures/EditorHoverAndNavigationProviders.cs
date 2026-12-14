using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Editing;
using AwA.Code.Desktop.LanguageServices;

namespace AwA.Code.Desktop.LanguageFeatures;

/// <summary>
/// Result returned by <see cref="WorkspaceHoverProvider"/> (LSP-first with local/workspace fallback).
/// </summary>
public sealed record WorkspaceHoverResult(
    string Markdown,
    TextRange? Range = null,
    bool IsFromLsp = false);

/// <summary>
/// A 1-based UTF-16 navigation target link returned by definition, type-definition, implementation,
/// and declaration providers.
/// </summary>
public sealed record WorkspaceLocationLink(
    Uri TargetUri,
    TextRange TargetRange,
    TextRange TargetSelectionRange,
    TextRange? OriginSelectionRange = null,
    bool IsFromLsp = false)
{
    public LanguageClientLocation ToLanguageClientLocation() => new(
        TargetUri,
        TargetSelectionRange.StartLineNumber,
        TargetSelectionRange.StartColumn,
        TargetSelectionRange.EndLineNumber,
        TargetSelectionRange.EndColumn);

    public CodeEditorLocationLink ToCodeEditorLocationLink() => new(
        TargetUri,
        TargetRange,
        OriginSelectionRange,
        TargetSelectionRange);
}

public interface IWorkspaceHoverProvider
{
    Task<WorkspaceHoverResult?> ProvideHoverAsync(EditorDocument document, TextPosition position, CancellationToken ct = default);
}

public interface IWorkspaceDefinitionProvider
{
    Task<IReadOnlyList<WorkspaceLocationLink>> ProvideDefinitionAsync(EditorDocument document, TextPosition position, CancellationToken ct = default);
}

public interface IWorkspaceTypeDefinitionProvider
{
    Task<IReadOnlyList<WorkspaceLocationLink>> ProvideTypeDefinitionAsync(EditorDocument document, TextPosition position, CancellationToken ct = default);
}

public interface IWorkspaceImplementationProvider
{
    Task<IReadOnlyList<WorkspaceLocationLink>> ProvideImplementationAsync(EditorDocument document, TextPosition position, CancellationToken ct = default);
}

public interface IWorkspaceDeclarationProvider
{
    Task<IReadOnlyList<WorkspaceLocationLink>> ProvideDeclarationAsync(EditorDocument document, TextPosition position, CancellationToken ct = default);
}

public interface IWorkspaceReferenceProvider
{
    Task<IReadOnlyList<LanguageClientLocation>> ProvideReferencesAsync(
        EditorDocument document,
        TextPosition position,
        bool includeDeclaration = true,
        CancellationToken ct = default);
}

/// <summary>
/// Lightweight, reflection-free host bridge supplying bounded LSP delegates and live workspace snapshots
/// to the dual-engine hover and navigation providers.
/// </summary>
internal sealed class WorkspaceLanguageQueryHost
{
    public const int DefaultLspTimeoutMs = 1500;

    public Func<string?> GetWorkspaceRoot { get; init; } = static () => null;
    public Func<IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>> CaptureOpenDocuments { get; init; } =
        static () => new Dictionary<string, (Uri CanonicalUri, string Text)>(0, StringComparer.Ordinal);
    public Func<Uri, int, int, CancellationToken, Task<LanguageClientHover?>>? RequestLspHoverAsync { get; init; }
    public Func<Uri, int, int, CancellationToken, Task<IReadOnlyList<LanguageClientLocation>>>? RequestLspDefinitionAsync { get; init; }
    public Func<Uri, int, int, CancellationToken, Task<IReadOnlyList<LanguageClientLocation>>>? RequestLspTypeDefinitionAsync { get; init; }
    public Func<Uri, int, int, CancellationToken, Task<IReadOnlyList<LanguageClientLocation>>>? RequestLspImplementationAsync { get; init; }
    public Func<Uri, int, int, CancellationToken, Task<IReadOnlyList<LanguageClientLocation>>>? RequestLspDeclarationAsync { get; init; }
    public Func<Uri, int, int, bool, CancellationToken, Task<IReadOnlyList<LanguageClientLocation>>>? RequestLspReferencesAsync { get; init; }
    public Func<bool>? IsDebugPaused { get; init; }
    public Func<string, CancellationToken, Task<DapEvaluateResult?>>? EvaluateDebugHoverAsync { get; init; }
    public Func<int, CancellationToken, Task<IReadOnlyList<DapVariable>>>? GetDebugVariablesAsync { get; init; }
    public Func<string, DapEvaluateResult?>? LookupCachedDebugVariable { get; init; }
    public int LspTimeoutMs { get; init; } = DefaultLspTimeoutMs;

    public static WorkspaceLanguageQueryHost FromWorkbench(Workbench owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => owner.WorkspaceFolderPath,
            CaptureOpenDocuments = () => CaptureOpenDocumentsFromWorkbench(owner),
            RequestLspHoverAsync = owner.RequestLspHoverAsync,
            RequestLspDefinitionAsync = owner.RequestLspDefinitionAsync,
            RequestLspTypeDefinitionAsync = owner.RequestLspTypeDefinitionAsync,
            RequestLspImplementationAsync = owner.RequestLspImplementationAsync,
            RequestLspDeclarationAsync = owner.RequestLspDeclarationAsync,
            RequestLspReferencesAsync = owner.RequestLspReferencesAsync,
            IsDebugPaused = () => owner.IsDebugPaused,
            EvaluateDebugHoverAsync = (expr, ct) => owner.EvaluateDebugHoverAsync(expr, frameId: null, ct),
            GetDebugVariablesAsync = owner.GetDebugVariablesForHoverAsync,
            LookupCachedDebugVariable = owner.LookupCachedDebugVariable,
        };
    }

    private static IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)> CaptureOpenDocumentsFromWorkbench(Workbench owner)
    {
        var openSessions = owner.GetAllOpenSessionsCore();
        if (openSessions.Count == 0)
            return new Dictionary<string, (Uri CanonicalUri, string Text)>(0, StringComparer.Ordinal);

        var map = new Dictionary<string, (Uri CanonicalUri, string Text)>(openSessions.Count, StringComparer.Ordinal);
        for (int i = 0; i < openSessions.Count; i++)
        {
            var s = openSessions[i];
            if (s.IsDisposed || s.Buffer.IsDisposed || !s.CanonicalUri.IsFile)
                continue;
            map[WorkspaceSymbolNavigationAnalyzer.NormalizePathKey(s.CanonicalUri.LocalPath)] = (s.CanonicalUri, s.Buffer.GetText());
        }
        return map;
    }
}

/// <summary>
/// Single clean disposable registration owning all 6 dual-engine (LSP-first + instant local/workspace fallback)
/// hover and navigation providers for an attached <see cref="CodeEditor"/> / <see cref="EditorTab"/>.
/// </summary>
internal sealed class EditorHoverAndNavigationRegistration : IDisposable
{
    private readonly Workbench owner;
    private readonly CodeEditor editor;
    private readonly EditorTab tab;
    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly List<IDisposable> providerDisposables = [];
    private readonly Func<CodeEditorLocationLink, Task<bool>>? previousNavigateLocation;
    private readonly Func<string, IReadOnlyList<CodeEditorLocationLink>, Task<bool>>? previousShowReferences;
    private readonly Func<CodeEditorLocationLink, Task<bool>> navigateLocationHandler;
    private readonly Func<string, IReadOnlyList<CodeEditorLocationLink>, Task<bool>> showReferencesHandler;
    private int disposed;

    private EditorHoverAndNavigationRegistration(Workbench owner, CodeEditor editor, EditorTab tab)
    {
        this.owner = owner;
        this.editor = editor;
        this.tab = tab;

        var host = WorkspaceLanguageQueryHost.FromWorkbench(owner);
        HoverProvider = new WorkspaceHoverProvider(host);
        DefinitionProvider = new WorkspaceDefinitionProvider(host);
        TypeDefinitionProvider = new WorkspaceTypeDefinitionProvider(host);
        ImplementationProvider = new WorkspaceImplementationProvider(host);
        DeclarationProvider = new WorkspaceDeclarationProvider(host, DefinitionProvider);
        ReferenceProvider = new WorkspaceReferenceProvider(host);
        InlayHintsProvider = new WorkspaceInlayHintsProvider(owner);
        SignatureHelpProvider = new WorkspaceSignatureHelpProvider(owner);
        SnippetProvider = new SnippetCompletionProvider(owner);

        previousNavigateLocation = editor.OnNavigateLocation;
        previousShowReferences = editor.OnShowReferences;

        navigateLocationHandler = HandleEditorNavigateLocationAsync;
        showReferencesHandler = HandleEditorShowReferencesAsync;

        editor.OnNavigateLocation = navigateLocationHandler;
        editor.OnShowReferences = showReferencesHandler;

        TrackDisposable(InlayHintsProvider);
        if (!tab.Session.IsDisposed && !tab.Session.Buffer.IsDisposed)
        {
            var buffer = tab.Session.Buffer;
            TrackDisposable(buffer.RegisterHoverProvider(new ArcHoverProviderAdapter(this)));
            TrackDisposable(buffer.RegisterDefinitionProvider(new ArcDefinitionProviderAdapter(this)));
            TrackDisposable(buffer.RegisterTypeDefinitionProvider(new ArcTypeDefinitionProviderAdapter(this)));
            TrackDisposable(buffer.RegisterImplementationProvider(new ArcImplementationProviderAdapter(this)));
            TrackDisposable(buffer.RegisterDeclarationProvider(new ArcDeclarationProviderAdapter(this)));
            TrackDisposable(buffer.RegisterReferenceProvider(new ArcReferenceProviderAdapter(this)));
            TrackDisposable(buffer.RegisterInlayHintsProvider(InlayHintsProvider));
            TrackDisposable(buffer.RegisterSignatureHelpProvider(SignatureHelpProvider));
            TrackDisposable(buffer.RegisterCompletionProvider(SnippetProvider));
        }
    }

    public WorkspaceHoverProvider HoverProvider { get; }
    public WorkspaceDefinitionProvider DefinitionProvider { get; }
    public WorkspaceTypeDefinitionProvider TypeDefinitionProvider { get; }
    public WorkspaceImplementationProvider ImplementationProvider { get; }
    public WorkspaceDeclarationProvider DeclarationProvider { get; }
    public WorkspaceReferenceProvider ReferenceProvider { get; }
    public WorkspaceInlayHintsProvider InlayHintsProvider { get; }
    public WorkspaceSignatureHelpProvider SignatureHelpProvider { get; }
    public SnippetCompletionProvider SnippetProvider { get; }

    public bool IsDisposed => Volatile.Read(ref disposed) != 0;

    /// <summary>
    /// Creates and attaches the 6 dual-engine hover &amp; navigation providers for <paramref name="editor"/> and <paramref name="tab"/>.
    /// </summary>
    public static EditorHoverAndNavigationRegistration Attach(Workbench owner, CodeEditor editor, EditorTab tab)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(tab);
        return new EditorHoverAndNavigationRegistration(owner, editor, tab);
    }

    /// <summary>Registers an external disposable handle (e.g. Arc <c>EditorDocument</c> provider binding) to be disposed with this registration.</summary>
    public void TrackDisposable(IDisposable? disposable)
    {
        if (disposable is null)
            return;

        if (IsDisposed)
        {
            try { disposable.Dispose(); } catch { }
            return;
        }

        providerDisposables.Add(disposable);
    }

    public Task<WorkspaceHoverResult?> ProvideHoverAtAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return Task.FromResult<WorkspaceHoverResult?>(null);

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        return HoverProvider.ProvideHoverAsync(tab.Session.Buffer, targetPos, linked.Token);
    }

    public async Task<bool> GoToDefinitionAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var links = await DefinitionProvider.ProvideDefinitionAsync(tab.Session.Buffer, targetPos, linked.Token).ConfigureAwait(false);
        return await NavigateOrPeekLinksAsync(links, targetPos, "定义", linked.Token).ConfigureAwait(false);
    }

    public async Task<bool> GoToTypeDefinitionAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var links = await TypeDefinitionProvider.ProvideTypeDefinitionAsync(tab.Session.Buffer, targetPos, linked.Token).ConfigureAwait(false);
        return await NavigateOrPeekLinksAsync(links, targetPos, "类型定义", linked.Token).ConfigureAwait(false);
    }

    public async Task<bool> GoToImplementationAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var links = await ImplementationProvider.ProvideImplementationAsync(tab.Session.Buffer, targetPos, linked.Token).ConfigureAwait(false);
        return await NavigateOrPeekLinksAsync(links, targetPos, "实现", linked.Token).ConfigureAwait(false);
    }

    public async Task<bool> GoToDeclarationAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var links = await DeclarationProvider.ProvideDeclarationAsync(tab.Session.Buffer, targetPos, linked.Token).ConfigureAwait(false);
        return await NavigateOrPeekLinksAsync(links, targetPos, "声明", linked.Token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> FindReferencesAndShowPanelAsync(
        TextPosition? position = null,
        bool includeDeclaration = true,
        CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return [];

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var word = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(tab.Session.Buffer, targetPos)?.Word;
        var locations = await ReferenceProvider.ProvideReferencesAsync(tab.Session.Buffer, targetPos, includeDeclaration, linked.Token).ConfigureAwait(false);
        if (!IsDisposed && !linked.IsCancellationRequested)
        {
            await owner.ShowReferencesInPanelAsync(
                string.IsNullOrWhiteSpace(word) ? "引用" : word,
                locations,
                linked.Token).ConfigureAwait(false);
        }
        return locations;
    }

    private async Task<bool> HandleEditorNavigateLocationAsync(CodeEditorLocationLink link)
    {
        if (IsDisposed || tab.Session.IsDisposed || link is null)
            return false;

        var sel = link.TargetSelectionRange ?? link.Range;
        return await owner.NavigateToLocationTargetAsync(
            tab.Session.CanonicalUri,
            link.Uri,
            sel.StartLineNumber,
            sel.StartColumn,
            sel.EndLineNumber,
            sel.EndColumn,
            lifetimeCts.Token).ConfigureAwait(false);
    }

    private async Task<bool> HandleEditorShowReferencesAsync(string title, IReadOnlyList<CodeEditorLocationLink> links)
    {
        if (IsDisposed || tab.Session.IsDisposed)
            return false;

        var converted = new LanguageClientLocation[links.Count];
        for (int i = 0; i < links.Count; i++)
        {
            var l = links[i];
            var sel = l.TargetSelectionRange ?? l.Range;
            converted[i] = new LanguageClientLocation(
                l.Uri,
                sel.StartLineNumber,
                sel.StartColumn,
                sel.EndLineNumber,
                sel.EndColumn);
        }

        await owner.ShowReferencesInPanelAsync(
            string.IsNullOrWhiteSpace(title) ? "引用" : title,
            converted,
            lifetimeCts.Token).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> NavigateOrPeekLinksAsync(
        IReadOnlyList<WorkspaceLocationLink> links,
        TextPosition anchorPos,
        string kindLabel,
        CancellationToken ct)
    {
        if (links.Count == 0 || IsDisposed || tab.Session.IsDisposed)
            return false;

        var unique = DeduplicateLinks(links);
        if (unique.Count == 0)
            return false;

        if (unique.Count == 1)
        {
            var first = unique[0];
            var sel = first.TargetSelectionRange;
            return await owner.NavigateToLocationTargetAsync(
                tab.Session.CanonicalUri,
                first.TargetUri,
                sel.StartLineNumber,
                sel.StartColumn,
                sel.EndLineNumber,
                sel.EndColumn,
                ct).ConfigureAwait(false);
        }

        var locations = ToLanguageClientLocations(unique);
        await OpenPeekViewOnUiAsync(anchorPos, kindLabel, locations, ct).ConfigureAwait(false);
        return true;
    }

    private async Task OpenPeekViewOnUiAsync(
        TextPosition anchorPos,
        string kindLabel,
        IReadOnlyList<LanguageClientLocation> locations,
        CancellationToken ct)
    {
        if (IsDisposed || tab.Session.IsDisposed || locations.Count == 0 || ct.IsCancellationRequested)
            return;

        void OpenCore()
        {
            if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
                return;

            var symbolName = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(tab.Session.Buffer, anchorPos)?.Word
                ?? kindLabel;
            owner.OpenPeekViewOnUi(tab, anchorPos, kindLabel, symbolName, locations);
        }

        if (owner.UiDispatcher.CheckAccess() || !owner.UiDispatcher.IsAlive)
            OpenCore();
        else
            await owner.InvokeOnUiAsync(() => { OpenCore(); return true; }, ct).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<CodeEditorLocationLink>?> HandleArcNavigationLinksAsync(
        TextPosition position,
        string kindLabel,
        IReadOnlyList<WorkspaceLocationLink> links,
        CancellationToken ct)
    {
        if (IsDisposed || tab.Session.IsDisposed || links.Count == 0)
            return null;

        var unique = DeduplicateLinks(links);
        if (unique.Count == 0)
            return null;

        if (unique.Count == 1)
            return [unique[0].ToCodeEditorLocationLink()];

        // Multi-target navigation opens our VS Code 2-pane Peek View instead of AwA.Arc 0.1.6's flat bottom list.
        var locations = ToLanguageClientLocations(unique);
        await OpenPeekViewOnUiAsync(position, kindLabel, locations, ct).ConfigureAwait(false);
        return null;
    }

    private static List<WorkspaceLocationLink> DeduplicateLinks(IReadOnlyList<WorkspaceLocationLink> links)
    {
        var unique = new List<WorkspaceLocationLink>(links.Count);
        var seen = new HashSet<(string FileKey, int StartLine, int StartCol)>();
        for (int i = 0; i < links.Count; i++)
        {
            var link = links[i];
            if (link?.TargetUri is null)
                continue;

            var sel = link.TargetSelectionRange;
            var fileKey = Workbench.BuildPeekFileKey(link.TargetUri, link.TargetUri.OriginalString);
            if (seen.Add((fileKey, Math.Max(1, sel.StartLineNumber), Math.Max(1, sel.StartColumn))))
                unique.Add(link);
        }
        return unique;
    }

    private static LanguageClientLocation[] ToLanguageClientLocations(IReadOnlyList<WorkspaceLocationLink> links)
    {
        var locations = new LanguageClientLocation[links.Count];
        for (int i = 0; i < links.Count; i++)
            locations[i] = links[i].ToLanguageClientLocation();
        return locations;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        if (ReferenceEquals(editor.OnNavigateLocation, navigateLocationHandler))
            editor.OnNavigateLocation = previousNavigateLocation;
        if (ReferenceEquals(editor.OnShowReferences, showReferencesHandler))
            editor.OnShowReferences = previousShowReferences;

        try { lifetimeCts.Cancel(); } catch { }
        for (int i = providerDisposables.Count - 1; i >= 0; i--)
        {
            try { providerDisposables[i].Dispose(); }
            catch { }
        }
        providerDisposables.Clear();
        try { lifetimeCts.Dispose(); } catch { }
    }

    private CancellationTokenSource? TryCreateLinkedCancellation(CancellationToken ct)
    {
        if (IsDisposed)
            return null;

        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private sealed class ArcHoverProviderAdapter(EditorHoverAndNavigationRegistration owner) : ICodeEditorHoverProvider
    {
        public async ValueTask<CodeEditorHover?> ProvideHoverAsync(
            EditorDocument document,
            TextPosition position,
            CancellationToken cancellationToken)
        {
            if (owner.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = owner.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var result = await owner.HoverProvider.ProvideHoverAsync(document, position, linked.Token).ConfigureAwait(false);
            if (owner.IsDisposed || result is null || string.IsNullOrWhiteSpace(result.Markdown))
                return null;

            return new CodeEditorHover(result.Markdown, result.Range);
        }
    }

    private sealed class ArcDefinitionProviderAdapter(EditorHoverAndNavigationRegistration owner) : ICodeEditorDefinitionProvider
    {
        public async ValueTask<IReadOnlyList<CodeEditorLocationLink>?> ProvideDefinitionAsync(
            EditorDocument document,
            TextPosition position,
            CancellationToken cancellationToken)
        {
            if (owner.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = owner.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var links = await owner.DefinitionProvider.ProvideDefinitionAsync(document, position, linked.Token).ConfigureAwait(false);
            return await owner.HandleArcNavigationLinksAsync(position, "定义", links, linked.Token).ConfigureAwait(false);
        }
    }

    private sealed class ArcTypeDefinitionProviderAdapter(EditorHoverAndNavigationRegistration owner) : ICodeEditorTypeDefinitionProvider
    {
        public async ValueTask<IReadOnlyList<CodeEditorLocationLink>?> ProvideTypeDefinitionAsync(
            EditorDocument document,
            TextPosition position,
            CancellationToken cancellationToken)
        {
            if (owner.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = owner.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var links = await owner.TypeDefinitionProvider.ProvideTypeDefinitionAsync(document, position, linked.Token).ConfigureAwait(false);
            return await owner.HandleArcNavigationLinksAsync(position, "类型定义", links, linked.Token).ConfigureAwait(false);
        }
    }

    private sealed class ArcImplementationProviderAdapter(EditorHoverAndNavigationRegistration owner) : ICodeEditorImplementationProvider
    {
        public async ValueTask<IReadOnlyList<CodeEditorLocationLink>?> ProvideImplementationAsync(
            EditorDocument document,
            TextPosition position,
            CancellationToken cancellationToken)
        {
            if (owner.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = owner.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var links = await owner.ImplementationProvider.ProvideImplementationAsync(document, position, linked.Token).ConfigureAwait(false);
            return await owner.HandleArcNavigationLinksAsync(position, "实现", links, linked.Token).ConfigureAwait(false);
        }
    }

    private sealed class ArcDeclarationProviderAdapter(EditorHoverAndNavigationRegistration owner) : ICodeEditorDeclarationProvider
    {
        public async ValueTask<IReadOnlyList<CodeEditorLocationLink>?> ProvideDeclarationAsync(
            EditorDocument document,
            TextPosition position,
            CancellationToken cancellationToken)
        {
            if (owner.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = owner.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var links = await owner.DeclarationProvider.ProvideDeclarationAsync(document, position, linked.Token).ConfigureAwait(false);
            return await owner.HandleArcNavigationLinksAsync(position, "声明", links, linked.Token).ConfigureAwait(false);
        }
    }

    private sealed class ArcReferenceProviderAdapter(EditorHoverAndNavigationRegistration owner) : ICodeEditorReferenceProvider
    {
        public async ValueTask<IReadOnlyList<CodeEditorLocationLink>?> ProvideReferencesAsync(
            EditorDocument document,
            TextPosition position,
            bool includeDeclaration,
            CancellationToken cancellationToken)
        {
            if (owner.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = owner.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var locs = await owner.ReferenceProvider.ProvideReferencesAsync(document, position, includeDeclaration, linked.Token).ConfigureAwait(false);
            if (owner.IsDisposed || locs.Count == 0)
                return null;

            // Open our VS Code 2-pane Peek View directly and return null so AwA.Arc 0.1.6's flat box never double-opens.
            await owner.OpenPeekViewOnUiAsync(position, "引用", locs, linked.Token).ConfigureAwait(false);
            return null;
        }
    }
}

/// <summary>
/// Dual-engine Hover provider: queries real LSP <c>textDocument/hover</c> first (bounded timeout),
/// then falls back instantaneously to local/workspace declaration signature + XML/JSDoc/Python docstring
/// extraction and built-in keyword/type quick hints.
/// </summary>
internal sealed class WorkspaceHoverProvider : IWorkspaceHoverProvider
{
    private readonly WorkspaceLanguageQueryHost host;

    public WorkspaceHoverProvider(Workbench owner)
        : this(WorkspaceLanguageQueryHost.FromWorkbench(owner))
    {
    }

    public WorkspaceHoverProvider(WorkspaceLanguageQueryHost host)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<WorkspaceHoverResult?> ProvideHoverAsync(
        EditorDocument document,
        TextPosition position,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ct.IsCancellationRequested || document.IsDisposed)
            return null;

        var docUri = document.Resource;
        var languageId = document.LanguageId;
        var docText = document.GetText();
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

        // 0. Debug Hover FIRST when paused in a live debug session.
        if (host.IsDebugPaused?.Invoke() == true &&
            (host.EvaluateDebugHoverAsync is not null || host.LookupCachedDebugVariable is not null) &&
            wordMatch is { } debugWordMatch &&
            !IsNonEvaluableDebugKeyword(debugWordMatch.Word))
        {
            var (expr, exprRange) = TryExtractQualifiedDebugExpression(document, debugWordMatch);
            DapEvaluateResult? evalResult = null;
            string evaluatedExpr = expr;
            TextRange hoverRange = exprRange;

            if (host.EvaluateDebugHoverAsync is { } evaluateDebugHover)
            {
                try
                {
                    evalResult = await evaluateDebugHover(expr, ct).ConfigureAwait(false);
                    if (evalResult is null && !string.Equals(expr, debugWordMatch.Word, StringComparison.Ordinal))
                    {
                        evaluatedExpr = debugWordMatch.Word;
                        hoverRange = debugWordMatch.Range;
                        evalResult = await evaluateDebugHover(debugWordMatch.Word, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    evalResult = null;
                }
            }

            if (evalResult is null && host.LookupCachedDebugVariable is { } lookupCached)
            {
                try
                {
                    evalResult = lookupCached(expr);
                    if (evalResult is not null)
                    {
                        evaluatedExpr = expr;
                        hoverRange = exprRange;
                    }
                    else if (!string.Equals(expr, debugWordMatch.Word, StringComparison.Ordinal))
                    {
                        evalResult = lookupCached(debugWordMatch.Word);
                        if (evalResult is not null)
                        {
                            evaluatedExpr = debugWordMatch.Word;
                            hoverRange = debugWordMatch.Range;
                        }
                    }
                }
                catch
                {
                    evalResult = null;
                }
            }

            if (evalResult is not null &&
                (!string.IsNullOrWhiteSpace(evalResult.Result) || evalResult.VariablesReference > 0))
            {
                IReadOnlyList<DapVariable> childVars = [];
                if (evalResult.VariablesReference > 0 && host.GetDebugVariablesAsync is { } getDebugVars)
                {
                    try
                    {
                        childVars = await getDebugVars(evalResult.VariablesReference, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        childVars = [];
                    }
                }

                var markdown = FormatDebugHoverMarkdown(evaluatedExpr, evalResult, childVars);
                return new WorkspaceHoverResult(markdown, hoverRange, IsFromLsp: false);
            }
        }

        // 1. LSP-first with bounded timeout so UI hover cards never stall.
        if (host.RequestLspHoverAsync is { } lspHover)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(host.LspTimeoutMs);
                var hover = await lspHover(docUri, position.LineNumber, position.Column, timeoutCts.Token).ConfigureAwait(false);
                if (hover is { Contents.Count: > 0 })
                {
                    var parts = new List<string>(hover.Contents.Count);
                    for (int i = 0; i < hover.Contents.Count; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(hover.Contents[i]))
                            parts.Add(hover.Contents[i].Trim());
                    }

                    if (parts.Count > 0)
                    {
                        TextRange? range = hover.StartLineNumber is { } sl && hover.StartColumn is { } sc &&
                                           hover.EndLineNumber is { } el && hover.EndColumn is { } ec
                            ? new TextRange(sl, sc, el, ec)
                            : wordMatch?.Range;
                        return new WorkspaceHoverResult(string.Join("\n\n", parts), range, IsFromLsp: true);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back seamlessly to local/workspace symbol analyzer.
            }
        }

        if (ct.IsCancellationRequested || wordMatch is not { } match)
            return null;

        // 2. Instant local & bounded workspace declaration lookup + doc comments + built-in hints.
        return await Task.Run(
            () => WorkspaceSymbolNavigationAnalyzer.BuildLocalHover(
                match.Word,
                match.Range,
                docText,
                docUri,
                languageId,
                workspaceRoot,
                openDocs,
                ct),
            ct).ConfigureAwait(false);
    }

    private static readonly HashSet<string> NonEvaluableDebugKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "default",
        "break", "continue", "return", "throw", "try", "catch", "finally", "using",
        "namespace", "class", "struct", "record", "interface", "enum", "delegate",
        "public", "private", "protected", "internal", "static", "readonly", "const",
        "virtual", "override", "abstract", "sealed", "partial", "async", "await",
        "var", "void", "new", "is", "not", "and", "or", "in", "out", "ref", "params",
        "typeof", "nameof", "sizeof", "default", "import", "from", "def", "pass",
        "function", "export", "extends", "implements", "let", "type",
    };

    private static bool IsNonEvaluableDebugKeyword(string word) =>
        string.IsNullOrWhiteSpace(word) || NonEvaluableDebugKeywords.Contains(word);

    private static string FormatDebugHoverMarkdown(
        string expression,
        DapEvaluateResult evalResult,
        IReadOnlyList<DapVariable> childVars)
    {
        const int maxPreviewItems = 8;
        var sb = new StringBuilder();
        sb.Append("**调试求值**");
        if (!string.IsNullOrWhiteSpace(evalResult.Type))
        {
            sb.Append(" · `")
              .Append(SanitizeInlineCode(evalResult.Type!, 80))
              .Append('`');
        }

        var formattedValue = TruncateHoverValue(evalResult.Result, 200).Replace("```", "'''", StringComparison.Ordinal);
        sb.Append("\n\n```\n")
          .Append(expression)
          .Append(" = ")
          .Append(formattedValue)
          .Append("\n```");

        if (childVars.Count > 0)
        {
            int shown = Math.Min(childVars.Count, maxPreviewItems);
            sb.Append('\n');
            for (int i = 0; i < shown; i++)
            {
                var prop = childVars[i];
                var propName = SanitizeInlineCode(prop.Name, 60);
                var propValue = SanitizeInlineCode(TruncateHoverValue(prop.Value, 100), 100);
                sb.Append("\n- `").Append(propName).Append("`: `").Append(propValue).Append('`');
            }

            int declaredTotal = (evalResult.NamedVariables ?? 0) + (evalResult.IndexedVariables ?? 0);
            int totalCount = Math.Max(childVars.Count, declaredTotal);
            if (totalCount > shown)
            {
                sb.Append("\n- … 共 ")
                  .Append(totalCount.ToString(CultureInfo.InvariantCulture))
                  .Append(" 项");
            }
        }

        return sb.ToString();
    }

    private static string TruncateHoverValue(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var normalized = value.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (normalized.Length <= maxLength)
            return normalized;
        return normalized[..Math.Max(1, maxLength - 1)] + "…";
    }

    private static string SanitizeInlineCode(string text, int maxLength)
    {
        var truncated = TruncateHoverValue(text, maxLength);
        return truncated.Replace('`', '\'');
    }

    private static (string Expression, TextRange Range) TryExtractQualifiedDebugExpression(
        EditorDocument document,
        WorkspaceSymbolNavigationAnalyzer.WordMatch wordMatch)
    {
        if (document.IsDisposed || wordMatch.Range.StartLineNumber < 1 || wordMatch.Range.StartLineNumber > document.LineCount)
            return (wordMatch.Word, wordMatch.Range);

        var line = document.GetLineContent(wordMatch.Range.StartLineNumber);
        int startIdx = Math.Clamp(wordMatch.Range.StartColumn - 1, 0, line.Length);
        int endIdx = Math.Clamp(wordMatch.Range.EndColumn - 1, startIdx, line.Length);
        int scan = startIdx;
        while (scan > 0)
        {
            if (line[scan - 1] == '.')
            {
                int prevEnd = scan - 1;
                int prevStart = prevEnd;
                while (prevStart > 0 && (char.IsLetterOrDigit(line[prevStart - 1]) || line[prevStart - 1] == '_'))
                    prevStart--;
                if (prevStart < prevEnd && (char.IsLetter(line[prevStart]) || line[prevStart] == '_'))
                {
                    scan = prevStart;
                    continue;
                }
            }
            break;
        }

        if (scan < startIdx)
        {
            var exprRange = new TextRange(
                wordMatch.Range.StartLineNumber,
                scan + 1,
                wordMatch.Range.StartLineNumber,
                endIdx + 1);
            return (line[scan..endIdx], exprRange);
        }

        return (wordMatch.Word, wordMatch.Range);
    }
}

/// <summary>
/// Dual-engine Go-to-Definition provider: queries real LSP <c>textDocument/definition</c> first,
/// falling back to instant same-file &amp; bounded cross-file declaration lookup.
/// </summary>
internal sealed class WorkspaceDefinitionProvider : IWorkspaceDefinitionProvider
{
    private readonly WorkspaceLanguageQueryHost host;

    public WorkspaceDefinitionProvider(Workbench owner)
        : this(WorkspaceLanguageQueryHost.FromWorkbench(owner))
    {
    }

    public WorkspaceDefinitionProvider(WorkspaceLanguageQueryHost host)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<IReadOnlyList<WorkspaceLocationLink>> ProvideDefinitionAsync(
        EditorDocument document,
        TextPosition position,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ct.IsCancellationRequested || document.IsDisposed)
            return [];

        var docUri = document.Resource;
        var languageId = document.LanguageId;
        var docText = document.GetText();
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspDefinitionAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct).ConfigureAwait(false);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (ct.IsCancellationRequested || wordMatch is not { } match)
            return [];

        return await Task.Run(
            () => WorkspaceSymbolNavigationAnalyzer.FindDefinitions(
                match.Word,
                match.Range,
                position,
                docText,
                docUri,
                languageId,
                workspaceRoot,
                openDocs,
                preferHeadersFirst: false,
                ct),
            ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Dual-engine Go-to-Type-Definition provider: queries real LSP <c>textDocument/typeDefinition</c> first,
/// falling back to inferring the declared type of the variable/parameter/property/field under the cursor
/// and navigating to that type's declaration.
/// </summary>
internal sealed class WorkspaceTypeDefinitionProvider : IWorkspaceTypeDefinitionProvider
{
    private readonly WorkspaceLanguageQueryHost host;

    public WorkspaceTypeDefinitionProvider(Workbench owner)
        : this(WorkspaceLanguageQueryHost.FromWorkbench(owner))
    {
    }

    public WorkspaceTypeDefinitionProvider(WorkspaceLanguageQueryHost host)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<IReadOnlyList<WorkspaceLocationLink>> ProvideTypeDefinitionAsync(
        EditorDocument document,
        TextPosition position,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ct.IsCancellationRequested || document.IsDisposed)
            return [];

        var docUri = document.Resource;
        var languageId = document.LanguageId;
        var docText = document.GetText();
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspTypeDefinitionAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct).ConfigureAwait(false);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (ct.IsCancellationRequested || wordMatch is not { } match)
            return [];

        return await Task.Run(
            () => WorkspaceSymbolNavigationAnalyzer.FindTypeDefinitions(
                match.Word,
                match.Range,
                position,
                docText,
                docUri,
                languageId,
                workspaceRoot,
                openDocs,
                ct),
            ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Dual-engine Go-to-Implementation provider: queries real LSP <c>textDocument/implementation</c> first,
/// falling back to scanning current and workspace files for classes/structs/records implementing or inheriting
/// the target interface or base type.
/// </summary>
internal sealed class WorkspaceImplementationProvider : IWorkspaceImplementationProvider
{
    private readonly WorkspaceLanguageQueryHost host;

    public WorkspaceImplementationProvider(Workbench owner)
        : this(WorkspaceLanguageQueryHost.FromWorkbench(owner))
    {
    }

    public WorkspaceImplementationProvider(WorkspaceLanguageQueryHost host)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<IReadOnlyList<WorkspaceLocationLink>> ProvideImplementationAsync(
        EditorDocument document,
        TextPosition position,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ct.IsCancellationRequested || document.IsDisposed)
            return [];

        var docUri = document.Resource;
        var languageId = document.LanguageId;
        var docText = document.GetText();
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspImplementationAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct).ConfigureAwait(false);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (ct.IsCancellationRequested || wordMatch is not { } match)
            return [];

        return await Task.Run(
            () => WorkspaceSymbolNavigationAnalyzer.FindImplementations(
                match.Word,
                match.Range,
                docText,
                docUri,
                languageId,
                workspaceRoot,
                openDocs,
                ct),
            ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Dual-engine Go-to-Declaration provider: queries real LSP <c>textDocument/declaration</c> first,
/// falling back to C/C++ header declarations or <see cref="WorkspaceDefinitionProvider"/>.
/// </summary>
internal sealed class WorkspaceDeclarationProvider : IWorkspaceDeclarationProvider
{
    private readonly WorkspaceLanguageQueryHost host;
    private readonly WorkspaceDefinitionProvider definitionFallback;

    public WorkspaceDeclarationProvider(Workbench owner)
        : this(WorkspaceLanguageQueryHost.FromWorkbench(owner))
    {
    }

    public WorkspaceDeclarationProvider(
        WorkspaceLanguageQueryHost host,
        WorkspaceDefinitionProvider? definitionFallback = null)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        this.definitionFallback = definitionFallback ?? new WorkspaceDefinitionProvider(host);
    }

    public async Task<IReadOnlyList<WorkspaceLocationLink>> ProvideDeclarationAsync(
        EditorDocument document,
        TextPosition position,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ct.IsCancellationRequested || document.IsDisposed)
            return [];

        var docUri = document.Resource;
        var languageId = document.LanguageId;
        var docText = document.GetText();
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspDeclarationAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct).ConfigureAwait(false);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (ct.IsCancellationRequested || wordMatch is not { } match)
            return [];

        bool isCOrCpp = string.Equals(languageId, "c", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(languageId, "cpp", StringComparison.OrdinalIgnoreCase);
        if (isCOrCpp)
        {
            var headerDecl = await Task.Run(
                () => WorkspaceSymbolNavigationAnalyzer.FindDefinitions(
                    match.Word,
                    match.Range,
                    position,
                    docText,
                    docUri,
                    languageId,
                    workspaceRoot,
                    openDocs,
                    preferHeadersFirst: true,
                    ct),
                ct).ConfigureAwait(false);
            if (headerDecl.Count > 0)
                return headerDecl;
        }

        return await definitionFallback.ProvideDefinitionAsync(document, position, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Dual-engine Find-All-References provider: queries real LSP <c>textDocument/references</c> first,
/// falling back to fast comment- and string-aware word-boundary identifier scanning across current
/// and bounded same-language workspace files.
/// </summary>
internal sealed class WorkspaceReferenceProvider : IWorkspaceReferenceProvider
{
    private readonly WorkspaceLanguageQueryHost host;

    public WorkspaceReferenceProvider(Workbench owner)
        : this(WorkspaceLanguageQueryHost.FromWorkbench(owner))
    {
    }

    public WorkspaceReferenceProvider(WorkspaceLanguageQueryHost host)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<IReadOnlyList<LanguageClientLocation>> ProvideReferencesAsync(
        EditorDocument document,
        TextPosition position,
        bool includeDeclaration = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (ct.IsCancellationRequested || document.IsDisposed)
            return [];

        var docUri = document.Resource;
        var languageId = document.LanguageId;
        var docText = document.GetText();
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

        if (host.RequestLspReferencesAsync is { } lspRefs)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(host.LspTimeoutMs);
                var results = await lspRefs(docUri, position.LineNumber, position.Column, includeDeclaration, timeoutCts.Token).ConfigureAwait(false);
                if (results.Count > 0)
                    return results;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        if (ct.IsCancellationRequested || wordMatch is not { } match)
            return [];

        return await Task.Run(
            () => WorkspaceSymbolNavigationAnalyzer.FindReferences(
                match.Word,
                docText,
                docUri,
                languageId,
                workspaceRoot,
                openDocs,
                includeDeclaration,
                ct),
            ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Fast, reflection-free, comment/string-aware local &amp; bounded workspace symbol engine backing
/// offline/fallback Hover, Definition, TypeDefinition, Implementation, Declaration, and References.
/// </summary>
internal static class WorkspaceSymbolNavigationAnalyzer
{
    private const int MaxWorkspaceFilesToScan = 200;
    private const long MaxFileSizeBytes = 256 * 1024;
    private const int MaxCachedFiles = 256;

    private static readonly ConcurrentDictionary<string, CachedFileSnapshot> FileCache = new(StringComparer.Ordinal);

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".idea", ".venv", "venv",
        "bin", "obj", "node_modules", "dist", "build", "out",
        "artifacts", "__pycache__", ".next", "TestResults",
    };

    private static readonly HashSet<string> CSharpTypeKeywords = new(StringComparer.Ordinal)
    {
        "class", "interface", "struct", "record", "enum", "union", "delegate",
    };

    private static readonly HashSet<string> CSharpControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "catch", "finally",
        "using", "lock", "fixed", "checked", "unchecked", "return", "throw", "yield", "await",
        "new", "nameof", "typeof", "sizeof", "default", "when", "where", "try", "goto", "break",
        "continue", "base", "this", "get", "set", "init", "add", "remove", "var", "class",
        "struct", "interface", "record", "enum", "union", "namespace", "delegate", "event",
        "operator", "implicit", "explicit", "true", "false", "null", "is", "as", "in", "out", "ref",
    };

    private static readonly HashSet<string> CSharpModifierKeywords = new(StringComparer.Ordinal)
    {
        "public", "internal", "protected", "private", "static", "readonly", "const",
        "virtual", "override", "abstract", "sealed", "extern", "unsafe", "async",
        "partial", "new", "required", "volatile", "ref", "file", "scoped", "closed",
    };

    private static readonly HashSet<string> TypeScriptControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "while", "do", "switch", "case", "catch", "finally", "try",
        "return", "throw", "new", "typeof", "instanceof", "void", "delete", "await", "yield",
        "import", "export", "from", "super", "this", "constructor", "function", "class",
        "interface", "type", "enum", "const", "let", "var", "default", "break", "continue",
        "true", "false", "null", "undefined", "as", "extends", "implements",
    };

    private static readonly HashSet<string> CppControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "while", "do", "switch", "case", "catch", "try", "return",
        "throw", "new", "delete", "sizeof", "alignof", "decltype", "goto", "break", "continue",
        "namespace", "using", "typedef", "class", "struct", "union", "enum", "template",
        "typename", "public", "private", "protected", "virtual", "override", "final", "const",
        "constexpr", "static", "inline", "extern", "auto", "true", "false", "nullptr", "this",
    };

    private static readonly Dictionary<string, (string Signature, string Description)> BuiltInQuickHints = new(StringComparer.Ordinal)
    {
        ["async"] = ("keyword async", "Marks a method, lambda expression, or anonymous method as asynchronous so it can use `await`."),
        ["await"] = ("keyword await", "Suspends evaluation of the enclosing `async` method until the awaited asynchronous operation completes."),
        ["var"] = ("keyword var", "Implicitly types a local variable from the compile-time type of its initializer expression."),
        ["record"] = ("keyword record", "Declares a reference or value type with synthesized value-based equality, `with`-expression cloning, and concise primary constructors."),
        ["interface"] = ("keyword interface", "Declares a contract of members that implementing classes, structs, or records must provide."),
        ["class"] = ("keyword class", "Declares a reference type combining state (fields/properties) and behavior (methods/events)."),
        ["struct"] = ("keyword struct", "Declares a value type allocated inline without heap object header overhead."),
        ["enum"] = ("keyword enum", "Declares a distinct value type consisting of a set of named integral constants."),
        ["union"] = ("keyword union", "C# 15 discriminated union type representing one of a closed set of case types safely."),
        ["readonly"] = ("keyword readonly", "Prevents reassignment of a field after construction or marks a struct/member as non-mutating."),
        ["sealed"] = ("keyword sealed", "Prevents other classes from inheriting from this type or overriding this virtual member."),
        ["override"] = ("keyword override", "Provides a new implementation of an inherited `virtual` or `abstract` member."),
        ["virtual"] = ("keyword virtual", "Allows a method, property, indexer, or event to be overridden in derived types."),
        ["abstract"] = ("keyword abstract", "Indicates an incomplete type or member that must be implemented by derived classes."),
        ["partial"] = ("keyword partial", "Splits the definition of a class, struct, interface, record, or method across multiple source files."),
        ["public"] = ("keyword public", "Access modifier granting unrestricted access to a type or member from any assembly."),
        ["private"] = ("keyword private", "Access modifier restricting access to the containing type."),
        ["protected"] = ("keyword protected", "Access modifier restricting access to the containing type and derived types."),
        ["internal"] = ("keyword internal", "Access modifier restricting access to code within the same assembly."),
        ["static"] = ("keyword static", "Declares a member or type that belongs to the type itself rather than a specific instance."),
        ["namespace"] = ("keyword namespace", "Declares a scope that organizes related types and prevents naming collisions."),
        ["using"] = ("keyword using", "Imports types from a namespace, defines a type alias, or ensures deterministic disposal of an `IDisposable` resource."),
        ["return"] = ("keyword return", "Terminates execution of the current method and optionally returns a value to the caller."),
        ["string"] = ("sealed class System.String", "Represents immutable UTF-16 text (`System.String`)."),
        ["int"] = ("readonly struct System.Int32", "Represents a 32-bit signed integer (`System.Int32`)."),
        ["long"] = ("readonly struct System.Int64", "Represents a 64-bit signed integer (`System.Int64`)."),
        ["bool"] = ("readonly struct System.Boolean", "Represents a Boolean (`true` or `false`) value (`System.Boolean`)."),
        ["double"] = ("readonly struct System.Double", "Represents a double-precision 64-bit IEEE 754 floating-point number (`System.Double`)."),
        ["decimal"] = ("readonly struct System.Decimal", "Represents a 128-bit base-10 floating-point number suited for financial calculations."),
        ["void"] = ("keyword void", "Specifies that a method does not return a value."),
        ["object"] = ("class System.Object", "Ultimate base class of all types in the .NET type hierarchy (`System.Object`)."),
        ["Task"] = ("class System.Threading.Tasks.Task", "Represents an asynchronous operation that can be awaited with `await`."),
        ["ValueTask"] = ("readonly struct System.Threading.Tasks.ValueTask", "Allocation-free value-type awaitable representing a synchronous result or an asynchronous `Task`."),
        ["CancellationToken"] = ("readonly struct System.Threading.CancellationToken", "Propagates notification that asynchronous or long-running operations should be canceled."),
        ["Func"] = ("delegate TResult System.Func<..., out TResult>", "Encapsulates a method that accepts zero or more parameters and returns a value of type `TResult`."),
        ["Action"] = ("delegate void System.Action<...>", "Encapsulates a method that accepts zero or more parameters and does not return a value."),
        ["IEnumerable"] = ("interface System.Collections.Generic.IEnumerable<out T>", "Exposes an enumerator supporting simple iteration over a sequence of elements of type `T`."),
        ["IReadOnlyList"] = ("interface System.Collections.Generic.IReadOnlyList<out T>", "Represents a read-only indexed collection of elements of type `T`."),
        ["Uri"] = ("class System.Uri", "Provides an object representation of a Uniform Resource Identifier (URI)."),
        ["Guid"] = ("readonly struct System.Guid", "Represents a 128-bit globally unique identifier (UUID)."),
        ["Promise"] = ("interface Promise<T>", "Represents the eventual completion or failure of an asynchronous JavaScript/TypeScript operation."),
        ["function"] = ("keyword function", "Declares a callable JavaScript/TypeScript function."),
        ["const"] = ("keyword const", "Declares a block-scoped constant binding or compile-time constant value."),
        ["let"] = ("keyword let", "Declares a mutable block-scoped variable."),
        ["def"] = ("keyword def", "Defines a Python function or method."),
        ["None"] = ("constant None", "The sole singleton instance of Python's `NoneType`, representing the absence of a value."),
        ["is"] = ("keyword is", "Checks if the runtime type or value of an expression matches a given pattern (e.g., `x is Type y` or `x is not null`)."),
        ["not"] = ("keyword not", "Negates a pattern in C# pattern matching (e.g., `is not null` or `is not MyType value`)."),
        ["if"] = ("keyword if", "Conditionally executes a statement or block when a Boolean expression evaluates to `true`."),
        ["else"] = ("keyword else", "Defines the fallback branch executed when the preceding `if` condition is `false`."),
        ["new"] = ("keyword new", "Creates an instance of a type, invokes a constructor, or hides an inherited member."),
        ["this"] = ("keyword this", "Refers to the current instance of the enclosing class or struct."),
        ["base"] = ("keyword base", "Accesses members of the immediate base class from within a derived class."),
        ["foreach"] = ("keyword foreach", "Iterates over every element of an enumerable collection (`IEnumerable` / `IAsyncEnumerable`)."),
        ["for"] = ("keyword for", "Executes a loop with explicit initializer, condition, and iterator expressions."),
        ["while"] = ("keyword while", "Repeatedly executes a loop body while the specified condition evaluates to `true`."),
        ["switch"] = ("keyword switch", "Selects an execution branch or expression result by matching a value against patterns."),
        ["try"] = ("keyword try", "Defines a guarded block whose exceptions can be handled by `catch` or finalized by `finally`."),
        ["catch"] = ("keyword catch", "Handles an exception thrown inside the associated `try` block."),
        ["finally"] = ("keyword finally", "Executes cleanup logic regardless of whether the preceding `try` block succeeded or threw."),
        ["throw"] = ("keyword throw", "Signals an exception condition during program execution."),
        ["out"] = ("keyword out", "Passes an argument by reference and requires the called method to assign it before returning."),
        ["ref"] = ("keyword ref", "Passes or returns a variable by reference rather than by value."),
        ["float"] = ("readonly struct System.Single", "Represents a single-precision 32-bit IEEE 754 floating-point number (`System.Single`)."),
        ["null"] = ("literal null", "Represents a null reference that does not refer to any object."),
        ["true"] = ("literal true", "Boolean literal representing logical truth."),
        ["false"] = ("literal false", "Boolean literal representing logical falsehood."),
    };

    private sealed record CachedFileSnapshot(long LastWriteTicks, long FileLength, string Text, string[] Lines);

    internal sealed record WordMatch(string Word, TextRange Range);

    internal enum SymbolDeclCategory
    {
        Type = 0,
        Member = 1,
        VariableOrParam = 2,
    }

    internal sealed record DiscoveredDeclaration(
        Uri FileUri,
        string FileDisplayName,
        string SymbolName,
        string Signature,
        string? DocumentationMarkdown,
        SymbolDeclCategory Category,
        int LineNumber,
        int StartColumn,
        int EndColumn,
        int LineEndColumn,
        bool IsCurrentFile);

    public static string NormalizePathKey(string path)
    {
        try
        {
            var normalized = AwA.Code.Core.LanguageServices.LanguageServerConfigParser.NormalizePathWithRealTarget(path);
            return OperatingSystem.IsLinux() ? normalized : normalized.ToLowerInvariant();
        }
        catch
        {
            var full = Path.GetFullPath(path);
            return OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
        }
    }

    public static async Task<IReadOnlyList<WorkspaceLocationLink>> TryQueryLspLocationsAsync(
        Func<Uri, int, int, CancellationToken, Task<IReadOnlyList<LanguageClientLocation>>>? lspQuery,
        Uri documentUri,
        TextPosition position,
        TextRange? originSelectionRange,
        int timeoutMs,
        CancellationToken ct)
    {
        if (lspQuery is null)
            return [];

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            var locations = await lspQuery(documentUri, position.LineNumber, position.Column, timeoutCts.Token).ConfigureAwait(false);
            if (locations.Count == 0)
                return [];

            var links = new WorkspaceLocationLink[locations.Count];
            for (int i = 0; i < locations.Count; i++)
            {
                var loc = locations[i];
                var range = new TextRange(
                    Math.Max(1, loc.StartLineNumber),
                    Math.Max(1, loc.StartColumn),
                    Math.Max(1, loc.EndLineNumber),
                    Math.Max(1, loc.EndColumn));
                links[i] = new WorkspaceLocationLink(loc.TargetUri, range, range, originSelectionRange, IsFromLsp: true);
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

    public static WordMatch? TryExtractWordAtPosition(EditorDocument document, TextPosition position)
    {
        if (document.IsDisposed || position.LineNumber < 1 || position.LineNumber > document.LineCount)
            return null;

        var line = document.GetLineContent(position.LineNumber);
        return TryExtractWordInLine(line, position.LineNumber, position.Column);
    }

    public static WordMatch? TryExtractWordInLine(string line, int lineNumber, int column)
    {
        if (string.IsNullOrEmpty(line))
            return null;

        int idx = Math.Clamp(column - 1, 0, line.Length);
        if (idx == line.Length || !IsIdentifierPart(line[idx]))
        {
            if (idx > 0 && IsIdentifierPart(line[idx - 1]))
                idx--;
            else
                return null;
        }

        int start = idx;
        while (start > 0 && IsIdentifierPart(line[start - 1]))
            start--;

        int end = idx + 1;
        while (end < line.Length && IsIdentifierPart(line[end]))
            end++;

        if (end <= start || !IsIdentifierStart(line[start]))
            return null;

        var word = line[start..end];
        return new WordMatch(word, new TextRange(lineNumber, start + 1, lineNumber, end + 1));
    }

    public static WorkspaceHoverResult? BuildLocalHover(
        string symbolName,
        TextRange wordRange,
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lang = NormalizeLanguage(languageId);
        var declarations = CollectDeclarationsForSymbol(
            symbolName,
            documentText,
            documentUri,
            lang,
            workspaceRoot,
            openDocs,
            typesOnly: false,
            preferHeadersFirst: false,
            ct);

        if (declarations.Count > 0)
        {
            var best = declarations[0];
            var fence = CodeFenceLanguageFor(lang);
            var sb = new StringBuilder();
            sb.Append("```").Append(fence).Append('\n');
            sb.Append(best.Signature).Append('\n');
            sb.Append("```");

            if (!string.IsNullOrWhiteSpace(best.DocumentationMarkdown))
            {
                sb.Append("\n\n").Append(best.DocumentationMarkdown);
            }

            sb.Append("\n\n*定义于 `")
              .Append(best.FileDisplayName)
              .Append(':')
              .Append(best.LineNumber.ToString(CultureInfo.InvariantCulture))
              .Append("`*");

            return new WorkspaceHoverResult(sb.ToString(), wordRange, IsFromLsp: false);
        }

        if (BuiltInQuickHints.TryGetValue(symbolName, out var builtIn))
        {
            var fence = CodeFenceLanguageFor(lang);
            var md = $"```{fence}\n{builtIn.Signature}\n```\n\n{builtIn.Description}";
            return new WorkspaceHoverResult(md, wordRange, IsFromLsp: false);
        }

        return null;
    }

    public static IReadOnlyList<WorkspaceLocationLink> FindDefinitions(
        string symbolName,
        TextRange originRange,
        TextPosition originPos,
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        bool preferHeadersFirst,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lang = NormalizeLanguage(languageId);
        var decls = CollectDeclarationsForSymbol(
            symbolName,
            documentText,
            documentUri,
            lang,
            workspaceRoot,
            openDocs,
            typesOnly: false,
            preferHeadersFirst,
            ct);

        if (decls.Count == 0)
            return [];

        var links = new List<WorkspaceLocationLink>(decls.Count);
        for (int i = 0; i < decls.Count; i++)
        {
            var d = decls[i];
            var targetRange = new TextRange(d.LineNumber, 1, d.LineNumber, Math.Max(d.EndColumn, d.LineEndColumn));
            var selRange = new TextRange(d.LineNumber, d.StartColumn, d.LineNumber, d.EndColumn);
            links.Add(new WorkspaceLocationLink(d.FileUri, targetRange, selRange, originRange, IsFromLsp: false));
        }

        // If multiple definitions exist and the first is the exact position the user is already standing on, keep it
        // unless another declaration (e.g. partial / cross-file) is preferred.
        return links;
    }

    public static IReadOnlyList<WorkspaceLocationLink> FindTypeDefinitions(
        string symbolName,
        TextRange originRange,
        TextPosition originPos,
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lang = NormalizeLanguage(languageId);
        var lines = SplitLines(documentText);

        // 1. Infer declared type name(s) of the variable / parameter / field / property under the cursor.
        var candidateTypes = InferDeclaredTypeNames(symbolName, originPos.LineNumber, lines, lang);

        // 2. Also consider the symbol itself if the cursor is directly on a type name.
        if (!candidateTypes.Contains(symbolName, StringComparer.Ordinal))
            candidateTypes.Add(symbolName);

        for (int i = 0; i < candidateTypes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var typeName = candidateTypes[i];
            if (string.IsNullOrWhiteSpace(typeName) || IsControlKeyword(typeName, lang))
                continue;

            var decls = CollectDeclarationsForSymbol(
                typeName,
                documentText,
                documentUri,
                lang,
                workspaceRoot,
                openDocs,
                typesOnly: true,
                preferHeadersFirst: false,
                ct);

            if (decls.Count > 0)
            {
                var links = new WorkspaceLocationLink[decls.Count];
                for (int j = 0; j < decls.Count; j++)
                {
                    var d = decls[j];
                    var targetRange = new TextRange(d.LineNumber, 1, d.LineNumber, Math.Max(d.EndColumn, d.LineEndColumn));
                    var selRange = new TextRange(d.LineNumber, d.StartColumn, d.LineNumber, d.EndColumn);
                    links[j] = new WorkspaceLocationLink(d.FileUri, targetRange, selRange, originRange, IsFromLsp: false);
                }
                return links;
            }
        }

        return [];
    }

    public static IReadOnlyList<WorkspaceLocationLink> FindImplementations(
        string targetSymbolName,
        TextRange originRange,
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var lang = NormalizeLanguage(languageId);
        if (string.IsNullOrWhiteSpace(targetSymbolName) || IsControlKeyword(targetSymbolName, lang))
            return [];

        var results = new List<WorkspaceLocationLink>();
        var seen = new HashSet<(string UriKey, int Line, int Col)>();

        void ScanFile(Uri fileUri, string[] fileLines)
        {
            ct.ThrowIfCancellationRequested();
            var matches = FindImplementersInLines(fileLines, targetSymbolName, lang);
            for (int i = 0; i < matches.Count; i++)
            {
                var (line, startCol, endCol, lineEndCol) = matches[i];
                var key = (fileUri.AbsoluteUri, line, startCol);
                if (!seen.Add(key))
                    continue;
                var targetRange = new TextRange(line, 1, line, Math.Max(endCol, lineEndCol));
                var selRange = new TextRange(line, startCol, line, endCol);
                results.Add(new WorkspaceLocationLink(fileUri, targetRange, selRange, originRange, IsFromLsp: false));
            }
        }

        var currentLines = SplitLines(documentText);
        ScanFile(documentUri, currentLines);

        foreach (var (peerUri, _, peerLines) in EnumeratePeerDocuments(documentUri, lang, workspaceRoot, openDocs, ct))
            ScanFile(peerUri, peerLines);

        return results;
    }

    public static IReadOnlyList<LanguageClientLocation> FindReferences(
        string symbolName,
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        bool includeDeclaration,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(symbolName))
            return [];

        var lang = NormalizeLanguage(languageId);
        bool isPython = lang == "python";
        var results = new List<LanguageClientLocation>();

        void ScanDocument(Uri uri, string text)
        {
            ct.ThrowIfCancellationRequested();
            HashSet<(int Line, int StartCol)>? excludedDecls = null;
            if (!includeDeclaration)
            {
                var lines = SplitLines(text);
                var decls = ExtractDeclarationsFromLines(uri, text, lines, symbolName, lang, typesOnly: false, isCurrentFile: true);
                if (decls.Count > 0)
                {
                    excludedDecls = [];
                    for (int i = 0; i < decls.Count; i++)
                        excludedDecls.Add((decls[i].LineNumber, decls[i].StartColumn));
                }
            }

            ScanIdentifierReferencesInText(text, uri, symbolName, isPython, excludedDecls, results, ct);
        }

        ScanDocument(documentUri, documentText);
        foreach (var (peerUri, peerText, _) in EnumeratePeerDocuments(documentUri, lang, workspaceRoot, openDocs, ct))
            ScanDocument(peerUri, peerText);

        results.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.TargetUri.AbsoluteUri, b.TargetUri.AbsoluteUri);
            if (cmp != 0) return cmp;
            cmp = a.StartLineNumber.CompareTo(b.StartLineNumber);
            if (cmp != 0) return cmp;
            return a.StartColumn.CompareTo(b.StartColumn);
        });

        return results;
    }

    // =========================================================================
    // Declaration Extraction & Ranking
    // =========================================================================

    private static List<DiscoveredDeclaration> CollectDeclarationsForSymbol(
        string symbolName,
        string documentText,
        Uri documentUri,
        string lang,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        bool typesOnly,
        bool preferHeadersFirst,
        CancellationToken ct)
    {
        var all = new List<DiscoveredDeclaration>();
        var currentLines = SplitLines(documentText);
        all.AddRange(ExtractDeclarationsFromLines(documentUri, documentText, currentLines, symbolName, lang, typesOnly, isCurrentFile: true));

        foreach (var (peerUri, peerText, peerLines) in EnumeratePeerDocuments(documentUri, lang, workspaceRoot, openDocs, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!peerText.Contains(symbolName, StringComparison.Ordinal))
                continue;
            all.AddRange(ExtractDeclarationsFromLines(peerUri, peerText, peerLines, symbolName, lang, typesOnly, isCurrentFile: false));
        }

        all.Sort((a, b) =>
        {
            if (preferHeadersFirst)
            {
                int ah = IsHeaderFile(a.FileUri) ? 0 : 1;
                int bh = IsHeaderFile(b.FileUri) ? 0 : 1;
                if (ah != bh) return ah.CompareTo(bh);
            }

            int catCmp = ((int)a.Category).CompareTo((int)b.Category);
            if (catCmp != 0) return catCmp;

            int curCmp = (a.IsCurrentFile ? 0 : 1).CompareTo(b.IsCurrentFile ? 0 : 1);
            if (curCmp != 0) return curCmp;

            int docCmp = (string.IsNullOrWhiteSpace(a.DocumentationMarkdown) ? 1 : 0)
                .CompareTo(string.IsNullOrWhiteSpace(b.DocumentationMarkdown) ? 1 : 0);
            if (docCmp != 0) return docCmp;

            int fileCmp = StringComparer.OrdinalIgnoreCase.Compare(a.FileDisplayName, b.FileDisplayName);
            if (fileCmp != 0) return fileCmp;

            return a.LineNumber.CompareTo(b.LineNumber);
        });

        return all;
    }

    private static List<DiscoveredDeclaration> ExtractDeclarationsFromLines(
        Uri fileUri,
        string rawText,
        string[] lines,
        string targetSymbol,
        string lang,
        bool typesOnly,
        bool isCurrentFile)
    {
        if (!rawText.Contains(targetSymbol, StringComparison.Ordinal))
            return [];

        var results = new List<DiscoveredDeclaration>();
        var fileName = GetDisplayFileName(fileUri);

        if (lang == "python")
        {
            ExtractPythonDeclarations(fileUri, fileName, lines, targetSymbol, typesOnly, isCurrentFile, results);
            return results;
        }

        bool inBlockComment = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var codeLine = StripBlockAndLineComments(rawLine, ref inBlockComment);
            if (string.IsNullOrWhiteSpace(codeLine) || !codeLine.Contains(targetSymbol, StringComparison.Ordinal))
                continue;

            int lineNum = i + 1;
            var trimmed = codeLine.Trim();

            if (lang == "csharp")
            {
                if (TryMatchCSharpDeclaration(rawLine, trimmed, targetSymbol, typesOnly, out var category, out var startCol, out var endCol, out var sig))
                {
                    var doc = ExtractCSharpDocComment(lines, i);
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, sig, doc, category, lineNum, startCol, endCol, rawLine.Length + 1, isCurrentFile));
                }
            }
            else if (lang is "typescript" or "javascript")
            {
                if (TryMatchTypeScriptDeclaration(rawLine, trimmed, targetSymbol, typesOnly, out var category, out var startCol, out var endCol, out var sig))
                {
                    var doc = ExtractCStyleDocComment(lines, i);
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, sig, doc, category, lineNum, startCol, endCol, rawLine.Length + 1, isCurrentFile));
                }
            }
            else if (lang is "c" or "cpp")
            {
                if (TryMatchCppDeclaration(rawLine, trimmed, targetSymbol, typesOnly, out var category, out var startCol, out var endCol, out var sig))
                {
                    var doc = ExtractCStyleDocComment(lines, i);
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, sig, doc, category, lineNum, startCol, endCol, rawLine.Length + 1, isCurrentFile));
                }
            }
        }

        return results;
    }

    private static bool TryMatchCSharpDeclaration(
        string rawLine,
        string trimmed,
        string targetSymbol,
        bool typesOnly,
        out SymbolDeclCategory category,
        out int startCol,
        out int endCol,
        out string signature)
    {
        category = SymbolDeclCategory.Member;
        startCol = 1;
        endCol = 1;
        signature = string.Empty;

        bool isUsingDirective = trimmed.StartsWith("using ", StringComparison.Ordinal) &&
            !trimmed.StartsWith("using var ", StringComparison.Ordinal) &&
            !trimmed.StartsWith("using (", StringComparison.Ordinal) &&
            !trimmed.Contains('=');

        if (isUsingDirective ||
            trimmed.StartsWith("return ", StringComparison.Ordinal) ||
            trimmed.StartsWith("throw ", StringComparison.Ordinal) ||
            trimmed.StartsWith("case ", StringComparison.Ordinal) ||
            trimmed.StartsWith('['))
        {
            return false;
        }

        var tokens = TokenizeHeaderWords(trimmed);
        if (tokens.Count < 2)
            return false;

        // 1. Type declarations: class / interface / struct / record / enum / union / delegate
        for (int t = 0; t < tokens.Count - 1; t++)
        {
            var kw = tokens[t];
            if (!CSharpTypeKeywords.Contains(kw))
                continue;

            int nameIdx = t + 1;
            if (kw == "record" && nameIdx < tokens.Count - 1 && (tokens[nameIdx] == "class" || tokens[nameIdx] == "struct"))
                nameIdx++;
            if (kw == "delegate")
            {
                // delegate ReturnType Name(...)
                int parenIdx = trimmed.IndexOf('(');
                if (parenIdx > 0)
                {
                    var beforeParen = trimmed[..parenIdx].TrimEnd();
                    if (TryExtractTrailingIdentifier(beforeParen, out var delName) &&
                        string.Equals(delName, targetSymbol, StringComparison.Ordinal) &&
                        TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                    {
                        category = SymbolDeclCategory.Type;
                        signature = CleanSignatureLine(rawLine);
                        return true;
                    }
                }
                continue;
            }

            if (nameIdx < tokens.Count && string.Equals(StripGenericSuffix(tokens[nameIdx]), targetSymbol, StringComparison.Ordinal))
            {
                // Ensure the type keyword isn't inside a generic constraint like "where T : class"
                if (t > 0 && tokens[t - 1] == ":")
                    continue;

                if (TryFindSymbolColumnsAfterKeyword(rawLine, kw, targetSymbol, out startCol, out endCol))
                {
                    category = SymbolDeclCategory.Type;
                    signature = CleanSignatureLine(rawLine);
                    return true;
                }
            }
        }

        if (typesOnly)
            return false;

        // 2. Method / constructor declaration: ... TargetSymbol<T>(...)
        int openParen = FindMethodNameParen(trimmed, targetSymbol);
        if (openParen > 0)
        {
            var beforeTarget = trimmed[..openParen].TrimEnd();
            int symPos = beforeTarget.LastIndexOf(targetSymbol, StringComparison.Ordinal);
            if (symPos >= 0)
            {
                var prefix = beforeTarget[..symPos].Trim();
                // Reject invocations like "obj.Foo()" or "await Foo()" or "new Foo()" or "return Foo()"
                if (!prefix.EndsWith('.') && !prefix.EndsWith("->", StringComparison.Ordinal) &&
                    !EndsWithInvocationPrefix(prefix))
                {
                    var prefixWords = TokenizeHeaderWords(prefix);
                    if (prefixWords.Count > 0 && !CSharpControlKeywords.Contains(prefixWords[0]))
                    {
                        if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                        {
                            category = SymbolDeclCategory.Member;
                            signature = CleanSignatureLine(rawLine);
                            return true;
                        }
                    }
                }
            }
        }

        // 3. Property / field / event / const / local variable declaration: [modifiers] Type TargetSymbol { ... } / => / = / ;
        if (TryMatchCSharpMemberOrLocal(rawLine, trimmed, targetSymbol, out category, out startCol, out endCol))
        {
            signature = CleanSignatureLine(rawLine);
            return true;
        }

        // 4. Pattern-matching variables (`is [not] Type name`), `out`/`foreach`/`catch` locals, and parameters.
        if (TryMatchCSharpPatternOrScopedVariable(rawLine, trimmed, targetSymbol, out startCol, out endCol, out signature))
        {
            category = SymbolDeclCategory.VariableOrParam;
            return true;
        }

        return false;
    }

    private static bool TryMatchCSharpPatternOrScopedVariable(
        string rawLine,
        string trimmed,
        string targetSymbol,
        out int startCol,
        out int endCol,
        out string signature)
    {
        startCol = 1;
        endCol = 1;
        signature = string.Empty;

        if (CSharpControlKeywords.Contains(targetSymbol) || CSharpModifierKeywords.Contains(targetSymbol))
            return false;

        int symIdx = FindWholeWordIndex(trimmed, targetSymbol, 0);
        while (symIdx >= 0)
        {
            int afterIdx = symIdx + targetSymbol.Length;
            while (afterIdx < trimmed.Length && char.IsWhiteSpace(trimmed[afterIdx]))
                afterIdx++;

            char nextChar = afterIdx < trimmed.Length ? trimmed[afterIdx] : '\0';
            string afterRest = afterIdx < trimmed.Length ? trimmed[afterIdx..] : string.Empty;
            var beforeSym = trimmed[..symIdx].TrimEnd();

            // A) C# pattern-matching variable: `is [not] TypeName targetSymbol` or `is { ... } targetSymbol`
            bool validPatternFollower = nextChar is '\0' or ')' or '&' or '|' or ':' or '{' or ';' ||
                afterRest.StartsWith("when ", StringComparison.Ordinal) ||
                afterRest.StartsWith("and ", StringComparison.Ordinal) ||
                afterRest.StartsWith("or ", StringComparison.Ordinal) ||
                afterRest.StartsWith("=>", StringComparison.Ordinal);

            if (validPatternFollower && TryExtractCSharpPatternDeclaredType(beforeSym, out var patternType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                {
                    signature = string.IsNullOrEmpty(patternType)
                        ? $"var {targetSymbol}"
                        : $"{patternType} {targetSymbol}";
                    return true;
                }
            }

            // B) `out var targetSymbol` / `out TypeName targetSymbol`
            bool validOutFollower = nextChar is ')' or ',' or ';';
            if (validOutFollower && TryExtractCSharpOutVariableType(beforeSym, out var outType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                {
                    signature = $"{outType} {targetSymbol}";
                    return true;
                }
            }

            // C) `foreach (TypeName targetSymbol in ...)`
            if (afterRest.StartsWith("in ", StringComparison.Ordinal) &&
                trimmed.Contains("foreach", StringComparison.Ordinal) &&
                TryExtractTrailingTypeBeforeVariable(beforeSym, out var foreachType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                {
                    signature = $"{foreachType} {targetSymbol}";
                    return true;
                }
            }

            // D) `catch (ExceptionType targetSymbol)`
            if (nextChar == ')' &&
                trimmed.StartsWith("catch", StringComparison.Ordinal) &&
                TryExtractTrailingTypeBeforeVariable(beforeSym, out var catchType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                {
                    signature = $"{catchType} {targetSymbol}";
                    return true;
                }
            }

            // E) `using (var targetSymbol = ...)` or `using var targetSymbol = ...` or `await using var targetSymbol = ...`
            if (nextChar == '=' &&
                !(afterIdx + 1 < trimmed.Length && trimmed[afterIdx + 1] == '=') &&
                (trimmed.StartsWith("using ", StringComparison.Ordinal) ||
                 trimmed.StartsWith("using(", StringComparison.Ordinal) ||
                 trimmed.StartsWith("await using ", StringComparison.Ordinal)) &&
                TryExtractTrailingTypeBeforeVariable(beforeSym, out var usingType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                {
                    signature = CleanSignatureLine(rawLine);
                    return true;
                }
            }

            // F) Method / constructor / record parameter: `(TypeName targetSymbol)` or `(..., TypeName targetSymbol = default)`
            bool validParamFollower = nextChar is ')' or ',' or '=';
            if (validParamFollower &&
                !(nextChar == '=' && afterIdx + 1 < trimmed.Length && trimmed[afterIdx + 1] == '=') &&
                TryExtractCSharpParameterType(trimmed, symIdx, out var paramType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                {
                    signature = $"(parameter) {paramType} {targetSymbol}";
                    return true;
                }
            }

            symIdx = FindWholeWordIndex(trimmed, targetSymbol, symIdx + targetSymbol.Length);
        }

        return false;
    }

    private static bool TryExtractCSharpPatternDeclaredType(string beforeSym, out string declaredType)
    {
        declaredType = string.Empty;
        if (string.IsNullOrEmpty(beforeSym))
            return false;

        int isIdx = LastWholeWordIndex(beforeSym, "is");
        if (isIdx < 0)
            return false;

        var afterIs = beforeSym[(isIdx + 2)..].Trim();
        if (afterIs.Length == 0)
            return false;

        if (afterIs.StartsWith("not ", StringComparison.Ordinal))
            afterIs = afterIs[4..].TrimStart();

        if (afterIs.Length == 0)
            return false;

        // Property pattern with designation: `is { Prop: val } name`
        if (afterIs.StartsWith('{') && afterIs.EndsWith('}'))
        {
            declaredType = "var";
            return true;
        }

        // Reject logical/comparison expressions inside `is` that are not a single type pattern.
        if (afterIs.Contains("&&", StringComparison.Ordinal) ||
            afterIs.Contains("||", StringComparison.Ordinal) ||
            afterIs.Contains(';') ||
            afterIs.Contains('='))
        {
            return false;
        }

        // Optional property pattern suffix after type: `is MyType { Count: > 0 } name`
        int braceIdx = afterIs.IndexOf('{');
        var typePart = braceIdx > 0 ? afterIs[..braceIdx].Trim() : afterIs;
        if (!IsPlausibleCSharpTypeExpression(typePart))
            return false;

        declaredType = typePart;
        return true;
    }

    private static bool TryExtractCSharpOutVariableType(string beforeSym, out string declaredType)
    {
        declaredType = string.Empty;
        if (string.IsNullOrEmpty(beforeSym))
            return false;

        int outIdx = LastWholeWordIndex(beforeSym, "out");
        if (outIdx < 0)
            return false;

        var afterOut = beforeSym[(outIdx + 3)..].Trim();
        if (afterOut.Length == 0 || !IsPlausibleCSharpTypeExpression(afterOut))
            return false;

        declaredType = $"out {afterOut}";
        return true;
    }

    private static bool TryExtractTrailingTypeBeforeVariable(string beforeSym, out string declaredType)
    {
        declaredType = string.Empty;
        if (string.IsNullOrEmpty(beforeSym))
            return false;

        int boundary = beforeSym.LastIndexOfAny(['(', ',']);
        var segment = boundary >= 0 ? beforeSym[(boundary + 1)..].Trim() : beforeSym.Trim();
        if (segment.StartsWith("await ", StringComparison.Ordinal))
            segment = segment[6..].TrimStart();
        if (segment.StartsWith("using ", StringComparison.Ordinal))
            segment = segment[6..].TrimStart();

        if (!IsPlausibleCSharpTypeExpression(segment))
            return false;

        declaredType = segment;
        return true;
    }

    private static bool TryExtractCSharpParameterType(string trimmed, int symIdx, out string paramType)
    {
        paramType = string.Empty;
        // Skip statements that are obviously control flow (`if (...)`, `while (...)`, `for (...)`, `switch (...)`).
        if (trimmed.StartsWith("if", StringComparison.Ordinal) ||
            trimmed.StartsWith("while", StringComparison.Ordinal) ||
            trimmed.StartsWith("for", StringComparison.Ordinal) ||
            trimmed.StartsWith("switch", StringComparison.Ordinal) ||
            trimmed.StartsWith("return", StringComparison.Ordinal) ||
            trimmed.StartsWith("new ", StringComparison.Ordinal))
        {
            return false;
        }

        var beforeSym = trimmed[..symIdx];
        int segStart = beforeSym.LastIndexOfAny(['(', ',']);
        string segment = segStart >= 0 ? beforeSym[(segStart + 1)..].Trim() : beforeSym.Trim();
        if (string.IsNullOrEmpty(segment))
            return false;

        // If the segment had no leading '(' or ',', only allow multi-line parameter continuation lines
        // where the line starts with a type/modifier and ends with ',' or ')' (not arbitrary assignments).
        if (segStart < 0 && !trimmed.EndsWith(',') && !trimmed.EndsWith(')') && !trimmed.EndsWith('{'))
            return false;

        // Strip leading attributes like `[NotNull]` and parameter modifiers (`this`, `params`, `in`, `ref`, `out`, `scoped`).
        while (segment.StartsWith('['))
        {
            int closeAttr = segment.IndexOf(']');
            if (closeAttr < 0)
                return false;
            segment = segment[(closeAttr + 1)..].TrimStart();
        }

        string[] paramModifiers = ["this ", "params ", "scoped ", "ref readonly ", "ref ", "out ", "in "];
        bool stripped = true;
        while (stripped)
        {
            stripped = false;
            for (int i = 0; i < paramModifiers.Length; i++)
            {
                if (segment.StartsWith(paramModifiers[i], StringComparison.Ordinal))
                {
                    segment = segment[paramModifiers[i].Length..].TrimStart();
                    stripped = true;
                    break;
                }
            }
        }

        if (!IsPlausibleCSharpTypeExpression(segment))
            return false;

        paramType = segment;
        return true;
    }

    private static bool IsPlausibleCSharpTypeExpression(string expr)
    {
        if (string.IsNullOrWhiteSpace(expr) || expr.Length > 120)
            return false;

        if (string.Equals(expr, "var", StringComparison.Ordinal))
            return true;

        if (CSharpControlKeywords.Contains(expr) || CSharpModifierKeywords.Contains(expr))
            return false;

        // Allow qualified/generic/nullable/array/tuple type names, disallow operators/quotes/semicolons.
        if (expr.IndexOfAny(['"', '\'', ';', '=', '{', '}', '+', '-', '/', '%', '!', '&', '|']) >= 0)
            return false;

        char first = expr[0];
        if (!(char.IsLetter(first) || first is '_' or '(' or '@'))
            return false;

        // Ensure there are no whitespace-separated bare words outside angle brackets / parens.
        int angleDepth = 0;
        int parenDepth = 0;
        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '<') angleDepth++;
            else if (c == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (char.IsWhiteSpace(c) && angleDepth == 0 && parenDepth == 0)
                return false;
        }

        return angleDepth == 0 && parenDepth == 0;
    }

    private static int LastWholeWordIndex(string text, string word)
    {
        int idx = text.LastIndexOf(word, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !(char.IsLetterOrDigit(text[idx - 1]) || text[idx - 1] == '_');
            int after = idx + word.Length;
            bool rightOk = after >= text.Length || !(char.IsLetterOrDigit(text[after]) || text[after] == '_');
            if (leftOk && rightOk)
                return idx;
            idx = idx > 0 ? text.LastIndexOf(word, idx - 1, StringComparison.Ordinal) : -1;
        }
        return -1;
    }

    private static bool TryMatchCSharpMemberOrLocal(
        string rawLine,
        string trimmed,
        string targetSymbol,
        out SymbolDeclCategory category,
        out int startCol,
        out int endCol)
    {
        category = SymbolDeclCategory.Member;
        startCol = 1;
        endCol = 1;

        int symIdx = FindWholeWordIndex(trimmed, targetSymbol, 0);
        while (symIdx >= 0)
        {
            int afterIdx = symIdx + targetSymbol.Length;
            while (afterIdx < trimmed.Length && char.IsWhiteSpace(trimmed[afterIdx]))
                afterIdx++;

            bool validSuffix = afterIdx < trimmed.Length && trimmed[afterIdx] is '{' or ';' or '=' or ',';
            if (validSuffix && !(afterIdx + 1 < trimmed.Length && trimmed[afterIdx] == '=' && trimmed[afterIdx + 1] == '='))
            {
                var prefix = trimmed[..symIdx].TrimEnd();
                if (!string.IsNullOrEmpty(prefix) && !prefix.EndsWith('.') && !prefix.EndsWith('(') && !prefix.EndsWith(','))
                {
                    var prefixTokens = TokenizeHeaderWords(prefix);
                    if (prefixTokens.Count >= 1)
                    {
                        bool hasMemberModifier = false;
                        for (int i = 0; i < prefixTokens.Count; i++)
                        {
                            if (CSharpModifierKeywords.Contains(prefixTokens[i]))
                            {
                                hasMemberModifier = true;
                                break;
                            }
                        }

                        var first = prefixTokens[0];
                        bool isVarLocal = string.Equals(first, "var", StringComparison.Ordinal);
                        if (hasMemberModifier || ((isVarLocal || !CSharpControlKeywords.Contains(first)) && !prefix.Contains('=')))
                        {
                            // Reject assignment statements like "x = 1;" where prefix is empty or control keyword
                            bool isPropertyOrMember = hasMemberModifier || trimmed[afterIdx] == '{' ||
                                                      (afterIdx + 1 < trimmed.Length && trimmed[afterIdx] == '=' && trimmed[afterIdx + 1] == '>');
                            category = isPropertyOrMember ? SymbolDeclCategory.Member : SymbolDeclCategory.VariableOrParam;
                            if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                                return true;
                        }
                    }
                }
            }

            symIdx = FindWholeWordIndex(trimmed, targetSymbol, symIdx + targetSymbol.Length);
        }

        return false;
    }

    private static bool TryMatchTypeScriptDeclaration(
        string rawLine,
        string trimmed,
        string targetSymbol,
        bool typesOnly,
        out SymbolDeclCategory category,
        out int startCol,
        out int endCol,
        out string signature)
    {
        category = SymbolDeclCategory.Member;
        startCol = 1;
        endCol = 1;
        signature = string.Empty;

        if (trimmed.StartsWith("import ", StringComparison.Ordinal) || trimmed.StartsWith("return ", StringComparison.Ordinal))
            return false;

        var tokens = TokenizeHeaderWords(trimmed);
        if (tokens.Count < 2)
            return false;

        int i = 0;
        while (i < tokens.Count && tokens[i] is "export" or "default" or "declare" or "abstract" or "async" or "public" or "private" or "protected" or "readonly" or "static")
            i++;

        if (i + 1 < tokens.Count)
        {
            var kw = tokens[i];
            var candidate = StripGenericSuffix(tokens[i + 1]);
            if (kw is "class" or "interface" or "type" or "enum" or "namespace")
            {
                if (string.Equals(candidate, targetSymbol, StringComparison.Ordinal) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, kw, targetSymbol, out startCol, out endCol))
                {
                    category = SymbolDeclCategory.Type;
                    signature = CleanSignatureLine(rawLine);
                    return true;
                }
                return false;
            }

            if (typesOnly)
                return false;

            if (kw is "function" or "const" or "let" or "var")
            {
                if (string.Equals(candidate, targetSymbol, StringComparison.Ordinal) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, kw, targetSymbol, out startCol, out endCol))
                {
                    category = kw == "function" || trimmed.Contains("=>", StringComparison.Ordinal)
                        ? SymbolDeclCategory.Member
                        : SymbolDeclCategory.VariableOrParam;
                    signature = CleanSignatureLine(rawLine);
                    return true;
                }
                return false;
            }
        }

        if (typesOnly)
            return false;

        // Class method / property: `foo(...) {` or `public async foo(...): Promise<...>`
        if (i < tokens.Count && string.Equals(StripGenericSuffix(tokens[i]), targetSymbol, StringComparison.Ordinal) &&
            !TypeScriptControlKeywords.Contains(targetSymbol))
        {
            int symPos = FindWholeWordIndex(trimmed, targetSymbol, 0);
            if (symPos >= 0)
            {
                int after = symPos + targetSymbol.Length;
                while (after < trimmed.Length && (char.IsWhiteSpace(trimmed[after]) || trimmed[after] == '?'))
                    after++;
                if (after < trimmed.Length && trimmed[after] is '(' or '<' or ':')
                {
                    if (TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
                    {
                        category = SymbolDeclCategory.Member;
                        signature = CleanSignatureLine(rawLine);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool TryMatchCppDeclaration(
        string rawLine,
        string trimmed,
        string targetSymbol,
        bool typesOnly,
        out SymbolDeclCategory category,
        out int startCol,
        out int endCol,
        out string signature)
    {
        category = SymbolDeclCategory.Member;
        startCol = 1;
        endCol = 1;
        signature = string.Empty;

        if (trimmed.StartsWith("#include", StringComparison.Ordinal) || trimmed.StartsWith("return ", StringComparison.Ordinal))
            return false;

        var tokens = TokenizeHeaderWords(trimmed);
        if (tokens.Count < 2)
            return false;

        // class / struct / union / enum
        for (int t = 0; t < tokens.Count - 1; t++)
        {
            if (tokens[t] is "class" or "struct" or "union" or "enum")
            {
                int nameIdx = t + 1;
                if (tokens[t] == "enum" && nameIdx < tokens.Count - 1 && tokens[nameIdx] is "class" or "struct")
                    nameIdx++;
                if (nameIdx < tokens.Count && string.Equals(tokens[nameIdx], targetSymbol, StringComparison.Ordinal) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, tokens[t], targetSymbol, out startCol, out endCol))
                {
                    category = SymbolDeclCategory.Type;
                    signature = CleanSignatureLine(rawLine);
                    return true;
                }
            }
            if (tokens[t] == "using" && t + 1 < tokens.Count && string.Equals(tokens[t + 1], targetSymbol, StringComparison.Ordinal) &&
                trimmed.Contains('=', StringComparison.Ordinal))
            {
                if (TryFindSymbolColumnsAfterKeyword(rawLine, "using", targetSymbol, out startCol, out endCol))
                {
                    category = SymbolDeclCategory.Type;
                    signature = CleanSignatureLine(rawLine);
                    return true;
                }
            }
        }

        if (typesOnly)
            return false;

        if (trimmed.StartsWith("#define ", StringComparison.Ordinal) && tokens.Count >= 2 &&
            string.Equals(tokens[1], targetSymbol, StringComparison.Ordinal) &&
            TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
        {
            category = SymbolDeclCategory.Member;
            signature = CleanSignatureLine(rawLine);
            return true;
        }

        int openParen = FindMethodNameParen(trimmed, targetSymbol);
        if (openParen > 0 && !CppControlKeywords.Contains(tokens[0]))
        {
            var before = trimmed[..openParen].TrimEnd();
            if (!before.EndsWith('.') && !before.EndsWith("->", StringComparison.Ordinal) &&
                TryFindSymbolColumns(rawLine, targetSymbol, out startCol, out endCol))
            {
                category = SymbolDeclCategory.Member;
                signature = CleanSignatureLine(rawLine);
                return true;
            }
        }

        return false;
    }

    private static void ExtractPythonDeclarations(
        Uri fileUri,
        string fileName,
        string[] lines,
        string targetSymbol,
        bool typesOnly,
        bool isCurrentFile,
        List<DiscoveredDeclaration> results)
    {
        for (int i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith('#') || !trimmed.Contains(targetSymbol, StringComparison.Ordinal))
                continue;

            int lineNum = i + 1;
            if (trimmed.StartsWith("class ", StringComparison.Ordinal))
            {
                var rest = trimmed["class ".Length..].TrimStart();
                if (TryExtractLeadingIdentifier(rest, out var clsName) && string.Equals(clsName, targetSymbol, StringComparison.Ordinal) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, "class", targetSymbol, out var sc, out var ec))
                {
                    var doc = ExtractPythonDocComment(lines, i);
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, CleanSignatureLine(rawLine), doc, SymbolDeclCategory.Type, lineNum, sc, ec, rawLine.Length + 1, isCurrentFile));
                }
                continue;
            }

            if (typesOnly)
                continue;

            string? defRest = null;
            if (trimmed.StartsWith("async def ", StringComparison.Ordinal))
                defRest = trimmed["async def ".Length..].TrimStart();
            else if (trimmed.StartsWith("def ", StringComparison.Ordinal))
                defRest = trimmed["def ".Length..].TrimStart();

            if (defRest is not null)
            {
                if (TryExtractLeadingIdentifier(defRest, out var fnName) && string.Equals(fnName, targetSymbol, StringComparison.Ordinal) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, "def", targetSymbol, out var sc, out var ec))
                {
                    var doc = ExtractPythonDocComment(lines, i);
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, CleanSignatureLine(rawLine), doc, SymbolDeclCategory.Member, lineNum, sc, ec, rawLine.Length + 1, isCurrentFile));
                }
                continue;
            }

            // Module / class attribute binding: `SYMBOL = ...` or `symbol: Type = ...`
            if (TryExtractLeadingIdentifier(trimmed, out var assignName) && string.Equals(assignName, targetSymbol, StringComparison.Ordinal))
            {
                int after = assignName.Length;
                while (after < trimmed.Length && char.IsWhiteSpace(trimmed[after]))
                    after++;
                bool isBinding = (after < trimmed.Length && trimmed[after] == ':') ||
                                 (after < trimmed.Length && trimmed[after] == '=' && (after + 1 >= trimmed.Length || trimmed[after + 1] != '='));
                if (isBinding && TryFindSymbolColumns(rawLine, targetSymbol, out var sc, out var ec))
                {
                    var doc = ExtractPythonHeaderCommentsAbove(lines, i);
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, CleanSignatureLine(rawLine), doc, SymbolDeclCategory.VariableOrParam, lineNum, sc, ec, rawLine.Length + 1, isCurrentFile));
                }
            }
        }
    }

    // =========================================================================
    // Documentation Comment Extraction (XML Docs, JSDoc, Python Docstrings)
    // =========================================================================

    private static string? ExtractCSharpDocComment(string[] lines, int declLineIndex)
    {
        int idx = declLineIndex - 1;
        // Skip C# attributes ([Fact], [Obsolete(...)], etc.) between XML doc comment and declaration.
        while (idx >= 0)
        {
            var t = lines[idx].Trim();
            if (t.Length == 0)
                return null;
            if (t.StartsWith('[') && t.EndsWith(']'))
            {
                idx--;
                continue;
            }
            break;
        }

        if (idx < 0)
            return null;

        var rawDocLines = new List<string>();
        while (idx >= 0)
        {
            var t = lines[idx].TrimStart();
            if (t.StartsWith("///", StringComparison.Ordinal))
            {
                var body = t.Length > 3 && t[3] == ' ' ? t[4..] : t[3..];
                rawDocLines.Add(body);
                idx--;
            }
            else
            {
                break;
            }
        }

        if (rawDocLines.Count == 0)
            return ExtractCStyleDocComment(lines, declLineIndex);

        rawDocLines.Reverse();
        return FormatXmlDocToMarkdown(string.Join("\n", rawDocLines));
    }

    internal static string? FormatXmlDocToMarkdown(string rawXmlDoc)
    {
        if (string.IsNullOrWhiteSpace(rawXmlDoc))
            return null;

        var normalized = ReplaceInlineXmlDocTags(rawXmlDoc);
        var sections = new List<string>();

        var summary = ExtractXmlTagInner(normalized, "summary");
        if (!string.IsNullOrWhiteSpace(summary))
            sections.Add(CollapseXmlWhitespace(summary));

        var paramLines = ExtractNamedXmlTags(normalized, "typeparam");
        paramLines.AddRange(ExtractNamedXmlTags(normalized, "param"));
        if (paramLines.Count > 0)
            sections.Add(string.Join("\n", paramLines));

        var returns = ExtractXmlTagInner(normalized, "returns");
        if (!string.IsNullOrWhiteSpace(returns))
            sections.Add("**Returns:** " + CollapseXmlWhitespace(returns));

        var remarks = ExtractXmlTagInner(normalized, "remarks");
        if (!string.IsNullOrWhiteSpace(remarks))
            sections.Add(CollapseXmlWhitespace(remarks));

        if (sections.Count == 0)
        {
            var stripped = StripAllXmlTags(normalized);
            var collapsed = CollapseXmlWhitespace(stripped);
            return string.IsNullOrWhiteSpace(collapsed) ? null : collapsed;
        }

        return string.Join("\n\n", sections);
    }

    private static string ReplaceInlineXmlDocTags(string text)
    {
        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == '<')
            {
                int close = text.IndexOf('>', i + 1);
                if (close > i)
                {
                    var tag = text[(i + 1)..close].Trim();
                    if (tag.Equals("c", StringComparison.OrdinalIgnoreCase) || tag.Equals("/c", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append('`');
                        i = close + 1;
                        continue;
                    }

                    if (tag.StartsWith("see ", StringComparison.OrdinalIgnoreCase) ||
                        tag.StartsWith("seealso ", StringComparison.OrdinalIgnoreCase) ||
                        tag.StartsWith("paramref ", StringComparison.OrdinalIgnoreCase) ||
                        tag.StartsWith("typeparamref ", StringComparison.OrdinalIgnoreCase))
                    {
                        var attrVal = ExtractXmlAttribute(tag, "cref")
                            ?? ExtractXmlAttribute(tag, "name")
                            ?? ExtractXmlAttribute(tag, "langword");
                        if (!string.IsNullOrWhiteSpace(attrVal))
                        {
                            // Strip doc-id prefixes like "T:" or "M:"
                            if (attrVal.Length > 2 && attrVal[1] == ':')
                                attrVal = attrVal[2..];
                            sb.Append('`').Append(attrVal).Append('`');
                            i = close + 1;
                            continue;
                        }
                    }

                    if (tag.Equals("para", StringComparison.OrdinalIgnoreCase) ||
                        tag.StartsWith("para ", StringComparison.OrdinalIgnoreCase) ||
                        tag.Equals("para/", StringComparison.OrdinalIgnoreCase) ||
                        tag.Equals("/para", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append("\n\n");
                        i = close + 1;
                        continue;
                    }
                }
            }

            sb.Append(text[i]);
            i++;
        }

        return UnescapeXmlEntities(sb.ToString());
    }

    private static string? ExtractXmlTagInner(string text, string tagName)
    {
        var openToken = "<" + tagName;
        var closeToken = "</" + tagName + ">";
        int start = text.IndexOf(openToken, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        int openEnd = text.IndexOf('>', start + openToken.Length);
        if (openEnd < 0) return null;
        int end = text.IndexOf(closeToken, openEnd + 1, StringComparison.OrdinalIgnoreCase);
        if (end < 0) return null;
        return StripAllXmlTags(text[(openEnd + 1)..end]);
    }

    private static List<string> ExtractNamedXmlTags(string text, string tagName)
    {
        var list = new List<string>();
        var openToken = "<" + tagName + " ";
        var closeToken = "</" + tagName + ">";
        int cursor = 0;
        while (cursor < text.Length)
        {
            int start = text.IndexOf(openToken, cursor, StringComparison.OrdinalIgnoreCase);
            if (start < 0) break;
            int openEnd = text.IndexOf('>', start + openToken.Length);
            if (openEnd < 0) break;
            int close = text.IndexOf(closeToken, openEnd + 1, StringComparison.OrdinalIgnoreCase);
            if (close < 0) break;

            var openTag = text[(start + 1)..openEnd];
            var name = ExtractXmlAttribute(openTag, "name");
            var body = CollapseXmlWhitespace(StripAllXmlTags(text[(openEnd + 1)..close]));
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(body))
                list.Add($"- `{name}`: {body}");

            cursor = close + closeToken.Length;
        }
        return list;
    }

    private static string? ExtractXmlAttribute(string tagContent, string attrName)
    {
        var needle = attrName + "=";
        int idx = tagContent.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        int valStart = idx + needle.Length;
        if (valStart >= tagContent.Length) return null;
        char quote = tagContent[valStart];
        if (quote is not ('"' or '\'')) return null;
        int valEnd = tagContent.IndexOf(quote, valStart + 1);
        return valEnd > valStart ? tagContent[(valStart + 1)..valEnd] : null;
    }

    private static string StripAllXmlTags(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inTag = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '<')
            {
                inTag = true;
                continue;
            }
            if (c == '>')
            {
                inTag = false;
                continue;
            }
            if (!inTag)
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static string CollapseXmlWhitespace(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var cleaned = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t.Length > 0)
                cleaned.Add(t);
        }
        return string.Join(" ", cleaned);
    }

    private static string UnescapeXmlEntities(string text) =>
        text.Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal);

    private static string? ExtractCStyleDocComment(string[] lines, int declLineIndex)
    {
        int idx = declLineIndex - 1;
        if (idx < 0)
            return null;

        var prevTrim = lines[idx].Trim();
        if (prevTrim.Length == 0)
            return null;

        // 1. JSDoc / Doxygen block comment ending with */
        if (prevTrim.EndsWith("*/", StringComparison.Ordinal))
        {
            int endIdx = idx;
            int startIdx = idx;
            while (startIdx >= 0 && !lines[startIdx].Contains("/*", StringComparison.Ordinal))
                startIdx--;

            if (startIdx >= 0)
            {
                var docLines = new List<string>(endIdx - startIdx + 1);
                for (int i = startIdx; i <= endIdx; i++)
                {
                    var line = lines[i].Trim();
                    if (line.StartsWith("/**", StringComparison.Ordinal))
                        line = line[3..];
                    else if (line.StartsWith("/*", StringComparison.Ordinal))
                        line = line[2..];
                    if (line.EndsWith("*/", StringComparison.Ordinal))
                        line = line[..^2];
                    line = line.Trim();
                    if (line.StartsWith('*'))
                        line = line[1..].Trim();

                    if (line.StartsWith("@param ", StringComparison.Ordinal))
                    {
                        var rest = line["@param ".Length..].Trim();
                        int sp = rest.IndexOf(' ');
                        line = sp > 0 ? $"- `{rest[..sp]}`: {rest[(sp + 1)..].Trim()}" : $"- `{rest}`";
                    }
                    else if (line.StartsWith("@returns ", StringComparison.Ordinal) || line.StartsWith("@return ", StringComparison.Ordinal))
                    {
                        int sp = line.IndexOf(' ');
                        line = "**Returns:** " + line[(sp + 1)..].Trim();
                    }

                    if (line.Length > 0)
                        docLines.Add(line);
                }

                if (docLines.Count > 0)
                    return string.Join("\n", docLines);
            }
        }

        // 2. Contiguous // comments
        var slashLines = new List<string>();
        while (idx >= 0)
        {
            var t = lines[idx].TrimStart();
            if (t.StartsWith("//", StringComparison.Ordinal) && !t.StartsWith("///", StringComparison.Ordinal))
            {
                var body = t[2..].Trim();
                if (body.Length > 0)
                    slashLines.Add(body);
                idx--;
            }
            else
            {
                break;
            }
        }

        if (slashLines.Count > 0)
        {
            slashLines.Reverse();
            return string.Join("\n", slashLines);
        }

        return null;
    }

    private static string? ExtractPythonDocComment(string[] lines, int declLineIndex)
    {
        // 1. Check triple-quoted docstring on the lines immediately following the def/class header.
        for (int i = declLineIndex + 1; i < Math.Min(lines.Length, declLineIndex + 4); i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0)
                continue;

            string? quote = t.StartsWith("\"\"\"", StringComparison.Ordinal) ? "\"\"\""
                : t.StartsWith("'''", StringComparison.Ordinal) ? "'''"
                : t.StartsWith("r\"\"\"", StringComparison.OrdinalIgnoreCase) ? "\"\"\""
                : t.StartsWith("r'''", StringComparison.OrdinalIgnoreCase) ? "'''"
                : null;

            if (quote is null)
                break;

            int qStart = t.IndexOf(quote, StringComparison.Ordinal);
            var afterOpen = t[(qStart + 3)..];
            int sameLineClose = afterOpen.IndexOf(quote, StringComparison.Ordinal);
            if (sameLineClose >= 0)
            {
                var single = afterOpen[..sameLineClose].Trim();
                return single.Length > 0 ? single : null;
            }

            var docLines = new List<string>();
            if (!string.IsNullOrWhiteSpace(afterOpen))
                docLines.Add(afterOpen.Trim());

            for (int j = i + 1; j < Math.Min(lines.Length, i + 40); j++)
            {
                var dl = lines[j];
                int closeIdx = dl.IndexOf(quote, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    var tail = dl[..closeIdx].Trim();
                    if (tail.Length > 0)
                        docLines.Add(tail);
                    break;
                }
                docLines.Add(dl.Trim());
            }

            var joined = string.Join("\n", docLines).Trim();
            return joined.Length > 0 ? joined : null;
        }

        // 2. Fallback to contiguous # comments directly above.
        return ExtractPythonHeaderCommentsAbove(lines, declLineIndex);
    }

    private static string? ExtractPythonHeaderCommentsAbove(string[] lines, int declLineIndex)
    {
        int idx = declLineIndex - 1;
        while (idx >= 0 && lines[idx].TrimStart().StartsWith('@'))
            idx--;

        var comments = new List<string>();
        while (idx >= 0)
        {
            var t = lines[idx].TrimStart();
            if (t.StartsWith('#'))
            {
                var body = t[1..].Trim();
                if (body.Length > 0)
                    comments.Add(body);
                idx--;
            }
            else
            {
                break;
            }
        }

        if (comments.Count == 0)
            return null;

        comments.Reverse();
        return string.Join("\n", comments);
    }

    // =========================================================================
    // Type Definition Inference (e.g. `IGalleryAssemblyLoader loader` -> `IGalleryAssemblyLoader`)
    // =========================================================================

    private static List<string> InferDeclaredTypeNames(string symbolName, int cursorLine, string[] lines, string lang)
    {
        var results = new List<string>();
        void AddTypeName(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;

            var cleaned = candidate.Trim().TrimEnd('?', '*', '&', '[', ']');
            if (cleaned.Length == 0)
                return;

            // Handle generic types like IReadOnlyList<OrderItem> or Task<MyResult>
            int lt = cleaned.IndexOf('<');
            if (lt > 0)
            {
                var outer = cleaned[..lt].Trim();
                var lastDot = outer.LastIndexOf('.');
                if (lastDot >= 0 && lastDot + 1 < outer.Length)
                    outer = outer[(lastDot + 1)..];
                if (IsValidTypeIdentifier(outer, lang) && !results.Contains(outer, StringComparer.Ordinal))
                    results.Add(outer);

                int gt = cleaned.LastIndexOf('>');
                if (gt > lt + 1)
                {
                    var args = cleaned[(lt + 1)..gt].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    for (int a = 0; a < args.Length; a++)
                        AddTypeName(args[a]);
                }
                return;
            }

            var dot = cleaned.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < cleaned.Length)
                cleaned = cleaned[(dot + 1)..];
            var colons = cleaned.LastIndexOf("::", StringComparison.Ordinal);
            if (colons >= 0 && colons + 2 < cleaned.Length)
                cleaned = cleaned[(colons + 2)..];

            if (IsValidTypeIdentifier(cleaned, lang) && !results.Contains(cleaned, StringComparer.Ordinal))
                results.Add(cleaned);
        }

        // Scan cursor line first, then nearby lines upward, then the full document for declarations of `symbolName`.
        int startIdx = Math.Clamp(cursorLine - 1, 0, Math.Max(0, lines.Length - 1));
        var scanOrder = new List<int>(lines.Length);
        if (lines.Length > 0)
        {
            scanOrder.Add(startIdx);
            for (int i = startIdx - 1; i >= 0; i--)
                scanOrder.Add(i);
            for (int i = startIdx + 1; i < lines.Length; i++)
                scanOrder.Add(i);
        }

        for (int k = 0; k < scanOrder.Count; k++)
        {
            var line = lines[scanOrder[k]];
            if (!line.Contains(symbolName, StringComparison.Ordinal))
                continue;

            int symIdx = FindWholeWordIndex(line, symbolName, 0);
            while (symIdx >= 0)
            {
                if (lang is "typescript" or "javascript" or "python")
                {
                    // `loader: IGalleryAssemblyLoader`
                    int after = symIdx + symbolName.Length;
                    while (after < line.Length && (char.IsWhiteSpace(line[after]) || line[after] == '?'))
                        after++;
                    if (after < line.Length && line[after] == ':')
                    {
                        var typeText = ReadTypeExpressionForward(line, after + 1);
                        AddTypeName(typeText);
                    }

                    // `loader = new GalleryAssemblyLoader(...)` or `loader = GalleryAssemblyLoader(...)`
                    var assignedType = TryExtractConstructorTypeAfterEquals(line, symIdx + symbolName.Length, lang == "python");
                    AddTypeName(assignedType);
                }
                else
                {
                    // C# / C++: `<Type> <symbolName>` (parameter, field, property, local, foreach)
                    var typeBefore = ReadTypeExpressionBackward(line, symIdx);
                    if (!string.IsNullOrWhiteSpace(typeBefore) &&
                        !string.Equals(typeBefore, "var", StringComparison.Ordinal) &&
                        !string.Equals(typeBefore, "auto", StringComparison.Ordinal))
                    {
                        AddTypeName(typeBefore);
                    }

                    // `var loader = new GalleryAssemblyLoader(...)`
                    var newType = TryExtractConstructorTypeAfterEquals(line, symIdx + symbolName.Length, allowWithoutNew: false);
                    AddTypeName(newType);
                }

                symIdx = FindWholeWordIndex(line, symbolName, symIdx + symbolName.Length);
            }
        }

        return results;
    }

    private static string? ReadTypeExpressionBackward(string line, int symbolStartIndex)
    {
        int end = symbolStartIndex - 1;
        while (end >= 0 && char.IsWhiteSpace(line[end]))
            end--;
        if (end < 0)
            return null;

        // Walk backward over identifier / generic <...> / nullable ? / array [] / pointer * / ref & / namespace . ::
        int angleDepth = 0;
        int bracketDepth = 0;
        int start = end;
        while (start >= 0)
        {
            char c = line[start];
            if (c == '>') { angleDepth++; start--; continue; }
            if (c == '<') { angleDepth = Math.Max(0, angleDepth - 1); start--; continue; }
            if (c == ']') { bracketDepth++; start--; continue; }
            if (c == '[') { bracketDepth = Math.Max(0, bracketDepth - 1); start--; continue; }

            if (angleDepth > 0 || bracketDepth > 0)
            {
                start--;
                continue;
            }

            if (char.IsLetterOrDigit(c) || c is '_' or '.' or '?' or '*' or '&' or ':')
            {
                start--;
                continue;
            }

            break;
        }

        var expr = line[(start + 1)..(end + 1)].Trim();
        if (expr.Length == 0 || expr.StartsWith(':'))
            return null;

        // Reject keywords that precede an identifier without being a type (e.g. `return foo`, `new Foo`, `class Foo`, `interface IBar`)
        if (CSharpControlKeywords.Contains(expr) || CSharpModifierKeywords.Contains(expr) || CppControlKeywords.Contains(expr))
            return null;

        return expr;
    }

    private static string? ReadTypeExpressionForward(string line, int startIndex)
    {
        int start = startIndex;
        while (start < line.Length && char.IsWhiteSpace(line[start]))
            start++;
        if (start >= line.Length)
            return null;

        int angleDepth = 0;
        int end = start;
        while (end < line.Length)
        {
            char c = line[end];
            if (c == '<') { angleDepth++; end++; continue; }
            if (c == '>') { angleDepth = Math.Max(0, angleDepth - 1); end++; continue; }
            if (angleDepth > 0) { end++; continue; }
            if (char.IsLetterOrDigit(c) || c is '_' or '.' or '[' or ']' or '?')
            {
                end++;
                continue;
            }
            break;
        }

        return end > start ? line[start..end].Trim() : null;
    }

    private static string? TryExtractConstructorTypeAfterEquals(string line, int afterSymbolIndex, bool allowWithoutNew)
    {
        int i = afterSymbolIndex;
        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;
        if (i >= line.Length || line[i] != '=' || (i + 1 < line.Length && line[i + 1] is '=' or '>'))
            return null;

        i++;
        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;

        if (line[i..].StartsWith("new ", StringComparison.Ordinal))
        {
            return ReadTypeExpressionForward(line, i + 4);
        }

        if (allowWithoutNew && i < line.Length && char.IsUpper(line[i]))
        {
            var candidate = ReadTypeExpressionForward(line, i);
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate;
        }

        return null;
    }

    private static bool IsValidTypeIdentifier(string candidate, string lang)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !IsIdentifierStart(candidate[0]))
            return false;

        for (int i = 1; i < candidate.Length; i++)
        {
            if (!IsIdentifierPart(candidate[i]))
                return false;
        }

        return !IsControlKeyword(candidate, lang) && !CSharpModifierKeywords.Contains(candidate);
    }

    // =========================================================================
    // Implementation Discovery (`class Foo : IBar`, `implements IBar`, `class Foo(IBar):`)
    // =========================================================================

    private static List<(int LineNumber, int StartColumn, int EndColumn, int LineEndColumn)> FindImplementersInLines(
        string[] lines,
        string baseOrInterfaceName,
        string lang)
    {
        var matches = new List<(int, int, int, int)>();
        bool inBlockComment = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            string codeLine = lang == "python"
                ? StripPythonLineComment(rawLine)
                : StripBlockAndLineComments(rawLine, ref inBlockComment);

            var trimmed = codeLine.Trim();
            if (trimmed.Length == 0)
                continue;

            if (lang == "csharp")
            {
                var tokens = TokenizeHeaderWords(trimmed);
                int kwIdx = -1;
                for (int t = 0; t < tokens.Count - 1; t++)
                {
                    if (tokens[t] is "class" or "struct" or "record")
                    {
                        if (t > 0 && tokens[t - 1] == ":")
                            continue;
                        kwIdx = t;
                        break;
                    }
                }
                if (kwIdx < 0)
                    continue;

                int nameIdx = kwIdx + 1;
                if (tokens[kwIdx] == "record" && nameIdx < tokens.Count - 1 && tokens[nameIdx] is "class" or "struct")
                    nameIdx++;
                if (nameIdx >= tokens.Count)
                    continue;

                var typeName = StripGenericSuffix(tokens[nameIdx]);
                if (string.Equals(typeName, baseOrInterfaceName, StringComparison.Ordinal))
                    continue;

                // Gather the type header across up to 4 lines until `{` or `;` to handle multi-line base lists.
                var header = GatherHeaderText(lines, i, 4, stopAtBraceOrSemi: true);
                if (CSharpBaseListContains(header, baseOrInterfaceName) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, tokens[kwIdx], typeName, out var sc, out var ec))
                {
                    matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                }
            }
            else if (lang is "typescript" or "javascript")
            {
                var tokens = TokenizeHeaderWords(trimmed);
                int clsIdx = tokens.IndexOf("class");
                if (clsIdx < 0 || clsIdx + 1 >= tokens.Count)
                    continue;

                var typeName = StripGenericSuffix(tokens[clsIdx + 1]);
                if (string.Equals(typeName, baseOrInterfaceName, StringComparison.Ordinal))
                    continue;

                var header = GatherHeaderText(lines, i, 3, stopAtBraceOrSemi: true);
                if (TypeScriptHeritageContains(header, baseOrInterfaceName) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, "class", typeName, out var sc, out var ec))
                {
                    matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                }
            }
            else if (lang == "python")
            {
                if (!trimmed.StartsWith("class ", StringComparison.Ordinal))
                    continue;
                int openParen = trimmed.IndexOf('(');
                int closeParen = openParen > 0 ? trimmed.IndexOf(')', openParen + 1) : -1;
                if (openParen < 0 || closeParen < 0)
                    continue;

                var typeName = trimmed["class ".Length..openParen].Trim();
                if (string.Equals(typeName, baseOrInterfaceName, StringComparison.Ordinal))
                    continue;

                var bases = trimmed[(openParen + 1)..closeParen];
                if (BaseListContainsIdentifier(bases, baseOrInterfaceName) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, "class", typeName, out var sc, out var ec))
                {
                    matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                }
            }
            else if (lang is "c" or "cpp")
            {
                var tokens = TokenizeHeaderWords(trimmed);
                int kwIdx = tokens.FindIndex(static t => t is "class" or "struct");
                if (kwIdx < 0 || kwIdx + 1 >= tokens.Count)
                    continue;

                var typeName = tokens[kwIdx + 1];
                if (string.Equals(typeName, baseOrInterfaceName, StringComparison.Ordinal))
                    continue;

                var header = GatherHeaderText(lines, i, 3, stopAtBraceOrSemi: true);
                if (CSharpBaseListContains(header, baseOrInterfaceName) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, tokens[kwIdx], typeName, out var sc, out var ec))
                {
                    matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                }
            }
        }

        return matches;
    }

    private static string GatherHeaderText(string[] lines, int startIdx, int maxLines, bool stopAtBraceOrSemi)
    {
        var sb = new StringBuilder();
        int end = Math.Min(lines.Length, startIdx + maxLines);
        for (int i = startIdx; i < end; i++)
        {
            var line = StripLineComment(lines[i]);
            if (stopAtBraceOrSemi)
            {
                int stop = line.IndexOfAny(['{', ';']);
                if (stop >= 0)
                {
                    sb.Append(' ').Append(line[..stop]);
                    break;
                }
            }
            sb.Append(' ').Append(line);
        }
        return sb.ToString();
    }

    private static bool CSharpBaseListContains(string header, string targetBase)
    {
        // Locate top-level ':' outside parentheses/angle brackets (skipping primary constructor parameters).
        int parenDepth = 0;
        int angleDepth = 0;
        int colonIdx = -1;
        for (int i = 0; i < header.Length; i++)
        {
            char c = header[i];
            if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (c == '<') angleDepth++;
            else if (c == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (c == ':' && parenDepth == 0 && angleDepth == 0)
            {
                if (i + 1 < header.Length && header[i + 1] == ':')
                {
                    i++;
                    continue;
                }
                colonIdx = i;
                break;
            }
        }

        if (colonIdx < 0)
            return false;

        var rest = header[(colonIdx + 1)..];
        int whereIdx = FindWholeWordIndex(rest, "where", 0);
        if (whereIdx >= 0)
            rest = rest[..whereIdx];

        return BaseListContainsIdentifier(rest, targetBase);
    }

    private static bool TypeScriptHeritageContains(string header, string targetBase)
    {
        int implIdx = FindWholeWordIndex(header, "implements", 0);
        if (implIdx >= 0 && BaseListContainsIdentifier(header[(implIdx + "implements".Length)..], targetBase))
            return true;

        int extIdx = FindWholeWordIndex(header, "extends", 0);
        if (extIdx >= 0)
        {
            var rest = implIdx > extIdx ? header[(extIdx + "extends".Length)..implIdx] : header[(extIdx + "extends".Length)..];
            if (BaseListContainsIdentifier(rest, targetBase))
                return true;
        }

        return false;
    }

    private static bool BaseListContainsIdentifier(string baseListText, string targetBase)
    {
        // Split top-level comma-separated entries (ignoring commas inside <...> or (...)).
        int depth = 0;
        int start = 0;
        for (int i = 0; i <= baseListText.Length; i++)
        {
            if (i < baseListText.Length)
            {
                char c = baseListText[i];
                if (c is '<' or '(') depth++;
                else if (c is '>' or ')') depth = Math.Max(0, depth - 1);
                if (c != ',' || depth > 0)
                    continue;
            }

            var part = baseListText[start..i].Trim();
            start = i + 1;
            if (part.Length == 0)
                continue;

            // Strip C++ access specifiers ("public", "private", "protected", "virtual")
            foreach (var spec in new[] { "public ", "private ", "protected ", "virtual " })
            {
                if (part.StartsWith(spec, StringComparison.Ordinal))
                    part = part[spec.Length..].TrimStart();
            }

            // Strip generic arguments and constructor args: `IFoo<int>` or `BaseRecord(x)`
            int cut = part.IndexOfAny(['<', '(', ' ']);
            if (cut > 0)
                part = part[..cut];

            // Strip namespace qualifier: `AwA.IBar` -> `IBar`, `ns::IBar` -> `IBar`
            int dot = part.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < part.Length)
                part = part[(dot + 1)..];
            int colons = part.LastIndexOf("::", StringComparison.Ordinal);
            if (colons >= 0 && colons + 2 < part.Length)
                part = part[(colons + 2)..];

            if (string.Equals(part, targetBase, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    // =========================================================================
    // Comment & String-Literal-Aware Identifier Reference Scanner
    // =========================================================================

    private static void ScanIdentifierReferencesInText(
        string text,
        Uri uri,
        string symbolName,
        bool isPython,
        HashSet<(int Line, int StartCol)>? excludedPositions,
        List<LanguageClientLocation> results,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains(symbolName, StringComparison.Ordinal))
            return;

        int line = 1;
        int col = 1;
        int i = 0;
        int len = text.Length;

        bool inLineComment = false;
        bool inBlockComment = false;
        char stringQuote = '\0';
        bool verbatimString = false;
        bool tripleString = false;

        while (i < len)
        {
            if ((i & 4095) == 0)
                ct.ThrowIfCancellationRequested();

            char c = text[i];

            if (c == '\r')
            {
                inLineComment = false;
                if (i + 1 < len && text[i + 1] == '\n')
                    i++;
                line++;
                col = 1;
                i++;
                continue;
            }
            if (c == '\n')
            {
                inLineComment = false;
                line++;
                col = 1;
                i++;
                continue;
            }

            if (inLineComment)
            {
                i++;
                col++;
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < len && text[i + 1] == '/')
                {
                    inBlockComment = false;
                    i += 2;
                    col += 2;
                    continue;
                }
                i++;
                col++;
                continue;
            }

            if (stringQuote != '\0')
            {
                if (tripleString)
                {
                    if (c == stringQuote && i + 2 < len && text[i + 1] == stringQuote && text[i + 2] == stringQuote)
                    {
                        stringQuote = '\0';
                        tripleString = false;
                        i += 3;
                        col += 3;
                        continue;
                    }
                    i++;
                    col++;
                    continue;
                }

                if (verbatimString)
                {
                    if (c == '"')
                    {
                        if (i + 1 < len && text[i + 1] == '"')
                        {
                            i += 2;
                            col += 2;
                            continue;
                        }
                        stringQuote = '\0';
                        verbatimString = false;
                    }
                    i++;
                    col++;
                    continue;
                }

                if (c == '\\' && i + 1 < len)
                {
                    i += 2;
                    col += 2;
                    continue;
                }
                if (c == stringQuote)
                    stringQuote = '\0';

                i++;
                col++;
                continue;
            }

            // Comment starts
            if (isPython)
            {
                if (c == '#')
                {
                    inLineComment = true;
                    i++;
                    col++;
                    continue;
                }
                if ((c == '"' || c == '\'') && i + 2 < len && text[i + 1] == c && text[i + 2] == c)
                {
                    stringQuote = c;
                    tripleString = true;
                    i += 3;
                    col += 3;
                    continue;
                }
            }
            else
            {
                if (c == '/' && i + 1 < len)
                {
                    if (text[i + 1] == '/')
                    {
                        inLineComment = true;
                        i += 2;
                        col += 2;
                        continue;
                    }
                    if (text[i + 1] == '*')
                    {
                        inBlockComment = true;
                        i += 2;
                        col += 2;
                        continue;
                    }
                }
                if (c == '@' && i + 1 < len && text[i + 1] == '"')
                {
                    stringQuote = '"';
                    verbatimString = true;
                    i += 2;
                    col += 2;
                    continue;
                }
                if (c == '"' && i + 2 < len && text[i + 1] == '"' && text[i + 2] == '"')
                {
                    stringQuote = '"';
                    tripleString = true;
                    i += 3;
                    col += 3;
                    continue;
                }
            }

            if (c is '"' or '\'' or '`')
            {
                stringQuote = c;
                i++;
                col++;
                continue;
            }

            if (IsIdentifierStart(c))
            {
                int startIdx = i;
                int startCol = col;
                i++;
                col++;
                while (i < len && IsIdentifierPart(text[i]))
                {
                    i++;
                    col++;
                }

                int identLen = i - startIdx;
                if (identLen == symbolName.Length &&
                    text.AsSpan(startIdx, identLen).SequenceEqual(symbolName.AsSpan()))
                {
                    if (excludedPositions is null || !excludedPositions.Contains((line, startCol)))
                    {
                        results.Add(new LanguageClientLocation(uri, line, startCol, line, startCol + identLen));
                    }
                }
                continue;
            }

            i++;
            col++;
        }
    }

    // =========================================================================
    // Bounded Workspace Enumeration & Caching
    // =========================================================================

    private static IEnumerable<(Uri FileUri, string Text, string[] Lines)> EnumeratePeerDocuments(
        Uri currentDocumentUri,
        string normalizedLanguage,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        CancellationToken ct)
    {
        var extensions = GetExtensionsForLanguage(normalizedLanguage);
        if (extensions.Length == 0)
            yield break;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (currentDocumentUri.IsFile)
            seen.Add(NormalizePathKey(currentDocumentUri.LocalPath));

        if (openDocs is not null)
        {
            foreach (var (pathKey, (canonicalUri, text)) in openDocs)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(pathKey) || !HasAnyExtension(pathKey, extensions))
                    continue;
                yield return (canonicalUri, text, SplitLines(text));
            }
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            yield break;

        int scanned = 0;
        foreach (var filePath in EnumerateWorkspaceFiles(workspaceRoot!, extensions, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (scanned >= MaxWorkspaceFilesToScan)
                yield break;

            var key = NormalizePathKey(filePath);
            if (!seen.Add(key))
                continue;

            var snapshot = TryReadCachedFile(filePath);
            if (snapshot is null)
                continue;

            scanned++;
            var uri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(filePath)));
            yield return (uri, snapshot.Text, snapshot.Lines);
        }
    }

    private static CachedFileSnapshot? TryReadCachedFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxFileSizeBytes)
                return null;

            var ticks = info.LastWriteTimeUtc.Ticks;
            var length = info.Length;
            if (FileCache.TryGetValue(filePath, out var existing) &&
                existing.LastWriteTicks == ticks &&
                existing.FileLength == length)
            {
                return existing;
            }

            var text = File.ReadAllText(filePath);
            var snapshot = new CachedFileSnapshot(ticks, length, text, SplitLines(text));
            if (FileCache.Count >= MaxCachedFiles)
                FileCache.Clear();
            FileCache[filePath] = snapshot;
            return snapshot;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> EnumerateWorkspaceFiles(string workspaceRoot, string[] extensions, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(workspaceRoot);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (HasAnyExtension(file, extensions))
                    yield return file;
            }

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (var subDir in subDirs)
            {
                var name = Path.GetFileName(subDir);
                if (string.IsNullOrEmpty(name) || IgnoredDirectoryNames.Contains(name))
                    continue;
                pending.Push(subDir);
            }
        }
    }

    // =========================================================================
    // String & Token Helpers
    // =========================================================================

    private static string NormalizeLanguage(string? languageId) =>
        languageId?.Trim().ToLowerInvariant() switch
        {
            "csharp" or "cs" => "csharp",
            "typescript" or "typescriptreact" => "typescript",
            "javascript" or "javascriptreact" => "javascript",
            "python" or "py" => "python",
            "c" => "c",
            "cpp" or "c++" => "cpp",
            _ => languageId?.Trim().ToLowerInvariant() ?? "plaintext",
        };

    private static string CodeFenceLanguageFor(string normalizedLang) => normalizedLang switch
    {
        "csharp" => "csharp",
        "typescript" => "typescript",
        "javascript" => "javascript",
        "python" => "python",
        "cpp" => "cpp",
        "c" => "c",
        _ => string.Empty,
    };

    private static string[] GetExtensionsForLanguage(string normalizedLang) => normalizedLang switch
    {
        "csharp" => [".cs", ".csx"],
        "typescript" or "javascript" => [".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs"],
        "python" => [".py", ".pyi"],
        "c" or "cpp" => [".h", ".hpp", ".hh", ".hxx", ".c", ".cpp", ".cc", ".cxx"],
        _ => [],
    };

    private static bool HasAnyExtension(string path, string[] extensions)
    {
        for (int i = 0; i < extensions.Length; i++)
        {
            if (path.EndsWith(extensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsHeaderFile(Uri uri)
    {
        var path = uri.IsFile ? uri.LocalPath : uri.OriginalString;
        return path.EndsWith(".h", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".hpp", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".hh", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".hxx", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetDisplayFileName(Uri uri)
    {
        var path = uri.IsFile ? uri.LocalPath : uri.OriginalString;
        var name = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static string[] SplitLines(string text) =>
        string.IsNullOrEmpty(text) ? [] : text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool IsControlKeyword(string word, string lang) => lang switch
    {
        "csharp" => CSharpControlKeywords.Contains(word),
        "typescript" or "javascript" => TypeScriptControlKeywords.Contains(word),
        "c" or "cpp" => CppControlKeywords.Contains(word),
        _ => false,
    };

    private static string StripGenericSuffix(string token)
    {
        int lt = token.IndexOf('<');
        return lt > 0 ? token[..lt] : token;
    }

    private static string CleanSignatureLine(string rawLine)
    {
        var trimmed = rawLine.Trim();
        // Trim trailing inline opening brace so hover signature cards stay crisp.
        if (trimmed.EndsWith('{') && !trimmed.Contains('}', StringComparison.Ordinal))
            trimmed = trimmed[..^1].TrimEnd();
        return trimmed;
    }

    private static string StripLineComment(string line)
    {
        bool inSingle = false;
        bool inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (!inSingle && !inDouble && c == '/' && i + 1 < line.Length && line[i + 1] == '/')
                return line[..i];
        }
        return line;
    }

    private static string StripPythonLineComment(string line)
    {
        bool inSingle = false;
        bool inDouble = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && (inSingle || inDouble)) { i++; continue; }
            if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (!inSingle && !inDouble && c == '#')
                return line[..i];
        }
        return line;
    }

    private static string StripBlockAndLineComments(string line, ref bool inBlockComment)
    {
        var sb = new StringBuilder(line.Length);
        bool inString = false;
        char quote = '\0';
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (inBlockComment)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i += 2;
                    continue;
                }
                i++;
                continue;
            }

            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < line.Length)
                {
                    sb.Append(line[i + 1]);
                    i += 2;
                    continue;
                }
                if (c == quote)
                    inString = false;
                i++;
                continue;
            }

            if (c is '"' or '\'')
            {
                inString = true;
                quote = c;
                sb.Append(c);
                i++;
                continue;
            }

            if (c == '/' && i + 1 < line.Length)
            {
                if (line[i + 1] == '/')
                    break;
                if (line[i + 1] == '*')
                {
                    inBlockComment = true;
                    i += 2;
                    continue;
                }
            }

            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static List<string> TokenizeHeaderWords(string line)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < line.Length)
        {
            if (char.IsWhiteSpace(line[i]))
            {
                i++;
                continue;
            }

            if (line[i] == ':')
            {
                tokens.Add(":");
                i++;
                continue;
            }

            if (IsIdentifierStart(line[i]))
            {
                int start = i;
                while (i < line.Length && (IsIdentifierPart(line[i]) || line[i] == '.'))
                    i++;
                tokens.Add(line[start..i]);
                continue;
            }

            i++;
        }
        return tokens;
    }

    private static int FindMethodNameParen(string trimmed, string targetSymbol)
    {
        int idx = FindWholeWordIndex(trimmed, targetSymbol, 0);
        while (idx >= 0)
        {
            int after = idx + targetSymbol.Length;
            while (after < trimmed.Length && char.IsWhiteSpace(trimmed[after]))
                after++;

            // Skip optional generic type parameter list `<T, U>`
            if (after < trimmed.Length && trimmed[after] == '<')
            {
                int depth = 1;
                after++;
                while (after < trimmed.Length && depth > 0)
                {
                    if (trimmed[after] == '<') depth++;
                    else if (trimmed[after] == '>') depth--;
                    after++;
                }
                while (after < trimmed.Length && char.IsWhiteSpace(trimmed[after]))
                    after++;
            }

            if (after < trimmed.Length && trimmed[after] == '(')
                return after;

            idx = FindWholeWordIndex(trimmed, targetSymbol, idx + targetSymbol.Length);
        }

        return -1;
    }

    private static bool EndsWithInvocationPrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return true;

        var trimmed = prefix.TrimEnd();
        if (trimmed.EndsWith("=>", StringComparison.Ordinal) ||
            trimmed.EndsWith("->", StringComparison.Ordinal) ||
            trimmed.EndsWith('=') || trimmed.EndsWith('(') || trimmed.EndsWith('[') || trimmed.EndsWith('{') ||
            trimmed.EndsWith(',') || trimmed.EndsWith('!') || trimmed.EndsWith('?') || trimmed.EndsWith(':') ||
            trimmed.EndsWith(';') || trimmed.EndsWith('+') || trimmed.EndsWith('-') || trimmed.EndsWith('*') ||
            trimmed.EndsWith('/') || trimmed.EndsWith('&') || trimmed.EndsWith('|'))
        {
            return true;
        }

        // A method declaration header never appears after an expression-body arrow (`=>`),
        // assignment (`=`), semicolon (`;`), opening brace (`{`), or parameter list `(...)`
        // outside leading attributes `[...]`.
        if (ContainsExpressionTokenOutsideAttributes(trimmed))
            return true;

        if (TryExtractTrailingIdentifier(trimmed, out var lastWord))
        {
            return lastWord is "new" or "return" or "await" or "throw" or "yield" or "case" or "nameof" or "typeof";
        }

        return false;
    }

    private static bool ContainsExpressionTokenOutsideAttributes(string text)
    {
        int bracketDepth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '[') { bracketDepth++; continue; }
            if (ch == ']' && bracketDepth > 0) { bracketDepth--; continue; }
            if (bracketDepth > 0) continue;

            if (ch is '(' or ';' or '{' or '=')
                return true;
        }
        return false;
    }

    private static bool TryExtractLeadingIdentifier(string text, out string identifier)
    {
        identifier = string.Empty;
        if (string.IsNullOrEmpty(text) || !IsIdentifierStart(text[0]))
            return false;

        int end = 1;
        while (end < text.Length && IsIdentifierPart(text[end]))
            end++;

        identifier = text[..end];
        return true;
    }

    private static bool TryExtractTrailingIdentifier(string text, out string identifier)
    {
        identifier = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        int end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1]))
            end--;
        if (end == 0)
            return false;

        // Skip generic suffix if present
        if (text[end - 1] == '>')
        {
            int depth = 1;
            end--;
            while (end > 0 && depth > 0)
            {
                if (text[end - 1] == '>') depth++;
                else if (text[end - 1] == '<') depth--;
                end--;
            }
        }

        int start = end;
        while (start > 0 && IsIdentifierPart(text[start - 1]))
            start--;

        if (start >= end || !IsIdentifierStart(text[start]))
            return false;

        identifier = text[start..end];
        return true;
    }

    private static int FindWholeWordIndex(string text, string word, int startIndex)
    {
        int idx = startIndex;
        while (idx <= text.Length - word.Length)
        {
            idx = text.IndexOf(word, idx, StringComparison.Ordinal);
            if (idx < 0)
                return -1;

            bool leftOk = idx == 0 || !IsIdentifierPart(text[idx - 1]);
            int rightIdx = idx + word.Length;
            bool rightOk = rightIdx >= text.Length || !IsIdentifierPart(text[rightIdx]);
            if (leftOk && rightOk)
                return idx;

            idx++;
        }
        return -1;
    }

    private static bool TryFindSymbolColumns(string rawLine, string symbolName, out int startCol, out int endCol)
    {
        int idx = FindWholeWordIndex(rawLine, symbolName, 0);
        if (idx < 0)
        {
            startCol = 1;
            endCol = 1;
            return false;
        }
        startCol = idx + 1;
        endCol = startCol + symbolName.Length;
        return true;
    }

    private static bool TryFindSymbolColumnsAfterKeyword(string rawLine, string keyword, string symbolName, out int startCol, out int endCol)
    {
        int kwIdx = FindWholeWordIndex(rawLine, keyword, 0);
        int searchFrom = kwIdx >= 0 ? kwIdx + keyword.Length : 0;
        int idx = FindWholeWordIndex(rawLine, symbolName, searchFrom);
        if (idx < 0)
            return TryFindSymbolColumns(rawLine, symbolName, out startCol, out endCol);

        startCol = idx + 1;
        endCol = startCol + symbolName.Length;
        return true;
    }
}
