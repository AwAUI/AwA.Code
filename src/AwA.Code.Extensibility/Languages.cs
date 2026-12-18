using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AwA.Code.Extensibility;

/// <summary>One filter of a document selector (same as <c>vscode.DocumentFilter</c>). Unset parts match everything.</summary>
public sealed record DocumentFilter(string? Language = null, string? Scheme = null, string? Pattern = null)
{
    public static DocumentFilter ForLanguage(string language, string? scheme = "file") => new(language, scheme);
}

/// <summary>A command shown by a CodeLens (or any other UI) and executed through the workbench when clicked.</summary>
public sealed record Command(string Id, string Title, IReadOnlyList<JsonNode?>? Arguments = null);

public sealed record CodeLens(TextRange Range, Command? Command);

/// <summary>Hover contents are Markdown strings.</summary>
public sealed record Hover(IReadOnlyList<string> Contents, TextRange? Range = null)
{
    public Hover(string markdown, TextRange? range = null) : this([markdown], range) { }
}

public sealed record Location(Uri Uri, TextRange Range);

/// <summary>Same numbering as <c>vscode.DiagnosticSeverity</c>.</summary>
public enum DiagnosticSeverity
{
    Error = 0,
    Warning = 1,
    Information = 2,
    Hint = 3,
}

public sealed record Diagnostic(TextRange Range, string Message, DiagnosticSeverity Severity = DiagnosticSeverity.Error)
{
    public string? Code { get; init; }
    public Uri? CodeTarget { get; init; }
    public string? Source { get; init; }
}

/// <summary>
/// A stdio language server an extension resolved itself (for example one bundled in its package). AwA.Code runs it with
/// its built-in LSP client, so the editor gets completion, hover, rename, formatting, code actions and diagnostics.
/// <see cref="Id"/> must match an entry of <c>contributes.awacode.languageServers</c> in the extension's package.json.
/// </summary>
public sealed record LanguageServerOptions(string Id, IReadOnlyList<string> Languages, string Command)
{
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    /// <summary>Raw JSON object sent as <c>initializationOptions</c>.</summary>
    public string? InitializationOptionsJson { get; init; }
    /// <summary>Files that mark a project root (for example <c>*.csproj</c>); the nearest one becomes the server root.</summary>
    public IReadOnlyList<string>? RootMarkers { get; init; }
}

public delegate Task<IReadOnlyList<CodeLens>> CodeLensProvider(TextDocument document, CancellationToken cancellation);
public delegate Task<Hover?> HoverProvider(TextDocument document, Position position, CancellationToken cancellation);
public delegate Task<IReadOnlyList<Location>> DefinitionProvider(TextDocument document, Position position, CancellationToken cancellation);

/// <summary>A registered language feature provider. Dispose to unregister.</summary>
public sealed class ProviderRegistration : IDisposable
{
    private readonly ExtensionLanguages owner;
    private int disposed;

    internal ProviderRegistration(ExtensionLanguages owner, int handle, string kind)
    {
        this.owner = owner;
        Handle = handle;
        Kind = kind;
    }

    internal int Handle { get; }
    internal string Kind { get; }

    /// <summary>
    /// Asks AwA.Code to query this provider again (the <c>onDidChangeCodeLenses</c> equivalent).
    /// Only CodeLens refreshes are honored by the workbench today.
    /// </summary>
    public void Refresh()
    {
        if (Volatile.Read(ref disposed) == 0)
            owner.EmitRefresh(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            owner.Unregister(this);
    }
}

/// <summary>
/// <c>vscode.languages</c> subset: CodeLens, hover and definition providers plus diagnostic collections.
/// Providers run on the extension thread and receive the mirrored <see cref="TextDocument"/>; AwA.Code mirrors every
/// document matched by a registered selector to <c>documentSync: "selector"</c> hosts.
/// </summary>
public sealed class ExtensionLanguages
{
    private readonly NativeHostRuntime runtime;
    private readonly ConcurrentDictionary<int, object> providers = new();
    private readonly HashSet<string> collectionOwners = new(StringComparer.Ordinal);
    private readonly Lock collectionsGate = new();
    private int nextHandle;

