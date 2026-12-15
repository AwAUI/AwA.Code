using System.Text.Json.Serialization;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Core.Updates;

public enum UpdateMode
{
    Default = 0,
    Start = 1,
    Manual = 2,
    None = 3,
}

public enum UpdateChannel
{
    Stable = 0,
    Prerelease = 1,
}

public enum UpdateArchiveFormat
{
    Unknown = 0,
    Zip = 1,
    TarGz = 2,
}

public enum UpdateInstallTargetKind
{
    MacOsAppBundle = 0,
    PortableDirectory = 1,
    DevelopmentBuild = 2,
    ReadOnlyLocation = 3,
    Unknown = 4,
}

public readonly record struct UpdateSettingsSnapshot(
    UpdateMode Mode,
    UpdateChannel Channel,
    bool ShowReleaseNotes,
    string? CustomFeedUrl)
{
    public static UpdateSettingsSnapshot Default =>
        new(UpdateMode.Default, UpdateChannel.Stable, ShowReleaseNotes: true, CustomFeedUrl: null);

    public static UpdateMode ParseMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "none" or "off" or "disabled" => UpdateMode.None,
        "manual" => UpdateMode.Manual,
        "start" => UpdateMode.Start,
        _ => UpdateMode.Default,
    };

    public static UpdateChannel ParseChannel(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "prerelease" or "pre-release" or "preview" or "insiders" or "beta" => UpdateChannel.Prerelease,
        _ => UpdateChannel.Stable,
    };
}

public sealed record UpdateFeedOptions
{
    public const string DefaultGitHubApiBaseUrl = "https://api.github.com";

    public string Repository { get; init; } = AppVersionInfo.Current.Repository;
    public string? FeedUrl { get; init; }
    public string GitHubApiBaseUrl { get; init; } = DefaultGitHubApiBaseUrl;
    public UpdateChannel Channel { get; init; } = UpdateChannel.Stable;
    public SemVer CurrentVersion { get; init; } = AppVersionInfo.Current.Version;
    public string RuntimeIdentifier { get; init; } = AppVersionInfo.Current.RuntimeIdentifier;
    public string? StagingDirectory { get; init; }
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(10);
    public long MaxPackageBytes { get; init; } = 512L * 1024 * 1024;
    public TimeSpan StartupCheckDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan BackgroundCheckInterval { get; init; } = TimeSpan.FromHours(4);
}

public sealed record UpdateAssetInfo(
    string Name,
    string DownloadUrl,
    long SizeBytes,
    string RuntimeIdentifier,
    UpdateArchiveFormat Format,
    string? ExpectedSha256 = null);

public sealed record UpdateReleaseInfo(
    string TagName,
    SemVer Version,
    string Name,
    string ReleaseNotes,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    bool IsPrerelease,
    UpdateAssetInfo? Asset,
    string? ChecksumsAssetUrl = null,
    string? ManifestAssetUrl = null);

public readonly record struct UpdateProgress(
    long BytesReceived,
    long? TotalBytes,
    string Phase)
{
    public int? Percentage =>
        TotalBytes is { } total and > 0
            ? (int)Math.Clamp(BytesReceived * 100L / total, 0L, 100L)
            : null;
}

/// <summary>
/// Exhaustive C# 15 closed ADT representing every lifecycle state of application updates.
/// </summary>
public closed record class UpdateState
{
    public sealed record Idle : UpdateState;

    public sealed record Disabled(bool IsManual = false) : UpdateState;

    public sealed record Checking(bool IsManual) : UpdateState;

    public sealed record UpToDate(
        SemVer CurrentVersion,
        DateTimeOffset CheckedAt,
        bool IsManual) : UpdateState;

    public sealed record Available(
        UpdateReleaseInfo Release,
        bool IsManual) : UpdateState;

    public sealed record Downloading(
        UpdateReleaseInfo Release,
        long BytesReceived,
        long? TotalBytes) : UpdateState
    {
        public int? Percentage =>
            TotalBytes is { } total and > 0
                ? (int)Math.Clamp(BytesReceived * 100L / total, 0L, 100L)
                : null;
    }

    public sealed record Verifying(UpdateReleaseInfo Release) : UpdateState;

    public sealed record ReadyToInstall(
        UpdateReleaseInfo Release,
        string StagedPayloadDirectory,
        string ArchivePath,
        string VerifiedSha256,
        bool CanSelfUpdateInPlace,
        UpdateInstallTargetKind TargetKind) : UpdateState;

    public sealed record Applying(UpdateReleaseInfo Release) : UpdateState;

    public sealed record Error(
        string Message,
        string? Detail,
        bool IsManual,
        DateTimeOffset OccurredAt) : UpdateState;
}

public sealed record UpdateInstallTarget(
    UpdateInstallTargetKind Kind,
    string InstallPath,
    string ExecutablePath,
    string? Reason = null)
{
    public bool CanSelfUpdateInPlace =>
        Kind is UpdateInstallTargetKind.MacOsAppBundle or UpdateInstallTargetKind.PortableDirectory;
}

public sealed record UpdateApplyResult(
    bool Succeeded,
    bool ShouldExitApplication,
    string? HelperScriptPath,
    string? Message,
    UpdateInstallTargetKind TargetKind);

/// <summary>
/// AOT-safe persisted update state stored in <c>&lt;profileDir&gt;/updates/state.json</c>.
/// </summary>
public sealed class PersistedUpdateState
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("lastCheckedUtc")]
    public DateTimeOffset? LastCheckedUtc { get; set; }

    [JsonPropertyName("skippedVersion")]
    public string? SkippedVersion { get; set; }

    [JsonPropertyName("pendingVersion")]
    public string? PendingVersion { get; set; }

    [JsonPropertyName("pendingTagName")]
    public string? PendingTagName { get; set; }

    [JsonPropertyName("pendingReleaseName")]
    public string? PendingReleaseName { get; set; }

    [JsonPropertyName("pendingReleaseNotes")]
    public string? PendingReleaseNotes { get; set; }

    [JsonPropertyName("pendingHtmlUrl")]
    public string? PendingHtmlUrl { get; set; }

    [JsonPropertyName("pendingPayloadDirectory")]
    public string? PendingPayloadDirectory { get; set; }

    [JsonPropertyName("pendingArchivePath")]
    public string? PendingArchivePath { get; set; }

    [JsonPropertyName("pendingSha256")]
    public string? PendingSha256 { get; set; }

    [JsonPropertyName("lastInstalledVersion")]
    public string? LastInstalledVersion { get; set; }

    [JsonPropertyName("pendingReleaseNotesVersion")]
    public string? PendingReleaseNotesVersion { get; set; }
}
