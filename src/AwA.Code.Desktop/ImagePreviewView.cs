using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Foundation;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.Threading;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal sealed record ImagePreviewDescriptor(
    string FilePath,
    string FileName,
    long ByteLength,
    string FormatLabel,
    bool IsSvg,
    string? SvgSourceText);

internal sealed record BinaryPlaceholderDescriptor(
    string FilePath,
    string FileName,
    long ByteLength,
    string Reason);

internal readonly record struct ImagePreviewLoadingState;

internal readonly record struct RasterPreviewPayload(
    ImageSource Source,
    int PixelWidth,
    int PixelHeight);

internal readonly record struct SvgPreviewPayload(
    SvgDocument Document,
    double IntrinsicWidth,
    double IntrinsicHeight);

internal readonly record struct PreviewErrorPayload(string Message);

/// <summary>
/// Zero-boxing C# 15 union representing the decoded state of <see cref="ImagePreviewView"/>.
/// </summary>
[Union]
internal readonly struct ImagePreviewLoadResult : IUnion
{
    private const byte TagNone = 0;
    private const byte TagLoading = 1;
    private const byte TagRaster = 2;
    private const byte TagSvg = 3;
    private const byte TagError = 4;

    private readonly byte tag;
    private readonly RasterPreviewPayload raster;
    private readonly SvgPreviewPayload svg;
    private readonly PreviewErrorPayload error;

    public ImagePreviewLoadResult(ImagePreviewLoadingState _)
    {
        tag = TagLoading;
        raster = default;
        svg = default;
        error = default;
    }

    public ImagePreviewLoadResult(RasterPreviewPayload payload)
    {
        tag = TagRaster;
        raster = payload;
        svg = default;
        error = default;
    }

    public ImagePreviewLoadResult(SvgPreviewPayload payload)
    {
        tag = TagSvg;
        raster = default;
        svg = payload;
        error = default;
    }

    public ImagePreviewLoadResult(PreviewErrorPayload payload)
    {
        tag = TagError;
        raster = default;
        svg = default;
        error = payload;
    }

    public object? Value => tag switch
    {
        TagLoading => default(ImagePreviewLoadingState),
        TagRaster => raster,
        TagSvg => svg,
        TagError => error,
        _ => null,
    };

    public bool HasValue => tag != TagNone;

    public bool TryGetValue(out ImagePreviewLoadingState value)
    {
        value = default;
        return tag == TagLoading;
    }

    public bool TryGetValue(out RasterPreviewPayload value)
    {
        value = raster;
        return tag == TagRaster;
    }

    public bool TryGetValue(out SvgPreviewPayload value)
    {
        value = svg;
        return tag == TagSvg;
    }

    public bool TryGetValue(out PreviewErrorPayload value)
    {
        value = error;
        return tag == TagError;
    }
}

internal readonly record struct PreviewSurfacePalette(
    string SurfaceBg,
    string ToolbarBg,
    string Border,
    string SubtleBorder,
    string Text,
    string HeadingText,
    string MutedText,
    string ButtonBg,
    string ButtonBorder,
    string ButtonText,
    string PrimaryButtonBg,
    string PrimaryButtonText,
    string CardBg,
    string CheckerLight,
    string CheckerDark,
    string AccentText,
    string ErrorText)
{
    public static readonly PreviewSurfacePalette DarkModern = new(
        SurfaceBg: "#1f1f1f",
        ToolbarBg: "#181818",
        Border: "#2b2b2b",
        SubtleBorder: "#3c3c3c",
        Text: "#cccccc",
        HeadingText: "#e6e6e6",
        MutedText: "#9d9d9d",
        ButtonBg: "#2d2d30",
        ButtonBorder: "#3e3e42",
        ButtonText: "#e0e0e0",
        PrimaryButtonBg: "#0078d4",
        PrimaryButtonText: "#ffffff",
        CardBg: "#252526",
        CheckerLight: "#2d2d30",
        CheckerDark: "#232326",
        AccentText: "#3794ff",
        ErrorText: "#f48771");

    public static readonly PreviewSurfacePalette LightModern = new(
        SurfaceBg: "#f3f3f3",
        ToolbarBg: "#f8f8f8",
        Border: "#e5e5e5",
        SubtleBorder: "#d4d4d4",
        Text: "#24292f",
        HeadingText: "#1f2328",
        MutedText: "#57606a",
        ButtonBg: "#ffffff",
        ButtonBorder: "#d0d7de",
        ButtonText: "#24292f",
        PrimaryButtonBg: "#0078d4",
        PrimaryButtonText: "#ffffff",
        CardBg: "#ffffff",
        CheckerLight: "#ffffff",
        CheckerDark: "#e6e6e6",
        AccentText: "#0969da",
        ErrorText: "#cf222e");

    public static PreviewSurfacePalette Resolve(bool isDarkTheme) =>
        isDarkTheme ? DarkModern : LightModern;
}

