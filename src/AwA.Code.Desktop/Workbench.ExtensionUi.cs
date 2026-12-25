using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using CoreTextRange = AwA.Code.Core.TextRange;
using Side = AwAUI.Controls.Primitives.Side;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

/// <summary>
/// Single official extension entry discovered from an <c>AwA.Extensions</c> GitHub Release
/// or a local <c>AwA.Extensions/artifacts/catalog.json</c> (or legacy <c>registry/catalog.json</c>).
/// </summary>
public sealed record OfficialExtensionCatalogEntry(
    string Id,
    string Publisher,
    string Name,
    string Version,
    string DisplayName,
    string Description,
    string VsixPath,
    string? ExpectedSha256,
    IReadOnlyList<string> Languages,
    int CommandCount,
    int SettingCount,
    string? DownloadUrl = null,
    string? Sha256Url = null,
    string? IconUrl = null,
    string? LocalIconPath = null,
    string? ReadmeUrl = null,
    string? LocalReadmePath = null,
    string? RepositoryUrl = null,
    long ByteLength = 0,
    string? ReleaseTag = null,
    IReadOnlyList<string>? Categories = null,
    string? AssetName = null)
{
    public bool VsixExists => !string.IsNullOrWhiteSpace(VsixPath) && File.Exists(VsixPath);
    public bool HasDownloadUrl => !string.IsNullOrWhiteSpace(DownloadUrl);
    public bool CanInstall => VsixExists || HasDownloadUrl;
}

/// <summary>
/// Immutable snapshot of official <c>AwA.Extensions</c> catalog entries (from GitHub Releases and/or local checkout).
/// </summary>
public sealed record OfficialExtensionCatalogSnapshot(
    string? CatalogPath,
    string Name,
    IReadOnlyList<OfficialExtensionCatalogEntry> Extensions,
    string? ReleaseTag = null,
    string? SourceUrl = null,
    bool IsFromRemoteRelease = false)
{
    public static OfficialExtensionCatalogSnapshot Empty { get; } =
        new(null, "AwA 官方扩展", Array.Empty<OfficialExtensionCatalogEntry>());

    public OfficialExtensionCatalogEntry? FindById(string extensionId)
    {
        if (string.IsNullOrWhiteSpace(extensionId))
            return null;
        for (int i = 0; i < Extensions.Count; i++)
        {
            if (string.Equals(Extensions[i].Id, extensionId, StringComparison.OrdinalIgnoreCase))
                return Extensions[i];
        }
        return null;
    }
}

/// <summary>
/// Safe, reflection-free read-only loader for local <c>../AwA.Extensions/artifacts/catalog.json</c>
/// (or legacy <c>registry/catalog.json</c> / <c>AWACODE_OFFICIAL_EXTENSIONS_CATALOG</c> override)
/// and merger for remote GitHub Release catalogs. Never throws when missing or malformed.
/// </summary>
public static class OfficialExtensionCatalogLoader
{
    public const string CatalogEnvVar = "AWACODE_OFFICIAL_EXTENSIONS_CATALOG";

