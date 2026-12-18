using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.Extensions;

/// <summary>
/// Configuration options for <see cref="OfficialExtensionCatalogClient"/>.
/// Defaults to GitHub Releases of <c>AwAUI/AwA.Extensions</c>.
/// </summary>
public sealed record OfficialExtensionCatalogOptions
{
    public const string DefaultRepository = "AwAUI/AwA.Extensions";

    /// <summary>
    /// Publisher of the official extensions. They ship only as GitHub Release assets of <see cref="DefaultRepository"/>
    /// (never to Open VSX), so registry entries in this namespace are not trusted as official packages.
    /// </summary>
    public const string OfficialPublisher = "awacode";
    public const string DefaultGitHubApiBaseUrl = "https://api.github.com";
    public const long DefaultMaxPackageBytes = 512L * 1024 * 1024;
    public const int DefaultMaxRedirects = 5;

    /// <summary>
    /// Optional explicit feed URL (GitHub Releases API endpoint or direct <c>catalog.json</c> URL).
    /// When empty, queries <c>{GitHubApiBaseUrl}/repos/{Repository}/releases/latest</c>.
    /// </summary>
    public string? FeedUrl { get; init; }

    public string Repository { get; init; } = DefaultRepository;
    public string GitHubApiBaseUrl { get; init; } = DefaultGitHubApiBaseUrl;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public long MaxPackageBytes { get; init; } = DefaultMaxPackageBytes;
    public bool AllowInsecureLoopbackHttp { get; init; } = true;
    public int MaxRedirects { get; init; } = DefaultMaxRedirects;
    public string UserAgent { get; init; } = "AwA.Code-OfficialExtensionsClient/1.0";

    /// <summary>
    /// Host target platform (VS Code naming, e.g. <c>darwin-arm64</c>). Catalog entries that ship a matching
    /// platform package (NativeAOT host) resolve to it; others use the universal package.
    /// </summary>
    public string TargetPlatform { get; init; } = ExtensionTargetPlatform.Current();