internal static class PreviewFormatting
{
    private static readonly FrozenSet<string> ArchiveExtensions =
        new[] { ".zip", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".7z", ".rar", ".nupkg", ".vsix", ".jar", ".war" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> ArchiveExtensionsLookup =
        ArchiveExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> BinaryExecutableExtensions =
        new[] { ".dll", ".exe", ".so", ".dylib", ".pdb", ".wasm", ".bin", ".obj", ".o", ".a", ".lib" }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> BinaryExecutableExtensionsLookup =
        BinaryExecutableExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

    public static string FormatByteSize(long byteLength)
    {
        if (byteLength < 0)
            return "0 B";
        if (byteLength < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{byteLength} B");
        if (byteLength < 1024L * 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{byteLength / 1024.0:0.#} KB");
        if (byteLength < 1024L * 1024L * 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{byteLength / (1024.0 * 1024.0):0.##} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{byteLength / (1024.0 * 1024.0 * 1024.0):0.##} GB");
    }

    public static SvgDocument SelectBinaryIcon(string fileName)
    {
        var ext = Path.GetExtension(fileName.AsSpan());
        if (!ext.IsEmpty)
        {
            if (ArchiveExtensionsLookup.Contains(ext))
                return ArcIcons.Archive;
            if (BinaryExecutableExtensionsLookup.Contains(ext))
                return ArcIcons.Box;
        }
        return ArcIcons.File;
    }
}

/// <summary>
/// Reflection-free, Native AOT safe VS Code-style image and SVG previewer component.
/// Decodes raster bitmaps off-UI with strict pixel/size limits and deterministically disposes
/// owned <see cref="Bitmap"/> instances on unmount or cancellation.
/// </summary>
internal sealed partial class ImagePreviewView : Component
{
    internal const string FitToWindowSettingKey = "workbench.imagePreview.defaultFitToWindow";

    private const double MinZoom = 0.1;
    private const double MaxZoom = 8.0;
    private const long MaxPreviewFileBytes = 64L * 1024L * 1024L;
    private const long MaxPreviewPixels = 64_000_000L;

    private static readonly double[] ZoomSteps = [0.1, 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0, 4.0, 6.0, 8.0];
    private static readonly Lock MountedInstancesGate = new();
    private static readonly HashSet<ImagePreviewView> MountedInstances = [with(ReferenceEqualityComparer.Instance)];
    private static readonly Lock PreferenceGate = new();
    private static readonly Dictionary<string, bool> FitToWindowPreferenceByProfile = new(Documents.PathComparer);
    private static int sharedDefaultFitToWindow = 1;
    private static long svgParseCountForTesting;

    private readonly Workbench? owner;
    private ImagePreviewDescriptor descriptor;
    private ImagePreviewDescriptor? loadedDescriptor;
    private bool isDarkTheme;
    private Action? onOpenSvgSource;
    private Action? onRevealInOs;
    private Action? onOpenInSystem;

    private readonly State<double> zoom = new(1.0);
    private readonly State<bool> fitToWindow;
    private readonly State<ImagePreviewLoadResult> loadState;
    private readonly Ref<Element> viewportRef = new();

    private Bitmap? ownedBitmap;
    private CancellationTokenSource? loadCts;
    private long loadGeneration;
    private int unmounted = 1;
    private bool needsReloadOnMount;

    private string T(string key, params ReadOnlySpan<object?> args) => owner?.L(key, args) ?? key;

    public ImagePreviewView(
        ImagePreviewDescriptor descriptor,
        bool isDarkTheme,
        Action? onOpenSvgSource = null,
        Action? onRevealInOs = null,
        Action? onOpenInSystem = null)
        : this(null, descriptor, isDarkTheme, onOpenSvgSource, onRevealInOs, onOpenInSystem)
    {
    }

    public ImagePreviewView(
        Workbench? owner,
        ImagePreviewDescriptor descriptor,
        bool isDarkTheme,
        Action? onOpenSvgSource = null,
        Action? onRevealInOs = null,
        Action? onOpenInSystem = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        this.owner = owner;
        this.descriptor = descriptor;
        this.isDarkTheme = isDarkTheme;
        this.onOpenSvgSource = onOpenSvgSource;
        this.onRevealInOs = onRevealInOs;
        this.onOpenInSystem = onOpenInSystem;

        fitToWindow = new(ResolveInitialFitToWindow(owner));

        // Defer SVG parsing and raster decoding strictly until OnMount / AdoptProps so parent rebuilds stay allocation-light.
        loadState = new(new ImagePreviewLoadingState());
    }

    internal static long SvgParseCountForTesting => Interlocked.Read(ref svgParseCountForTesting);
    internal double CurrentZoom => zoom.Peek();
    internal bool IsFitToWindow => fitToWindow.Peek();
    internal string FilePath => descriptor.FilePath;
    internal bool HasOwnedBitmap => ownedBitmap is not null;
    internal ImagePreviewLoadResult CurrentLoadStateForTesting => loadState.Peek();
    internal bool CheckPropsEqualForTesting(Component other) => PropsEqual(other);

    internal static void ResetInMemoryPreferencesForTesting()
    {
        Volatile.Write(ref sharedDefaultFitToWindow, 1);
        lock (PreferenceGate)
            FitToWindowPreferenceByProfile.Clear();
    }

    private static string? NormalizeProfileKey(Workbench? owner)
    {
        var dir = owner?.ProfileDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)); }
        catch { return dir; }
    }

    internal static bool ResolveInitialFitToWindow(Workbench? owner)
    {
        if (owner is null)
            return Volatile.Read(ref sharedDefaultFitToWindow) != 0;

        var profileKey = NormalizeProfileKey(owner);
        if (profileKey is not null)
        {
            lock (PreferenceGate)
            {
                if (FitToWindowPreferenceByProfile.TryGetValue(profileKey, out var cached))
                    return cached;
            }
        }

        return owner.ConfigurationSnapshot.Get<bool>(FitToWindowSettingKey, fallback: true);
    }

    private void RememberFitToWindowPreference(bool fit)
    {
        Volatile.Write(ref sharedDefaultFitToWindow, fit ? 1 : 0);
        if (owner is null)
            return;

        var profileKey = NormalizeProfileKey(owner);
        if (profileKey is not null)
        {
            lock (PreferenceGate)
                FitToWindowPreferenceByProfile[profileKey] = fit;
        }

        owner.PersistImagePreviewFitToWindowPreferenceOnUi(fit);
    }

    /// <summary>
    /// Releases any decoded raster bitmap held by this view while hidden and resets <see cref="loadState"/>
    /// to loading so no disposed <see cref="ImageSource"/> can ever be rendered; re-showing reloads automatically.
    /// </summary>
    public void TrimHiddenBitmap() => _ = TryTrimHiddenBitmap();

    internal bool TryTrimHiddenBitmap()
    {
        bool hadBitmap = ownedBitmap is not null;
        bool hadLoadedRaster = loadState.Peek() is RasterPreviewPayload;
        if (!hadBitmap && !hadLoadedRaster)
            return false;

        CancelActiveLoad();
        DisposeOwnedBitmap();
        loadedDescriptor = null;
        needsReloadOnMount = true;
        if (loadState.Peek() is not ImagePreviewLoadingState)
            loadState.Value = new ImagePreviewLoadingState();
        return true;
    }

    internal void ReloadIfTrimmedOnUi()
    {
        if (Volatile.Read(ref unmounted) != 0)
            return;

        if (needsReloadOnMount || loadState.Peek() is ImagePreviewLoadingState || !Equals(loadedDescriptor, descriptor))
        {
            needsReloadOnMount = false;
            StartLoadForCurrentDescriptorOnUi();
        }
    }

    internal static int TrimHiddenBitmaps(IReadOnlySet<string>? visibleImagePaths)
    {
        ImagePreviewView[] snapshot;
        lock (MountedInstancesGate)
        {
            if (MountedInstances.Count == 0)
                return 0;
            snapshot = [.. MountedInstances];
        }

        int trimmed = 0;
        for (int i = 0; i < snapshot.Length; i++)
        {
            var view = snapshot[i];
            if (Volatile.Read(ref view.unmounted) != 0)
                continue;

            bool isVisible = visibleImagePaths is not null && visibleImagePaths.Contains(view.descriptor.FilePath);
            if (isVisible)
            {
                view.ReloadIfTrimmedOnUi();
            }
            else if (view.TryTrimHiddenBitmap())
            {
                trimmed++;
            }
        }
        return trimmed;
    }

    internal static void EnsureVisibleBitmapsLoadedOnUi(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        ImagePreviewView[] snapshot;
        lock (MountedInstancesGate)
        {
            if (MountedInstances.Count == 0)
                return;
            snapshot = [.. MountedInstances];
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            var view = snapshot[i];
            if (Volatile.Read(ref view.unmounted) == 0 &&
                Documents.PathComparer.Equals(view.descriptor.FilePath, filePath))
            {
                view.ReloadIfTrimmedOnUi();
            }
        }
    }

    private static void RegisterMountedInstance(ImagePreviewView view)
    {
        lock (MountedInstancesGate)
            MountedInstances.Add(view);
    }

    private static void UnregisterMountedInstance(ImagePreviewView view)
    {
        lock (MountedInstancesGate)
            MountedInstances.Remove(view);
    }

    protected override bool PropsEqual(Component other)
    {
        if (other is not ImagePreviewView next ||
            !Equals(descriptor, next.descriptor) ||
            isDarkTheme != next.isDarkTheme ||
            (onOpenSvgSource is not null) != (next.onOpenSvgSource is not null) ||
            (onRevealInOs is not null) != (next.onRevealInOs is not null) ||
            (onOpenInSystem is not null) != (next.onOpenInSystem is not null))
        {
            return false;
        }

        // Refresh action delegates in place so skipped re-renders never invoke stale closures.
        onOpenSvgSource = next.onOpenSvgSource;
        onRevealInOs = next.onRevealInOs;
        onOpenInSystem = next.onOpenInSystem;
        return true;
    }

    protected override bool CanAdoptProps(Component other) =>
        other is ImagePreviewView next &&
        string.Equals(descriptor.FilePath, next.descriptor.FilePath, StringComparison.Ordinal) &&
        descriptor.IsSvg == next.descriptor.IsSvg &&
        descriptor.ByteLength == next.descriptor.ByteLength &&
        string.Equals(descriptor.SvgSourceText, next.descriptor.SvgSourceText, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var next = (ImagePreviewView)other;
        bool descriptorChanged = !Equals(descriptor, next.descriptor);
        descriptor = next.descriptor;
        isDarkTheme = next.isDarkTheme;
        onOpenSvgSource = next.onOpenSvgSource;
        onRevealInOs = next.onRevealInOs;
        onOpenInSystem = next.onOpenInSystem;

        if (Volatile.Read(ref unmounted) == 0 && (descriptorChanged || !Equals(loadedDescriptor, descriptor)))
        {
            needsReloadOnMount = false;
            StartLoadForCurrentDescriptorOnUi();
        }
    }

    protected override void OnMount()
    {
        Volatile.Write(ref unmounted, 0);
        RegisterMountedInstance(this);

        if (needsReloadOnMount || loadState.Peek() is ImagePreviewLoadingState || !Equals(loadedDescriptor, descriptor))
        {
            needsReloadOnMount = false;
            StartLoadForCurrentDescriptorOnUi();
        }
    }

    protected override void OnUnmount()
    {
        Volatile.Write(ref unmounted, 1);
        UnregisterMountedInstance(this);
        CancelActiveLoad();
        DisposeOwnedBitmap();
        loadedDescriptor = null;
        needsReloadOnMount = true;
        if (loadState.Peek() is not ImagePreviewLoadingState)
            loadState.Value = new ImagePreviewLoadingState();
    }

    private void StartLoadForCurrentDescriptorOnUi()
    {
        var currentDesc = descriptor;
        if (currentDesc.IsSvg && currentDesc.SvgSourceText is not null)
        {
            CancelActiveLoad();
            DisposeOwnedBitmap();
            loadedDescriptor = currentDesc;
            var parsed = ParseSvgTextSafe(currentDesc.SvgSourceText);
            loadState.Value = parsed;
            if (fitToWindow.Peek())
                ApplyFitZoomIfPossibleOnUi(parsed);
            return;
        }

        loadedDescriptor = currentDesc;
        StartAsyncLoadOnUi();
    }

    private ImagePreviewLoadResult ParseSvgTextSafe(string svgText)
    {
        Interlocked.Increment(ref svgParseCountForTesting);
        try
        {
            var doc = SvgDocument.Parse(svgText);
            return new SvgPreviewPayload(doc, doc.IntrinsicSize.Width, doc.IntrinsicSize.Height);
        }
        catch (Exception ex)
        {
            return new PreviewErrorPayload(T("image.svgParseFailed", ex.Message));
        }
    }

    private ImagePreviewLoadResult ParseSvgBytesSafe(byte[] bytes)
    {
        Interlocked.Increment(ref svgParseCountForTesting);
        try
        {
            var doc = SvgDocument.Parse(bytes);
            return new SvgPreviewPayload(doc, doc.IntrinsicSize.Width, doc.IntrinsicSize.Height);
        }
        catch (Exception ex)
        {
            return new PreviewErrorPayload(T("image.svgParseFailed", ex.Message));
        }
    }

    private void StartAsyncLoadOnUi()
    {
        CancelActiveLoad();

        var snapshot = descriptor;
        long expectedGen = Interlocked.Increment(ref loadGeneration);
        var cts = new CancellationTokenSource();
        loadCts = cts;
        var token = cts.Token;
        IDispatcher? uiDispatcher = Root?.Host?.Dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;

        _ = Task.Run(() =>
        {
            if (token.IsCancellationRequested || Volatile.Read(ref unmounted) != 0)
                return;

            Bitmap? decodedBitmap = null;
            ImagePreviewLoadResult result;

            try
            {
                if (string.IsNullOrWhiteSpace(snapshot.FilePath) || !File.Exists(snapshot.FilePath))
                {
                    result = new PreviewErrorPayload(T("image.notFound"));
                }
                else
                {
                    var info = new FileInfo(snapshot.FilePath);
                    if (info.Length > MaxPreviewFileBytes)
                    {
                        result = new PreviewErrorPayload(
                            T("image.tooLarge", PreviewFormatting.FormatByteSize(info.Length)));
                    }
                    else
                    {
                        var bytes = File.ReadAllBytes(snapshot.FilePath);
                        token.ThrowIfCancellationRequested();

                        if (snapshot.IsSvg)
                        {
                            result = ParseSvgBytesSafe(bytes);
                        }
                        else
                        {
                            decodedBitmap = ImageDecoder.Decode(bytes, MaxPreviewPixels);
                            if (token.IsCancellationRequested ||
                                Volatile.Read(ref unmounted) != 0 ||
                                Volatile.Read(ref loadGeneration) != expectedGen)
                            {
                                decodedBitmap.Dispose();
                                return;
                            }

                            var source = ImageSource.FromBitmap(decodedBitmap);
                            result = new RasterPreviewPayload(source, decodedBitmap.Width, decodedBitmap.Height);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                decodedBitmap?.Dispose();
                return;
            }
            catch (Exception ex)
            {
                decodedBitmap?.Dispose();
                decodedBitmap = null;
                result = new PreviewErrorPayload(T("image.decodeFailed", ex.Message));
            }

            if (token.IsCancellationRequested ||
                Volatile.Read(ref unmounted) != 0 ||
                Volatile.Read(ref loadGeneration) != expectedGen)
            {
                decodedBitmap?.Dispose();
                return;
            }

            void ApplyResult()
            {
                if (token.IsCancellationRequested ||
                    Volatile.Read(ref unmounted) != 0 ||
                    Volatile.Read(ref loadGeneration) != expectedGen)
                {
                    decodedBitmap?.Dispose();
                    return;
                }

                DisposeOwnedBitmap();
                ownedBitmap = decodedBitmap;
                loadState.Value = result;
                if (fitToWindow.Peek())
                    ApplyFitZoomIfPossibleOnUi(result);
            }

            if (uiDispatcher is not null && !uiDispatcher.CheckAccess())
                uiDispatcher.Post(ApplyResult);
            else
                ApplyResult();
        }, token);
    }

    private void CancelActiveLoad()
    {
        Interlocked.Increment(ref loadGeneration);
        var prev = loadCts;
        loadCts = null;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private void DisposeOwnedBitmap()
    {
        var bmp = ownedBitmap;
        ownedBitmap = null;
        bmp?.Dispose();
    }

    private void ZoomOutOnUi()
    {
        double current = zoom.Peek();
        double next = MinZoom;
        for (int i = ZoomSteps.Length - 1; i >= 0; i--)
        {
            if (ZoomSteps[i] < current - 0.001)
            {
                next = ZoomSteps[i];
                break;
            }
        }
        fitToWindow.Value = false;
        RememberFitToWindowPreference(false);
        zoom.Value = Math.Clamp(next, MinZoom, MaxZoom);
    }

    private void ZoomInOnUi()
    {
        double current = zoom.Peek();
        double next = MaxZoom;
        for (int i = 0; i < ZoomSteps.Length; i++)
        {
            if (ZoomSteps[i] > current + 0.001)
            {
                next = ZoomSteps[i];
                break;
            }
        }
        fitToWindow.Value = false;
        RememberFitToWindowPreference(false);
        zoom.Value = Math.Clamp(next, MinZoom, MaxZoom);
    }

    private void ResetZoomOnUi()
    {
        fitToWindow.Value = false;
        RememberFitToWindowPreference(false);
        zoom.Value = 1.0;
    }

    private void FitToWindowOnUi()
    {
        fitToWindow.Value = true;
        RememberFitToWindowPreference(true);
        ApplyFitZoomIfPossibleOnUi(loadState.Peek());
    }

    private void ApplyFitZoomIfPossibleOnUi(ImagePreviewLoadResult state)
    {
        if (TryGetNaturalDimensions(state, out double naturalW, out double naturalH) &&
            naturalW > 0 && naturalH > 0 &&
            viewportRef.Current is { IsAttached: true } viewportEl)
        {
            var rect = viewportEl.GetBoundingClientRect();
            if (rect.Width > 1.0 && rect.Height > 1.0)
            {
                double availW = Math.Max(32.0, rect.Width - 48.0);
                double availH = Math.Max(32.0, rect.Height - 48.0);
                double fitScale = Math.Min(availW / naturalW, availH / naturalH);
                double clamped = Math.Clamp(Math.Round(fitScale, 2), MinZoom, MaxZoom);
                if (Math.Abs(zoom.Peek() - clamped) > 0.001)
                    zoom.Value = clamped;
            }
        }
    }

    private void HandleCanvasWheelOnUi(WheelEvent e)
    {
        if ((e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0)
            return;
        if (Math.Abs(e.DeltaY) < 0.01f)
            return;

        e.PreventDefault();
        if (e.DeltaY < 0)
            ZoomInOnUi();
        else
            ZoomOutOnUi();
    }

    internal static bool TryGetNaturalDimensions(ImagePreviewLoadResult state, out double width, out double height)
    {
        // Avoid the invalid IL generated for guarded union cases by the .NET 11.0.100 compiler.
        if (state.TryGetValue(out RasterPreviewPayload raster) && raster.PixelWidth > 0 && raster.PixelHeight > 0)
        {
            width = raster.PixelWidth;
            height = raster.PixelHeight;
            return true;
        }

        if (state.TryGetValue(out SvgPreviewPayload svg) && svg.IntrinsicWidth > 0 && svg.IntrinsicHeight > 0)
        {
            width = svg.IntrinsicWidth;
            height = svg.IntrinsicHeight;
            return true;
        }

        width = 0;
        height = 0;
        return false;
    }

    private string BuildMetaText(ImagePreviewLoadResult state)
    {
        var format = string.IsNullOrWhiteSpace(descriptor.FormatLabel)
            ? ResolveFallbackFormatLabel(descriptor.FileName)
            : descriptor.FormatLabel;
        var sizeText = PreviewFormatting.FormatByteSize(descriptor.ByteLength);

        return state switch
        {
            RasterPreviewPayload r when r.PixelWidth > 0 && r.PixelHeight > 0 =>
                string.Create(CultureInfo.InvariantCulture, $"{format} · {r.PixelWidth} × {r.PixelHeight} px · {sizeText}"),
            SvgPreviewPayload s when s.IntrinsicWidth > 0 && s.IntrinsicHeight > 0 =>
                string.Create(CultureInfo.InvariantCulture, $"{format} · {Math.Round(s.IntrinsicWidth):0} × {Math.Round(s.IntrinsicHeight):0} px · {sizeText}"),
            ImagePreviewLoadingState or PreviewErrorPayload or RasterPreviewPayload or SvgPreviewPayload or null =>
                string.Create(CultureInfo.InvariantCulture, $"{format} · {sizeText}"),
        };
    }

    private static string ResolveFallbackFormatLabel(string fileName)
    {
        var ext = Path.GetExtension(fileName.AsSpan());
        if (ext.Length <= 1)
            return "IMAGE";
        return ext[1..].ToString().ToUpperInvariant();
    }

    protected override Node Build()
    {
        var currentZoom = Math.Clamp(zoom.Value, MinZoom, MaxZoom);
        var isFit = fitToWindow.Value;
        var state = loadState.Value;
        var palette = PreviewSurfacePalette.Resolve(isDarkTheme);

        UseEffect(() =>
        {
            if (isFit)
                ApplyFitZoomIfPossibleOnUi(state);
            return null;
        }, isFit, state);

        var zoomLabelText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(currentZoom * 100.0):0}%");
        var metaText = BuildMetaText(state);

        var toolbar = BuildToolbar(palette, currentZoom, isFit, zoomLabelText, metaText);
        var canvas = BuildCanvas(palette, state, currentZoom, isFit);

        var root = new Div
        {
            Style = $"display:flex;flex-direction:column;width:100%;height:100%;min-width:0;min-height:0;overflow:hidden;background-color:{palette.SurfaceBg};color:{palette.Text};",
            Children = [toolbar, canvas],
        };
        root.Attributes["data-slot"] = "image-preview-view";
        root.Attributes["data-file-path"] = descriptor.FilePath;
        root.Attributes["data-format"] = descriptor.FormatLabel;
        root.Attributes["data-theme"] = isDarkTheme ? "dark" : "light";
        root.Attributes["data-fit-to-window"] = isFit ? "true" : "false";
        return root;
    }

    private void InvokeOpenSvgSourceOnUi() => onOpenSvgSource?.Invoke();
    private void InvokeRevealInOsOnUi() => onRevealInOs?.Invoke();
    private void InvokeOpenInSystemOnUi() => onOpenInSystem?.Invoke();

    private Node BuildToolbar(
        PreviewSurfacePalette palette,
        double currentZoom,
        bool isFit,
        string zoomLabelText,
        string metaText)
    {
        var leftChildren = new NodeList();

        var zoomOutBtn = BuildToolbarButton(
            slot: "image-preview-zoom-out",
            label: "−",
            title: T("image.zoomOut"),
            icon: null,
            palette: palette,
            isActive: false,
            disabled: currentZoom <= MinZoom + 0.001,
            onClick: ZoomOutOnUi);
        leftChildren.Add(zoomOutBtn);

        bool isActualSizeActive = !isFit && Math.Abs(currentZoom - 1.0) < 0.005;
        var zoomResetBtn = BuildToolbarButton(
            slot: "image-preview-zoom-label",
            label: zoomLabelText,
            title: T("image.resetZoom"),
            icon: null,
            palette: palette,
            isActive: isActualSizeActive,
            disabled: false,
            onClick: ResetZoomOnUi);
        zoomResetBtn.Attributes["aria-label"] = "100%";
        zoomResetBtn.Style = isActualSizeActive
            ? $"display:flex;flex-direction:row;align-items:center;justify-content:center;gap:4px;min-width:48px;height:24px;padding:0 8px;border-radius:4px;cursor:pointer;background-color:{palette.PrimaryButtonBg};border:1px solid {palette.PrimaryButtonBg};color:{palette.PrimaryButtonText};font-size:11.5px;font-weight:600;line-height:16px;font-variant-numeric:tabular-nums;"
            : $"display:flex;flex-direction:row;align-items:center;justify-content:center;gap:4px;min-width:48px;height:24px;padding:0 8px;border-radius:4px;cursor:pointer;background-color:{palette.ButtonBg};border:1px solid {palette.ButtonBorder};color:{palette.HeadingText};font-size:11.5px;font-weight:600;line-height:16px;font-variant-numeric:tabular-nums;";
        leftChildren.Add(zoomResetBtn);

        var zoomInBtn = BuildToolbarButton(
            slot: "image-preview-zoom-in",
            label: "+",
            title: T("image.zoomIn"),
            icon: null,
            palette: palette,
            isActive: false,
            disabled: currentZoom >= MaxZoom - 0.001,
            onClick: ZoomInOnUi);
        leftChildren.Add(zoomInBtn);

        var fitBtn = BuildToolbarButton(
            slot: "image-preview-zoom-fit",
            label: T("image.fitWindow"),
            title: T("image.fitWindowTitle"),
            icon: ArcIcons.Maximize2,
            palette: palette,
            isActive: isFit,
            disabled: false,
            onClick: FitToWindowOnUi);
        leftChildren.Add(fitBtn);

        if (onOpenSvgSource is not null)
        {
            leftChildren.Add(BuildToolbarButton(
                slot: "image-preview-open-source",
                label: T("image.viewSource"),
                title: T("image.viewSourceTitle"),
                icon: ArcIcons.Code,
                palette: palette,
                isActive: false,
                disabled: false,
                onClick: InvokeOpenSvgSourceOnUi));
        }

        if (onRevealInOs is not null)
        {
            leftChildren.Add(BuildToolbarButton(
                slot: "image-preview-reveal",
                label: T("image.reveal"),
                title: T("image.revealTitle"),
                icon: ArcIcons.FolderOpen,
                palette: palette,
                isActive: false,
                disabled: false,
                onClick: InvokeRevealInOsOnUi));
        }

        if (onOpenInSystem is not null)
        {
            leftChildren.Add(BuildToolbarButton(
                slot: "image-preview-open-system",
                label: T("image.openSystem"),
                title: T("image.openSystemTitle"),
                icon: ArcIcons.ExternalLink,
                palette: palette,
                isActive: false,
                disabled: false,
                onClick: InvokeOpenInSystemOnUi));
        }

        var leftGroup = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-wrap:wrap;min-width:0;",
            Children = leftChildren,
        };

        var metaLabel = new Text(metaText)
        {
            Style = $"font-size:11.5px;line-height:16px;color:{palette.MutedText};white-space:nowrap;flex-shrink:0;font-variant-numeric:tabular-nums;",
        };
        metaLabel.Attributes["data-slot"] = "image-preview-meta";

        var toolbar = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;min-height:36px;padding:6px 12px;flex-shrink:0;background-color:{palette.ToolbarBg};border-bottom:1px solid {palette.Border};",
            Children = [leftGroup, metaLabel],
        };
        toolbar.Attributes["data-slot"] = "image-preview-toolbar";
        return toolbar;
    }

    private Node BuildCanvas(
        PreviewSurfacePalette palette,
        ImagePreviewLoadResult state,
        double currentZoom,
        bool isFit)
    {
        Node stageContent = state switch
        {
            ImagePreviewLoadingState => BuildStatusPlaceholder(palette, ArcIcons.LoaderCircle, T("image.loading"), isError: false),
            PreviewErrorPayload err => BuildStatusPlaceholder(palette, ArcIcons.TriangleAlert, err.Message, isError: true),
            RasterPreviewPayload raster => BuildRasterStage(palette, raster, currentZoom, isFit),
            SvgPreviewPayload svg => BuildSvgStage(palette, svg, currentZoom, isFit),
            null => BuildStatusPlaceholder(palette, ArcIcons.TriangleAlert, T("image.unavailable"), isError: true),
        };

        var canvas = new Div
        {
            Ref = viewportRef,
            Style = $"flex:1;min-width:0;min-height:0;overflow:auto;display:flex;align-items:center;justify-content:center;padding:24px;background-color:{palette.SurfaceBg};",
            OnWheel = HandleCanvasWheelOnUi,
            Children = [stageContent],
        };
        canvas.Attributes["data-slot"] = "image-preview-canvas";
        return canvas;
    }

    private Node BuildRasterStage(
        PreviewSurfacePalette palette,
        RasterPreviewPayload raster,
        double currentZoom,
        bool isFit)
    {
        float scaledW = (float)Math.Max(1.0, Math.Round(raster.PixelWidth * currentZoom));
        float scaledH = (float)Math.Max(1.0, Math.Round(raster.PixelHeight * currentZoom));

        var imgNode = new Image
        {
            Source = raster.Source,
            Alt = descriptor.FileName,
            Width = scaledW,
            Height = scaledH,
            Style = isFit
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"display:block;width:{scaledW:0}px;height:{scaledH:0}px;max-width:100%;max-height:100%;object-fit:contain;")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"display:block;width:{scaledW:0}px;height:{scaledH:0}px;flex-shrink:0;"),
        };
        imgNode.Attributes["data-slot"] = "image-preview-raster";

        return WrapInCheckerboardFrame(palette, imgNode, isFit);
    }

    private Node BuildSvgStage(
        PreviewSurfacePalette palette,
        SvgPreviewPayload svg,
        double currentZoom,
        bool isFit)
    {
        double baseW = svg.IntrinsicWidth > 0 ? svg.IntrinsicWidth : 300.0;
        double baseH = svg.IntrinsicHeight > 0 ? svg.IntrinsicHeight : 150.0;
        float scaledW = (float)Math.Max(1.0, Math.Round(baseW * currentZoom));
        float scaledH = (float)Math.Max(1.0, Math.Round(baseH * currentZoom));

        var svgNode = new Svg(svg.Document)
        {
            Width = scaledW,
            Height = scaledH,
            Style = isFit
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"display:block;width:{scaledW:0}px;height:{scaledH:0}px;max-width:100%;max-height:100%;color:{palette.HeadingText};")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"display:block;width:{scaledW:0}px;height:{scaledH:0}px;flex-shrink:0;color:{palette.HeadingText};"),
        };
        svgNode.Attributes["data-slot"] = "image-preview-svg";

        return WrapInCheckerboardFrame(palette, svgNode, isFit);
    }

    private static Node WrapInCheckerboardFrame(PreviewSurfacePalette palette, Node content, bool isFit)
    {
        var fitConstraint = isFit ? "max-width:100%;max-height:100%;" : string.Empty;
        var checkerboardStyle =
            $"display:flex;align-items:center;justify-content:center;flex-shrink:0;{fitConstraint}border:1px solid {palette.SubtleBorder};border-radius:4px;overflow:hidden;" +
            $"background-color:{palette.CheckerLight};" +
            $"background-image:conic-gradient({palette.CheckerDark} 90deg, transparent 90deg 180deg, {palette.CheckerDark} 180deg 270deg, transparent 270deg);" +
            "background-size:16px 16px;";

        var frame = new Div
        {
            Style = checkerboardStyle,
            Children = [content],
        };
        frame.Attributes["data-slot"] = "image-preview-checkerboard";
        return frame;
    }

    private static Node BuildStatusPlaceholder(
        PreviewSurfacePalette palette,
        SvgDocument icon,
        string message,
        bool isError)
    {
        var color = isError ? palette.ErrorText : palette.MutedText;
        var box = new Div
        {
            Style = $"display:flex;flex-direction:column;align-items:center;justify-content:center;gap:10px;padding:24px 32px;border-radius:8px;background-color:{palette.CardBg};border:1px solid {palette.Border};max-width:460px;",
            Children =
            [
                new Svg(icon) { Class = isError ? null : "wb-spin", Style = $"width:28px;height:28px;flex-shrink:0;pointer-events:none;color:{color};" },
                new Text(message) { Style = $"font-size:13px;line-height:20px;color:{color};text-align:center;" },
            ],
        };
        box.Attributes["data-slot"] = isError ? "image-preview-error" : "image-preview-loading";
        return box;
    }

    private static Button BuildToolbarButton(
        string slot,
        string label,
        string title,
        SvgDocument? icon,
        PreviewSurfacePalette palette,
        bool isActive,
        bool disabled,
        Action onClick)
    {
        var children = new NodeList();
        var fg = isActive ? palette.PrimaryButtonText : palette.ButtonText;
        var bg = isActive ? palette.PrimaryButtonBg : palette.ButtonBg;
        var border = isActive ? palette.PrimaryButtonBg : palette.ButtonBorder;

        if (icon is not null)
        {
            children.Add(new Svg(icon)
            {
                Style = $"width:13px;height:13px;flex-shrink:0;pointer-events:none;color:{fg};",
            });
        }

        children.Add(new Text(label)
        {
            Style = $"font-size:11.5px;line-height:16px;color:{fg};white-space:nowrap;",
        });

        var btn = new Button
        {
            Disabled = disabled,
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:center;gap:5px;min-width:26px;height:24px;padding:0 8px;border-radius:4px;cursor:{(disabled ? "default" : "pointer")};background-color:{bg};border:1px solid {border};color:{fg};opacity:{(disabled ? "0.45" : "1")};",
            OnClick = e =>
            {
                if (disabled)
                    return;
                e.StopPropagation();
                onClick();
            },
            Children = children,
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["title"] = title;
        btn.Attributes["aria-label"] = label;
        btn.Attributes["data-slot"] = slot;
        btn.Attributes["data-active"] = isActive ? "true" : "false";
        return btn;
    }
}

public sealed partial class Workbench
{
    internal void PersistImagePreviewFitToWindowPreferenceOnUi(bool fitToWindow)
    {
        if (IsTeardownStarted || !WindowScope.IsActive)
            return;

        var jsonVal = AotJson.Element(fitToWindow);
        Tasks.Run(
            DiagnosticCategories.Workspace,
            "image_preview.persist_fit_preference",
            async ct =>
            {
                if (IsTeardownStarted || !WindowScope.IsActive)
                    return;
                _ = await UpdateSettingValueAsync(
                    ImagePreviewView.FitToWindowSettingKey,
                    jsonVal,
                    SettingsScope.User,
                    ct).ConfigureAwait(false);
            },
            epoch: WindowEpoch);
    }
}

/// <summary>
/// Reflection-free, Native AOT safe VS Code Dark/Light Modern placeholder view for binary or
/// unsupported non-text files.
/// </summary>
internal sealed partial class BinaryFilePlaceholderView : Component
{
    private readonly Workbench? owner;
    private BinaryPlaceholderDescriptor descriptor;
    private bool isDarkTheme;
    private Action? onOpenInSystem;
    private Action? onRevealInOs;

    private string T(string key, params ReadOnlySpan<object?> args) => owner?.L(key, args) ?? key;

    public BinaryFilePlaceholderView(
        BinaryPlaceholderDescriptor descriptor,
        bool isDarkTheme,
        Action? onOpenInSystem = null,
        Action? onRevealInOs = null)
        : this(null, descriptor, isDarkTheme, onOpenInSystem, onRevealInOs)
    {
    }

    public BinaryFilePlaceholderView(
        Workbench? owner,
        BinaryPlaceholderDescriptor descriptor,
        bool isDarkTheme,
        Action? onOpenInSystem = null,
        Action? onRevealInOs = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        this.owner = owner;
        this.descriptor = descriptor;
        this.isDarkTheme = isDarkTheme;
        this.onOpenInSystem = onOpenInSystem;
        this.onRevealInOs = onRevealInOs;
    }

    internal bool CheckPropsEqualForTesting(Component other) => PropsEqual(other);

    protected override bool PropsEqual(Component other)
    {
        if (other is not BinaryFilePlaceholderView next ||
            !Equals(descriptor, next.descriptor) ||
            isDarkTheme != next.isDarkTheme ||
            (onOpenInSystem is not null) != (next.onOpenInSystem is not null) ||
            (onRevealInOs is not null) != (next.onRevealInOs is not null))
        {
            return false;
        }

        // Refresh action delegates in place so skipped re-renders never invoke stale closures.
        onOpenInSystem = next.onOpenInSystem;
        onRevealInOs = next.onRevealInOs;
        return true;
    }

    private void InvokeOpenInSystemOnUi() => onOpenInSystem?.Invoke();
    private void InvokeRevealInOsOnUi() => onRevealInOs?.Invoke();

    protected override bool CanAdoptProps(Component other) =>
        other is BinaryFilePlaceholderView;

    protected override void AdoptProps(Component other)
    {
        var next = (BinaryFilePlaceholderView)other;
        descriptor = next.descriptor;
        isDarkTheme = next.isDarkTheme;
        onOpenInSystem = next.onOpenInSystem;
        onRevealInOs = next.onRevealInOs;
    }

    protected override Node Build()
    {
        var palette = PreviewSurfacePalette.Resolve(isDarkTheme);
        var fileIcon = PreviewFormatting.SelectBinaryIcon(descriptor.FileName);
        var sizeText = PreviewFormatting.FormatByteSize(descriptor.ByteLength);
        var ext = Path.GetExtension(descriptor.FileName);
        var metaText = string.IsNullOrEmpty(ext)
            ? sizeText
            : string.Create(CultureInfo.InvariantCulture, $"{ext.TrimStart('.').ToUpperInvariant()} · {sizeText}");

        var iconWrap = new Div
        {
            Style = $"width:52px;height:52px;border-radius:12px;display:flex;align-items:center;justify-content:center;background-color:{palette.ToolbarBg};border:1px solid {palette.Border};flex-shrink:0;",
            Children =
            [
                new Svg(fileIcon)
                {
                    Style = $"width:26px;height:26px;flex-shrink:0;pointer-events:none;color:{palette.AccentText};",
                },
            ],
        };

        var titleNode = new Text(descriptor.FileName)
        {
            Style = $"font-size:15px;font-weight:600;line-height:22px;color:{palette.HeadingText};text-align:center;max-width:100%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;",
        };
        titleNode.Attributes["data-slot"] = "binary-file-name";

        var metaNode = new Text(metaText)
        {
            Style = $"font-size:12px;line-height:18px;color:{palette.MutedText};font-variant-numeric:tabular-nums;",
        };
        metaNode.Attributes["data-slot"] = "binary-file-meta";

        var reasonText = string.IsNullOrWhiteSpace(descriptor.Reason)
            ? T("image.binaryUnsupported")
            : descriptor.Reason;
        var reasonNode = new Text(reasonText)
        {
            Style = $"font-size:13px;line-height:20px;color:{palette.Text};text-align:center;max-width:440px;",
        };
        reasonNode.Attributes["data-slot"] = "binary-file-reason";

        var actionsRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:center;gap:10px;margin-top:6px;flex-wrap:wrap;",
            Children =
            [
                BuildActionButton(
                    slot: "binary-file-open-system",
                    label: T("image.openSystem"),
                    icon: ArcIcons.ExternalLink,
                    palette: palette,
                    isPrimary: true,
                    onClick: onOpenInSystem is not null ? InvokeOpenInSystemOnUi : null),
                BuildActionButton(
                    slot: "binary-file-reveal",
                    label: T("image.reveal"),
                    icon: ArcIcons.FolderOpen,
                    palette: palette,
                    isPrimary: false,
                    onClick: onRevealInOs is not null ? InvokeRevealInOsOnUi : null),
            ],
        };

        var card = new Div
        {
            Style = $"display:flex;flex-direction:column;align-items:center;gap:10px;padding:28px 36px;border-radius:10px;background-color:{palette.CardBg};border:1px solid {palette.Border};max-width:520px;min-width:300px;",
            Children = [iconWrap, titleNode, metaNode, reasonNode, actionsRow],
        };

        var root = new Div
        {
            Style = $"display:flex;flex-direction:column;align-items:center;justify-content:center;width:100%;height:100%;min-width:0;min-height:0;padding:24px;overflow:auto;background-color:{palette.SurfaceBg};color:{palette.Text};",
            Children = [card],
        };
        root.Attributes["data-slot"] = "binary-file-placeholder";
        root.Attributes["data-file-path"] = descriptor.FilePath;
        root.Attributes["data-theme"] = isDarkTheme ? "dark" : "light";
        return root;
    }

    private static Button BuildActionButton(
        string slot,
        string label,
        SvgDocument icon,
        PreviewSurfacePalette palette,
        bool isPrimary,
        Action? onClick)
    {
        bool disabled = onClick is null;
        var bg = isPrimary ? palette.PrimaryButtonBg : palette.ButtonBg;
        var fg = isPrimary ? palette.PrimaryButtonText : palette.ButtonText;
        var border = isPrimary ? palette.PrimaryButtonBg : palette.ButtonBorder;

        var btn = new Button
        {
            Disabled = disabled,
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:center;gap:6px;height:30px;padding:0 14px;border-radius:5px;cursor:{(disabled ? "default" : "pointer")};background-color:{bg};border:1px solid {border};color:{fg};opacity:{(disabled ? "0.45" : "1")};",
            OnClick = e =>
            {
                if (onClick is null)
                    return;
                e.StopPropagation();
                onClick();
            },
            Children =
            [
                new Svg(icon) { Style = $"width:14px;height:14px;flex-shrink:0;pointer-events:none;color:{fg};" },
                new Text(label) { Style = $"font-size:12.5px;font-weight:500;line-height:18px;color:{fg};white-space:nowrap;" },
            ],
        };
        btn.Attributes["type"] = "button";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        btn.Attributes["data-slot"] = slot;
        return btn;
    }
}
