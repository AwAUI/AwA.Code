using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.Updates;

/// <summary>
/// Result of downloading and SHA-256 verifying a release archive.
/// </summary>
public sealed record UpdateDownloadResult(
    string ArchivePath,
    long BytesDownloaded,
    string ActualSha256,
    bool ChecksumVerified);

/// <summary>
/// Reflection-free, Native AOT-safe update feed client supporting both GitHub Releases REST API
/// (<c>/repos/{owner}/{repo}/releases/latest</c> &amp; <c>/releases</c>) and custom JSON manifests
/// (<c>update-manifest.json</c>). Enforces HTTPS (or loopback HTTP for local tests), safe redirects,
/// bounded responses, and SHA-256 verification.
/// </summary>
public sealed class GitHubReleaseUpdateClient : IDisposable
{
    private const int MaxJsonResponseBytes = 4 * 1024 * 1024;
    private const int MaxChecksumsResponseBytes = 256 * 1024;
    private const int MaxRedirects = 5;
    private const int CopyBufferSize = 81920;

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private bool disposed;

    public GitHubReleaseUpdateClient()
        : this(CreateDefaultHandler(), disposeHandler: true)
    {
    }

    public GitHubReleaseUpdateClient(HttpMessageHandler handler, bool disposeHandler = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        httpClient = new HttpClient(handler, disposeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        ownsHttpClient = true;
    }

    public GitHubReleaseUpdateClient(HttpClient httpClient, bool disposeClient = false)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        this.httpClient = httpClient;
        ownsHttpClient = disposeClient;
    }

    /// <summary>Localizes user-visible error messages; English when <see langword="null"/>.</summary>
    public UiLocalizer? Localizer { get; init; }

    /// <summary>
    /// Queries the configured feed (custom manifest URL or GitHub Releases API) and returns
    /// the newest applicable release, or <see langword="null"/> if no release exists yet.
    /// </summary>
    public async Task<UpdateReleaseInfo?> GetLatestReleaseAsync(
        UpdateFeedOptions options,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        var rid = string.IsNullOrWhiteSpace(options.RuntimeIdentifier)
            ? AppVersionInfo.Current.RuntimeIdentifier
            : options.RuntimeIdentifier.Trim().ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(options.FeedUrl))
        {
            var customUri = ValidateAndNormalizeUri(options.FeedUrl, "update.feedUrl", Localizer);
            return await FetchFromCustomFeedOrGitHubEndpointAsync(customUri, options, rid, ct).ConfigureAwait(false);
        }

        var apiBase = ValidateAndNormalizeUri(
            string.IsNullOrWhiteSpace(options.GitHubApiBaseUrl)
                ? UpdateFeedOptions.DefaultGitHubApiBaseUrl
                : options.GitHubApiBaseUrl,
            nameof(options.GitHubApiBaseUrl),
            Localizer);

        var repo = ValidateRepositorySlug(options.Repository);
        var endpointPath = options.Channel == UpdateChannel.Prerelease
            ? $"/repos/{repo}/releases?per_page=15"
            : $"/repos/{repo}/releases/latest";

        var baseText = apiBase.GetLeftPart(UriPartial.Authority) + apiBase.AbsolutePath.TrimEnd('/');
        var requestUri = new Uri(baseText + endpointPath, UriKind.Absolute);

