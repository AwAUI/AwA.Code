namespace AwA.Code.Core;

public sealed record ExtensionHostBundleLocation(
    string Directory,
    string BridgeScriptPath,
    string ExtHostScriptPath,
    string? ManifestPath,
    string? LicensePath);

/// <summary>
/// Locates a pre-built MIT Code OSS Extension Host bundle without referencing design/ or downloading over the network.
/// </summary>
public static class ExtensionHostLocator
{
    public static bool TryLocate(out ExtensionHostBundleLocation? location, string? explicitDirectory = null)
    {
        foreach (var candidateDir in EnumerateCandidateDirectories(explicitDirectory))
        {
            if (TryBuildLocation(candidateDir, out location))
                return true;
        }

        location = null;
        return false;
    }

    public static ExtensionHostBundleLocation LocateOrThrow(string? explicitDirectory = null)
    {
        if (TryLocate(out var location, explicitDirectory) && location is not null)
            return location;

        var searched = string.Join(", ", EnumerateCandidateDirectories(explicitDirectory));
        throw new FileNotFoundException(
            $"Built AwA.Code Extension Host bundle (bridge.mjs + extHostProcess.mjs) was not found. " +
            $"Build it with: node src/AwA.Code.ExtensionHost/build.mjs (searched: {searched})");
    }

    private static IEnumerable<string> EnumerateCandidateDirectories(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            var full = Path.GetFullPath(explicitDirectory);
            yield return full;
            yield return Path.Combine(full, "dist");
            yield break;
        }

        var envDir = Environment.GetEnvironmentVariable("AWACODE_EXTHOST_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            yield return Path.GetFullPath(envDir);

        yield return Path.Combine(AppContext.BaseDirectory, "extension-host");

        // Standard macOS .app bundle layout: Contents/MacOS/<exe> -> Contents/Resources/extension-host
        yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "extension-host"));

        var envCache = Environment.GetEnvironmentVariable("AWACODE_EXTHOST_CACHE");
        if (!string.IsNullOrWhiteSpace(envCache))
        {
            yield return Path.Combine(Path.GetFullPath(envCache), "dist");
            yield break;
        }

        var defaultCache = Path.Combine(
            Path.GetTempPath(),
            $"awacode-code-oss-{ExtensionHostConstants.LockedCommit[..12]}",
            "dist");
        yield return defaultCache;
    }

    private static bool TryBuildLocation(string directory, out ExtensionHostBundleLocation? location)
    {
        var bridge = Path.Combine(directory, "bridge.mjs");
        var extHost = Path.Combine(directory, "extHostProcess.mjs");
        if (!File.Exists(bridge) || !File.Exists(extHost))
        {
            location = null;
            return false;
        }

        var manifest = Path.Combine(directory, "manifest.json");
        var license = Path.Combine(directory, "CODE_OSS_LICENSE.txt");
        location = new ExtensionHostBundleLocation(
            Directory: directory,
            BridgeScriptPath: bridge,
            ExtHostScriptPath: extHost,
            ManifestPath: File.Exists(manifest) ? manifest : null,
            LicensePath: File.Exists(license) ? license : null);
        return true;
    }
}
