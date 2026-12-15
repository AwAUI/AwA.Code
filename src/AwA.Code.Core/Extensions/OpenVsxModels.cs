namespace AwA.Code.Core.Extensions;

/// <summary>
/// Configuration options for <see cref="OpenVsxRegistryClient"/>.
/// Defaults to the public Eclipse Open VSX Registry (<c>https://open-vsx.org</c>)
/// and aligns maximum package download limits with <see cref="VsixSecurityLimits"/>.
/// </summary>
public sealed record OpenVsxRegistryOptions
{
    public const string DefaultBaseUrl = "https://open-vsx.org";
    public const long DefaultMaxPackageBytes = 512L * 1024 * 1024;
    public const int DefaultMaxRedirects = 5;

    public string BaseUrl { get; init; } = DefaultBaseUrl;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public long MaxPackageBytes { get; init; } = DefaultMaxPackageBytes;

    /// <summary>
    /// Allows plain <c>http://</c> ONLY for strict local loopback hosts
    /// (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>). Remote <c>http://</c> and non-HTTP schemes
    /// (such as <c>file://</c>) are always rejected.
    /// </summary>
    public bool AllowInsecureLoopbackHttp { get; init; } = true;

    public int MaxRedirects { get; init; } = DefaultMaxRedirects;
    public string UserAgent { get; init; } = "AwA.Code-OpenVsxClient/1.0";
}

/// <summary>
/// Sort order supported by the Open VSX <c>/api/-/search</c> endpoint.
/// </summary>
public enum OpenVsxSortBy
{
    Relevance = 0,
    DownloadCount = 1,
    AverageRating = 2,
    Timestamp = 3,
}

/// <summary>Opt-in discovery metadata; not proof of package contents or execution trust.</summary>
public static class OpenVsxWorkbenchLanguagePack
{
    public const string Category = "Language Packs";
    // An unbroken token avoids the registry's broad matches for individual words such as “language”.
    public const string Tag = "awacodelanguagepack";
}

/// <summary>
/// Compact metadata for an extension returned by Open VSX search results.
/// </summary>
public sealed record OpenVsxExtensionSummary(
    string Namespace,
    string Name,
    string ExtensionId,
    string Version,
    string DisplayName,
    string Description,
    long DownloadCount,
    double? AverageRating,
    DateTimeOffset? Timestamp,
    bool Verified,
    bool Deprecated,
    bool PreRelease,
    string? DownloadUrl,
    string? Sha256Url,
    string? IconUrl,
    string? DetailUrl,
    string TargetPlatform = ExtensionTargetPlatform.Universal,
    bool AdvertisesWorkbenchLanguagePack = false);

/// <summary>
/// Detailed metadata for a specific Open VSX extension version, including per-platform downloads,
/// engine requirements, dependencies, bundled extensions, and README URL.
/// </summary>
public sealed record OpenVsxExtensionDetail(
    string Namespace,
    string Name,
    string ExtensionId,
    string Version,
    string DisplayName,
    string Description,
    long DownloadCount,
    double? AverageRating,
    DateTimeOffset? Timestamp,
    bool Verified,
    bool Deprecated,
    bool PreRelease,
    string TargetPlatform,
    string? IconUrl,
    string? DetailUrl,
    IReadOnlyDictionary<string, string> AllVersions,
    IReadOnlyDictionary<string, string> Downloads,
    IReadOnlyDictionary<string, long> DownloadSizes,
    string? EnginesVscode,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> BundledExtensions,
    string? License,
    string? Repository,
    string? Homepage,
    string? ReadmeUrl,
    string? DownloadUrl,
    string? Sha256Url,
    string? ChangelogUrl = null,
    int? ReviewCount = null,
    string? BugsUrl = null,
    string? NamespaceDisplayName = null,
    bool AdvertisesWorkbenchLanguagePack = false,
    IReadOnlyList<string>? Tags = null)
{
    public OpenVsxExtensionSummary ToSummary() => new(
        Namespace: Namespace,
        Name: Name,
        ExtensionId: ExtensionId,
        Version: Version,
        DisplayName: DisplayName,
        Description: Description,
        DownloadCount: DownloadCount,
        AverageRating: AverageRating,
        Timestamp: Timestamp,
        Verified: Verified,
        Deprecated: Deprecated,
        PreRelease: PreRelease,
        DownloadUrl: DownloadUrl,
        Sha256Url: Sha256Url,
        IconUrl: IconUrl,
        DetailUrl: DetailUrl,
        TargetPlatform: TargetPlatform,
        AdvertisesWorkbenchLanguagePack: AdvertisesWorkbenchLanguagePack);
}

/// <summary>
/// Paged response from the Open VSX <c>/api/-/search</c> endpoint.
/// </summary>
public sealed record OpenVsxSearchResult(
    int Offset,
    int TotalSize,
    IReadOnlyList<OpenVsxExtensionSummary> Extensions,
    int? ScannedCount = null)
{
    // Filtered pages may contain fewer (or zero) visible results. Advance by the registry page, not the visible rows.
    public int? NextOffset => (long)Offset + (ScannedCount ?? Extensions.Count) is var next && next > Offset && next < TotalSize
        ? (int)next : null;
}

/// <summary>
/// Target-platform download resolution result computed from an <see cref="OpenVsxExtensionDetail"/>
/// for a specific host platform (e.g., <c>darwin-arm64</c>).
/// </summary>
public sealed record OpenVsxTargetPlatformResolution(
    bool IsCompatible,
    string? DownloadUrl,
    string? Sha256Url,
    string? SelectedPlatform,
    long? ExpectedByteLength = null,
    string? RejectionReason = null);

/// <summary>
/// Result of downloading and verifying a VSIX package from an Open VSX Registry.
/// </summary>
public sealed record OpenVsxDownloadResult(
    bool Succeeded,
    string? LocalVsixPath,
    string? ActualSha256,
    string? ExpectedSha256,
    bool Sha256Verified,
    long ByteLength,
    string? SelectedPlatform,
    string? ResolvedVersion,
    string? ErrorMessage)
{
    public static OpenVsxDownloadResult Failed(
        string errorMessage,
        string? actualSha256 = null,
        string? expectedSha256 = null,
        long byteLength = 0,
        string? selectedPlatform = null,
        string? resolvedVersion = null) =>
        new(
            Succeeded: false,
            LocalVsixPath: null,
            ActualSha256: actualSha256,
            ExpectedSha256: expectedSha256,
            Sha256Verified: false,
            ByteLength: byteLength,
            SelectedPlatform: selectedPlatform,
            ResolvedVersion: resolvedVersion,
            ErrorMessage: errorMessage);
}

/// <summary>
/// Exception raised when an Open VSX Registry request fails due to protocol violations,
/// HTTP errors, or malformed JSON responses.
/// </summary>
public sealed class OpenVsxRegistryException(
    string message,
    System.Net.HttpStatusCode? statusCode = null,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    public System.Net.HttpStatusCode? StatusCode { get; } = statusCode;
}
