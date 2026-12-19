using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;
using AwA.Code.Core.Updates;

namespace AwA.Code.Desktop;

public sealed record WorkbenchOptions
{
    public const string CliCommandName = "awacode";

    public string? InitialPath { get; init; }
    /// <summary>
    /// Additional file paths passed on the command line (e.g. <c>awacode a.cs b.cs</c>) to open in editor tabs.
    /// </summary>
    public IReadOnlyList<string> AdditionalPaths { get; init; } = Array.Empty<string>();
    internal IReadOnlyList<string> RawCliArgs { get; init; } = Array.Empty<string>();
    /// <summary>Optional 1-based line number from <c>-g</c> / <c>--goto file:line[:col]</c>.</summary>
    public int? InitialGotoLine { get; init; }
    /// <summary>Optional 1-based column number from <c>-g</c> / <c>--goto file:line:col</c>.</summary>
    public int? InitialGotoColumn { get; init; }
    /// <summary>Optional file pair from <c>-d</c> / <c>--diff left right</c>.</summary>
    public (string LeftPath, string RightPath)? InitialDiffFiles { get; init; }
    /// <summary>When <see langword="true"/>, prints CLI usage to stdout and exits without starting the GUI.</summary>
    public bool ShowHelp { get; init; }
    /// <summary>When <see langword="true"/>, prints version information to stdout and exits without starting the GUI.</summary>
    public bool ShowVersion { get; init; }
    /// <summary>
    /// When <see langword="true"/>, opens a clean empty window without auto-loading <see cref="Environment.CurrentDirectory"/>
    /// (used by <c>File &gt; New Window</c> / <c>Ctrl+Shift+N</c> when no target path is specified).
    /// </summary>
    public bool StartEmptyWindow { get; init; }
    /// <summary>
    /// <see langword="true"/> when the process was started without path arguments or <c>-n</c> from a directory that is
    /// not a user workspace (filesystem root, system directory, app bundle or install folder). The previous workspace
    /// is then reopened according to <c>window.restoreWindows</c> via <see cref="ResolveStartupWorkspaceRestore"/>.
    /// </summary>
    public bool RestorePreviousWorkspaceOnStartup { get; init; }
    public string? ProfileDirectory { get; init; }
    public string? DisplayLocaleOverride { get; init; }
    internal bool InvalidDisplayLocaleArgument { get; init; }
    public string? ExtensionHostDirectory { get; init; }
    internal IReadOnlyList<string> ChatStageBExtensions { get; init; } = [];
    public bool DisableExtensionHost { get; init; }
    public string? InitialSidebarView { get; init; }
    public string? NodeExecutable { get; init; }
    /// <summary>
    /// Development source directory of a native (C#) extension (<c>--native-extension-dev</c> /
    /// <c>AWACODE_NATIVE_EXT_DEV</c>). When the installed extension with the same id is activated in the native host,
    /// its <c>awa.nativeMain.dev</c> command (for example <c>dotnet run</c>) is launched from this directory instead of
    /// the packaged executable, with a relaxed startup timeout.
    /// </summary>
    public string? NativeExtensionDevelopmentPath { get; init; }
    public ITextFiles? Files { get; init; }
    public ILocalExtensionManager? ExtensionManager { get; init; }
    public Func<ExtensionHostLaunchOptions, ExtensionHostClient>? HostClientFactory { get; init; }
    public ApplicationScope? ApplicationScope { get; init; }
    public IDiagnosticSink? Diagnostics { get; init; }
    public WindowId? WindowId { get; init; }
    public IReadOnlyList<IWindowCloseParticipant>? CloseParticipants { get; init; }
    /// <summary>
    /// Explicit workspace trust state for workspace/folder configuration gating.
    /// Defaults to false and is strictly independent from <c>ExtensionTrustStore</c>.
    /// </summary>
    public bool IsWorkspaceTrusted { get; init; }
    /// <summary>
    /// Enables automatic VS Code-style Workspace Trust startup modal prompting when opening
    /// an untrusted workspace folder. Defaults to <see langword="false"/> for headless tests
    /// and <see langword="true"/> for desktop CLI launches via <see cref="FromArgs"/>.
    /// </summary>
    public bool EnableWorkspaceTrustStartupPrompt { get; init; }
    /// <summary>
    /// Enables full-window first-run setup, including optional configuration import from compatible editors.
    /// Defaults to <see langword="false"/> for headless tests and <see langword="true"/> for desktop CLI
    /// launches via <see cref="FromArgs"/> unless <c>--no-first-run</c>, <c>--no-first-run-import</c>, or
    /// <c>AWACODE_DISABLE_FIRST_RUN_IMPORT=1</c> is set.
    /// </summary>
    public bool EnableFirstRunImportPrompt { get; init; }
    internal string? FirstRunImportConfigRootOverrideForTesting { get; init; }
    /// <summary>
    /// Enables automatic startup &amp; periodic background update checks according to <c>update.mode</c>.
    /// Defaults to <see langword="false"/> for headless tests and <see langword="true"/> for desktop CLI
    /// launches via <see cref="FromArgs"/> unless <c>--disable-updates</c> or <c>AWACODE_DISABLE_UPDATES=1</c> is set.
    /// </summary>
    public bool EnableAutoUpdateChecks { get; init; }
    public AppUpdateService? UpdateService { get; init; }
    public IConfigurationService? ConfigurationService { get; init; }
    public TimeSpan? ConfigurationDebounceDelay { get; init; }
    public bool DisableConfigurationWatching { get; init; }
    /// <summary>
    /// Enables AwA.Code's custom frameless window border, rounded frame chrome,
    /// drag/double-click titlebar, and platform-adaptive window controls.
    /// Defaults to <see langword="true"/>; pass <c>--native-frame</c> or set
    /// <c>AWACODE_NATIVE_FRAME=1</c> to use the OS system frame.
    /// </summary>
    public bool UseCustomWindowChrome { get; init; } = true;
    internal bool? UseMacWindowControlsOverride { get; init; }
    internal bool? ShowResizeGripsOverride { get; init; }
    internal bool OwnsEphemeralProfile { get; init; }