    public static string? TryFindCatalogPath(string? explicitCatalogPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitCatalogPath))
        {
            var expanded = Path.GetFullPath(explicitCatalogPath.Trim());
            return File.Exists(expanded) ? expanded : null;
        }

        var envPath = Environment.GetEnvironmentVariable(CatalogEnvVar);
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            var expanded = Path.GetFullPath(envPath.Trim());
            return File.Exists(expanded) ? expanded : null;
        }

        string[] roots = [AppContext.BaseDirectory, Environment.CurrentDirectory];
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int r = 0; r < roots.Length; r++)
        {
            var current = roots[r];
            if (string.IsNullOrWhiteSpace(current))
                continue;

            try
            {
                var dir = new DirectoryInfo(Path.GetFullPath(current));
                for (int depth = 0; depth < 8 && dir is not null; depth++)
                {
                    if (visited.Add(dir.FullName))
                    {
                        var siblingArtifacts = Path.Combine(dir.FullName, "AwA.Extensions", "artifacts", "catalog.json");
                        if (File.Exists(siblingArtifacts))
                            return siblingArtifacts;

                        var siblingLegacy = Path.Combine(dir.FullName, "AwA.Extensions", "registry", "catalog.json");
                        if (File.Exists(siblingLegacy))
                            return siblingLegacy;

                        if (string.Equals(dir.Name, "AwA.Extensions", StringComparison.OrdinalIgnoreCase))
                        {
                            var directArtifacts = Path.Combine(dir.FullName, "artifacts", "catalog.json");
                            if (File.Exists(directArtifacts))
                                return directArtifacts;

                            var directLegacy = Path.Combine(dir.FullName, "registry", "catalog.json");
                            if (File.Exists(directLegacy))
                                return directLegacy;
                        }
                    }
                    dir = dir.Parent;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    public static OfficialExtensionCatalogSnapshot TryLoad(string? explicitCatalogPath = null)
    {
        var catalogPath = TryFindCatalogPath(explicitCatalogPath);
        if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
            return OfficialExtensionCatalogSnapshot.Empty;

        try
        {
            var rawJson = File.ReadAllText(catalogPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return OfficialExtensionCatalogSnapshot.Empty;

            var catalogName = ReadString(root, "name") ?? "AwA 官方扩展";
            var releaseTag = ReadString(root, "releaseTag");
            var catalogDir = Path.GetDirectoryName(catalogPath)!;
            var repoRoot = Directory.GetParent(catalogDir)?.FullName ?? catalogDir;
            var normalizedRepoRoot = Path.GetFullPath(repoRoot);

            if (!root.TryGetProperty("extensions", out var extArray) || extArray.ValueKind != JsonValueKind.Array)
                return new OfficialExtensionCatalogSnapshot(catalogPath, catalogName, Array.Empty<OfficialExtensionCatalogEntry>(), ReleaseTag: releaseTag);

            var entries = new List<OfficialExtensionCatalogEntry>();
            foreach (var elem in extArray.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                    continue;

                var id = ReadString(elem, "id");
                var publisher = ReadString(elem, "publisher");
                var name = ReadString(elem, "name");
                var version = ReadString(elem, "version");
                var relVsix = ReadString(elem, "vsixRelativePath");
                var downloadUrl = ReadString(elem, "downloadUrl");
                if (string.IsNullOrWhiteSpace(id) ||
                    string.IsNullOrWhiteSpace(publisher) ||
                    string.IsNullOrWhiteSpace(name) ||
                    string.IsNullOrWhiteSpace(version) ||
                    (string.IsNullOrWhiteSpace(relVsix) && string.IsNullOrWhiteSpace(downloadUrl)))
                {
                    continue;
                }

                // Resolve vsixRelativePath strictly inside the catalog repository root (no path traversal).
                string fullVsix = string.Empty;
                if (!string.IsNullOrWhiteSpace(relVsix))
                {
                    var candidate = Path.GetFullPath(Path.Combine(normalizedRepoRoot, relVsix.Replace('/', Path.DirectorySeparatorChar)));
                    if (!IsSubPath(candidate, normalizedRepoRoot))
                        continue;
                    fullVsix = candidate;
                }

                var extDirRel = ReadString(elem, "directory") ?? $"extensions/awa-{name.ToLowerInvariant()}";
                var iconRel = ReadString(elem, "iconRelativePath") ?? $"{extDirRel}/icon.svg";
                var readmeRel = ReadString(elem, "readmeRelativePath") ?? $"{extDirRel}/README.md";

                var localIconPath = ResolveOptionalLocalAsset(normalizedRepoRoot, iconRel);
                var localReadmePath = ResolveOptionalLocalAsset(normalizedRepoRoot, readmeRel);

                var displayName = ReadString(elem, "displayName") ?? id;
                var description = ReadString(elem, "description") ?? string.Empty;
                var sha256 = ReadString(elem, "sha256");
                var sha256Url = ReadString(elem, "sha256Url");
                var iconUrl = ReadString(elem, "iconUrl");
                var readmeUrl = ReadString(elem, "readmeUrl");
                var repositoryUrl = ReadString(elem, "repositoryUrl");
                var assetName = ReadString(elem, "assetName") ?? (!string.IsNullOrWhiteSpace(fullVsix) ? Path.GetFileName(fullVsix) : $"{id}-{version}.vsix");
                var languages = ReadStringList(elem, "languages");
                var categories = ReadStringList(elem, "categories");
                int commandCount = ReadInt(elem, "commandCount");
                int settingCount = ReadInt(elem, "settingCount");
                long byteLength = ReadLong(elem, "byteLength");

                entries.Add(new OfficialExtensionCatalogEntry(
                    Id: id,
                    Publisher: publisher,
                    Name: name,
                    Version: version,
                    DisplayName: displayName,
                    Description: description,
                    VsixPath: fullVsix,
                    ExpectedSha256: sha256,
                    Languages: languages,
                    CommandCount: commandCount,
                    SettingCount: settingCount,
                    DownloadUrl: downloadUrl,
                    Sha256Url: sha256Url,
                    IconUrl: iconUrl,
                    LocalIconPath: localIconPath,
                    ReadmeUrl: readmeUrl,
                    LocalReadmePath: localReadmePath,
                    RepositoryUrl: repositoryUrl,
                    ByteLength: byteLength,
                    ReleaseTag: releaseTag,
                    Categories: categories,
                    AssetName: assetName));
            }

            return new OfficialExtensionCatalogSnapshot(catalogPath, catalogName, entries, ReleaseTag: releaseTag);
        }
        catch
        {
            return OfficialExtensionCatalogSnapshot.Empty;
        }
    }

    public static OfficialExtensionCatalogSnapshot FromRemote(OfficialExtensionRemoteCatalog remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        List<OfficialExtensionCatalogEntry> entries = [with(capacity: remote.Extensions.Count)];
        for (int i = 0; i < remote.Extensions.Count; i++)
        {
            var item = remote.Extensions[i];
            entries.Add(new OfficialExtensionCatalogEntry(
                Id: item.Id,
                Publisher: item.Publisher,
                Name: item.Name,
                Version: item.Version,
                DisplayName: item.DisplayName,
                Description: item.Description,
                VsixPath: string.Empty,
                ExpectedSha256: item.ExpectedSha256,
                Languages: item.Languages,
                CommandCount: item.CommandCount,
                SettingCount: item.SettingCount,
                DownloadUrl: item.DownloadUrl,
                Sha256Url: item.Sha256Url,
                IconUrl: item.IconUrl,
                LocalIconPath: null,
                ReadmeUrl: item.ReadmeUrl,
                LocalReadmePath: null,
                RepositoryUrl: item.RepositoryUrl,
                ByteLength: item.ByteLength,
                ReleaseTag: item.ReleaseTag ?? remote.ReleaseTag,
                Categories: item.Categories,
                AssetName: item.AssetName));
        }

        return new OfficialExtensionCatalogSnapshot(
            CatalogPath: null,
            Name: remote.Name,
            Extensions: entries,
            ReleaseTag: remote.ReleaseTag,
            SourceUrl: remote.SourceUrl,
            IsFromRemoteRelease: true);
    }

    public static OfficialExtensionCatalogSnapshot Merge(
        OfficialExtensionCatalogSnapshot local,
        OfficialExtensionCatalogSnapshot? remote)
    {
        if (remote is null || remote.Extensions.Count == 0)
            return local;
        if (local.Extensions.Count == 0)
            return remote;

        Dictionary<string, OfficialExtensionCatalogEntry> merged =
            [with(local.Extensions.Count + remote.Extensions.Count, StringComparer.OrdinalIgnoreCase)];

        for (int i = 0; i < local.Extensions.Count; i++)
            merged[local.Extensions[i].Id] = local.Extensions[i];

        for (int i = 0; i < remote.Extensions.Count; i++)
        {
            var rem = remote.Extensions[i];
            if (!merged.TryGetValue(rem.Id, out var loc))
            {
                merged[rem.Id] = rem;
                continue;
            }

            if (OpenVsxRegistryClient.IsNewerVersion(rem.Version, loc.Version) || !loc.VsixExists)
            {
                merged[rem.Id] = rem with
                {
                    LocalIconPath = rem.LocalIconPath ?? loc.LocalIconPath,
                    LocalReadmePath = rem.LocalReadmePath ?? loc.LocalReadmePath,
                };
            }
            else
            {
                merged[rem.Id] = loc with
                {
                    DownloadUrl = !string.IsNullOrWhiteSpace(loc.DownloadUrl) ? loc.DownloadUrl : rem.DownloadUrl,
                    Sha256Url = !string.IsNullOrWhiteSpace(loc.Sha256Url) ? loc.Sha256Url : rem.Sha256Url,
                    IconUrl = !string.IsNullOrWhiteSpace(loc.IconUrl) ? loc.IconUrl : rem.IconUrl,
                    ReadmeUrl = !string.IsNullOrWhiteSpace(loc.ReadmeUrl) ? loc.ReadmeUrl : rem.ReadmeUrl,
                    RepositoryUrl = !string.IsNullOrWhiteSpace(loc.RepositoryUrl) ? loc.RepositoryUrl : rem.RepositoryUrl,
                    ReleaseTag = !string.IsNullOrWhiteSpace(loc.ReleaseTag) ? loc.ReleaseTag : rem.ReleaseTag,
                    Categories = loc.Categories is { Count: > 0 } ? loc.Categories : rem.Categories,
                };
            }
        }

        List<OfficialExtensionCatalogEntry> ordered = [with(capacity: merged.Count)];
        foreach (var entry in merged.Values)
            ordered.Add(entry);
        ordered.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));

        return new OfficialExtensionCatalogSnapshot(
            CatalogPath: local.CatalogPath,
            Name: remote.Name,
            Extensions: ordered,
            ReleaseTag: remote.ReleaseTag ?? local.ReleaseTag,
            SourceUrl: remote.SourceUrl ?? local.SourceUrl,
            IsFromRemoteRelease: true);
    }

    private static string? ResolveOptionalLocalAsset(string normalizedRepoRoot, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;
        try
        {
            var full = Path.GetFullPath(Path.Combine(normalizedRepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            return IsSubPath(full, normalizedRepoRoot) && File.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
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
            return Array.Empty<string>();
        var list = new List<string>();
        foreach (var item in val.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                list.Add(s);
        }
        return list;
    }

    private static bool IsSubPath(string candidate, string root)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootWithSep, cmp);
    }
}

public sealed partial class Workbench
{
    public const string OfficialExtensionsFeedUrlSettingKey = "awacode.extensions.officialFeedUrl";
    private const string OfficialCSharpExtensionId = "awacode.csharp";
    private const string OfficialExtensionsCacheDirectoryName = ".official-extensions-cache";
    private const string DismissedRecommendationsFileName = "dismissed-recommendations.json";

    private readonly Lock officialCatalogSync = new();
    private OfficialExtensionCatalogClient? ownedOfficialCatalogClient;
    private OfficialExtensionCatalogClient? testingOfficialCatalogClient;
    private int officialCatalogRequested;

    private readonly State<string?> activeCustomActivityContainerId = new((string?)null);
    private readonly State<Dictionary<string, bool>> extensionViewExpandedOverrides =
        new(new Dictionary<string, bool>(StringComparer.Ordinal));
    private readonly State<Dictionary<string, long>> extensionTreeViewManualRefresh =
        new(new Dictionary<string, long>(StringComparer.Ordinal));
    private readonly State<OfficialExtensionCatalogSnapshot> officialExtensionCatalog =
        new(OfficialExtensionCatalogSnapshot.Empty);
    private readonly State<bool> officialExtensionCatalogLoading = new(false);
    private readonly State<string?> officialExtensionCatalogError = new((string?)null);
    private readonly State<string?> officialExtensionInstallingId = new((string?)null);
    private readonly State<OfficialExtensionCatalogEntry?> officialExtensionSelectedEntry = new((OfficialExtensionCatalogEntry?)null);
    private readonly State<string?> officialExtensionSelectedReadme = new((string?)null);
    private readonly State<bool> officialExtensionDetailLoading = new(false);

    private readonly Lock extensionMessagePromptLock = new();
    private readonly HashSet<TaskCompletionSource<int?>> pendingExtensionMessagePrompts = [];
    private readonly HashSet<(long Generation, string ViewId)> primedContributedViews = [];
    private string? csharpRecommendationPromptedForRoot;

    // ---- Reactive bridge state accessors for Desktop UI components ----

    internal State<IReadOnlyList<ExtensionStatusBarEntry>> ExtensionStatusBarEntriesState => extensions.ExtensionStatusBarEntries;
    internal State<IReadOnlyList<ExtensionTreeViewRegistration>> ExtensionRegisteredTreeViewsState => extensions.RegisteredTreeViews;
    internal State<IReadOnlyDictionary<string, long>> ExtensionTreeViewVersionsState => extensions.TreeViewVersions;
    internal State<IReadOnlyList<ExtensionProgressUpdate>> ExtensionActiveProgressState => extensions.ActiveExtensionProgress;
    internal State<IReadOnlyDictionary<string, ExtensionOutputChannelSnapshot>> ExtensionOutputChannelsState => extensions.ExtensionOutputChannels;
    internal State<ExtensionHostStatusSnapshot> ExtensionHostStatusState => extensionHostStatus;
    internal State<Dictionary<string, long>> ExtensionTreeViewManualRefreshState => extensionTreeViewManualRefresh;
    internal State<OfficialExtensionCatalogSnapshot> OfficialExtensionCatalogState => officialExtensionCatalog;
    internal State<bool> OfficialExtensionCatalogLoadingState => officialExtensionCatalogLoading;
    internal State<string?> OfficialExtensionCatalogErrorState => officialExtensionCatalogError;
    internal State<string?> OfficialExtensionInstallingIdState => officialExtensionInstallingId;
    internal State<OfficialExtensionCatalogEntry?> OfficialExtensionSelectedEntryState => officialExtensionSelectedEntry;
    internal State<string?> OfficialExtensionSelectedReadmeState => officialExtensionSelectedReadme;
    internal State<bool> OfficialExtensionDetailLoadingState => officialExtensionDetailLoading;

    // ---- Public reflection-free APIs for UI & tests ----

    public string? ActiveCustomActivityContainerId => activeCustomActivityContainerId.Peek();
    public OfficialExtensionCatalogSnapshot OfficialExtensionCatalog => officialExtensionCatalog.Peek();
    public IReadOnlyList<ExtensionStatusBarEntry> ExtensionStatusBarEntries => extensions.ExtensionStatusBarEntries.Peek();
    public IReadOnlyList<ExtensionTreeViewRegistration> RegisteredExtensionTreeViews => extensions.RegisteredTreeViews.Peek();
    public IReadOnlyList<ExtensionProgressUpdate> ActiveExtensionProgress => extensions.ActiveExtensionProgress.Peek();
    public IReadOnlyDictionary<string, ExtensionOutputChannelSnapshot> ExtensionOutputChannels => extensions.ExtensionOutputChannels.Peek();

    public Task<IReadOnlyList<ExtensionTreeItem>> GetExtensionTreeViewChildrenAsync(
        string treeViewId,
        string? parentHandle = null,
        CancellationToken ct = default) =>
        extensions.GetTreeViewChildrenAsync(treeViewId, parentHandle, ct);

    public Task CancelExtensionProgressAsync(int handle, CancellationToken ct = default) =>
        extensions.CancelExtensionProgressAsync(handle, ct);

    internal void SetOfficialExtensionCatalogClientForTesting(OfficialExtensionCatalogClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        OfficialExtensionCatalogClient? previous;
        lock (officialCatalogSync)
        {
            testingOfficialCatalogClient = client;
            previous = ownedOfficialCatalogClient;
            ownedOfficialCatalogClient = null;
        }
        previous?.Dispose();
    }

    public OfficialExtensionCatalogSnapshot RefreshOfficialExtensionCatalog(string? explicitCatalogPath = null)
    {
        var loaded = OfficialExtensionCatalogLoader.TryLoad(explicitCatalogPath);
        if (uiDispatcher.CheckAccess() || !IsMounted)
            officialExtensionCatalog.Value = loaded;
        else
            Post(() => officialExtensionCatalog.Value = loaded);
        return loaded;
    }

    internal string? ReadConfiguredOfficialExtensionsFeedUrl()
    {
        if (configuration is null)
            return null;

        // Security: Official extensions feed URL is user/application-scoped only.
        // Never allow an untrusted workspace .vscode/settings.json to redirect downloads.
        var inspection = configuration.Inspect(OfficialExtensionsFeedUrlSettingKey);
        var candidate = inspection.PolicyValue
            ?? inspection.SessionValue
            ?? inspection.UserValue
            ?? inspection.DefaultValue;

        if (candidate is { ValueKind: JsonValueKind.String } elem)
        {
            var raw = elem.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
                return raw.Trim();
        }

        return null;
    }

    private OfficialExtensionCatalogClient ResolveOfficialCatalogClient()
    {
        lock (officialCatalogSync)
        {
            if (testingOfficialCatalogClient is not null)
                return testingOfficialCatalogClient;

            ownedOfficialCatalogClient ??= new OfficialExtensionCatalogClient();
            return ownedOfficialCatalogClient;
        }
    }

    private bool ShouldFetchRemoteOfficialCatalog() =>
        testingOfficialCatalogClient is not null ||
        (!options.OwnsEphemeralProfile &&
         testingOpenVsxClient is null &&
         LocalOfficialCatalogPathOverrideForTesting is null);

    internal void EnsureOfficialExtensionsLoadedOnUi()
    {
        if (!ShouldFetchRemoteOfficialCatalog())
            return;
        if (Interlocked.Exchange(ref officialCatalogRequested, 1) != 0)
            return;

        TriggerLoadOfficialExtensionsFromUi(force: false);
    }

    internal void TriggerLoadOfficialExtensionsFromUi(bool force)
    {
        if (!force && officialExtensionCatalogLoading.Peek())
            return;

        if (!ShouldFetchRemoteOfficialCatalog())
        {
            if (LocalOfficialCatalogPathOverrideForTesting is { } overridePath)
            {
                officialExtensionCatalog.Value = string.IsNullOrWhiteSpace(overridePath)
                    ? OfficialExtensionCatalogSnapshot.Empty
                    : OfficialExtensionCatalogLoader.TryLoad(overridePath);
            }
            else
            {
                officialExtensionCatalog.Value = OfficialExtensionCatalogLoader.TryLoad();
            }
            return;
        }

        EnsureOpenVsxLifecycleHooked();
        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "official_catalog.load_remote",
            async ct =>
            {
                try
                {
                    await LoadOfficialExtensionsCatalogAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            },
            epoch: WindowEpoch);
    }

    public async Task<OfficialExtensionCatalogSnapshot> LoadOfficialExtensionsCatalogAsync(CancellationToken ct = default)
    {
        EnsureOpenVsxLifecycleHooked();
        ct.ThrowIfCancellationRequested();

        if (Volatile.Read(ref openVsxDetached) != 0 || !WindowScope.IsActive)
            return officialExtensionCatalog.Peek();

        await ApplyOpenVsxUiUpdateAsync(() =>
        {
            officialExtensionCatalogLoading.Value = true;
            officialExtensionCatalogError.Value = null;
        }, ct).ConfigureAwait(false);

        OfficialExtensionCatalogSnapshot localSnapshot = LocalOfficialCatalogPathOverrideForTesting is { } overridePath
            ? (string.IsNullOrWhiteSpace(overridePath)
                ? OfficialExtensionCatalogSnapshot.Empty
                : OfficialExtensionCatalogLoader.TryLoad(overridePath))
            : OfficialExtensionCatalogLoader.TryLoad();

        try
        {
            var client = ResolveOfficialCatalogClient();
            var feedOverride = ReadConfiguredOfficialExtensionsFeedUrl();
            var remote = await client.FetchLatestCatalogAsync(feedOverride, ct).ConfigureAwait(false);
            var remoteSnapshot = remote is not null ? OfficialExtensionCatalogLoader.FromRemote(remote) : null;
            var merged = OfficialExtensionCatalogLoader.Merge(localSnapshot, remoteSnapshot);

            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                officialExtensionCatalog.Value = merged;
                officialExtensionCatalogLoading.Value = false;
                officialExtensionCatalogError.Value = null;
                for (int i = 0; i < merged.Extensions.Count; i++)
                    EnsureOfficialExtensionIconLoadedOnUi(merged.Extensions[i]);
                if (folder.Peek() is { Length: > 0 } loadedRoot)
                    ScheduleWorkspaceCSharpRecommendationCheckOnUi(loadedRoot);
            }, CancellationToken.None).ConfigureAwait(false);

            return merged;
        }
        catch (OperationCanceledException)
        {
            await ApplyOpenVsxUiUpdateAsync(() => officialExtensionCatalogLoading.Value = false, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await ApplyOpenVsxUiUpdateAsync(() =>
            {
                if (localSnapshot.Extensions.Count > 0)
                {
                    officialExtensionCatalog.Value = localSnapshot;
                    officialExtensionCatalogError.Value = null;
                }
                else
                {
                    officialExtensionCatalogError.Value = ex.Message;
                }
                officialExtensionCatalogLoading.Value = false;
            }, CancellationToken.None).ConfigureAwait(false);

            return officialExtensionCatalog.Peek();
        }
    }

    public void OpenCustomActivityContainerOnUi(string containerId)
    {
        if (string.IsNullOrWhiteSpace(containerId))
            return;

        void Commit()
        {
            if (string.Equals(activeCustomActivityContainerId.Peek(), containerId, StringComparison.Ordinal))
            {
                activeCustomActivityContainerId.Value = null;
                sidebar.Value = null;
            }
            else
            {
                activeCustomActivityContainerId.Value = containerId;
                sidebar.Value = null;
            }
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);
    }

    internal void ClearCustomActivityContainerOnUi()
    {
        if (activeCustomActivityContainerId.Peek() is not null)
            activeCustomActivityContainerId.Value = null;
    }

    internal bool IsExtensionViewExpandedOnUi(string viewId, bool defaultExpanded) =>
        extensionViewExpandedOverrides.Value.TryGetValue(viewId, out var explicitValue)
            ? explicitValue
            : defaultExpanded;

    public void SetExtensionViewExpandedOnUi(string viewId, bool expanded)
    {
        if (string.IsNullOrWhiteSpace(viewId))
            return;

        void Commit()
        {
            var next = new Dictionary<string, bool>(extensionViewExpandedOverrides.Peek(), StringComparer.Ordinal)
            {
                [viewId] = expanded,
            };
            extensionViewExpandedOverrides.Value = next;
        }

        if (uiDispatcher.CheckAccess() || !IsMounted)
            Commit();
        else
            Post(Commit);
    }

    internal void ToggleExtensionViewExpandedOnUi(string viewId, bool defaultExpanded)
    {
        var currentVal = extensionViewExpandedOverrides.Peek().TryGetValue(viewId, out var explicitValue)
            ? explicitValue
            : defaultExpanded;
        SetExtensionViewExpandedOnUi(viewId, !currentVal);
    }

    internal void ScheduleContributedViewActivationOnUi(ExtensionCatalogSnapshot snapshot)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || options.DisableExtensionHost)
            return;

        var hostStatus = extensions.GetStatusSnapshot();
        if (!hostStatus.BundleAvailable)
            return;

        long generation = extensions.ActiveGeneration;

        for (int i = 0; i < snapshot.Extensions.Count; i++)
        {
            var ext = snapshot.Extensions[i];
            if (!ext.IsEnabled || !extensions.IsTrusted(ext))
                continue;

            var views = ext.Manifest.Views;
            var events = ext.Manifest.ActivationEvents;
            if (views.Count == 0 || events.Count == 0)
                continue;

            for (int j = 0; j < views.Count; j++)
            {
                var view = views[j];
                if (view.Kind != ExtensionViewKind.Tree || !string.Equals(view.Location, "explorer", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(view.Id))
                    continue;

                var onViewEvent = "onView:" + view.Id;
                bool declaresOnView = false;
                for (int e = 0; e < events.Count; e++)
                {
                    if (string.Equals(events[e], onViewEvent, StringComparison.Ordinal))
                    {
                        declaresOnView = true;
                        break;
                    }
                }
                if (!declaresOnView)
                    continue;

                var primeKey = (generation, $"{ext.ExtensionId}:{ext.Generation}:{view.Id}");
                if (!primedContributedViews.Add(primeKey))
                    continue;

                var capturedViewId = view.Id;
                Tasks.Run(
                    DiagnosticCategories.ExtensionHost,
                    "ext_ui.prime_explorer_view",
                    async ct =>
                    {
                        try
                        {
                            await GetExtensionTreeViewChildrenAsync(capturedViewId, parentHandle: null, ct)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    },
                    epoch: WorkspaceEpoch);
            }
        }
    }

    internal void TriggerRefreshExtensionTreeViewFromUi(string viewId)
    {
        if (string.IsNullOrWhiteSpace(viewId))
            return;

        var next = new Dictionary<string, long>(extensionTreeViewManualRefresh.Peek(), StringComparer.Ordinal);
        next[viewId] = next.GetValueOrDefault(viewId) + 1;
        extensionTreeViewManualRefresh.Value = next;

        // Also invoke conventional `<viewId>.refresh` extension command when registered (e.g. awacode.csharp.solutionExplorer.refresh).
        var refreshCmdId = viewId + ".refresh";
        if (CommandService.Commands.TryGetDescriptor(refreshCmdId, out _))
            TriggerExtensionCommandFromUi(refreshCmdId, argumentsJson: null);
    }

    // ---- Extension UI Bridge Lifecycle (MessagePresenter + Official Catalog) ----

    internal void InitializeExtensionUiBridge()
    {
        extensions.MessagePresenter ??= PresentExtensionMessageAsync;
        officialExtensionCatalog.Value = OfficialExtensionCatalogLoader.TryLoad();
    }

    internal void EnsureExtensionUiBridgeOnMount()
    {
        extensions.MessagePresenter ??= PresentExtensionMessageAsync;
        if (officialExtensionCatalog.Peek().Extensions.Count == 0)
        {
            var loaded = OfficialExtensionCatalogLoader.TryLoad();
            if (loaded.Extensions.Count > 0)
                officialExtensionCatalog.Value = loaded;
        }
    }

    internal void DetachExtensionUiBridgeOnTeardown()
    {
        if (ReferenceEquals(extensions.MessagePresenter, (Func<ExtensionMessageRequest, CancellationToken, Task<int?>>)PresentExtensionMessageAsync))
            extensions.MessagePresenter = null;

        List<TaskCompletionSource<int?>> pending;
        lock (extensionMessagePromptLock)
        {
            pending = [.. pendingExtensionMessagePrompts];
            pendingExtensionMessagePrompts.Clear();
        }

        for (int i = 0; i < pending.Count; i++)
            pending[i].TrySetResult(null);

        OfficialExtensionCatalogClient? ownedOfficial;
        lock (officialCatalogSync)
        {
            ownedOfficial = ownedOfficialCatalogClient;
            ownedOfficialCatalogClient = null;
        }
        ownedOfficial?.Dispose();
    }

    private async Task<int?> PresentExtensionMessageAsync(
        ExtensionMessageRequest request,
        CancellationToken cancellation)
    {
        if (IsTeardownStarted || !WindowScope.IsActive || cancellation.IsCancellationRequested)
            return null;

        var tcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (extensionMessagePromptLock)
        {
            if (IsTeardownStarted)
                return null;
            pendingExtensionMessagePrompts.Add(tcs);
        }

        var severity = request.Severity switch
        {
            ExtensionMessageSeverity.Error => NotificationSeverity.Error,
            ExtensionMessageSeverity.Warning => NotificationSeverity.Warning,
            _ => NotificationSeverity.Info,
        };

        var messageText = string.IsNullOrWhiteSpace(request.Detail)
            ? request.Message
            : $"{request.Message}\n{request.Detail}";

        var actions = new WorkbenchNotificationAction[request.Actions.Count];
        for (int i = 0; i < request.Actions.Count; i++)
        {
            var act = request.Actions[i];
            int handle = act.Handle;
            bool isPrimary = i == 0 && !act.IsCloseAffordance;
            actions[i] = new WorkbenchNotificationAction(
                Label: act.Title,
                IsPrimary: isPrimary,
                OnInvoke: () => tcs.TrySetResult(handle));
        }

        var toast = ShowNotificationOnUi(
            severity: severity,
            message: messageText,
            source: request.Source,
            actions: actions,
            onDismiss: () => tcs.TrySetResult(null));

        using var lifetimeReg = WindowScope.LifetimeToken.Register(() => tcs.TrySetResult(null));
        using var cancelReg = cancellation.Register(() =>
        {
            tcs.TrySetResult(null);
            DismissNotificationOnUi(toast.Id);
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (extensionMessagePromptLock)
                pendingExtensionMessagePrompts.Remove(tcs);
        }
    }

    // ---- Explorer Extension Accordions & Custom Activity Bar Containers ----

    internal IReadOnlyList<ExtensionViewContainerContribution> GetContributedActivityBarContainersOnUi() =>
        GetContributedContainersOnUi("activitybar");

    private IReadOnlyList<ExtensionViewContainerContribution> GetContributedContainersOnUi(string location)
    {
        var catalog = extensionCatalog.Value;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ContextKeySnapshot? whenContext = null;
        var result = new List<ExtensionViewContainerContribution>();

        for (int i = 0; i < catalog.Extensions.Count; i++)
        {
            var ext = catalog.Extensions[i];
            if (!ext.IsEnabled || !extensions.IsTrusted(ext))
                continue;

            var containers = ext.Manifest.ViewContainers;
            for (int j = 0; j < containers.Count; j++)
            {
                var c = containers[j];
                if (!string.Equals(c.Location, location, StringComparison.OrdinalIgnoreCase) || !ViewMatchesOnUi(c.When, ref whenContext))
                    continue;
                if (string.IsNullOrWhiteSpace(c.Id) || !seen.Add(c.Id))
                    continue;
                result.Add(c);
            }
        }

        return result;
    }

    internal IReadOnlyList<ResolvedExtensionViewDescriptor> GetContributedExplorerViewsOnUi()
    {
        var catalog = extensionCatalog.Value;
        var liveViews = extensions.RegisteredTreeViews.Value;
        var liveById = new Dictionary<string, ExtensionTreeViewRegistration>(StringComparer.Ordinal);
        for (int i = 0; i < liveViews.Count; i++)
            liveById[liveViews[i].TreeViewId] = liveViews[i];

        var knownNonExplorerViewIds = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ContextKeySnapshot? whenContext = null;
        var result = new List<ResolvedExtensionViewDescriptor>();

        for (int i = 0; i < catalog.Extensions.Count; i++)
        {
            var ext = catalog.Extensions[i];
            if (!ext.IsEnabled || !extensions.IsTrusted(ext))
                continue;

            var views = ext.Manifest.Views;
            for (int j = 0; j < views.Count; j++)
            {
                var v = views[j];
                if (string.IsNullOrWhiteSpace(v.Id) || !ViewMatchesOnUi(v.When, ref whenContext))
                    continue;

                if (string.Equals(v.Location, "explorer", StringComparison.OrdinalIgnoreCase))
                {
                    if (!seen.Add(v.Id))
                        continue;
                    liveById.TryGetValue(v.Id, out var liveReg);
                    var title = !string.IsNullOrWhiteSpace(liveReg?.Title) ? liveReg!.Title! : v.Name;
                    result.Add(new ResolvedExtensionViewDescriptor(v.Id, "explorer", title, ext.ExtensionId, liveReg, v.Kind));
                }
                else
                {
                    knownNonExplorerViewIds.Add(v.Id);
                }
            }
        }

        // Also surface any live dynamically registered tree view not bound to another container.
        for (int i = 0; i < liveViews.Count; i++)
        {
            var reg = liveViews[i];
            if (seen.Contains(reg.TreeViewId) || knownNonExplorerViewIds.Contains(reg.TreeViewId))
                continue;
            seen.Add(reg.TreeViewId);
            var title = !string.IsNullOrWhiteSpace(reg.Title) ? reg.Title! : reg.TreeViewId;
            result.Add(new ResolvedExtensionViewDescriptor(reg.TreeViewId, "explorer", title, null, reg));
        }

        return result;
    }

    internal IReadOnlyList<ResolvedExtensionViewDescriptor> GetContributedViewsForContainerOnUi(string containerId)
    {
        if (string.IsNullOrWhiteSpace(containerId))
            return [];

        var catalog = extensionCatalog.Value;
        var liveViews = extensions.RegisteredTreeViews.Value;
        var liveById = new Dictionary<string, ExtensionTreeViewRegistration>(StringComparer.Ordinal);
        for (int i = 0; i < liveViews.Count; i++)
            liveById[liveViews[i].TreeViewId] = liveViews[i];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        ContextKeySnapshot? whenContext = null;
        var result = new List<ResolvedExtensionViewDescriptor>();

        for (int i = 0; i < catalog.Extensions.Count; i++)
        {
            var ext = catalog.Extensions[i];
            if (!ext.IsEnabled || !extensions.IsTrusted(ext))
                continue;

            var views = ext.Manifest.Views;
            for (int j = 0; j < views.Count; j++)
            {
                var v = views[j];
                if (!string.Equals(v.Location, containerId, StringComparison.OrdinalIgnoreCase) || !ViewMatchesOnUi(v.When, ref whenContext))
                    continue;
                if (string.IsNullOrWhiteSpace(v.Id) || !seen.Add(v.Id))
                    continue;
                liveById.TryGetValue(v.Id, out var liveReg);
                var title = !string.IsNullOrWhiteSpace(liveReg?.Title) ? liveReg!.Title! : v.Name;
                result.Add(new ResolvedExtensionViewDescriptor(v.Id, containerId, title, ext.ExtensionId, liveReg, v.Kind));
            }
        }

        return result;
    }

    internal IReadOnlyList<EditorTitleExtensionAction> GetViewTitleExtensionActionsOnUi(string viewId)
    {
        if (string.IsNullOrWhiteSpace(viewId))
            return [];

        _ = extensionContextRevision.Value;
        _ = keybindingsRevision.Value;
        _ = appearanceRevision.Value;
        var catalog = extensionCatalog.Value;
        var menus = GetTrustedAvailableMenus(catalog);
        if (menus.Count == 0)
            return [];

        var commands = GetTrustedAvailableCommands(catalog);
        if (commands.Count == 0)
            return [];

        ContextKeySnapshot? context = null;
        List<(int Order, int DeclOrder, EditorTitleExtensionAction Action)>? matched = null;
        HashSet<string>? seen = null;

        for (int i = 0; i < menus.Count; i++)
        {
            var menu = menus[i];
            if (!string.Equals(menu.MenuId, MenuIds.ViewTitle, StringComparison.Ordinal) ||
                menu.Kind != ExtensionMenuItemKind.Command ||
                string.IsNullOrWhiteSpace(menu.CommandId))
            {
                continue;
            }

            if (!string.Equals(menu.GroupName, MenuGroupOrder.NavigationGroup, StringComparison.OrdinalIgnoreCase))
                continue;

            if (context is null)
            {
                var values = CollectContextValuesOnUi(explicitTarget: null, forEditorContextMenu: false);
                values[ContextKeyNames.View] = viewId;
                context = new ContextKeySnapshot(values, CommandService.ContextScope.Version);
            }

            if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch)
                continue;

            var command = FindTrustedCommand(commands, menu.CommandId, menu.ExtensionId);
            if (command is null)
                continue;

            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seen.Add(command.CommandId))
                continue;

            bool isEnabled = string.IsNullOrWhiteSpace(command.Enablement) ||
                GetCachedWhenOnUi(command.Enablement).Evaluate(context).IsMatch;
            var entryDir = catalog.FindExtension(command.ExtensionId)?.EntryDirectory;

            matched ??= [];
            matched.Add((
                menu.GroupOrder ?? int.MaxValue,
                menu.DeclarationOrder,
                new EditorTitleExtensionAction(
                    command.CommandId,
                    command.ShortTitle ?? command.Title,
                    command.Icon,
                    command.IconLight,
                    command.IconDark,
                    entryDir,
                    IsEnabled: isEnabled,
                    MenuId: MenuIds.ViewTitle,
                    GroupName: menu.GroupName)));
        }

        if (matched is null || matched.Count == 0)
            return [];

        matched.Sort(static (a, b) =>
        {
            int byOrder = a.Order.CompareTo(b.Order);
            return byOrder != 0 ? byOrder : a.DeclOrder.CompareTo(b.DeclOrder);
        });

        var result = new EditorTitleExtensionAction[matched.Count];
        for (int i = 0; i < matched.Count; i++)
            result[i] = matched[i].Action;
        return result;
    }

    internal void InvokeViewTitleExtensionActionOnUi(string commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return;
        DispatchUiCommand(commandId, CommandOrigin.Toolbar);
    }

    internal void AppendExplorerExtensionViewSectionsOnUi(NodeList explorerChildren)
    {
        var views = GetContributedExplorerViewsOnUi();
        for (int i = 0; i < views.Count; i++)
        {
            var desc = views[i];
            explorerChildren.Add(new ExplorerExtensionViewAccordion(this, desc, defaultExpanded: false)
            {
                Key = "explorer-ext-view:" + desc.ViewId,
            });
        }
    }

    internal void AppendCustomActivityBarContainersOnUi(NodeList railChildren)
    {
        var containers = GetContributedActivityBarContainersOnUi();
        var activeContainer = activeCustomActivityContainerId.Value;

        for (int i = 0; i < containers.Count; i++)
        {
            var container = containers[i];
            var containerViews = GetContributedViewsForContainerOnUi(container.Id);
            int badgeTotal = 0;
            for (int v = 0; v < containerViews.Count; v++)
            {
                if (containerViews[v].LiveRegistration?.BadgeValue is { } bv && bv > 0)
                    badgeTotal += bv;
            }

            var entryDirectory = container.ExtensionId is { } extensionId
                ? extensionCatalog.Value.FindExtension(extensionId)?.EntryDirectory : null;
            var btnChildren = new NodeList { ExtensionIconResolver.BuildActivityContainerIcon(container, entryDirectory, IsLightColorThemeOnUi) };
            if (badgeTotal > 0)
            {
                var badgeText = badgeTotal > 99 ? "99+" : badgeTotal.ToString(CultureInfo.InvariantCulture);
                var badge = new Div
                {
                    Class = "wb-activity-badge",
                    Children = [new Text(badgeText)],
                };
                badge.Attributes["data-slot"] = "activity-custom-badge";
                badge.Attributes["data-container-id"] = container.Id;
                btnChildren.Add(badge);
            }

            bool selected = string.Equals(activeContainer, container.Id, StringComparison.Ordinal);
            var capturedId = container.Id;
            var btn = ActionButton(
                container.Title,
                "wb-activity" + (selected ? " wb-selected" : ""),
                () => OpenCustomActivityContainerOnUi(capturedId),
                [.. btnChildren]);
            btn.Attributes["data-slot"] = "activity-custom-container";
            btn.Attributes["data-container-id"] = container.Id;
            btn.Attributes["aria-pressed"] = selected ? "true" : "false";

            railChildren.Add(new Tooltip
            {
                Key = "activity-custom:" + container.Id,
                Content = container.Title,
                Side = Side.Right,
                Children = [btn],
            });
        }
    }

    internal Node? TryBuildCustomActivityContainerSidebarOnUi()
    {
        var containerId = activeCustomActivityContainerId.Value;
        if (string.IsNullOrWhiteSpace(containerId))
            return null;

        var containers = GetContributedActivityBarContainersOnUi();
        ExtensionViewContainerContribution? match = null;
        for (int i = 0; i < containers.Count; i++)
        {
            if (string.Equals(containers[i].Id, containerId, StringComparison.Ordinal))
            {
                match = containers[i];
                break;
            }
        }

        if (match is null)
            return null;

        var views = GetContributedViewsForContainerOnUi(match.Id);
        var heading = new NodeList { new Text(match.Title), new Div { Class = "wb-fill" } };
        if (views.Count > 0)
        {
            var capturedViews = views;
            heading.Add(Tool(L("extui.refreshView"), ArcIcons.RefreshCw, () =>
            {
                for (int i = 0; i < capturedViews.Count; i++)
                    TriggerRefreshExtensionTreeViewFromUi(capturedViews[i].ViewId);
            }));
        }

        var bodyChildren = new NodeList();
        if (views.Count == 0)
        {
            bodyChildren.Add(new Text(L("extui.noRegisteredViews")) { Class = "wb-hint" });
        }
        else
        {
            for (int i = 0; i < views.Count; i++)
            {
                var desc = views[i];
                bodyChildren.Add(new ExplorerExtensionViewAccordion(this, desc, defaultExpanded: true)
                {
                    Key = "custom-container-view:" + desc.ViewId,
                });
            }
        }

        double sidebarWidthPx = DefaultSidebarWidthPx;
        QuerySidebarWidthPxOnUi(ref sidebarWidthPx);

        var sidebarNode = new Div
        {
            Key = "custom-sidebar:" + match.Id,
            Class = "wb-sidebar",
            Children =
            [
                new Div { Class = "wb-section", Children = heading },
                new Div { Class = "wb-explorer-split wb-custom-container-views", Children = bodyChildren },
            ],
        };
        if (Math.Abs(sidebarWidthPx - DefaultSidebarWidthPx) > 0.5)
            sidebarNode.Style = string.Create(CultureInfo.InvariantCulture, $"width:{sidebarWidthPx:0.#}px;max-width:none;");
        sidebarNode.Attributes["data-slot"] = "custom-activity-sidebar";
        sidebarNode.Attributes["data-container-id"] = match.Id;
        sidebarNode.Attributes["data-width"] = ((int)Math.Round(sidebarWidthPx)).ToString(CultureInfo.InvariantCulture);
        return sidebarNode;
    }

    // ---- Status Bar Extension Entries & Progress ----

    internal void AppendExtensionStatusBarItemsOnUi(NodeList statusChildren, ExtensionStatusBarAlignment alignment)
    {
        var entries = extensions.ExtensionStatusBarEntries.Value;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Alignment != alignment)
                continue;

            var bgToken = entry.BackgroundColor?.Trim() ?? string.Empty;
            bool isWarning = string.Equals(bgToken, "statusBarItem.warningBackground", StringComparison.OrdinalIgnoreCase);
            bool isError = string.Equals(bgToken, "statusBarItem.errorBackground", StringComparison.OrdinalIgnoreCase);

            var cls = "wb-status-ext";
            if (isError) cls += " wb-status-ext-error";
            else if (isWarning) cls += " wb-status-ext-warning";

            var nodes = ExtensionIconResolver.BuildCodiconTextNodes(
                entry.Text,
                iconSize: 12,
                inheritIconColor: isWarning || isError);
            if (nodes.Count == 0)
                nodes.Add(new Text(entry.Name) { Class = "wb-truncate" });

            var plainText = ExtensionIconResolver.StripCodicons(entry.Text);
            var label = string.IsNullOrWhiteSpace(plainText) ? entry.Name : plainText;
            var captured = entry;
            var btn = ActionButton(
                label,
                cls,
                () =>
                {
                    if (!string.IsNullOrWhiteSpace(captured.CommandId))
                        TriggerExtensionCommandFromUi(captured.CommandId!, captured.CommandArgumentsJson);
                },
                [.. nodes]);

            btn.Key = "ext-sb:" + entry.EntryId;
            btn.Attributes["data-slot"] = "ext-status-bar-item";
            btn.Attributes["data-entry-id"] = entry.EntryId;
            btn.Attributes["data-alignment"] = alignment == ExtensionStatusBarAlignment.Left ? "left" : "right";
            if (!string.IsNullOrWhiteSpace(entry.Tooltip))
                btn.Attributes["title"] = entry.Tooltip!;
            if (!string.IsNullOrWhiteSpace(entry.CommandId))
                btn.Attributes["data-command-id"] = entry.CommandId!;
            if (isWarning)
                btn.Attributes["data-severity"] = "warning";
            else if (isError)
                btn.Attributes["data-severity"] = "error";

            if (!isWarning && !isError && IsSafeCssHexColor(entry.Color))
                btn.Style = $"color:{entry.Color!.Trim()};";

            statusChildren.Add(btn);
        }
    }

    internal void AppendExtensionProgressItemsOnUi(NodeList statusChildren)
    {
        var items = extensions.ActiveExtensionProgress.Value;
        for (int i = 0; i < items.Count; i++)
        {
            var prog = items[i];
            if (prog.Completed)
                continue;

            var title = ExtensionIconResolver.StripCodicons(prog.Title);
            var msg = ExtensionIconResolver.StripCodicons(prog.Message);
            var label = !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(msg)
                ? $"{title}: {msg}"
                : !string.IsNullOrWhiteSpace(title) ? title : !string.IsNullOrWhiteSpace(msg) ? msg : L("extui.runningTask");

            var capturedHandle = prog.Handle;
            var capturedCancellable = prog.Cancellable;
            var spinIcon = Glyph(ArcIcons.LoaderCircle, 12);
            spinIcon.Class = "wb-spin";

            var progChildren = new NodeList
            {
                spinIcon,
                new Text(label) { Class = "wb-truncate" },
            };
            if (prog.Cancellable)
                progChildren.Add(Glyph(ArcIcons.X, 11));

            var btn = ActionButton(
                prog.Cancellable ? L("extui.clickToCancel", label) : label,
                "wb-status-ext wb-status-ext-progress",
                () =>
                {
                    if (capturedCancellable)
                    {
                        Tasks.Track(
                            DiagnosticCategories.ExtensionHost,
                            "progress.cancel",
                            CancelExtensionProgressAsync(capturedHandle, WindowScope.LifetimeToken),
                            WindowEpoch);
                    }
                },
                [.. progChildren]);

            btn.Key = "ext-prog:" + prog.Handle.ToString(CultureInfo.InvariantCulture);
            btn.Attributes["data-slot"] = "ext-status-progress";
            btn.Attributes["data-progress-handle"] = prog.Handle.ToString(CultureInfo.InvariantCulture);
            if (prog.Cancellable)
                btn.Attributes["data-cancellable"] = "true";
            statusChildren.Add(btn);
        }
    }

    private static bool IsSafeCssHexColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return false;
        var s = color.Trim();
        if (s[0] != '#' || (s.Length != 4 && s.Length != 7 && s.Length != 9))
            return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!Uri.IsHexDigit(s[i]))
                return false;
        }
        return true;
    }

    // ---- Command Execution & Built-in `vscode.open` ----

    internal void TriggerExtensionCommandFromUi(string commandId, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(commandId) || IsTeardownStarted)
            return;

        object?[]? parsedArgs = ParseCommandArgumentsJson(argumentsJson);

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "ext_ui.invoke_command",
            async ct =>
            {
                try
                {
                    if (string.Equals(commandId, "vscode.open", StringComparison.Ordinal))
                    {
                        await ExecuteVsCodeOpenCommandAsync(parsedArgs, ct).ConfigureAwait(false);
                        return;
                    }

                    await DispatchCommandAsync(
                        commandId,
                        CommandOrigin.Toolbar,
                        target: null,
                        args: parsedArgs,
                        cancellation: ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Post(() => error.Value = ex.Message);
                }
            },
            epoch: uiDispatcher.CurrentEpoch);
    }

    internal void TriggerVsCodeOpenUriFromUi(string uriOrPath)
    {
        if (string.IsNullOrWhiteSpace(uriOrPath))
            return;

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "ext_ui.vscode_open",
            async ct => await ExecuteVsCodeOpenCommandAsync([uriOrPath], ct).ConfigureAwait(false),
            epoch: uiDispatcher.CurrentEpoch);
    }

    internal async Task<bool> ExecuteVsCodeOpenCommandAsync(
        IReadOnlyList<object?>? arguments,
        CancellationToken cancellation = default)
    {
        if (arguments is null || arguments.Count == 0 || !WindowScope.IsActive || IsTeardownStarted)
            return false;

        if (!TryExtractFileUri(arguments[0], out var targetUri, out var inlineSelection))
            return false;

        int? viewColumn = null;
        bool preserveFocus = false;
        CoreTextRange? selection = inlineSelection;

        if (arguments.Count > 1 && arguments[1] is not null)
        {
            TryExtractOpenOptions(arguments[1], ref viewColumn, ref preserveFocus, ref selection);
        }

        // If the target URI is a Roslyn metadata URI, materialize it read-only first!
        var rawTarget = targetUri.IsAbsoluteUri ? targetUri.OriginalString : targetUri.ToString();
        if (languageServices is { } mgr && mgr.MetadataSourceStore.IsMetadataUri(rawTarget))
        {
            var activePath = await InvokeOnUiAsync(() => current.Peek()?.Document.Path ?? string.Empty, cancellation)
                .ConfigureAwait(false);
            var tab = await OpenMetadataDefinitionAsync(
                activePath,
                rawTarget,
                selection?.StartLineNumber ?? 1,
                selection?.StartColumn ?? 1,
                cancellation).ConfigureAwait(false);
            return tab is not null;
        }

        if (!targetUri.IsFile)
            return false;

        var canonical = WorkspaceEditTransactionCoordinator.CanonicalizeUri(targetUri);
        var shown = await ShowDocumentFromExtensionCoreAsync(
            canonical,
            viewColumn: viewColumn ?? ExtensionViewColumn.Active,
            preserveFocus: preserveFocus,
            selection: selection,
            cancellation: cancellation).ConfigureAwait(false);
        return shown.EditorId is not null;
    }

    internal static object?[]? ParseCommandArgumentsJson(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                int count = doc.RootElement.GetArrayLength();
                if (count == 0)
                    return null;
                var result = new object?[count];
                int idx = 0;
                foreach (var item in doc.RootElement.EnumerateArray())
                    result[idx++] = item.Clone();
                return result;
            }
            return [doc.RootElement.Clone()];
        }
        catch
        {
            return null;
        }
    }

    private static bool TryExtractFileUri(object? raw, out Uri uri, out CoreTextRange? inlineSelection)
    {
        uri = null!;
        inlineSelection = null;

        if (raw is Uri u)
        {
            uri = u;
            return true;
        }

        if (raw is string s)
            return TryParsePathOrUriString(s, out uri);

        if (raw is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.String && je.GetString() is { } str)
                return TryParsePathOrUriString(str, out uri);

            if (je.ValueKind == JsonValueKind.Object)
            {
                // VS Code serialized Uri object: { scheme, fsPath, path, external, $mid } OR { filePath, line }
                if (TryGetJsonString(je, "fsPath", out var fsPath) && TryParsePathOrUriString(fsPath, out uri))
                {
                    inlineSelection = TryExtractInlineLineSelection(je);
                    return true;
                }
                if (TryGetJsonString(je, "external", out var external) && TryParsePathOrUriString(external, out uri))
                {
                    inlineSelection = TryExtractInlineLineSelection(je);
                    return true;
                }
                if (TryGetJsonString(je, "filePath", out var filePath) && TryParsePathOrUriString(filePath, out uri))
                {
                    inlineSelection = TryExtractInlineLineSelection(je);
                    return true;
                }
                if (TryGetJsonString(je, "uri", out var nestedUri) && TryParsePathOrUriString(nestedUri, out uri))
                {
                    inlineSelection = TryExtractInlineLineSelection(je);
                    return true;
                }
                if (TryGetJsonString(je, "path", out var pathStr))
                {
                    var scheme = TryGetJsonString(je, "scheme", out var sc) ? sc : "file";
                    if (string.Equals(scheme, "file", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParsePathOrUriString(pathStr, out uri))
                        {
                            inlineSelection = TryExtractInlineLineSelection(je);
                            return true;
                        }
                    }
                    else if (Uri.TryCreate($"{scheme}:{pathStr}", UriKind.Absolute, out var customUri))
                    {
                        uri = customUri;
                        inlineSelection = TryExtractInlineLineSelection(je);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool TryParsePathOrUriString(string raw, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) &&
            !string.Equals(parsed.Scheme, Path.GetPathRoot(trimmed)?.TrimEnd(':', '\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            if (parsed.Scheme.Length > 1)
            {
                uri = parsed;
                return true;
            }
        }

        try
        {
            var full = Path.GetFullPath(trimmed);
            uri = new Uri(full);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static CoreTextRange? TryExtractInlineLineSelection(JsonElement obj)
    {
        if (obj.TryGetProperty("line", out var lineEl) && lineEl.ValueKind == JsonValueKind.Number && lineEl.TryGetInt32(out var ln))
        {
            int oneBasedLine = Math.Max(1, ln);
            int col = 1;
            if (obj.TryGetProperty("column", out var colEl) && colEl.ValueKind == JsonValueKind.Number && colEl.TryGetInt32(out var c))
                col = Math.Max(1, c);
            return new CoreTextRange(oneBasedLine, col, oneBasedLine, col);
        }
        return null;
    }

    private static void TryExtractOpenOptions(
        object? raw,
        ref int? viewColumn,
        ref bool preserveFocus,
        ref CoreTextRange? selection)
    {
        if (raw is not JsonElement je || je.ValueKind != JsonValueKind.Object)
            return;

        if (je.TryGetProperty("viewColumn", out var vc) && vc.ValueKind == JsonValueKind.Number && vc.TryGetInt32(out var col))
            viewColumn = col;

        if (je.TryGetProperty("preserveFocus", out var pf) && pf.ValueKind is JsonValueKind.True or JsonValueKind.False)
            preserveFocus = pf.GetBoolean();

        if (je.TryGetProperty("selection", out var sel) && sel.ValueKind == JsonValueKind.Object)
        {
            // VS Code Range: { start: { line, character }, end: { line, character } } (0-based)
            if (sel.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.Object &&
                st.TryGetProperty("line", out var sl) && sl.TryGetInt32(out var sLine))
            {
                int sChar = st.TryGetProperty("character", out var sc) && sc.TryGetInt32(out var scv) ? scv : 0;
                int eLine = sLine;
                int eChar = sChar;
                if (sel.TryGetProperty("end", out var en) && en.ValueKind == JsonValueKind.Object &&
                    en.TryGetProperty("line", out var el) && el.TryGetInt32(out var eLineVal))
                {
                    eLine = eLineVal;
                    eChar = en.TryGetProperty("character", out var ec) && ec.TryGetInt32(out var ecv) ? ecv : 0;
                }
                selection = new CoreTextRange(
                    Math.Max(1, sLine + 1),
                    Math.Max(1, sChar + 1),
                    Math.Max(1, eLine + 1),
                    Math.Max(1, eChar + 1));
            }
            // Monaco Range: { startLineNumber, startColumn, endLineNumber, endColumn } (1-based)
            else if (sel.TryGetProperty("startLineNumber", out var sln) && sln.TryGetInt32(out var startLine))
            {
                int startCol = sel.TryGetProperty("startColumn", out var sc) && sc.TryGetInt32(out var scv) ? scv : 1;
                int endLine = sel.TryGetProperty("endLineNumber", out var eln) && eln.TryGetInt32(out var elv) ? elv : startLine;
                int endCol = sel.TryGetProperty("endColumn", out var ec) && ec.TryGetInt32(out var ecv) ? ecv : startCol;
                selection = new CoreTextRange(
                    Math.Max(1, startLine),
                    Math.Max(1, startCol),
                    Math.Max(1, endLine),
                    Math.Max(1, endCol));
            }
        }
    }

    private static bool TryGetJsonString(JsonElement obj, string prop, out string value)
    {
        value = string.Empty;
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s)
        {
            value = s;
            return true;
        }
        return false;
    }

    // ---- Official AwA.Extensions One-Click Install + C# Workspace Recommendation ----

    public async Task<VsixOperationResult> InstallAndEnableOfficialExtensionAsync(
        OfficialExtensionCatalogEntry entry,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.CanInstall)
        {
            return new VsixOperationResult(
                Succeeded: false,
                FailureCode: VsixFailureCode.ArchiveNotFound,
                FailureMessage: L("extui.officialPackageMissing", string.IsNullOrWhiteSpace(entry.VsixPath) ? entry.Id : entry.VsixPath),
                Extension: null,
                Snapshot: extensionCatalog.Peek());
        }

        await InvokeOnUiAsync(() =>
        {
            officialExtensionInstallingId.Value = entry.Id;
            UpdateInstallingStatusDirectOnUi(entry.Id, entry.VsixExists ? L("openvsx.statusInstalling") : L("openvsx.statusDownloading"));
            return true;
        }, cancellation).ConfigureAwait(false);

        string? downloadedTempPath = null;
        try
        {
            string vsixPathToInstall;
            string? expectedPackageSha = null;

            if (entry.VsixExists)
            {
                if (!string.IsNullOrWhiteSpace(entry.ExpectedSha256))
                {
                    var actualHash = await ComputeFileSha256HexAsync(entry.VsixPath, cancellation).ConfigureAwait(false);
                    if (!string.Equals(actualHash, entry.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return new VsixOperationResult(
                            Succeeded: false,
                            FailureCode: VsixFailureCode.InvalidArchive,
                            FailureMessage: L("extui.officialHashMismatch", entry.Id),
                            Extension: null,
                            Snapshot: extensionCatalog.Peek());
                    }
                    expectedPackageSha = actualHash;
                }
                vsixPathToInstall = entry.VsixPath;
            }
            else
            {
                var client = ResolveOfficialCatalogClient();
                var cacheDir = Path.Combine(ProfileDirectory, OfficialExtensionsCacheDirectoryName);
                var progress = new Progress<double>(fraction =>
                {
                    int pct = Math.Clamp((int)Math.Round(fraction * 100.0), 0, 100);
                    Post(() => UpdateInstallingStatusDirectOnUi(entry.Id, L("openvsx.statusDownloadingPercent", pct)));
                });

                var download = await client.DownloadVsixAsync(
                    entry.Id,
                    entry.Version,
                    entry.DownloadUrl!,
                    cacheDir,
                    expectedSha256: entry.ExpectedSha256,
                    sha256Url: entry.Sha256Url,
                    expectedByteLength: entry.ByteLength,
                    progress: progress,
                    ct: cancellation).ConfigureAwait(false);

                if (!download.Succeeded || string.IsNullOrWhiteSpace(download.LocalVsixPath))
                {
                    var errMsg = download.ErrorMessage ?? L("extui.officialInstallFailed", entry.DisplayName);
                    var failureCode = errMsg.Contains("SHA-256", StringComparison.OrdinalIgnoreCase)
                        ? VsixFailureCode.VsixManifestMismatch
                        : VsixFailureCode.IoError;
                    return new VsixOperationResult(
                        Succeeded: false,
                        FailureCode: failureCode,
                        FailureMessage: errMsg,
                        Extension: extensions.Manager.GetSnapshot().FindExtension(entry.Id),
                        Snapshot: extensions.Manager.GetSnapshot());
                }

                downloadedTempPath = download.LocalVsixPath;
                vsixPathToInstall = downloadedTempPath;
                expectedPackageSha = download.ActualSha256;

                await SetInstallingStatusOnUiAsync(entry.Id, L("openvsx.statusInstalling"), cancellation).ConfigureAwait(false);
            }

            var currentSnapshot = extensions.Manager.GetSnapshot();
            if (currentSnapshot.CatalogVersion == 0 && File.Exists(Path.Combine(ProfileDirectory, "state.json")))
                currentSnapshot = await extensions.InitializeAsync(cancellation).ConfigureAwait(false);

            var existing = currentSnapshot.FindExtension(entry.Id);
            var installOptions = new VsixInstallOptions
            {
                ExpectedExtensionId = entry.Id,
                ExpectedVersion = entry.Version,
                ExpectedPackageSha256 = expectedPackageSha,
            };

            var installed = existing is not null
                ? await extensions.UpgradeAsync(existing.ExtensionId, vsixPathToInstall, cancellation, installOptions).ConfigureAwait(false)
                : await extensions.InstallLocalVsixAsync(vsixPathToInstall, cancellation, installOptions).ConfigureAwait(false);

            await InvokeOnUiAsync(() =>
            {
                if (existing is not null)
                    ApplyUpgradeResultOnUi(installed);
                else
                    ApplyInstallResultOnUi(installed);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);

            if (!installed.Succeeded || installed.Extension is null)
                return installed;

            var enabled = await TrustAndEnableExtensionAsync(
                installed.Extension.ExtensionId,
                installed.Extension.PackageSha256,
                installed.Extension.EntryDirectory,
                cancellation).ConfigureAwait(false);

            if (enabled.Succeeded)
            {
                await ApplyOpenVsxUiUpdateAsync(() =>
                {
                    RemoveExtensionUpdateCandidateDirectOnUi(entry.Id);
                    RemoveAvailableUpdateDirectOnUi(entry.Id);
                    ShowNotificationOnUi(
                        NotificationSeverity.Info,
                        L("extui.officialInstalled", entry.DisplayName, entry.Version),
                        source: L("extui.officialSource"));
                }, CancellationToken.None).ConfigureAwait(false);
            }

            return enabled;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(downloadedTempPath))
                SafeDeleteOpenVsxTempFile(downloadedTempPath);

            await ClearInstallingStatusOnUiAsync(entry.Id).ConfigureAwait(false);
            if (uiDispatcher.IsAlive && !IsTeardownStarted)
            {
                Post(() =>
                {
                    if (string.Equals(officialExtensionInstallingId.Peek(), entry.Id, StringComparison.OrdinalIgnoreCase))
                        officialExtensionInstallingId.Value = null;
                });
            }
        }
    }

    internal void TriggerInstallOfficialExtensionFromUi(OfficialExtensionCatalogEntry entry)
    {
        if (officialExtensionInstallingId.Peek() is not null || IsTeardownStarted)
            return;

        Tasks.Run(
            DiagnosticCategories.ExtensionHost,
            "official_catalog.install",
            async ct =>
            {
                try
                {
                    var res = await InstallAndEnableOfficialExtensionAsync(entry, ct).ConfigureAwait(false);
                    if (!res.Succeeded)
                    {
                        ShowNotificationOnUi(
                            NotificationSeverity.Error,
                            res.FailureMessage ?? L("extui.officialInstallFailed", entry.DisplayName),
                            source: L("extui.officialSource"));
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    ShowNotificationOnUi(NotificationSeverity.Error, ex.Message, source: L("extui.officialSource"));
                }
            },
            epoch: uiDispatcher.CurrentEpoch);
    }

    internal void ScheduleWorkspaceCSharpRecommendationCheckOnUi(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || IsTeardownStarted || !WindowScope.IsActive)
            return;

        var normalizedRoot = Path.GetFullPath(workspaceRoot);
        if (string.Equals(csharpRecommendationPromptedForRoot, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return;

        var catalogEntry = officialExtensionCatalog.Peek().FindById(OfficialCSharpExtensionId);
        if (catalogEntry is null || !catalogEntry.CanInstall)
            return;

        if (extensionCatalog.Peek().FindExtension(OfficialCSharpExtensionId) is not null)
            return;

        if (IsRecommendationDismissedInProfile(OfficialCSharpExtensionId))
            return;

        csharpRecommendationPromptedForRoot = normalizedRoot;
        var expectedEpoch = WorkspaceEpoch;
        var expectedUiEpoch = uiDispatcher.CurrentEpoch;

        Tasks.Run(
            DiagnosticCategories.Workspace,
            "workspace.recommend_csharp_ext",
            async ct =>
            {
                bool hasCSharpProject = await Task.Run(() => ContainsCSharpProjectFiles(normalizedRoot, ct), ct)
                    .ConfigureAwait(false);
                if (!hasCSharpProject || ct.IsCancellationRequested || !WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                    return;

                PostForEpoch(
                    expectedUiEpoch,
                    () =>
                    {
                        if (!WindowScope.IsActive || WorkspaceEpoch != expectedEpoch)
                            return;
                        if (extensionCatalog.Peek().FindExtension(OfficialCSharpExtensionId) is not null)
                            return;
                        if (IsRecommendationDismissedInProfile(OfficialCSharpExtensionId))
                            return;

                        var capturedEntry = catalogEntry;
                        ShowNotificationOnUi(
                            severity: NotificationSeverity.Info,
                            message: L("extui.csharpRecommendation"),
                            source: L("extui.officialSource"),
                            actions:
                            [
                                new WorkbenchNotificationAction(
                                    Label: L("extensions.install"),
                                    IsPrimary: true,
                                    OnInvoke: () => TriggerInstallOfficialExtensionFromUi(capturedEntry)),
                                new WorkbenchNotificationAction(
                                    Label: L("extui.notNow"),
                                    IsPrimary: false,
                                    OnInvoke: () => MarkRecommendationDismissedInProfile(OfficialCSharpExtensionId)),
                            ]);
                    },
                    DiagnosticCategories.Workspace,
                    "workspace.recommend_csharp_ext.toast");
            },
            epoch: expectedUiEpoch);
    }

    private static bool ContainsCSharpProjectFiles(string root, CancellationToken ct)
    {
        if (!Directory.Exists(root))
            return false;

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = queue.Dequeue();

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }

            for (int i = 0; i < files.Length; i++)
            {
                var f = files[i];
                if (f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (depth >= 2)
                continue;

            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch { continue; }

            for (int i = 0; i < subdirs.Length; i++)
            {
                var name = Path.GetFileName(subdirs[i]);
                if (string.IsNullOrEmpty(name) ||
                    name is ".git" or "bin" or "obj" or "node_modules" or ".vs" or ".idea" or "artifacts")
                    continue;
                queue.Enqueue((subdirs[i], depth + 1));
            }
        }

        return false;
    }

    private bool IsRecommendationDismissedInProfile(string extensionId)
    {
        var path = Path.Combine(ProfileDirectory, DismissedRecommendationsFileName);
        if (!File.Exists(path))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind == JsonValueKind.String &&
                    string.Equals(elem.GetString(), extensionId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private void MarkRecommendationDismissedInProfile(string extensionId)
    {
        try
        {
            Directory.CreateDirectory(ProfileDirectory);
            var path = Path.Combine(ProfileDirectory, DismissedRecommendationsFileName);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(path))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var elem in doc.RootElement.EnumerateArray())
                        {
                            if (elem.ValueKind == JsonValueKind.String && elem.GetString() is { Length: > 0 } s)
                                set.Add(s);
                        }
                    }
                }
                catch
                {
                }
            }
            set.Add(extensionId);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartArray();
                foreach (var item in set)
                    writer.WriteStringValue(item);
                writer.WriteEndArray();
            }
            File.WriteAllBytes(path, ms.ToArray());
        }
        catch
        {
        }
    }

    private static async Task<string> ComputeFileSha256HexAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
