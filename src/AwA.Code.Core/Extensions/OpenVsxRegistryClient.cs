using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AwA.Code.Core.Extensions;

/// <summary>
/// Reflection-free HTTP client for the Eclipse Open VSX Registry REST API
/// (<c>https://open-vsx.org</c> or custom HTTPS / loopback mirrors).
/// Enforces strict URL protocol validation, credential-free requests, safe redirect handling,
/// bounded streaming VSIX downloads, and byte-exact SHA-256 verification.
/// </summary>
public sealed class OpenVsxRegistryClient : IDisposable
{
    private const int MaxJsonResponseBytes = 8 * 1024 * 1024;
    private const int MaxSha256ResponseBytes = 4096;
    private const int MaxReadmeDownloadBytes = 256 * 1024;
    private const int DefaultCopyBufferSize = 81920;

    private static readonly IReadOnlyDictionary<string, string> EmptyStringMap =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase));

    private static readonly IReadOnlyDictionary<string, long> EmptyLongMap =
        new ReadOnlyDictionary<string, long>(new Dictionary<string, long>(0, StringComparer.OrdinalIgnoreCase));

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly Uri baseUri;
    private bool disposed;

    // Exact-version detail metadata is immutable on the registry. Language pack search re-validates every hit
    // against its detail page; without this, each refinement of the local filter refetched the same page of details.
    private const int MaxCachedLanguagePackDetails = 128;
    private readonly ConcurrentDictionary<string, OpenVsxExtensionDetail> languagePackDetails = new(StringComparer.OrdinalIgnoreCase);

    public OpenVsxRegistryClient(OpenVsxRegistryOptions? options = null)
        : this(CreateDefaultHandler(), options, disposeHandler: true)
    {
    }

    public OpenVsxRegistryClient(
        HttpMessageHandler handler,
        OpenVsxRegistryOptions? options = null,
        bool disposeHandler = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Options = ValidateAndNormalizeOptions(options ?? new OpenVsxRegistryOptions(), out baseUri);
        BaseUrl = NormalizeBaseUrlText(baseUri);

        httpClient = new HttpClient(handler, disposeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        ownsHttpClient = true;
    }

    public OpenVsxRegistryClient(
        HttpClient httpClient,
        OpenVsxRegistryOptions? options = null,
        bool disposeClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        Options = ValidateAndNormalizeOptions(options ?? new OpenVsxRegistryOptions(), out baseUri);
        BaseUrl = NormalizeBaseUrlText(baseUri);

        this.httpClient = httpClient;
        ownsHttpClient = disposeClient;
    }

    public OpenVsxRegistryOptions Options { get; }
    public string BaseUrl { get; }

    /// <summary>
    /// Searches the Open VSX Registry via <c>GET {base}/api/-/search</c>.
    /// Empty or whitespace <paramref name="query"/> retrieves popular/top extensions according to <paramref name="sortBy"/>.
    /// </summary>
    public Task<OpenVsxSearchResult> SearchAsync(
        string? query,
        OpenVsxSortBy sortBy = OpenVsxSortBy.DownloadCount,
        int size = 20,
        int offset = 0,
        string? targetPlatform = null,
        CancellationToken ct = default) => SearchCoreAsync(query, sortBy, size, offset, targetPlatform, category: null, ct);

    public async Task<OpenVsxSearchResult> SearchWorkbenchLanguagePacksAsync(string? query, OpenVsxSortBy sortBy,
        int size = 20, int offset = 0, CancellationToken ct = default)
    {
        // Search uses the publisher's opt-in keyword. Search results omit tags/categories on Open VSX,
        // so confirm both in exact-version detail metadata before showing a candidate.
        int pageSize = Math.Clamp(size, 1, 20);
        var page = await SearchCoreAsync(OpenVsxWorkbenchLanguagePack.Tag, sortBy, pageSize, offset,
            targetPlatform: null, OpenVsxWorkbenchLanguagePack.Category, ct).ConfigureAwait(false);
        var terms = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var accepted = new OpenVsxExtensionSummary?[Math.Min(pageSize, page.Extensions.Count)];
        await Parallel.ForEachAsync(Enumerable.Range(0, accepted.Length),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, async (i, token) =>
            {
                var hit = page.Extensions[i];
                string cacheKey = $"{hit.ExtensionId}@{hit.Version}";
                if (!languagePackDetails.TryGetValue(cacheKey, out var detail))
                {
                    detail = await GetExtensionAsync(hit.Namespace, hit.Name, hit.Version, ct: token).ConfigureAwait(false);
                    // Only pin exact matches; an empty version resolves to "latest", which can change.
                    if (detail is not null && hit.Version.Length > 0 && string.Equals(detail.Version, hit.Version, StringComparison.Ordinal))
                    {
                        if (languagePackDetails.Count >= MaxCachedLanguagePackDetails)
                            languagePackDetails.Clear();
                        languagePackDetails[cacheKey] = detail;
                    }
                }
                if (detail is not { AdvertisesWorkbenchLanguagePack: true, TargetPlatform: ExtensionTargetPlatform.Universal } ||
                    !string.Equals(hit.ExtensionId, detail.ExtensionId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(hit.Version, detail.Version, StringComparison.Ordinal))
                    return;

                foreach (var term in terms)
                {
                    if (!detail.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !detail.ExtensionId.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !detail.Description.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                        !(detail.Tags?.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase)) ?? false))
                        return;
                }
                accepted[i] = detail.ToSummary();
            }).ConfigureAwait(false);

        return page with
        {
            Extensions = accepted.OfType<OpenVsxExtensionSummary>().ToArray(),
            ScannedCount = Math.Min(pageSize, page.ScannedCount ?? page.Extensions.Count),
        };
    }

    private async Task<OpenVsxSearchResult> SearchCoreAsync(string? query, OpenVsxSortBy sortBy, int size,
        int offset, string? targetPlatform, string? category, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        int clampedSize = Math.Clamp(size, 1, 100);
        int clampedOffset = Math.Max(0, offset);

        var sb = new StringBuilder(BaseUrl.Length + 96);
        sb.Append(BaseUrl);
        sb.Append("/api/-/search?size=");
        sb.Append(clampedSize.ToString(CultureInfo.InvariantCulture));
        sb.Append("&offset=");
        sb.Append(clampedOffset.ToString(CultureInfo.InvariantCulture));
        sb.Append("&sortBy=");
        sb.Append(FormatSortBy(sortBy));
        sb.Append("&sortOrder=desc");

        if (!string.IsNullOrWhiteSpace(query))
        {
            sb.Append("&query=");
            sb.Append(Uri.EscapeDataString(query.Trim()));
        }

        if (category is not null)
        {
            sb.Append("&category=");
            sb.Append(Uri.EscapeDataString(category));
        }

        if (!string.IsNullOrWhiteSpace(targetPlatform))
        {
            var normalizedPlatform = ExtensionTargetPlatform.Normalize(targetPlatform);
            sb.Append("&targetPlatform=");
            sb.Append(Uri.EscapeDataString(normalizedPlatform));
        }

        var requestUri = new Uri(sb.ToString(), UriKind.Absolute);
        using var response = await SendSafeAsync(
            requestUri,
            HttpCompletionOption.ResponseHeadersRead,
            Options.RequestTimeout,
            "application/json",
            ct).ConfigureAwait(false);

        var bytes = await ReadBoundedBytesAsync(response.Content, MaxJsonResponseBytes, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var serverErr = TryExtractJsonError(bytes);
            throw new OpenVsxRegistryException(
                serverErr ?? $"Open VSX search failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                response.StatusCode);
        }

        return ParseSearchResult(bytes, clampedOffset);
    }

    /// <summary>
    /// Retrieves detailed metadata for a specific extension via
    /// <c>GET {base}/api/{ns}/{name}</c> or <c>GET {base}/api/{ns}/{name}/{version}</c>.
    /// Returns <see langword="null"/> if the extension or version is not found (HTTP 404).
    /// </summary>
    public async Task<OpenVsxExtensionDetail?> GetExtensionAsync(
        string ns,
        string name,
        string? version = null,
        string? targetPlatform = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        var safeNs = ValidatePathSegment(ns, nameof(ns));
        var safeName = ValidatePathSegment(name, nameof(name));
        var safeVersion = string.IsNullOrWhiteSpace(version) ? null : ValidatePathSegment(version, nameof(version));
        var normalizedPlatform = string.IsNullOrWhiteSpace(targetPlatform)
            ? null
            : ValidatePathSegment(ExtensionTargetPlatform.Normalize(targetPlatform), nameof(targetPlatform));

        // When a specific non-universal targetPlatform is requested, try Open VSX's target-platform endpoint first
        // and transparently fall back to the platform-agnostic endpoint on 404.
        if (normalizedPlatform is not null &&
            !string.Equals(normalizedPlatform, ExtensionTargetPlatform.Universal, StringComparison.OrdinalIgnoreCase))
        {
            var platformUri = BuildExtensionDetailUri(safeNs, safeName, safeVersion, normalizedPlatform);
            var platformDetail = await TryFetchExtensionDetailAsync(platformUri, ct).ConfigureAwait(false);
            if (platformDetail is not null)
                return platformDetail;
        }

        var defaultUri = BuildExtensionDetailUri(safeNs, safeName, safeVersion, targetPlatform: null);
        return await TryFetchExtensionDetailAsync(defaultUri, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Selects the compatible VSIX download URL for <paramref name="hostTargetPlatform"/>:
    /// prefers an exact match for <paramref name="hostTargetPlatform"/> (e.g. <c>darwin-arm64</c>),
    /// falls back to <c>universal</c>, and finally to <c>files.download</c> only when no incompatible
    /// platform restriction applies. Never selects an incompatible native platform such as <c>win32-x64</c>.
    /// </summary>
    public OpenVsxTargetPlatformResolution ResolveTargetPlatformDownload(
        OpenVsxExtensionDetail detail,
        string hostTargetPlatform) =>
        ResolvePlatformDownload(detail, hostTargetPlatform);

    /// <summary>
    /// Static helper mirroring <see cref="ResolveTargetPlatformDownload"/> so callers and UI views
    /// can inspect compatibility without requiring a live client instance.
    /// </summary>
    public static OpenVsxTargetPlatformResolution ResolvePlatformDownload(
        OpenVsxExtensionDetail detail,
        string hostTargetPlatform)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var host = ExtensionTargetPlatform.Normalize(hostTargetPlatform);

        // Build normalized map of non-empty per-platform download URLs.
        var normalizedDownloads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (detail.Downloads is { Count: > 0 })
        {
            foreach (var (rawKey, rawUrl) in detail.Downloads)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || string.IsNullOrWhiteSpace(rawUrl))
                    continue;
                var key = ExtensionTargetPlatform.Normalize(rawKey);
                normalizedDownloads[key] = rawUrl.Trim();
            }
        }

        if (normalizedDownloads.Count > 0)
        {
            // 1. Exact host platform match (e.g., darwin-arm64).
            if (normalizedDownloads.TryGetValue(host, out var exactUrl))
            {
                return new OpenVsxTargetPlatformResolution(
                    IsCompatible: true,
                    DownloadUrl: exactUrl,
                    Sha256Url: ResolveSha256ForSelection(detail, exactUrl, host),
                    SelectedPlatform: host,
                    ExpectedByteLength: TryGetDownloadSize(detail, host),
                    RejectionReason: null);
            }

            // 2. Universal fallback.
            if (normalizedDownloads.TryGetValue(ExtensionTargetPlatform.Universal, out var universalUrl))
            {
                return new OpenVsxTargetPlatformResolution(
                    IsCompatible: true,
                    DownloadUrl: universalUrl,
                    Sha256Url: ResolveSha256ForSelection(detail, universalUrl, ExtensionTargetPlatform.Universal),
                    SelectedPlatform: ExtensionTargetPlatform.Universal,
                    ExpectedByteLength: TryGetDownloadSize(detail, ExtensionTargetPlatform.Universal),
                    RejectionReason: null);
            }

            // 3. Per-platform map exists, but contains NEITHER host nor universal (e.g. only win32-x64).
            var availableList = normalizedDownloads.Keys
                .OrderBy(static k => k, StringComparer.Ordinal)
                .ToArray();
            return new OpenVsxTargetPlatformResolution(
                IsCompatible: false,
                DownloadUrl: null,
                Sha256Url: null,
                SelectedPlatform: null,
                ExpectedByteLength: null,
                RejectionReason: $"Extension '{detail.ExtensionId}' v{detail.Version} has no compatible package for platform '{host}' (available: {string.Join(", ", availableList)}).");
        }

        // 4. Fallback to files.download ONLY when targetPlatform is compatible with host.
        if (string.IsNullOrWhiteSpace(detail.DownloadUrl))
        {
            return new OpenVsxTargetPlatformResolution(
                IsCompatible: false,
                DownloadUrl: null,
                Sha256Url: null,
                SelectedPlatform: null,
                ExpectedByteLength: null,
                RejectionReason: $"Extension '{detail.ExtensionId}' v{detail.Version} does not provide a VSIX download URL.");
        }

        var declaredPlatform = ExtensionTargetPlatform.Normalize(detail.TargetPlatform);
        if (!ExtensionTargetPlatform.IsCompatible(declaredPlatform, host))
        {
            return new OpenVsxTargetPlatformResolution(
                IsCompatible: false,
                DownloadUrl: null,
                Sha256Url: null,
                SelectedPlatform: null,
                ExpectedByteLength: null,
                RejectionReason: $"Extension '{detail.ExtensionId}' v{detail.Version} targets '{declaredPlatform}', which is incompatible with host platform '{host}'.");
        }

        var downloadUrl = detail.DownloadUrl.Trim();
        return new OpenVsxTargetPlatformResolution(
            IsCompatible: true,
            DownloadUrl: downloadUrl,
            Sha256Url: string.IsNullOrWhiteSpace(detail.Sha256Url) ? null : detail.Sha256Url.Trim(),
            SelectedPlatform: declaredPlatform,
            ExpectedByteLength: TryGetDownloadSize(detail, declaredPlatform),
            RejectionReason: null);
    }

    /// <summary>
    /// Securely downloads the compatible VSIX package for <paramref name="hostTargetPlatform"/> into
    /// <paramref name="destinationDirectory"/> via a temporary <c>.vsix.part</c> file, enforces
    /// <see cref="OpenVsxRegistryOptions.MaxPackageBytes"/>, computes SHA-256 during streaming,
    /// verifies against <c>sha256</c> when provided, and atomically renames to <c>.vsix</c> on success.
    /// Any protocol violation, size overflow, or SHA-256 mismatch immediately deletes temporary files.
    /// </summary>
    public async Task<OpenVsxDownloadResult> DownloadVsixAsync(
        OpenVsxExtensionDetail detail,
        string destinationDirectory,
        string hostTargetPlatform,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(detail);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            throw new ArgumentException("Destination directory is required.", nameof(destinationDirectory));

        ct.ThrowIfCancellationRequested();

        var resolution = ResolveTargetPlatformDownload(detail, hostTargetPlatform);
        if (!resolution.IsCompatible || string.IsNullOrWhiteSpace(resolution.DownloadUrl))
        {
            return OpenVsxDownloadResult.Failed(
                resolution.RejectionReason ?? $"No compatible VSIX package for target platform '{hostTargetPlatform}'.",
                selectedPlatform: resolution.SelectedPlatform,
                resolvedVersion: detail.Version);
        }

        if (!TryValidateAllowedUri(resolution.DownloadUrl, Options.AllowInsecureLoopbackHttp, out var downloadUri, out var downloadUrlError))
        {
            return OpenVsxDownloadResult.Failed(
                $"Blocked insecure VSIX download URL: {downloadUrlError}",
                selectedPlatform: resolution.SelectedPlatform,
                resolvedVersion: detail.Version);
        }

        Uri? sha256Uri = null;
        if (!string.IsNullOrWhiteSpace(resolution.Sha256Url))
        {
            if (!TryValidateAllowedUri(resolution.Sha256Url, Options.AllowInsecureLoopbackHttp, out sha256Uri, out var shaUrlError))
            {
                return OpenVsxDownloadResult.Failed(
                    $"Blocked insecure SHA-256 checksum URL: {shaUrlError}",
                    selectedPlatform: resolution.SelectedPlatform,
                    resolvedVersion: detail.Version);
            }
        }

        var fullDestDir = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDestDir);

        var safeStem = SanitizeFileComponent($"{detail.ExtensionId}-{detail.Version}-{resolution.SelectedPlatform ?? "pkg"}");
        var nonce = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var partPath = Path.Combine(fullDestDir, $"{safeStem}-{nonce}.vsix.part");
        var finalPath = Path.Combine(fullDestDir, $"{safeStem}-{nonce}.vsix");

        string? actualSha256 = null;
        string? expectedSha256 = null;
        long totalBytes = 0;
        bool movedToFinal = false;

        try
        {
            using (var response = await SendSafeAsync(
                downloadUri!,
                HttpCompletionOption.ResponseHeadersRead,
                Options.DownloadTimeout,
                acceptHeader: null,
                ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    return OpenVsxDownloadResult.Failed(
                        $"Failed to download VSIX for '{detail.ExtensionId}' v{detail.Version}: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                        selectedPlatform: resolution.SelectedPlatform,
                        resolvedVersion: detail.Version);
                }

                long? contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > Options.MaxPackageBytes)
                {
                    return OpenVsxDownloadResult.Failed(
                        $"VSIX package size ({contentLength.Value} bytes) exceeds maximum allowed limit ({Options.MaxPackageBytes} bytes).",
                        byteLength: contentLength.Value,
                        selectedPlatform: resolution.SelectedPlatform,
                        resolvedVersion: detail.Version);
                }

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (var fileStream = new FileStream(
                    partPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    DefaultCopyBufferSize,
                    FileOptions.Asynchronous))
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(DefaultCopyBufferSize);
                    try
                    {
                        double lastReported = -1.0;
                        long progressDenominator = contentLength is > 0
                            ? contentLength.Value
                            : (resolution.ExpectedByteLength is > 0 ? resolution.ExpectedByteLength.Value : 0);

                        while (true)
                        {
                            int read = await networkStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                            if (read == 0)
                                break;

                            totalBytes += read;
                            if (totalBytes > Options.MaxPackageBytes)
                            {
                                // Close stream before deleting .part file.
                                await fileStream.DisposeAsync().ConfigureAwait(false);
                                SafeDeleteFile(partPath);
                                return OpenVsxDownloadResult.Failed(
                                    $"VSIX package download exceeded maximum allowed limit ({Options.MaxPackageBytes} bytes).",
                                    byteLength: totalBytes,
                                    selectedPlatform: resolution.SelectedPlatform,
                                    resolvedVersion: detail.Version);
                            }

                            hasher.AppendData(buffer, 0, read);
                            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                            if (progress is not null && progressDenominator > 0)
                            {
                                double fraction = Math.Min(0.95, (double)totalBytes / progressDenominator);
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
                    return OpenVsxDownloadResult.Failed(
                        $"Downloaded VSIX package for '{detail.ExtensionId}' v{detail.Version} was empty (0 bytes).",
                        byteLength: 0,
                        selectedPlatform: resolution.SelectedPlatform,
                        resolvedVersion: detail.Version);
                }

                actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            }

            bool sha256Verified = false;
            if (sha256Uri is not null)
            {
                using var shaResponse = await SendSafeAsync(
                    sha256Uri,
                    HttpCompletionOption.ResponseHeadersRead,
                    Options.RequestTimeout,
                    "text/plain",
                    ct).ConfigureAwait(false);

                if (!shaResponse.IsSuccessStatusCode)
                {
                    SafeDeleteFile(partPath);
                    return OpenVsxDownloadResult.Failed(
                        $"Failed to retrieve SHA-256 checksum for '{detail.ExtensionId}' v{detail.Version}: HTTP {(int)shaResponse.StatusCode} ({shaResponse.ReasonPhrase}).",
                        actualSha256: actualSha256,
                        byteLength: totalBytes,
                        selectedPlatform: resolution.SelectedPlatform,
                        resolvedVersion: detail.Version);
                }

                var shaBytes = await ReadBoundedBytesAsync(shaResponse.Content, MaxSha256ResponseBytes, ct).ConfigureAwait(false);
                var shaText = Encoding.UTF8.GetString(shaBytes);
                if (!TryParseSha256Digest(shaText, out expectedSha256))
                {
                    SafeDeleteFile(partPath);
                    return OpenVsxDownloadResult.Failed(
                        $"Invalid SHA-256 checksum payload returned by registry for '{detail.ExtensionId}' v{detail.Version}.",
                        actualSha256: actualSha256,
                        byteLength: totalBytes,
                        selectedPlatform: resolution.SelectedPlatform,
                        resolvedVersion: detail.Version);
                }

                var expectedRaw = Convert.FromHexString(expectedSha256!);
                var actualRaw = Convert.FromHexString(actualSha256);
                if (!CryptographicOperations.FixedTimeEquals(expectedRaw, actualRaw))
                {
                    SafeDeleteFile(partPath);
                    return OpenVsxDownloadResult.Failed(
                        $"SHA-256 checksum mismatch for '{detail.ExtensionId}' v{detail.Version}: expected {expectedSha256}, computed {actualSha256}.",
                        actualSha256: actualSha256,
                        expectedSha256: expectedSha256,
                        byteLength: totalBytes,
                        selectedPlatform: resolution.SelectedPlatform,
                        resolvedVersion: detail.Version);
                }

                sha256Verified = true;
            }

            File.Move(partPath, finalPath, overwrite: true);
            movedToFinal = true;
            progress?.Report(1.0);

            return new OpenVsxDownloadResult(
                Succeeded: true,
                LocalVsixPath: finalPath,
                ActualSha256: actualSha256,
                ExpectedSha256: expectedSha256,
                Sha256Verified: sha256Verified,
                ByteLength: totalBytes,
                SelectedPlatform: resolution.SelectedPlatform,
                ResolvedVersion: detail.Version,
                ErrorMessage: null);
        }
        catch (OperationCanceledException)
        {
            SafeDeleteFile(partPath);
            if (movedToFinal)
                SafeDeleteFile(finalPath);
            throw;
        }
        catch (OpenVsxRegistryException ex)
        {
            SafeDeleteFile(partPath);
            if (movedToFinal)
                SafeDeleteFile(finalPath);
            return OpenVsxDownloadResult.Failed(
                ex.Message,
                actualSha256: actualSha256,
                expectedSha256: expectedSha256,
                byteLength: totalBytes,
                selectedPlatform: resolution.SelectedPlatform,
                resolvedVersion: detail.Version);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            SafeDeleteFile(partPath);
            if (movedToFinal)
                SafeDeleteFile(finalPath);
            return OpenVsxDownloadResult.Failed(
                $"Download failed for '{detail.ExtensionId}' v{detail.Version}: {ex.Message}",
                actualSha256: actualSha256,
                expectedSha256: expectedSha256,
                byteLength: totalBytes,
                selectedPlatform: resolution.SelectedPlatform,
                resolvedVersion: detail.Version);
        }
    }

    /// <summary>
    /// Safely downloads and truncates README text for display in the marketplace detail pane.
    /// Enforces identical HTTPS/loopback protocol restrictions and bounded reads.
    /// Returns <see langword="null"/> when the README resource is not found (HTTP 404).
    /// </summary>
    public async Task<string?> FetchReadmeAsync(
        string readmeUrl,
        int maxChars = 16384,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(readmeUrl))
            return null;

        if (!TryValidateAllowedUri(readmeUrl, Options.AllowInsecureLoopbackHttp, out var uri, out var urlError))
            throw new OpenVsxRegistryException($"Blocked insecure README URL: {urlError}");

        int effectiveMaxChars = maxChars <= 0 ? 16384 : Math.Min(maxChars, 131_072);
        int maxBytes = (int)Math.Min((long)effectiveMaxChars * 4L, MaxReadmeDownloadBytes);

        using var response = await SendSafeAsync(
            uri!,
            HttpCompletionOption.ResponseHeadersRead,
            Options.RequestTimeout,
            "text/markdown, text/plain;q=0.9, */*;q=0.1",
            ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode)
        {
            throw new OpenVsxRegistryException(
                $"Failed to fetch README: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(maxBytes, 16384));
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        bool truncatedByBytes = false;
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
                truncatedByBytes = probe > 0;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();

        if (text.Length == 0)
            return null;

        if (text.Length > effectiveMaxChars)
            return text[..effectiveMaxChars].TrimEnd() + "\n…";

        return truncatedByBytes ? text.TrimEnd() + "\n…" : text;
    }

    /// <summary>
    /// Downloads an extension icon image (PNG / JPEG / WebP / SVG) from an allowed Open VSX URL,
    /// strictly bounded to <paramref name="maxBytes"/> (default 512 KiB).
    /// Returns <see langword="null"/> when unavailable or unsupported.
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

        if (!TryValidateAllowedUri(iconUrl, Options.AllowInsecureLoopbackHttp, out var uri, out _))
            return null;

        int effectiveMax = Math.Clamp(maxBytes, 4096, 2 * 1024 * 1024);

        using var response = await SendSafeAsync(
            uri!,
            HttpCompletionOption.ResponseHeadersRead,
            Options.RequestTimeout,
            "image/png, image/jpeg, image/webp, image/svg+xml, image/*;q=0.8",
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return null;

        if (response.Content.Headers.ContentLength is long cl && cl > effectiveMax)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(Math.Min(effectiveMax, 16384));
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (ms.Length < effectiveMax)
            {
                int remaining = effectiveMax - (int)ms.Length;
                int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                ms.Write(buffer, 0, read);
            }

            if (ms.Length >= effectiveMax)
            {
                int probe = await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (probe > 0)
                    return null;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return ms.Length > 0 ? ms.ToArray() : null;
    }

    /// <summary>
    /// Validates whether <paramref name="rawUrl"/> satisfies Open VSX protocol security policy:
    /// HTTPS for any host, or HTTP strictly for local loopback (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>)
    /// when <paramref name="allowInsecureLoopbackHttp"/> is enabled. Embedded userinfo and non-HTTP schemes are rejected.
    /// </summary>
    public static bool TryValidateAllowedUri(
        string? rawUrl,
        bool allowInsecureLoopbackHttp,
        out Uri? validatedUri,
        out string? errorMessage)
    {
        validatedUri = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            errorMessage = "URL is empty.";
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            errorMessage = $"Malformed URL '{rawUrl}'.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            errorMessage = "URLs containing embedded user credentials are not allowed.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            errorMessage = $"URL '{uri}' does not specify a valid host.";
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            validatedUri = uri;
            return true;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            if (allowInsecureLoopbackHttp && IsStrictLoopbackHost(uri))
            {
                validatedUri = uri;
                return true;
            }

            errorMessage = allowInsecureLoopbackHttp
                ? $"Insecure HTTP is only permitted for local loopback hosts (localhost, 127.0.0.1, [::1]); rejected '{uri.Scheme}://{uri.Host}'."
                : $"Only HTTPS URLs are permitted; rejected '{uri.Scheme}://{uri.Host}'.";
            return false;
        }

        errorMessage = $"Unsupported URI scheme '{uri.Scheme}'. Only HTTPS (or local loopback HTTP) is permitted.";
        return false;
    }

    /// <summary>
    /// Compares two extension version strings, returning <see langword="true"/> when
    /// <paramref name="candidateVersion"/> is strictly newer than <paramref name="installedVersion"/>.
    /// </summary>
    public static bool IsNewerVersion(string? candidateVersion, string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(candidateVersion) || string.IsNullOrWhiteSpace(installedVersion))
            return false;

        var candidate = candidateVersion.Trim();
        var installed = installedVersion.Trim();
        if (string.Equals(candidate, installed, StringComparison.OrdinalIgnoreCase))
            return false;

        if (SemVer.TryParse(candidate, out var candSemVer) && SemVer.TryParse(installed, out var instSemVer))
            return candSemVer.CompareTo(instSemVer) > 0;

        // Numeric dot-separated fallback (e.g. 2024.04.1 or 1.2.3.4).
        if (TryCompareNumericSegments(candidate, installed, out int numericCmp))
            return numericCmp > 0;

        return false;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (ownsHttpClient)
            httpClient.Dispose();
    }

    private static HttpClientHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    };

    private static OpenVsxRegistryOptions ValidateAndNormalizeOptions(
        OpenVsxRegistryOptions options,
        out Uri validatedBaseUri)
    {
        if (!TryValidateAllowedUri(options.BaseUrl, options.AllowInsecureLoopbackHttp, out var parsed, out var err))
            throw new ArgumentException($"Invalid Open VSX BaseUrl: {err}", nameof(options));

        if (options.RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "RequestTimeout must be positive.");
        if (options.DownloadTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "DownloadTimeout must be positive.");
        if (options.MaxPackageBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxPackageBytes must be positive.");

        validatedBaseUri = parsed!;
        return options with
        {
            BaseUrl = NormalizeBaseUrlText(validatedBaseUri),
            MaxRedirects = Math.Clamp(options.MaxRedirects, 0, 10),
        };
    }

    private static string NormalizeBaseUrlText(Uri uri) =>
        uri.GetLeftPart(UriPartial.Path).TrimEnd('/');

    private static bool IsStrictLoopbackHost(Uri uri)
    {
        var host = uri.Host;
        var dnsSafeHost = uri.DnsSafeHost;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(dnsSafeHost, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
            string.Equals(dnsSafeHost, "127.0.0.1", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(host, "::1", StringComparison.Ordinal) ||
            string.Equals(host, "[::1]", StringComparison.Ordinal) ||
            string.Equals(dnsSafeHost, "::1", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private async Task<HttpResponseMessage> SendSafeAsync(
        Uri initialUri,
        HttpCompletionOption completionOption,
        TimeSpan timeout,
        string? acceptHeader,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var currentUri = initialUri;
        for (int redirectCount = 0; ; redirectCount++)
        {
            if (!TryValidateAllowedUri(currentUri.AbsoluteUri, Options.AllowInsecureLoopbackHttp, out var safeUri, out var err))
                throw new OpenVsxRegistryException($"Blocked insecure request URL: {err}");

            using var request = new HttpRequestMessage(HttpMethod.Get, safeUri);
            if (!string.IsNullOrWhiteSpace(Options.UserAgent))
                request.Headers.TryAddWithoutValidation("User-Agent", Options.UserAgent);
            if (!string.IsNullOrWhiteSpace(acceptHeader))
                request.Headers.TryAddWithoutValidation("Accept", acceptHeader);

            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(request, completionOption, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new OpenVsxRegistryException($"Request to '{safeUri!.Host}' timed out after {timeout.TotalSeconds:0.#}s.");
            }

            // Defense-in-depth: if an injected HttpClient followed a redirect internally to a disallowed scheme/host,
            // reject the response immediately.
            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is not null &&
                !TryValidateAllowedUri(finalUri.AbsoluteUri, Options.AllowInsecureLoopbackHttp, out _, out var finalErr))
            {
                response.Dispose();
                throw new OpenVsxRegistryException($"Blocked insecure redirect destination: {finalErr}");
            }

            if (IsRedirectStatus(response.StatusCode) && response.Headers.Location is { } location)
            {
                response.Dispose();

                if (redirectCount >= Options.MaxRedirects)
                    throw new OpenVsxRegistryException($"Exceeded maximum redirect limit ({Options.MaxRedirects}).");

                Uri nextUri;
                if (location.IsAbsoluteUri)
                {
                    nextUri = location;
                }
                else
                {
                    if (!Uri.TryCreate(safeUri!, location, out nextUri!))
                        throw new OpenVsxRegistryException("Received malformed relative redirect location.");
                }

                if (!TryValidateAllowedUri(nextUri.AbsoluteUri, Options.AllowInsecureLoopbackHttp, out var validatedNext, out var redirectErr))
                    throw new OpenVsxRegistryException($"Blocked insecure redirect target '{nextUri}': {redirectErr}");

                currentUri = validatedNext!;
                continue;
            }

            return response;
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private async Task<OpenVsxExtensionDetail?> TryFetchExtensionDetailAsync(Uri uri, CancellationToken ct)
    {
        using var response = await SendSafeAsync(
            uri,
            HttpCompletionOption.ResponseHeadersRead,
            Options.RequestTimeout,
            "application/json",
            ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        var bytes = await ReadBoundedBytesAsync(response.Content, MaxJsonResponseBytes, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var serverErr = TryExtractJsonError(bytes);
            throw new OpenVsxRegistryException(
                serverErr ?? $"Open VSX extension lookup failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                response.StatusCode);
        }

        return ParseExtensionDetail(bytes);
    }

    private Uri BuildExtensionDetailUri(string ns, string name, string? version, string? targetPlatform)
    {
        var sb = new StringBuilder(BaseUrl.Length + 64);
        sb.Append(BaseUrl);
        sb.Append("/api/");
        sb.Append(Uri.EscapeDataString(ns));
        sb.Append('/');
        sb.Append(Uri.EscapeDataString(name));

        if (!string.IsNullOrWhiteSpace(targetPlatform))
        {
            sb.Append('/');
            sb.Append(Uri.EscapeDataString(targetPlatform));
        }

        if (!string.IsNullOrWhiteSpace(version))
        {
            sb.Append('/');
            sb.Append(Uri.EscapeDataString(version));
        }

        return new Uri(sb.ToString(), UriKind.Absolute);
    }

    private OpenVsxSearchResult ParseSearchResult(byte[] jsonBytes, int defaultOffset)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new OpenVsxRegistryException("Open VSX search response root must be a JSON object.");

            if (TryGetNonEmptyString(root, "error", out var errorText))
                throw new OpenVsxRegistryException(errorText!);

            int offset = TryGetInt32(root, "offset") ?? defaultOffset;
            var list = new List<OpenVsxExtensionSummary>();
            int scannedCount = 0;

            if (root.TryGetProperty("extensions", out var extensionsElem) && extensionsElem.ValueKind == JsonValueKind.Array)
            {
                scannedCount = extensionsElem.GetArrayLength();
                foreach (var item in extensionsElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    if (TryParseSummary(item, out var summary))
                        list.Add(summary!);
                }
            }

            int totalSize = TryGetInt32(root, "totalSize") ?? list.Count;
            return new OpenVsxSearchResult(
                Offset: Math.Max(0, offset),
                TotalSize: Math.Max(list.Count, totalSize),
                Extensions: list,
                ScannedCount: scannedCount);
        }
        catch (JsonException ex)
        {
            throw new OpenVsxRegistryException($"Failed to parse Open VSX search JSON: {ex.Message}", innerException: ex);
        }
    }

    private OpenVsxExtensionDetail ParseExtensionDetail(byte[] jsonBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new OpenVsxRegistryException("Open VSX extension response root must be a JSON object.");

            if (TryGetNonEmptyString(root, "error", out var errorText))
                throw new OpenVsxRegistryException(errorText!);

            if (!TryParseSummary(root, out var summary))
                throw new OpenVsxRegistryException("Open VSX extension response is missing required namespace or name fields.");

            var allVersions = ParseAllVersions(root);
            var downloads = ParsePlatformUrlDictionary(root, "downloads");
            var downloadSizes = ParsePlatformSizeDictionary(root, "downloadSizes");

            string? enginesVscode = null;
            if (root.TryGetProperty("engines", out var engines) && engines.ValueKind == JsonValueKind.Object)
            {
                if (TryGetNonEmptyString(engines, "vscode", out var vscodeRange))
                    enginesVscode = vscodeRange;
            }

            var categories = ParseStringList(root, "categories");
            var tags = ParseStringList(root, "tags");
            var dependencies = ParseExtensionIdReferences(root, "dependencies");
            var bundledExtensions = ParseExtensionIdReferences(root, "bundledExtensions");

            string? license = TryGetNonEmptyString(root, "license", out var lic) ? lic : null;
            string? repository = TryGetNonEmptyString(root, "repository", out var repo) ? repo : null;
            string? homepage = TryGetNonEmptyString(root, "homepage", out var home) ? home : null;
            string? bugsUrl = TryGetNonEmptyString(root, "bugs", out var bugs) ? bugs : null;
            string? namespaceDisplayName = TryGetNonEmptyString(root, "namespaceDisplayName", out var nsDisp) ? nsDisp : null;
            int? reviewCount = TryGetInt64(root, "reviewCount") is { } rc and >= 0 ? (int)Math.Min(rc, int.MaxValue) : null;

            string? readmeUrl = null;
            string? changelogUrl = null;
            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object)
            {
                if (TryGetNonEmptyString(files, "readme", out var rawReadme))
                    readmeUrl = ResolveOptionalUrl(rawReadme);
                if (TryGetNonEmptyString(files, "changelog", out var rawChangelog))
                    changelogUrl = ResolveOptionalUrl(rawChangelog);
            }

            return new OpenVsxExtensionDetail(
                Namespace: summary!.Namespace,
                Name: summary.Name,
                ExtensionId: summary.ExtensionId,
                Version: summary.Version,
                DisplayName: summary.DisplayName,
                Description: summary.Description,
                DownloadCount: summary.DownloadCount,
                AverageRating: summary.AverageRating,
                Timestamp: summary.Timestamp,
                Verified: summary.Verified,
                Deprecated: summary.Deprecated,
                PreRelease: summary.PreRelease,
                TargetPlatform: summary.TargetPlatform,
                IconUrl: summary.IconUrl,
                DetailUrl: summary.DetailUrl,
                AllVersions: allVersions,
                Downloads: downloads,
                DownloadSizes: downloadSizes,
                EnginesVscode: enginesVscode,
                Categories: categories,
                Dependencies: dependencies,
                BundledExtensions: bundledExtensions,
                License: license,
                Repository: repository,
                Homepage: homepage,
                ReadmeUrl: readmeUrl,
                DownloadUrl: summary.DownloadUrl,
                Sha256Url: summary.Sha256Url,
                ChangelogUrl: changelogUrl,
                ReviewCount: reviewCount,
                BugsUrl: bugsUrl,
                NamespaceDisplayName: namespaceDisplayName,
                AdvertisesWorkbenchLanguagePack: categories.Contains(OpenVsxWorkbenchLanguagePack.Category, StringComparer.OrdinalIgnoreCase) &&
                    tags.Contains(OpenVsxWorkbenchLanguagePack.Tag, StringComparer.OrdinalIgnoreCase),
                Tags: tags);
        }
        catch (JsonException ex)
        {
            throw new OpenVsxRegistryException($"Failed to parse Open VSX extension detail JSON: {ex.Message}", innerException: ex);
        }
    }

    private bool TryParseSummary(JsonElement obj, out OpenVsxExtensionSummary? summary)
    {
        summary = null;
        if (!TryGetNonEmptyString(obj, "namespace", out var ns) ||
            !TryGetNonEmptyString(obj, "name", out var name))
        {
            return false;
        }

        string version = TryGetNonEmptyString(obj, "version", out var ver) ? ver! : "0.0.0";
        string displayName = TryGetNonEmptyString(obj, "displayName", out var disp) ? disp! : name!;
        string description = TryGetString(obj, "description") ?? string.Empty;
        long downloadCount = TryGetInt64(obj, "downloadCount") ?? 0L;
        double? averageRating = TryGetDouble(obj, "averageRating");

        DateTimeOffset? timestamp = null;
        if (TryGetNonEmptyString(obj, "timestamp", out var tsText) &&
            DateTimeOffset.TryParse(tsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTs))
        {
            timestamp = parsedTs;
        }

        bool verified = TryGetBool(obj, "verified") ?? false;
        bool deprecated = TryGetBool(obj, "deprecated") ?? false;
        bool preRelease = TryGetBool(obj, "preRelease") ?? false;
        string targetPlatform = TryGetNonEmptyString(obj, "targetPlatform", out var tp)
            ? ExtensionTargetPlatform.Normalize(tp)
            : ExtensionTargetPlatform.Universal;

        string? detailUrl = TryGetNonEmptyString(obj, "url", out var urlVal) ? ResolveOptionalUrl(urlVal) : null;
        string? downloadUrl = null;
        string? sha256Url = null;
        string? iconUrl = null;

        if (obj.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Object)
        {
            if (TryGetNonEmptyString(files, "download", out var dl))
                downloadUrl = ResolveOptionalUrl(dl);
            if (TryGetNonEmptyString(files, "sha256", out var sha))
                sha256Url = ResolveOptionalUrl(sha);
            if (TryGetNonEmptyString(files, "icon", out var ico))
                iconUrl = ResolveOptionalUrl(ico);
        }

        summary = new OpenVsxExtensionSummary(
            Namespace: ns!,
            Name: name!,
            ExtensionId: $"{ns}.{name}",
            Version: version,
            DisplayName: displayName,
            Description: description,
            DownloadCount: Math.Max(0, downloadCount),
            AverageRating: averageRating,
            Timestamp: timestamp,
            Verified: verified,
            Deprecated: deprecated,
            PreRelease: preRelease,
            DownloadUrl: downloadUrl,
            Sha256Url: sha256Url,
            IconUrl: iconUrl,
            DetailUrl: detailUrl,
            TargetPlatform: targetPlatform);
        return true;
    }

    private IReadOnlyDictionary<string, string> ParseAllVersions(JsonElement root)
    {
        if (!root.TryGetProperty("allVersions", out var prop))
            return EmptyStringMap;

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (prop.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in prop.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.Value.GetString()))
                    dict[entry.Name] = ResolveOptionalUrl(entry.Value.GetString()!) ?? entry.Value.GetString()!;
            }
        }
        else if (prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    TryGetNonEmptyString(item, "version", out var v) &&
                    TryGetNonEmptyString(item, "url", out var u))
                {
                    dict[v!] = ResolveOptionalUrl(u!) ?? u!;
                }
            }
        }

        return dict.Count == 0 ? EmptyStringMap : new ReadOnlyDictionary<string, string>(dict);
    }

    private IReadOnlyDictionary<string, string> ParsePlatformUrlDictionary(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Object)
            return EmptyStringMap;

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in prop.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String)
            {
                var raw = entry.Value.GetString();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var key = ExtensionTargetPlatform.Normalize(entry.Name);
                    dict[key] = ResolveOptionalUrl(raw) ?? raw.Trim();
                }
            }
        }

        return dict.Count == 0 ? EmptyStringMap : new ReadOnlyDictionary<string, string>(dict);
    }

    private static IReadOnlyDictionary<string, long> ParsePlatformSizeDictionary(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Object)
            return EmptyLongMap;

        var dict = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in prop.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt64(out var val) && val >= 0)
            {
                var key = ExtensionTargetPlatform.Normalize(entry.Name);
                dict[key] = val;
            }
        }

        return dict.Count == 0 ? EmptyLongMap : new ReadOnlyDictionary<string, long>(dict);
    }

    private static IReadOnlyList<string> ParseStringList(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s))
                    list.Add(s);
            }
        }
        return list;
    }

    private static IReadOnlyList<string> ParseExtensionIdReferences(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var raw = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(raw))
                    list.Add(raw);
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (TryGetNonEmptyString(item, "namespace", out var ns) &&
                    (TryGetNonEmptyString(item, "extension", out var ext) || TryGetNonEmptyString(item, "name", out ext)))
                {
                    list.Add($"{ns}.{ext}");
                }
            }
        }
        return list;
    }

    private string? ResolveOptionalUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        var trimmed = rawUrl.Trim();
        // Resolve rooted relative registry paths ("/api/...") against BaseUri, while preserving
        // explicit absolute schemes (including disallowed ones like file:// or http://) untouched
        // so security validators can explicitly inspect and reject them.
        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
            return new Uri(baseUri, trimmed).AbsoluteUri;

        return trimmed;
    }

    private static string? ResolveSha256ForSelection(
        OpenVsxExtensionDetail detail,
        string selectedUrl,
        string selectedPlatform)
    {
        if (string.IsNullOrWhiteSpace(detail.Sha256Url))
            return null;

        var trimmedSha = detail.Sha256Url.Trim();

        // When files.download matches selectedUrl, or files.download was omitted, or detail.TargetPlatform
        // matches selectedPlatform, files.sha256 applies directly to this selected download.
        if (string.IsNullOrWhiteSpace(detail.DownloadUrl) ||
            string.Equals(selectedUrl, detail.DownloadUrl.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ExtensionTargetPlatform.Normalize(detail.TargetPlatform), selectedPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return trimmedSha;
        }

        // Otherwise files.sha256 belongs to a different platform's files.download; avoid mismatched verification.
        return null;
    }

    private static long? TryGetDownloadSize(OpenVsxExtensionDetail detail, string platform)
    {
        if (detail.DownloadSizes is { Count: > 0 } && detail.DownloadSizes.TryGetValue(platform, out var size) && size > 0)
            return size;
        return null;
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } cl && cl > maxBytes)
            throw new OpenVsxRegistryException($"Registry response size ({cl} bytes) exceeds limit ({maxBytes} bytes).");

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
                if (total > maxBytes)
                    throw new OpenVsxRegistryException($"Registry response exceeded maximum allowed size ({maxBytes} bytes).");
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TryParseSha256Digest(string rawText, out string? hexDigest)
    {
        hexDigest = null;
        if (string.IsNullOrWhiteSpace(rawText))
            return false;

        var trimmed = rawText.Trim();

        // Standard Open VSX / sha256sum format: "<64-hex>" or "<64-hex>  filename.vsix"
        int firstSep = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
        var firstToken = firstSep < 0 ? trimmed : trimmed[..firstSep];
        if (IsValidSha256Hex(firstToken))
        {
            hexDigest = firstToken.ToLowerInvariant();
            return true;
        }

        // BSD format fallback: "SHA256 (file.vsix) = <64-hex>"
        int eqIdx = trimmed.LastIndexOf('=');
        if (eqIdx >= 0 && eqIdx + 1 < trimmed.Length)
        {
            var trailing = trimmed[(eqIdx + 1)..].Trim();
            if (IsValidSha256Hex(trailing))
            {
                hexDigest = trailing.ToLowerInvariant();
                return true;
            }
        }

        return false;
    }

    private static bool IsValidSha256Hex(string token)
    {
        if (token.Length != 64)
            return false;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (!((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F')))
                return false;
        }
        return true;
    }

    private static string ValidatePathSegment(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Value cannot be null or whitespace.", paramName);

        var trimmed = value.Trim();
        if (trimmed is "." or ".." ||
            trimmed.IndexOfAny(['/', '\\', '?', '#', '\r', '\n', '\0']) >= 0)
        {
            throw new ArgumentException($"Invalid Open VSX path segment '{value}'.", paramName);
        }

        return trimmed;
    }

    private static string FormatSortBy(OpenVsxSortBy sortBy) => sortBy switch
    {
        OpenVsxSortBy.Relevance => "relevance",
        OpenVsxSortBy.DownloadCount => "downloadCount",
        OpenVsxSortBy.AverageRating => "averageRating",
        OpenVsxSortBy.Timestamp => "timestamp",
        _ => "downloadCount",
    };

    private static string? TryExtractJsonError(byte[] jsonBytes)
    {
        if (jsonBytes.Length == 0)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                TryGetNonEmptyString(doc.RootElement, "error", out var err))
            {
                return err;
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryGetNonEmptyString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var raw = prop.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                value = raw.Trim();
                return true;
            }
        }
        return false;
    }

    private static int? TryGetInt32(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : null;

    private static long? TryGetInt64(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : null;

    private static double? TryGetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var val) && double.IsFinite(val)
            ? val
            : null;

    private static bool? TryGetBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop)
            ? prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static bool TryCompareNumericSegments(string left, string right, out int comparison)
    {
        comparison = 0;
        var leftCore = left.Split(['-', '+'], 2)[0];
        var rightCore = right.Split(['-', '+'], 2)[0];
        var leftParts = leftCore.Split('.');
        var rightParts = rightCore.Split('.');
        if (leftParts.Length == 0 || rightParts.Length == 0)
            return false;

        int maxLen = Math.Max(leftParts.Length, rightParts.Length);
        for (int i = 0; i < maxLen; i++)
        {
            long lv = 0;
            long rv = 0;
            if (i < leftParts.Length && !long.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out lv))
                return false;
            if (i < rightParts.Length && !long.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out rv))
                return false;

            int cmp = lv.CompareTo(rv);
            if (cmp != 0)
            {
                comparison = cmp;
                return true;
            }
        }

        return true;
    }

    private static string SanitizeFileComponent(string value)
    {
        var chars = value.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                chars[i] = '_';
        }
        var sanitized = new string(chars).Trim('.');
        if (sanitized.Length > 80)
            sanitized = sanitized[..80];
        return string.IsNullOrEmpty(sanitized) ? "extension" : sanitized;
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
            // Best-effort cleanup of transient files.
        }
    }
}
