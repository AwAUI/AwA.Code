using System.Reflection;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.UI;

namespace AwA.Code.Desktop;

/// <summary>
/// Loads embedded AwA.Code application icon and transparent brand mark assets.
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

    /// <summary>Cached rounded squircle app icon for UI surfaces.</summary>
    public static ImageSource? AppIconImageSource => CachedAppIconSource.Value;

    /// <summary>Cached transparent brand ribbon logo for in-app UI (TitleBar, WelcomeView, etc.).</summary>
    public static ImageSource? LogoImageSource => CachedLogoSource.Value;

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
