using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Updates;

namespace AwA.Code.Desktop;

public sealed record WorkbenchOptions
{
    public string? InitialPath { get; init; }
    /// <summary>
    /// When <see langword="true"/>, opens a clean empty window without auto-loading <see cref="Environment.CurrentDirectory"/>
    /// (used by <c>File &gt; New Window</c> / <c>Ctrl+Shift+N</c> when no target path is specified).
    /// </summary>
    public bool StartEmptyWindow { get; init; }
    public string? ProfileDirectory { get; init; }
    public string? ExtensionHostDirectory { get; init; }
    public bool DisableExtensionHost { get; init; }
    public string? InitialSidebarView { get; init; }
    public string? NodeExecutable { get; init; }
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
    /// Enables automatic first-run onboarding modal offering one-click configuration import from
    /// detected VS Code, Cursor, Windsurf, Trae, Antigravity, Kiro, or other compatible editors.
    /// Defaults to <see langword="false"/> for headless tests and <see langword="true"/> for desktop CLI
    /// launches via <see cref="FromArgs"/> unless <c>--no-first-run-import</c> or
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
        string? profileDir = Environment.GetEnvironmentVariable("AWACODE_PROFILE_DIR");
        string? extHostDir = Environment.GetEnvironmentVariable("AWACODE_EXTHOST_DIR");
        string? initialView = Environment.GetEnvironmentVariable("AWACODE_INITIAL_VIEW");
        string? nodeExe = Environment.GetEnvironmentVariable("AWACODE_NODE_EXECUTABLE");
        bool disableExtHost = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_EXTHOST"));
        bool isWorkspaceTrusted = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_TRUST_WORKSPACE"));
        bool disableTrustPrompt = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_TRUST_PROMPT"));
        bool disableFirstRunImport = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_FIRST_RUN_IMPORT"));
        bool disableAutoUpdate = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_DISABLE_UPDATES"));
        bool useNativeFrame = IsTruthy(Environment.GetEnvironmentVariable("AWACODE_NATIVE_FRAME"));

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--profile" or "--user-data-dir" && i + 1 < args.Length)
            {
                profileDir = args[++i];
            }
            else if (arg.StartsWith("--profile=", StringComparison.Ordinal))
            {
                profileDir = arg["--profile=".Length..];
            }
            else if (arg.StartsWith("--user-data-dir=", StringComparison.Ordinal))
            {
                profileDir = arg["--user-data-dir=".Length..];
            }
            else if (arg == "--ext-host-dir" && i + 1 < args.Length)
            {
                extHostDir = args[++i];
            }
            else if (arg.StartsWith("--ext-host-dir=", StringComparison.Ordinal))
            {
                extHostDir = arg["--ext-host-dir=".Length..];
            }
            else if (arg == "--view" && i + 1 < args.Length)
            {
                initialView = args[++i];
            }
            else if (arg.StartsWith("--view=", StringComparison.Ordinal))
            {
                initialView = arg["--view=".Length..];
            }
            else if (arg == "--node" && i + 1 < args.Length)
            {
                nodeExe = args[++i];
            }
            else if (arg == "--no-ext-host")
            {
                disableExtHost = true;
            }
            else if (arg == "--trust-workspace")
            {
                isWorkspaceTrusted = true;
            }
            else if (arg == "--no-trust-prompt")
            {
                disableTrustPrompt = true;
            }
            else if (arg is "--no-first-run-import" or "--skip-import-prompt")
            {
                disableFirstRunImport = true;
            }
            else if (arg is "--disable-updates" or "--no-updates")
            {
                disableAutoUpdate = true;
            }
            else if (arg == "--software")
            {
                continue;
            }
            else if (arg == "--native-frame")
            {
                useNativeFrame = true;
            }
            else if (arg == "--custom-frame")
            {
                useNativeFrame = false;
            }
            else if (!arg.StartsWith('-') && initialPath is null)
            {
                initialPath = arg;
            }
        }

        return new WorkbenchOptions
        {
            InitialPath = initialPath,
            ProfileDirectory = string.IsNullOrWhiteSpace(profileDir)
                ? DefaultApplicationProfileDirectory
                : Path.GetFullPath(profileDir),
            ExtensionHostDirectory = string.IsNullOrWhiteSpace(extHostDir) ? null : Path.GetFullPath(extHostDir),
            DisableExtensionHost = disableExtHost,
            InitialSidebarView = string.IsNullOrWhiteSpace(initialView) ? null : initialView.Trim(),
            NodeExecutable = string.IsNullOrWhiteSpace(nodeExe) ? null : nodeExe.Trim(),
            IsWorkspaceTrusted = isWorkspaceTrusted,
            EnableWorkspaceTrustStartupPrompt = !disableTrustPrompt,
            EnableFirstRunImportPrompt = !disableFirstRunImport,
            EnableAutoUpdateChecks = !disableAutoUpdate,
            UseCustomWindowChrome = !useNativeFrame,
        };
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
}