    /// <summary>True for the official publisher namespace, whose packages are only distributed through GitHub Releases.</summary>
    public static bool IsOfficialPublisher(string? publisher) =>
        string.Equals(publisher?.Trim(), OfficialPublisher, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A single official extension package discovered from an <c>AwA.Extensions</c> GitHub Release
/// or direct <c>catalog.json</c> feed.
/// </summary>
public sealed record OfficialExtensionRemoteItem(
    string Id,
    string Publisher,
    string Name,
    string Version,
    string DisplayName,
    string Description,
    string AssetName,
    string? DownloadUrl,
    string? Sha256Url,
    string? ExpectedSha256,
    long ByteLength,
    string? IconUrl,
    string? ReadmeUrl,
    string? RepositoryUrl,
    string? ReleaseTag,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Languages,
    int CommandCount,
    int SettingCount,
    string TargetPlatform = ExtensionTargetPlatform.Universal);

/// <summary>
/// Immutable catalog snapshot returned by <see cref="OfficialExtensionCatalogClient.FetchLatestCatalogAsync"/>.
/// </summary>
public sealed record OfficialExtensionRemoteCatalog(
    string Name,
    string Repository,
    string? ReleaseTag,
    string SourceUrl,
    IReadOnlyList<OfficialExtensionRemoteItem> Extensions)
{
    public static OfficialExtensionRemoteCatalog Empty { get; } =
        new("AwA.Extensions Official Catalog", OfficialExtensionCatalogOptions.DefaultRepository, null, string.Empty, []);
}

/// <summary>
/// Result of downloading and SHA-256 verifying an official extension VSIX from a GitHub Release.
/// </summary>
public sealed record OfficialExtensionDownloadResult(
    bool Succeeded,
    string? LocalVsixPath,
    string? ActualSha256,
    string? ExpectedSha256,
    bool Sha256Verified,
    long ByteLength,
    string? ErrorMessage)
{
    public static OfficialExtensionDownloadResult Failed(
        string errorMessage,
        string? actualSha256 = null,
        string? expectedSha256 = null,
        long byteLength = 0) =>
        new(false, null, actualSha256, expectedSha256, false, byteLength, errorMessage);
}

/// <summary>
/// Reflection-free, Native AOT-safe client for fetching official AwA.Code extensions published via
/// <c>AwAUI/AwA.Extensions</c> GitHub Releases (or a custom <c>catalog.json</c> feed URL).
/// Enforces HTTPS (or strict loopback HTTP), safe redirect validation, bounded reads, and
/// byte-exact SHA-256 verification on downloaded VSIX packages.
/// </summary>
public sealed class OfficialExtensionCatalogClient : IDisposable
{
    private const int MaxJsonResponseBytes = 4 * 1024 * 1024;
    private const int MaxSha256ResponseBytes = 256 * 1024;
    private const int MaxReadmeDownloadBytes = 256 * 1024;
    private const int CopyBufferSize = 81920;

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private bool disposed;

    public OfficialExtensionCatalogClient(OfficialExtensionCatalogOptions? options = null)
        : this(CreateDefaultHandler(), options, disposeHandler: true)
    {
    }

    public OfficialExtensionCatalogClient(
        HttpMessageHandler handler,
        OfficialExtensionCatalogOptions? options = null,
        bool disposeHandler = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options = options ?? new OfficialExtensionCatalogOptions();
        httpClient = new HttpClient(handler, disposeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        ownsHttpClient = true;
    }

    public OfficialExtensionCatalogClient(
        HttpClient httpClient,
        OfficialExtensionCatalogOptions? options = null,
        bool disposeClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        Options = options ?? new OfficialExtensionCatalogOptions();
        this.httpClient = httpClient;
        ownsHttpClient = disposeClient;
    }

    public OfficialExtensionCatalogOptions Options { get; }

    /// <summary>
    /// Fetches the latest official extensions catalog from the configured GitHub Releases endpoint
    /// or direct <c>catalog.json</c> feed. Returns <see langword="null"/> if no release exists yet (HTTP 404).
    /// </summary>
    public async Task<OfficialExtensionRemoteCatalog?> FetchLatestCatalogAsync(
        string? feedUrlOverride = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        var effectiveFeedUrl = !string.IsNullOrWhiteSpace(feedUrlOverride)
            ? feedUrlOverride.Trim()
            : Options.FeedUrl?.Trim();

        Uri requestUri;
        bool isDefaultGitHubApi = string.IsNullOrWhiteSpace(effectiveFeedUrl);
        if (isDefaultGitHubApi)
        {
            var apiBase = ValidateAllowedUri(
                string.IsNullOrWhiteSpace(Options.GitHubApiBaseUrl)
                    ? OfficialExtensionCatalogOptions.DefaultGitHubApiBaseUrl
                    : Options.GitHubApiBaseUrl);
            var repo = ValidateRepositorySlug(Options.Repository);
            var baseText = apiBase.GetLeftPart(UriPartial.Authority) + apiBase.AbsolutePath.TrimEnd('/');
            requestUri = new Uri($"{baseText}/repos/{repo}/releases/latest", UriKind.Absolute);
        }
        else
        {
            requestUri = ValidateAllowedUri(effectiveFeedUrl!);
        }

        using var response = await SendSafeAsync(
            requestUri,
            HttpCompletionOption.ResponseHeadersRead,
            Options.RequestTimeout,
            isDefaultGitHubApi ? "application/vnd.github+json, application/json;q=0.9" : "application/json, application/vnd.github+json;q=0.9",
            ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Failed to fetch official extensions catalog: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                inner: null,
                response.StatusCode);
        }

        var bytes = await ReadBoundedBytesAsync(response.Content, MaxJsonResponseBytes, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            return null;

        // Format 1: Direct catalog.json payload ({ "extensions": [...] }).
        if (root.TryGetProperty("extensions", out var directExt) && directExt.ValueKind == JsonValueKind.Array)
        {
            return ParseCatalogDocument(
                root,
                sourceUrl: requestUri.AbsoluteUri,
                fallbackRepository: ValidateRepositorySlug(Options.Repository),
                fallbackReleaseTag: null,
                releaseAssets: null,
                sha256Sums: null,
                catalogBaseUri: requestUri);
        }

        // Format 2: GitHub Release JSON ({ "tag_name": "...", "assets": [...] }).
        return await ParseGitHubReleaseAsync(root, requestUri.AbsoluteUri, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads a VSIX package from a GitHub Release URL into <paramref name="destinationDirectory"/>,
    /// streaming through a temporary <c>.vsix.part</c> file, verifying SHA-256 against
    /// <paramref name="expectedSha256"/> (or <paramref name="sha256Url"/> if provided),
    /// and atomically moving it into place on success.
    /// </summary>
    public async Task<OfficialExtensionDownloadResult> DownloadVsixAsync(
        string extensionId,
        string version,
        string downloadUrl,
        string destinationDirectory,
        string? expectedSha256 = null,
        string? sha256Url = null,
        long expectedByteLength = 0,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(destinationDirectory))
            throw new ArgumentException("Destination directory is required.", nameof(destinationDirectory));

        if (!OpenVsxRegistryClient.TryValidateAllowedUri(downloadUrl, Options.AllowInsecureLoopbackHttp, out var downloadUri, out var urlError))
            return OfficialExtensionDownloadResult.Failed($"Blocked insecure official VSIX download URL: {urlError}");

        Uri? checksumUri = null;
        if (string.IsNullOrWhiteSpace(expectedSha256) && !string.IsNullOrWhiteSpace(sha256Url))
        {
            if (!OpenVsxRegistryClient.TryValidateAllowedUri(sha256Url, Options.AllowInsecureLoopbackHttp, out checksumUri, out var shaUrlErr))
                return OfficialExtensionDownloadResult.Failed($"Blocked insecure official SHA-256 URL: {shaUrlErr}");
        }

        var fullDestDir = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDestDir);

        var safeStem = SanitizeFileComponent($"{extensionId}-{version}");
        var nonce = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var partPath = Path.Combine(fullDestDir, $"{safeStem}-{nonce}.vsix.part");
        var finalPath = Path.Combine(fullDestDir, $"{safeStem}-{nonce}.vsix");

        string? actualSha256 = null;
        string? normalizedExpected = null;
        long totalBytes = 0;
        bool movedToFinal = false;

        try
        {
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                if (!TryParseSha256Hex(expectedSha256, out normalizedExpected))
                    return OfficialExtensionDownloadResult.Failed($"Invalid expected SHA-256 checksum for '{extensionId}'.");
            }

            using (var response = await SendSafeAsync(
                downloadUri!,
                HttpCompletionOption.ResponseHeadersRead,
                Options.DownloadTimeout,
                acceptHeader: "application/octet-stream, */*;q=0.5",
                ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    return OfficialExtensionDownloadResult.Failed(
                        $"Failed to download official extension '{extensionId}' v{version}: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                }

                long? contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > Options.MaxPackageBytes)
                {
                    return OfficialExtensionDownloadResult.Failed(
                        $"Official VSIX size ({contentLength.Value} bytes) exceeds maximum limit ({Options.MaxPackageBytes} bytes).",
                        byteLength: contentLength.Value);
                }

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (var fileStream = new FileStream(
                    partPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    CopyBufferSize,
                    FileOptions.Asynchronous))
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                    try
                    {
                        double lastReported = -1.0;
                        long denominator = contentLength is > 0
                            ? contentLength.Value
                            : (expectedByteLength > 0 ? expectedByteLength : 0);

                        while (true)
                        {
                            int read = await networkStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                            if (read == 0)
                                break;

                            totalBytes += read;
                            if (totalBytes > Options.MaxPackageBytes)
                            {
                                await fileStream.DisposeAsync().ConfigureAwait(false);
                                SafeDeleteFile(partPath);
                                return OfficialExtensionDownloadResult.Failed(
                                    $"Official VSIX download exceeded maximum limit ({Options.MaxPackageBytes} bytes).",
                                    byteLength: totalBytes);
                            }

                            hasher.AppendData(buffer, 0, read);
                            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                            if (progress is not null && denominator > 0)
                            {
                                double fraction = Math.Min(0.95, (double)totalBytes / denominator);
                                if (fraction - lastReported >= 0.02 || lastReported < 0)
                                {
                                    lastReported = fraction;
                                    progress.Report(fraction);
                                }
                            }
                        }

                        await fileStream.FlushAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }

                if (totalBytes <= 0)
                {
                    SafeDeleteFile(partPath);
                    return OfficialExtensionDownloadResult.Failed(
                        $"Downloaded VSIX for '{extensionId}' v{version} was empty (0 bytes).",
                        byteLength: 0);
                }

                actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            }

            if (normalizedExpected is null && checksumUri is not null)
            {
                using var shaResp = await SendSafeAsync(
                    checksumUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    Options.RequestTimeout,
                    "text/plain",
                    ct).ConfigureAwait(false);

                if (!shaResp.IsSuccessStatusCode)
                {
                    SafeDeleteFile(partPath);
                    return OfficialExtensionDownloadResult.Failed(
                        $"Failed to retrieve SHA-256 checksum for '{extensionId}' v{version}: HTTP {(int)shaResp.StatusCode}.",
                        actualSha256: actualSha256,
                        byteLength: totalBytes);
                }

                var shaBytes = await ReadBoundedBytesAsync(shaResp.Content, MaxSha256ResponseBytes, ct).ConfigureAwait(false);
                if (!TryParseSha256Hex(Encoding.UTF8.GetString(shaBytes), out normalizedExpected))
                {
                    SafeDeleteFile(partPath);
                    return OfficialExtensionDownloadResult.Failed(
                        $"Invalid SHA-256 checksum file returned for '{extensionId}' v{version}.",
                        actualSha256: actualSha256,
                        byteLength: totalBytes);
                }
            }

            bool shaVerified = false;
            if (normalizedExpected is not null)
            {
                var expectedRaw = Convert.FromHexString(normalizedExpected);
                var actualRaw = Convert.FromHexString(actualSha256);
                if (!CryptographicOperations.FixedTimeEquals(expectedRaw, actualRaw))
                {
                    SafeDeleteFile(partPath);
                    return OfficialExtensionDownloadResult.Failed(
                        $"SHA-256 checksum mismatch for '{extensionId}' v{version}: expected {normalizedExpected}, computed {actualSha256}.",
                        actualSha256: actualSha256,
                        expectedSha256: normalizedExpected,
                        byteLength: totalBytes);
                }
                shaVerified = true;
            }

            File.Move(partPath, finalPath, overwrite: true);
            movedToFinal = true;
            progress?.Report(1.0);

            return new OfficialExtensionDownloadResult(
                Succeeded: true,
                LocalVsixPath: finalPath,
                ActualSha256: actualSha256,
                ExpectedSha256: normalizedExpected,
                Sha256Verified: shaVerified,
                ByteLength: totalBytes,
                ErrorMessage: null);
        }
        catch (OperationCanceledException)
        {
            SafeDeleteFile(partPath);
            if (movedToFinal)
                SafeDeleteFile(finalPath);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            SafeDeleteFile(partPath);
            if (movedToFinal)
                SafeDeleteFile(finalPath);
            return OfficialExtensionDownloadResult.Failed(
                $"Download failed for '{extensionId}' v{version}: {ex.Message}",
                actualSha256: actualSha256,
                expectedSha256: normalizedExpected,
                byteLength: totalBytes);
        }
    }

    /// <summary>
    /// Safely downloads a bounded UTF-8 text resource (such as an official extension README.md).
    /// </summary>
    public async Task<string?> FetchTextAsync(
        string textUrl,
        int maxChars = 65536,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(textUrl))
            return null;
        if (!OpenVsxRegistryClient.TryValidateAllowedUri(textUrl, Options.AllowInsecureLoopbackHttp, out var uri, out _))
            return null;

        using var response = await SendSafeAsync(
            uri!,
            HttpCompletionOption.ResponseHeadersRead,
            Options.RequestTimeout,
            "text/markdown, text/plain;q=0.9, */*;q=0.1",
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return null;

        int effectiveMaxChars = maxChars <= 0 ? 65536 : Math.Min(maxChars, 131_072);
        int maxBytes = (int)Math.Min((long)effectiveMaxChars * 4L, MaxReadmeDownloadBytes);
        var bytes = await ReadBoundedBytesOrTruncateAsync(response.Content, maxBytes, ct).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(bytes.Data)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (text.Length == 0)
            return null;
        if (text.Length > effectiveMaxChars)
            return text[..effectiveMaxChars].TrimEnd() + "\n…";
        return bytes.Truncated ? text.TrimEnd() + "\n…" : text;
    }

    /// <summary>
    /// Safely downloads a bounded icon image (SVG/PNG/JPEG/WebP) from an allowed URL.
    /// </summary>
    public async Task<byte[]?> FetchIconBytesAsync(
        string iconUrl,
        int maxBytes = 512 * 1024,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(iconUrl))
            return null;
        if (!OpenVsxRegistryClient.TryValidateAllowedUri(iconUrl, Options.AllowInsecureLoopbackHttp, out var uri, out _))
            return null;

        int effectiveMax = Math.Clamp(maxBytes, 4096, 2 * 1024 * 1024);
        using var response = await SendSafeAsync(
            uri!,
            HttpCompletionOption.ResponseHeadersRead,
            Options.RequestTimeout,
            "image/svg+xml, image/png, image/jpeg, image/webp, image/*;q=0.8",
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return null;
        if (response.Content.Headers.ContentLength is long cl && cl > effectiveMax)
            return null;

        var result = await ReadBoundedBytesOrTruncateAsync(response.Content, effectiveMax, ct).ConfigureAwait(false);
        return result.Truncated || result.Data.Length == 0 ? null : result.Data;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (ownsHttpClient)
            httpClient.Dispose();
    }

    // ---- Parsing & Release Resolution ----

    private async Task<OfficialExtensionRemoteCatalog?> ParseGitHubReleaseAsync(
        JsonElement releaseRoot,
        string sourceUrl,
        CancellationToken ct)
    {
        var releaseTag = ReadString(releaseRoot, "tag_name");
        var repo = ValidateRepositorySlug(Options.Repository);

        Dictionary<string, (string DownloadUrl, long Size)> assetsByName = [with(StringComparer.OrdinalIgnoreCase)];
        if (releaseRoot.TryGetProperty("assets", out var assetsArray) && assetsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsArray.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                    continue;
                var name = ReadString(asset, "name");
                var dlUrl = ReadString(asset, "browser_download_url");
                long size = ReadLong(asset, "size");
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dlUrl))
                    assetsByName[name] = (dlUrl, size);
            }
        }

        // Optional SHA256SUMS.txt asset (loaded lazily only if needed).
        Dictionary<string, string>? sha256Sums = null;
        async Task<Dictionary<string, string>?> LoadSha256SumsAsync()
        {
            if (sha256Sums is not null)
                return sha256Sums;
            if (!assetsByName.TryGetValue("SHA256SUMS.txt", out var sumsAsset))
                return null;
            if (!OpenVsxRegistryClient.TryValidateAllowedUri(sumsAsset.DownloadUrl, Options.AllowInsecureLoopbackHttp, out var sumsUri, out _))
                return null;
            try
            {
                using var sumsResp = await SendSafeAsync(sumsUri!, HttpCompletionOption.ResponseHeadersRead, Options.RequestTimeout, "text/plain", ct).ConfigureAwait(false);
                if (!sumsResp.IsSuccessStatusCode)
                    return null;
                var sumsBytes = await ReadBoundedBytesAsync(sumsResp.Content, MaxSha256ResponseBytes, ct).ConfigureAwait(false);
                sha256Sums = ParseSha256Sums(Encoding.UTF8.GetString(sumsBytes));
                return sha256Sums;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        // Priority 1: catalog.json asset uploaded to the GitHub Release.
        if (assetsByName.TryGetValue("catalog.json", out var catalogAsset))
        {
            var catalogUri = ValidateAllowedUri(catalogAsset.DownloadUrl);
            using var catResp = await SendSafeAsync(
                catalogUri,
                HttpCompletionOption.ResponseHeadersRead,
                Options.RequestTimeout,
                "application/json",
                ct).ConfigureAwait(false);

            if (catResp.IsSuccessStatusCode)
            {
                var catBytes = await ReadBoundedBytesAsync(catResp.Content, MaxJsonResponseBytes, ct).ConfigureAwait(false);
                using var catDoc = JsonDocument.Parse(catBytes);
                if (catDoc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var sums = await LoadSha256SumsAsync().ConfigureAwait(false);
                    return ParseCatalogDocument(
                        catDoc.RootElement,
                        sourceUrl: catalogUri.AbsoluteUri,
                        fallbackRepository: repo,
                        fallbackReleaseTag: releaseTag,
                        releaseAssets: assetsByName,
                        sha256Sums: sums,
                        catalogBaseUri: catalogUri);
                }
            }
        }

        // Priority 2: Synthesize catalog from *.vsix assets directly if catalog.json was not attached.
        var fallbackSums = await LoadSha256SumsAsync().ConfigureAwait(false);
        List<OfficialExtensionRemoteItem> synthesized = [];
        var hostPlatform = ExtensionTargetPlatform.Normalize(Options.TargetPlatform);
        foreach (var (assetName, assetInfo) in assetsByName)
        {
            if (!assetName.EndsWith(".vsix", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!TryParseVsixAssetFileName(assetName, out var publisher, out var name, out var version, out var assetPlatform))
                continue;
            // Platform packages for other platforms are not installable here.
            if (!ExtensionTargetPlatform.IsCompatible(assetPlatform, hostPlatform))
                continue;

            var id = $"{publisher}.{name}".ToLowerInvariant();
            assetsByName.TryGetValue(assetName + ".sha256", out var shaAsset);
            string? expectedSha = null;
            fallbackSums?.TryGetValue(assetName, out expectedSha);

            var rawRef = string.IsNullOrWhiteSpace(releaseTag) ? "main" : releaseTag;
            var dirGuess = $"extensions/awa-{name.ToLowerInvariant()}";
            var rawBase = $"https://raw.githubusercontent.com/{repo}/{Uri.EscapeDataString(rawRef)}/{dirGuess}";

            synthesized.Add(new OfficialExtensionRemoteItem(
                Id: id,
                Publisher: publisher,
                Name: name,
                Version: version,
                DisplayName: $"{publisher}.{name}",
                Description: string.Empty,
                AssetName: assetName,
                DownloadUrl: assetInfo.DownloadUrl,
                Sha256Url: shaAsset.DownloadUrl,
                ExpectedSha256: expectedSha,
                ByteLength: assetInfo.Size,
                IconUrl: $"{rawBase}/icon.svg",
                ReadmeUrl: $"{rawBase}/README.md",
                RepositoryUrl: $"https://github.com/{repo}/tree/{Uri.EscapeDataString(rawRef)}/{dirGuess}",
                ReleaseTag: releaseTag,
                Categories: [],
                Languages: [],
                CommandCount: 0,
                SettingCount: 0,
                TargetPlatform: assetPlatform));
        }

        // A matching platform package supersedes the universal package of the same extension version.
        synthesized = synthesized
            .GroupBy(static i => (i.Id, i.Version))
            .Select(static g => g.FirstOrDefault(static i => i.TargetPlatform != ExtensionTargetPlatform.Universal) ?? g.First())
            .ToList();
        synthesized.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
        return new OfficialExtensionRemoteCatalog(
            Name: "AwA.Extensions Official Catalog",
            Repository: repo,
            ReleaseTag: releaseTag,
            SourceUrl: sourceUrl,
            Extensions: synthesized);
    }

    private OfficialExtensionRemoteCatalog ParseCatalogDocument(
        JsonElement root,
        string sourceUrl,
        string fallbackRepository,
        string? fallbackReleaseTag,
        IReadOnlyDictionary<string, (string DownloadUrl, long Size)>? releaseAssets,
        IReadOnlyDictionary<string, string>? sha256Sums,
        Uri catalogBaseUri)
    {
        var catalogName = ReadString(root, "name") ?? "AwA.Extensions Official Catalog";
        var rawRepo = ReadString(root, "repository");
        var repo = !string.IsNullOrWhiteSpace(rawRepo) && rawRepo.Contains('/', StringComparison.Ordinal)
            ? rawRepo
            : fallbackRepository;
        var releaseTag = ReadString(root, "releaseTag") ?? fallbackReleaseTag;

        if (!root.TryGetProperty("extensions", out var extArray) || extArray.ValueKind != JsonValueKind.Array)
            return new OfficialExtensionRemoteCatalog(catalogName, repo, releaseTag, sourceUrl, []);

        List<OfficialExtensionRemoteItem> items = [];
        foreach (var elem in extArray.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
                continue;

            var publisher = ReadString(elem, "publisher");
            var name = ReadString(elem, "name");
            var id = ReadString(elem, "id");
            if (string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(publisher) && !string.IsNullOrWhiteSpace(name))
                id = $"{publisher}.{name}".ToLowerInvariant();
            var version = ReadString(elem, "version");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(publisher) ||
                string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version))
            {
                continue;
            }

            var relVsix = ReadString(elem, "vsixRelativePath");
            var assetName = ReadString(elem, "assetName")
                ?? (!string.IsNullOrWhiteSpace(relVsix) ? Path.GetFileName(relVsix) : $"{id}-{version}.vsix");

            string? downloadUrl = null;
            string? sha256Url = null;
            long byteLength = ReadLong(elem, "byteLength");

            // Prefer exact Release asset URL when matched from GitHub Release API.
            if (releaseAssets is not null && releaseAssets.TryGetValue(assetName, out var matchedAsset))
            {
                downloadUrl = matchedAsset.DownloadUrl;
                if (byteLength <= 0 && matchedAsset.Size > 0)
                    byteLength = matchedAsset.Size;
                if (releaseAssets.TryGetValue(assetName + ".sha256", out var matchedShaAsset))
                    sha256Url = matchedShaAsset.DownloadUrl;
            }

            downloadUrl ??= ResolveOptionalUrl(ReadString(elem, "downloadUrl"), catalogBaseUri);
            sha256Url ??= ResolveOptionalUrl(ReadString(elem, "sha256Url"), catalogBaseUri);

            var expectedSha = ReadString(elem, "sha256");
            if (string.IsNullOrWhiteSpace(expectedSha) && sha256Sums is not null)
                sha256Sums.TryGetValue(assetName, out expectedSha);

            // "platforms": packages that add a NativeAOT host for one target platform. Prefer the host's.
            var targetPlatform = ExtensionTargetPlatform.Universal;
            if (FindPlatformPackage(elem, Options.TargetPlatform) is { } platformPackage &&
                ReadString(platformPackage, "assetName") is { Length: > 0 } platformAsset)
            {
                targetPlatform = ExtensionTargetPlatform.Normalize(ReadString(platformPackage, "targetPlatform"));
                assetName = platformAsset;
                downloadUrl = null;
                sha256Url = null;
                byteLength = ReadLong(platformPackage, "byteLength");
                if (releaseAssets is not null && releaseAssets.TryGetValue(assetName, out var matchedPlatformAsset))
                {
                    downloadUrl = matchedPlatformAsset.DownloadUrl;
                    if (byteLength <= 0 && matchedPlatformAsset.Size > 0)
                        byteLength = matchedPlatformAsset.Size;
                    if (releaseAssets.TryGetValue(assetName + ".sha256", out var matchedPlatformSha))
                        sha256Url = matchedPlatformSha.DownloadUrl;
                }
                downloadUrl ??= ResolveOptionalUrl(ReadString(platformPackage, "downloadUrl"), catalogBaseUri);
                sha256Url ??= ResolveOptionalUrl(ReadString(platformPackage, "sha256Url"), catalogBaseUri);
                expectedSha = ReadString(platformPackage, "sha256");
                if (string.IsNullOrWhiteSpace(expectedSha) && sha256Sums is not null)
                    sha256Sums.TryGetValue(assetName, out expectedSha);
            }

            var rawRef = string.IsNullOrWhiteSpace(releaseTag) ? "main" : releaseTag;
            var extDir = ReadString(elem, "directory") ?? $"extensions/awa-{name.ToLowerInvariant()}";

            var iconUrl = ResolveOptionalUrl(ReadString(elem, "iconUrl"), catalogBaseUri)
                ?? $"https://raw.githubusercontent.com/{repo}/{Uri.EscapeDataString(rawRef)}/{extDir}/icon.svg";
            var readmeUrl = ResolveOptionalUrl(ReadString(elem, "readmeUrl"), catalogBaseUri)
                ?? $"https://raw.githubusercontent.com/{repo}/{Uri.EscapeDataString(rawRef)}/{extDir}/README.md";
            var repositoryUrl = ResolveOptionalUrl(ReadString(elem, "repositoryUrl"), catalogBaseUri)
                ?? $"https://github.com/{repo}/tree/{Uri.EscapeDataString(rawRef)}/{extDir}";

            items.Add(new OfficialExtensionRemoteItem(
                Id: id,
                Publisher: publisher,
                Name: name,
                Version: version,
                DisplayName: ReadString(elem, "displayName") ?? id,
                Description: ReadString(elem, "description") ?? string.Empty,
                AssetName: assetName,
                DownloadUrl: downloadUrl,
                Sha256Url: sha256Url,
                ExpectedSha256: string.IsNullOrWhiteSpace(expectedSha) ? null : expectedSha,
                ByteLength: byteLength,
                IconUrl: iconUrl,
                ReadmeUrl: readmeUrl,
                RepositoryUrl: repositoryUrl,
                ReleaseTag: releaseTag,
                Categories: ReadStringList(elem, "categories"),
                Languages: ReadStringList(elem, "languages"),
                CommandCount: ReadInt(elem, "commandCount"),
                SettingCount: ReadInt(elem, "settingCount"),
                TargetPlatform: targetPlatform));
        }

        return new OfficialExtensionRemoteCatalog(
            Name: catalogName,
            Repository: repo,
            ReleaseTag: releaseTag,
            SourceUrl: sourceUrl,
            Extensions: items);
    }

    // ---- HTTP & Security Helpers ----

    private static HttpClientHandler CreateDefaultHandler() =>
        new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseCookies = false,
        };