        using var timeoutCts = CreateTimeoutCts(options.RequestTimeout, ct);
        using var response = await SendSafeAsync(
            requestUri,
            HttpCompletionOption.ResponseHeadersRead,
            "application/vnd.github+json",
            timeoutCts.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        EnsureSuccessOrThrow(response, Localizer.Text("core.update.checkFailedPrefix", "Checking for updates failed"));
        var bytes = await ReadBoundedBytesAsync(response, MaxJsonResponseBytes, timeoutCts.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);

        UpdateReleaseInfo? release = doc.RootElement.ValueKind switch
        {
            JsonValueKind.Object => ParseGitHubReleaseObject(doc.RootElement, rid),
            JsonValueKind.Array => SelectBestGitHubRelease(doc.RootElement, options.Channel, rid),
            _ => null,
        };

        if (release is null)
            return null;

        return await EnrichChecksumIfNeededAsync(release, options, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads <paramref name="asset"/> to <paramref name="destinationArchivePath"/> via a temporary
    /// <c>.part</c> file, computing SHA-256 on the fly and verifying against <see cref="UpdateAssetInfo.ExpectedSha256"/>
    /// when present.
    /// </summary>
    public async Task<UpdateDownloadResult> DownloadAssetAsync(
        UpdateAssetInfo asset,
        string destinationArchivePath,
        UpdateFeedOptions options,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationArchivePath);
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        var downloadUri = ValidateAndNormalizeUri(asset.DownloadUrl, nameof(asset.DownloadUrl), Localizer);
        var fullDestination = Path.GetFullPath(destinationArchivePath);
        var parentDir = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrWhiteSpace(parentDir))
            Directory.CreateDirectory(parentDir);

        var tempPath = fullDestination + $".part-{Guid.NewGuid():N}";
        long maxBytes = Math.Max(1024 * 1024, options.MaxPackageBytes);

        try
        {
            using var timeoutCts = CreateTimeoutCts(options.DownloadTimeout, ct);
            var dlToken = timeoutCts.Token;

            using var response = await SendSafeAsync(
                downloadUri,
                HttpCompletionOption.ResponseHeadersRead,
                "application/octet-stream",
                dlToken).ConfigureAwait(false);

            EnsureSuccessOrThrow(response, Localizer.Text("core.update.downloadPackageFailedPrefix", "Downloading the update package failed"));

            long? contentLength = response.Content.Headers.ContentLength ?? (asset.SizeBytes > 0 ? asset.SizeBytes : null);
            if (contentLength.HasValue && contentLength.Value > maxBytes)
                throw new InvalidOperationException(Localizer.Text(
                    "core.update.packageTooLarge",
                    "The update package ({0} bytes) exceeds the safety limit ({1} bytes).",
                    contentLength.Value,
                    maxBytes));

            long received = 0;
            string actualSha256;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var remoteStream = await response.Content.ReadAsStreamAsync(dlToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                useAsync: true))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    long lastReportedBytes = -1;
                    while (true)
                    {
                        int read = await remoteStream.ReadAsync(buffer.AsMemory(0, CopyBufferSize), dlToken).ConfigureAwait(false);
                        if (read <= 0)
                            break;

                        received += read;
                        if (received > maxBytes)
                            throw new InvalidOperationException(Localizer.Text(
                                "core.update.downloadExceededLimit",
                                "The update download exceeded the maximum allowed size ({0} bytes).",
                                maxBytes));

                        sha.AppendData(buffer, 0, read);
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), dlToken).ConfigureAwait(false);

