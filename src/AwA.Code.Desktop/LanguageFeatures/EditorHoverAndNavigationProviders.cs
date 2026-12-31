using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core.Debug;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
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
    public Func<Uri, string, int, int, CancellationToken, Task<WorkspaceHoverResult?>>? RequestExtensionHoverAsync { get; init; }
    public Func<Uri, string, int, int, CancellationToken, Task<IReadOnlyList<WorkspaceLocationLink>>>? RequestExtensionDefinitionAsync { get; init; }
    public UiLocalizer? Localizer { get; init; }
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
            RequestExtensionHoverAsync = owner.QueryExtensionHoverAndDecorationHoverAsync,
            RequestExtensionDefinitionAsync = owner.QueryExtensionDefinitionsAsync,
            Localizer = owner.Localizer,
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
    private readonly Func<string, TextPosition, IReadOnlyList<CodeEditorLocationLink>, Task<bool>>? previousPeekLocations;
    private readonly Func<CodeEditorLocationLink, Task<bool>> navigateLocationHandler;
    private readonly Func<string, IReadOnlyList<CodeEditorLocationLink>, Task<bool>> showReferencesHandler;
    private readonly Func<string, TextPosition, IReadOnlyList<CodeEditorLocationLink>, Task<bool>> peekLocationsHandler;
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
        previousPeekLocations = editor.OnPeekLocations;

        navigateLocationHandler = HandleEditorNavigateLocationAsync;
        showReferencesHandler = HandleEditorShowReferencesAsync;
        peekLocationsHandler = HandleEditorPeekLocationsAsync;

        editor.OnNavigateLocation = navigateLocationHandler;
        editor.OnShowReferences = showReferencesHandler;
        editor.OnPeekLocations = peekLocationsHandler;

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
            TrackDisposable(buffer.RegisterCompletionProvider(new ArcExtensionCompletionProviderAdapter(this)));
            var extLensAdapter = new ArcExtensionCodeLensProviderAdapter(this);
            TrackDisposable(extLensAdapter);
            TrackDisposable(buffer.RegisterCodeLensProvider(extLensAdapter));
            TrackDisposable(new ArcExtensionSemanticTokensHost(this, buffer));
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

    private string DefinitionKindLabel => owner.L("navigation.definition");
    private string TypeDefinitionKindLabel => owner.L("navigation.typeDefinition");
    private string ImplementationKindLabel => owner.L("navigation.implementation");
    private string DeclarationKindLabel => owner.L("navigation.declaration");
    private string ReferencesKindLabel => owner.L("navigation.references");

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
        return await NavigateOrPeekLinksAsync(links, targetPos, DefinitionKindLabel, linked.Token).ConfigureAwait(false);
    }

    public async Task<bool> GoToTypeDefinitionAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var links = await TypeDefinitionProvider.ProvideTypeDefinitionAsync(tab.Session.Buffer, targetPos, linked.Token).ConfigureAwait(false);
        return await NavigateOrPeekLinksAsync(links, targetPos, TypeDefinitionKindLabel, linked.Token).ConfigureAwait(false);
    }

    public async Task<bool> GoToImplementationAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var links = await ImplementationProvider.ProvideImplementationAsync(tab.Session.Buffer, targetPos, linked.Token).ConfigureAwait(false);
        return await NavigateOrPeekLinksAsync(links, targetPos, ImplementationKindLabel, linked.Token).ConfigureAwait(false);
    }

    public async Task<bool> GoToDeclarationAsync(TextPosition? position = null, CancellationToken ct = default)
    {
        if (IsDisposed || tab.Session.IsDisposed || tab.Session.Buffer.IsDisposed)
            return false;

        var targetPos = position ?? editor.GetPosition() ?? new TextPosition(1, 1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCts.Token, ct);
        var links = await DeclarationProvider.ProvideDeclarationAsync(tab.Session.Buffer, targetPos, linked.Token).ConfigureAwait(false);
        return await NavigateOrPeekLinksAsync(links, targetPos, DeclarationKindLabel, linked.Token).ConfigureAwait(false);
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
                string.IsNullOrWhiteSpace(word) ? ReferencesKindLabel : word,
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
            string.IsNullOrWhiteSpace(title) ? ReferencesKindLabel : title,
            converted,
            lifetimeCts.Token).ConfigureAwait(false);
        return true;
    }

    internal async Task<bool> HandleEditorPeekLocationsAsync(
        string title,
        TextPosition anchorPos,
        IReadOnlyList<CodeEditorLocationLink> links)
    {
        if (IsDisposed || tab.Session.IsDisposed || links is null || links.Count == 0)
            return false;

        var ct = lifetimeCts.Token;
        var metadataStore = owner.MetadataSourceStore;
        var requestingUri = tab.Session.CanonicalUri;
        var requestingPath = requestingUri.IsFile
            ? WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(requestingUri)
            : tab.Document.Path;

        List<LanguageClientLocation> unique = [with(capacity: links.Count)];
        HashSet<(string FileKey, int StartLine, int StartCol)> seen = [with(capacity: links.Count)];

        for (int i = 0; i < links.Count; i++)
        {
            var link = links[i];
            if (link?.Uri is null)
                continue;

            var sel = link.TargetSelectionRange ?? link.Range;
            var targetUri = link.Uri;
            int lineOffset = 0;

            var rawUri = targetUri.IsAbsoluteUri ? targetUri.OriginalString : targetUri.ToString();
            if (metadataStore is not null && !targetUri.IsFile && metadataStore.IsMetadataUri(rawUri))
            {
                var materializedPath = await owner.ResolveMetadataDefinitionForNavigationAsync(requestingPath, rawUri, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(materializedPath) && File.Exists(materializedPath))
                {
                    if (metadataStore.TryGetMetadataInfo(materializedPath, out var metaInfo))
                        lineOffset = metaInfo.HeaderLineCount;
                    targetUri = new Uri(Path.GetFullPath(materializedPath));
                }
            }
            else if (targetUri.IsFile)
            {
                targetUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(targetUri);
            }

            int startLine = Math.Max(1, sel.StartLineNumber + lineOffset);
            int startCol = Math.Max(1, sel.StartColumn);
            int endLine = Math.Max(startLine, sel.EndLineNumber + lineOffset);
            int endCol = endLine == startLine ? Math.Max(startCol, sel.EndColumn) : Math.Max(1, sel.EndColumn);

            var fileKey = Workbench.BuildPeekFileKey(targetUri, targetUri.OriginalString);
            if (!seen.Add((fileKey, startLine, startCol)))
                continue;

            unique.Add(new LanguageClientLocation(targetUri, startLine, startCol, endLine, endCol));
        }

        if (unique.Count == 0)
            return true;

        bool isReferences = string.Equals(title, "References", StringComparison.OrdinalIgnoreCase);

        // When multiple registered providers (e.g. LspProviders + ArcDefinitionProviderAdapter) return
        // duplicate copies of the exact same single target on Ctrl+Click / GoToDefinition, collapse and jump directly.
        if (!isReferences && unique.Count == 1 && links.Count > 1)
        {
            var only = unique[0];
            await owner.NavigateToLocationTargetAsync(
                requestingUri,
                only.TargetUri,
                only.StartLineNumber,
                only.StartColumn,
                only.EndLineNumber,
                only.EndColumn,
                ct).ConfigureAwait(false);
            return true;
        }

        var kindLabel = title switch
        {
            "Definitions" => DefinitionKindLabel,
            "Declarations" => DeclarationKindLabel,
            "Type Definitions" => TypeDefinitionKindLabel,
            "Implementations" => ImplementationKindLabel,
            "References" => ReferencesKindLabel,
            _ => string.IsNullOrWhiteSpace(title) ? DefinitionKindLabel : title,
        };

        await OpenPeekViewOnUiAsync(anchorPos, kindLabel, unique, ct).ConfigureAwait(false);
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
        List<WorkspaceLocationLink> unique = [with(capacity: links.Count)];
        HashSet<(string FileKey, int StartLine, int StartCol)> seen = [with(capacity: links.Count)];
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
        if (ReferenceEquals(editor.OnPeekLocations, peekLocationsHandler))
            editor.OnPeekLocations = previousPeekLocations;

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
            return await owner.HandleArcNavigationLinksAsync(position, owner.DefinitionKindLabel, links, linked.Token).ConfigureAwait(false);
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
            return await owner.HandleArcNavigationLinksAsync(position, owner.TypeDefinitionKindLabel, links, linked.Token).ConfigureAwait(false);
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
            return await owner.HandleArcNavigationLinksAsync(position, owner.ImplementationKindLabel, links, linked.Token).ConfigureAwait(false);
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
            return await owner.HandleArcNavigationLinksAsync(position, owner.DeclarationKindLabel, links, linked.Token).ConfigureAwait(false);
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
            await owner.OpenPeekViewOnUiAsync(position, owner.ReferencesKindLabel, locs, linked.Token).ConfigureAwait(false);
            return null;
        }
    }

    private sealed class ArcExtensionCompletionProviderAdapter(EditorHoverAndNavigationRegistration reg) : ICodeEditorCompletionProvider
    {
        public string ProviderId => "awacode.extensionCompletion";
        public IReadOnlyList<string>? TriggerCharacters => null;

        public async ValueTask<IReadOnlyList<CodeEditorCompletionItem>?> ProvideCompletionsAsync(
            EditorDocument document,
            CodeEditorCompletionContext context,
            CancellationToken cancellationToken)
        {
            if (reg.IsDisposed || document.IsDisposed || document.IsReadOnly || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = reg.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var replaceRange = new TextRange(
                context.Position.LineNumber,
                context.WordStartColumn,
                context.Position.LineNumber,
                context.Position.Column);
            var items = await reg.owner.QueryExtensionCompletionsAsync(
                document.Resource,
                context.LanguageId,
                context.Position,
                replaceRange,
                context.TriggerCharacter,
                linked.Token).ConfigureAwait(false);
            return items.Count > 0 ? items : null;
        }
    }

    private sealed class ArcExtensionCodeLensProviderAdapter : ICodeEditorCodeLensProvider, IDisposable
    {
        private readonly EditorHoverAndNavigationRegistration reg;
        private int adapterDisposed;

        public ArcExtensionCodeLensProviderAdapter(EditorHoverAndNavigationRegistration reg)
        {
            this.reg = reg;
            reg.owner.ExtensionDecorationsOrFeaturesChanged += OnExtensionFeaturesChanged;
        }

        public event Action? Changed;

        public async ValueTask<IReadOnlyList<CodeEditorCodeLens>?> ProvideCodeLensesAsync(
            EditorDocument document,
            CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref adapterDisposed) != 0 || reg.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = reg.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            var lenses = await reg.owner.QueryExtensionCodeLensesAsync(
                document.Resource,
                document.LanguageId,
                linked.Token).ConfigureAwait(false);
            return lenses.Count > 0 ? lenses : null;
        }

        private void OnExtensionFeaturesChanged()
        {
            if (Volatile.Read(ref adapterDisposed) == 0 && !reg.IsDisposed)
                Changed?.Invoke();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref adapterDisposed, 1) != 0)
                return;
            reg.owner.ExtensionDecorationsOrFeaturesChanged -= OnExtensionFeaturesChanged;
            Changed = null;
        }
    }

    private sealed class ArcExtensionSemanticTokensHost : IDisposable
    {
        private readonly EditorHoverAndNavigationRegistration reg;
        private readonly EditorDocument buffer;
        private readonly Lock gate = new();
        private IDisposable? activeRegistration;
        private ArcExtensionSemanticTokensProviderAdapter? activeAdapter;
        private CodeEditorSemanticTokensLegend? activeLegend;
        private int hostDisposed;

        public ArcExtensionSemanticTokensHost(EditorHoverAndNavigationRegistration reg, EditorDocument buffer)
        {
            this.reg = reg;
            this.buffer = buffer;
            reg.owner.ExtensionDecorationsOrFeaturesChanged += OnExtensionFeaturesChanged;
            SyncRegistrationOnUi();
        }

        private void OnExtensionFeaturesChanged()
        {
            if (Volatile.Read(ref hostDisposed) != 0 || reg.IsDisposed || buffer.IsDisposed)
                return;

            if (reg.owner.UiDispatcher.CheckAccess() || !reg.owner.UiDispatcher.IsAlive)
                SyncRegistrationOnUi();
            else
                reg.owner.UiDispatcher.TryPost(
                    SyncRegistrationOnUi,
                    expectedEpoch: null,
                    category: DiagnosticCategories.ExtensionHost,
                    operationName: "exthost.semantic_tokens.sync");
        }

        private void SyncRegistrationOnUi()
        {
            if (Volatile.Read(ref hostDisposed) != 0 || reg.IsDisposed || buffer.IsDisposed)
                return;

            var desiredLegend = reg.owner.ResolveExtensionSemanticTokensLegend(buffer.Resource, buffer.LanguageId);

            IDisposable? toDispose = null;
            ArcExtensionSemanticTokensProviderAdapter? toNotify = null;

            lock (gate)
            {
                if (Volatile.Read(ref hostDisposed) != 0)
                    return;

                if (desiredLegend is null)
                {
                    toDispose = activeRegistration;
                    activeRegistration = null;
                    activeAdapter = null;
                    activeLegend = null;
                }
                else if (activeRegistration is not null &&
                         activeAdapter is not null &&
                         activeLegend is not null &&
                         LegendsEqual(activeLegend, desiredLegend))
                {
                    toNotify = activeAdapter;
                }
                else
                {
                    toDispose = activeRegistration;
                    activeRegistration = null;
                    activeAdapter = null;
                    activeLegend = null;

                    if (!buffer.IsDisposed)
                    {
                        var adapter = new ArcExtensionSemanticTokensProviderAdapter(reg, desiredLegend);
                        activeRegistration = buffer.RegisterSemanticTokensProvider(adapter);
                        activeAdapter = adapter;
                        activeLegend = desiredLegend;
                    }
                }
            }

            if (toDispose is not null)
            {
                try { toDispose.Dispose(); }
                catch { }
            }

            toNotify?.NotifyChanged();
        }

        private static bool LegendsEqual(CodeEditorSemanticTokensLegend a, CodeEditorSemanticTokensLegend b)
        {
            if (a.TokenTypes.Count != b.TokenTypes.Count || a.TokenModifiers.Count != b.TokenModifiers.Count)
                return false;
            for (int i = 0; i < a.TokenTypes.Count; i++)
            {
                if (!string.Equals(a.TokenTypes[i], b.TokenTypes[i], StringComparison.Ordinal))
                    return false;
            }
            for (int i = 0; i < a.TokenModifiers.Count; i++)
            {
                if (!string.Equals(a.TokenModifiers[i], b.TokenModifiers[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref hostDisposed, 1) != 0)
                return;

            reg.owner.ExtensionDecorationsOrFeaturesChanged -= OnExtensionFeaturesChanged;

            IDisposable? toDispose;
            lock (gate)
            {
                toDispose = activeRegistration;
                activeRegistration = null;
                activeAdapter = null;
                activeLegend = null;
            }

            if (toDispose is not null)
            {
                try { toDispose.Dispose(); }
                catch { }
            }
        }
    }

    private sealed class ArcExtensionSemanticTokensProviderAdapter(
        EditorHoverAndNavigationRegistration reg,
        CodeEditorSemanticTokensLegend legend) : ICodeEditorSemanticTokensProvider
    {
        public CodeEditorSemanticTokensLegend Legend => legend;

        public event Action? Changed;

        public void NotifyChanged() => Changed?.Invoke();

        public async ValueTask<CodeEditorSemanticTokens?> ProvideDocumentSemanticTokensAsync(
            EditorDocument document,
            CancellationToken cancellationToken)
        {
            if (reg.IsDisposed || document.IsDisposed || cancellationToken.IsCancellationRequested)
                return null;

            using var linked = reg.TryCreateLinkedCancellation(cancellationToken);
            if (linked is null)
                return null;

            return await reg.owner.QueryExtensionDocumentSemanticTokensForEditorAsync(
                document.Resource,
                document.LanguageId,
                linked.Token).ConfigureAwait(false);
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
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);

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
                    evalResult = await evaluateDebugHover(expr, ct);
                    if (evalResult is null && !string.Equals(expr, debugWordMatch.Word, StringComparison.Ordinal))
                    {
                        evaluatedExpr = debugWordMatch.Word;
                        hoverRange = debugWordMatch.Range;
                        evalResult = await evaluateDebugHover(debugWordMatch.Word, ct);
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
                        childVars = await getDebugVars(evalResult.VariablesReference, ct);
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
                var hover = await lspHover(docUri, position.LineNumber, position.Column, timeoutCts.Token);
                if (hover is { Contents.Count: > 0 })
                {
                    List<string> parts = [with(capacity: hover.Contents.Count)];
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
                // Fall back seamlessly to extension / local workspace symbol analyzer.
            }
        }

        // 1b. Extension Host Hover providers + TextEditorDecoration hoverMessage.
        if (host.RequestExtensionHoverAsync is { } extHoverQuery)
        {
            try
            {
                using var extTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                extTimeoutCts.CancelAfter(host.LspTimeoutMs);
                var extHover = await extHoverQuery(docUri, languageId, position.LineNumber, position.Column, extTimeoutCts.Token);
                if (extHover is not null && !string.IsNullOrWhiteSpace(extHover.Markdown))
                    return extHover;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back cleanly to local analyzer.
            }
        }

        if (ct.IsCancellationRequested || document.IsDisposed || wordMatch is not { } match)
            return null;

        // 2. Lazily capture document text & open documents ONLY when falling back to local workspace analysis.
        var docText = document.GetText();
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

        return await Task.Run(
            () => WorkspaceSymbolNavigationAnalyzer.BuildLocalHover(
                match.Word,
                match.Range,
                docText,
                docUri,
                languageId,
                workspaceRoot,
                openDocs,
                ct,
                host.Localizer),
            ct).ConfigureAwait(false);
    }

    private static readonly FrozenSet<string> NonEvaluableDebugKeywords = CreateNonEvaluableDebugKeywords();
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> NonEvaluableDebugKeywordsLookup =
        NonEvaluableDebugKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static FrozenSet<string> CreateNonEvaluableDebugKeywords()
    {
        HashSet<string> keywords =
        [
            with(StringComparer.Ordinal),
            "if", "else", "for", "foreach", "while", "do", "switch", "case", "default",
            "break", "continue", "return", "throw", "try", "catch", "finally", "using",
            "namespace", "class", "struct", "record", "interface", "enum", "delegate",
            "public", "private", "protected", "internal", "static", "readonly", "const",
            "virtual", "override", "abstract", "sealed", "partial", "async", "await",
            "var", "void", "new", "is", "not", "and", "or", "in", "out", "ref", "params",
            "typeof", "nameof", "sizeof", "import", "from", "def", "pass",
            "function", "export", "extends", "implements", "let", "type",
        ];
        return keywords.ToFrozenSet(StringComparer.Ordinal);
    }

    private static bool IsNonEvaluableDebugKeyword(ReadOnlySpan<char> word) =>
        word.IsWhiteSpace() || NonEvaluableDebugKeywordsLookup.Contains(word);

    private string FormatDebugHoverMarkdown(
        string expression,
        DapEvaluateResult evalResult,
        IReadOnlyList<DapVariable> childVars)
    {
        const int maxPreviewItems = 8;
        var sb = new StringBuilder();
        sb.Append("**")
          .Append(host.Localizer?.Get("hover.debugEvaluation") ?? "Debug evaluation")
          .Append("**");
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
                sb.Append("\n- ").Append(FormatHoverTotalItems(totalCount));
        }

        return sb.ToString();
    }

    private string FormatHoverTotalItems(int totalCount)
    {
        const string key = "hover.totalItems";
        if (host.Localizer is { } localizer)
        {
            var localized = localizer.Format(key, totalCount);
            if (!string.Equals(localized, key, StringComparison.Ordinal))
                return localized;
        }
        return string.Create(CultureInfo.InvariantCulture, $"… {totalCount} items total");
    }

    private string FormatHoverDefinedIn(string fileDisplayName, int lineNumber)
    {
        const string key = "hover.definedIn";
        if (host.Localizer is { } localizer)
        {
            var localized = localizer.Format(key, fileDisplayName, lineNumber);
            if (!string.Equals(localized, key, StringComparison.Ordinal))
                return localized;
        }
        return string.Create(CultureInfo.InvariantCulture, $"Defined in `{fileDisplayName}:{lineNumber}`");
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
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspDefinitionAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (host.RequestExtensionDefinitionAsync is { } extDefQuery)
        {
            try
            {
                using var extTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                extTimeoutCts.CancelAfter(host.LspTimeoutMs);
                var extLinks = await extDefQuery(docUri, languageId, position.LineNumber, position.Column, extTimeoutCts.Token);
                if (extLinks.Count > 0)
                    return extLinks;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        if (ct.IsCancellationRequested || document.IsDisposed || wordMatch is not { } match)
            return [];

        var docText = document.GetText();
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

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
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspTypeDefinitionAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (ct.IsCancellationRequested || document.IsDisposed || wordMatch is not { } match)
            return [];

        var docText = document.GetText();
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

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
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspImplementationAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (ct.IsCancellationRequested || document.IsDisposed || wordMatch is not { } match)
            return [];

        var docText = document.GetText();
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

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
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);

        var lspLinks = await WorkspaceSymbolNavigationAnalyzer.TryQueryLspLocationsAsync(
            host.RequestLspDeclarationAsync,
            docUri,
            position,
            wordMatch?.Range,
            host.LspTimeoutMs,
            ct);
        if (lspLinks.Count > 0)
            return lspLinks;

        if (ct.IsCancellationRequested || document.IsDisposed || wordMatch is not { } match)
            return [];

        bool isCOrCpp = string.Equals(languageId, "c", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(languageId, "cpp", StringComparison.OrdinalIgnoreCase);
        if (isCOrCpp)
        {
            var docText = document.GetText();
            var workspaceRoot = host.GetWorkspaceRoot();
            var openDocs = host.CaptureOpenDocuments();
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
                ct);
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
        var wordMatch = WorkspaceSymbolNavigationAnalyzer.TryExtractWordAtPosition(document, position);

        if (host.RequestLspReferencesAsync is { } lspRefs)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(host.LspTimeoutMs);
                var results = await lspRefs(docUri, position.LineNumber, position.Column, includeDeclaration, timeoutCts.Token);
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

        if (ct.IsCancellationRequested || document.IsDisposed || wordMatch is not { } match)
            return [];

        var docText = document.GetText();
        var workspaceRoot = host.GetWorkspaceRoot();
        var openDocs = host.CaptureOpenDocuments();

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
    private const int MaxWorkspaceFilesToScan = 1200;
    private const int MaxWorkspaceFileNamesToInspect = 12000;
    private const long MaxFileSizeBytes = 256 * 1024;
    private const int MaxCachedFiles = 512;
    internal const long MaxFileCacheBytes = 16L * 1024L * 1024L;

    private static readonly ConcurrentDictionary<string, CachedFileSnapshot> FileCache = new(StringComparer.Ordinal);
    private static readonly Lock FileCacheTrimGate = new();
    private static IDisposable? fileCacheTrimRegistration;
    private static long fileCacheApproxBytes;

    internal static int CachedFileCount => FileCache.Count;
    internal static long CachedFileApproxBytes => Interlocked.Read(ref fileCacheApproxBytes);
    internal static bool IsFileCacheTrimmerRegistered => Volatile.Read(ref fileCacheTrimRegistration) is not null;

    internal static int TrimFileCache()
    {
        int evicted = FileCache.Count;
        if (evicted > 0)
            FileCache.Clear();
        Interlocked.Exchange(ref fileCacheApproxBytes, 0);

        IDisposable? toDispose = null;
        lock (FileCacheTrimGate)
        {
            if (FileCache.IsEmpty && fileCacheTrimRegistration is not null)
            {
                toDispose = fileCacheTrimRegistration;
                Volatile.Write(ref fileCacheTrimRegistration, null);
            }
        }

        toDispose?.Dispose();
        return evicted;
    }

    private static void EnsureFileCacheTrimmerRegistered()
    {
        if (Volatile.Read(ref fileCacheTrimRegistration) is not null)
            return;

        lock (FileCacheTrimGate)
        {
            if (fileCacheTrimRegistration is null && !FileCache.IsEmpty)
            {
                var reg = MemoryTrimCoordinator.Shared.RegisterTrimmer(
                    "workspace-symbol-file-cache",
                    static () => _ = TrimFileCache());
                Volatile.Write(ref fileCacheTrimRegistration, reg);
            }
        }
    }

    private static readonly FrozenSet<string> IgnoredDirectoryNames = CreateOrdinalIgnoreCaseFrozenSet(
    [
        ".git", ".vs", ".vscode", ".idea", ".venv", "venv",
        "bin", "obj", "node_modules", "dist", "build", "out",
        "artifacts", "__pycache__", ".next", "TestResults",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> IgnoredDirectoryNamesLookup =
        IgnoredDirectoryNames.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpTypeKeywords = CreateOrdinalFrozenSet(
    [
        "class", "interface", "struct", "record", "enum", "union", "delegate",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpTypeKeywordsLookup =
        CSharpTypeKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpControlKeywords = CreateOrdinalFrozenSet(
    [
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "catch", "finally",
        "using", "lock", "fixed", "checked", "unchecked", "return", "throw", "yield", "await",
        "new", "nameof", "typeof", "sizeof", "default", "when", "where", "try", "goto", "break",
        "continue", "base", "this", "get", "set", "init", "add", "remove", "var", "class",
        "struct", "interface", "record", "enum", "union", "namespace", "delegate", "event",
        "operator", "implicit", "explicit", "true", "false", "null", "is", "as", "in", "out", "ref",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpControlKeywordsLookup =
        CSharpControlKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpModifierKeywords = CreateOrdinalFrozenSet(
    [
        "public", "internal", "protected", "private", "static", "readonly", "const",
        "virtual", "override", "abstract", "sealed", "extern", "unsafe", "async",
        "partial", "new", "required", "volatile", "ref", "file", "scoped", "closed",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpModifierKeywordsLookup =
        CSharpModifierKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> TypeScriptControlKeywords = CreateOrdinalFrozenSet(
    [
        "if", "else", "for", "while", "do", "switch", "case", "catch", "finally", "try",
        "return", "throw", "new", "typeof", "instanceof", "void", "delete", "await", "yield",
        "import", "export", "from", "super", "this", "constructor", "function", "class",
        "interface", "type", "enum", "const", "let", "var", "default", "break", "continue",
        "true", "false", "null", "undefined", "as", "extends", "implements",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> TypeScriptControlKeywordsLookup =
        TypeScriptControlKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> TypeScriptModifierKeywords = CreateOrdinalFrozenSet(
    [
        "export", "default", "declare", "abstract", "async", "public", "private", "protected", "readonly", "static",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> TypeScriptModifierKeywordsLookup =
        TypeScriptModifierKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CppControlKeywords = CreateOrdinalFrozenSet(
    [
        "if", "else", "for", "while", "do", "switch", "case", "catch", "try", "return",
        "throw", "new", "delete", "sizeof", "alignof", "decltype", "goto", "break", "continue",
        "namespace", "using", "typedef", "class", "struct", "union", "enum", "template",
        "typename", "public", "private", "protected", "virtual", "override", "final", "const",
        "constexpr", "static", "inline", "extern", "auto", "true", "false", "nullptr", "this",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CppControlKeywordsLookup =
        CppControlKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> InvocationTrailingKeywords = CreateOrdinalFrozenSet(
    [
        "new", "return", "await", "throw", "yield", "case", "nameof", "typeof",
    ]);
    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> InvocationTrailingKeywordsLookup =
        InvocationTrailingKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenDictionary<string, (string Signature, string Description)> BuiltInQuickHints =
        CreateBuiltInQuickHints();
    private static readonly FrozenDictionary<string, (string Signature, string Description)>.AlternateLookup<ReadOnlySpan<char>> BuiltInQuickHintsLookup =
        BuiltInQuickHints.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly SearchValues<char> NewLineChars = SearchValues.Create(['\r', '\n']);
    private static readonly SearchValues<char> QuoteChars = SearchValues.Create(['"', '\'']);
    private static readonly SearchValues<char> ParamBoundaryChars = SearchValues.Create(['(', ',']);
    private static readonly SearchValues<char> DisallowedTypeExprChars =
        SearchValues.Create(['"', '\'', ';', '=', '{', '}', '+', '-', '/', '%', '!', '&', '|']);
    private static readonly SearchValues<char> HeaderStopChars = SearchValues.Create(['{', ';']);
    private static readonly SearchValues<char> BaseListCutChars = SearchValues.Create(['<', '(', ' ']);
    private static readonly SearchValues<char> InvocationTrailingChars =
        SearchValues.Create(['=', '(', '[', '{', ',', '!', '?', ':', ';', '+', '-', '*', '/', '&', '|']);
    private static readonly SearchValues<char> AttrOrExprChars = SearchValues.Create(['[', ']', '(', ';', '{', '=']);

    private static readonly string[] CSharpParamModifiers =
    [
        "this ", "params ", "scoped ", "ref readonly ", "ref ", "out ", "in ",
    ];
    private static readonly string[] CppAccessSpecifiers =
    [
        "public ", "private ", "protected ", "virtual ",
    ];
    private static readonly string[] CSharpExtensions = [".cs", ".csx"];
    private static readonly string[] TypeScriptExtensions = [".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs"];
    private static readonly string[] PythonExtensions = [".py", ".pyi"];
    private static readonly string[] CppExtensions = [".h", ".hpp", ".hh", ".hxx", ".c", ".cpp", ".cc", ".cxx"];

    private static FrozenSet<string> CreateOrdinalFrozenSet(string[] items)
    {
        HashSet<string> set = [with(items.Length, StringComparer.Ordinal), .. items];
        return set.ToFrozenSet(StringComparer.Ordinal);
    }

    private static FrozenSet<string> CreateOrdinalIgnoreCaseFrozenSet(string[] items)
    {
        HashSet<string> set = [with(items.Length, StringComparer.OrdinalIgnoreCase), .. items];
        return set.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    private static FrozenDictionary<string, (string Signature, string Description)> CreateBuiltInQuickHints() =>
        new Dictionary<string, (string Signature, string Description)>(64, StringComparer.Ordinal)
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
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal readonly record struct TypeDeclarationMatch(int StartColumn, int EndColumn);

    internal readonly record struct MemberDeclarationMatch(int StartColumn, int EndColumn);

    internal readonly record struct ScopedVariableMatch(int StartColumn, int EndColumn, string? ExplicitSignature);

    /// <summary>
    /// Non-boxing C# 15 union capturing hot-path line declaration matches without boxing or multi-out parameters.
    /// </summary>
    [Union]
    internal readonly struct DeclarationMatchOutcome : IUnion
    {
        private readonly int startColumn;
        private readonly int endColumn;
        private readonly string? explicitSignature;
        private readonly byte tag; // 0 = none, 1 = type, 2 = member, 3 = scoped variable/param

        public DeclarationMatchOutcome(TypeDeclarationMatch value)
        {
            startColumn = value.StartColumn;
            endColumn = value.EndColumn;
            explicitSignature = null;
            tag = 1;
        }

        public DeclarationMatchOutcome(MemberDeclarationMatch value)
        {
            startColumn = value.StartColumn;
            endColumn = value.EndColumn;
            explicitSignature = null;
            tag = 2;
        }

        public DeclarationMatchOutcome(ScopedVariableMatch value)
        {
            startColumn = value.StartColumn;
            endColumn = value.EndColumn;
            explicitSignature = value.ExplicitSignature;
            tag = 3;
        }

        public object? Value => tag switch
        {
            1 => new TypeDeclarationMatch(startColumn, endColumn),
            2 => new MemberDeclarationMatch(startColumn, endColumn),
            3 => new ScopedVariableMatch(startColumn, endColumn, explicitSignature),
            _ => null,
        };

        public bool HasValue => tag != 0;

        public bool TryGetValue(out TypeDeclarationMatch value)
        {
            if (tag == 1)
            {
                value = new TypeDeclarationMatch(startColumn, endColumn);
                return true;
            }
            value = default;
            return false;
        }

        public bool TryGetValue(out MemberDeclarationMatch value)
        {
            if (tag == 2)
            {
                value = new MemberDeclarationMatch(startColumn, endColumn);
                return true;
            }
            value = default;
            return false;
        }

        public bool TryGetValue(out ScopedVariableMatch value)
        {
            if (tag == 3)
            {
                value = new ScopedVariableMatch(startColumn, endColumn, explicitSignature);
                return true;
            }
            value = default;
            return false;
        }
    }

    private sealed record CachedFileSnapshot(long LastWriteTicks, long FileLength, string Text);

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

    public static bool TryLookupBuiltInQuickHint(
        ReadOnlySpan<char> token,
        out (string Signature, string Description) hint) =>
        BuiltInQuickHintsLookup.TryGetValue(token, out hint);

    public static bool TryLookupBuiltInQuickHintAtColumn(
        ReadOnlySpan<char> line,
        int column,
        out (string Signature, string Description) hint,
        out int startCol,
        out int endCol)
    {
        if (TryExtractWordSpanInLine(line, column, out var wordSpan, out startCol, out endCol) &&
            BuiltInQuickHintsLookup.TryGetValue(wordSpan, out hint))
        {
            return true;
        }

        hint = default;
        startCol = 1;
        endCol = 1;
        return false;
    }

    public static bool TryExtractWordSpanInLine(
        ReadOnlySpan<char> line,
        int column,
        out ReadOnlySpan<char> word,
        out int startCol,
        out int endCol)
    {
        if (line.IsEmpty)
        {
            word = ReadOnlySpan<char>.Empty;
            startCol = 1;
            endCol = 1;
            return false;
        }

        int idx = Math.Clamp(column - 1, 0, line.Length);
        if (idx == line.Length || !IsIdentifierPart(line[idx]))
        {
            if (idx > 0 && IsIdentifierPart(line[idx - 1]))
            {
                idx--;
            }
            else
            {
                word = ReadOnlySpan<char>.Empty;
                startCol = 1;
                endCol = 1;
                return false;
            }
        }

        int start = idx;
        while (start > 0 && IsIdentifierPart(line[start - 1]))
            start--;

        int end = idx + 1;
        while (end < line.Length && IsIdentifierPart(line[end]))
            end++;

        if (end <= start || !IsIdentifierStart(line[start]))
        {
            word = ReadOnlySpan<char>.Empty;
            startCol = 1;
            endCol = 1;
            return false;
        }

        word = line[start..end];
        startCol = start + 1;
        endCol = end + 1;
        return true;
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

        if (!TryExtractWordSpanInLine(line.AsSpan(), column, out var wordSpan, out int startCol, out int endCol))
            return null;

        var word = wordSpan.Length == line.Length ? line : wordSpan.ToString();
        return new WordMatch(word, new TextRange(lineNumber, startCol, lineNumber, endCol));
    }

    private static string FormatHoverDefinedIn(UiLocalizer? localizer, string fileDisplayName, int lineNumber)
    {
        const string key = "hover.definedIn";
        if (localizer is not null)
        {
            var localized = localizer.Format(key, fileDisplayName, lineNumber);
            if (!string.Equals(localized, key, StringComparison.Ordinal))
                return localized;
        }
        return string.Create(CultureInfo.InvariantCulture, $"Defined in `{fileDisplayName}:{lineNumber}`");
    }

    public static WorkspaceHoverResult? BuildLocalHover(
        string symbolName,
        TextRange wordRange,
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        CancellationToken ct,
        UiLocalizer? localizer = null)
    {
        ct.ThrowIfCancellationRequested();
        var lang = NormalizeLanguage(languageId);
        var qualifierName = TryExtractQualifierBeforeWord(documentText, wordRange);
        var declarations = CollectDeclarationsForSymbol(
            symbolName,
            documentText,
            documentUri,
            lang,
            workspaceRoot,
            openDocs,
            typesOnly: false,
            preferHeadersFirst: false,
            ct,
            qualifierName: qualifierName);

        if (declarations.Count > 0)
        {
            var best = declarations[0];
            var fence = CodeFenceLanguageFor(lang);
            var sb = new StringBuilder(160);
            sb.Append("```").Append(fence).Append('\n');
            sb.Append(best.Signature).Append('\n');
            sb.Append("```");

            if (!string.IsNullOrWhiteSpace(best.DocumentationMarkdown))
            {
                sb.Append("\n\n").Append(best.DocumentationMarkdown);
            }

            sb.Append("\n\n*")
              .Append(FormatHoverDefinedIn(localizer, best.FileDisplayName, best.LineNumber))
              .Append('*');

            return new WorkspaceHoverResult(sb.ToString(), wordRange, IsFromLsp: false);
        }

        if (BuiltInQuickHintsLookup.TryGetValue(symbolName.AsSpan(), out var builtIn))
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
        var qualifierName = TryExtractQualifierBeforeWord(documentText, originRange);
        bool preferTypeDeclaration = lang == "csharp" && IsPrecededByNewKeyword(documentText, originRange);
        var decls = CollectDeclarationsForSymbol(
            symbolName,
            documentText,
            documentUri,
            lang,
            workspaceRoot,
            openDocs,
            typesOnly: preferTypeDeclaration,
            preferHeadersFirst,
            ct,
            qualifierName: qualifierName);

        if (decls.Count == 0 && preferTypeDeclaration)
        {
            decls = CollectDeclarationsForSymbol(
                symbolName,
                documentText,
                documentUri,
                lang,
                workspaceRoot,
                openDocs,
                typesOnly: false,
                preferHeadersFirst,
                ct,
                qualifierName: qualifierName);
        }

        if (decls.Count == 0)
            return [];

        List<WorkspaceLocationLink> links = [with(capacity: decls.Count)];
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
        bool hasSelf = false;
        for (int i = 0; i < candidateTypes.Count; i++)
        {
            if (string.Equals(candidateTypes[i], symbolName, StringComparison.Ordinal))
            {
                hasSelf = true;
                break;
            }
        }
        if (!hasSelf)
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
        if (string.IsNullOrWhiteSpace(targetSymbolName) || IsControlKeyword(targetSymbolName.AsSpan(), lang))
            return [];

        List<WorkspaceLocationLink> results = [with(capacity: 8)];
        HashSet<(string UriKey, int Line, int Col)> seen = [with(capacity: 16)];

        void ScanFile(Uri fileUri, string fileText)
        {
            ct.ThrowIfCancellationRequested();
            if (!fileText.AsSpan().Contains(targetSymbolName.AsSpan(), StringComparison.Ordinal))
                return;

            var fileLines = SplitLines(fileText);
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

        ScanFile(documentUri, documentText);

        foreach (var (peerUri, peerText) in EnumeratePeerDocuments(documentUri, lang, workspaceRoot, openDocs, ct))
            ScanFile(peerUri, peerText);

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
        List<LanguageClientLocation> results = [with(capacity: 16)];

        void ScanDocument(Uri uri, string text)
        {
            ct.ThrowIfCancellationRequested();
            if (!text.AsSpan().Contains(symbolName.AsSpan(), StringComparison.Ordinal))
                return;

            HashSet<(int Line, int StartCol)>? excludedDecls = null;
            if (!includeDeclaration)
            {
                List<DiscoveredDeclaration>? decls = null;
                ExtractDeclarationsFromText(uri, text, symbolName, lang, typesOnly: false, isCurrentFile: true, ref decls);
                if (decls is { Count: > 0 })
                {
                    excludedDecls = [with(capacity: decls.Count)];
                    for (int i = 0; i < decls.Count; i++)
                        excludedDecls.Add((decls[i].LineNumber, decls[i].StartColumn));
                }
            }

            ScanIdentifierReferencesInText(text, uri, symbolName, isPython, excludedDecls, results, ct);
        }

        ScanDocument(documentUri, documentText);
        foreach (var (peerUri, peerText) in EnumeratePeerDocuments(documentUri, lang, workspaceRoot, openDocs, ct))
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

    private static IReadOnlyList<DiscoveredDeclaration> CollectDeclarationsForSymbol(
        string symbolName,
        string documentText,
        Uri documentUri,
        string lang,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        bool typesOnly,
        bool preferHeadersFirst,
        CancellationToken ct,
        string? qualifierName = null)
    {
        List<DiscoveredDeclaration>? all = null;
        ExtractDeclarationsFromText(documentUri, documentText, symbolName, lang, typesOnly, isCurrentFile: true, ref all);

        if ((openDocs is { Count: > 0 }) || !string.IsNullOrWhiteSpace(workspaceRoot))
        {
            foreach (var (peerUri, peerText) in EnumeratePeerDocuments(
                documentUri,
                lang,
                workspaceRoot,
                openDocs,
                ct,
                preferredSymbolName: symbolName,
                preferredQualifierName: qualifierName))
            {
                ct.ThrowIfCancellationRequested();
                if (!peerText.AsSpan().Contains(symbolName.AsSpan(), StringComparison.Ordinal))
                    continue;
                ExtractDeclarationsFromText(peerUri, peerText, symbolName, lang, typesOnly, isCurrentFile: false, ref all);
            }
        }

        if (all is null || all.Count == 0)
            return [];

        if (all.Count > 1)
        {
            all.Sort((a, b) =>
            {
                if (preferHeadersFirst)
                {
                    int ah = IsHeaderFile(a.FileUri) ? 0 : 1;
                    int bh = IsHeaderFile(b.FileUri) ? 0 : 1;
                    if (ah != bh) return ah.CompareTo(bh);
                }

                if (!string.IsNullOrWhiteSpace(qualifierName))
                {
                    int aq = FileNameMatchesHint(a.FileDisplayName, qualifierName) ? 0 : 1;
                    int bq = FileNameMatchesHint(b.FileDisplayName, qualifierName) ? 0 : 1;
                    if (aq != bq) return aq.CompareTo(bq);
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
        }

        return all;
    }

    private static string? TryExtractQualifierBeforeWord(string documentText, TextRange wordRange)
    {
        if (string.IsNullOrEmpty(documentText) || wordRange.StartLineNumber < 1 || wordRange.StartColumn <= 2)
            return null;

        // Locate start of target 1-based line without allocating a full line array.
        int line = 1;
        int lineStart = 0;
        var span = documentText.AsSpan();
        while (line < wordRange.StartLineNumber && lineStart < span.Length)
        {
            int nl = span[lineStart..].IndexOfAny(NewLineChars);
            if (nl < 0)
                return null;
            lineStart += nl + 1;
            if (span[lineStart - 1] == '\r' && lineStart < span.Length && span[lineStart] == '\n')
                lineStart++;
            line++;
        }

        if (line != wordRange.StartLineNumber || lineStart >= span.Length)
            return null;

        int nextNl = span[lineStart..].IndexOfAny(NewLineChars);
        var lineSpan = nextNl < 0 ? span[lineStart..] : span.Slice(lineStart, nextNl);

        int idx = Math.Min(wordRange.StartColumn - 1, lineSpan.Length) - 1;
        while (idx >= 0 && char.IsWhiteSpace(lineSpan[idx]))
            idx--;

        if (idx < 0)
            return null;

        if (lineSpan[idx] == '.')
        {
            idx--;
        }
        else if (idx >= 1 && lineSpan[idx] == ':' && lineSpan[idx - 1] == ':')
        {
            idx -= 2;
        }
        else
        {
            return null;
        }

        while (idx >= 0 && char.IsWhiteSpace(lineSpan[idx]))
            idx--;

        int end = idx + 1;
        while (idx >= 0 && IsIdentifierPart(lineSpan[idx]))
            idx--;

        int start = idx + 1;
        if (end <= start || !IsIdentifierStart(lineSpan[start]))
            return null;

        var qualifier = lineSpan[start..end];
        if (qualifier.SequenceEqual("this") || qualifier.SequenceEqual("base") || qualifier.SequenceEqual("self"))
            return null;

        return qualifier.ToString();
    }

    private static bool IsPrecededByNewKeyword(string documentText, TextRange wordRange)
    {
        if (string.IsNullOrEmpty(documentText) || wordRange.StartLineNumber < 1 || wordRange.StartColumn <= 4)
            return false;

        int line = 1;
        int lineStart = 0;
        var span = documentText.AsSpan();
        while (line < wordRange.StartLineNumber && lineStart < span.Length)
        {
            int nl = span[lineStart..].IndexOfAny(NewLineChars);
            if (nl < 0)
                return false;
            lineStart += nl + 1;
            if (span[lineStart - 1] == '\r' && lineStart < span.Length && span[lineStart] == '\n')
                lineStart++;
            line++;
        }

        if (line != wordRange.StartLineNumber || lineStart >= span.Length)
            return false;

        int nextNl = span[lineStart..].IndexOfAny(NewLineChars);
        var lineSpan = nextNl < 0 ? span[lineStart..] : span.Slice(lineStart, nextNl);

        int idx = Math.Min(wordRange.StartColumn - 1, lineSpan.Length) - 1;
        while (idx >= 0 && char.IsWhiteSpace(lineSpan[idx]))
            idx--;

        int end = idx + 1;
        while (idx >= 0 && IsIdentifierPart(lineSpan[idx]))
            idx--;

        int start = idx + 1;
        if (end - start != 3 || !lineSpan[start..end].SequenceEqual("new"))
            return false;

        return start == 0 || !IsIdentifierPart(lineSpan[start - 1]);
    }

    internal static IReadOnlyList<DiscoveredDeclaration> ScanDocumentDeclarationsForSymbol(
        Uri fileUri,
        string rawText,
        string targetSymbol,
        string languageId,
        bool typesOnly = false,
        bool isCurrentFile = true)
    {
        List<DiscoveredDeclaration>? results = null;
        ExtractDeclarationsFromText(fileUri, rawText, targetSymbol, NormalizeLanguage(languageId), typesOnly, isCurrentFile, ref results);
        return results is not null ? results : Array.Empty<DiscoveredDeclaration>();
    }

    private static void ExtractDeclarationsFromText(
        Uri fileUri,
        string rawText,
        string targetSymbol,
        string lang,
        bool typesOnly,
        bool isCurrentFile,
        ref List<DiscoveredDeclaration>? results)
    {
        var fullSpan = rawText.AsSpan();
        var targetSpan = targetSymbol.AsSpan();
        if (fullSpan.IsEmpty || targetSpan.IsEmpty || !fullSpan.Contains(targetSpan, StringComparison.Ordinal))
            return;

        if (lang == "python")
        {
            ExtractPythonDeclarationsFromText(fileUri, fullSpan, targetSymbol, targetSpan, typesOnly, isCurrentFile, ref results);
            return;
        }

        bool isCSharp = lang == "csharp";
        bool isTypeScript = !isCSharp && lang is "typescript" or "javascript";
        bool isCpp = !isCSharp && !isTypeScript && lang is "c" or "cpp";
        if (!isCSharp && !isTypeScript && !isCpp)
            return;

        string? fileName = null;
        bool inBlockComment = false;
        Span<char> commentScratch = stackalloc char[512];
        int lineStart = 0;
        int lineNum = 0;

        lineScan: while (lineStart <= fullSpan.Length)
        {
            lineNum++;
            var remaining = fullSpan[lineStart..];
            int nlIdx = remaining.IndexOfAny(NewLineChars);
            ReadOnlySpan<char> rawLine;
            int nextLineStart;

            if (nlIdx < 0)
            {
                rawLine = remaining;
                nextLineStart = fullSpan.Length + 1;
            }
            else
            {
                rawLine = remaining[..nlIdx];
                nextLineStart = lineStart + nlIdx + 1;
                if (remaining[nlIdx] == '\r' && nextLineStart < fullSpan.Length && fullSpan[nextLineStart] == '\n')
                    nextLineStart++;
            }

            char[]? rentedScratch = null;
            try
            {
                var codeSpan = StripBlockAndLineCommentsSpan(rawLine, ref inBlockComment, commentScratch, out rentedScratch);
                if (codeSpan.IsWhiteSpace() || !codeSpan.Contains(targetSpan, StringComparison.Ordinal))
                {
                    lineStart = nextLineStart;
                    continue lineScan;
                }

                var trimmed = codeSpan.Trim();
                DeclarationMatchOutcome outcome = isCSharp
                    ? MatchCSharpDeclaration(rawLine, trimmed, targetSpan, typesOnly)
                    : isTypeScript
                        ? MatchTypeScriptDeclaration(rawLine, trimmed, targetSpan, typesOnly)
                        : MatchCppDeclaration(rawLine, trimmed, targetSpan, typesOnly);

                SymbolDeclCategory category;
                int startCol;
                int endCol;
                string? explicitSig = null;

                switch (outcome)
                {
                    case TypeDeclarationMatch typeMatch:
                        category = SymbolDeclCategory.Type;
                        startCol = typeMatch.StartColumn;
                        endCol = typeMatch.EndColumn;
                        break;

                    case MemberDeclarationMatch memberMatch:
                        category = SymbolDeclCategory.Member;
                        startCol = memberMatch.StartColumn;
                        endCol = memberMatch.EndColumn;
                        break;

                    case ScopedVariableMatch varMatch:
                        category = SymbolDeclCategory.VariableOrParam;
                        startCol = varMatch.StartColumn;
                        endCol = varMatch.EndColumn;
                        explicitSig = varMatch.ExplicitSignature;
                        break;

                    case null:
                        lineStart = nextLineStart;
                        continue lineScan;
                }

                fileName ??= GetDisplayFileName(fileUri);
                var sig = explicitSig ?? CleanSignatureLine(rawLine);
                var doc = isCSharp
                    ? ExtractCSharpDocCommentFromText(fullSpan, lineStart)
                    : ExtractCStyleDocCommentFromText(fullSpan, lineStart);

                results ??= [with(capacity: 4)];
                results.Add(new DiscoveredDeclaration(
                    fileUri,
                    fileName,
                    targetSymbol,
                    sig,
                    doc,
                    category,
                    lineNum,
                    startCol,
                    endCol,
                    rawLine.Length + 1,
                    isCurrentFile));
            }
            finally
            {
                if (rentedScratch is not null)
                    ArrayPool<char>.Shared.Return(rentedScratch);
            }

            lineStart = nextLineStart;
        }
    }

    internal static DeclarationMatchOutcome MatchCSharpDeclaration(
        ReadOnlySpan<char> rawLine,
        ReadOnlySpan<char> trimmed,
        ReadOnlySpan<char> targetSymbol,
        bool typesOnly)
    {
        bool isUsingDirective = trimmed.StartsWith("using ", StringComparison.Ordinal) &&
            !trimmed.StartsWith("using var ", StringComparison.Ordinal) &&
            !trimmed.StartsWith("using (", StringComparison.Ordinal) &&
            !trimmed.Contains('=');

        if (isUsingDirective ||
            trimmed.StartsWith("return ", StringComparison.Ordinal) ||
            trimmed.StartsWith("throw ", StringComparison.Ordinal) ||
            trimmed.StartsWith("case ", StringComparison.Ordinal))
        {
            return default;
        }

        // Allow inline leading attributes such as "[Serializable] public partial class equipmentApplication".
        while (trimmed.StartsWith('['))
        {
            int depth = 0;
            int closeIdx = -1;
            bool inStr = false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (ch == '"' && (i == 0 || trimmed[i - 1] != '\\'))
                {
                    inStr = !inStr;
                    continue;
                }
                if (inStr) continue;
                if (ch == '[') depth++;
                else if (ch == ']')
                {
                    depth--;
                    if (depth == 0)
                    {
                        closeIdx = i;
                        break;
                    }
                }
            }

            if (closeIdx < 0 || closeIdx + 1 >= trimmed.Length)
                return default;

            trimmed = trimmed[(closeIdx + 1)..].TrimStart();
        }

        if (trimmed.IsEmpty)
            return default;

        Span<Range> tokenBuffer = stackalloc Range[64];
        var tokens = TokenizeHeaderWordRanges(trimmed, tokenBuffer, out var rentedTokens);
        try
        {
            if (tokens.Length < 2)
                return default;

            // 1. Type declarations: class / interface / struct / record / enum / union / delegate
            for (int t = 0; t < tokens.Length - 1; t++)
            {
                var kw = trimmed[tokens[t]];
                if (!CSharpTypeKeywordsLookup.Contains(kw))
                    continue;

                int nameIdx = t + 1;
                if (kw.SequenceEqual("record") && nameIdx < tokens.Length - 1)
                {
                    var nextWord = trimmed[tokens[nameIdx]];
                    if (nextWord.SequenceEqual("class") || nextWord.SequenceEqual("struct"))
                        nameIdx++;
                }

                if (kw.SequenceEqual("delegate"))
                {
                    // delegate ReturnType Name(...)
                    int parenIdx = trimmed.IndexOf('(');
                    if (parenIdx > 0)
                    {
                        var beforeParen = trimmed[..parenIdx].TrimEnd();
                        if (TryExtractTrailingIdentifierSpan(beforeParen, out var delName) &&
                            delName.SequenceEqual(targetSymbol) &&
                            TryFindSymbolColumns(rawLine, targetSymbol, out int delSc, out int delEc))
                        {
                            return new TypeDeclarationMatch(delSc, delEc);
                        }
                    }
                    continue;
                }

                if (nameIdx < tokens.Length && StripGenericSuffixSpan(trimmed[tokens[nameIdx]]).SequenceEqual(targetSymbol))
                {
                    // Ensure the type keyword isn't inside a generic constraint like "where T : class"
                    if (t > 0 && trimmed[tokens[t - 1]].SequenceEqual(":"))
                        continue;

                    if (TryFindSymbolColumnsAfterKeyword(rawLine, kw, targetSymbol, out int typeSc, out int typeEc))
                        return new TypeDeclarationMatch(typeSc, typeEc);
                }
            }
        }
        finally
        {
            if (rentedTokens is not null)
                ArrayPool<Range>.Shared.Return(rentedTokens);
        }

        if (typesOnly)
            return default;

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
                    if (TryGetFirstHeaderWord(prefix, out var firstWord) &&
                        !CSharpControlKeywordsLookup.Contains(firstWord) &&
                        TryFindSymbolColumns(rawLine, targetSymbol, out int methodSc, out int methodEc))
                    {
                        return new MemberDeclarationMatch(methodSc, methodEc);
                    }
                }
            }
        }

        // 3. Property / field / event / const / local variable declaration: [modifiers] Type TargetSymbol { ... } / => / = / ;
        var memberOrLocal = MatchCSharpMemberOrLocal(rawLine, trimmed, targetSymbol);
        if (memberOrLocal.HasValue)
            return memberOrLocal;

        // 4. Pattern-matching variables (`is [not] Type name`), `out`/`foreach`/`catch` locals, and parameters.
        return MatchCSharpPatternOrScopedVariable(rawLine, trimmed, targetSymbol);
    }

    private static DeclarationMatchOutcome MatchCSharpPatternOrScopedVariable(
        ReadOnlySpan<char> rawLine,
        ReadOnlySpan<char> trimmed,
        ReadOnlySpan<char> targetSymbol)
    {
        if (CSharpControlKeywordsLookup.Contains(targetSymbol) || CSharpModifierKeywordsLookup.Contains(targetSymbol))
            return default;

        int symIdx = FindWholeWordIndex(trimmed, targetSymbol, 0);
        while (symIdx >= 0)
        {
            int afterIdx = symIdx + targetSymbol.Length;
            while (afterIdx < trimmed.Length && char.IsWhiteSpace(trimmed[afterIdx]))
                afterIdx++;

            char nextChar = afterIdx < trimmed.Length ? trimmed[afterIdx] : '\0';
            ReadOnlySpan<char> afterRest = afterIdx < trimmed.Length ? trimmed[afterIdx..] : ReadOnlySpan<char>.Empty;
            var beforeSym = trimmed[..symIdx].TrimEnd();

            // A) C# pattern-matching variable: `is [not] TypeName targetSymbol` or `is { ... } targetSymbol`
            bool validPatternFollower = nextChar is '\0' or ')' or '&' or '|' or ':' or '{' or ';' ||
                afterRest.StartsWith("when ", StringComparison.Ordinal) ||
                afterRest.StartsWith("and ", StringComparison.Ordinal) ||
                afterRest.StartsWith("or ", StringComparison.Ordinal) ||
                afterRest.StartsWith("=>", StringComparison.Ordinal);

            if (validPatternFollower && TryExtractCSharpPatternDeclaredType(beforeSym, out var patternType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out int startCol, out int endCol))
                {
                    var sig = patternType.IsEmpty
                        ? $"var {targetSymbol}"
                        : $"{patternType} {targetSymbol}";
                    return new ScopedVariableMatch(startCol, endCol, sig);
                }
            }

            // B) `out var targetSymbol` / `out TypeName targetSymbol`
            bool validOutFollower = nextChar is ')' or ',' or ';';
            if (validOutFollower && TryExtractCSharpOutVariableType(beforeSym, out var outType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out int startCol, out int endCol))
                    return new ScopedVariableMatch(startCol, endCol, $"out {outType} {targetSymbol}");
            }

            // C) `foreach (TypeName targetSymbol in ...)`
            if (afterRest.StartsWith("in ", StringComparison.Ordinal) &&
                trimmed.Contains("foreach", StringComparison.Ordinal) &&
                TryExtractTrailingTypeBeforeVariable(beforeSym, out var foreachType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out int startCol, out int endCol))
                    return new ScopedVariableMatch(startCol, endCol, $"{foreachType} {targetSymbol}");
            }

            // D) `catch (ExceptionType targetSymbol)`
            if (nextChar == ')' &&
                trimmed.StartsWith("catch", StringComparison.Ordinal) &&
                TryExtractTrailingTypeBeforeVariable(beforeSym, out var catchType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out int startCol, out int endCol))
                    return new ScopedVariableMatch(startCol, endCol, $"{catchType} {targetSymbol}");
            }

            // E) `using (var targetSymbol = ...)` or `using var targetSymbol = ...` or `await using var targetSymbol = ...`
            if (nextChar == '=' &&
                !(afterIdx + 1 < trimmed.Length && trimmed[afterIdx + 1] == '=') &&
                (trimmed.StartsWith("using ", StringComparison.Ordinal) ||
                 trimmed.StartsWith("using(", StringComparison.Ordinal) ||
                 trimmed.StartsWith("await using ", StringComparison.Ordinal)) &&
                TryExtractTrailingTypeBeforeVariable(beforeSym, out _))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out int startCol, out int endCol))
                    return new ScopedVariableMatch(startCol, endCol, ExplicitSignature: null);
            }

            // F) Method / constructor / record parameter: `(TypeName targetSymbol)` or `(..., TypeName targetSymbol = default)`
            bool validParamFollower = nextChar is ')' or ',' or '=';
            if (validParamFollower &&
                !(nextChar == '=' && afterIdx + 1 < trimmed.Length && trimmed[afterIdx + 1] == '=') &&
                TryExtractCSharpParameterType(trimmed, symIdx, out var paramType))
            {
                if (TryFindSymbolColumns(rawLine, targetSymbol, out int startCol, out int endCol))
                    return new ScopedVariableMatch(startCol, endCol, $"(parameter) {paramType} {targetSymbol}");
            }

            symIdx = FindWholeWordIndex(trimmed, targetSymbol, symIdx + targetSymbol.Length);
        }

        return default;
    }

    private static bool TryExtractCSharpPatternDeclaredType(ReadOnlySpan<char> beforeSym, out ReadOnlySpan<char> declaredType)
    {
        declaredType = ReadOnlySpan<char>.Empty;
        if (beforeSym.IsEmpty)
            return false;

        int isIdx = LastWholeWordIndex(beforeSym, "is");
        if (isIdx < 0)
            return false;

        var afterIs = beforeSym[(isIdx + 2)..].Trim();
        if (afterIs.IsEmpty)
            return false;

        if (afterIs.StartsWith("not ", StringComparison.Ordinal))
            afterIs = afterIs[4..].TrimStart();

        if (afterIs.IsEmpty)
            return false;

        // Property pattern with designation: `is { Prop: val } name`
        if (afterIs[0] == '{' && afterIs[^1] == '}')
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

    private static bool TryExtractCSharpOutVariableType(ReadOnlySpan<char> beforeSym, out ReadOnlySpan<char> declaredType)
    {
        declaredType = ReadOnlySpan<char>.Empty;
        if (beforeSym.IsEmpty)
            return false;

        int outIdx = LastWholeWordIndex(beforeSym, "out");
        if (outIdx < 0)
            return false;

        var afterOut = beforeSym[(outIdx + 3)..].Trim();
        if (afterOut.IsEmpty || !IsPlausibleCSharpTypeExpression(afterOut))
            return false;

        declaredType = afterOut;
        return true;
    }

    private static bool TryExtractTrailingTypeBeforeVariable(ReadOnlySpan<char> beforeSym, out ReadOnlySpan<char> declaredType)
    {
        declaredType = ReadOnlySpan<char>.Empty;
        if (beforeSym.IsEmpty)
            return false;

        int boundary = beforeSym.LastIndexOfAny(ParamBoundaryChars);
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

    private static bool TryExtractCSharpParameterType(ReadOnlySpan<char> trimmed, int symIdx, out ReadOnlySpan<char> paramType)
    {
        paramType = ReadOnlySpan<char>.Empty;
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
        int segStart = beforeSym.LastIndexOfAny(ParamBoundaryChars);
        var segment = segStart >= 0 ? beforeSym[(segStart + 1)..].Trim() : beforeSym.Trim();
        if (segment.IsEmpty)
            return false;

        // If the segment had no leading '(' or ',', only allow multi-line parameter continuation lines
        // where the line starts with a type/modifier and ends with ',' or ')' (not arbitrary assignments).
        if (segStart < 0 && !trimmed.EndsWith(',') && !trimmed.EndsWith(')') && !trimmed.EndsWith('{'))
            return false;

        // Strip leading attributes like `[NotNull]` and parameter modifiers (`this`, `params`, `in`, `ref`, `out`, `scoped`).
        while (!segment.IsEmpty && segment[0] == '[')
        {
            int closeAttr = segment.IndexOf(']');
            if (closeAttr < 0)
                return false;
            segment = segment[(closeAttr + 1)..].TrimStart();
        }

        stripModifiers: while (true)
        {
            for (int i = 0; i < CSharpParamModifiers.Length; i++)
            {
                if (segment.StartsWith(CSharpParamModifiers[i], StringComparison.Ordinal))
                {
                    segment = segment[CSharpParamModifiers[i].Length..].TrimStart();
                    continue stripModifiers;
                }
            }
            break;
        }

        if (!IsPlausibleCSharpTypeExpression(segment))
            return false;

        paramType = segment;
        return true;
    }

    private static bool IsPlausibleCSharpTypeExpression(ReadOnlySpan<char> expr)
    {
        if (expr.IsWhiteSpace() || expr.Length > 120)
            return false;

        if (expr.SequenceEqual("var"))
            return true;

        if (CSharpControlKeywordsLookup.Contains(expr) || CSharpModifierKeywordsLookup.Contains(expr))
            return false;

        // Allow qualified/generic/nullable/array/tuple type names, disallow operators/quotes/semicolons.
        if (expr.ContainsAny(DisallowedTypeExprChars))
            return false;

        char first = expr[0];
        if (!(char.IsAsciiLetter(first) || first is '_' or '(' or '@' || (!char.IsAscii(first) && char.IsLetter(first))))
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

    private static int LastWholeWordIndex(ReadOnlySpan<char> text, ReadOnlySpan<char> word)
    {
        int searchEnd = text.Length;
        while (searchEnd >= word.Length)
        {
            int idx = text[..searchEnd].LastIndexOf(word, StringComparison.Ordinal);
            if (idx < 0)
                return -1;

            bool leftOk = idx == 0 || !IsIdentifierPart(text[idx - 1]);
            int after = idx + word.Length;
            bool rightOk = after >= text.Length || !IsIdentifierPart(text[after]);
            if (leftOk && rightOk)
                return idx;

            searchEnd = idx + word.Length - 1;
        }
        return -1;
    }

    private static DeclarationMatchOutcome MatchCSharpMemberOrLocal(
        ReadOnlySpan<char> rawLine,
        ReadOnlySpan<char> trimmed,
        ReadOnlySpan<char> targetSymbol)
    {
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
                if (!prefix.IsEmpty && !prefix.EndsWith('.') && !prefix.EndsWith('(') && !prefix.EndsWith(','))
                {
                    if (InspectPrefixHeaderWords(prefix, out var firstWord, out bool hasMemberModifier))
                    {
                        bool isVarLocal = firstWord.SequenceEqual("var");
                        if (hasMemberModifier || ((isVarLocal || !CSharpControlKeywordsLookup.Contains(firstWord)) && !prefix.Contains('=')))
                        {
                            // Reject assignment statements like "x = 1;" where prefix is empty or control keyword
                            bool isPropertyOrMember = hasMemberModifier || trimmed[afterIdx] == '{' ||
                                                      (afterIdx + 1 < trimmed.Length && trimmed[afterIdx] == '=' && trimmed[afterIdx + 1] == '>');
                            if (TryFindSymbolColumns(rawLine, targetSymbol, out int startCol, out int endCol))
                            {
                                return isPropertyOrMember
                                    ? new MemberDeclarationMatch(startCol, endCol)
                                    : new ScopedVariableMatch(startCol, endCol, ExplicitSignature: null);
                            }
                        }
                    }
                }
            }

            symIdx = FindWholeWordIndex(trimmed, targetSymbol, symIdx + targetSymbol.Length);
        }

        return default;
    }

    private static DeclarationMatchOutcome MatchTypeScriptDeclaration(
        ReadOnlySpan<char> rawLine,
        ReadOnlySpan<char> trimmed,
        ReadOnlySpan<char> targetSymbol,
        bool typesOnly)
    {
        if (trimmed.StartsWith("import ", StringComparison.Ordinal) || trimmed.StartsWith("return ", StringComparison.Ordinal))
            return default;

        Span<Range> tokenBuffer = stackalloc Range[64];
        var tokens = TokenizeHeaderWordRanges(trimmed, tokenBuffer, out var rentedTokens);
        try
        {
            if (tokens.Length < 2)
                return default;

            int i = 0;
            while (i < tokens.Length && TypeScriptModifierKeywordsLookup.Contains(trimmed[tokens[i]]))
                i++;

            if (i + 1 < tokens.Length)
            {
                var kw = trimmed[tokens[i]];
                var candidate = StripGenericSuffixSpan(trimmed[tokens[i + 1]]);
                if (kw.SequenceEqual("class") || kw.SequenceEqual("interface") || kw.SequenceEqual("type") ||
                    kw.SequenceEqual("enum") || kw.SequenceEqual("namespace"))
                {
                    if (candidate.SequenceEqual(targetSymbol) &&
                        TryFindSymbolColumnsAfterKeyword(rawLine, kw, targetSymbol, out int sc, out int ec))
                    {
                        return new TypeDeclarationMatch(sc, ec);
                    }
                    return default;
                }

                if (typesOnly)
                    return default;

                if (kw.SequenceEqual("function") || kw.SequenceEqual("const") || kw.SequenceEqual("let") || kw.SequenceEqual("var"))
                {
                    if (candidate.SequenceEqual(targetSymbol) &&
                        TryFindSymbolColumnsAfterKeyword(rawLine, kw, targetSymbol, out int sc, out int ec))
                    {
                        bool isMember = kw.SequenceEqual("function") || trimmed.Contains("=>", StringComparison.Ordinal);
                        return isMember
                            ? new MemberDeclarationMatch(sc, ec)
                            : new ScopedVariableMatch(sc, ec, ExplicitSignature: null);
                    }
                    return default;
                }
            }

            if (typesOnly)
                return default;

            // Class method / property: `foo(...) {` or `public async foo(...): Promise<...>`
            if (i < tokens.Length &&
                StripGenericSuffixSpan(trimmed[tokens[i]]).SequenceEqual(targetSymbol) &&
                !TypeScriptControlKeywordsLookup.Contains(targetSymbol))
            {
                int symPos = FindWholeWordIndex(trimmed, targetSymbol, 0);
                if (symPos >= 0)
                {
                    int after = symPos + targetSymbol.Length;
                    while (after < trimmed.Length && (char.IsWhiteSpace(trimmed[after]) || trimmed[after] == '?'))
                        after++;
                    if (after < trimmed.Length && trimmed[after] is '(' or '<' or ':')
                    {
                        if (TryFindSymbolColumns(rawLine, targetSymbol, out int sc, out int ec))
                            return new MemberDeclarationMatch(sc, ec);
                    }
                }
            }

            return default;
        }
        finally
        {
            if (rentedTokens is not null)
                ArrayPool<Range>.Shared.Return(rentedTokens);
        }
    }

    private static DeclarationMatchOutcome MatchCppDeclaration(
        ReadOnlySpan<char> rawLine,
        ReadOnlySpan<char> trimmed,
        ReadOnlySpan<char> targetSymbol,
        bool typesOnly)
    {
        if (trimmed.StartsWith("#include", StringComparison.Ordinal) || trimmed.StartsWith("return ", StringComparison.Ordinal))
            return default;

        Span<Range> tokenBuffer = stackalloc Range[64];
        var tokens = TokenizeHeaderWordRanges(trimmed, tokenBuffer, out var rentedTokens);
        try
        {
            if (tokens.Length < 2)
                return default;

            // class / struct / union / enum / using alias
            for (int t = 0; t < tokens.Length - 1; t++)
            {
                var tok = trimmed[tokens[t]];
                if (tok.SequenceEqual("class") || tok.SequenceEqual("struct") || tok.SequenceEqual("union") || tok.SequenceEqual("enum"))
                {
                    int nameIdx = t + 1;
                    if (tok.SequenceEqual("enum") && nameIdx < tokens.Length - 1)
                    {
                        var nextTok = trimmed[tokens[nameIdx]];
                        if (nextTok.SequenceEqual("class") || nextTok.SequenceEqual("struct"))
                            nameIdx++;
                    }
                    if (nameIdx < tokens.Length &&
                        trimmed[tokens[nameIdx]].SequenceEqual(targetSymbol) &&
                        TryFindSymbolColumnsAfterKeyword(rawLine, tok, targetSymbol, out int sc, out int ec))
                    {
                        return new TypeDeclarationMatch(sc, ec);
                    }
                }
                if (tok.SequenceEqual("using") && t + 1 < tokens.Length &&
                    trimmed[tokens[t + 1]].SequenceEqual(targetSymbol) &&
                    trimmed.Contains('='))
                {
                    if (TryFindSymbolColumnsAfterKeyword(rawLine, "using", targetSymbol, out int sc, out int ec))
                        return new TypeDeclarationMatch(sc, ec);
                }
            }

            if (typesOnly)
                return default;

            if (trimmed.StartsWith("#define ", StringComparison.Ordinal) && tokens.Length >= 2 &&
                trimmed[tokens[1]].SequenceEqual(targetSymbol) &&
                TryFindSymbolColumns(rawLine, targetSymbol, out int defSc, out int defEc))
            {
                return new MemberDeclarationMatch(defSc, defEc);
            }

            int openParen = FindMethodNameParen(trimmed, targetSymbol);
            if (openParen > 0 && !CppControlKeywordsLookup.Contains(trimmed[tokens[0]]))
            {
                var before = trimmed[..openParen].TrimEnd();
                if (!before.EndsWith('.') && !before.EndsWith("->", StringComparison.Ordinal) &&
                    TryFindSymbolColumns(rawLine, targetSymbol, out int fnSc, out int fnEc))
                {
                    return new MemberDeclarationMatch(fnSc, fnEc);
                }
            }

            return default;
        }
        finally
        {
            if (rentedTokens is not null)
                ArrayPool<Range>.Shared.Return(rentedTokens);
        }
    }

    private static void ExtractPythonDeclarationsFromText(
        Uri fileUri,
        ReadOnlySpan<char> fullText,
        string targetSymbol,
        ReadOnlySpan<char> targetSpan,
        bool typesOnly,
        bool isCurrentFile,
        ref List<DiscoveredDeclaration>? results)
    {
        string? fileName = null;
        int lineStart = 0;
        int lineNum = 0;

        while (lineStart <= fullText.Length)
        {
            lineNum++;
            var remaining = fullText[lineStart..];
            int nlIdx = remaining.IndexOfAny(NewLineChars);
            ReadOnlySpan<char> rawLine;
            int nextLineStart;

            if (nlIdx < 0)
            {
                rawLine = remaining;
                nextLineStart = fullText.Length + 1;
            }
            else
            {
                rawLine = remaining[..nlIdx];
                nextLineStart = lineStart + nlIdx + 1;
                if (remaining[nlIdx] == '\r' && nextLineStart < fullText.Length && fullText[nextLineStart] == '\n')
                    nextLineStart++;
            }

            var trimmed = rawLine.TrimStart();
            if (trimmed.IsEmpty || trimmed[0] == '#' || !trimmed.Contains(targetSpan, StringComparison.Ordinal))
            {
                lineStart = nextLineStart;
                continue;
            }

            if (trimmed.StartsWith("class ", StringComparison.Ordinal))
            {
                var rest = trimmed["class ".Length..].TrimStart();
                if (TryExtractLeadingIdentifierSpan(rest, out var clsName) &&
                    clsName.SequenceEqual(targetSpan) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, "class", targetSpan, out int sc, out int ec))
                {
                    fileName ??= GetDisplayFileName(fileUri);
                    var doc = ExtractPythonDocCommentFromText(fullText, lineStart);
                    results ??= [with(capacity: 4)];
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, CleanSignatureLine(rawLine), doc, SymbolDeclCategory.Type, lineNum, sc, ec, rawLine.Length + 1, isCurrentFile));
                }
                lineStart = nextLineStart;
                continue;
            }

            if (typesOnly)
            {
                lineStart = nextLineStart;
                continue;
            }

            ReadOnlySpan<char> defRest = default;
            bool isDef = false;
            if (trimmed.StartsWith("async def ", StringComparison.Ordinal))
            {
                defRest = trimmed["async def ".Length..].TrimStart();
                isDef = true;
            }
            else if (trimmed.StartsWith("def ", StringComparison.Ordinal))
            {
                defRest = trimmed["def ".Length..].TrimStart();
                isDef = true;
            }

            if (isDef)
            {
                if (TryExtractLeadingIdentifierSpan(defRest, out var fnName) &&
                    fnName.SequenceEqual(targetSpan) &&
                    TryFindSymbolColumnsAfterKeyword(rawLine, "def", targetSpan, out int sc, out int ec))
                {
                    fileName ??= GetDisplayFileName(fileUri);
                    var doc = ExtractPythonDocCommentFromText(fullText, lineStart);
                    results ??= [with(capacity: 4)];
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, CleanSignatureLine(rawLine), doc, SymbolDeclCategory.Member, lineNum, sc, ec, rawLine.Length + 1, isCurrentFile));
                }
                lineStart = nextLineStart;
                continue;
            }

            // Module / class attribute binding: `SYMBOL = ...` or `symbol: Type = ...`
            if (TryExtractLeadingIdentifierSpan(trimmed, out var assignName) && assignName.SequenceEqual(targetSpan))
            {
                int after = assignName.Length;
                while (after < trimmed.Length && char.IsWhiteSpace(trimmed[after]))
                    after++;
                bool isBinding = (after < trimmed.Length && trimmed[after] == ':') ||
                                 (after < trimmed.Length && trimmed[after] == '=' && (after + 1 >= trimmed.Length || trimmed[after + 1] != '='));
                if (isBinding && TryFindSymbolColumns(rawLine, targetSpan, out int sc, out int ec))
                {
                    fileName ??= GetDisplayFileName(fileUri);
                    var doc = ExtractPythonHeaderCommentsAboveFromText(fullText, lineStart);
                    results ??= [with(capacity: 4)];
                    results.Add(new DiscoveredDeclaration(fileUri, fileName, targetSymbol, CleanSignatureLine(rawLine), doc, SymbolDeclCategory.VariableOrParam, lineNum, sc, ec, rawLine.Length + 1, isCurrentFile));
                }
            }

            lineStart = nextLineStart;
        }
    }

    // =========================================================================
    // Documentation Comment Extraction (XML Docs, JSDoc, Python Docstrings)
    // =========================================================================

    private static bool TryGetPreviousLine(
        ReadOnlySpan<char> text,
        int currentLineStart,
        out int prevLineStart,
        out ReadOnlySpan<char> prevLine)
    {
        if (currentLineStart <= 0)
        {
            prevLineStart = 0;
            prevLine = default;
            return false;
        }

        int prevEnd = currentLineStart - 1;
        if (text[prevEnd] == '\n' && prevEnd > 0 && text[prevEnd - 1] == '\r')
            prevEnd--;

        int prevNewLine = prevEnd > 0 ? text[..prevEnd].LastIndexOfAny(NewLineChars) : -1;
        prevLineStart = prevNewLine + 1;
        prevLine = text.Slice(prevLineStart, prevEnd - prevLineStart);
        return true;
    }

    private static bool TryGetNextLine(
        ReadOnlySpan<char> text,
        int currentLineStart,
        out int nextLineStart,
        out ReadOnlySpan<char> nextLine)
    {
        if (currentLineStart >= text.Length)
        {
            nextLineStart = text.Length;
            nextLine = default;
            return false;
        }

        var rest = text[currentLineStart..];
        int nl = rest.IndexOfAny(NewLineChars);
        if (nl < 0)
        {
            nextLineStart = text.Length;
            nextLine = default;
            return false;
        }

        int afterNl = currentLineStart + nl + 1;
        if (text[currentLineStart + nl] == '\r' && afterNl < text.Length && text[afterNl] == '\n')
            afterNl++;

        nextLineStart = afterNl;
        var nextRest = text[nextLineStart..];
        int nextNl = nextRest.IndexOfAny(NewLineChars);
        nextLine = nextNl < 0 ? nextRest : nextRest[..nextNl];
        return true;
    }

    private static string? ExtractCSharpDocCommentFromText(ReadOnlySpan<char> fullText, int declLineStart)
    {
        int lineStart = declLineStart;
        ReadOnlySpan<char> line = default;
        bool hasLine = false;

        // Skip C# attributes ([Fact], [Obsolete(...)], etc.) between XML doc comment and declaration.
        while (TryGetPreviousLine(fullText, lineStart, out int prevStart, out var prevLine))
        {
            var t = prevLine.Trim();
            if (t.IsEmpty)
                return null;
            if (t[0] == '[' && t[^1] == ']')
            {
                lineStart = prevStart;
                continue;
            }
            lineStart = prevStart;
            line = prevLine;
            hasLine = true;
            break;
        }

        if (!hasLine)
            return null;

        List<string>? rawDocLines = null;
        while (true)
        {
            var t = line.TrimStart();
            if (t.StartsWith("///", StringComparison.Ordinal))
            {
                var body = t.Length > 3 && t[3] == ' ' ? t[4..] : t[3..];
                rawDocLines ??= [with(capacity: 4)];
                rawDocLines.Add(body.ToString());
                if (!TryGetPreviousLine(fullText, lineStart, out lineStart, out line))
                    break;
            }
            else
            {
                break;
            }
        }

        if (rawDocLines is null || rawDocLines.Count == 0)
            return ExtractCStyleDocCommentFromText(fullText, declLineStart);

        rawDocLines.Reverse();
        return FormatXmlDocToMarkdown(string.Join("\n", rawDocLines));
    }

    internal static string? FormatXmlDocToMarkdown(string rawXmlDoc)
    {
        if (string.IsNullOrWhiteSpace(rawXmlDoc))
            return null;

        var normalized = ReplaceInlineXmlDocTags(rawXmlDoc);
        List<string> sections = [with(capacity: 4)];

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
                    var tag = text.AsSpan(i + 1, close - (i + 1)).Trim();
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
                        var attrVal = ExtractXmlAttribute(tag, "cref");
                        if (attrVal.IsWhiteSpace())
                            attrVal = ExtractXmlAttribute(tag, "name");
                        if (attrVal.IsWhiteSpace())
                            attrVal = ExtractXmlAttribute(tag, "langword");
                        if (!attrVal.IsWhiteSpace())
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
        List<string> list = [with(capacity: 4)];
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

            var openTag = text.AsSpan(start + 1, openEnd - (start + 1));
            var name = ExtractXmlAttribute(openTag, "name");
            var body = CollapseXmlWhitespace(StripAllXmlTags(text[(openEnd + 1)..close]));
            if (!name.IsWhiteSpace() && !string.IsNullOrWhiteSpace(body))
                list.Add($"- `{name}`: {body}");

            cursor = close + closeToken.Length;
        }
        return list;
    }

    private static ReadOnlySpan<char> ExtractXmlAttribute(ReadOnlySpan<char> tagContent, ReadOnlySpan<char> attrName)
    {
        int idx = 0;
        while (idx < tagContent.Length)
        {
            int found = tagContent[idx..].IndexOf(attrName, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return ReadOnlySpan<char>.Empty;
            int afterName = idx + found + attrName.Length;
            if (afterName < tagContent.Length && tagContent[afterName] == '=')
            {
                int valStart = afterName + 1;
                if (valStart >= tagContent.Length) return ReadOnlySpan<char>.Empty;
                char quote = tagContent[valStart];
                if (quote is not ('"' or '\'')) return ReadOnlySpan<char>.Empty;
                int relEnd = tagContent[(valStart + 1)..].IndexOf(quote);
                return relEnd >= 0 ? tagContent.Slice(valStart + 1, relEnd) : ReadOnlySpan<char>.Empty;
            }
            idx = afterName;
        }
        return ReadOnlySpan<char>.Empty;
    }

    private static string StripAllXmlTags(string text)
    {
        if (!text.Contains('<'))
            return text;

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
        var span = text.AsSpan();
        var sb = new StringBuilder(text.Length);
        int pos = 0;
        while (pos <= span.Length)
        {
            var rem = span[pos..];
            int nl = rem.IndexOfAny(NewLineChars);
            ReadOnlySpan<char> line;
            int nextPos;
            if (nl < 0)
            {
                line = rem;
                nextPos = span.Length + 1;
            }
            else
            {
                line = rem[..nl];
                nextPos = pos + nl + 1;
                if (rem[nl] == '\r' && nextPos < span.Length && span[nextPos] == '\n')
                    nextPos++;
            }

            var t = line.Trim();
            if (!t.IsEmpty)
            {
                if (sb.Length > 0)
                    sb.Append(' ');
                sb.Append(t);
            }
            pos = nextPos;
        }
        return sb.ToString();
    }

    private static string UnescapeXmlEntities(string text)
    {
        if (!text.Contains('&'))
            return text;
        return text.Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal);
    }

    private static string? ExtractCStyleDocCommentFromText(ReadOnlySpan<char> fullText, int declLineStart)
    {
        if (!TryGetPreviousLine(fullText, declLineStart, out int lineStart, out var prevLine))
            return null;

        var prevTrim = prevLine.Trim();
        if (prevTrim.IsEmpty)
            return null;

        // 1. JSDoc / Doxygen block comment ending with */
        if (prevTrim.EndsWith("*/", StringComparison.Ordinal))
        {
            List<(int Start, int Length)> reversedSpans = [with(capacity: 8)];
            int curStart = lineStart;
            var curLine = prevLine;
            bool foundStart = false;

            while (true)
            {
                reversedSpans.Add((curStart, curLine.Length));
                if (curLine.Contains("/*", StringComparison.Ordinal))
                {
                    foundStart = true;
                    break;
                }
                if (!TryGetPreviousLine(fullText, curStart, out curStart, out curLine))
                    break;
            }

            if (foundStart)
            {
                List<string> docLines = [with(capacity: reversedSpans.Count)];
                for (int i = reversedSpans.Count - 1; i >= 0; i--)
                {
                    var (s, len) = reversedSpans[i];
                    var line = fullText.Slice(s, len).Trim();
                    if (line.StartsWith("/**", StringComparison.Ordinal))
                        line = line[3..];
                    else if (line.StartsWith("/*", StringComparison.Ordinal))
                        line = line[2..];
                    if (line.EndsWith("*/", StringComparison.Ordinal))
                        line = line[..^2];
                    line = line.Trim();
                    if (!line.IsEmpty && line[0] == '*')
                        line = line[1..].Trim();

                    if (line.StartsWith("@param ", StringComparison.Ordinal))
                    {
                        var rest = line["@param ".Length..].Trim();
                        int sp = rest.IndexOf(' ');
                        docLines.Add(sp > 0 ? $"- `{rest[..sp]}`: {rest[(sp + 1)..].Trim()}" : $"- `{rest}`");
                    }
                    else if (line.StartsWith("@returns ", StringComparison.Ordinal) || line.StartsWith("@return ", StringComparison.Ordinal))
                    {
                        int sp = line.IndexOf(' ');
                        docLines.Add($"**Returns:** {line[(sp + 1)..].Trim()}");
                    }
                    else if (!line.IsEmpty)
                    {
                        docLines.Add(line.ToString());
                    }
                }

                if (docLines.Count > 0)
                    return string.Join("\n", docLines);
            }
        }

        // 2. Contiguous // comments
        List<string>? slashLines = null;
        int slashStart = lineStart;
        var slashLine = prevLine;
        while (true)
        {
            var t = slashLine.TrimStart();
            if (t.StartsWith("//", StringComparison.Ordinal) && !t.StartsWith("///", StringComparison.Ordinal))
            {
                var body = t[2..].Trim();
                if (!body.IsEmpty)
                {
                    slashLines ??= [with(capacity: 4)];
                    slashLines.Add(body.ToString());
                }
                if (!TryGetPreviousLine(fullText, slashStart, out slashStart, out slashLine))
                    break;
            }
            else
            {
                break;
            }
        }

        if (slashLines is { Count: > 0 })
        {
            slashLines.Reverse();
            return string.Join("\n", slashLines);
        }

        return null;
    }

    private static string? ExtractPythonDocCommentFromText(ReadOnlySpan<char> fullText, int declLineStart)
    {
        // 1. Check triple-quoted docstring on the lines immediately following the def/class header.
        int cursorStart = declLineStart;
        docstringSearch: for (int step = 0; step < 3; step++)
        {
            if (!TryGetNextLine(fullText, cursorStart, out cursorStart, out var nextLine))
                break;

            var t = nextLine.Trim();
            if (t.IsEmpty)
                continue;

            ReadOnlySpan<char> quote = t.StartsWith("\"\"\"", StringComparison.Ordinal) ? "\"\"\""
                : t.StartsWith("'''", StringComparison.Ordinal) ? "'''"
                : t.StartsWith("r\"\"\"", StringComparison.OrdinalIgnoreCase) ? "\"\"\""
                : t.StartsWith("r'''", StringComparison.OrdinalIgnoreCase) ? "'''"
                : default;

            if (quote.IsEmpty)
                break;

            int qStart = t.IndexOf(quote, StringComparison.Ordinal);
            var afterOpen = t[(qStart + 3)..];
            int sameLineClose = afterOpen.IndexOf(quote, StringComparison.Ordinal);
            if (sameLineClose >= 0)
            {
                var single = afterOpen[..sameLineClose].Trim();
                return single.IsEmpty ? null : single.ToString();
            }

            List<string> docLines = [with(capacity: 8)];
            if (!afterOpen.IsWhiteSpace())
                docLines.Add(afterOpen.Trim().ToString());

            int docStart = cursorStart;
            for (int j = 0; j < 39; j++)
            {
                if (!TryGetNextLine(fullText, docStart, out docStart, out var dl))
                    break docstringSearch;

                int closeIdx = dl.IndexOf(quote, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    var tail = dl[..closeIdx].Trim();
                    if (!tail.IsEmpty)
                        docLines.Add(tail.ToString());
                    break;
                }
                docLines.Add(dl.Trim().ToString());
            }

            var joined = string.Join("\n", docLines).Trim();
            return joined.Length > 0 ? joined : null;
        }

        // 2. Fallback to contiguous # comments directly above.
        return ExtractPythonHeaderCommentsAboveFromText(fullText, declLineStart);
    }

    private static string? ExtractPythonHeaderCommentsAboveFromText(ReadOnlySpan<char> fullText, int declLineStart)
    {
        int lineStart = declLineStart;
        ReadOnlySpan<char> line = default;
        bool hasLine = false;

        while (TryGetPreviousLine(fullText, lineStart, out int prevStart, out var prevLine))
        {
            if (prevLine.TrimStart().StartsWith('@'))
            {
                lineStart = prevStart;
                continue;
            }
            lineStart = prevStart;
            line = prevLine;
            hasLine = true;
            break;
        }

        if (!hasLine)
            return null;

        List<string>? comments = null;
        while (true)
        {
            var t = line.TrimStart();
            if (!t.IsEmpty && t[0] == '#')
            {
                var body = t[1..].Trim();
                if (!body.IsEmpty)
                {
                    comments ??= [with(capacity: 4)];
                    comments.Add(body.ToString());
                }
                if (!TryGetPreviousLine(fullText, lineStart, out lineStart, out line))
                    break;
            }
            else
            {
                break;
            }
        }

        if (comments is null || comments.Count == 0)
            return null;

        comments.Reverse();
        return string.Join("\n", comments);
    }

    // =========================================================================
    // Type Definition Inference (e.g. `IGalleryAssemblyLoader loader` -> `IGalleryAssemblyLoader`)
    // =========================================================================

    private static List<string> InferDeclaredTypeNames(string symbolName, int cursorLine, string[] lines, string lang)
    {
        List<string> results = [with(capacity: 4)];
        void AddUniqueType(ReadOnlySpan<char> candidate)
        {
            if (!IsValidTypeIdentifier(candidate, lang))
                return;
            for (int i = 0; i < results.Count; i++)
            {
                if (results[i].AsSpan().SequenceEqual(candidate))
                    return;
            }
            results.Add(candidate.ToString());
        }

        void AddTypeName(ReadOnlySpan<char> candidate)
        {
            if (candidate.IsWhiteSpace())
                return;

            var cleaned = candidate.Trim().TrimEnd(['?', '*', '&', '[', ']']);
            if (cleaned.IsEmpty)
                return;

            // Handle generic types like IReadOnlyList<OrderItem> or Task<MyResult>
            int lt = cleaned.IndexOf('<');
            if (lt > 0)
            {
                var outer = cleaned[..lt].Trim();
                int lastDot = outer.LastIndexOf('.');
                if (lastDot >= 0 && lastDot + 1 < outer.Length)
                    outer = outer[(lastDot + 1)..];
                AddUniqueType(outer);

                int gt = cleaned.LastIndexOf('>');
                if (gt > lt + 1)
                {
                    var argSlice = cleaned[(lt + 1)..gt];
                    int start = 0;
                    for (int i = 0; i <= argSlice.Length; i++)
                    {
                        if (i == argSlice.Length || argSlice[i] == ',')
                        {
                            var part = argSlice[start..i].Trim();
                            if (!part.IsEmpty)
                                AddTypeName(part);
                            start = i + 1;
                        }
                    }
                }
                return;
            }

            int dot = cleaned.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < cleaned.Length)
                cleaned = cleaned[(dot + 1)..];
            int colons = cleaned.LastIndexOf("::", StringComparison.Ordinal);
            if (colons >= 0 && colons + 2 < cleaned.Length)
                cleaned = cleaned[(colons + 2)..];

            AddUniqueType(cleaned);
        }

        void ScanLine(string line, ReadOnlySpan<char> symbolSpan)
        {
            var lineSpan = line.AsSpan();
            if (!lineSpan.Contains(symbolSpan, StringComparison.Ordinal))
                return;

            int symIdx = FindWholeWordIndex(lineSpan, symbolSpan, 0);
            while (symIdx >= 0)
            {
                if (lang is "typescript" or "javascript" or "python")
                {
                    // `loader: IGalleryAssemblyLoader`
                    int after = symIdx + symbolSpan.Length;
                    while (after < lineSpan.Length && (char.IsWhiteSpace(lineSpan[after]) || lineSpan[after] == '?'))
                        after++;
                    if (after < lineSpan.Length && lineSpan[after] == ':')
                    {
                        var typeText = ReadTypeExpressionForward(lineSpan, after + 1);
                        AddTypeName(typeText);
                    }

                    // `loader = new GalleryAssemblyLoader(...)` or `loader = GalleryAssemblyLoader(...)`
                    var assignedType = TryExtractConstructorTypeAfterEquals(lineSpan, symIdx + symbolSpan.Length, lang == "python");
                    AddTypeName(assignedType);
                }
                else
                {
                    // C# / C++: `<Type> <symbolName>` (parameter, field, property, local, foreach)
                    var typeBefore = ReadTypeExpressionBackward(lineSpan, symIdx);
                    if (!typeBefore.IsWhiteSpace() &&
                        !typeBefore.SequenceEqual("var") &&
                        !typeBefore.SequenceEqual("auto"))
                    {
                        AddTypeName(typeBefore);
                    }

                    // `var loader = new GalleryAssemblyLoader(...)`
                    var newType = TryExtractConstructorTypeAfterEquals(lineSpan, symIdx + symbolSpan.Length, allowWithoutNew: false);
                    AddTypeName(newType);
                }

                symIdx = FindWholeWordIndex(lineSpan, symbolSpan, symIdx + symbolSpan.Length);
            }
        }

        // Scan cursor line first, then nearby lines upward, then the remainder downward (no List<int> allocation).
        if (lines.Length > 0)
        {
            var symbolSpan = symbolName.AsSpan();
            int startIdx = Math.Clamp(cursorLine - 1, 0, lines.Length - 1);
            ScanLine(lines[startIdx], symbolSpan);
            for (int i = startIdx - 1; i >= 0; i--)
                ScanLine(lines[i], symbolSpan);
            for (int i = startIdx + 1; i < lines.Length; i++)
                ScanLine(lines[i], symbolSpan);
        }

        return results;
    }

    private static ReadOnlySpan<char> ReadTypeExpressionBackward(ReadOnlySpan<char> line, int symbolStartIndex)
    {
        int end = symbolStartIndex - 1;
        while (end >= 0 && char.IsWhiteSpace(line[end]))
            end--;
        if (end < 0)
            return ReadOnlySpan<char>.Empty;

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

            if (IsIdentifierPart(c) || c is '.' or '?' or '*' or '&' or ':')
            {
                start--;
                continue;
            }

            break;
        }

        var expr = line[(start + 1)..(end + 1)].Trim();
        if (expr.IsEmpty || expr[0] == ':')
            return ReadOnlySpan<char>.Empty;

        // Reject keywords that precede an identifier without being a type (e.g. `return foo`, `new Foo`, `class Foo`, `interface IBar`)
        if (CSharpControlKeywordsLookup.Contains(expr) ||
            CSharpModifierKeywordsLookup.Contains(expr) ||
            CppControlKeywordsLookup.Contains(expr))
        {
            return ReadOnlySpan<char>.Empty;
        }

        return expr;
    }

    private static ReadOnlySpan<char> ReadTypeExpressionForward(ReadOnlySpan<char> line, int startIndex)
    {
        int start = startIndex;
        while (start < line.Length && char.IsWhiteSpace(line[start]))
            start++;
        if (start >= line.Length)
            return ReadOnlySpan<char>.Empty;

        int angleDepth = 0;
        int end = start;
        while (end < line.Length)
        {
            char c = line[end];
            if (c == '<') { angleDepth++; end++; continue; }
            if (c == '>') { angleDepth = Math.Max(0, angleDepth - 1); end++; continue; }
            if (angleDepth > 0) { end++; continue; }
            if (IsIdentifierPart(c) || c is '.' or '[' or ']' or '?')
            {
                end++;
                continue;
            }
            break;
        }

        return end > start ? line[start..end].Trim() : ReadOnlySpan<char>.Empty;
    }

    private static ReadOnlySpan<char> TryExtractConstructorTypeAfterEquals(
        ReadOnlySpan<char> line,
        int afterSymbolIndex,
        bool allowWithoutNew)
    {
        int i = afterSymbolIndex;
        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;
        if (i >= line.Length || line[i] != '=' || (i + 1 < line.Length && line[i + 1] is '=' or '>'))
            return ReadOnlySpan<char>.Empty;

        i++;
        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;

        if (line[i..].StartsWith("new ", StringComparison.Ordinal))
            return ReadTypeExpressionForward(line, i + 4);

        if (allowWithoutNew && i < line.Length && char.IsUpper(line[i]))
        {
            var candidate = ReadTypeExpressionForward(line, i);
            if (!candidate.IsWhiteSpace())
                return candidate;
        }

        return ReadOnlySpan<char>.Empty;
    }

    private static bool IsValidTypeIdentifier(ReadOnlySpan<char> candidate, string lang)
    {
        if (candidate.IsWhiteSpace() || !IsIdentifierStart(candidate[0]))
            return false;

        for (int i = 1; i < candidate.Length; i++)
        {
            if (!IsIdentifierPart(candidate[i]))
                return false;
        }

        return !IsControlKeyword(candidate, lang) && !CSharpModifierKeywordsLookup.Contains(candidate);
    }

    // =========================================================================
    // Implementation Discovery (`class Foo : IBar`, `implements IBar`, `class Foo(IBar):`)
    // =========================================================================

    private static List<(int LineNumber, int StartColumn, int EndColumn, int LineEndColumn)> FindImplementersInLines(
        string[] lines,
        string baseOrInterfaceName,
        string lang)
    {
        List<(int, int, int, int)> matches = [with(capacity: 8)];
        bool inBlockComment = false;
        var baseSpan = baseOrInterfaceName.AsSpan();
        Span<char> commentScratch = stackalloc char[512];
        Span<Range> tokenBuffer = stackalloc Range[64];

        lineLoop: for (int i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i].AsSpan();
            char[]? rentedScratch = null;
            Range[]? rentedTokens = null;
            try
            {
                ReadOnlySpan<char> codeSpan = lang == "python"
                    ? StripPythonLineCommentSpan(rawLine)
                    : StripBlockAndLineCommentsSpan(rawLine, ref inBlockComment, commentScratch, out rentedScratch);

                var trimmed = codeSpan.Trim();
                if (trimmed.IsEmpty)
                    continue;

                if (lang == "csharp")
                {
                    var tokens = TokenizeHeaderWordRanges(trimmed, tokenBuffer, out rentedTokens);
                    int kwIdx = -1;
                    for (int t = 0; t < tokens.Length - 1; t++)
                    {
                        var word = trimmed[tokens[t]];
                        if (word.SequenceEqual("class") || word.SequenceEqual("struct") || word.SequenceEqual("record"))
                        {
                            if (t > 0 && trimmed[tokens[t - 1]].SequenceEqual(":"))
                                continue;
                            kwIdx = t;
                            break;
                        }
                    }
                    if (kwIdx < 0)
                        continue lineLoop;

                    var kw = trimmed[tokens[kwIdx]];
                    int nameIdx = kwIdx + 1;
                    if (kw.SequenceEqual("record") && nameIdx < tokens.Length - 1)
                    {
                        var nextWord = trimmed[tokens[nameIdx]];
                        if (nextWord.SequenceEqual("class") || nextWord.SequenceEqual("struct"))
                            nameIdx++;
                    }
                    if (nameIdx >= tokens.Length)
                        continue lineLoop;

                    var typeName = StripGenericSuffixSpan(trimmed[tokens[nameIdx]]);
                    if (typeName.SequenceEqual(baseSpan))
                        continue lineLoop;

                    // Gather the type header across up to 4 lines until `{` or `;` to handle multi-line base lists.
                    var header = GatherHeaderText(lines, i, 4, stopAtBraceOrSemi: true);
                    if (CSharpBaseListContains(header.AsSpan(), baseSpan) &&
                        TryFindSymbolColumnsAfterKeyword(rawLine, kw, typeName, out int sc, out int ec))
                    {
                        matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                    }
                }
                else if (lang is "typescript" or "javascript")
                {
                    var tokens = TokenizeHeaderWordRanges(trimmed, tokenBuffer, out rentedTokens);
                    int clsIdx = -1;
                    for (int t = 0; t < tokens.Length - 1; t++)
                    {
                        if (trimmed[tokens[t]].SequenceEqual("class"))
                        {
                            clsIdx = t;
                            break;
                        }
                    }
                    if (clsIdx < 0 || clsIdx + 1 >= tokens.Length)
                        continue lineLoop;

                    var typeName = StripGenericSuffixSpan(trimmed[tokens[clsIdx + 1]]);
                    if (typeName.SequenceEqual(baseSpan))
                        continue lineLoop;

                    var header = GatherHeaderText(lines, i, 3, stopAtBraceOrSemi: true);
                    if (TypeScriptHeritageContains(header.AsSpan(), baseSpan) &&
                        TryFindSymbolColumnsAfterKeyword(rawLine, "class", typeName, out int sc, out int ec))
                    {
                        matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                    }
                }
                else if (lang == "python")
                {
                    if (!trimmed.StartsWith("class ", StringComparison.Ordinal))
                        continue lineLoop;
                    int openParen = trimmed.IndexOf('(');
                    int closeParen = openParen > 0 ? trimmed[(openParen + 1)..].IndexOf(')') : -1;
                    if (openParen < 0 || closeParen < 0)
                        continue lineLoop;
                    closeParen += openParen + 1;

                    var typeName = trimmed["class ".Length..openParen].Trim();
                    if (typeName.SequenceEqual(baseSpan))
                        continue lineLoop;

                    var bases = trimmed[(openParen + 1)..closeParen];
                    if (BaseListContainsIdentifier(bases, baseSpan) &&
                        TryFindSymbolColumnsAfterKeyword(rawLine, "class", typeName, out int sc, out int ec))
                    {
                        matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                    }
                }
                else if (lang is "c" or "cpp")
                {
                    var tokens = TokenizeHeaderWordRanges(trimmed, tokenBuffer, out rentedTokens);
                    int kwIdx = -1;
                    for (int t = 0; t < tokens.Length - 1; t++)
                    {
                        var word = trimmed[tokens[t]];
                        if (word.SequenceEqual("class") || word.SequenceEqual("struct"))
                        {
                            kwIdx = t;
                            break;
                        }
                    }
                    if (kwIdx < 0 || kwIdx + 1 >= tokens.Length)
                        continue lineLoop;

                    var typeName = trimmed[tokens[kwIdx + 1]];
                    if (typeName.SequenceEqual(baseSpan))
                        continue lineLoop;

                    var header = GatherHeaderText(lines, i, 3, stopAtBraceOrSemi: true);
                    if (CSharpBaseListContains(header.AsSpan(), baseSpan) &&
                        TryFindSymbolColumnsAfterKeyword(rawLine, trimmed[tokens[kwIdx]], typeName, out int sc, out int ec))
                    {
                        matches.Add((i + 1, sc, ec, rawLine.Length + 1));
                    }
                }
            }
            finally
            {
                if (rentedTokens is not null)
                    ArrayPool<Range>.Shared.Return(rentedTokens);
                if (rentedScratch is not null)
                    ArrayPool<char>.Shared.Return(rentedScratch);
            }
        }

        return matches;
    }

    private static string GatherHeaderText(string[] lines, int startIdx, int maxLines, bool stopAtBraceOrSemi)
    {
        var sb = new StringBuilder(128);
        int end = Math.Min(lines.Length, startIdx + maxLines);
        for (int i = startIdx; i < end; i++)
        {
            var line = StripLineCommentSpan(lines[i].AsSpan());
            if (stopAtBraceOrSemi)
            {
                int stop = line.IndexOfAny(HeaderStopChars);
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

    private static bool CSharpBaseListContains(ReadOnlySpan<char> header, ReadOnlySpan<char> targetBase)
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

    private static bool TypeScriptHeritageContains(ReadOnlySpan<char> header, ReadOnlySpan<char> targetBase)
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

    private static bool BaseListContainsIdentifier(ReadOnlySpan<char> baseListText, ReadOnlySpan<char> targetBase)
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
            if (part.IsEmpty)
                continue;

            // Strip C++ access specifiers ("public", "private", "protected", "virtual")
            for (int s = 0; s < CppAccessSpecifiers.Length; s++)
            {
                var spec = CppAccessSpecifiers[s];
                if (part.StartsWith(spec, StringComparison.Ordinal))
                    part = part[spec.Length..].TrimStart();
            }

            // Strip generic arguments and constructor args: `IFoo<int>` or `BaseRecord(x)`
            int cut = part.IndexOfAny(BaseListCutChars);
            if (cut > 0)
                part = part[..cut];

            // Strip namespace qualifier: `AwA.IBar` -> `IBar`, `ns::IBar` -> `IBar`
            int dot = part.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < part.Length)
                part = part[(dot + 1)..];
            int colons = part.LastIndexOf("::", StringComparison.Ordinal);
            if (colons >= 0 && colons + 2 < part.Length)
                part = part[(colons + 2)..];

            if (part.SequenceEqual(targetBase))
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
        var span = text.AsSpan();
        var symbolSpan = symbolName.AsSpan();
        if (span.IsEmpty || !span.Contains(symbolSpan, StringComparison.Ordinal))
            return;

        int line = 1;
        int col = 1;
        int i = 0;
        int len = span.Length;

        bool inLineComment = false;
        bool inBlockComment = false;
        char stringQuote = '\0';
        bool verbatimString = false;
        bool tripleString = false;

        while (i < len)
        {
            if ((i & 4095) == 0)
                ct.ThrowIfCancellationRequested();

            if (inLineComment)
            {
                int nextNl = span[i..].IndexOfAny(NewLineChars);
                if (nextNl < 0)
                    break;
                i += nextNl;
                inLineComment = false;
                if (span[i] == '\r' && i + 1 < len && span[i + 1] == '\n')
                    i += 2;
                else
                    i++;
                line++;
                col = 1;
                continue;
            }

            if (inBlockComment)
            {
                int closeRel = span[i..].IndexOf("*/", StringComparison.Ordinal);
                if (closeRel < 0)
                    break;

                var skipped = span.Slice(i, closeRel);
                int pos = 0;
                while (pos < skipped.Length)
                {
                    int nlRel = skipped[pos..].IndexOfAny(NewLineChars);
                    if (nlRel < 0)
                    {
                        col += skipped.Length - pos;
                        break;
                    }
                    int nlPos = pos + nlRel;
                    pos = nlPos + 1;
                    if (skipped[nlPos] == '\r' && pos < skipped.Length && skipped[pos] == '\n')
                        pos++;
                    line++;
                    col = 1;
                }

                inBlockComment = false;
                i += closeRel + 2;
                col += 2;
                continue;
            }

            char c = span[i];

            if (c == '\r')
            {
                if (i + 1 < len && span[i + 1] == '\n')
                    i++;
                line++;
                col = 1;
                i++;
                continue;
            }
            if (c == '\n')
            {
                line++;
                col = 1;
                i++;
                continue;
            }

            if (stringQuote != '\0')
            {
                if (tripleString)
                {
                    if (c == stringQuote && i + 2 < len && span[i + 1] == stringQuote && span[i + 2] == stringQuote)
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
                        if (i + 1 < len && span[i + 1] == '"')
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
                if ((c == '"' || c == '\'') && i + 2 < len && span[i + 1] == c && span[i + 2] == c)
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
                    if (span[i + 1] == '/')
                    {
                        inLineComment = true;
                        i += 2;
                        col += 2;
                        continue;
                    }
                    if (span[i + 1] == '*')
                    {
                        inBlockComment = true;
                        i += 2;
                        col += 2;
                        continue;
                    }
                }
                if (c == '@' && i + 1 < len && span[i + 1] == '"')
                {
                    stringQuote = '"';
                    verbatimString = true;
                    i += 2;
                    col += 2;
                    continue;
                }
                if (c == '"' && i + 2 < len && span[i + 1] == '"' && span[i + 2] == '"')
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
                while (i < len && IsIdentifierPart(span[i]))
                {
                    i++;
                    col++;
                }

                int identLen = i - startIdx;
                if (identLen == symbolSpan.Length &&
                    span.Slice(startIdx, identLen).SequenceEqual(symbolSpan))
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

    private static IEnumerable<(Uri FileUri, string Text)> EnumeratePeerDocuments(
        Uri currentDocumentUri,
        string normalizedLanguage,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocs,
        CancellationToken ct,
        string? preferredSymbolName = null,
        string? preferredQualifierName = null)
    {
        var extensions = GetExtensionsForLanguage(normalizedLanguage);
        if (extensions.Length == 0)
            yield break;

        HashSet<string> seen = [with(StringComparer.Ordinal)];
        if (currentDocumentUri.IsFile)
            seen.Add(NormalizePathKey(WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(currentDocumentUri)));

        if (openDocs is not null)
        {
            foreach (var (pathKey, (canonicalUri, text)) in openDocs)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(pathKey) || !HasAnyExtension(pathKey, extensions))
                    continue;
                yield return (canonicalUri, text);
            }
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            yield break;

        int scanned = 0;
        foreach (var filePath in EnumerateWorkspaceFilesPrioritized(
            currentDocumentUri,
            normalizedLanguage,
            workspaceRoot!,
            extensions,
            preferredSymbolName,
            preferredQualifierName,
            ct))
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
            yield return (uri, snapshot.Text);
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
            long entryBytes = (long)text.Length * sizeof(char);
            var snapshot = new CachedFileSnapshot(ticks, length, text);

            long prevBytes = existing is not null ? (long)existing.Text.Length * sizeof(char) : 0;
            if (FileCache.Count >= MaxCachedFiles ||
                Interlocked.Read(ref fileCacheApproxBytes) - prevBytes + entryBytes > MaxFileCacheBytes)
            {
                FileCache.Clear();
                Interlocked.Exchange(ref fileCacheApproxBytes, 0);
                prevBytes = 0;
            }

            FileCache[filePath] = snapshot;
            Interlocked.Add(ref fileCacheApproxBytes, entryBytes - prevBytes);
            EnsureFileCacheTrimmerRegistered();
            return snapshot;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> EnumerateWorkspaceFilesPrioritized(
        Uri currentDocumentUri,
        string normalizedLanguage,
        string workspaceRoot,
        string[] extensions,
        string? preferredSymbolName,
        string? preferredQualifierName,
        CancellationToken ct)
    {
        var fullRoot = Path.GetFullPath(workspaceRoot);
        var realRoot = NormalizeDirectoryPathSafe(fullRoot);
        List<string> priorityDirs = [with(capacity: 3)];
        HashSet<string> scheduledRoots = [with(StringComparer.Ordinal)];

        if (currentDocumentUri.IsFile)
        {
            var docPath = WorkspaceEditTransactionCoordinator.GetNormalizedLocalPath(currentDocumentUri);
            var docDir = Path.GetDirectoryName(docPath);
            if (!string.IsNullOrWhiteSpace(docDir) && Directory.Exists(docDir))
            {
                var fullDocDir = Path.GetFullPath(docDir);
                var realDocDir = NormalizeDirectoryPathSafe(fullDocDir);
                if (AwA.Code.Core.LanguageServices.LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realDocDir, realRoot))
                {
                    if (scheduledRoots.Add(NormalizePathKey(fullDocDir)))
                        priorityDirs.Add(fullDocDir);

                    var projectDir = FindNearestLanguageProjectRoot(realRoot, fullDocDir, normalizedLanguage);
                    if (!string.IsNullOrWhiteSpace(projectDir) && scheduledRoots.Add(NormalizePathKey(projectDir)))
                        priorityDirs.Add(projectDir);
                }
            }
        }

        if (scheduledRoots.Add(NormalizePathKey(fullRoot)))
            priorityDirs.Add(fullRoot);

        bool hasFileNameHints = !string.IsNullOrWhiteSpace(preferredQualifierName) ||
                                !string.IsNullOrWhiteSpace(preferredSymbolName);

        // Collect candidate file paths in nearest-first BFS order (current dir -> enclosing project -> workspace root)
        // without reading file contents yet, so exact filename matches (e.g. SettingHelper.cs) and shared-stem files
        // (e.g. equipmentDto.cs for equipmentApplication) always surface first even in large multi-project solutions.
        List<string>? hintMatchedFiles = hasFileNameHints ? [with(capacity: 8)] : null;
        List<string>? relatedHintFiles = hasFileNameHints ? [with(capacity: 16)] : null;
        List<string> nearestFiles = [with(capacity: MaxWorkspaceFilesToScan)];
        HashSet<string> visitedDirs = [with(StringComparer.Ordinal)];
        int inspectedFileCount = 0;

        for (int p = 0; p < priorityDirs.Count; p++)
        {
            if (inspectedFileCount >= MaxWorkspaceFileNamesToInspect)
                break;

            var queue = new Queue<string>(16);
            var startDir = priorityDirs[p];
            if (visitedDirs.Add(NormalizePathKey(startDir)))
                queue.Enqueue(startDir);

            while (queue.Count > 0 && inspectedFileCount < MaxWorkspaceFileNamesToInspect)
            {
                ct.ThrowIfCancellationRequested();
                var dir = queue.Dequeue();

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir); }
                catch { continue; }

                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!HasAnyExtension(file, extensions))
                        continue;

                    inspectedFileCount++;
                    if (hintMatchedFiles is not null &&
                        (FileNameMatchesHint(file, preferredQualifierName) || FileNameMatchesHint(file, preferredSymbolName)))
                    {
                        hintMatchedFiles.Add(file);
                    }
                    else if (relatedHintFiles is not null && relatedHintFiles.Count < 128 &&
                        (FileNameMatchesRelatedStem(file, preferredQualifierName) || FileNameMatchesRelatedStem(file, preferredSymbolName)))
                    {
                        relatedHintFiles.Add(file);
                    }
                    else if (nearestFiles.Count < MaxWorkspaceFilesToScan)
                    {
                        nearestFiles.Add(file);
                    }

                    if (inspectedFileCount >= MaxWorkspaceFileNamesToInspect)
                        break;
                }

                if (inspectedFileCount >= MaxWorkspaceFileNamesToInspect)
                    break;

                // Stop walking once we have enough non-hint files and no filename hints to hunt for.
                if (hintMatchedFiles is null && nearestFiles.Count >= MaxWorkspaceFilesToScan)
                    break;

                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); }
                catch { continue; }

                foreach (var subDir in subDirs)
                {
                    var name = Path.GetFileName(subDir.AsSpan());
                    if (name.IsEmpty || IgnoredDirectoryNamesLookup.Contains(name))
                        continue;

                    if (visitedDirs.Add(NormalizePathKey(subDir)))
                        queue.Enqueue(subDir);
                }
            }
        }

        if (hintMatchedFiles is not null)
        {
            for (int i = 0; i < hintMatchedFiles.Count; i++)
                yield return hintMatchedFiles[i];
        }

        if (relatedHintFiles is not null)
        {
            for (int i = 0; i < relatedHintFiles.Count; i++)
                yield return relatedHintFiles[i];
        }

        for (int i = 0; i < nearestFiles.Count; i++)
            yield return nearestFiles[i];
    }

    private static string NormalizeDirectoryPathSafe(string path)
    {
        try { return AwA.Code.Core.LanguageServices.LanguageServerConfigParser.NormalizePathWithRealTarget(path); }
        catch { return Path.GetFullPath(path); }
    }

    private static string? FindNearestLanguageProjectRoot(string realRoot, string startDir, string normalizedLanguage)
    {
        ReadOnlySpan<string> markers = normalizedLanguage switch
        {
            "csharp" => ["*.csproj"],
            "typescript" or "javascript" => ["tsconfig.json", "jsconfig.json", "package.json"],
            "python" => ["pyproject.toml", "pyrightconfig.json", "setup.py"],
            "c" or "cpp" => ["CMakeLists.txt", "compile_commands.json"],
            _ => [],
        };

        if (markers.IsEmpty)
            return null;

        var current = startDir;
        var pathComp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        while (!string.IsNullOrEmpty(current))
        {
            var realCurrent = NormalizeDirectoryPathSafe(current);
            if (!AwA.Code.Core.LanguageServices.LanguageServerConfigParser.IsPathEqualOrUnderDirectory(realCurrent, realRoot))
                break;

            if (DirectoryHasAnyProjectMarker(current, markers, pathComp))
                return current;

            if (string.Equals(realCurrent, realRoot, pathComp))
                break;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, pathComp))
                break;

            current = parent;
        }

        return null;
    }

    private static bool DirectoryHasAnyProjectMarker(string directory, ReadOnlySpan<string> markers, StringComparison pathComp)
    {
        try
        {
            for (int i = 0; i < markers.Length; i++)
            {
                var marker = markers[i];
                if (marker[0] == '*')
                {
                    var suffix = marker.AsSpan(1);
                    foreach (var file in Directory.EnumerateFiles(directory))
                    {
                        var fileName = Path.GetFileName(file.AsSpan());
                        if (fileName.Length > suffix.Length && fileName.EndsWith(suffix, pathComp))
                            return true;
                    }
                }
                else if (File.Exists(Path.Combine(directory, marker)))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool FileNameMatchesHint(string filePathOrName, string? symbolHint)
    {
        if (string.IsNullOrWhiteSpace(symbolHint))
            return false;

        var fileName = Path.GetFileName(filePathOrName.AsSpan());
        if (fileName.IsEmpty)
            return false;

        int dot = fileName.IndexOf('.');
        var stem = dot > 0 ? fileName[..dot] : fileName;
        var hintSpan = symbolHint.AsSpan();
        return stem.Equals(hintSpan, StringComparison.OrdinalIgnoreCase);
    }

    private static bool FileNameMatchesRelatedStem(string filePathOrName, string? symbolHint)
    {
        if (string.IsNullOrWhiteSpace(symbolHint) || symbolHint.Length < 4)
            return false;

        var fileName = Path.GetFileName(filePathOrName.AsSpan());
        if (fileName.IsEmpty)
            return false;

        int dot = fileName.IndexOf('.');
        var stem = dot > 0 ? fileName[..dot] : fileName;
        if (stem.Length < 4)
            return false;

        var hintSpan = symbolHint.AsSpan();
        if (stem.Contains(hintSpan, StringComparison.OrdinalIgnoreCase) ||
            hintSpan.Contains(stem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Match leading camelCase/snake_case word (e.g. "equipment" from "equipmentApplication" -> "equipmentDto.cs").
        int prefixLen = 1;
        while (prefixLen < hintSpan.Length)
        {
            char c = hintSpan[prefixLen];
            if (c == '_' || (char.IsUpper(c) && prefixLen >= 4))
                break;
            prefixLen++;
        }

        return prefixLen >= 4 && stem.StartsWith(hintSpan[..prefixLen], StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // String & Token Helpers
    // =========================================================================

    private static string NormalizeLanguage(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return "plaintext";

        var trimmed = languageId.AsSpan().Trim();
        if (trimmed.Equals("csharp", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("cs", StringComparison.OrdinalIgnoreCase))
            return "csharp";
        if (trimmed.Equals("typescript", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("typescriptreact", StringComparison.OrdinalIgnoreCase))
            return "typescript";
        if (trimmed.Equals("javascript", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("javascriptreact", StringComparison.OrdinalIgnoreCase))
            return "javascript";
        if (trimmed.Equals("python", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("py", StringComparison.OrdinalIgnoreCase))
            return "python";
        if (trimmed.Equals("c", StringComparison.OrdinalIgnoreCase))
            return "c";
        if (trimmed.Equals("cpp", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("c++", StringComparison.OrdinalIgnoreCase))
            return "cpp";

        return trimmed.ToString().ToLowerInvariant();
    }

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
        "csharp" => CSharpExtensions,
        "typescript" or "javascript" => TypeScriptExtensions,
        "python" => PythonExtensions,
        "c" or "cpp" => CppExtensions,
        _ => [],
    };

    private static bool HasAnyExtension(string path, string[] extensions)
    {
        var pathSpan = path.AsSpan();
        for (int i = 0; i < extensions.Length; i++)
        {
            if (pathSpan.EndsWith(extensions[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsHeaderFile(Uri uri)
    {
        var path = (uri.IsFile ? uri.LocalPath : uri.OriginalString).AsSpan();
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

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var span = text.AsSpan();
        int lineCount = 1;
        int pos = 0;
        while (pos < span.Length)
        {
            int nl = span[pos..].IndexOfAny(NewLineChars);
            if (nl < 0)
                break;
            int absNl = pos + nl;
            pos = absNl + 1;
            if (span[absNl] == '\r' && pos < span.Length && span[pos] == '\n')
                pos++;
            lineCount++;
        }

        var result = new string[lineCount];
        int lineIdx = 0;
        pos = 0;
        while (lineIdx < lineCount)
        {
            var rem = span[pos..];
            int nl = rem.IndexOfAny(NewLineChars);
            if (nl < 0)
            {
                result[lineIdx] = pos == 0 ? text : rem.ToString();
                break;
            }

            result[lineIdx++] = rem[..nl].ToString();
            int absNl = pos + nl;
            pos = absNl + 1;
            if (span[absNl] == '\r' && pos < span.Length && span[pos] == '\n')
                pos++;
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdentifierStart(char c) =>
        char.IsAsciiLetter(c) || c == '_' || (!char.IsAscii(c) && char.IsLetter(c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdentifierPart(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '_' || (!char.IsAscii(c) && char.IsLetterOrDigit(c));

    private static bool IsControlKeyword(ReadOnlySpan<char> word, string lang) => lang switch
    {
        "csharp" => CSharpControlKeywordsLookup.Contains(word),
        "typescript" or "javascript" => TypeScriptControlKeywordsLookup.Contains(word),
        "c" or "cpp" => CppControlKeywordsLookup.Contains(word),
        _ => false,
    };

    private static ReadOnlySpan<char> StripGenericSuffixSpan(ReadOnlySpan<char> token)
    {
        int lt = token.IndexOf('<');
        return lt > 0 ? token[..lt] : token;
    }

    private static string CleanSignatureLine(ReadOnlySpan<char> rawLine)
    {
        var trimmed = rawLine.Trim();
        // Trim trailing inline opening brace so hover signature cards stay crisp.
        if (trimmed.EndsWith('{') && !trimmed.Contains('}'))
            trimmed = trimmed[..^1].TrimEnd();
        return trimmed.ToString();
    }

    private static ReadOnlySpan<char> StripLineCommentSpan(ReadOnlySpan<char> line)
    {
        int slash = line.IndexOf("//", StringComparison.Ordinal);
        if (slash < 0)
            return line;
        if (!line[..slash].ContainsAny(QuoteChars))
            return line[..slash];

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

    private static ReadOnlySpan<char> StripPythonLineCommentSpan(ReadOnlySpan<char> line)
    {
        int hash = line.IndexOf('#');
        if (hash < 0)
            return line;
        if (!line[..hash].ContainsAny(QuoteChars))
            return line[..hash];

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

    private static ReadOnlySpan<char> StripBlockAndLineCommentsSpan(
        ReadOnlySpan<char> line,
        ref bool inBlockComment,
        Span<char> scratch,
        out char[]? rentedScratch)
    {
        rentedScratch = null;
        if (line.IsEmpty)
            return ReadOnlySpan<char>.Empty;

        // Fast path while inside a multi-line block comment: jump directly to `*/` with zero allocations.
        if (inBlockComment)
        {
            int closeIdx = line.IndexOf("*/", StringComparison.Ordinal);
            if (closeIdx < 0)
                return ReadOnlySpan<char>.Empty;

            inBlockComment = false;
            line = line[(closeIdx + 2)..];
            if (line.IsEmpty)
                return ReadOnlySpan<char>.Empty;
        }

        // Fast path outside block comments: locate the first `//` or `/*` using SIMD IndexOf('/').
        int commentCandidate = line.IndexOf('/');
        while (commentCandidate >= 0 && commentCandidate + 1 < line.Length)
        {
            char next = line[commentCandidate + 1];
            if (next is '/' or '*')
                break;
            int rel = line[(commentCandidate + 1)..].IndexOf('/');
            commentCandidate = rel < 0 ? -1 : commentCandidate + 1 + rel;
        }

        if (commentCandidate < 0 || commentCandidate + 1 >= line.Length)
            return line;

        if (!line[..commentCandidate].ContainsAny(QuoteChars))
        {
            if (line[commentCandidate + 1] == '/')
                return line[..commentCandidate];

            // Starts `/*` without preceding quotes.
            int relClose = line[(commentCandidate + 2)..].IndexOf("*/", StringComparison.Ordinal);
            if (relClose < 0)
            {
                inBlockComment = true;
                return line[..commentCandidate];
            }

            int afterClose = commentCandidate + 2 + relClose + 2;
            if (afterClose >= line.Length)
                return line[..commentCandidate];
        }

        // Full state machine into stackalloc (or pooled buffer for >512-char lines with inline comments/quotes).
        Span<char> dst = line.Length <= scratch.Length
            ? scratch
            : (rentedScratch = ArrayPool<char>.Shared.Rent(line.Length));
        int written = 0;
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
                dst[written++] = c;
                if (c == '\\' && i + 1 < line.Length)
                {
                    dst[written++] = line[i + 1];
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
                dst[written++] = c;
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

            dst[written++] = c;
            i++;
        }

        return dst[..written];
    }

    private static ReadOnlySpan<Range> TokenizeHeaderWordRanges(
        ReadOnlySpan<char> line,
        Span<Range> initialBuffer,
        out Range[]? rentedBuffer)
    {
        rentedBuffer = null;
        Span<Range> target = initialBuffer;
        int count = 0;
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == ':')
            {
                AppendRange(ref target, ref rentedBuffer, ref count, new Range(i, i + 1));
                i++;
                continue;
            }

            if (IsIdentifierStart(c))
            {
                int start = i;
                while (i < line.Length && (IsIdentifierPart(line[i]) || line[i] == '.'))
                    i++;
                AppendRange(ref target, ref rentedBuffer, ref count, new Range(start, i));
                continue;
            }

            i++;
        }

        return target[..count];
    }

    private static void AppendRange(ref Span<Range> target, ref Range[]? rented, ref int count, Range range)
    {
        if (count >= target.Length)
        {
            var next = ArrayPool<Range>.Shared.Rent(target.Length * 2);
            target.CopyTo(next);
            if (rented is not null)
                ArrayPool<Range>.Shared.Return(rented);
            rented = next;
            target = next;
        }
        target[count++] = range;
    }

    private static bool TryGetFirstHeaderWord(ReadOnlySpan<char> line, out ReadOnlySpan<char> firstWord)
    {
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == ':')
            {
                firstWord = line.Slice(i, 1);
                return true;
            }

            if (IsIdentifierStart(c))
            {
                int start = i;
                while (i < line.Length && (IsIdentifierPart(line[i]) || line[i] == '.'))
                    i++;
                firstWord = line[start..i];
                return true;
            }

            i++;
        }

        firstWord = ReadOnlySpan<char>.Empty;
        return false;
    }

    private static bool InspectPrefixHeaderWords(
        ReadOnlySpan<char> prefix,
        out ReadOnlySpan<char> firstWord,
        out bool hasMemberModifier)
    {
        firstWord = ReadOnlySpan<char>.Empty;
        hasMemberModifier = false;
        bool hasAny = false;

        int i = 0;
        while (i < prefix.Length)
        {
            char c = prefix[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            ReadOnlySpan<char> word;
            if (c == ':')
            {
                word = prefix.Slice(i, 1);
                i++;
            }
            else if (IsIdentifierStart(c))
            {
                int start = i;
                while (i < prefix.Length && (IsIdentifierPart(prefix[i]) || prefix[i] == '.'))
                    i++;
                word = prefix[start..i];
            }
            else
            {
                i++;
                continue;
            }

            if (!hasAny)
            {
                firstWord = word;
                hasAny = true;
            }
            if (!hasMemberModifier && CSharpModifierKeywordsLookup.Contains(word))
                hasMemberModifier = true;
        }

        return hasAny;
    }

    private static int FindMethodNameParen(ReadOnlySpan<char> trimmed, ReadOnlySpan<char> targetSymbol)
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

    private static bool EndsWithInvocationPrefix(ReadOnlySpan<char> prefix)
    {
        if (prefix.IsWhiteSpace())
            return true;

        var trimmed = prefix.TrimEnd();
        if (trimmed.EndsWith("=>", StringComparison.Ordinal) ||
            trimmed.EndsWith("->", StringComparison.Ordinal) ||
            InvocationTrailingChars.Contains(trimmed[^1]))
        {
            return true;
        }

        // A method declaration header never appears after an expression-body arrow (`=>`),
        // assignment (`=`), semicolon (`;`), opening brace (`{`), or parameter list `(...)`
        // outside leading attributes `[...]`.
        if (ContainsExpressionTokenOutsideAttributes(trimmed))
            return true;

        if (TryExtractTrailingIdentifierSpan(trimmed, out var lastWord))
            return InvocationTrailingKeywordsLookup.Contains(lastWord);

        return false;
    }

    private static bool ContainsExpressionTokenOutsideAttributes(ReadOnlySpan<char> text)
    {
        if (!text.ContainsAny(AttrOrExprChars))
            return false;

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

    private static bool TryExtractLeadingIdentifierSpan(ReadOnlySpan<char> text, out ReadOnlySpan<char> identifier)
    {
        if (text.IsEmpty || !IsIdentifierStart(text[0]))
        {
            identifier = ReadOnlySpan<char>.Empty;
            return false;
        }

        int end = 1;
        while (end < text.Length && IsIdentifierPart(text[end]))
            end++;

        identifier = text[..end];
        return true;
    }

    private static bool TryExtractTrailingIdentifierSpan(ReadOnlySpan<char> text, out ReadOnlySpan<char> identifier)
    {
        if (text.IsWhiteSpace())
        {
            identifier = ReadOnlySpan<char>.Empty;
            return false;
        }

        int end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1]))
            end--;
        if (end == 0)
        {
            identifier = ReadOnlySpan<char>.Empty;
            return false;
        }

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
        {
            identifier = ReadOnlySpan<char>.Empty;
            return false;
        }

        identifier = text[start..end];
        return true;
    }

    private static int FindWholeWordIndex(ReadOnlySpan<char> text, ReadOnlySpan<char> word, int startIndex)
    {
        int idx = startIndex;
        while (idx <= text.Length - word.Length)
        {
            int rel = text[idx..].IndexOf(word, StringComparison.Ordinal);
            if (rel < 0)
                return -1;
            idx += rel;

            bool leftOk = idx == 0 || !IsIdentifierPart(text[idx - 1]);
            int rightIdx = idx + word.Length;
            bool rightOk = rightIdx >= text.Length || !IsIdentifierPart(text[rightIdx]);
            if (leftOk && rightOk)
                return idx;

            idx++;
        }
        return -1;
    }

    private static bool TryFindSymbolColumns(ReadOnlySpan<char> rawLine, ReadOnlySpan<char> symbolName, out int startCol, out int endCol)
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

    private static bool TryFindSymbolColumnsAfterKeyword(
        ReadOnlySpan<char> rawLine,
        ReadOnlySpan<char> keyword,
        ReadOnlySpan<char> symbolName,
        out int startCol,
        out int endCol)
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