    internal ExtensionLanguages(NativeHostRuntime runtime) => this.runtime = runtime;

    public ProviderRegistration RegisterCodeLensProvider(IReadOnlyList<DocumentFilter> selector, CodeLensProvider provider) =>
        Register("codeLens", selector, provider);

    public ProviderRegistration RegisterHoverProvider(IReadOnlyList<DocumentFilter> selector, HoverProvider provider) =>
        Register("hover", selector, provider);

    public ProviderRegistration RegisterDefinitionProvider(IReadOnlyList<DocumentFilter> selector, DefinitionProvider provider) =>
        Register("definition", selector, provider);

    /// <summary>
    /// Registers a language server with AwA.Code's LSP client. The command must be an absolute path outside the workspace;
    /// the server starts when a matching document is open in a trusted workspace. Dispose the result to unregister.
    /// </summary>
    /// <exception cref="ExtensionProtocolException">AwA.Code rejected the registration (the message says why).</exception>
    public async Task<IDisposable> RegisterLanguageServerAsync(LanguageServerOptions options, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        if (options.Languages.Count == 0)
            throw new ArgumentException("A language server needs at least one language.", nameof(options));
        if (options.InitializationOptionsJson is not null)
            using (JsonDocument.Parse(options.InitializationOptionsJson)) { }

        var result = await runtime.Connection.InvokeCallbackAsync("registerLanguageServer", w =>
        {
            w.WriteString("id", options.Id);
            w.WriteStartArray("languages");
            foreach (var language in options.Languages)
                w.WriteStringValue(language);
            w.WriteEndArray();
            w.WriteString("command", options.Command);
            w.WriteStartArray("args");
            foreach (var arg in options.Args)
                w.WriteStringValue(arg);
            w.WriteEndArray();
            if (options.Environment is { Count: > 0 } env)
            {
                w.WriteStartObject("env");
                foreach (var (key, value) in env)
                    w.WriteString(key, value);
                w.WriteEndObject();
            }
            if (options.InitializationOptionsJson is { } init)
            {
                w.WritePropertyName("initializationOptions");
                w.WriteRawValue(init, skipInputValidation: false);
            }
            if (options.RootMarkers is { } markers)
            {
                w.WriteStartArray("rootMarkers");
                foreach (var marker in markers)
                    w.WriteStringValue(marker);
                w.WriteEndArray();
            }
        }, cancellation).ConfigureAwait(false);

        if (!result.TryGetProperty("registered", out var registered) || registered.ValueKind != JsonValueKind.True)
        {
            var error = result.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            throw new ExtensionProtocolException("LANGUAGE_SERVER_REJECTED", error ?? $"Language server '{options.Id}' was rejected.");
        }

        string id = options.Id;
        // Best effort: when the host is already gone, AwA.Code drops the extension's servers anyway.
        return new Disposable(() => runtime.Connection
            .InvokeCallbackAsync("unregisterLanguageServer", w => w.WriteString("id", id), CancellationToken.None)
            .ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously));
    }

    /// <summary>Creates a diagnostic collection; <paramref name="name"/> becomes its owner in the Problems panel.</summary>
    public DiagnosticCollection CreateDiagnosticCollection(string? name = null)
    {
        var baseName = string.IsNullOrWhiteSpace(name) ? runtime.ExtensionId : name;
        var owner = baseName;
        lock (collectionsGate)
        {
            for (int i = 1; !collectionOwners.Add(owner); i++)
                owner = $"{baseName}#{i}";
        }
        return new DiagnosticCollection(this, owner);
    }

    private ProviderRegistration Register(string kind, IReadOnlyList<DocumentFilter> selector, object provider)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(provider);
        if (selector.Count == 0)
            throw new ArgumentException("A document selector needs at least one filter.", nameof(selector));

