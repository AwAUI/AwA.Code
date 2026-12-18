using System.Buffers.Binary;
using System.Text.Json;

namespace AwA.Code.Core.Extensions;

/// <summary>
/// <c>awa.nativeMain</c>: native (NativeAOT C#) extension entry points. See docs/native-csharp-extension-host-design.html §4.
/// </summary>
internal static partial class VsixPackageInspector
{
    internal const string NativeDocumentSyncNone = "none";
    internal const string NativeDocumentSyncSelector = "selector";
    internal const string NativeDocumentSyncAll = "all";

    /// <summary>
    /// Parses <c>awa.nativeMain</c>. Accepts the shorthand <c>"awa": { "nativeMain": "bin/x" }</c> or the object form
    /// <c>{ "path": string | { "&lt;target-platform&gt;": string }, "protocol": 2, "documentSync": "none", "dev": { "command", "args" } }</c>.
    /// When <paramref name="fileExists"/> is provided every declared executable must exist (a missing <c>.exe</c> suffix
    /// is completed for <c>win32-*</c> targets).
    /// </summary>
    internal static bool TryReadNativeMain(
        JsonElement manifestRoot,
        Func<string, bool>? fileExists,
        out ExtensionNativeEntryPoint? nativeMain,
        out VsixFailureCode failureCode,
        out string? error)
    {
        nativeMain = null;
        failureCode = VsixFailureCode.None;
        error = null;

        if (manifestRoot.ValueKind != JsonValueKind.Object ||
            !manifestRoot.TryGetProperty("awa", out var awa) || awa.ValueKind != JsonValueKind.Object ||
            !awa.TryGetProperty("nativeMain", out var declared) || declared.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        JsonElement pathElement;
        int protocol = ExtensionHostConstants.ProtocolVersion;
        string documentSync = NativeDocumentSyncNone;
        string? devCommand = null;
        List<string>? devArgs = null;

        switch (declared.ValueKind)
        {
            case JsonValueKind.String:
                pathElement = declared;
                break;
            case JsonValueKind.Object:
                if (!declared.TryGetProperty("path", out pathElement))
                    return Fail("'awa.nativeMain.path' is required.", out failureCode, out error);

                if (declared.TryGetProperty("protocol", out var protocolEl))
                {
                    if (protocolEl.ValueKind != JsonValueKind.Number || !protocolEl.TryGetInt32(out protocol) || protocol < 1)
                        return Fail("'awa.nativeMain.protocol' must be a positive integer.", out failureCode, out error);
                    if (protocol > ExtensionHostConstants.ProtocolVersion)
                    {
                        return Fail(
                            $"'awa.nativeMain.protocol' {protocol} is newer than supported protocol v{ExtensionHostConstants.ProtocolVersion}.",
                            out failureCode,
                            out error);
                    }
                }

                if (declared.TryGetProperty("documentSync", out var syncEl))
                {
                    documentSync = syncEl.ValueKind == JsonValueKind.String ? syncEl.GetString() ?? "" : "";
                    if (documentSync is not (NativeDocumentSyncNone or NativeDocumentSyncSelector or NativeDocumentSyncAll))
                        return Fail("'awa.nativeMain.documentSync' must be 'none', 'selector' or 'all'.", out failureCode, out error);
                }

                if (declared.TryGetProperty("dev", out var dev) && dev.ValueKind == JsonValueKind.Object)
                {
                    if (!dev.TryGetProperty("command", out var cmd) || cmd.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(cmd.GetString()))
                    {
                        return Fail("'awa.nativeMain.dev.command' must be a non-empty string.", out failureCode, out error);
                    }
                    devCommand = cmd.GetString()!.Trim();
                    devArgs = [];
                    if (dev.TryGetProperty("args", out var args))
                    {
                        if (args.ValueKind != JsonValueKind.Array)
                            return Fail("'awa.nativeMain.dev.args' must be an array of strings.", out failureCode, out error);
                        foreach (var a in args.EnumerateArray())
                        {
                            if (a.ValueKind != JsonValueKind.String)
                                return Fail("'awa.nativeMain.dev.args' must be an array of strings.", out failureCode, out error);
                            devArgs.Add(a.GetString()!);
                        }
                    }
                }
                break;
            default:
                return Fail("'awa.nativeMain' must be a string or an object.", out failureCode, out error);
        }

        var executables = new List<ExtensionNativeExecutable>();
        if (pathElement.ValueKind == JsonValueKind.String)
        {
            if (!TryResolveNativeExecutable(ExtensionTargetPlatform.Universal, pathElement.GetString(), "awa.nativeMain.path",
                    fileExists, out var exe, out failureCode, out error))
            {
                return false;
            }
            executables.Add(exe!);
        }
        else if (pathElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var platform in pathElement.EnumerateObject())
            {
                var normalizedPlatform = ExtensionTargetPlatform.Normalize(platform.Name);
                if (platform.Value.ValueKind != JsonValueKind.String)
                    return Fail($"'awa.nativeMain.path.{platform.Name}' must be a string.", out failureCode, out error);
                if (!TryResolveNativeExecutable(normalizedPlatform, platform.Value.GetString(), $"awa.nativeMain.path.{platform.Name}",
                        fileExists, out var exe, out failureCode, out error))
                {
                    return false;
                }
                executables.Add(exe!);
            }
            if (executables.Count == 0)
                return Fail("'awa.nativeMain.path' must declare at least one target platform.", out failureCode, out error);
        }
        else
        {
            return Fail("'awa.nativeMain.path' must be a string or an object keyed by target platform.", out failureCode, out error);
        }

        nativeMain = new ExtensionNativeEntryPoint(executables, protocol, documentSync, devCommand, devArgs);
        return true;

        static bool Fail(string message, out VsixFailureCode code, out string? err)
        {
            code = VsixFailureCode.InvalidPackageManifest;
            err = message;
            return false;
        }
    }