    private Uri ValidateAllowedUri(string rawUrl)
    {
        if (!OpenVsxRegistryClient.TryValidateAllowedUri(rawUrl, Options.AllowInsecureLoopbackHttp, out var uri, out var err))
            throw new InvalidOperationException(err ?? $"Invalid official extensions URL '{rawUrl}'.");
        return uri!;
    }

    private static string ValidateRepositorySlug(string? raw)
    {
        var trimmed = string.IsNullOrWhiteSpace(raw) ? OfficialExtensionCatalogOptions.DefaultRepository : raw.Trim();
        int slash = trimmed.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash != trimmed.LastIndexOf('/') || slash == trimmed.Length - 1)
            throw new InvalidOperationException($"Invalid GitHub repository slug '{trimmed}'.");
        return trimmed;
    }

    private string? ResolveOptionalUrl(string? raw, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var abs))
            return OpenVsxRegistryClient.TryValidateAllowedUri(abs.AbsoluteUri, Options.AllowInsecureLoopbackHttp, out var valid, out _) ? valid!.AbsoluteUri : null;
        if (Uri.TryCreate(baseUri, trimmed, out var rel))
            return OpenVsxRegistryClient.TryValidateAllowedUri(rel.AbsoluteUri, Options.AllowInsecureLoopbackHttp, out var valid, out _) ? valid!.AbsoluteUri : null;
        return null;
    }

    private async Task<HttpResponseMessage> SendSafeAsync(
        Uri initialUri,
        HttpCompletionOption completionOption,
        TimeSpan timeout,
        string? acceptHeader,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;

        Uri currentUri = initialUri;
        int maxRedirects = Math.Clamp(Options.MaxRedirects, 0, 10);

        for (int redirect = 0; redirect <= maxRedirects; redirect++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.UserAgent.ParseAdd(Options.UserAgent);
            if (!string.IsNullOrWhiteSpace(acceptHeader))
                req.Headers.TryAddWithoutValidation("Accept", acceptHeader);

            var resp = await httpClient.SendAsync(req, completionOption, token).ConfigureAwait(false);
            if (IsRedirectStatus(resp.StatusCode) && resp.Headers.Location is { } loc)
            {
                var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                resp.Dispose();

                if (redirect == maxRedirects)
                    throw new HttpRequestException($"Too many redirects ({maxRedirects}) while requesting '{initialUri}'.");
                if (!OpenVsxRegistryClient.TryValidateAllowedUri(nextUri.AbsoluteUri, Options.AllowInsecureLoopbackHttp, out var validatedNext, out var err))
                    throw new InvalidOperationException($"Blocked redirect to disallowed URL '{nextUri}': {err}");

                currentUri = validatedNext!;
                continue;
            }

            return resp;
        }

        throw new HttpRequestException($"Request failed for '{initialUri}'.");
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        var result = await ReadBoundedBytesOrTruncateAsync(content, maxBytes, ct).ConfigureAwait(false);
        if (result.Truncated)
            throw new InvalidOperationException($"Response payload exceeded maximum allowed size ({maxBytes} bytes).");
        return result.Data;
    }

    private static async Task<(byte[] Data, bool Truncated)> ReadBoundedBytesOrTruncateAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 16384));
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        bool truncated = false;
        try
        {
            while (ms.Length < maxBytes)
            {
                int remaining = maxBytes - (int)ms.Length;
                int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                ms.Write(buffer, 0, read);
            }

            if (ms.Length >= maxBytes)
            {
                int probe = await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false);
                truncated = probe > 0;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (ms.ToArray(), truncated);
    }

    internal static Dictionary<string, string> ParseSha256Sums(string text)
    {
        Dictionary<string, string> map = [with(StringComparer.OrdinalIgnoreCase)];
        if (string.IsNullOrWhiteSpace(text))
            return map;

        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length < 66 || trimmed[0] == '#')
                continue;
            var hex = trimmed[..64];
            if (!IsHex64(hex))
                continue;
            var rest = trimmed[64..].Trim();
            if (rest.StartsWith('*'))
                rest = rest[1..].Trim();
            if (rest.Length > 0)
                map[Path.GetFileName(rest)] = hex.ToLowerInvariant();
        }
        return map;
    }

    internal static bool TryParseSha256Hex(string? text, out string? hex)
    {
        hex = null;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var trimmed = text.Trim();
        int ws = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
        var token = ws > 0 ? trimmed[..ws] : trimmed;
        if (!IsHex64(token))
            return false;
        hex = token.ToLowerInvariant();
        return true;
    }

    private static bool IsHex64(string value)
    {
        if (value.Length != 64)
            return false;
        for (int i = 0; i < 64; i++)
        {
            char c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    internal static bool TryParseVsixAssetFileName(string fileName, out string publisher, out string name, out string version) =>
        TryParseVsixAssetFileName(fileName, out publisher, out name, out version, out _);

    /// <summary>
    /// Parses <c>&lt;publisher&gt;.&lt;name&gt;-&lt;version&gt;.vsix</c> and the platform form
    /// <c>&lt;publisher&gt;.&lt;name&gt;-&lt;version&gt;-&lt;platform&gt;.vsix</c>.
    /// </summary>
    internal static bool TryParseVsixAssetFileName(
        string fileName, out string publisher, out string name, out string version, out string targetPlatform)
    {
        publisher = string.Empty;
        name = string.Empty;
        version = string.Empty;
        targetPlatform = ExtensionTargetPlatform.Universal;
        if (!fileName.EndsWith(".vsix", StringComparison.OrdinalIgnoreCase))
            return false;

        ExtensionTargetPlatform.TrySplitPlatformSuffix(fileName[..^5], out var stem, out targetPlatform);
        int dash = stem.IndexOf('-', StringComparison.Ordinal);
        if (dash <= 0 || dash >= stem.Length - 1)
            return false;

        var idPart = stem[..dash];
        var verPart = stem[(dash + 1)..];
        int dot = idPart.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot >= idPart.Length - 1)
            return false;

        publisher = idPart[..dot];
        name = idPart[(dot + 1)..];
        version = verPart;
        return true;
    }

    private static string SanitizeFileComponent(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "extension";
    }

    private static void SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static JsonElement? FindPlatformPackage(JsonElement entry, string hostPlatform)
    {
        if (!entry.TryGetProperty("platforms", out var platforms) || platforms.ValueKind != JsonValueKind.Array)
            return null;
        var host = ExtensionTargetPlatform.Normalize(hostPlatform);
        foreach (var platform in platforms.EnumerateArray())
        {
            if (platform.ValueKind == JsonValueKind.Object &&
                string.Equals(ExtensionTargetPlatform.Normalize(ReadString(platform, "targetPlatform")), host, StringComparison.Ordinal))
            {
                return platform;
            }
        }
        return null;
    }

    private static string? ReadString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()?.Trim()
            : null;

    private static int ReadInt(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n)
            ? n
            : 0;

    private static long ReadLong(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var n)
            ? n
            : 0;

    private static IReadOnlyList<string> ReadStringList(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var val) || val.ValueKind != JsonValueKind.Array)
            return [];
        List<string> list = [];
        foreach (var item in val.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                list.Add(s);
        }
        return list;
    }
}
