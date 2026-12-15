using System.Text;
using System.Text.Json;
using AwA.Code.Core.Extensions;
using AwAUI.Graphics;
using AwAUI.Svg;
using AwAUI.UI;
using Image = AwAUI.UI.Image;
using Svg = AwAUI.UI.Svg;

namespace AwA.Code.Desktop;

internal sealed record LocalExtensionPackageMetadata(
    string? IconFilePath,
    string? License,
    string? RepositoryUrl,
    string? HomepageUrl,
    string? BugsUrl,
    IReadOnlyList<string> Categories,
    string? ReadmeMarkdown,
    string? ChangelogMarkdown);

internal sealed record CachedExtensionIcon(
    ImageSource? RasterSource,
    SvgDocument? SvgDoc);

/// <summary>
/// Cached VS Code-accurate extension UI icons, local installed extension package metadata reader,
/// and bounded in-memory icon cache (raster &amp; SVG) for the Extensions sidebar and detail tab.
/// 100% reflection-free and Native AOT / Trimming safe.
/// </summary>
internal static class ExtensionVisualAssets
{
    private const int MaxCachedIcons = 96;
    private const int MaxLocalIconBytes = 512 * 1024;
    private const int MaxLocalDocBytes = 192 * 1024;

    private static readonly Lock CacheLock = new();
    // True LRU: hits move to the tail, so icons rendered on every frame (activity bar, visible rows) are never the
    // first evicted when the marketplace scrolls through many others. Each miss is a synchronous disk read + decode.
    private static readonly Dictionary<string, LinkedListNode<(string Key, CachedExtensionIcon? Icon)>> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, CachedExtensionIcon? Icon)> IconLru = new();
    private static readonly Dictionary<string, LocalExtensionPackageMetadata> LocalMetaCache = new(StringComparer.OrdinalIgnoreCase);

    // ---- Crisp cached VS Code-matching SVG icons ----

    public static readonly SvgDocument CloudDownloadIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.35" stroke-linecap="round" stroke-linejoin="round">
          <path d="M4.5 12.2H3.6a2.6 2.6 0 0 1-.2-5.18A3.8 3.8 0 0 1 10.7 5.6a2.7 2.7 0 0 1 1.7 5.2"/>
          <path d="M8 7.6v5.2M6.1 10.9L8 12.8l1.9-1.9"/>
        </svg>
        """);

    public static readonly SvgDocument StarFilledIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" fill="currentColor">
          <path d="M8 1.35l2.06 4.17 4.6.67-3.33 3.25.79 4.58L8 11.86l-4.12 2.16.79-4.58L1.34 6.19l4.6-.67L8 1.35z"/>
        </svg>
        """);

    public static readonly SvgDocument StarOutlineIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linejoin="round">
          <path d="M8 1.7l1.92 3.9 4.3.62-3.11 3.03.73 4.28L8 11.51l-3.84 2.02.73-4.28-3.11-3.03 4.3-.62L8 1.7z"/>
        </svg>
        """);

    public static readonly SvgDocument VerifiedBadgeIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" fill="none">
          <path d="M8 1.2l1.82 1.07 2.1-.1.96 1.88 1.88.96-.1 2.1L15.73 8.93 14.66 10.75l.1 2.1-1.88.96-.96 1.88-2.1-.1L8 16.76l-1.82-1.07-2.1.1-.96-1.88-1.88-.96.1-2.1L.27 8.93l1.07-1.82-.1-2.1 1.88-.96.96-1.88 2.1.1L8 1.2z" transform="scale(0.88) translate(1.05, 0.1)" fill="#3794ff"/>
          <path d="M5.4 8.2l1.8 1.8 3.6-3.9" stroke="#181818" stroke-width="1.65" stroke-linecap="round" stroke-linejoin="round"/>
        </svg>
        """);

    public static readonly SvgDocument DefaultExtensionIcon = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.45" stroke-linecap="round" stroke-linejoin="round">
          <rect x="3" y="13" width="8" height="8" rx="1"/>
          <rect x="3" y="3" width="8" height="8" rx="1"/>
          <rect x="13" y="13" width="8" height="8" rx="1"/>
          <rect x="14.2" y="2.2" width="7.2" height="7.2" rx="1" transform="rotate(12 17.8 5.8)"/>
        </svg>
        """);

    public static bool TryGetCachedIcon(string key, out CachedExtensionIcon? icon)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            icon = null;
            return false;
        }

        lock (CacheLock)
        {
            if (!IconCache.TryGetValue(key, out var node))
            {
                icon = null;
                return false;
            }
            if (node != IconLru.Last)
            {
                IconLru.Remove(node);
                IconLru.AddLast(node);
            }
            icon = node.Value.Icon;
            return true;
        }
    }

    public static CachedExtensionIcon? StoreIconBytes(string key, byte[]? bytes)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        CachedExtensionIcon? parsed = ParseIconBytes(key, bytes);
        lock (CacheLock)
        {
            if (IconCache.TryGetValue(key, out var existing))
            {
                existing.Value = (key, parsed);
                IconLru.Remove(existing);
                IconLru.AddLast(existing);
                return parsed;
            }

            if (IconCache.Count >= MaxCachedIcons && IconLru.First is { } oldest)
            {
                IconLru.RemoveFirst();
                IconCache.Remove(oldest.Value.Key);
            }

            IconCache[key] = IconLru.AddLast((key, parsed));
        }

        return parsed;
    }

    internal static CachedExtensionIcon? GetPackageIcon(string entryDirectory, string relativePath)
    {
        var file = ResolveInsideDirectory(entryDirectory, relativePath);
        if (file is null) return null;
        // A cached general-purpose file icon has not passed the package boundary checks.
        var key = "package:" + file;
        if (TryGetCachedIcon(key, out var cached)) return cached;

        // Installed packages do not contain links. Reject links introduced after installation too.
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entryDirectory));
            for (string? current = file; current is not null; current = Path.GetDirectoryName(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return StoreIconBytes(key, null);
                if (current == root) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return StoreIconBytes(key, null);
        }
        return LoadLocalIcon(key, file);
    }

    public static CachedExtensionIcon? GetOrLoadLocalIcon(string? iconFilePath)
    {
        if (string.IsNullOrWhiteSpace(iconFilePath))
            return null;

        var key = "file:" + iconFilePath;
        return TryGetCachedIcon(key, out var cached) ? cached : LoadLocalIcon(key, iconFilePath);
    }

    private static CachedExtensionIcon? LoadLocalIcon(string key, string iconFilePath)
    {
        try
        {
            if (!File.Exists(iconFilePath))
                return StoreIconBytes(key, null);

            var info = new FileInfo(iconFilePath);
            if (info.Length <= 0 || info.Length > MaxLocalIconBytes)
                return StoreIconBytes(key, null);

            var bytes = File.ReadAllBytes(iconFilePath);
            return StoreIconBytes(key, bytes);
        }
        catch
        {
            return StoreIconBytes(key, null);
        }
    }

    public static Node BuildIconNode(CachedExtensionIcon? cached, int sizePx, string extraClass = "")
    {
        string cls = string.IsNullOrEmpty(extraClass) ? "wb-ext-icon-box" : $"wb-ext-icon-box {extraClass}";
        string boxStyle = $"width:{sizePx}px;height:{sizePx}px;";

        if (cached?.RasterSource is { } raster)
        {
            return new Div
            {
                Class = cls,
                Style = boxStyle,
                Children =
                [
                    new Image
                    {
                        Source = raster,
                        Class = "wb-ext-icon-img",
                        Style = $"width:{sizePx}px;height:{sizePx}px;",
                    },
                ],
            };
        }

        if (cached?.SvgDoc is { } svgDoc)
        {
            int inner = Math.Max(16, sizePx - 2);
            return new Div
            {
                Class = cls,
                Style = boxStyle,
                Children =
                [
                    new Svg(svgDoc)
                    {
                        Style = $"width:{inner}px;height:{inner}px;pointer-events:none;",
                    },
                ],
            };
        }

        int fallbackSvgSize = sizePx >= 80 ? 52 : 24;
        return new Div
        {
            Class = $"{cls} wb-ext-icon-fallback",
            Style = boxStyle,
            Children =
            [
                new Svg(DefaultExtensionIcon)
                {
                    Style = $"width:{fallbackSvgSize}px;height:{fallbackSvgSize}px;pointer-events:none;",
                },
            ],
        };
    }

    public static LocalExtensionPackageMetadata GetOrLoadLocalMetadata(InstalledExtensionDescriptor ext)
    {
        var cacheKey = $"{ext.ExtensionId}|{ext.Version}|{ext.EntryDirectory}";
        lock (CacheLock)
        {
            if (LocalMetaCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        var loaded = ReadLocalMetadataFromDisk(ext.EntryDirectory);
        lock (CacheLock)
        {
            if (LocalMetaCache.Count >= 128)
                LocalMetaCache.Clear();
            LocalMetaCache[cacheKey] = loaded;
        }

        return loaded;
    }

    public static void TrimMemory()
    {
        lock (CacheLock)
        {
            IconCache.Clear();
            IconLru.Clear();
            LocalMetaCache.Clear();
        }
    }

    private static CachedExtensionIcon? ParseIconBytes(string key, byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return null;

        try
        {
            if (LooksLikeSvg(bytes))
            {
                var svgText = Encoding.UTF8.GetString(bytes);
                var doc = SvgDocument.Parse(svgText);
                return new CachedExtensionIcon(null, doc);
            }

            if (LooksLikeRasterImage(bytes))
            {
                var src = ImageSource.FromBytes(bytes, key: key);
                return new CachedExtensionIcon(src, null);
            }
        }
        catch
        {
            // Malformed or unsupported image format; fall back to crisp vector placeholder.
        }

        return null;
    }

    private static bool LooksLikeSvg(byte[] bytes)
    {
        int i = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            i = 3;
        while (i < bytes.Length && bytes[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            i++;
        if (i >= bytes.Length || bytes[i] != (byte)'<')
            return false;

        int previewLen = Math.Min(bytes.Length - i, 256);
        var head = Encoding.ASCII.GetString(bytes, i, previewLen);
        return head.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeRasterImage(byte[] bytes)
    {
        if (bytes.Length < 8)
            return false;

        // PNG
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return true;
        // JPEG
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return true;
        // GIF
        if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
            return true;
        // WEBP
        if (bytes.Length >= 12 &&
            bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return true;
        // BMP
        if (bytes[0] == 0x42 && bytes[1] == 0x4D)
            return true;

        return false;
    }

    private static LocalExtensionPackageMetadata ReadLocalMetadataFromDisk(string entryDirectory)
    {
        string? iconFilePath = null;
        string? license = null;
        string? repositoryUrl = null;
        string? homepageUrl = null;
        string? bugsUrl = null;
        var categories = new List<string>();

        try
        {
            var pkgPath = Path.Combine(entryDirectory, "package.json");
            if (File.Exists(pkgPath))
            {
                var bytes = File.ReadAllBytes(pkgPath);
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (TryReadString(root, "icon", out var relIcon))
                    {
                        var fullIcon = ResolveInsideDirectory(entryDirectory, relIcon!);
                        if (fullIcon is not null && File.Exists(fullIcon))
                            iconFilePath = fullIcon;
                    }

                    if (TryReadString(root, "license", out var lic))
                        license = lic;

                    if (TryReadString(root, "homepage", out var home))
                        homepageUrl = home;

                    if (root.TryGetProperty("repository", out var repoProp))
                    {
                        if (repoProp.ValueKind == JsonValueKind.String)
                            repositoryUrl = repoProp.GetString();
                        else if (repoProp.ValueKind == JsonValueKind.Object && TryReadString(repoProp, "url", out var repoUrl))
                            repositoryUrl = repoUrl;
                    }

                    if (root.TryGetProperty("bugs", out var bugsProp))
                    {
                        if (bugsProp.ValueKind == JsonValueKind.String)
                            bugsUrl = bugsProp.GetString();
                        else if (bugsProp.ValueKind == JsonValueKind.Object && TryReadString(bugsProp, "url", out var bUrl))
                            bugsUrl = bUrl;
                    }

                    if (root.TryGetProperty("categories", out var catProp) && catProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in catProp.EnumerateArray())
                        {
                            if (el.ValueKind == JsonValueKind.String)
                            {
                                var s = el.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(s))
                                    categories.Add(s);
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Best-effort metadata read.
        }

        var readme = TryReadFirstExistingTextFile(entryDirectory, ["README.md", "readme.md", "Readme.md", "README.MD", "README"]);
        var changelog = TryReadFirstExistingTextFile(entryDirectory, ["CHANGELOG.md", "changelog.md", "Changelog.md", "CHANGELOG.MD", "HISTORY.md"]);

        return new LocalExtensionPackageMetadata(
            IconFilePath: iconFilePath,
            License: license,
            RepositoryUrl: NormalizeGitUrl(repositoryUrl),
            HomepageUrl: homepageUrl,
            BugsUrl: bugsUrl,
            Categories: categories,
            ReadmeMarkdown: readme,
            ChangelogMarkdown: changelog);
    }

    private static string? TryReadFirstExistingTextFile(string directory, string[] candidates)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            try
            {
                var full = Path.Combine(directory, candidates[i]);
                if (!File.Exists(full))
                    continue;
                var info = new FileInfo(full);
                if (info.Length <= 0)
                    continue;
                if (info.Length <= MaxLocalDocBytes)
                    return File.ReadAllText(full, Encoding.UTF8);

                using var fs = File.OpenRead(full);
                var buf = new byte[MaxLocalDocBytes];
                int read = fs.Read(buf, 0, buf.Length);
                return Encoding.UTF8.GetString(buf, 0, read) + "\n…";
            }
            catch
            {
                // Continue trying next candidate.
            }
        }

        return null;
    }

    private static string? ResolveInsideDirectory(string rootDirectory, string relativePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) || relativePath.Contains(':'))
                return null;
            var fullRoot = Path.GetFullPath(rootDirectory);
            var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('\\', '/')));
            return candidate.StartsWith(prefix, StringComparison.Ordinal) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadString(JsonElement obj, string name, out string? value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s))
            {
                value = s;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string? NormalizeGitUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("git+", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[4..];
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
            trimmed = trimmed[..^4];
        return trimmed;
    }
}