        int handle = Interlocked.Increment(ref nextHandle);
        providers[handle] = provider;
        var filters = selector.ToArray();
        string displayName = runtime.DisplayName;
        _ = runtime.Connection.SendEventAsync("languageFeatureRegistered", w =>
        {
            w.WriteNumber("handle", handle);
            w.WriteString("kind", kind);
            w.WriteStartArray("selectors");
            foreach (var f in filters)
            {
                w.WriteStartObject();
                WriteNullable(w, "language", f.Language);
                WriteNullable(w, "scheme", f.Scheme);
                WriteNullable(w, "pattern", f.Pattern);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("triggerCharacters");
            w.WriteEndArray();
            w.WriteString("displayName", displayName);
            w.WriteBoolean("supportsResolve", false);
        });
        return new ProviderRegistration(this, handle, kind);
    }

    internal void Unregister(ProviderRegistration registration)
    {
        if (providers.TryRemove(registration.Handle, out _))
            _ = runtime.Connection.SendEventAsync("languageFeatureUnregistered", w => w.WriteNumber("handle", registration.Handle));
    }

    internal void EmitRefresh(ProviderRegistration registration) =>
        _ = runtime.Connection.SendEventAsync("languageFeatureEvent", w =>
        {
            w.WriteString("kind", registration.Kind);
            w.WriteNumber("eventHandle", registration.Handle);
        });

    // ---------------------------------------------------------------- requests (extension thread)

