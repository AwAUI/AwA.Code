using AwA.Arc;

namespace AwA.Code.Desktop.LanguageFeatures;

/// <summary>
/// Manages per-<see cref="EditorSession"/> local language feature registrations (offline completion)
/// strictly tied to the shared <see cref="EditorDocument"/> lifetime rather than individual views.
/// Disposing a single split view never unregisters document-level local completion or LSP bindings.
/// </summary>
internal sealed class DocumentLanguageFeatureHost : IDisposable
{
    private IDisposable? localCompletionRegistration;
    private bool disposed;

    public DocumentLanguageFeatureHost(EditorDocument buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (!buffer.IsDisposed)
        {
            localCompletionRegistration = buffer.RegisterCompletionProvider(LocalCompletionProvider.Instance);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var reg = Interlocked.Exchange(ref localCompletionRegistration, null);
        try
        {
            reg?.Dispose();
        }
        catch
        {
            // Ignore disposal races when the document model is already tearing down.
        }
    }
}