    public static string DefaultApplicationProfileDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AwA.Code",
        "profile");

    public static WorkbenchOptions FromArgs(string[] args)
    {
        string? initialPath = null;
        List<string>? additionalPaths = null;
        int? gotoLine = null;
        int? gotoColumn = null;
        (string LeftPath, string RightPath)? diffFiles = null;
        bool showHelp = false;
        bool showVersion = false;
        bool forceNewWindow = false;
        bool gotoMode = false;
        bool endOfOptions = false;
        string? displayLocale = null;
        bool invalidDisplayLocale = false;
        string? profileDir = Environment.GetEnvironmentVariable("AWACODE_PROFILE_DIR");
        string? extHostDir = Environment.GetEnvironmentVariable("AWACODE_EXTHOST_DIR");
        string? initialView = Environment.GetEnvironmentVariable("AWACODE_INITIAL_VIEW");
        string? nodeExe = Environment.GetEnvironmentVariable("AWACODE_NODE_EXECUTABLE");
        string? nativeExtDev = Environment.GetEnvironmentVariable("AWACODE_NATIVE_EXT_DEV");
        bool disableExtHost = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_EXTHOST"));
        bool isWorkspaceTrusted = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_TRUST_WORKSPACE"));
        bool disableTrustPrompt = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_TRUST_PROMPT"));
        bool disableFirstRunImport = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_FIRST_RUN_IMPORT"));
        bool disableAutoUpdate = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_UPDATES"));
        bool useNativeFrame = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_NATIVE_FRAME"));

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions && arg is "-h" or "--help")
            {
                showHelp = true;
            }
            else if (!endOfOptions && arg is "-v" or "--version")
            {
                showVersion = true;
            }
            else if (!endOfOptions && arg is "-n" or "--new-window")
            {
                forceNewWindow = true;
            }
            else if (!endOfOptions && arg is "-g" or "--goto")
            {
                gotoMode = true;
            }
            else if (!endOfOptions && arg is "-d" or "--diff" && i + 2 < args.Length)
            {
                var left = ResolveCliPath(args[++i]);
                var right = ResolveCliPath(args[++i]);
                diffFiles = (left, right);
                if (initialPath is null)
                    initialPath = Path.GetDirectoryName(right) ?? right;
            }
            else if (!endOfOptions && arg is "-r" or "--reuse-window" or "-w" or "--wait" or "-a" or "--add")
            {
                continue;
            }
            else if (!endOfOptions && (arg == "--locale" || arg.StartsWith("--locale=", StringComparison.Ordinal)))
            {
                string? value = arg != "--locale" ? arg["--locale=".Length..] :
                    i + 1 < args.Length && !args[i + 1].StartsWith('-') ? args[++i] : null;
                if (UiLocaleResolver.TryNormalizeSelection(value, out var locale))
                    displayLocale = locale;
                else
                    invalidDisplayLocale = true;
            }
            else if (!endOfOptions && arg is "--profile" or "--user-data-dir" && i + 1 < args.Length)
            {
                profileDir = args[++i];
            }
            else if (!endOfOptions && arg.StartsWith("--profile=", StringComparison.Ordinal))
            {
                profileDir = arg["--profile=".Length..];
            }
            else if (!endOfOptions && arg.StartsWith("--user-data-dir=", StringComparison.Ordinal))
            {
                profileDir = arg["--user-data-dir=".Length..];
            }
            else if (!endOfOptions && arg == "--ext-host-dir" && i + 1 < args.Length)
            {
                extHostDir = args[++i];
            }
            else if (!endOfOptions && arg.StartsWith("--ext-host-dir=", StringComparison.Ordinal))
            {
                extHostDir = arg["--ext-host-dir=".Length..];
            }
            else if (!endOfOptions && arg == "--view" && i + 1 < args.Length)
            {
                initialView = args[++i];
            }
            else if (!endOfOptions && arg.StartsWith("--view=", StringComparison.Ordinal))
            {
                initialView = arg["--view=".Length..];
            }
            else if (!endOfOptions && arg == "--node" && i + 1 < args.Length)
            {
                nodeExe = args[++i];
            }
            else if (!endOfOptions && arg == "--native-extension-dev" && i + 1 < args.Length)
            {
                nativeExtDev = args[++i];
            }
            else if (!endOfOptions && arg.StartsWith("--native-extension-dev=", StringComparison.Ordinal))
            {
                nativeExtDev = arg["--native-extension-dev=".Length..];
            }
            else if (!endOfOptions && arg == "--no-ext-host")
            {
                disableExtHost = true;
            }
            else if (!endOfOptions && arg == "--trust-workspace")
            {
                isWorkspaceTrusted = true;
            }
            else if (!endOfOptions && arg == "--no-trust-prompt")
            {
                disableTrustPrompt = true;
            }
            else if (!endOfOptions && arg is "--no-first-run" or "--no-first-run-import" or "--skip-import-prompt")
            {
                disableFirstRunImport = true;
            }
            else if (!endOfOptions && arg is "--disable-updates" or "--no-updates")
            {
                disableAutoUpdate = true;
            }
            else if (!endOfOptions && arg == "--software")
            {
                continue;
            }
            else if (!endOfOptions && arg == "--native-frame")
            {
                useNativeFrame = true;
            }
            else if (!endOfOptions && arg == "--custom-frame")
            {
                useNativeFrame = false;
            }
            else if (endOfOptions || !arg.StartsWith('-'))
            {
                string candidatePath = arg;
                int? parsedLine = null;
                int? parsedCol = null;
                if (gotoMode)
                {
                    (candidatePath, parsedLine, parsedCol) = ParseGotoLocation(arg);
                }

                var resolved = ResolveCliPath(candidatePath);
                if (initialPath is null)
                {
                    initialPath = resolved;
                    gotoLine = parsedLine;
                    gotoColumn = parsedCol;
                }
                else
                {
                    additionalPaths ??= [];
                    additionalPaths.Add(resolved);
                }
            }
        }

        bool launchedFromNonWorkspaceDirectory =
            initialPath is null &&
            diffFiles is null &&
            !forceNewWindow &&
            IsNonWorkspaceLaunchDirectory(Directory.GetCurrentDirectory());
        bool startEmptyWindow =
            initialPath is null &&
            diffFiles is null &&
            (forceNewWindow || launchedFromNonWorkspaceDirectory);

        return new WorkbenchOptions
        {
            InitialPath = initialPath,
            AdditionalPaths = additionalPaths is null ? Array.Empty<string>() : additionalPaths.ToArray(),
            RawCliArgs = args.Length == 0 ? Array.Empty<string>() : (string[])args.Clone(),
            InitialGotoLine = gotoLine,
            InitialGotoColumn = gotoColumn,
            InitialDiffFiles = diffFiles,
            ShowHelp = showHelp,
            ShowVersion = showVersion,
            StartEmptyWindow = startEmptyWindow,
            RestorePreviousWorkspaceOnStartup = launchedFromNonWorkspaceDirectory,
            ProfileDirectory = string.IsNullOrWhiteSpace(profileDir)
                ? DefaultApplicationProfileDirectory
                : Path.GetFullPath(profileDir),
            ExtensionHostDirectory = string.IsNullOrWhiteSpace(extHostDir) ? null : Path.GetFullPath(extHostDir),
            DisableExtensionHost = disableExtHost,
            DisplayLocaleOverride = displayLocale,
            InvalidDisplayLocaleArgument = invalidDisplayLocale,
            InitialSidebarView = string.IsNullOrWhiteSpace(initialView) ? null : initialView.Trim(),
            NodeExecutable = string.IsNullOrWhiteSpace(nodeExe) ? null : nodeExe.Trim(),
            NativeExtensionDevelopmentPath = string.IsNullOrWhiteSpace(nativeExtDev) ? null : Path.GetFullPath(nativeExtDev.Trim()),
            IsWorkspaceTrusted = isWorkspaceTrusted,
            EnableWorkspaceTrustStartupPrompt = !disableTrustPrompt,
            EnableFirstRunImportPrompt = !disableFirstRunImport,
            EnableAutoUpdateChecks = !disableAutoUpdate,
            UseCustomWindowChrome = !useNativeFrame,
        };
    }

    public static string FormatVersionText()
    {
        var info = AppVersionInfo.Current;
        return $"{AppVersionInfo.ProductName} {info.VersionString}\n{info.Commit}\n{info.RuntimeIdentifier}";
    }

    public static string FormatHelpText()
    {
        var info = AppVersionInfo.Current;
        return $$"""
            {{AppVersionInfo.ProductName}} {{info.VersionString}}

            Usage: {{CliCommandName}} [options] [paths...]

            Options:
              -d, --diff <file1> <file2>     Compare two files with each other.
              -g, --goto <file[:line[:col]]> Open a file at the specified line and column.
              -n, --new-window               Open an empty new window.
              -w, --wait                     Wait for the window to close before returning.
              -v, --version                  Print version information.
              -h, --help                     Print usage.
              --user-data-dir <dir>          Specify the profile directory.
              --locale <auto|language-tag>   Override the display language for this launch.
              --no-first-run                 Skip first-run setup (also accepts --no-first-run-import).
              --export-language-pack-source  Print the English source catalog for community language packs.
              --view <id>                    Initial view (files, search, changes, debug, testing, extensions, settings-modal).
              --trust-workspace              Mark the opened workspace as trusted.
              --no-ext-host                  Disable the external extension host.
              --native-extension-dev <dir>   Run an installed native (C#) extension from its source directory.
              --native-frame                 Use the OS native window frame.
              --software                     Use the CPU software renderer.

            Examples:
              {{CliCommandName}} .
              {{CliCommandName}} src/Program.cs
              {{CliCommandName}} -g src/Program.cs:42:10
              {{CliCommandName}} --diff old.txt new.txt
            """;
    }

    internal static (string Path, int? Line, int? Column) ParseGotoLocation(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return (spec, null, null);

        int lastColon = spec.LastIndexOf(':');
        if (lastColon <= 0 || IsWindowsDriveColon(spec, lastColon))
            return (spec, null, null);

        if (!int.TryParse(spec.AsSpan(lastColon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int lastNum) || lastNum <= 0)
            return (spec, null, null);

        string prefix = spec[..lastColon];
        int prevColon = prefix.LastIndexOf(':');
        if (prevColon > 0 && !IsWindowsDriveColon(prefix, prevColon) &&
            int.TryParse(prefix.AsSpan(prevColon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int prevNum) && prevNum > 0)
        {
            return (prefix[..prevColon], prevNum, lastNum);
        }

        return (prefix, lastNum, null);
    }

    private static bool IsWindowsDriveColon(string value, int colonIndex) =>
        colonIndex == 1 && char.IsAsciiLetter(value[0]);

    internal static bool IsSingleInstanceDisabledByEnvironment() =>
        IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_SINGLE_INSTANCE"));

    internal static string BuildSingleInstanceAppId(string? profileDirectory)
    {
        var effective = string.IsNullOrWhiteSpace(profileDirectory)
            ? DefaultApplicationProfileDirectory
            : profileDirectory;
        try
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(effective.Trim()));
            var defaultNormalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DefaultApplicationProfileDirectory));
            if (Documents.PathComparer.Equals(normalized, defaultNormalized))
                return "com.awa.code";

            var keySource = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? normalized.ToUpperInvariant()
                : normalized;
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(keySource), hash);
            return $"com.awa.code.{Convert.ToHexStringLower(hash[..8])}";
        }
        catch
        {
            return "com.awa.code";
        }
    }

    /// <summary>
    /// Resolves any relative positional, <c>--goto</c>, or <c>--diff</c> paths against
    /// <paramref name="workingDirectory"/> before forwarding CLI arguments to an already-running primary instance.
    /// </summary>
    internal static string[] PrepareArgumentsForSingleInstanceForwarding(string[] args, string workingDirectory)
    {
        if (args is null || args.Length == 0)
            return Array.Empty<string>();

        List<string> result = [with(capacity: args.Length)];
        bool gotoMode = false;
        bool endOfOptions = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                result.Add(arg);
                continue;
            }

            if (!endOfOptions && arg is "-g" or "--goto")
            {
                gotoMode = true;
                result.Add(arg);
                continue;
            }

            if (!endOfOptions && arg is "-d" or "--diff" && i + 2 < args.Length)
            {
                result.Add(arg);
                result.Add(ResolveCliPathAgainst(args[++i], workingDirectory));
                result.Add(ResolveCliPathAgainst(args[++i], workingDirectory));
                continue;
            }

            if (!endOfOptions && IsTwoTokenOption(arg) && i + 1 < args.Length)
            {
                result.Add(arg);
                result.Add(args[++i]);
                continue;
            }

            if (!endOfOptions && arg == "--locale" && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
            {
                result.Add(arg);
                result.Add(args[++i]);
                continue;
            }

            if (!endOfOptions && arg.StartsWith('-'))
            {
                result.Add(arg);
                continue;
            }

            if (gotoMode)
            {
                var (pathPart, line, col) = ParseGotoLocation(arg);
                var resolved = ResolveCliPathAgainst(pathPart, workingDirectory);
                if (line.HasValue && col.HasValue)
                    result.Add(string.Create(CultureInfo.InvariantCulture, $"{resolved}:{line.Value}:{col.Value}"));
                else if (line.HasValue)
                    result.Add(string.Create(CultureInfo.InvariantCulture, $"{resolved}:{line.Value}"));
                else
                    result.Add(resolved);
            }
            else
            {
                result.Add(ResolveCliPathAgainst(arg, workingDirectory));
            }
        }

        return result.ToArray();
    }

    internal readonly record struct SecondaryLaunchRequest(
        IReadOnlyList<string> Paths,
        bool ForceNewWindow,
        int? GotoLine,
        int? GotoColumn,
        (string LeftPath, string RightPath)? DiffFiles)
    {
        public bool HasExplicitTargets => Paths.Count > 0 || DiffFiles is not null;
    }

    /// <summary>
    /// Parses CLI arguments forwarded from a secondary process without falling back to the primary
    /// process's working directory.
    /// </summary>
    internal static SecondaryLaunchRequest ParseSecondaryLaunchArguments(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0)
            return new SecondaryLaunchRequest(Array.Empty<string>(), ForceNewWindow: false, GotoLine: null, GotoColumn: null, DiffFiles: null);

        List<string>? paths = null;
        bool forceNewWindow = false;
        bool gotoMode = false;
        bool endOfOptions = false;
        int? gotoLine = null;
        int? gotoColumn = null;
        (string LeftPath, string RightPath)? diffFiles = null;

        for (int i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
                continue;

            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions && arg is "-n" or "--new-window")
            {
                forceNewWindow = true;
                continue;
            }

            if (!endOfOptions && arg is "-g" or "--goto")
            {
                gotoMode = true;
                continue;
            }

            if (!endOfOptions && arg is "-d" or "--diff" && i + 2 < args.Count)
            {
                var left = ResolveCliPath(args[++i]);
                var right = ResolveCliPath(args[++i]);
                diffFiles = (left, right);
                continue;
            }

            if (!endOfOptions && IsTwoTokenOption(arg) && i + 1 < args.Count)
            {
                i++;
                continue;
            }

            if (!endOfOptions && arg == "--locale" && i + 1 < args.Count && !args[i + 1].StartsWith('-'))
            {
                i++;
                continue;
            }

            if (!endOfOptions && arg.StartsWith('-'))
                continue;

            string candidatePath = arg;
            int? parsedLine = null;
            int? parsedCol = null;
            if (gotoMode)
                (candidatePath, parsedLine, parsedCol) = ParseGotoLocation(arg);

            var resolved = ResolveCliPath(candidatePath);
            paths ??= [];
            if (paths.Count == 0)
            {
                gotoLine = parsedLine;
                gotoColumn = parsedCol;
            }
            paths.Add(resolved);
        }

        return new SecondaryLaunchRequest(
            paths is null ? Array.Empty<string>() : paths.ToArray(),
            forceNewWindow,
            gotoLine,
            gotoColumn,
            diffFiles);
    }

    private static bool IsTwoTokenOption(string arg) =>
        arg is "--profile" or "--user-data-dir" or "--ext-host-dir" or "--view" or "--node" or "--native-extension-dev";

    private static string ResolveCliPathAgainst(string rawPath, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return rawPath;
        try
        {
            return string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(rawPath, workingDirectory);
        }
        catch
        {
            return rawPath;
        }
    }

    private static string ResolveCliPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return rawPath;
        try
        {
            return Path.GetFullPath(rawPath);
        }
        catch
        {
            return rawPath;
        }
    }

    internal static WorkbenchOptions ForBareWorkbench(string? path, ITextFiles? files)
    {
        var envProfile = Environment.GetEnvironmentVariable("AWACODE_PROFILE_DIR");
        var envExtHost = Environment.GetEnvironmentVariable("AWACODE_EXTHOST_DIR");
        var envView = Environment.GetEnvironmentVariable("AWACODE_INITIAL_VIEW");
        var envNode = Environment.GetEnvironmentVariable("AWACODE_NODE_EXECUTABLE");
        bool disableExtHost = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_EXTHOST"));
        bool isWorkspaceTrusted = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_TRUST_WORKSPACE"));

        bool ownsEphemeral = string.IsNullOrWhiteSpace(envProfile);
        string profileDir = ownsEphemeral
            ? Path.Combine(Path.GetTempPath(), $"awacode-ephemeral-profile-{Guid.NewGuid():N}")
            : Path.GetFullPath(envProfile!);

        return new WorkbenchOptions
        {
            InitialPath = path,
            ProfileDirectory = profileDir,
            ExtensionHostDirectory = string.IsNullOrWhiteSpace(envExtHost) ? null : Path.GetFullPath(envExtHost),
            DisableExtensionHost = disableExtHost,
            InitialSidebarView = string.IsNullOrWhiteSpace(envView) ? null : envView.Trim(),
            NodeExecutable = string.IsNullOrWhiteSpace(envNode) ? null : envNode.Trim(),
            Files = files,
            IsWorkspaceTrusted = isWorkspaceTrusted,
            OwnsEphemeralProfile = ownsEphemeral,
        };
    }

    private static bool IsTruthy(string? value) =>
        string.Equals(value, "1", StringComparison.Ordinal) ||
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNonWorkspaceLaunchDirectory(string? directory) =>
        IsNonWorkspaceLaunchDirectory(directory, AppContext.BaseDirectory);

    internal static bool IsNonWorkspaceLaunchDirectory(string? directory, string? applicationBaseDirectory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return true;

        string full;
        try
        {
            full = Path.GetFullPath(directory);
        }
        catch
        {
            return true;
        }

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrWhiteSpace(root) &&
            string.Equals(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (OperatingSystem.IsMacOS() &&
            (full.Contains(".app/Contents/", StringComparison.OrdinalIgnoreCase) ||
             full.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (OperatingSystem.IsWindows())
        {
            var sysDir = Environment.SystemDirectory;
            if (!string.IsNullOrWhiteSpace(sysDir) &&
                string.Equals(full.TrimEnd('\\'), sysDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Start-menu / desktop shortcuts created by installers default the working directory to the
        // install folder (e.g. %LOCALAPPDATA%\Programs\AwA Code); never treat the app's own install
        // directory (or anything inside it) as a user workspace.
        if (IsSameOrDescendantDirectory(full, applicationBaseDirectory))
            return true;

        return false;
    }

    private static bool IsSameOrDescendantDirectory(string fullPath, string? ancestor)
    {
        if (string.IsNullOrWhiteSpace(ancestor))
            return false;

        string normalizedAncestor;
        try
        {
            normalizedAncestor = Path.GetFullPath(ancestor);
        }
        catch
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var trimmedPath = Path.TrimEndingDirectorySeparator(fullPath);
        var trimmedAncestor = Path.TrimEndingDirectorySeparator(normalizedAncestor);
        if (trimmedAncestor.Length == 0)
            return false;
        if (string.Equals(trimmedPath, trimmedAncestor, comparison))
            return true;

        return trimmedPath.Length > trimmedAncestor.Length &&
            trimmedPath.StartsWith(trimmedAncestor, comparison) &&
            (trimmedPath[trimmedAncestor.Length] == Path.DirectorySeparatorChar ||
             trimmedPath[trimmedAncestor.Length] == Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Applies <c>window.restoreWindows</c> for an implicit startup (no path arguments, no <c>-n</c>, launched
    /// from a non-workspace directory such as the install folder): reopens the most recently opened folder or
    /// <c>.code-workspace</c> recorded in <see cref="RecentWorkspacesStore"/> unless the setting is <c>none</c>.
    /// </summary>
    public WorkbenchOptions ResolveStartupWorkspaceRestore()
    {
        if (!RestorePreviousWorkspaceOnStartup || InitialPath is not null || InitialDiffFiles is not null)
            return this;

        var profileDir = string.IsNullOrWhiteSpace(ProfileDirectory)
            ? DefaultApplicationProfileDirectory
            : ProfileDirectory;
        var restored = TryResolveRestorableWorkspace(profileDir);
        return restored is null
            ? this
            : this with { InitialPath = restored, StartEmptyWindow = false };
    }

    internal static string? TryResolveRestorableWorkspace(string profileDirectory)
    {
        try
        {
            if (string.Equals(ReadRestoreWindowsSetting(profileDirectory), "none", StringComparison.OrdinalIgnoreCase))
                return null;

            using var store = new RecentWorkspacesStore(profileDirectory);
            RecentWorkspaceEntry? best = null;
            foreach (var entry in store.GetEntries(existingOnly: true))
            {
                if (entry.Kind is not (RecentEntryKind.Folder or RecentEntryKind.WorkspaceFile))
                    continue;
                if (IsNonWorkspaceLaunchDirectory(entry.Kind == RecentEntryKind.Folder ? entry.Path : Path.GetDirectoryName(entry.Path)))
                    continue;
                if (best is null || entry.LastOpenedUtc > best.LastOpenedUtc)
                    best = entry;
            }

            return best?.Path;
        }
        catch
        {
            // Restoring the previous workspace is best-effort; fall back to an empty window.
            return null;
        }
    }

    private static string? ReadRestoreWindowsSetting(string profileDirectory)
    {
        var settingsPath = Path.Combine(profileDirectory, "settings.json");
        if (!File.Exists(settingsPath))
            return null;

        var result = JsoncParser.ParseBytes(File.ReadAllBytes(settingsPath));
        if (!result.Succeeded ||
            result.RootElement is not { ValueKind: System.Text.Json.JsonValueKind.Object } root ||
            !root.TryGetProperty("window.restoreWindows", out var value) ||
            value.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }
}
