using System.Globalization;
using System.Runtime.InteropServices;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Core.Updates;

/// <summary>
/// Immutable compile-time and runtime version metadata for AwA.Code.
/// Zero-reflection and 100% Native AOT compatible.
/// </summary>
public sealed record AppVersionInfo(
    string VersionString,
    SemVer Version,
    string Commit,
    string Channel,
    string Repository,
    string BuildTimeUtc,
    string RuntimeIdentifier,
    string VsCodeCompatBaseline)
{
    public const string ProductName = "AwA Code";
    public const string DefaultRepository = "AwAUI/AwA.Code";
    public const string DefaultVsCodeBaseline = "1.150.0";

    public static AppVersionInfo Current { get; } = CreateCurrent();

    public bool IsDevCommit =>
        string.IsNullOrWhiteSpace(Commit) || string.Equals(Commit, "dev", StringComparison.OrdinalIgnoreCase);

    public string ShortCommit =>
        IsDevCommit
            ? "dev"
            : Commit.Length > 8 ? Commit[..8] : Commit;

    public string DisplayVersion => $"v{Version}";

    public string ChannelDisplayName => Channel.ToLowerInvariant() switch
    {
        "stable" => "Stable",
        "prerelease" or "pre-release" or "preview" or "beta" or "insiders" => "Preview",
        _ => Channel,
    };

    public static string FormatFriendlyOsDescription(string? osDescription = null, Version? macOsVersion = null)
    {
        var raw = string.IsNullOrWhiteSpace(osDescription)
            ? RuntimeInformation.OSDescription
            : osDescription.Trim();

        if (raw.StartsWith("Microsoft Windows 10.0.", StringComparison.OrdinalIgnoreCase))
        {
            var rest = raw["Microsoft Windows 10.0.".Length..];
            var buildEnd = 0;
            while (buildEnd < rest.Length && char.IsDigit(rest[buildEnd]))
                buildEnd++;

            if (buildEnd > 0 && int.TryParse(rest[..buildEnd], NumberStyles.None, CultureInfo.InvariantCulture, out var build))
            {
                var marketing = build >= 22000 ? "Windows 11" : "Windows 10";
                return $"{marketing} (Build {build})";
            }
        }

        if (raw.StartsWith("Darwin ", StringComparison.OrdinalIgnoreCase))
        {
            var effectiveMacVer = macOsVersion ?? (osDescription is null && OperatingSystem.IsMacOS() ? Environment.OSVersion.Version : null);
            if (effectiveMacVer is { Major: > 0 })
            {
                return effectiveMacVer.Build > 0
                    ? $"macOS {effectiveMacVer.Major}.{effectiveMacVer.Minor}.{effectiveMacVer.Build}"
                    : $"macOS {effectiveMacVer.Major}.{effectiveMacVer.Minor}";
            }

            var rest = raw["Darwin ".Length..];
            var spaceIdx = rest.IndexOf(' ');
            var kernel = spaceIdx > 0 ? rest[..spaceIdx] : rest;
            return string.IsNullOrWhiteSpace(kernel) ? "macOS" : $"macOS (Darwin {kernel})";
        }

        var hashIdx = raw.IndexOf(" #", StringComparison.Ordinal);
        if (hashIdx > 0)
            return raw[..hashIdx].TrimEnd();

        return raw;
    }

    public static string FormatBuildTime(string? buildTimeUtc)
    {
        if (string.IsNullOrWhiteSpace(buildTimeUtc))
            return string.Empty;

        if (DateTimeOffset.TryParse(buildTimeUtc.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        return buildTimeUtc.Trim();
    }

    public string FormatAboutSummary()
    {
        var lines = new List<string>(7)
        {
            $"{ProductName} {DisplayVersion}",
            $"Commit: {ShortCommit}",
            $"Channel: {Channel}",
            $"Runtime: {RuntimeInformation.FrameworkDescription} ({RuntimeIdentifier})",
            $"OS: {RuntimeInformation.OSDescription}",
            $"VS Code compatibility baseline: {VsCodeCompatBaseline}",
        };
        if (!string.IsNullOrWhiteSpace(BuildTimeUtc))
            lines.Insert(2, $"Built: {BuildTimeUtc}");
        return string.Join(Environment.NewLine, lines);
    }

    public static string ResolveCurrentRuntimeIdentifier(
        OSPlatform? osOverride = null,
        Architecture? archOverride = null)
    {
        var arch = archOverride ?? RuntimeInformation.OSArchitecture;
        var archSuffix = arch switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => arch.ToString().ToLowerInvariant(),
        };

        bool isWindows = osOverride.HasValue ? osOverride.Value == OSPlatform.Windows : OperatingSystem.IsWindows();
        if (isWindows)
            return $"win-{archSuffix}";

        bool isMac = osOverride.HasValue ? osOverride.Value == OSPlatform.OSX : OperatingSystem.IsMacOS();
        if (isMac)
            return $"osx-{archSuffix}";

        bool isLinux = osOverride.HasValue ? osOverride.Value == OSPlatform.Linux : OperatingSystem.IsLinux();
        if (isLinux)
            return $"linux-{archSuffix}";

        return $"unknown-{archSuffix}";
    }

    public static bool TryParseVersionTag(string? raw, out SemVer parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        return SemVer.TryParse(trimmed, out parsed);
    }

    private static AppVersionInfo CreateCurrent()
    {
        var rawVersion = string.IsNullOrWhiteSpace(GeneratedAppBuildInfo.Version)
            ? "0.1.0"
            : GeneratedAppBuildInfo.Version.Trim();

        if (!TryParseVersionTag(rawVersion, out var semVer))
            semVer = new SemVer(0, 1, 0);

        var commit = string.IsNullOrWhiteSpace(GeneratedAppBuildInfo.Commit)
            ? "dev"
            : GeneratedAppBuildInfo.Commit.Trim();

        var channel = string.IsNullOrWhiteSpace(GeneratedAppBuildInfo.Channel)
            ? (string.IsNullOrEmpty(semVer.PreRelease) ? "stable" : "prerelease")
            : GeneratedAppBuildInfo.Channel.Trim().ToLowerInvariant();

        var repository = string.IsNullOrWhiteSpace(GeneratedAppBuildInfo.Repository)
            ? DefaultRepository
            : GeneratedAppBuildInfo.Repository.Trim();

        var buildTime = GeneratedAppBuildInfo.BuildTimeUtc?.Trim() ?? string.Empty;

        return new AppVersionInfo(
            VersionString: semVer.ToString(),
            Version: semVer,
            Commit: commit,
            Channel: channel,
            Repository: repository,
            BuildTimeUtc: buildTime,
            RuntimeIdentifier: ResolveCurrentRuntimeIdentifier(),
            VsCodeCompatBaseline: DefaultVsCodeBaseline);
    }
}