    private static bool TryResolveNativeExecutable(
        string platform,
        string? raw,
        string fieldName,
        Func<string, bool>? fileExists,
        out ExtensionNativeExecutable? executable,
        out VsixFailureCode failureCode,
        out string? error)
    {
        executable = null;
        if (!TryNormalizeRelativeEntryPath(raw, fieldName, out var relative, out failureCode, out error))
            return false;

        if (fileExists is not null && !fileExists(relative))
        {
            bool windows = platform.StartsWith("win32-", StringComparison.OrdinalIgnoreCase);
            if (windows && !relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && fileExists(relative + ".exe"))
            {
                relative += ".exe";
            }
            else
            {
                failureCode = VsixFailureCode.EntryPointMissing;
                error = $"Declared '{fieldName}' executable '{raw}' does not exist in the extension.";
                return false;
            }
        }

        executable = new ExtensionNativeExecutable(platform, relative);
        return true;
    }

    /// <summary>Normalizes a manifest path to a forward-slash path strictly inside <c>extension/</c>.</summary>
    internal static bool TryNormalizeRelativeEntryPath(
        string? rawPath,
        string fieldName,
        out string relative,
        out VsixFailureCode failureCode,
        out string? error)
    {
        relative = "";
        failureCode = VsixFailureCode.None;
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            failureCode = VsixFailureCode.InvalidPackageManifest;
            error = $"'{fieldName}' cannot be empty.";
            return false;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.Contains('\0') || trimmed.StartsWith('/') || trimmed.StartsWith('\\') ||
            (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'))
        {
            failureCode = VsixFailureCode.EntryPointOutOfBounds;
            error = $"'{fieldName}' must be a relative path inside extension/: '{rawPath}'.";
            return false;
        }

        var stack = new List<string>();
        foreach (var seg in trimmed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".")
                continue;
            if (seg == "..")
            {
                if (stack.Count == 0)
                {
                    failureCode = VsixFailureCode.EntryPointOutOfBounds;
                    error = $"'{fieldName}' escapes extension root: '{rawPath}'.";
                    return false;
                }
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if (seg.Contains(':'))
            {
                failureCode = VsixFailureCode.EntryPointOutOfBounds;
                error = $"'{fieldName}' contains invalid segment: '{rawPath}'.";
                return false;
            }
            stack.Add(seg);
        }

        if (stack.Count == 0)
        {
            failureCode = VsixFailureCode.EntryPointOutOfBounds;
            error = $"'{fieldName}' does not point to a file inside extension/: '{rawPath}'.";
            return false;
        }

        relative = string.Join('/', stack);
        return true;
    }

    /// <summary>
    /// Resolves a native executable inside <paramref name="entryDirectory"/>; on Windows targets a missing <c>.exe</c>
    /// suffix is completed. Returns <see langword="null"/> when the path escapes the directory.
    /// </summary>
    internal static string? ResolveNativeExecutableInside(string entryDirectory, string relativePath, string targetPlatform)
    {
        var resolved = ResolveAndVerifyInside(entryDirectory, relativePath);
        if (resolved is null)
            return null;
        if (!File.Exists(resolved) &&
            targetPlatform.StartsWith("win32-", StringComparison.OrdinalIgnoreCase) &&
            !resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(resolved + ".exe"))
        {
            return resolved + ".exe";
        }
        return resolved;
    }

    /// <summary>
    /// After extraction: marks declared native executables user-executable (Windows-built zips carry no Unix mode bits)
    /// and verifies each platform-specific binary's format and CPU architecture. A single (<c>universal</c>) path is
    /// checked against <paramref name="packageTargetPlatform"/> when the VSIX itself is platform-specific.
    /// </summary>
    internal static (VsixFailureCode Code, string? Error) PrepareExtractedNativeExecutables(
        string entryDirectory,
        ExtensionNativeEntryPoint? nativeMain,
        string? packageTargetPlatform = null)
    {
        if (nativeMain is null)
            return (VsixFailureCode.None, null);

        foreach (var exe in nativeMain.Executables)
        {
            var path = ResolveAndVerifyInside(entryDirectory, exe.RelativePath);
            if (path is null || !File.Exists(path))
                return (VsixFailureCode.EntryPointMissing, $"Extracted awa.nativeMain executable not found: {exe.RelativePath}");

            var checkedPlatform = string.Equals(exe.TargetPlatform, ExtensionTargetPlatform.Universal, StringComparison.OrdinalIgnoreCase) &&
                                  !string.IsNullOrWhiteSpace(packageTargetPlatform)
                ? packageTargetPlatform
                : exe.TargetPlatform;
            if (!NativeBinaryMatchesPlatform(path, checkedPlatform, out var reason))
                return (VsixFailureCode.InvalidPackageManifest, $"awa.nativeMain executable '{exe.RelativePath}' {reason}");

            if (!OperatingSystem.IsWindows())
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null)
                    return (VsixFailureCode.SymlinkOrSpecialEntryDetected, $"awa.nativeMain executable is a link: {exe.RelativePath}");
                File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
            }
        }
        return (VsixFailureCode.None, null);
    }

    /// <summary>
    /// Checks the executable header (Mach-O / ELF / PE) and CPU type against a VS Code target platform.
    /// <c>universal</c> entries are not checked: their platform is unknown until runtime.
    /// </summary>
    internal static bool NativeBinaryMatchesPlatform(string path, string targetPlatform, out string? reason)
    {
        reason = null;
        if (string.Equals(targetPlatform, ExtensionTargetPlatform.Universal, StringComparison.OrdinalIgnoreCase))
            return true;

        int dash = targetPlatform.IndexOf('-');
        if (dash <= 0)
            return true;
        var os = targetPlatform[..dash];
        var arch = targetPlatform[(dash + 1)..];

        Span<byte> header = stackalloc byte[64];
        int read;
        try
        {
            using var stream = File.OpenRead(path);
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (os == "win32" && read >= 0x40)
            {
                if (header[0] != (byte)'M' || header[1] != (byte)'Z')
                {
                    reason = "is not a valid PE executable.";
                    return false;
                }
                int peOffset = BinaryPrimitives.ReadInt32LittleEndian(header[0x3C..]);
                if (peOffset <= 0 || peOffset > stream.Length - 6)
                {
                    reason = "is not a valid PE executable.";
                    return false;
                }
                Span<byte> pe = stackalloc byte[6];
                stream.Position = peOffset;
                if (stream.ReadAtLeast(pe, 6, throwOnEndOfStream: false) < 6 || !pe[..4].SequenceEqual("PE\0\0"u8))
                {
                    reason = "is not a valid PE executable.";
                    return false;
                }
                ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(pe[4..]);
                return CheckArch(machine switch { 0x8664 => "x64", 0xAA64 => "arm64", 0x014C => "ia32", _ => "unknown" }, arch, out reason);
            }
        }
        catch (IOException ex)
        {
            reason = $"cannot be read: {ex.Message}";
            return false;
        }

        if (read < 20)
        {
            reason = "is too small to be an executable.";
            return false;
        }

        switch (os)
        {
            case "darwin":
            {
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (magic == 0xBEBAFECA) // FAT (universal) Mach-O, stored big-endian
                    return true;
                if (magic != 0xFEEDFACF)
                {
                    reason = "is not a 64-bit Mach-O executable.";
                    return false;
                }
                uint cpu = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
                return CheckArch(cpu switch { 0x0100000C => "arm64", 0x01000007 => "x64", _ => "unknown" }, arch, out reason);
            }
            case "linux":
            case "alpine":
            {
                if (!header[..4].SequenceEqual((ReadOnlySpan<byte>)[0x7F, 0x45, 0x4C, 0x46]))
                {
                    reason = "is not an ELF executable.";
                    return false;
                }
                ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(header[0x12..]);
                return CheckArch(machine switch { 0x3E => "x64", 0xB7 => "arm64", 0x28 => "armhf", _ => "unknown" }, arch, out reason);
            }
            case "win32":
                reason = "is not a valid PE executable.";
                return false;
            default:
                return true;
        }

        static bool CheckArch(string actual, string expected, out string? why)
        {
            why = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"targets '{actual}' but the package declares '{expected}'.";
            return why is null;
        }
    }
}