    internal async Task<JsonObjectWriter> ProvideCodeLensesAsync(JsonElement p, CancellationToken cancellation)
    {
        IReadOnlyList<CodeLens> lenses = [];
        if (Resolve<CodeLensProvider>(p, out var document) is { } provider)
            lenses = await provider(document!, cancellation).ConfigureAwait(true) ?? [];
        return w =>
        {
            w.WriteStartArray("lenses");
            foreach (var lens in lenses)
            {
                w.WriteStartObject();
                lens.Range.WriteWireProperties(w);
                WriteNullable(w, "commandId", lens.Command?.Id);
                WriteNullable(w, "commandTitle", lens.Command?.Title);
                WriteNullable(w, "commandArgumentsJson", lens.Command?.Arguments is { Count: > 0 } args ? SerializeArguments(args) : null);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        };
    }

    internal async Task<JsonObjectWriter> ProvideHoverAsync(JsonElement p, CancellationToken cancellation)
    {
        Hover? hover = null;
        if (Resolve<HoverProvider>(p, out var document) is { } provider)
            hover = await provider(document!, ReadPosition(p), cancellation).ConfigureAwait(true);
        return w =>
        {
            var contents = hover?.Contents.Where(static c => !string.IsNullOrEmpty(c)).ToArray() ?? [];
            if (contents.Length == 0)
            {
                w.WriteNull("hover");
                return;
            }
            w.WriteStartObject("hover");
            w.WriteStartArray("contents");
            foreach (var c in contents) w.WriteStringValue(c);
            w.WriteEndArray();
            if (hover!.Range is { } range)
            {
                w.WritePropertyName("range");
                range.WriteWire(w);
            }
            else
            {
                w.WriteNull("range");
            }
            w.WriteEndObject();
        };
    }

    internal async Task<JsonObjectWriter> ProvideDefinitionAsync(JsonElement p, CancellationToken cancellation)
    {
        IReadOnlyList<Location> locations = [];
        if (Resolve<DefinitionProvider>(p, out var document) is { } provider)
            locations = await provider(document!, ReadPosition(p), cancellation).ConfigureAwait(true) ?? [];
        return w =>
        {
            w.WriteStartArray("locations");
            foreach (var location in locations)
            {
                w.WriteStartObject();
                w.WriteString("uri", location.Uri.AbsoluteUri);
                location.Range.WriteWireProperties(w);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        };
    }

    private T? Resolve<T>(JsonElement p, out TextDocument? document) where T : class
    {
        document = null;
        if (p.ValueKind != JsonValueKind.Object ||
            !p.TryGetProperty("handle", out var h) || h.ValueKind != JsonValueKind.Number ||
            !providers.TryGetValue(h.GetInt32(), out var provider) || provider is not T typed)
            return null;
        if (!p.TryGetProperty("uri", out var u) || u.GetString() is not { } uri ||
            !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || runtime.Documents.Find(parsed) is not { } doc)
            return null; // Not mirrored (closed meanwhile): nothing to provide.
        document = doc;
        return typed;
    }

    private static Position ReadPosition(JsonElement p)
    {
        int line = p.TryGetProperty("lineNumber", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 1;
        int column = p.TryGetProperty("column", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 1;
        return new Position(Math.Max(0, line - 1), Math.Max(0, column - 1));
    }

    // ---------------------------------------------------------------- diagnostics

    internal void PublishDiagnostics(string owner, IReadOnlyList<(Uri Uri, IReadOnlyList<Diagnostic> Diagnostics)> entries) =>
        _ = runtime.Connection.SendEventAsync("diagnosticsChanged", w =>
        {
            w.WriteString("owner", owner);
            w.WriteStartArray("entries");
            foreach (var (uri, diagnostics) in entries)
            {
                w.WriteStartObject();
                w.WriteString("uri", uri.AbsoluteUri);
                w.WriteStartArray("markers");
                foreach (var d in diagnostics)
                {
                    w.WriteStartObject();
                    w.WriteNumber("severity", d.Severity switch
                    {
                        DiagnosticSeverity.Hint => 1,
                        DiagnosticSeverity.Information => 2,
                        DiagnosticSeverity.Warning => 4,
                        _ => 8,
                    });
                    w.WriteString("message", d.Message);
                    d.Range.WriteWireProperties(w);
                    WriteNullable(w, "code", d.Code);
                    WriteNullable(w, "source", d.Source);
                    WriteNullable(w, "codeTarget", d.CodeTarget?.AbsoluteUri);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });

    internal void ClearDiagnostics(string owner) =>
        _ = runtime.Connection.SendEventAsync("diagnosticsCleared", w => w.WriteString("owner", owner));

    internal void ReleaseCollection(string owner)
    {
        lock (collectionsGate)
            collectionOwners.Remove(owner);
    }

    internal static string SerializeArguments(IReadOnlyList<JsonNode?> args)
    {
        var array = new JsonArray();
        foreach (var arg in args)
            array.Add(arg?.DeepClone());
        return array.ToJsonString();
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }
}

/// <summary><c>vscode.DiagnosticCollection</c>: diagnostics per document for one owner.</summary>
public sealed class DiagnosticCollection : IDisposable
{
    private readonly ExtensionLanguages languages;
    private readonly Dictionary<string, (Uri Uri, IReadOnlyList<Diagnostic> Diagnostics)> entries = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private bool disposed;

    internal DiagnosticCollection(ExtensionLanguages languages, string name)
    {
        this.languages = languages;
        Name = name;
    }

    public string Name { get; }

    public IReadOnlyList<Diagnostic> Get(Uri uri)
    {
        lock (gate)
            return entries.TryGetValue(uri.AbsoluteUri, out var e) ? e.Diagnostics : [];
    }

    public bool Has(Uri uri)
    {
        lock (gate)
            return entries.ContainsKey(uri.AbsoluteUri);
    }

    /// <summary>Replaces the diagnostics of <paramref name="uri"/> (an empty list removes them).</summary>
    public void Set(Uri uri, IReadOnlyList<Diagnostic> diagnostics) => Set([(uri, diagnostics)]);

    public void Set(IReadOnlyList<(Uri Uri, IReadOnlyList<Diagnostic> Diagnostics)> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        List<(Uri, IReadOnlyList<Diagnostic>)> wire = [];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            foreach (var (uri, diagnostics) in batch)
            {
                var copy = diagnostics?.ToArray() ?? [];
                if (copy.Length == 0)
                    entries.Remove(uri.AbsoluteUri);
                else
                    entries[uri.AbsoluteUri] = (uri, copy);
                wire.Add((uri, copy));
            }
        }
        if (wire.Count > 0)
            languages.PublishDiagnostics(Name, wire);
    }

    public void Delete(Uri uri) => Set(uri, []);

    public void Clear()
    {
        lock (gate)
        {
            if (disposed)
                return;
            entries.Clear();
        }
        languages.ClearDiagnostics(Name);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            entries.Clear();
        }
        languages.ClearDiagnostics(Name);
        languages.ReleaseCollection(Name);
    }
}
