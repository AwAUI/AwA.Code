using AwAUI.WebView;

namespace AwA.Code.Desktop;

/// <summary>A controller serves exactly one document and its extension-provided local roots.</summary>
internal sealed class WebviewResources : WebResourceHandler
{
    private readonly (string Path, StaticFolderResourceHandler Handler)[] folders;
    private readonly string html;
    internal Uri Document { get; }

    public WebviewResources(string handle, string html, IEnumerable<string> roots)
    {
        Document = new Uri($"awaview://wv-{Guid.Parse(handle):D}/index.html");
        this.html = html;
        folders = roots.Where(Path.IsPathFullyQualified).Where(Directory.Exists)
            .Select(Path.GetFullPath).Distinct(StringComparer.Ordinal)
            .Select(root => (root, new StaticFolderResourceHandler(root))).ToArray();
    }

    public override Task<WebResourceResponse?> HandleAsync(WebResourceRequest request, CancellationToken ct)
    {
        var uri = request.Uri;
        if (request.Method != "GET" || uri.Scheme != Document.Scheme || uri.Authority != Document.Authority ||
            uri.UserInfo.Length != 0)
            return Deny();
        if (uri.AbsolutePath == Document.AbsolutePath)
            return Task.FromResult<WebResourceResponse?>(WebResourceResponse.FromText(html, "text/html; charset=utf-8"));
        if (request.IsMainFrame || !uri.AbsolutePath.StartsWith("/file/", StringComparison.Ordinal))
            return Deny();

        var path = Uri.UnescapeDataString(uri.AbsolutePath[5..]);
        if (path.Contains('\\') || path.Contains('\0') || path.StartsWith("//", StringComparison.Ordinal))
            return Deny();
        if (OperatingSystem.IsWindows())
        {
            path = path[1..];
            if (path.Length < 3 || path[1] != ':' || path.AsSpan(2).Contains(':')) return Deny();
        }
        if (!Path.IsPathFullyQualified(path)) return Deny();
        foreach (var (root, handler) in folders)
        {
            var relative = Path.GetRelativePath(root, path);
            if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;
            // The shared handler additionally checks canonical paths and intermediate symlinks.
            var escaped = string.Join('/', relative.Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
            return handler.HandleAsync(new WebResourceRequest(new Uri(Document, "/" + escaped)), ct);
        }
        return Deny();
    }

    private static Task<WebResourceResponse?> Deny() =>
        Task.FromResult<WebResourceResponse?>(WebResourceResponse.FromText("Forbidden", statusCode: 403));
}