                        if (progress is not null &&
                            (lastReportedBytes < 0 || received - lastReportedBytes >= 256 * 1024 || (contentLength.HasValue && received >= contentLength.Value)))
                        {
                            lastReportedBytes = received;
                            progress.Report(new UpdateProgress(received, contentLength, "downloading"));
                        }
                    }

                    await fileStream.FlushAsync(dlToken).ConfigureAwait(false);
                    actualSha256 = Convert.ToHexStringLower(sha.GetHashAndReset());
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (received == 0)
                throw new InvalidOperationException(Localizer.Text("core.update.downloadEmpty", "The downloaded update package is empty."));

            progress?.Report(new UpdateProgress(received, contentLength ?? received, "verifying"));

            bool checksumVerified = false;
            if (!string.IsNullOrWhiteSpace(asset.ExpectedSha256))
            {
                var expected = NormalizeSha256(asset.ExpectedSha256);
                if (expected is null)
                    throw new InvalidOperationException(Localizer.Text(
                        "core.update.invalidExpectedSha256",
                        "Invalid expected SHA-256 checksum: '{0}'. Installation aborted.",
                        asset.ExpectedSha256));

                if (!string.Equals(actualSha256, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(Localizer.Text(
                        "core.update.sha256Mismatch",
                        "Update package SHA-256 verification failed: expected {0}, got {1}. Installation aborted.",
                        expected,
                        actualSha256));
                }
                checksumVerified = true;
            }

            File.Move(tempPath, fullDestination, overwrite: true);
            return new UpdateDownloadResult(fullDestination, received, actualSha256, checksumVerified);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDeleteFile(tempPath);
            throw new TimeoutException(Localizer.Text(
                "core.update.downloadTimeout",
                "Downloading the update package timed out (more than {0} seconds).",
                (int)options.DownloadTimeout.TotalSeconds));
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    private async Task<UpdateReleaseInfo?> FetchFromCustomFeedOrGitHubEndpointAsync(
        Uri feedUri,
        UpdateFeedOptions options,
        string rid,
        CancellationToken ct)
    {
        using var timeoutCts = CreateTimeoutCts(options.RequestTimeout, ct);
        using var response = await SendSafeAsync(
            feedUri,
            HttpCompletionOption.ResponseHeadersRead,
            "application/json",
            timeoutCts.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        EnsureSuccessOrThrow(response, Localizer.Text("core.update.fetchManifestFailedPrefix", "Fetching the update manifest failed"));
        var bytes = await ReadBoundedBytesAsync(response, MaxJsonResponseBytes, timeoutCts.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes);

        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            var fromList = SelectBestGitHubRelease(doc.RootElement, options.Channel, rid);
            return fromList is null ? null : await EnrichChecksumIfNeededAsync(fromList, options, ct).ConfigureAwait(false);
        }

        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;

        // Detect AwA.Code update-manifest.json format (has "version" and "platforms" / "assets" map)
        if (doc.RootElement.TryGetProperty("platforms", out var platformsEl) &&
            platformsEl.ValueKind == JsonValueKind.Object)
        {
            return ParseUpdateManifestObject(doc.RootElement, rid, feedUri);
        }

        // Otherwise treat as a single GitHub Release JSON object
        var release = ParseGitHubReleaseObject(doc.RootElement, rid);
        return release is null ? null : await EnrichChecksumIfNeededAsync(release, options, ct).ConfigureAwait(false);
    }

    private async Task<UpdateReleaseInfo> EnrichChecksumIfNeededAsync(
        UpdateReleaseInfo release,
        UpdateFeedOptions options,
        CancellationToken ct)
    {
        if (release.Asset is null || !string.IsNullOrWhiteSpace(release.Asset.ExpectedSha256))
            return release;

        // Priority 1: update-manifest.json asset in the release
        if (!string.IsNullOrWhiteSpace(release.ManifestAssetUrl))
        {
            try
            {
                var manifestUri = ValidateAndNormalizeUri(release.ManifestAssetUrl, "manifestAssetUrl", Localizer);
                using var timeoutCts = CreateTimeoutCts(options.RequestTimeout, ct);
                using var response = await SendSafeAsync(
                    manifestUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    "application/json",
                    timeoutCts.Token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var bytes = await ReadBoundedBytesAsync(response, MaxChecksumsResponseBytes, timeoutCts.Token).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(bytes);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var manifestRelease = ParseUpdateManifestObject(doc.RootElement, release.Asset.RuntimeIdentifier, manifestUri);
                        if (manifestRelease?.Asset is { ExpectedSha256: { Length: 64 } manifestSha })
                        {
                            return release with
                            {
                                Asset = release.Asset with { ExpectedSha256 = manifestSha },
                            };
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to SHA256SUMS.txt if manifest lookup fails.
            }
        }

        // Priority 2: SHA256SUMS.txt asset in the release
        if (!string.IsNullOrWhiteSpace(release.ChecksumsAssetUrl))
        {
            try
            {
                var sumsUri = ValidateAndNormalizeUri(release.ChecksumsAssetUrl, "checksumsAssetUrl", Localizer);
                using var timeoutCts = CreateTimeoutCts(options.RequestTimeout, ct);
                using var response = await SendSafeAsync(
                    sumsUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    "text/plain",
                    timeoutCts.Token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var bytes = await ReadBoundedBytesAsync(response, MaxChecksumsResponseBytes, timeoutCts.Token).ConfigureAwait(false);
                    var text = System.Text.Encoding.UTF8.GetString(bytes);
                    if (TryFindChecksumInSumsFile(text, release.Asset.Name, out var sha256))
                    {
                        return release with
                        {
                            Asset = release.Asset with { ExpectedSha256 = sha256 },
                        };
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Best-effort checksum enrichment when asset digest was absent.
            }
        }

        return release;
    }

    internal static UpdateReleaseInfo? ParseUpdateManifestObject(JsonElement root, string rid, Uri? manifestBaseUri = null)
    {
        var rawVersion = TryGetString(root, "version") ?? TryGetString(root, "tag");
        if (!AppVersionInfo.TryParseVersionTag(rawVersion, out var version))
            return null;

        var tagName = TryGetString(root, "tag") ?? $"v{version}";
        var name = TryGetString(root, "name") ?? $"AwA Code v{version}";
        var notes = TryGetString(root, "releaseNotes") ?? TryGetString(root, "notes") ?? string.Empty;
        var htmlUrl = TryGetString(root, "htmlUrl") ?? TryGetString(root, "releaseNotesUrl") ?? string.Empty;
        var channelText = TryGetString(root, "channel");
        bool isPrerelease = TryGetBool(root, "prerelease")
            ?? (!string.IsNullOrEmpty(version.PreRelease) ||
                string.Equals(channelText, "prerelease", StringComparison.OrdinalIgnoreCase));

        DateTimeOffset? publishedAt = null;
        if (TryGetString(root, "publishedAt") is { } pubStr &&
            DateTimeOffset.TryParse(pubStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedPub))
        {
            publishedAt = parsedPub;
        }

        UpdateAssetInfo? matchedAsset = null;
        if (root.TryGetProperty("platforms", out var platformsEl) && platformsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in platformsEl.EnumerateObject())
            {
                if (!string.Equals(prop.Name, rid, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var fileName = TryGetString(prop.Value, "fileName") ?? TryGetString(prop.Value, "name");
                var downloadUrl = TryGetString(prop.Value, "url") ?? TryGetString(prop.Value, "downloadUrl");
                if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(downloadUrl))
                    continue;

                if (manifestBaseUri is not null &&
                    Uri.TryCreate(downloadUrl, UriKind.RelativeOrAbsolute, out var parsedUrl) &&
                    !parsedUrl.IsAbsoluteUri)
                {
                    downloadUrl = new Uri(manifestBaseUri, parsedUrl).AbsoluteUri;
                }

                long size = TryGetInt64(prop.Value, "size") ?? 0;
                var sha = NormalizeSha256(TryGetString(prop.Value, "sha256"));
                var format = DetectArchiveFormat(fileName, TryGetString(prop.Value, "format"));
                if (format == UpdateArchiveFormat.Unknown)
                    continue;

                matchedAsset = new UpdateAssetInfo(
                    Name: fileName,
                    DownloadUrl: downloadUrl,
                    SizeBytes: size,
                    RuntimeIdentifier: rid,
                    Format: format,
                    ExpectedSha256: sha);
                break;
            }
        }

        return new UpdateReleaseInfo(
            TagName: tagName,
            Version: version,
            Name: name,
            ReleaseNotes: notes,
            HtmlUrl: htmlUrl,
            PublishedAt: publishedAt,
            IsPrerelease: isPrerelease,
            Asset: matchedAsset);
    }

    internal static UpdateReleaseInfo? SelectBestGitHubRelease(
        JsonElement arrayRoot,
        UpdateChannel channel,
        string rid)
    {
        UpdateReleaseInfo? best = null;
        foreach (var item in arrayRoot.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            if (TryGetBool(item, "draft") == true)
                continue;

            bool isPrerelease = TryGetBool(item, "prerelease") == true;
            if (channel == UpdateChannel.Stable && isPrerelease)
                continue;

            var parsed = ParseGitHubReleaseObject(item, rid);
            if (parsed is null)
                continue;

            if (channel == UpdateChannel.Stable && !string.IsNullOrEmpty(parsed.Version.PreRelease))
                continue;

            if (best is null || parsed.Version.CompareTo(best.Version) > 0)
                best = parsed;
        }

        return best;
    }

    internal static UpdateReleaseInfo? ParseGitHubReleaseObject(JsonElement root, string rid)
    {
        if (TryGetBool(root, "draft") == true)
            return null;

        var tagName = TryGetString(root, "tag_name");
        if (!AppVersionInfo.TryParseVersionTag(tagName, out var version))
            return null;

        var name = TryGetString(root, "name");
        if (string.IsNullOrWhiteSpace(name))
            name = $"AwA Code v{version}";

        var notes = TryGetString(root, "body") ?? string.Empty;
        var htmlUrl = TryGetString(root, "html_url") ?? string.Empty;
        bool isPrerelease = TryGetBool(root, "prerelease") == true || !string.IsNullOrEmpty(version.PreRelease);

        DateTimeOffset? publishedAt = null;
        var pubStr = TryGetString(root, "published_at") ?? TryGetString(root, "created_at");
        if (!string.IsNullOrWhiteSpace(pubStr) &&
            DateTimeOffset.TryParse(pubStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedPub))
        {
            publishedAt = parsedPub;
        }

        UpdateAssetInfo? bestAsset = null;
        int bestScore = -1;
        string? checksumsUrl = null;
        string? manifestUrl = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var assetEl in assetsEl.EnumerateArray())
            {
                if (assetEl.ValueKind != JsonValueKind.Object)
                    continue;

                var assetName = TryGetString(assetEl, "name");
                var downloadUrl = TryGetString(assetEl, "browser_download_url");
                if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(downloadUrl))
                    continue;

                if (assetName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                    assetName.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = downloadUrl;
                    continue;
                }

                if (assetName.Equals("update-manifest.json", StringComparison.OrdinalIgnoreCase))
                {
                    manifestUrl = downloadUrl;
                    continue;
                }

                int score = ScoreAssetForRid(assetName, rid);
                if (score <= bestScore)
                    continue;

                long size = TryGetInt64(assetEl, "size") ?? 0;
                var digest = NormalizeSha256(TryGetString(assetEl, "digest"));
                var format = DetectArchiveFormat(assetName, null);
                if (format == UpdateArchiveFormat.Unknown)
                    continue;

                bestScore = score;
                bestAsset = new UpdateAssetInfo(
                    Name: assetName,
                    DownloadUrl: downloadUrl,
                    SizeBytes: size,
                    RuntimeIdentifier: rid,
                    Format: format,
                    ExpectedSha256: digest);
            }
        }

        return new UpdateReleaseInfo(
            TagName: tagName!,
            Version: version,
            Name: name,
            ReleaseNotes: notes,
            HtmlUrl: htmlUrl,
            PublishedAt: publishedAt,
            IsPrerelease: isPrerelease,
            Asset: bestAsset,
            ChecksumsAssetUrl: checksumsUrl,
            ManifestAssetUrl: manifestUrl);
    }

    internal static int ScoreAssetForRid(string assetName, string rid)
    {
        var lower = assetName.ToLowerInvariant();
        if (lower.EndsWith(".sha256", StringComparison.Ordinal) ||
            lower.EndsWith(".sig", StringComparison.Ordinal) ||
            lower.EndsWith(".asc", StringComparison.Ordinal) ||
            lower.EndsWith(".pdb", StringComparison.Ordinal) ||
            lower.EndsWith(".dsym.zip", StringComparison.Ordinal))
        {
            return -1;
        }

        var normalizedRid = rid.Trim().ToLowerInvariant();
        bool matchesRid = lower.Contains(normalizedRid, StringComparison.Ordinal);
        if (!matchesRid)
        {
            // Support common aliases like macos-arm64 / linux-amd64
            if (normalizedRid == "osx-arm64" && lower.Contains("macos-arm64", StringComparison.Ordinal))
                matchesRid = true;
            else if (normalizedRid == "osx-x64" && (lower.Contains("macos-x64", StringComparison.Ordinal) || lower.Contains("osx-amd64", StringComparison.Ordinal)))
                matchesRid = true;
            else if (normalizedRid == "linux-x64" && lower.Contains("linux-amd64", StringComparison.Ordinal))
                matchesRid = true;
            else if (normalizedRid == "linux-arm64" && lower.Contains("linux-aarch64", StringComparison.Ordinal))
                matchesRid = true;
        }

        if (!matchesRid)
            return -1;

        var format = DetectArchiveFormat(lower, null);
        if (format == UpdateArchiveFormat.Unknown)
            return -1;

        int score = 10;
        if (lower.StartsWith("awa.code-", StringComparison.Ordinal) || lower.StartsWith("awa-code-", StringComparison.Ordinal))
            score += 5;

        if (normalizedRid.StartsWith("linux-", StringComparison.Ordinal) && format == UpdateArchiveFormat.TarGz)
            score += 3;
        else if (!normalizedRid.StartsWith("linux-", StringComparison.Ordinal) && format == UpdateArchiveFormat.Zip)
            score += 3;

        return score;
    }

    internal static bool TryFindChecksumInSumsFile(string sumsContent, string assetFileName, out string sha256)
    {
        sha256 = string.Empty;
        if (string.IsNullOrWhiteSpace(sumsContent) || string.IsNullOrWhiteSpace(assetFileName))
            return false;

        var targetName = Path.GetFileName(assetFileName.Trim());
        using var reader = new StringReader(sumsContent);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length < 66 || line.StartsWith('#'))
                continue;

            int sepIndex = line.IndexOfAny([' ', '\t']);
            if (sepIndex != 64)
                continue;

            var candidateHash = NormalizeSha256(line[..64]);
            if (candidateHash is null)
                continue;

            var rest = line[(sepIndex + 1)..].Trim().TrimStart('*');
            var entryName = Path.GetFileName(rest);
            if (string.Equals(entryName, targetName, StringComparison.OrdinalIgnoreCase))
            {
                sha256 = candidateHash;
                return true;
            }
        }

        return false;
    }

    internal static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["sha256:".Length..].Trim();

        if (trimmed.Length != 64)
            return null;

        foreach (char c in trimmed)
        {
            bool isHex = (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F');
            if (!isHex)
                return null;
        }

        return trimmed.ToLowerInvariant();
    }

    internal static UpdateArchiveFormat DetectArchiveFormat(string fileName, string? explicitFormat)
    {
        if (!string.IsNullOrWhiteSpace(explicitFormat))
        {
            return explicitFormat.Trim().ToLowerInvariant() switch
            {
                "zip" => UpdateArchiveFormat.Zip,
                "tar.gz" or "tgz" => UpdateArchiveFormat.TarGz,
                _ => UpdateArchiveFormat.Unknown,
            };
        }

        var lower = fileName.Trim().ToLowerInvariant();
        if (lower.EndsWith(".zip", StringComparison.Ordinal))
            return UpdateArchiveFormat.Zip;
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal))
            return UpdateArchiveFormat.TarGz;
        return UpdateArchiveFormat.Unknown;
    }

    internal static Uri ValidateAndNormalizeUri(string rawUrl, string parameterName, UiLocalizer? localizer = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException(
                localizer.Text("core.update.invalidFeedUrl", "Invalid update service URL: '{0}'.", rawUrl),
                parameterName);
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException(
                localizer.Text("core.update.feedUrlHasCredentials", "The update service URL must not contain embedded credentials."),
                parameterName);
        }

        bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isLoopbackHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

        if (!isHttps && !isLoopbackHttp)
        {
            throw new ArgumentException(
                localizer.Text(
                    "core.update.feedUrlRequiresHttps",
                    "The update service URL must use HTTPS (HTTP is allowed only for local loopback addresses)."),
                parameterName);
        }

        return uri;
    }

    private string ValidateRepositorySlug(string? repository)
    {
        var slug = string.IsNullOrWhiteSpace(repository)
            ? AppVersionInfo.DefaultRepository
            : repository.Trim().Trim('/');

        int slash = slug.IndexOf('/');
        if (slash <= 0 || slash == slug.Length - 1 || slug.IndexOf('/', slash + 1) >= 0)
        {
            throw new ArgumentException(
                Localizer.Text("core.update.invalidRepository", "Invalid GitHub repository '{0}'; expected owner/repo.", repository),
                nameof(repository));
        }

        return slug;
    }

    private static CancellationTokenSource CreateTimeoutCts(TimeSpan timeout, CancellationToken ct)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            linked.CancelAfter(timeout);
        return linked;
    }

    private async Task<HttpResponseMessage> SendSafeAsync(
        Uri initialUri,
        HttpCompletionOption completionOption,
        string acceptHeader,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        for (int redirect = 0; redirect <= MaxRedirects; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.Clear();
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("AwA.Code", AppVersionInfo.Current.VersionString));
            request.Headers.Accept.Clear();
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptHeader));

            var response = await httpClient.SendAsync(request, completionOption, ct).ConfigureAwait(false);
            if (IsRedirectStatus(response.StatusCode) && response.Headers.Location is { } location)
            {
                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                ValidateAndNormalizeUri(nextUri.AbsoluteUri, "redirectLocation", Localizer);
                response.Dispose();
                currentUri = nextUri;
                continue;
            }

            return response;
        }

        throw new InvalidOperationException(Localizer.Text(
            "core.update.tooManyRedirects",
            "Too many redirects for the update request (more than {0}).",
            MaxRedirects));
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private void EnsureSuccessOrThrow(HttpResponseMessage response, string operationPrefix)
    {
        if (response.IsSuccessStatusCode)
            return;

        if (response.StatusCode == HttpStatusCode.Forbidden &&
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
            remaining.Any(static v => string.Equals(v.Trim(), "0", StringComparison.Ordinal)))
        {
            throw new HttpRequestException(
                Localizer.Text("core.update.rateLimited", "{0}: GitHub API rate limit reached. Please try again later.", operationPrefix),
                null,
                response.StatusCode);
        }

        throw new HttpRequestException(
            Localizer.Text(
                "core.update.httpError",
                "{0}: the server returned HTTP {1} ({2}).",
                operationPrefix,
                (int)response.StatusCode,
                response.ReasonPhrase),
            null,
            response.StatusCode);
    }

    private async Task<byte[]> ReadBoundedBytesAsync(
        HttpResponseMessage response,
        int maxBytes,
        CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            throw new InvalidOperationException(Localizer.Text(
                "core.update.responseTooLarge",
                "The response size ({0} bytes) exceeds the safety limit ({1} bytes).",
                declared,
                maxBytes));

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long total = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, 16384), ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
                total += read;
                if (total > maxBytes)
                    throw new InvalidOperationException(Localizer.Text(
                        "core.update.responseExceededLimit",
                        "The response exceeded the safety limit ({0} bytes).",
                        maxBytes));
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool? TryGetBool(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private static long? TryGetInt64(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val)
            ? val
            : null;

    private static HttpMessageHandler CreateDefaultHandler() =>
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
        };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (ownsHttpClient)
            httpClient.Dispose();
    }
}
