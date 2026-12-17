using System.Reflection;
using AwA.Code.Core.Workspace;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Svg;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Loads embedded AwA.Code application icon, transparent brand mark assets,
/// and official third-party editor product logos for the migration import wizard.
/// </summary>
internal static class AppBranding
{
    public const string AppIconResourceName = "AwA.Code.app-icon.png";
    public const string LogoResourceName = "AwA.Code.logo.png";

    private static readonly Lazy<byte[]?> AppIconBytes = new(() => LoadResourceBytes(AppIconResourceName));
    private static readonly Lazy<byte[]?> LogoBytes = new(() => LoadResourceBytes(LogoResourceName));

    private static readonly Lazy<ImageSource?> CachedAppIconSource = new(() =>
        AppIconBytes.Value is { Length: > 0 } bytes
            ? ImageSource.FromBytes(bytes, key: AppIconResourceName)
            : null);

    private static readonly Lazy<ImageSource?> CachedLogoSource = new(() =>
        LogoBytes.Value is { Length: > 0 } bytes
            ? ImageSource.FromBytes(bytes, key: LogoResourceName)
            : null);

    private static readonly Lazy<ImageSource?> CachedVsCodeLogo = new(() => LoadImageSource("AwA.Code.editor-logo.vscode.png"));
    private static readonly Lazy<ImageSource?> CachedCursorLogo = new(() => LoadImageSource("AwA.Code.editor-logo.cursor.png"));
    private static readonly Lazy<ImageSource?> CachedWindsurfLogo = new(() => LoadImageSource("AwA.Code.editor-logo.windsurf.png"));
    private static readonly Lazy<ImageSource?> CachedTraeLogo = new(() => LoadImageSource("AwA.Code.editor-logo.trae.png"));
    private static readonly Lazy<ImageSource?> CachedAntigravityLogo = new(() => LoadImageSource("AwA.Code.editor-logo.antigravity.png"));
    private static readonly Lazy<ImageSource?> CachedKiroLogo = new(() => LoadImageSource("AwA.Code.editor-logo.kiro.png"));

    // Authentic vector SVG marks for additional compatible IDEs without bundled raster icons (lazily parsed on import wizard open).
    private static class EditorLogoSvgs
    {
        internal static readonly SvgDocument VsCodeInsiders = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"28\" height=\"28\" viewBox=\"0 0 28 28\">" +
            "<rect width=\"28\" height=\"28\" rx=\"6\" fill=\"#0f2419\"/>" +
            "<path d=\"M20.4 5.2L11.2 14l9.2 8.8 2.8-1.4V6.6l-2.8-1.4z\" fill=\"#24bfa5\"/>" +
            "<path d=\"M20.4 5.2L8.4 16.5l-2.8-2.1 1.6-1.4L20.4 5.2z\" fill=\"#1aa38b\"/>" +
            "<path d=\"M20.4 22.8L8.4 11.5l-2.8 2.1 1.6 1.4 13.2 7.8z\" fill=\"#3ee0c4\"/>" +
            "</svg>");

        internal static readonly SvgDocument VsCodium = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"28\" height=\"28\" viewBox=\"0 0 28 28\">" +
            "<rect width=\"28\" height=\"28\" rx=\"6\" fill=\"#162a47\"/>" +
            "<path d=\"M18.8 5.5L8.2 14l10.6 8.5 3-1.6V7.1l-3-1.6z\" fill=\"#2f80ed\"/>" +
            "<path d=\"M18.8 9.2L12.6 14l6.2 4.8V9.2z\" fill=\"#66b2ff\"/>" +
            "</svg>");

        internal static readonly SvgDocument Positron = SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"28\" height=\"28\" viewBox=\"0 0 28 28\">" +
            "<rect width=\"28\" height=\"28\" rx=\"6\" fill=\"#1d2438\"/>" +
            "<path d=\"M7 8h8.5a4.5 4.5 0 0 1 0 9H11v4H7V8zm4 3.2v2.6h4.2a1.3 1.3 0 0 0 0-2.6H11z\" fill=\"#4b8bbe\"/>" +
            "<circle cx=\"20\" cy=\"19.5\" r=\"2.6\" fill=\"#f472b6\"/>" +
            "</svg>");
    }

    /// <summary>Cached rounded squircle app icon for UI surfaces.</summary>
    public static ImageSource? AppIconImageSource => CachedAppIconSource.Value;

    /// <summary>Cached transparent brand ribbon logo for in-app UI (TitleBar, WelcomeView, etc.).</summary>
    public static ImageSource? LogoImageSource => CachedLogoSource.Value;

    internal static AwAUI.Graphics.Bitmap? DecodeLogo() =>
        LogoBytes.Value is { Length: > 0 } bytes ? AwAUI.Imaging.PngCodec.Decode(bytes) : null;

    /// <summary>
    /// Returns the embedded real raster product logo for the given <see cref="EditorImportSourceKind"/>,
    /// or <see langword="null"/> if it uses a vector fallback.
    /// </summary>
    public static ImageSource? TryGetEditorLogoImageSource(EditorImportSourceKind kind) => kind switch
    {
        EditorImportSourceKind.VsCode => CachedVsCodeLogo.Value,
        EditorImportSourceKind.Cursor => CachedCursorLogo.Value,
        EditorImportSourceKind.Windsurf => CachedWindsurfLogo.Value,
        EditorImportSourceKind.Trae => CachedTraeLogo.Value,
        EditorImportSourceKind.Antigravity => CachedAntigravityLogo.Value,
        EditorImportSourceKind.Kiro => CachedKiroLogo.Value,
        _ => null,
    };

    /// <summary>
    /// Returns an authentic vector SVG brand logo for additional VS Code-family IDEs.
    /// </summary>
    public static SvgDocument? TryGetEditorLogoSvg(EditorImportSourceKind kind) => kind switch
    {
        EditorImportSourceKind.VsCodeInsiders => EditorLogoSvgs.VsCodeInsiders,
        EditorImportSourceKind.VsCodium => EditorLogoSvgs.VsCodium,
        EditorImportSourceKind.Positron => EditorLogoSvgs.Positron,
        _ => null,
    };

    private static ImageSource? LoadImageSource(string logicalName) =>
        LoadResourceBytes(logicalName) is { Length: > 0 } bytes
            ? ImageSource.FromBytes(bytes, key: logicalName)
            : null;

    /// <summary>
    /// Decodes a fresh <see cref="Bitmap"/> for <see cref="AwAUI.Platform.WindowOptions.Icon"/>
    /// (macOS Dock / miniwindow, Windows titlebar &amp; taskbar, Linux _NET_WM_ICON).
    /// Caller owns the returned bitmap and should dispose it on application shutdown.
    /// </summary>
    public static Bitmap? CreateWindowIconBitmap()
    {
        var bytes = AppIconBytes.Value;
        if (bytes is not { Length: > 0 })
            return null;

        try
        {
            return ImageDecoder.Decode(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? LoadResourceBytes(string logicalName)
    {
        var assembly = typeof(AppBranding).Assembly;
        using var stream = assembly.GetManifestResourceStream(logicalName);
        if (stream is null)
            return null;

        using var ms = new MemoryStream(stream.CanSeek ? (int)stream.Length : 0);
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
