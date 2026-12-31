using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core;

public static class TextDeltaCalculator
{
    public static TextDocumentContentChange ComputeSingleEdit(string previous, string current)
    {
        int minLength = Math.Min(previous.Length, current.Length);
        int prefix = 0;
        while (prefix < minLength && previous[prefix] == current[prefix]) prefix++;

        // Avoid splitting a UTF-16 surrogate pair across the edit boundary.
        if (prefix > 0 && char.IsHighSurrogate(previous[prefix - 1])) prefix--;

        int prevEnd = previous.Length;
        int currEnd = current.Length;
        while (prevEnd > prefix && currEnd > prefix && previous[prevEnd - 1] == current[currEnd - 1])
        {
            prevEnd--;
            currEnd--;
        }

        if (prevEnd < previous.Length && char.IsLowSurrogate(previous[prevEnd]) && prevEnd > prefix)
        {
            prevEnd++;
            currEnd++;
        }

        var (startLine, startCol) = OffsetToLineColumn(previous, prefix);
        var (endLine, endCol) = OffsetToLineColumn(previous, prevEnd);
        return new TextDocumentContentChange(
            new TextRange(startLine, startCol, endLine, endCol),
            prefix,
            prevEnd - prefix,
            current[prefix..currEnd]);
    }

    public static (int LineNumber, int Column) OffsetToLineColumn(string text, int offset)
    {
        if (offset < 0 || offset > text.Length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        int line = 1;
        int col = 1;
        for (int i = 0; i < offset; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                col = 1;
            }
            else
            {
                col++;
            }
        }
        return (line, col);
    }
}

internal sealed class CircularCharRing
{
    private readonly int capacity;
    private char[]? buffer;
    private int head;
    private int count;
    private long totalWritten;

    public CircularCharRing(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
    }

    public int Capacity => capacity;
    public int Length => count;
    public long TotalCharsWritten => totalWritten;

    public void Append(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty)
            return;

        totalWritten += chars.Length;
        buffer ??= new char[capacity];

        if (chars.Length >= capacity)
        {
            chars[^capacity..].CopyTo(buffer);
            head = 0;
            count = capacity;
            return;
        }

        int writePos = (head + count) % capacity;
        int first = Math.Min(chars.Length, capacity - writePos);
        chars[..first].CopyTo(buffer.AsSpan(writePos, first));
        if (first < chars.Length)
            chars[first..].CopyTo(buffer.AsSpan(0, chars.Length - first));

        int overflow = count + chars.Length - capacity;
        if (overflow > 0)
        {
            head = (head + overflow) % capacity;
            count = capacity;
        }
        else
        {
            count += chars.Length;
        }
    }

    public void Clear()
    {
        head = 0;
        count = 0;
    }

    public override string ToString()
    {
        if (count == 0 || buffer is null)
            return string.Empty;

        return string.Create(count, (Buffer: buffer, Head: head, Count: count, Capacity: capacity), static (dst, state) =>
        {
            int first = Math.Min(state.Count, state.Capacity - state.Head);
            state.Buffer.AsSpan(state.Head, first).CopyTo(dst);
            if (first < state.Count)
                state.Buffer.AsSpan(0, state.Count - first).CopyTo(dst[first..]);
        });
    }
}

public sealed class ExtensionHostClient : IExtensionHostDocumentBridge, IAsyncDisposable
{
    internal const int MaxStderrBufferChars = 64 * 1024;
    private const int DefaultWriteBufferCapacity = 4096;
    private const int MaxRetainedWriteBufferCapacity = 64 * 1024;

    private readonly record struct PendingCall(TaskCompletionSource<JsonElement> Completion, bool NeedsResult);

    private static long s_nextGeneration;

    private readonly ExtensionHostLaunchOptions options;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private ArrayBufferWriter<byte> writeBuffer = new(DefaultWriteBufferCapacity);
    private readonly ConcurrentDictionary<int, PendingCall> pending = new();
    private readonly ConcurrentDictionary<int, ActiveQuickPick> activeQuickPicks = new();
    private readonly ConcurrentDictionary<int, ActiveInputBox> activeInputBoxes = new();
    private readonly ConcurrentDictionary<int, ActiveQuickInput> activeQuickInputs = new();
    private readonly Lock timeoutLock = new();
    private readonly Dictionary<int, PausableRequestTimeout> pausableTimeouts = new();
    private int interactiveUiDepth;
    private readonly Channel<Action> eventChannel = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource sessionCts = new();
    private readonly Lock stateLock = new();
    private readonly HashSet<string> registeredCommands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Uri Uri, int VersionId)> mirroredDocuments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExtensionTextEditorState> publishedEditors = new(StringComparer.Ordinal);
    private readonly CircularCharRing stderrBuffer = new(MaxStderrBufferChars);
    private readonly Lock stderrLock = new();

    private Process? process;
    private Task? readerTask;
    private Task? stderrTask;
    private Task? eventPumpTask;
    private string? activeEditorId;
    private int nextRequestId;
    private int disconnectSignaled;
    private int staleGenerationMessagesIgnored;
    private bool shutdownCompleted;
    private bool disposed;

    public ExtensionHostClient(ExtensionHostLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Native is { } native)
        {
            if (string.IsNullOrWhiteSpace(native.ExecutablePath))
                throw new ArgumentException("Native.ExecutablePath is required.", nameof(options));
        }
        else if (string.IsNullOrWhiteSpace(options.BridgeScriptPath))
        {
            throw new ArgumentException("BridgeScriptPath is required.", nameof(options));
        }
        if (options.Generation is <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Generation must be positive when specified.");
        if (options.MinimumProtocolVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MinimumProtocolVersion must be >= 1.");

        this.options = options;
        Generation = options.Generation ?? Interlocked.Increment(ref s_nextGeneration);
    }

    public long Generation { get; }
    public ExtensionHostInfo? Info { get; private set; }
    public ExtensionHostKind HostKind => options.HostKind;
    /// <summary>Hosted extension id for native hosts; <see langword="null"/> for the shared Node host.</summary>
    public string? NativeExtensionId => options.Native?.ExtensionId;
    public string? ResolvedNodeExecutable { get; private set; }
    public string LastStderr => GetStderr();
    public int? BridgePid => process?.HasExited == false ? process.Id : Info?.BridgePid;

    public bool IsConnected =>
        !disposed
        && process is not null
        && Info is not null
        && Volatile.Read(ref disconnectSignaled) == 0
        && !process.HasExited;

    public int IgnoredStaleGenerationMessageCount => Volatile.Read(ref staleGenerationMessagesIgnored);

    public IReadOnlyCollection<string> RegisteredCommands
    {
        get
        {
            lock (stateLock)
                return [.. registeredCommands];
        }
    }

    public string? ActiveEditorId
    {
        get
        {
            lock (stateLock)
                return activeEditorId;
        }
    }

    public IReadOnlyDictionary<Uri, int> MirroredDocumentVersions
    {
        get
        {
            lock (stateLock)
                return mirroredDocuments.Values.ToDictionary(v => v.Uri, v => v.VersionId);
        }
    }

    public IReadOnlyDictionary<string, ExtensionTextEditorState> PublishedEditors
    {
        get
        {
            lock (stateLock)
                return new Dictionary<string, ExtensionTextEditorState>(publishedEditors, StringComparer.Ordinal);
        }
    }

    public event Action<ExtensionCommandRegistrationEvent>? CommandRegistered;
    public event Action<ExtensionCommandRegistrationEvent>? CommandUnregistered;
    public event Action<ExtensionHostDisconnectedEvent>? Disconnected;
    public event Action<string>? StderrReceived;
    public event Action<ExtensionStatusBarEntry>? StatusBarEntryChanged;
    public event Action<string>? StatusBarEntryDisposed;
    public event Action<JsonElement>? WebviewChanged;
    private int chatStageBNotificationQueued;
    public event Action? ChatStageBChanged;
    public event Action<ExtensionTreeViewRegistration>? TreeViewRegistered;
    public event Action<string>? TreeViewDisposed;
    public event Action<ExtensionTreeViewRefreshEvent>? TreeViewRefreshRequested;
    public event Action<ExtensionTreeViewRegistration>? TreeViewMetadataChanged;
    public event Action<ExtensionOutputChannelUpdate>? OutputChannelUpdated;
    public event Action<ExtensionProgressUpdate>? ProgressUpdated;
    public event Action<ExtensionDiagnosticsBatch>? DiagnosticsChanged;
    public event Action<string>? DiagnosticsCleared;
    public event Action<ExtensionLanguageFeatureRegistration>? LanguageFeatureRegistered;
    public event Action<int>? LanguageFeatureUnregistered;
    public event Action<string, int>? LanguageFeatureEventEmitted;
    public event Action<ExtensionDecorationTypeOptions>? DecorationTypeRegistered;
    public event Action<string>? DecorationTypeRemoved;
    public event Action<ExtensionEditorDecorationsEvent>? EditorDecorationsChanged;
    public event Action<ExtensionTerminalCreatedEvent>? TerminalCreated;
    public event Action<ExtensionTerminalSendTextEvent>? TerminalSendText;
    public event Action<ExtensionTerminalShowEvent>? TerminalShow;
    public event Action<ExtensionTerminalHideEvent>? TerminalHide;
    public event Action<ExtensionTerminalDisposedEvent>? TerminalDisposed;
    public event Action<ExtensionTerminalRenamedEvent>? TerminalRenamed;
    public event Action<ExtensionTestControllerRegistration>? TestControllerRegistered;
    public event Action<string>? TestControllerUnregistered;
    public event Action<ExtensionTestItemsChangedEvent>? TestItemsChanged;
    public event Action<ExtensionTestRunProfile>? TestProfilePublished;
    public event Action<string, int>? TestProfileRemoved;
    public event Action<ExtensionTestRunStartedEvent>? TestRunStarted;
    public event Action<ExtensionTestStateUpdatedEvent>? TestStateUpdated;
    public event Action<ExtensionTestRunOutputEvent>? TestRunOutput;
    public event Action<ExtensionTestRunFinishedEvent>? TestRunFinished;
    public event Action<ExtensionDebugTypesRegisteredEvent>? DebugTypesRegistered;
    public event Action<ExtensionDebugStartRequestedEvent>? DebugStartRequested;
    public event Action<ExtensionDebugStopRequestedEvent>? DebugStopRequested;
    public event Action<ExtensionDebugConsoleAppendEvent>? DebugConsoleAppended;

    /// <summary>
    /// Optional interactive message request handler for vscode.window.showInformationMessage / showWarningMessage / showErrorMessage.
    /// Returns the clicked action handle or null if dismissed.
    /// </summary>
    public Func<ExtensionMessageRequest, CancellationToken, Task<int?>>? MessageRequestHandler { get; set; }

    public bool TryGetMirroredDocumentVersion(Uri uri, out int versionId)
    {
        ArgumentNullException.ThrowIfNull(uri);
        lock (stateLock)
        {
            if (mirroredDocuments.TryGetValue(uri.AbsoluteUri, out var entry))
            {
                versionId = entry.VersionId;
                return true;
            }
            versionId = 0;
            return false;
        }
    }

    public bool TryGetPublishedEditor(string editorId, out ExtensionTextEditorState editor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        lock (stateLock)
            return publishedEditors.TryGetValue(editorId, out editor!);
    }

    public async Task<ExtensionHostInfo> StartAsync(CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (process is not null)
            throw new InvalidOperationException("ExtensionHostClient has already been started.");

        var requiredCapabilities = ResolveRequiredCapabilities();
        var startInfo = options.Native is { } native
            ? CreateNativeStartInfo(native)
            : CreateNodeBridgeStartInfo();

        process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start extension host process: {startInfo.FileName}");

        eventPumpTask = Task.Run(PumpEventsAsync);
        readerTask = Task.Run(() => ReadMessagesAsync(process.StandardOutput));
        stderrTask = Task.Run(() => ReadStderrAsync(process.StandardError));

        try
        {
            var requiredCapabilitiesArr = requiredCapabilities.ToArray();
            var extensionPaths = options.ExtensionPaths.Select(Path.GetFullPath).ToArray();
            var developmentExtensionPaths = options.DevelopmentExtensionPaths.Select(Path.GetFullPath).ToArray();
            var workspaceFolder = options.WorkspaceFolder is null ? null : Path.GetFullPath(options.WorkspaceFolder);
            var uiLocale = UiLocaleResolver.TryNormalizeTag(options.UiLocale, out string normalizedLocale)
                ? normalizedLocale : UiLocaleResolver.English;
            var manifestLocalizations = new List<(string Directory, ExtensionManifestLocalization Text)>();
            foreach (var directory in extensionPaths.Concat(developmentExtensionPaths))
            {
                cancellation.ThrowIfCancellationRequested();
                var text = options.ManifestLocalizations?.GetValueOrDefault(directory) ??
                    ExtensionManifestLocalization.Read(directory, uiLocale);
                if (text.HasTranslations)
                    manifestLocalizations.Add((directory, text));
            }
            var dataDir = options.DataDirectory is null ? null : Path.GetFullPath(options.DataDirectory);
            var extHostScript = options.ExtHostScriptPath is null ? null : Path.GetFullPath(options.ExtHostScriptPath);
            int startupTimeoutMs = (int)options.StartupTimeout.TotalMilliseconds;
            int callbackTimeoutMs = (int)Math.Max(options.RequestTimeout.TotalMilliseconds, 15000);

            var result = await CallRawAsync(
                "initialize",
                writer =>
                {
                    writer.WriteNumber("clientProtocolVersion", ExtensionHostConstants.ProtocolVersion);
                    writer.WriteNumber("minProtocolVersion", options.MinimumProtocolVersion);
                    writer.WriteNumber("generation", Generation);
                    WriteStringArrayProperty(writer, "requiredCapabilities", requiredCapabilitiesArr);
                    WriteStringArrayProperty(writer, "extensionPaths", extensionPaths);
                    WriteStringArrayProperty(writer, "developmentExtensionPaths", developmentExtensionPaths);
                    writer.WriteString("uiLocale", uiLocale.ToLowerInvariant());
                    if (options.ChatStageBProbe) writer.WriteBoolean("chatStageBProbe", true);
                    if (manifestLocalizations.Count > 0)
                    {
                        writer.WriteStartObject("manifestLocalizations");
                        foreach (var (directory, text) in manifestLocalizations)
                        {
                            writer.WritePropertyName(directory);
                            text.WritePatches(writer);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteBoolean("isWorkspaceTrusted", options.IsWorkspaceTrusted);
                    WriteNullableString(writer, "workspaceFolder", workspaceFolder);
                    if (options.WorkspaceFolders is { Count: > 0 } folders)
                    {
                        writer.WritePropertyName("workspaceFolders");
                        writer.WriteStartArray();
                        for (int i = 0; i < folders.Count; i++)
                        {
                            var f = folders[i];
                            writer.WriteStartObject();
                            writer.WriteString("uri", f.Uri.AbsoluteUri);
                            WriteNullableString(writer, "name", f.Name);
                            writer.WriteNumber("index", f.Index);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                    }
                    else
                    {
                        writer.WriteNull("workspaceFolders");
                    }

                    if (options.InitialConfiguration is { } initialConfig)
                    {
                        writer.WritePropertyName("initialConfiguration");
                        WriteConfigurationSnapshot(writer, initialConfig);
                    }
                    else
                    {
                        writer.WriteNull("initialConfiguration");
                    }

                    if (options.InitialGitState is { } initialGitState)
                    {
                        writer.WritePropertyName("initialGitState");
                        WriteGitStateSnapshot(writer, initialGitState);
                    }

                    WriteNullableString(writer, "dataDir", dataDir);
                    WriteNullableString(writer, "extHostScript", extHostScript);
                    writer.WriteNumber("startupTimeoutMs", startupTimeoutMs);
                    writer.WriteNumber("callbackTimeoutMs", callbackTimeoutMs);
                },
                options.StartupTimeout,
                cancellation).ConfigureAwait(false);
            int protocolVersion = result.GetProperty("protocolVersion").GetInt32();
            long negotiatedGeneration = result.TryGetProperty("generation", out var genProp) && genProp.ValueKind == JsonValueKind.Number
                ? genProp.GetInt64()
                : Generation;
            var capabilities = ReadStringArray(result, "capabilities");

            if (protocolVersion < options.MinimumProtocolVersion)
            {
                throw new ExtensionHostBridgeException(
                    "PROTOCOL_CAPABILITY_MISMATCH",
                    $"Extension host bridge negotiated protocol v{protocolVersion}, which is below required minimum v{options.MinimumProtocolVersion}.");
            }

            if (requiredCapabilities.Count > 0)
            {
                var missing = requiredCapabilities
                    .Where(cap => !capabilities.Contains(cap, StringComparer.Ordinal))
                    .ToArray();
                if (missing.Length > 0)
                {
                    throw new ExtensionHostBridgeException(
                        "PROTOCOL_CAPABILITY_MISMATCH",
                        $"Extension host bridge (protocol v{protocolVersion}) does not support required capabilities: {string.Join(", ", missing)}.");
                }
            }

            if (negotiatedGeneration != Generation)
            {
                throw new ExtensionHostBridgeException(
                    "GENERATION_MISMATCH",
                    $"Bridge returned generation {negotiatedGeneration}, expected {Generation}.");
            }

            var reportedKind = string.Equals(ReadOptionalString(result, "hostKind"), "native", StringComparison.Ordinal)
                ? ExtensionHostKind.Native
                : ExtensionHostKind.Node;
            if (reportedKind != options.HostKind)
            {
                throw new ExtensionHostBridgeException(
                    "HOST_KIND_MISMATCH",
                    $"Extension host reported kind '{reportedKind}', expected '{options.HostKind}'.");
            }

            // Node-only fields stay mandatory for the bridge; native hosts may omit them.
            var info = options.Native is null
                ? new ExtensionHostInfo(
                    protocolVersion,
                    result.GetProperty("hostPid").GetInt32(),
                    result.GetProperty("bridgePid").GetInt32(),
                    result.GetProperty("commit").GetString() ?? "",
                    result.GetProperty("version").GetString() ?? "",
                    result.GetProperty("nodeVersion").GetString() ?? "",
                    result.GetProperty("nodeModulesAbi").GetString() ?? "",
                    result.GetProperty("proxyIdentifierCount").GetInt32(),
                    ReadStringArray(result, "observedMainThreadCalls"),
                    ReadStringArray(result, "unsupportedMainThreadCalls"),
                    Generation,
                    capabilities)
                : new ExtensionHostInfo(
                    protocolVersion,
                    ReadOptionalInt32(result, "hostPid") ?? process.Id,
                    process.Id,
                    ReadOptionalString(result, "commit") ?? "",
                    ReadOptionalString(result, "version") ?? "",
                    NodeVersion: "",
                    NodeModulesAbi: "",
                    ProxyIdentifierCount: 0,
                    ObservedMainThreadCalls: [],
                    UnsupportedMainThreadCalls: [],
                    Generation,
                    capabilities)
                {
                    HostKind = ExtensionHostKind.Native,
                    SdkVersion = ReadOptionalString(result, "sdkVersion"),
                    DocumentSync = ReadOptionalString(result, "documentSync") is "selector" or "all" ? ReadOptionalString(result, "documentSync")! : "none",
                };

            Info = info;
            return info;
        }
        catch
        {
            SignalDisconnect("Startup handshake failed.", process?.HasExited == true ? process.ExitCode : null, null);
            CleanupProcess();
            throw;
        }
    }

    private static ProcessStartInfo CreateRedirectedStartInfo(string fileName, string workingDirectory) => new()
    {
        FileName = fileName,
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        StandardInputEncoding = new UTF8Encoding(false),
        StandardOutputEncoding = new UTF8Encoding(false),
        StandardErrorEncoding = new UTF8Encoding(false),
    };

    /// <summary>Node launcher: <c>node &lt;bridge.mjs&gt;</c>. Unchanged behaviour of the original single-host start path.</summary>
    private ProcessStartInfo CreateNodeBridgeStartInfo()
    {
        var bridgeFullPath = Path.GetFullPath(options.BridgeScriptPath);
        var resolvedNodeExecutable = ShellEnvironmentBootstrap.ResolveNodeExecutable(options.NodeExecutable, options.Localizer);
        ResolvedNodeExecutable = resolvedNodeExecutable;
        var workingDirectory = ResolveExtensionHostWorkingDirectory(options.WorkspaceFolder, bridgeFullPath);

        var startInfo = CreateRedirectedStartInfo(resolvedNodeExecutable, workingDirectory);
        ShellEnvironmentBootstrap.PrepareExtensionHostEnvironment(startInfo.Environment, options.ChatStageBProbe);
        var enrichedPath = ShellEnvironmentBootstrap.BuildEnrichedPathForChildProcess(resolvedNodeExecutable);
        if (!string.IsNullOrEmpty(enrichedPath))
            startInfo.Environment["PATH"] = enrichedPath;
        startInfo.ArgumentList.Add(bridgeFullPath);
        return startInfo;
    }

    /// <summary>Native launcher: the extension's NativeAOT executable speaking Protocol v2 directly on stdio.</summary>
    private static ProcessStartInfo CreateNativeStartInfo(NativeExtensionHostLaunch native)
    {
        var extensionDirectory = Path.GetFullPath(native.ExtensionDirectory);
        // Development commands (e.g. "dotnet run --project …") resolve against PATH; installed binaries are absolute.
        var fileName = Path.IsPathRooted(native.ExecutablePath) ? Path.GetFullPath(native.ExecutablePath) : native.ExecutablePath;
        var startInfo = CreateRedirectedStartInfo(fileName, extensionDirectory);
        ShellEnvironmentBootstrap.PrepareNativeExtensionHostEnvironment(startInfo.Environment);
        for (int i = 0; i < native.Arguments.Count; i++)
            startInfo.ArgumentList.Add(native.Arguments[i]);
        return startInfo;
    }

    private static string ResolveExtensionHostWorkingDirectory(string? workspaceFolder, string bridgeFullPath)
    {
        if (!string.IsNullOrWhiteSpace(workspaceFolder))
        {
            var fullWorkspace = Path.GetFullPath(workspaceFolder);
            if (Directory.Exists(fullWorkspace))
                return fullWorkspace;
        }

        var bridgeDir = Path.GetDirectoryName(bridgeFullPath);
        if (!string.IsNullOrWhiteSpace(bridgeDir) && Directory.Exists(bridgeDir))
            return bridgeDir;

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userHome) && Directory.Exists(userHome))
            return userHome;

        return AppContext.BaseDirectory;
    }

    public async Task<ExtensionCommandResult> ExecuteCommandAsync(
        string command,
        object?[]? args = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        EnsureRunning();

        var effectiveArgs = args ?? [];
        var result = await CallRawAsync(
            "executeCommand",
            writer =>
            {
                writer.WriteString("command", command);
                writer.WritePropertyName("args");
                writer.WriteStartArray();
                for (int i = 0; i < effectiveArgs.Length; i++)
                    AotJson.WriteValue(writer, effectiveArgs[i]);
                writer.WriteEndArray();
            },
            options.RequestTimeout,
            cancellation,
            pauseDuringInteractiveUi: true).ConfigureAwait(false);

        var value = result.TryGetProperty("result", out var prop) ? prop.Clone() : default;
        var commands = ReadStringArray(result, "registeredCommands");
        lock (stateLock)
        {
            foreach (var cmd in commands)
                registeredCommands.Add(cmd);
        }

        return new ExtensionCommandResult(
            result.GetProperty("command").GetString() ?? command,
            value,
            commands);
    }

    /// <summary>
    /// Fires a VS Code activation event (e.g. <c>*</c>, <c>onStartupFinished</c>, <c>workspaceContains:*.hlsl</c>,
    /// <c>onLanguage:hlsl</c>) on the Node Extension Host bridge. Idempotent per event.
    /// </summary>
    public async Task ActivateByEventAsync(string activationEvent, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(activationEvent);
        EnsureRunning();

        await CallVoidAsync(
            "activateByEvent",
            writer => writer.WriteString("activationEvent", activationEvent),
            options.RequestTimeout,
            cancellation,
            pauseDuringInteractiveUi: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Native hosts only (<see cref="ExtensionHostCapabilities.ExplicitActivation"/>): activates the hosted extension
    /// for <paramref name="reason"/> (e.g. <c>onCommand:x</c>) and returns the commands it registered. Idempotent.
    /// </summary>
    public async Task<IReadOnlyList<string>> ActivateAsync(string reason, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.ExplicitActivation);

        var result = await CallRawAsync(
            "activate",
            writer => writer.WriteString("reason", reason),
            options.RequestTimeout,
            cancellation,
            pauseDuringInteractiveUi: true).ConfigureAwait(false);

        var commands = ReadStringArray(result, "registeredCommands");
        lock (stateLock)
        {
            foreach (var cmd in commands)
                registeredCommands.Add(cmd);
        }
        return commands;
    }

    public async Task SyncDocumentOpenAsync(
        Uri uri,
        string languageId,
        int versionId,
        string text,
        string eol,
        bool isDirty,
        string encoding = "utf8",
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();

        await CallVoidAsync(
            "syncDocumentOpen",
            writer =>
            {
                writer.WriteString("uri", uri.AbsoluteUri);
                WriteNullableString(writer, "languageId", languageId);
                writer.WriteNumber("versionId", versionId);
                WriteLinesProperty(writer, "lines", text.AsSpan());
                WriteNullableString(writer, "eol", eol);
                writer.WriteBoolean("isDirty", isDirty);
                WriteNullableString(writer, "encoding", encoding);
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        lock (stateLock)
        {
            mirroredDocuments[uri.AbsoluteUri] = (uri, versionId);
        }
    }

    public async Task SyncDocumentChangeAsync(
        Uri uri,
        int versionId,
        IReadOnlyList<TextDocumentContentChange> changes,
        string eol,
        bool isDirty,
        bool isUndoing = false,
        bool isRedoing = false,
        CancellationToken cancellation = default)
    {
        await SyncDocumentChangeAsync(
            uri,
            versionId,
            changes,
            eol,
            isDirty,
            isUndoing,
            isRedoing,
            isFlush: false,
            isEolChange: false,
            cancellation).ConfigureAwait(false);
    }

    public async Task SyncDocumentChangeAsync(
        Uri uri,
        int versionId,
        IReadOnlyList<TextDocumentContentChange> changes,
        string eol,
        bool isDirty,
        bool isUndoing,
        bool isRedoing,
        bool isFlush,
        bool isEolChange,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(changes);
        EnsureRunning();

        await CallVoidAsync(
            "syncDocumentChange",
            writer =>
            {
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("versionId", versionId);
                WriteNullableString(writer, "eol", eol);
                writer.WriteBoolean("isDirty", isDirty);
                writer.WriteBoolean("isUndoing", isUndoing);
                writer.WriteBoolean("isRedoing", isRedoing);
                writer.WriteBoolean("isFlush", isFlush);
                writer.WriteBoolean("isEolChange", isEolChange);
                writer.WritePropertyName("changes");
                writer.WriteStartArray();
                for (int i = 0; i < changes.Count; i++)
                    WriteDocumentContentChange(writer, changes[i]);
                writer.WriteEndArray();
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        lock (stateLock)
        {
            mirroredDocuments[uri.AbsoluteUri] = (uri, versionId);
        }
    }

    public async Task SyncDocumentSavedAsync(Uri uri, bool isDirty = false, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        await CallVoidAsync(
            "syncDocumentSaved",
            writer =>
            {
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteBoolean("isDirty", isDirty);
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);
    }

    public async Task SyncDocumentCloseAsync(Uri uri, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        await CallVoidAsync(
            "syncDocumentClose",
            writer =>
            {
                writer.WriteString("uri", uri.AbsoluteUri);
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        lock (stateLock)
        {
            mirroredDocuments.Remove(uri.AbsoluteUri);
        }
    }

    public async Task SyncDocumentsAndEditorsDeltaAsync(
        ExtensionDocumentsAndEditorsDelta delta,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(delta);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.DocumentsAndEditorsDelta);

        await CallVoidAsync(
            "syncDocumentsAndEditorsDelta",
            writer =>
            {
                if (delta.RemovedDocuments is { } removedDocs)
                {
                    writer.WritePropertyName("removedDocuments");
                    writer.WriteStartArray();
                    for (int i = 0; i < removedDocs.Count; i++)
                        writer.WriteStringValue(removedDocs[i].AbsoluteUri);
                    writer.WriteEndArray();
                }
                else
                {
                    writer.WriteNull("removedDocuments");
                }

                if (delta.AddedDocuments is { } addedDocs)
                {
                    writer.WritePropertyName("addedDocuments");
                    writer.WriteStartArray();
                    for (int i = 0; i < addedDocs.Count; i++)
                    {
                        var d = addedDocs[i];
                        writer.WriteStartObject();
                        writer.WriteString("uri", d.Uri.AbsoluteUri);
                        WriteNullableString(writer, "languageId", d.LanguageId);
                        writer.WriteNumber("versionId", d.VersionId);
                        WriteLinesProperty(writer, "lines", d.Text.AsSpan());
                        WriteNullableString(writer, "eol", d.Eol);
                        writer.WriteBoolean("isDirty", d.IsDirty);
                        WriteNullableString(writer, "encoding", d.Encoding);
                        writer.WriteBoolean("isReadonly", d.IsReadonly);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                else
                {
                    writer.WriteNull("addedDocuments");
                }

                WriteStringArrayProperty(writer, "removedEditors", delta.RemovedEditors);

                if (delta.AddedEditors is { } addedEditors)
                {
                    writer.WritePropertyName("addedEditors");
                    writer.WriteStartArray();
                    for (int i = 0; i < addedEditors.Count; i++)
                    {
                        var e = addedEditors[i];
                        writer.WriteStartObject();
                        WriteNullableString(writer, "id", e.Id);
                        writer.WriteString("documentUri", e.DocumentUri.AbsoluteUri);
                        WriteSelectionsProperty(writer, "selections", e.Selections);
                        WriteRangesProperty(writer, "visibleRanges", e.VisibleRanges);
                        WriteNullableInt32(writer, "viewColumn", e.ViewColumn);
                        if (e.Options is { } opts)
                        {
                            writer.WritePropertyName("options");
                            WriteEditorOptions(writer, opts);
                        }
                        else
                        {
                            writer.WriteNull("options");
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                else
                {
                    writer.WriteNull("addedEditors");
                }

                writer.WriteBoolean("hasNewActiveEditor", delta.ActiveEditor.IsSpecified);
                WriteNullableString(writer, "newActiveEditor", delta.ActiveEditor.IsSpecified ? delta.ActiveEditor.EditorId : null);
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        lock (stateLock)
        {
            if (delta.RemovedEditors is not null)
            {
                foreach (var id in delta.RemovedEditors)
                    publishedEditors.Remove(id);
            }
            if (delta.RemovedDocuments is not null)
            {
                foreach (var uri in delta.RemovedDocuments)
                    mirroredDocuments.Remove(uri.AbsoluteUri);
            }
            if (delta.AddedDocuments is not null)
            {
                foreach (var doc in delta.AddedDocuments)
                    mirroredDocuments[doc.Uri.AbsoluteUri] = (doc.Uri, doc.VersionId);
            }
            if (delta.AddedEditors is not null)
            {
                foreach (var editor in delta.AddedEditors)
                {
                    publishedEditors[editor.Id] = new ExtensionTextEditorState(
                        editor.Id,
                        editor.DocumentUri,
                        editor.ViewColumn,
                        editor.Selections,
                        editor.VisibleRanges,
                        editor.Options ?? new ExtensionTextEditorOptions());
                }
            }
            if (delta.ActiveEditor.IsSpecified)
            {
                activeEditorId = delta.ActiveEditor.EditorId;
            }
        }
    }

    public async Task SyncEditorPropertiesAsync(
        string editorId,
        ExtensionEditorPropertiesChange change,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(editorId);
        ArgumentNullException.ThrowIfNull(change);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.DocumentsAndEditorsDelta);

        await CallVoidAsync(
            "syncEditorProperties",
            writer =>
            {
                writer.WriteString("editorId", editorId);
                WriteSelectionsProperty(writer, "selections", change.Selections);
                WriteNullableString(writer, "selectionSource", change.SelectionSource);
                WriteRangesProperty(writer, "visibleRanges", change.VisibleRanges);
                if (change.Options is { } opts)
                {
                    writer.WritePropertyName("options");
                    WriteEditorOptions(writer, opts);
                }
                else
                {
                    writer.WriteNull("options");
                }
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        lock (stateLock)
        {
            if (publishedEditors.TryGetValue(editorId, out var existing))
            {
                publishedEditors[editorId] = existing with
                {
                    Selections = change.Selections ?? existing.Selections,
                    VisibleRanges = change.VisibleRanges ?? existing.VisibleRanges,
                    Options = change.Options ?? existing.Options,
                };
            }
        }
    }

    public async Task SyncEditorPositionsAsync(
        IReadOnlyDictionary<string, int> editorViewColumns,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(editorViewColumns);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.DocumentsAndEditorsDelta);

        await CallVoidAsync(
            "syncEditorPositions",
            writer =>
            {
                writer.WritePropertyName("positions");
                writer.WriteStartObject();
                foreach (var (editorId, column) in editorViewColumns)
                    writer.WriteNumber(editorId, column);
                writer.WriteEndObject();
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        lock (stateLock)
        {
            foreach (var (editorId, column) in editorViewColumns)
            {
                if (publishedEditors.TryGetValue(editorId, out var existing))
                    publishedEditors[editorId] = existing with { ViewColumn = column };
            }
        }
    }

    public async Task NotifyQuickPickItemSelectedAsync(
        int instance,
        int handle,
        CancellationToken cancellation = default)
    {
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.QuickPick);
        await CallVoidAsync(
            "quickPickItemSelected",
            writer =>
            {
                writer.WriteNumber("instance", instance);
                writer.WriteNumber("handle", handle);
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);
    }

    public async Task GrantWorkspaceTrustAsync(CancellationToken cancellation = default)
    {
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.WorkspaceTrust);
        await CallRawAsync("grantWorkspaceTrust", static _ => { }, options.RequestTimeout, cancellation).ConfigureAwait(false);
    }

    public async Task UpdateWorkspaceFoldersAsync(
        IReadOnlyList<ExtensionWorkspaceFolderData> folders,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(folders);
        EnsureRunning();

        await CallRawAsync(
            "updateWorkspaceFolders",
            writer =>
            {
                writer.WriteStartArray("workspaceFolders");
                for (int i = 0; i < folders.Count; i++)
                {
                    var folder = folders[i];
                    writer.WriteStartObject();
                    writer.WriteString("uri", folder.Uri.AbsoluteUri);
                    writer.WriteString("name", folder.Name);
                    writer.WriteNumber("index", folder.Index);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);
    }

    public async Task<bool> SyncConfigurationChangedAsync(
        ExtensionConfigurationSnapshot configuration,
        ExtensionConfigurationChange? change = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LayeredConfiguration);

        var result = await CallRawAsync(
            "syncConfigurationChanged",
            writer =>
            {
                writer.WritePropertyName("configuration");
                WriteConfigurationSnapshot(writer, configuration);
                if (change is not null)
                {
                    writer.WritePropertyName("change");
                    WriteConfigurationChange(writer, change);
                }
                else
                {
                    writer.WriteNull("change");
                }
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        return result.TryGetProperty("changed", out var changedEl) && changedEl.ValueKind == JsonValueKind.True;
    }

    public async Task SyncGitStateAsync(
        ExtensionGitStateSnapshot state,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        EnsureRunning();
        if (options.HostKind != ExtensionHostKind.Node)
            return;

        await CallRawAsync(
            "syncGitState",
            writer => WriteGitStateSnapshotFields(writer, state),
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);
    }

    public async Task<ExtensionInputBoxValidationMessage?> ValidateInputBoxAsync(
        int instance,
        string value,
        CancellationToken cancellation = default)
    {
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.InputBox);

        var safeValue = value ?? string.Empty;
        var result = await CallRawAsync(
            "inputBoxValidate",
            writer =>
            {
                writer.WriteNumber("instance", instance);
                writer.WriteString("value", safeValue);
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        if (result.TryGetProperty("valid", out var validEl) && validEl.ValueKind == JsonValueKind.True)
            return null;

        string? message = result.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
            ? msgEl.GetString()
            : null;
        if (string.IsNullOrEmpty(message))
            return null;

        var severity = result.TryGetProperty("severity", out var sevEl) && sevEl.ValueKind == JsonValueKind.Number
            ? (ExtensionInputBoxValidationSeverity)sevEl.GetInt32()
            : ExtensionInputBoxValidationSeverity.Error;

        return new ExtensionInputBoxValidationMessage(message, severity);
    }

    public Task NotifyQuickInputDidChangeValueAsync(
        int sessionId,
        string value,
        CancellationToken cancellation = default)
    {
        var safeValue = value ?? string.Empty;
        return SendQuickInputNotificationAsync(
            "quickInputDidChangeValue",
            writer =>
            {
                writer.WriteNumber("sessionId", sessionId);
                writer.WriteString("value", safeValue);
            },
            cancellation);
    }

    public Task NotifyQuickInputDidAcceptAsync(
        int sessionId,
        CancellationToken cancellation = default) =>
        SendQuickInputNotificationAsync(
            "quickInputDidAccept",
            writer => writer.WriteNumber("sessionId", sessionId),
            cancellation);

    public Task NotifyQuickInputDidChangeActiveAsync(
        int sessionId,
        IReadOnlyList<int> handles,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(handles);
        var copy = handles.ToArray();
        return SendQuickInputNotificationAsync(
            "quickInputDidChangeActive",
            writer =>
            {
                writer.WriteNumber("sessionId", sessionId);
                WriteIntArrayProperty(writer, "handles", copy);
            },
            cancellation);
    }

    public Task NotifyQuickInputDidChangeSelectionAsync(
        int sessionId,
        IReadOnlyList<int> handles,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(handles);
        var copy = handles.ToArray();
        return SendQuickInputNotificationAsync(
            "quickInputDidChangeSelection",
            writer =>
            {
                writer.WriteNumber("sessionId", sessionId);
                WriteIntArrayProperty(writer, "handles", copy);
            },
            cancellation);
    }

    public Task NotifyQuickInputDidTriggerButtonAsync(
        int sessionId,
        int buttonHandle,
        bool? checkedState = null,
        CancellationToken cancellation = default) =>
        SendQuickInputNotificationAsync(
            "quickInputDidTriggerButton",
            writer =>
            {
                writer.WriteNumber("sessionId", sessionId);
                writer.WriteNumber("handle", buttonHandle);
                WriteNullableBoolean(writer, "checked", checkedState);
            },
            cancellation);

    public Task NotifyQuickInputDidTriggerItemButtonAsync(
        int sessionId,
        int itemHandle,
        int buttonHandle,
        bool? checkedState = null,
        CancellationToken cancellation = default) =>
        SendQuickInputNotificationAsync(
            "quickInputDidTriggerItemButton",
            writer =>
            {
                writer.WriteNumber("sessionId", sessionId);
                writer.WriteNumber("itemHandle", itemHandle);
                writer.WriteNumber("buttonHandle", buttonHandle);
                WriteNullableBoolean(writer, "checked", checkedState);
            },
            cancellation);

    public Task NotifyQuickInputDidHideAsync(
        int sessionId,
        CancellationToken cancellation = default)
    {
        if (activeQuickInputs.TryGetValue(sessionId, out var active))
            ReleaseQuickInputInteractiveHold(active);
        return SendQuickInputNotificationAsync(
            "quickInputDidHide",
            writer => writer.WriteNumber("sessionId", sessionId),
            cancellation);
    }

    private async Task SendQuickInputNotificationAsync(
        string method,
        Action<Utf8JsonWriter> writeParams,
        CancellationToken cancellation)
    {
        if (disposed || Volatile.Read(ref disconnectSignaled) != 0 || process is null || process.HasExited)
            return;

        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.QuickInputSessions);

        try
        {
            await CallVoidAsync(method, writeParams, options.RequestTimeout, cancellation).ConfigureAwait(false);
        }
        catch (ExtensionHostDisconnectedException)
        {
            // Disconnect-safe: ignore late UI notifications when host already exited.
        }
    }

    public async Task SyncEditorTabsAsync(Action<Utf8JsonWriter> writeGroups, CancellationToken cancellation = default)
    {
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.EditorTabs);
        await CallRawAsync("editorTabs/sync", writer =>
        {
            writer.WriteStartArray("groups");
            writeGroups(writer);
            writer.WriteEndArray();
        }, options.RequestTimeout, cancellation).ConfigureAwait(false);
    }

    private void PublishChatStageBChange()
    {
        Volatile.Write(ref chatStageBNotificationQueued, 0);
        ChatStageBChanged?.Invoke();
    }

    public bool IsChatStageBProbe => options.ChatStageBProbe;

    public Task<JsonElement> RequestChatStageBAsync(string action, string? type, string? uri, CancellationToken cancellation = default, long? knownRevision = null)
    {
        if (!IsChatStageBProbe)
            throw new InvalidOperationException("The chat probe is not enabled for this client.");
        EnsureRunning();
        return CallRawAsync("chatStageB", writer =>
        {
            writer.WriteString("action", action);
            WriteNullableString(writer, "type", type);
            WriteNullableString(writer, "uri", uri);
            if (knownRevision is long revision) writer.WriteNumber("knownRevision", revision);
        }, options.RequestTimeout, cancellation);
    }

    public async Task SendWebviewActionAsync(
        string handle, string action, Action<Utf8JsonWriter>? writeFields = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.Webviews);
        await CallRawAsync("webview/action", writer =>
        {
            writer.WriteString("handle", handle);
            writer.WriteString("action", action);
            writeFields?.Invoke(writer);
        }, options.RequestTimeout, cancellation).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExtensionTreeItem>> GetTreeViewChildrenAsync(
        string treeViewId,
        string? parentHandle = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(treeViewId);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.TreeViews);

        var result = await CallRawAsync(
            "treeView/getChildren",
            writer =>
            {
                writer.WriteString("treeViewId", treeViewId);
                if (parentHandle is not null)
                    writer.WriteString("parentHandle", parentHandle);
                else
                    writer.WriteNull("parentHandle");
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);

        return ParseTreeItems(result);
    }

    public async Task CancelProgressAsync(int handle, CancellationToken cancellation = default)
    {
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.Progress);

        await CallVoidAsync(
            "progress/cancel",
            writer =>
            {
                writer.WriteNumber("handle", handle);
            },
            options.RequestTimeout,
            cancellation).ConfigureAwait(false);
    }

    public async Task<ExtensionTestRunResult> RunExtensionTestsAsync(
        string controllerId,
        int profileId,
        IReadOnlyList<string>? includeTestIds = null,
        IReadOnlyList<string>? excludeTestIds = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controllerId);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.Testing);

        var result = await CallRawAsync(
            "runExtensionTests",
            writer =>
            {
                writer.WriteString("controllerId", controllerId);
                writer.WriteNumber("profileId", profileId);
                WriteStringArrayProperty(writer, "includeTestIds", includeTestIds);
                WriteStringArrayProperty(writer, "excludeTestIds", excludeTestIds);
            },
            options.RequestTimeout,
            cancellation,
            pauseDuringInteractiveUi: true).ConfigureAwait(false);

        return ParseTestRunResult(result, controllerId, profileId);
    }

    public async Task<ExtensionHoverResult?> ProvideHoverAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideHover",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseHoverResult(result);
    }

    public async Task<IReadOnlyList<ExtensionTextEdit>> ProvideDocumentFormattingEditsAsync(
        int handle,
        Uri uri,
        int tabSize,
        bool insertSpaces,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideDocumentFormattingEdits",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("tabSize", tabSize > 0 ? tabSize : 4);
                writer.WriteBoolean("insertSpaces", insertSpaces);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseTextEdits(result, "edits");
    }

    public async Task<IReadOnlyList<ExtensionCodeActionItem>> ProvideCodeActionsAsync(
        int handle,
        Uri uri,
        int startLine,
        int startCol,
        int endLine,
        int endCol,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideCodeActions",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("startLineNumber", startLine);
                writer.WriteNumber("startColumn", startCol);
                writer.WriteNumber("endLineNumber", endLine);
                writer.WriteNumber("endColumn", endCol);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseCodeActions(result);
    }

    public async Task<IReadOnlyList<ExtensionCompletionItem>> ProvideCompletionItemsAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideCompletionItems",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
                WriteNullableString(writer, "triggerCharacter", triggerCharacter);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseCompletionItems(result);
    }

    public async Task<IReadOnlyList<ExtensionLocationItem>> ProvideDefinitionAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideDefinition",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseLocations(result);
    }

    public async Task<IReadOnlyList<ExtensionLocationItem>> ProvideTypeDefinitionAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        CancellationToken ct = default) =>
        await ProvideLocationFeatureAsync("provideTypeDefinition", handle, uri, lineNumber, column, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<ExtensionLocationItem>> ProvideImplementationAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        CancellationToken ct = default) =>
        await ProvideLocationFeatureAsync("provideImplementation", handle, uri, lineNumber, column, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<ExtensionLocationItem>> ProvideDeclarationAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        CancellationToken ct = default) =>
        await ProvideLocationFeatureAsync("provideDeclaration", handle, uri, lineNumber, column, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<ExtensionLocationItem>> ProvideReferencesAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        bool includeDeclaration = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideReferences",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
                writer.WriteBoolean("includeDeclaration", includeDeclaration);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseLocations(result);
    }

    public async Task<IReadOnlyList<ExtensionDocumentSymbolItem>> ProvideDocumentSymbolsAsync(
        int handle,
        Uri uri,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideDocumentSymbols",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseDocumentSymbols(result);
    }

    public async Task<ExtensionSignatureHelpResult?> ProvideSignatureHelpAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        string? triggerCharacter = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideSignatureHelp",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
                if (!string.IsNullOrEmpty(triggerCharacter))
                    writer.WriteString("triggerCharacter", triggerCharacter);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseSignatureHelp(result);
    }

    public async Task<ExtensionPrepareRenameResult?> ResolveRenameLocationAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "resolveRenameLocation",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParsePrepareRename(result);
    }

    public async Task<ExtensionRenameResult?> ProvideRenameEditsAsync(
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        string newName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentException.ThrowIfNullOrEmpty(newName);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideRenameEdits",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
                writer.WriteString("newName", newName);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseRenameResult(result);
    }

    private async Task<IReadOnlyList<ExtensionLocationItem>> ProvideLocationFeatureAsync(
        string method,
        int handle,
        Uri uri,
        int lineNumber,
        int column,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            method,
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("lineNumber", lineNumber);
                writer.WriteNumber("column", column);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseLocations(result);
    }

    public async Task<IReadOnlyList<ExtensionCodeLensItem>> ProvideCodeLensesAsync(
        int handle,
        Uri uri,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideCodeLenses",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseCodeLenses(result);
    }

    public async Task<IReadOnlyList<ExtensionInlayHintItem>> ProvideInlayHintsAsync(
        int handle,
        Uri uri,
        int startLine,
        int startCol,
        int endLine,
        int endCol,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideInlayHints",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
                writer.WriteNumber("startLineNumber", startLine);
                writer.WriteNumber("startColumn", startCol);
                writer.WriteNumber("endLineNumber", endLine);
                writer.WriteNumber("endColumn", endCol);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseInlayHints(result);
    }

    public async Task<(uint[] Data, string? ResultId)> ProvideDocumentSemanticTokensAsync(
        int handle,
        Uri uri,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        EnsureRunning();
        EnsureCapability(ExtensionHostCapabilities.LanguageFeatures);

        var result = await CallRawAsync(
            "provideDocumentSemanticTokens",
            writer =>
            {
                writer.WriteNumber("handle", handle);
                writer.WriteString("uri", uri.AbsoluteUri);
            },
            options.RequestTimeout,
            ct).ConfigureAwait(false);

        return ParseDocumentSemanticTokens(result);
    }

    public async Task<JsonElement> GetDiagnosticsAsync(CancellationToken cancellation = default)
    {
        EnsureRunning();
        var result = await CallRawAsync("getDiagnostics", static _ => { }, options.RequestTimeout, cancellation).ConfigureAwait(false);
        return result.Clone();
    }

    public async Task<ExtensionHostShutdownResult> ShutdownAsync(CancellationToken cancellation = default)
    {
        if (process is null)
            return new ExtensionHostShutdownResult(null, null, [], []);

        if (shutdownCompleted)
            return new ExtensionHostShutdownResult(0, null, [], []);

        int? extHostExitCode = null;
        string? extHostSignal = null;
        try
        {
            var result = await CallRawAsync("shutdown", static _ => { }, TimeSpan.FromSeconds(10), cancellation).ConfigureAwait(false);
            shutdownCompleted = true;

            using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            exitCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }

            extHostExitCode = result.TryGetProperty("extHostExitCode", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number
                ? codeEl.GetInt32()
                : null;
            extHostSignal = result.TryGetProperty("extHostSignal", out var sigEl) && sigEl.ValueKind == JsonValueKind.String
                ? sigEl.GetString()
                : null;

            return new ExtensionHostShutdownResult(
                extHostExitCode,
                extHostSignal,
                ReadStringArray(result, "unsupportedMainThreadCalls"),
                ReadStringArray(result, "observedMainThreadCalls"));
        }
        finally
        {
            SignalDisconnect("shutdown", extHostExitCode, extHostSignal);
            CleanupProcess();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (process is not null && !shutdownCompleted && !process.HasExited)
            {
                await ShutdownAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            SignalDisconnect("disposed", null, null);
            CleanupProcess();
        }
        finally
        {
            SignalDisconnect("disposed", null, null);
            CleanupProcess();
            eventChannel.Writer.TryComplete();
            if (eventPumpTask is not null)
            {
                try { await eventPumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            }
            sessionCts.Dispose();
            writeGate.Dispose();
        }
    }

    private IReadOnlyCollection<string> ResolveRequiredCapabilities()
    {
        if (options.RequiredCapabilities is not null)
            return options.RequiredCapabilities;
        return options.MinimumProtocolVersion >= ExtensionHostConstants.ProtocolVersion
            ? ExtensionHostCapabilities.CoreV2
            : [];
    }

    private void EnsureRunning()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (process is null || Info is null)
            throw new InvalidOperationException("ExtensionHostClient has not been started.");
        if (Volatile.Read(ref disconnectSignaled) != 0)
            throw new ExtensionHostDisconnectedException(Generation, "Extension host is disconnected.");
        if (process.HasExited)
            throw new ExtensionHostDisconnectedException(Generation, $"Extension host bridge exited unexpectedly (code={process.ExitCode}). stderr={GetStderr()}", process.ExitCode);
    }

    private void EnsureCapability(string capability)
    {
        if (Info is null || !Info.SupportsCapability(capability))
        {
            throw new ExtensionHostBridgeException(
                "UNSUPPORTED_PROTOCOL_CAPABILITY",
                $"Connected extension host bridge (protocol v{Info?.ProtocolVersion ?? 0}) does not support capability '{capability}'.");
        }
    }

    private Task<JsonElement> CallRawAsync(
        string method,
        Action<Utf8JsonWriter> writeParams,
        TimeSpan timeout,
        CancellationToken cancellation,
        bool pauseDuringInteractiveUi = false) =>
        CallCoreAsync(
            method,
            writeParams,
            timeout,
            cancellation,
            needsResult: true,
            pauseDuringInteractiveUi);

    private Task CallVoidAsync(
        string method,
        Action<Utf8JsonWriter> writeParams,
        TimeSpan timeout,
        CancellationToken cancellation,
        bool pauseDuringInteractiveUi = false) =>
        CallCoreAsync(
            method,
            writeParams,
            timeout,
            cancellation,
            needsResult: false,
            pauseDuringInteractiveUi);

    private async Task<JsonElement> CallCoreAsync(
        string method,
        Action<Utf8JsonWriter> writeParams,
        TimeSpan timeout,
        CancellationToken cancellation,
        bool needsResult,
        bool pauseDuringInteractiveUi = false)
    {
        if (process is null)
            throw new InvalidOperationException("Bridge process is not started.");
        if (Volatile.Read(ref disconnectSignaled) != 0)
            throw new ExtensionHostDisconnectedException(Generation, "Extension host is already disconnected.");

        cancellation.ThrowIfCancellationRequested();

        int id = Interlocked.Increment(ref nextRequestId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = new PendingCall(tcs, needsResult);

        // If disconnect raced with inserting into pending, fail immediately.
        if (Volatile.Read(ref disconnectSignaled) != 0)
        {
            pending.TryRemove(id, out _);
            throw new ExtensionHostDisconnectedException(Generation, "Extension host disconnected.");
        }

        try
        {
            await SendWireMessageAsync(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "request");
                writer.WriteNumber("generation", Generation);
                writer.WriteNumber("id", id);
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                writer.WriteStartObject();
                writeParams(writer);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, cancellation).ConfigureAwait(false);
        }
        catch
        {
            pending.TryRemove(id, out _);
            throw;
        }

        PausableRequestTimeout? pausableTimeout = null;
        CancellationTokenSource? fixedTimeoutCts = null;
        CancellationTokenRegistration fixedTimeoutReg = default;

        void FailTimeout() =>
            tcs.TrySetException(new TimeoutException($"Bridge call '{method}' timed out after {timeout.TotalSeconds:F1}s. stderr={GetStderr()}"));

        if (timeout != Timeout.InfiniteTimeSpan)
        {
            if (pauseDuringInteractiveUi)
            {
                pausableTimeout = new PausableRequestTimeout(timeout, FailTimeout);
                lock (timeoutLock)
                {
                    pausableTimeouts[id] = pausableTimeout;
                    if (interactiveUiDepth == 0)
                        pausableTimeout.Resume();
                }
            }
            else
            {
                fixedTimeoutCts = new CancellationTokenSource(timeout);
                fixedTimeoutReg = fixedTimeoutCts.Token.Register(FailTimeout);
            }
        }

        using var cancelReg = cancellation.Register(() =>
        {
            if (tcs.TrySetCanceled(cancellation))
            {
                _ = TrySendCancelAsync(id);
            }
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            pending.TryRemove(id, out _);
            if (pausableTimeout is not null)
            {
                lock (timeoutLock)
                    pausableTimeouts.Remove(id);
                pausableTimeout.Dispose();
            }
            fixedTimeoutReg.Dispose();
            fixedTimeoutCts?.Dispose();
        }
    }

    private void EnterInteractiveUi()
    {
        lock (timeoutLock)
        {
            interactiveUiDepth++;
            if (interactiveUiDepth == 1)
            {
                foreach (var tracker in pausableTimeouts.Values)
                    tracker.Pause();
            }
        }
    }

    private void ExitInteractiveUi()
    {
        lock (timeoutLock)
        {
            if (interactiveUiDepth <= 0) return;
            interactiveUiDepth--;
            if (interactiveUiDepth == 0)
            {
                foreach (var tracker in pausableTimeouts.Values)
                    tracker.Resume();
            }
        }
    }

    private async Task TrySendCancelAsync(int requestId)
    {
        if (disposed || Volatile.Read(ref disconnectSignaled) != 0 || process is null || process.HasExited)
            return;

        try
        {
            await SendWireMessageAsync(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "cancel");
                writer.WriteNumber("generation", Generation);
                writer.WriteNumber("id", requestId);
                writer.WriteEndObject();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cancellation notice; process may already be closing.
        }
    }

    private async Task SendWireMessageAsync(Action<Utf8JsonWriter> writeMessage, CancellationToken cancellation)
    {
        var proc = process;
        if (proc is null)
            throw new ExtensionHostDisconnectedException(Generation, "Bridge process is no longer available.");

        await writeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (process is null || process.HasExited)
                throw new ExtensionHostDisconnectedException(Generation, "Bridge process exited before write completed.");

            writeBuffer.ResetWrittenCount();
            using (var writer = new Utf8JsonWriter(writeBuffer))
            {
                writeMessage(writer);
            }

            var newlineSpan = writeBuffer.GetSpan(1);
            newlineSpan[0] = (byte)'\n';
            writeBuffer.Advance(1);

            var stream = proc.StandardInput.BaseStream;
            await stream.WriteAsync(writeBuffer.WrittenMemory, cancellation).ConfigureAwait(false);
            await stream.FlushAsync(cancellation).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new ExtensionHostDisconnectedException(Generation, $"Failed to write to bridge stdin: {ex.Message}");
        }
        finally
        {
            if (writeBuffer.Capacity > MaxRetainedWriteBufferCapacity)
                writeBuffer = new ArrayBufferWriter<byte>(DefaultWriteBufferCapacity);
            else
                writeBuffer.ResetWrittenCount();
            writeGate.Release();
        }
    }

    private async Task ReadMessagesAsync(StreamReader reader)
    {
        string disconnectReason = "Extension host bridge stdout closed.";
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                string? kind = root.TryGetProperty("kind", out var kindProp) && kindProp.ValueKind == JsonValueKind.String
                    ? kindProp.GetString()
                    : null;

                long? msgGeneration = root.TryGetProperty("generation", out var genProp) && genProp.ValueKind == JsonValueKind.Number
                    ? genProp.GetInt64()
                    : null;

                if (msgGeneration.HasValue && msgGeneration.Value != Generation)
                {
                    Interlocked.Increment(ref staleGenerationMessagesIgnored);
                    if (string.Equals(kind, "callback", StringComparison.Ordinal)
                        && root.TryGetProperty("id", out var staleCbId)
                        && staleCbId.ValueKind == JsonValueKind.Number)
                    {
                        int cbId = staleCbId.GetInt32();
                        long staleGen = msgGeneration.Value;
                        _ = Task.Run(() => SendCallbackErrorAsync(
                            cbId,
                            staleGen,
                            "STALE_GENERATION",
                            $"Callback generation {staleGen} does not match active client generation {Generation}."));
                    }
                    continue;
                }

                if (kind is null || string.Equals(kind, "response", StringComparison.Ordinal))
                {
                    HandleResponseMessage(root);
                }
                else if (string.Equals(kind, "callback", StringComparison.Ordinal))
                {
                    int callbackId = root.GetProperty("id").GetInt32();
                    string method = root.GetProperty("method").GetString() ?? "";
                    bool hasParams = root.TryGetProperty("params", out var rawParams);
                    JsonElement syncParams = hasParams ? rawParams : default;
                    if (string.Equals(method, "showQuickPick", StringComparison.Ordinal))
                    {
                        DispatchShowQuickPickCallback(callbackId, syncParams);
                    }
                    else if (string.Equals(method, "showInputBox", StringComparison.Ordinal))
                    {
                        DispatchShowInputBoxCallback(callbackId, syncParams);
                    }
                    else if (string.Equals(method, "createOrUpdateQuickInput", StringComparison.Ordinal))
                    {
                        DispatchCreateOrUpdateQuickInputCallback(callbackId, syncParams);
                    }
                    else if (string.Equals(method, "disposeQuickInput", StringComparison.Ordinal))
                    {
                        DispatchDisposeQuickInputCallback(callbackId, syncParams);
                    }
                    else if (string.Equals(method, "ui/showMessage", StringComparison.Ordinal))
                    {
                        DispatchShowMessageCallback(callbackId, syncParams);
                    }
                    else
                    {
                        // Dispatch onto thread pool so the read loop NEVER blocks awaiting reverse callbacks;
                        // only this async path outlives the JsonDocument and needs a Clone().
                        JsonElement clonedParams = hasParams ? rawParams.Clone() : default;
                        _ = Task.Run(() => HandleReverseCallbackAsync(callbackId, method, clonedParams));
                    }
                }
                else if (string.Equals(kind, "event", StringComparison.Ordinal))
                {
                    string eventName = root.GetProperty("event").GetString() ?? "";
                    // HandleEventMessage parses payload synchronously into immutable DTOs; no Clone() needed.
                    JsonElement eventParams = root.TryGetProperty("params", out var p) ? p : default;
                    HandleEventMessage(eventName, eventParams);
                }
            }
        }
        catch (Exception ex)
        {
            disconnectReason = $"Bridge stdout reader failed: {ex.Message}";
        }
        finally
        {
            int? exitCode = null;
            try
            {
                if (process is { HasExited: true })
                    exitCode = process.ExitCode;
            }
            catch { }

            if (!shutdownCompleted)
            {
                SignalDisconnect($"{disconnectReason} stderr={GetStderr()}", exitCode, null);
            }
        }
    }

    internal Task<JsonElement> RegisterPendingCallForTesting(int id, bool needsResult)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = new PendingCall(tcs, needsResult);
        return tcs.Task;
    }

    internal void ProcessResponseJsonForTesting(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        HandleResponseMessage(doc.RootElement);
    }

    private void HandleResponseMessage(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number)
            return;

        int id = idProp.GetInt32();
        if (!pending.TryRemove(id, out var call))
            return;

        if (root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean())
        {
            var result = call.NeedsResult && root.TryGetProperty("result", out var res)
                ? res.Clone()
                : default;
            call.Completion.TrySetResult(result);
        }
        else
        {
            string code = "BRIDGE_ERROR";
            string message = "Unknown bridge error";
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                    code = c.GetString() ?? code;
                if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    message = m.GetString() ?? message;
            }
            call.Completion.TrySetException(new ExtensionHostBridgeException(code, message));
        }
    }

    private void HandleEventMessage(string eventName, JsonElement eventParams)
    {
        switch (eventName)
        {
            case "commandRegistered":
            {
                var command = eventParams.TryGetProperty("command", out var cmd) ? cmd.GetString() : null;
                if (!string.IsNullOrEmpty(command))
                {
                    lock (stateLock)
                        registeredCommands.Add(command);
                    var evt = new ExtensionCommandRegistrationEvent(Generation, command);
                    eventChannel.Writer.TryWrite(() => CommandRegistered?.Invoke(evt));
                }
                break;
            }
            case "commandUnregistered":
            {
                var command = eventParams.TryGetProperty("command", out var cmd) ? cmd.GetString() : null;
                if (!string.IsNullOrEmpty(command))
                {
                    lock (stateLock)
                        registeredCommands.Remove(command);
                    var evt = new ExtensionCommandRegistrationEvent(Generation, command);
                    eventChannel.Writer.TryWrite(() => CommandUnregistered?.Invoke(evt));
                }
                break;
            }
            case "hostDisconnected":
            {
                var reason = eventParams.TryGetProperty("reason", out var r) ? r.GetString() ?? "Extension host exited." : "Extension host exited.";
                int? exitCode = eventParams.TryGetProperty("exitCode", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;
                string? signal = eventParams.TryGetProperty("signal", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                SignalDisconnect(reason, exitCode, signal);
                break;
            }
            case "quickPickItems":
            {
                if (eventParams.TryGetProperty("instance", out var instEl) && instEl.ValueKind == JsonValueKind.Number)
                {
                    int instance = instEl.GetInt32();
                    var items = ParseQuickPickItems(eventParams);
                    if (activeQuickPicks.TryGetValue(instance, out var qp))
                    {
                        qp.ItemsTcs.TrySetResult(items);
                    }
                }
                break;
            }
            case "quickPickError":
            {
                if (eventParams.TryGetProperty("instance", out var instEl) && instEl.ValueKind == JsonValueKind.Number)
                {
                    int instance = instEl.GetInt32();
                    string message = eventParams.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString() ?? "QuickPick items failed."
                        : "QuickPick items failed.";
                    if (activeQuickPicks.TryGetValue(instance, out var qp))
                    {
                        qp.Fault(new ExtensionHostBridgeException("QUICK_PICK_ITEMS_ERROR", message));
                    }
                }
                break;
            }
            case "quickPickCancelled":
            {
                if (eventParams.TryGetProperty("instance", out var instEl) && instEl.ValueKind == JsonValueKind.Number)
                {
                    int instance = instEl.GetInt32();
                    if (activeQuickPicks.TryGetValue(instance, out var qp))
                    {
                        qp.Cancel();
                    }
                }
                break;
            }
            case "inputBoxCancelled":
            {
                if (eventParams.TryGetProperty("instance", out var instEl) && instEl.ValueKind == JsonValueKind.Number)
                {
                    int instance = instEl.GetInt32();
                    if (activeInputBoxes.TryGetValue(instance, out var ib))
                    {
                        ib.Cancel();
                    }
                }
                break;
            }
            case "ui/statusBarSet":
            {
                var entry = ParseStatusBarEntry(eventParams);
                if (entry is not null)
                    eventChannel.Writer.TryWrite(() => StatusBarEntryChanged?.Invoke(entry));
                break;
            }
            case "ui/statusBarDispose":
            {
                var entryId = ReadOptionalString(eventParams, "entryId");
                if (!string.IsNullOrEmpty(entryId))
                    eventChannel.Writer.TryWrite(() => StatusBarEntryDisposed?.Invoke(entryId));
                break;
            }
            case "chatStageB/changed":
            case "chatStageB/committed":
                if (IsChatStageBProbe && Interlocked.Exchange(ref chatStageBNotificationQueued, 1) == 0 &&
                    !eventChannel.Writer.TryWrite(PublishChatStageBChange))
                    Volatile.Write(ref chatStageBNotificationQueued, 0);
                break;
            case "ui/webview":
            {
                if (eventParams.ValueKind != JsonValueKind.Object) break;
                var change = eventParams.Clone();
                eventChannel.Writer.TryWrite(() => WebviewChanged?.Invoke(change));
                break;
            }
            case "ui/treeViewRegister":
            {
                var reg = ParseTreeViewRegistration(eventParams);
                if (reg is not null)
                    eventChannel.Writer.TryWrite(() => TreeViewRegistered?.Invoke(reg));
                break;
            }
            case "ui/treeViewDispose":
            {
                var treeViewId = ReadOptionalString(eventParams, "treeViewId");
                if (!string.IsNullOrEmpty(treeViewId))
                    eventChannel.Writer.TryWrite(() => TreeViewDisposed?.Invoke(treeViewId));
                break;
            }
            case "ui/treeViewRefresh":
            {
                var treeViewId = ReadOptionalString(eventParams, "treeViewId");
                if (!string.IsNullOrEmpty(treeViewId))
                {
                    var itemHandles = ReadStringArray(eventParams, "itemHandles");
                    var evt = new ExtensionTreeViewRefreshEvent(treeViewId, itemHandles);
                    eventChannel.Writer.TryWrite(() => TreeViewRefreshRequested?.Invoke(evt));
                }
                break;
            }
            case "ui/treeViewMetadata":
            {
                var reg = ParseTreeViewRegistration(eventParams);
                if (reg is not null)
                    eventChannel.Writer.TryWrite(() => TreeViewMetadataChanged?.Invoke(reg));
                break;
            }
            case "ui/outputChannelUpdate":
            {
                var update = ParseOutputChannelUpdate(eventParams);
                if (update is not null)
                    eventChannel.Writer.TryWrite(() => OutputChannelUpdated?.Invoke(update));
                break;
            }
            case "ui/progressUpdate":
            {
                var update = ParseProgressUpdate(eventParams);
                if (update is not null)
                    eventChannel.Writer.TryWrite(() => ProgressUpdated?.Invoke(update));
                break;
            }
            case "diagnosticsChanged":
            {
                var batch = ParseDiagnosticsBatch(eventParams);
                if (batch is not null)
                    eventChannel.Writer.TryWrite(() => DiagnosticsChanged?.Invoke(batch));
                break;
            }
            case "diagnosticsCleared":
            {
                var owner = ReadOptionalString(eventParams, "owner");
                if (!string.IsNullOrEmpty(owner))
                    eventChannel.Writer.TryWrite(() => DiagnosticsCleared?.Invoke(owner));
                break;
            }
            case "languageFeatureRegistered":
            {
                var reg = ParseLanguageFeatureRegistration(eventParams);
                if (reg is not null)
                    eventChannel.Writer.TryWrite(() => LanguageFeatureRegistered?.Invoke(reg));
                break;
            }
            case "languageFeatureUnregistered":
            {
                var handle = ReadOptionalInt32(eventParams, "handle");
                if (handle.HasValue)
                {
                    int h = handle.Value;
                    eventChannel.Writer.TryWrite(() => LanguageFeatureUnregistered?.Invoke(h));
                }
                break;
            }
            case "languageFeatureEvent":
            {
                var kind = ReadOptionalString(eventParams, "kind");
                var eventHandle = ReadOptionalInt32(eventParams, "eventHandle") ?? 0;
                if (!string.IsNullOrEmpty(kind))
                    eventChannel.Writer.TryWrite(() => LanguageFeatureEventEmitted?.Invoke(kind, eventHandle));
                break;
            }
            case "decorationTypeRegistered":
            {
                var opts = ParseDecorationTypeOptions(eventParams);
                if (opts is not null)
                    eventChannel.Writer.TryWrite(() => DecorationTypeRegistered?.Invoke(opts));
                break;
            }
            case "decorationTypeRemoved":
            {
                var key = ReadOptionalString(eventParams, "key");
                if (!string.IsNullOrEmpty(key))
                    eventChannel.Writer.TryWrite(() => DecorationTypeRemoved?.Invoke(key));
                break;
            }
            case "editorDecorationsChanged":
            {
                var evt = ParseEditorDecorationsEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => EditorDecorationsChanged?.Invoke(evt));
                break;
            }
            case "terminalCreated":
            {
                var evt = ParseTerminalCreatedEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TerminalCreated?.Invoke(evt));
                break;
            }
            case "terminalSendText":
            {
                var evt = ParseTerminalSendTextEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TerminalSendText?.Invoke(evt));
                break;
            }
            case "terminalShow":
            {
                var evt = ParseTerminalShowEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TerminalShow?.Invoke(evt));
                break;
            }
            case "terminalHide":
            {
                var id = ReadOptionalString(eventParams, "id");
                if (!string.IsNullOrEmpty(id))
                {
                    var evt = new ExtensionTerminalHideEvent(id);
                    eventChannel.Writer.TryWrite(() => TerminalHide?.Invoke(evt));
                }
                break;
            }
            case "terminalDisposed":
            {
                var id = ReadOptionalString(eventParams, "id");
                if (!string.IsNullOrEmpty(id))
                {
                    var evt = new ExtensionTerminalDisposedEvent(id);
                    eventChannel.Writer.TryWrite(() => TerminalDisposed?.Invoke(evt));
                }
                break;
            }
            case "terminalRenamed":
            {
                var id = ReadOptionalString(eventParams, "id");
                var name = ReadOptionalString(eventParams, "name") ?? string.Empty;
                if (!string.IsNullOrEmpty(id))
                {
                    var evt = new ExtensionTerminalRenamedEvent(id, name);
                    eventChannel.Writer.TryWrite(() => TerminalRenamed?.Invoke(evt));
                }
                break;
            }
            case "testControllerRegistered":
            {
                var reg = ParseTestControllerRegistration(eventParams);
                if (reg is not null)
                    eventChannel.Writer.TryWrite(() => TestControllerRegistered?.Invoke(reg));
                break;
            }
            case "testControllerUnregistered":
            {
                var controllerId = ReadOptionalString(eventParams, "controllerId");
                if (!string.IsNullOrEmpty(controllerId))
                    eventChannel.Writer.TryWrite(() => TestControllerUnregistered?.Invoke(controllerId));
                break;
            }
            case "testItemsChanged":
            {
                var evt = ParseTestItemsChangedEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TestItemsChanged?.Invoke(evt));
                break;
            }
            case "testProfilePublished":
            {
                var profile = ParseTestRunProfile(eventParams);
                if (profile is not null)
                    eventChannel.Writer.TryWrite(() => TestProfilePublished?.Invoke(profile));
                break;
            }
            case "testProfileRemoved":
            {
                var controllerId = ReadOptionalString(eventParams, "controllerId");
                var profileId = ReadOptionalInt32(eventParams, "profileId");
                if (!string.IsNullOrEmpty(controllerId) && profileId.HasValue)
                {
                    int pid = profileId.Value;
                    eventChannel.Writer.TryWrite(() => TestProfileRemoved?.Invoke(controllerId, pid));
                }
                break;
            }
            case "testRunStarted":
            {
                var evt = ParseTestRunStartedEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TestRunStarted?.Invoke(evt));
                break;
            }
            case "testStateUpdated":
            {
                var evt = ParseTestStateUpdatedEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TestStateUpdated?.Invoke(evt));
                break;
            }
            case "testRunOutput":
            {
                var evt = ParseTestRunOutputEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TestRunOutput?.Invoke(evt));
                break;
            }
            case "testRunFinished":
            {
                var evt = ParseTestRunFinishedEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => TestRunFinished?.Invoke(evt));
                break;
            }
            case "debugTypesRegistered":
            {
                var debugTypes = ReadStringArray(eventParams, "debugTypes");
                var evt = new ExtensionDebugTypesRegisteredEvent(debugTypes);
                eventChannel.Writer.TryWrite(() => DebugTypesRegistered?.Invoke(evt));
                break;
            }
            case "debugStartRequested":
            {
                var evt = ParseDebugStartRequestedEvent(eventParams);
                if (evt is not null)
                    eventChannel.Writer.TryWrite(() => DebugStartRequested?.Invoke(evt));
                break;
            }
            case "debugStopRequested":
            {
                var sessionId = ReadOptionalString(eventParams, "sessionId");
                var evt = new ExtensionDebugStopRequestedEvent(sessionId);
                eventChannel.Writer.TryWrite(() => DebugStopRequested?.Invoke(evt));
                break;
            }
            case "debugConsoleAppend":
            {
                var value = ReadOptionalString(eventParams, "value") ?? string.Empty;
                var evt = new ExtensionDebugConsoleAppendEvent(value);
                eventChannel.Writer.TryWrite(() => DebugConsoleAppended?.Invoke(evt));
                break;
            }
        }
    }

    private void DispatchShowMessageCallback(int callbackId, JsonElement payload)
    {
        ExtensionMessageRequest request;
        try
        {
            request = ParseMessageRequest(payload);
        }
        catch (Exception ex)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(callbackId, Generation, "INVALID_CALLBACK_PAYLOAD", ex.Message));
            return;
        }

        var handler = MessageRequestHandler ?? options.Callbacks?.ShowMessageAsync;
        if (handler is null)
        {
            _ = Task.Run(() => SendShowMessageCallbackResultAsync(callbackId, selectedHandle: null));
            return;
        }

        EnterInteractiveUi();
        _ = Task.Run(async () =>
        {
            try
            {
                var selectedHandle = await handler(request, sessionCts.Token).ConfigureAwait(false);
                await SendShowMessageCallbackResultAsync(callbackId, selectedHandle).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sessionCts.IsCancellationRequested)
            {
                // Host disconnected or disposed; no reply needed.
            }
            catch (Exception ex)
            {
                await SendCallbackErrorAsync(callbackId, Generation, "CALLBACK_HANDLER_ERROR", ex.Message).ConfigureAwait(false);
            }
            finally
            {
                ExitInteractiveUi();
            }
        });
    }

    private async Task SendShowMessageCallbackResultAsync(int callbackId, int? selectedHandle)
    {
        if (disposed || Volatile.Read(ref disconnectSignaled) != 0)
            return;

        try
        {
            await SendWireMessageAsync(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "callbackResponse");
                writer.WriteNumber("generation", Generation);
                writer.WriteNumber("id", callbackId);
                writer.WriteBoolean("ok", true);
                writer.WritePropertyName("result");
                writer.WriteStartObject();
                if (selectedHandle.HasValue)
                    writer.WriteNumber("selectedHandle", selectedHandle.Value);
                else
                    writer.WriteNull("selectedHandle");
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors if bridge already exited.
        }
    }

    private void DispatchShowQuickPickCallback(int callbackId, JsonElement payload)
    {
        var handler = options.Callbacks?.ShowQuickPickAsync;
        if (handler is null)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(
                callbackId,
                Generation,
                "UNSUPPORTED_HOST_CALLBACK",
                "No ShowQuickPickAsync callback handler is registered."));
            return;
        }

        int instance;
        ExtensionQuickPickOptions qpOptions;
        try
        {
            instance = payload.GetProperty("instance").GetInt32();
            qpOptions = ParseQuickPickOptions(payload);
        }
        catch (Exception ex)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(callbackId, Generation, "INVALID_CALLBACK_PAYLOAD", ex.Message));
            return;
        }

        var itemsTcs = new TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var qpCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
        var session = new ExtensionQuickPickSession(
            Generation,
            instance,
            qpOptions,
            itemsTcs.Task,
            qpCts.Token,
            (handle, ct) => NotifyQuickPickItemSelectedAsync(instance, handle, ct));
        var active = new ActiveQuickPick(instance, session, itemsTcs, qpCts);
        // Register synchronously on the read loop before spawning handler so subsequent quickPickItems/Error/Cancelled
        // events on stdout never race ahead of session registration.
        activeQuickPicks[instance] = active;
        EnterInteractiveUi();

        _ = Task.Run(() => HandleShowQuickPickCallbackAsync(callbackId, active, handler));
    }

    private async Task HandleShowQuickPickCallbackAsync(
        int callbackId,
        ActiveQuickPick active,
        Func<ExtensionQuickPickSession, CancellationToken, Task<ExtensionQuickPickResult>> handler)
    {
        try
        {
            var result = await handler(active.Session, active.Token).ConfigureAwait(false);
            result ??= ExtensionQuickPickResult.Cancelled;
            await SendCallbackResultAsync(callbackId, writer =>
            {
                writer.WriteBoolean("accepted", result.Accepted);
                WriteNullableInt32(writer, "selectedHandle", result.SelectedHandle);
                WriteIntArrayProperty(writer, "selectedHandles", result.SelectedHandles);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (active.Token.IsCancellationRequested)
        {
            await SendCallbackResultAsync(callbackId, static writer => writer.WriteBoolean("accepted", false)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendCallbackErrorAsync(callbackId, Generation, "CALLBACK_HANDLER_ERROR", ex.Message).ConfigureAwait(false);
        }
        finally
        {
            ExitInteractiveUi();
            if (activeQuickPicks.TryRemove(active.Instance, out var removed))
            {
                removed.CompleteAndDispose();
            }
        }
    }

    private void DispatchShowInputBoxCallback(int callbackId, JsonElement payload)
    {
        var handler = options.Callbacks?.ShowInputBoxAsync;
        if (handler is null)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(
                callbackId,
                Generation,
                "UNSUPPORTED_HOST_CALLBACK",
                "No ShowInputBoxAsync callback handler is registered."));
            return;
        }

        int instance;
        ExtensionInputBoxOptions ibOptions;
        try
        {
            instance = payload.GetProperty("instance").GetInt32();
            ibOptions = ParseInputBoxOptions(payload);
        }
        catch (Exception ex)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(callbackId, Generation, "INVALID_CALLBACK_PAYLOAD", ex.Message));
            return;
        }

        var ibCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token);
        var session = new ExtensionInputBoxSession(
            Generation,
            instance,
            ibOptions,
            ibCts.Token,
            (val, ct) => ValidateInputBoxAsync(instance, val, ct));
        var active = new ActiveInputBox(instance, session, ibCts);
        activeInputBoxes[instance] = active;
        EnterInteractiveUi();

        _ = Task.Run(() => HandleShowInputBoxCallbackAsync(callbackId, active, handler));
    }

    private async Task HandleShowInputBoxCallbackAsync(
        int callbackId,
        ActiveInputBox active,
        Func<ExtensionInputBoxSession, CancellationToken, Task<ExtensionInputBoxResult>> handler)
    {
        try
        {
            var result = await handler(active.Session, active.Token).ConfigureAwait(false);
            result ??= ExtensionInputBoxResult.Cancelled;
            await SendCallbackResultAsync(callbackId, writer =>
            {
                writer.WriteBoolean("accepted", result.Accepted);
                WriteNullableString(writer, "value", result.Accepted ? (result.Value ?? string.Empty) : null);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (active.Token.IsCancellationRequested)
        {
            await SendCallbackResultAsync(callbackId, static writer => writer.WriteBoolean("accepted", false)).ConfigureAwait(false);
        }
        catch (ExtensionHostBridgeException ex)
        {
            await SendCallbackErrorAsync(
                callbackId,
                Generation,
                ex.ErrorCode,
                active.Session.Options.Password ? "Password input box callback failed." : ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendCallbackErrorAsync(
                callbackId,
                Generation,
                "CALLBACK_HANDLER_ERROR",
                active.Session.Options.Password ? "Password input box callback failed." : ex.Message).ConfigureAwait(false);
        }
        finally
        {
            ExitInteractiveUi();
            if (activeInputBoxes.TryRemove(active.Instance, out var removed))
            {
                removed.CompleteAndDispose();
            }
        }
    }

    private void DispatchCreateOrUpdateQuickInputCallback(int callbackId, JsonElement payload)
    {
        var handler = options.Callbacks?.CreateOrUpdateQuickInputAsync;
        if (handler is null)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(
                callbackId,
                Generation,
                "UNSUPPORTED_HOST_CALLBACK",
                "No CreateOrUpdateQuickInputAsync callback handler is registered."));
            return;
        }

        ExtensionQuickInputSessionState state;
        try
        {
            state = ParseQuickInputSessionState(payload);
        }
        catch (Exception ex)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(callbackId, Generation, "INVALID_CALLBACK_PAYLOAD", ex.Message));
            return;
        }

        var active = activeQuickInputs.GetOrAdd(state.SessionId, sid =>
        {
            var handle = new ExtensionQuickInputSessionHandle(
                state,
                (val, ct) => NotifyQuickInputDidChangeValueAsync(sid, val, ct),
                ct => NotifyQuickInputDidAcceptAsync(sid, ct),
                (handles, ct) => NotifyQuickInputDidChangeActiveAsync(sid, handles, ct),
                (handles, ct) => NotifyQuickInputDidChangeSelectionAsync(sid, handles, ct),
                (btn, chk, ct) => NotifyQuickInputDidTriggerButtonAsync(sid, btn, chk, ct),
                (item, btn, chk, ct) => NotifyQuickInputDidTriggerItemButtonAsync(sid, item, btn, chk, ct),
                ct => NotifyQuickInputDidHideAsync(sid, ct));
            return new ActiveQuickInput(sid, handle);
        });

        active.Handle.UpdateState(state);
        if (state.Visible)
            AcquireQuickInputInteractiveHold(active);
        else
            ReleaseQuickInputInteractiveHold(active);

        active.Enqueue(async () =>
        {
            try
            {
                await handler(active.Handle, state, sessionCts.Token).ConfigureAwait(false);
                await SendCallbackResultAsync(callbackId, static writer => writer.WriteBoolean("ok", true)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sessionCts.IsCancellationRequested)
            {
                // Host disconnected/disposed.
            }
            catch (ExtensionHostBridgeException ex)
            {
                await SendCallbackErrorAsync(
                    callbackId,
                    Generation,
                    ex.ErrorCode,
                    state.Password ? "Password QuickInput callback failed." : ex.Message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendCallbackErrorAsync(
                    callbackId,
                    Generation,
                    "CALLBACK_HANDLER_ERROR",
                    state.Password ? "Password QuickInput callback failed." : ex.Message).ConfigureAwait(false);
            }
        });
    }

    private void DispatchDisposeQuickInputCallback(int callbackId, JsonElement payload)
    {
        int sessionId;
        try
        {
            sessionId = payload.GetProperty("sessionId").GetInt32();
        }
        catch (Exception ex)
        {
            _ = Task.Run(() => SendCallbackErrorAsync(callbackId, Generation, "INVALID_CALLBACK_PAYLOAD", ex.Message));
            return;
        }

        var handler = options.Callbacks?.DisposeQuickInputAsync;
        if (activeQuickInputs.TryRemove(sessionId, out var active))
        {
            active.Handle.MarkDisposed();
            ReleaseQuickInputInteractiveHold(active);
            active.Enqueue(async () =>
            {
                try
                {
                    if (handler is not null)
                        await handler(Generation, sessionId, sessionCts.Token).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, static writer => writer.WriteBoolean("ok", true)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (sessionCts.IsCancellationRequested)
                {
                    // Host disconnected/disposed.
                }
                catch (Exception ex)
                {
                    await SendCallbackErrorAsync(callbackId, Generation, "CALLBACK_HANDLER_ERROR", ex.Message).ConfigureAwait(false);
                }
            });
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (handler is not null)
                    await handler(Generation, sessionId, sessionCts.Token).ConfigureAwait(false);
                await SendCallbackResultAsync(callbackId, static writer => writer.WriteBoolean("ok", true)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sessionCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                await SendCallbackErrorAsync(callbackId, Generation, "CALLBACK_HANDLER_ERROR", ex.Message).ConfigureAwait(false);
            }
        });
    }

    private void AcquireQuickInputInteractiveHold(ActiveQuickInput active)
    {
        if (active.TryAcquireInteractiveHold())
            EnterInteractiveUi();
    }

    private void ReleaseQuickInputInteractiveHold(ActiveQuickInput active)
    {
        if (active.TryReleaseInteractiveHold())
            ExitInteractiveUi();
    }

    private async Task HandleReverseCallbackAsync(int callbackId, string method, JsonElement payload)
    {
        var ct = sessionCts.Token;
        var callbacks = options.Callbacks;

        try
        {
            switch (method)
            {
                case "applyWorkspaceEdit":
                {
                    var request = ParseWorkspaceEditRequest(payload);
                    if (request.HasUnsupportedOperations)
                    {
                        await SendCallbackResultAsync(callbackId, static writer =>
                        {
                            writer.WriteBoolean("applied", false);
                            writer.WriteString("rejectionReason", "Batch contains unsupported workspace edit operations.");
                        }).ConfigureAwait(false);
                        return;
                    }
                    if (callbacks?.ApplyWorkspaceEditAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No ApplyWorkspaceEditAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var result = await callbacks.ApplyWorkspaceEditAsync(request, ct).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, writer =>
                    {
                        writer.WriteBoolean("applied", result.Applied);
                        WriteNullableString(writer, "rejectionReason", result.RejectionReason);
                    }).ConfigureAwait(false);
                    return;
                }

                case "applyTextEditorEdits":
                {
                    var request = ParseTextEditorEditRequest(payload);
                    ExtensionEditApplyResult result;
                    if (callbacks?.ApplyTextEditorEditsAsync is { } editorHandler)
                    {
                        result = await editorHandler(request, ct).ConfigureAwait(false);
                    }
                    else if (callbacks?.ApplyWorkspaceEditAsync is { } bulkHandler)
                    {
                        // Share the unified bulk-edit transaction entry without dropping options.
                        result = await bulkHandler(request.ToWorkspaceEditRequest(), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No ApplyTextEditorEditsAsync or ApplyWorkspaceEditAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    await SendCallbackResultAsync(callbackId, writer =>
                    {
                        writer.WriteBoolean("applied", result.Applied);
                        WriteNullableString(writer, "rejectionReason", result.RejectionReason);
                    }).ConfigureAwait(false);
                    return;
                }

                case "showTextDocument":
                {
                    if (callbacks?.ShowTextDocumentAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No ShowTextDocumentAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var request = ParseShowTextDocumentRequest(payload);
                    var result = await callbacks.ShowTextDocumentAsync(request, ct).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, writer =>
                    {
                        WriteNullableString(writer, "editorId", result.EditorId);
                        WriteNullableString(writer, "rejectionReason", result.RejectionReason);
                    }).ConfigureAwait(false);
                    return;
                }

                case "openDocument":
                {
                    if (callbacks?.OpenDocumentAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No OpenDocumentAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var uri = new Uri(payload.GetProperty("uri").GetString()!);
                    var encoding = payload.TryGetProperty("encoding", out var enc) && enc.ValueKind == JsonValueKind.String
                        ? enc.GetString()
                        : null;
                    var result = await callbacks.OpenDocumentAsync(new ExtensionOpenDocumentRequest(Generation, uri, encoding), ct)
                        .ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, writer =>
                    {
                        WriteNullableString(writer, "uri", result.Uri?.AbsoluteUri);
                        WriteNullableString(writer, "rejectionReason", result.RejectionReason);
                    }).ConfigureAwait(false);
                    return;
                }

                case "saveDocument":
                {
                    if (callbacks?.SaveDocumentAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No SaveDocumentAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var uri = new Uri(payload.GetProperty("uri").GetString()!);
                    bool saved = await callbacks.SaveDocumentAsync(uri, ct).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, writer => writer.WriteBoolean("saved", saved)).ConfigureAwait(false);
                    return;
                }

                case "registerLanguageServer":
                {
                    if (callbacks?.RegisterLanguageServerAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No RegisterLanguageServerAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var request = ParseLanguageServerRequest(payload);
                    string? rejection = await callbacks.RegisterLanguageServerAsync(request, ct).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, writer =>
                    {
                        writer.WriteBoolean("registered", rejection is null);
                        WriteNullableString(writer, "error", rejection);
                    }).ConfigureAwait(false);
                    return;
                }

                case "unregisterLanguageServer":
                {
                    if (callbacks?.UnregisterLanguageServerAsync is not null &&
                        payload.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
                    {
                        await callbacks.UnregisterLanguageServerAsync(idElement.GetString()!, ct).ConfigureAwait(false);
                    }
                    await SendCallbackResultAsync(callbackId, static _ => { }).ConfigureAwait(false);
                    return;
                }

                case "setSelections":
                {
                    if (callbacks?.SetSelectionsAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No SetSelectionsAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var editorId = payload.GetProperty("editorId").GetString() ?? "";
                    var docUri = new Uri(payload.GetProperty("documentUri").GetString()!);
                    var selections = ParseSelections(payload.GetProperty("selections"));
                    await callbacks.SetSelectionsAsync(new ExtensionSetSelectionsRequest(Generation, editorId, docUri, selections), ct)
                        .ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, static writer => writer.WriteBoolean("ok", true)).ConfigureAwait(false);
                    return;
                }

                case "executeWorkbenchCommand":
                {
                    if (callbacks?.ExecuteWorkbenchCommandAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No ExecuteWorkbenchCommandAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var cmd = payload.GetProperty("command").GetString() ?? "";
                    var args = new List<JsonElement>();
                    if (payload.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in argsProp.EnumerateArray())
                            args.Add(item.Clone());
                    }
                    var result = await callbacks.ExecuteWorkbenchCommandAsync(
                        new ExtensionWorkbenchCommandRequest(Generation, cmd, args), ct).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, writer =>
                    {
                        writer.WriteBoolean("handled", result.Handled);
                        writer.WritePropertyName("result");
                        AotJson.WriteValue(writer, result.Result);
                        WriteNullableString(writer, "rejectionReason", result.RejectionReason);
                    }).ConfigureAwait(false);
                    return;
                }

                case "gitSetInputBox":
                {
                    if (callbacks?.GitSetInputBoxAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No GitSetInputBoxAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var rootPath = payload.TryGetProperty("rootPath", out var rp) && rp.ValueKind == JsonValueKind.String
                        ? rp.GetString() ?? ""
                        : "";
                    var value = payload.TryGetProperty("value", out var vp) && vp.ValueKind == JsonValueKind.String
                        ? vp.GetString() ?? ""
                        : "";
                    await callbacks.GitSetInputBoxAsync(
                        new ExtensionGitSetInputBoxRequest(Generation, rootPath, value), ct).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, static writer => writer.WriteBoolean("ok", true)).ConfigureAwait(false);
                    return;
                }

                case "gitExecuteAction":
                {
                    if (callbacks?.ExecuteGitActionAsync is null)
                    {
                        await SendCallbackErrorAsync(
                            callbackId,
                            Generation,
                            "UNSUPPORTED_HOST_CALLBACK",
                            "No ExecuteGitActionAsync callback handler is registered.").ConfigureAwait(false);
                        return;
                    }
                    var rootPath = payload.TryGetProperty("rootPath", out var rp) && rp.ValueKind == JsonValueKind.String
                        ? rp.GetString() ?? ""
                        : "";
                    var action = payload.TryGetProperty("action", out var ap) && ap.ValueKind == JsonValueKind.String
                        ? ap.GetString() ?? ""
                        : "";
                    var paths = new List<string>();
                    if (payload.TryGetProperty("paths", out var pp) && pp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in pp.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                                paths.Add(s);
                        }
                    }
                    string? message = payload.TryGetProperty("message", out var mp) && mp.ValueKind == JsonValueKind.String
                        ? mp.GetString()
                        : null;
                    string? refName = payload.TryGetProperty("refName", out var rnp) && rnp.ValueKind == JsonValueKind.String
                        ? rnp.GetString()
                        : null;
                    bool flag = payload.TryGetProperty("flag", out var fp) && fp.ValueKind == JsonValueKind.True;

                    var result = await callbacks.ExecuteGitActionAsync(
                        new ExtensionGitActionRequest(Generation, rootPath, action, paths, message, refName, flag), ct).ConfigureAwait(false);
                    await SendCallbackResultAsync(callbackId, writer =>
                    {
                        writer.WriteBoolean("handled", result.Handled);
                        writer.WriteBoolean("succeeded", result.Succeeded);
                        WriteNullableString(writer, "errorMessage", result.ErrorMessage);
                        if (result.UpdatedState is { } updated)
                        {
                            writer.WritePropertyName("updatedState");
                            WriteGitStateSnapshot(writer, updated);
                        }
                        else
                        {
                            writer.WriteNull("updatedState");
                        }
                    }).ConfigureAwait(false);
                    return;
                }

                default:
                {
                    await SendCallbackErrorAsync(
                        callbackId,
                        Generation,
                        "UNKNOWN_CALLBACK_METHOD",
                        $"Unrecognized host callback method '{method}'.").ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host disconnected or disposed; no reply needed.
        }
        catch (Exception ex)
        {
            await SendCallbackErrorAsync(callbackId, Generation, "CALLBACK_HANDLER_ERROR", ex.Message).ConfigureAwait(false);
        }
    }

    private async Task SendCallbackResultAsync(int callbackId, Action<Utf8JsonWriter> writeResult)
    {
        if (disposed || Volatile.Read(ref disconnectSignaled) != 0)
            return;

        try
        {
            await SendWireMessageAsync(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "callbackResponse");
                writer.WriteNumber("generation", Generation);
                writer.WriteNumber("id", callbackId);
                writer.WriteBoolean("ok", true);
                writer.WritePropertyName("result");
                writer.WriteStartObject();
                writeResult(writer);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors if bridge already exited.
        }
    }

    private async Task SendCallbackErrorAsync(int callbackId, long generation, string code, string message)
    {
        if (disposed || Volatile.Read(ref disconnectSignaled) != 0)
            return;

        try
        {
            await SendWireMessageAsync(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("kind", "callbackResponse");
                writer.WriteNumber("generation", generation);
                writer.WriteNumber("id", callbackId);
                writer.WriteBoolean("ok", false);
                writer.WritePropertyName("error");
                writer.WriteStartObject();
                WriteNullableString(writer, "code", code);
                WriteNullableString(writer, "message", message);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors if bridge already exited.
        }
    }

    private async Task PumpEventsAsync()
    {
        try
        {
            await foreach (var action in eventChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    action();
                }
                catch
                {
                    // Protect event pump from subscriber exceptions.
                }
            }
        }
        catch
        {
            // Channel completed.
        }
    }

    private void SignalDisconnect(string reason, int? exitCode, string? signal)
    {
        if (Interlocked.Exchange(ref disconnectSignaled, 1) != 0)
            return;

        try { sessionCts.Cancel(); } catch { }

        string[] clearedCommands;
        lock (stateLock)
        {
            clearedCommands = [.. registeredCommands];
            registeredCommands.Clear();
            publishedEditors.Clear();
            mirroredDocuments.Clear();
            activeEditorId = null;
        }

        var disconnectException = new ExtensionHostDisconnectedException(Generation, reason, exitCode, signal);
        foreach (var kv in pending)
        {
            if (pending.TryRemove(kv.Key, out var call))
            {
                call.Completion.TrySetException(disconnectException);
            }
        }

        foreach (var kv in activeQuickPicks)
        {
            if (activeQuickPicks.TryRemove(kv.Key, out var qp))
            {
                qp.Fault(disconnectException);
            }
        }

        foreach (var kv in activeInputBoxes)
        {
            if (activeInputBoxes.TryRemove(kv.Key, out var ib))
            {
                ib.Cancel();
            }
        }

        foreach (var kv in activeQuickInputs)
        {
            if (activeQuickInputs.TryRemove(kv.Key, out var qi))
            {
                qi.Handle.MarkDisposed();
                ReleaseQuickInputInteractiveHold(qi);
            }
        }

        var evt = new ExtensionHostDisconnectedEvent(Generation, reason, exitCode, signal, clearedCommands);
        eventChannel.Writer.TryWrite(() => Disconnected?.Invoke(evt));
    }

    private async Task ReadStderrAsync(StreamReader reader)
    {
        try
        {
            var buffer = new char[1024];
            var pendingLine = new StringBuilder(256);
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                var chunk = buffer.AsSpan(0, count);
                lock (stderrLock) stderrBuffer.Append(chunk);

                if (StderrReceived is null)
                    continue;

                for (int i = 0; i < chunk.Length; i++)
                {
                    char ch = chunk[i];
                    if (ch == '\r')
                        continue;
                    if (ch == '\n')
                    {
                        if (pendingLine.Length > 0)
                        {
                            EmitStderrLine(pendingLine.ToString());
                            pendingLine.Clear();
                        }
                    }
                    else if (pendingLine.Length < 4096)
                    {
                        pendingLine.Append(ch);
                    }
                }
            }

            if (pendingLine.Length > 0)
                EmitStderrLine(pendingLine.ToString());
        }
        catch
        {
            // Ignore stream close errors during teardown.
        }
    }

    private void EmitStderrLine(string line)
    {
        try
        {
            StderrReceived?.Invoke(line);
        }
        catch
        {
            // Never allow log subscribers to interrupt stderr draining.
        }
    }

    private string GetStderr()
    {
        lock (stderrLock) return stderrBuffer.ToString();
    }

    private void CleanupProcess()
    {
        var proc = Interlocked.Exchange(ref process, null);
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch
        {
            // Best-effort process cleanup.
        }
        finally
        {
            proc.Dispose();
        }
    }

    private ExtensionWorkspaceEditRequest ParseWorkspaceEditRequest(JsonElement payload)
    {
        var textEdits = new List<ExtensionWorkspaceTextEdit>();
        if (payload.TryGetProperty("textEdits", out var editsEl) && editsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in editsEl.EnumerateArray())
            {
                var uri = new Uri(item.GetProperty("uri").GetString()!);
                var range = ParseRange(item.GetProperty("range"));
                var text = item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                int? versionId = item.TryGetProperty("versionId", out var v) && v.ValueKind == JsonValueKind.Number
                    ? v.GetInt32()
                    : null;
                ExtensionEndOfLine? newEol = item.TryGetProperty("newEol", out var eol) ? ParseEol(eol) : null;
                bool forceMove = item.TryGetProperty("forceMoveMarkers", out var fm) && fm.ValueKind == JsonValueKind.True;
                string? label = item.TryGetProperty("metadataLabel", out var lbl) && lbl.ValueKind == JsonValueKind.String ? lbl.GetString() : null;
                bool needsConfirm = item.TryGetProperty("metadataNeedsConfirmation", out var nc) && nc.ValueKind == JsonValueKind.True;
                textEdits.Add(new ExtensionWorkspaceTextEdit(uri, range, text, versionId, newEol, forceMove, label, needsConfirm));
            }
        }

        var unsupported = new List<ExtensionUnsupportedEditOperation>();
        if (payload.TryGetProperty("unsupportedOperations", out var unsupEl) && unsupEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in unsupEl.EnumerateArray())
            {
                var kind = item.TryGetProperty("kind", out var k) ? k.GetString() ?? "unknown" : "unknown";
                var detail = item.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
                unsupported.Add(new ExtensionUnsupportedEditOperation(kind, detail));
            }
        }

        int? undoRedoGroupId = payload.TryGetProperty("undoRedoGroupId", out var urg) && urg.ValueKind == JsonValueKind.Number
            ? urg.GetInt32()
            : null;
        bool isRefactoring = payload.TryGetProperty("isRefactoring", out var ir) && ir.ValueKind == JsonValueKind.True;
        bool? undoStopBefore = payload.TryGetProperty("undoStopBefore", out var usb) && (usb.ValueKind == JsonValueKind.True || usb.ValueKind == JsonValueKind.False)
            ? usb.GetBoolean()
            : null;
        bool? undoStopAfter = payload.TryGetProperty("undoStopAfter", out var usa) && (usa.ValueKind == JsonValueKind.True || usa.ValueKind == JsonValueKind.False)
            ? usa.GetBoolean()
            : null;

        return new ExtensionWorkspaceEditRequest(
            Generation,
            textEdits,
            unsupported,
            undoRedoGroupId,
            isRefactoring,
            undoStopBefore,
            undoStopAfter);
    }

    private ExtensionTextEditorEditRequest ParseTextEditorEditRequest(JsonElement payload)
    {
        string editorId = payload.GetProperty("editorId").GetString() ?? "";
        var docUri = new Uri(payload.GetProperty("documentUri").GetString()!);
        int versionId = payload.GetProperty("documentVersionId").GetInt32();
        var edits = new List<ExtensionSingleTextEdit>();
        if (payload.TryGetProperty("edits", out var editsEl) && editsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in editsEl.EnumerateArray())
            {
                var range = ParseRange(item.GetProperty("range"));
                var text = item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                bool forceMove = item.TryGetProperty("forceMoveMarkers", out var fm) && fm.ValueKind == JsonValueKind.True;
                edits.Add(new ExtensionSingleTextEdit(range, text, forceMove));
            }
        }

        bool undoStopBefore = payload.TryGetProperty("undoStopBefore", out var usb) && usb.ValueKind == JsonValueKind.True;
        bool undoStopAfter = payload.TryGetProperty("undoStopAfter", out var usa) && usa.ValueKind == JsonValueKind.True;
        ExtensionEndOfLine? setEol = payload.TryGetProperty("setEndOfLine", out var eol) ? ParseEol(eol) : null;

        return new ExtensionTextEditorEditRequest(
            Generation,
            editorId,
            docUri,
            versionId,
            edits,
            undoStopBefore,
            undoStopAfter,
            setEol);
    }

    private ExtensionShowTextDocumentRequest ParseShowTextDocumentRequest(JsonElement payload)
    {
        var uri = new Uri(payload.GetProperty("uri").GetString()!);
        int? viewColumn = payload.TryGetProperty("viewColumn", out var vc) && vc.ValueKind == JsonValueKind.Number
            ? vc.GetInt32()
            : null;
        bool preserveFocus = payload.TryGetProperty("preserveFocus", out var pf) && pf.ValueKind == JsonValueKind.True;
        bool? pinned = payload.TryGetProperty("pinned", out var pin) && (pin.ValueKind == JsonValueKind.True || pin.ValueKind == JsonValueKind.False)
            ? pin.GetBoolean()
            : null;
        TextRange? selection = payload.TryGetProperty("selection", out var sel) && sel.ValueKind == JsonValueKind.Object
            ? ParseRange(sel)
            : null;

        return new ExtensionShowTextDocumentRequest(Generation, uri, viewColumn, preserveFocus, pinned, selection);
    }

    private static TextRange ParseRange(JsonElement el) => new(
        el.GetProperty("startLineNumber").GetInt32(),
        el.GetProperty("startColumn").GetInt32(),
        el.GetProperty("endLineNumber").GetInt32(),
        el.GetProperty("endColumn").GetInt32());

    private static IReadOnlyList<ExtensionSelection> ParseSelections(JsonElement arr)
    {
        var list = new List<ExtensionSelection>();
        if (arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in arr.EnumerateArray())
        {
            list.Add(new ExtensionSelection(
                item.GetProperty("selectionStartLineNumber").GetInt32(),
                item.GetProperty("selectionStartColumn").GetInt32(),
                item.GetProperty("positionLineNumber").GetInt32(),
                item.GetProperty("positionColumn").GetInt32()));
        }
        return list;
    }

    private static ExtensionEndOfLine? ParseEol(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.String)
            return null;
        return el.GetString() switch
        {
            "lf" => ExtensionEndOfLine.LF,
            "crlf" => ExtensionEndOfLine.CRLF,
            _ => null,
        };
    }

    private static void WriteEditorOptions(Utf8JsonWriter writer, ExtensionTextEditorOptions opts)
    {
        writer.WriteStartObject();
        writer.WriteNumber("tabSize", opts.TabSize);
        writer.WriteNumber("indentSize", opts.IndentSize);
        writer.WriteBoolean("insertSpaces", opts.InsertSpaces);
        writer.WriteNumber("cursorStyle", (int)opts.CursorStyle);
        writer.WriteNumber("lineNumbers", (int)opts.LineNumbers);
        writer.WriteEndObject();
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is not null)
            writer.WriteString(propertyName, value);
        else
            writer.WriteNull(propertyName);
    }

    private static void WriteNullableInt32(Utf8JsonWriter writer, string propertyName, int? value)
    {
        if (value.HasValue)
            writer.WriteNumber(propertyName, value.Value);
        else
            writer.WriteNull(propertyName);
    }

    private static void WriteNullableBoolean(Utf8JsonWriter writer, string propertyName, bool? value)
    {
        if (value.HasValue)
            writer.WriteBoolean(propertyName, value.Value);
        else
            writer.WriteNull(propertyName);
    }

    internal static void WriteLinesProperty(Utf8JsonWriter writer, string propertyName, ReadOnlySpan<char> text)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        while (true)
        {
            int nl = text.IndexOf('\n');
            if (nl < 0)
            {
                writer.WriteStringValue(text);
                break;
            }
            var line = text[..nl];
            if (line.Length > 0 && line[^1] == '\r')
                line = line[..^1];
            writer.WriteStringValue(line);
            text = text[(nl + 1)..];
        }
        writer.WriteEndArray();
    }

    private static void WriteStringArrayProperty(Utf8JsonWriter writer, string propertyName, IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            writer.WriteNull(propertyName);
            return;
        }
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is { } item)
                writer.WriteStringValue(item);
            else
                writer.WriteNullValue();
        }
        writer.WriteEndArray();
    }

    private static void WriteIntArrayProperty(Utf8JsonWriter writer, string propertyName, IReadOnlyList<int>? values)
    {
        if (values is null)
        {
            writer.WriteNull(propertyName);
            return;
        }
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        for (int i = 0; i < values.Count; i++)
            writer.WriteNumberValue(values[i]);
        writer.WriteEndArray();
    }

    private static void WriteRange(Utf8JsonWriter writer, TextRange range)
    {
        writer.WriteStartObject();
        writer.WriteNumber("startLineNumber", range.StartLineNumber);
        writer.WriteNumber("startColumn", range.StartColumn);
        writer.WriteNumber("endLineNumber", range.EndLineNumber);
        writer.WriteNumber("endColumn", range.EndColumn);
        writer.WriteEndObject();
    }

    private static void WriteRangesProperty(Utf8JsonWriter writer, string propertyName, IReadOnlyList<TextRange>? ranges)
    {
        if (ranges is null)
        {
            writer.WriteNull(propertyName);
            return;
        }
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        for (int i = 0; i < ranges.Count; i++)
            WriteRange(writer, ranges[i]);
        writer.WriteEndArray();
    }

    private static void WriteSelection(Utf8JsonWriter writer, ExtensionSelection selection)
    {
        writer.WriteStartObject();
        writer.WriteNumber("selectionStartLineNumber", selection.SelectionStartLineNumber);
        writer.WriteNumber("selectionStartColumn", selection.SelectionStartColumn);
        writer.WriteNumber("positionLineNumber", selection.PositionLineNumber);
        writer.WriteNumber("positionColumn", selection.PositionColumn);
        writer.WriteEndObject();
    }

    private static void WriteSelectionsProperty(Utf8JsonWriter writer, string propertyName, IReadOnlyList<ExtensionSelection>? selections)
    {
        if (selections is null)
        {
            writer.WriteNull(propertyName);
            return;
        }
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        for (int i = 0; i < selections.Count; i++)
            WriteSelection(writer, selections[i]);
        writer.WriteEndArray();
    }

    private static void WriteDocumentContentChange(Utf8JsonWriter writer, TextDocumentContentChange change)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("range");
        WriteRange(writer, change.Range);
        writer.WriteNumber("rangeOffset", change.RangeOffset);
        writer.WriteNumber("rangeLength", change.RangeLength);
        WriteNullableString(writer, "text", change.Text);
        writer.WriteEndObject();
    }

    private static void WriteJsonElementDictionary(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement> values)
    {
        writer.WriteStartObject();
        foreach (var kv in values)
        {
            writer.WritePropertyName(kv.Key);
            if (kv.Value.ValueKind == JsonValueKind.Undefined)
                writer.WriteNullValue();
            else
                kv.Value.WriteTo(writer);
        }
        writer.WriteEndObject();
    }

    private static ExtensionQuickPickOptions ParseQuickPickOptions(JsonElement payload)
    {
        if (!payload.TryGetProperty("options", out var opts) || opts.ValueKind != JsonValueKind.Object)
            return new ExtensionQuickPickOptions();

        return new ExtensionQuickPickOptions(
            Title: opts.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
            PlaceHolder: opts.TryGetProperty("placeHolder", out var ph) && ph.ValueKind == JsonValueKind.String ? ph.GetString() : null,
            Prompt: opts.TryGetProperty("prompt", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null,
            MatchOnDescription: opts.TryGetProperty("matchOnDescription", out var md) && md.ValueKind == JsonValueKind.True,
            MatchOnDetail: opts.TryGetProperty("matchOnDetail", out var mdet) && mdet.ValueKind == JsonValueKind.True,
            IgnoreFocusLost: opts.TryGetProperty("ignoreFocusLost", out var ifl) && ifl.ValueKind == JsonValueKind.True,
            CanPickMany: opts.TryGetProperty("canPickMany", out var cpm) && cpm.ValueKind == JsonValueKind.True);
    }

    private static IReadOnlyList<ExtensionQuickPickItem> ParseQuickPickItems(JsonElement payload)
    {
        var list = new List<ExtensionQuickPickItem>();
        if (!payload.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in itemsEl.EnumerateArray())
        {
            bool isSeparator = item.TryGetProperty("isSeparator", out var sep) && sep.ValueKind == JsonValueKind.True;
            int? handle = item.TryGetProperty("handle", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : null;
            string label = item.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
            string? description = item.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            string? detail = item.TryGetProperty("detail", out var det) && det.ValueKind == JsonValueKind.String ? det.GetString() : null;
            bool picked = item.TryGetProperty("picked", out var p) && p.ValueKind == JsonValueKind.True;
            bool alwaysShow = item.TryGetProperty("alwaysShow", out var a) && a.ValueKind == JsonValueKind.True;
            Uri? resourceUri = item.TryGetProperty("resourceUri", out var r) && r.ValueKind == JsonValueKind.String && Uri.TryCreate(r.GetString(), UriKind.Absolute, out var parsed)
                ? parsed
                : null;
            IReadOnlyList<ExtensionQuickInputButton>? buttons = item.TryGetProperty("buttons", out var btnsEl) && btnsEl.ValueKind == JsonValueKind.Array
                ? ParseQuickInputButtons(btnsEl)
                : null;
            list.Add(new ExtensionQuickPickItem(handle, label, isSeparator, description, detail, picked, alwaysShow, resourceUri, buttons));
        }

        return list;
    }

    private static IReadOnlyList<ExtensionQuickInputButton> ParseQuickInputButtons(JsonElement arr)
    {
        if (arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ExtensionQuickInputButton>(arr.GetArrayLength());
        foreach (var btn in arr.EnumerateArray())
        {
            if (btn.ValueKind != JsonValueKind.Object)
                continue;
            int handle = btn.TryGetProperty("handle", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : 0;
            string? tooltip = btn.TryGetProperty("tooltip", out var tt) && tt.ValueKind == JsonValueKind.String ? tt.GetString() : null;
            string? iconId = btn.TryGetProperty("iconId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            string? iconLight = btn.TryGetProperty("iconLightPath", out var il) && il.ValueKind == JsonValueKind.String ? il.GetString() : null;
            string? iconDark = btn.TryGetProperty("iconDarkPath", out var dk) && dk.ValueKind == JsonValueKind.String ? dk.GetString() : null;
            int? location = btn.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Number ? loc.GetInt32() : null;
            bool? toggleChecked = btn.TryGetProperty("toggleChecked", out var tc) && (tc.ValueKind == JsonValueKind.True || tc.ValueKind == JsonValueKind.False)
                ? tc.GetBoolean()
                : null;
            list.Add(new ExtensionQuickInputButton(handle, tooltip, iconId, iconLight, iconDark, location, toggleChecked));
        }
        return list;
    }

    private static ExtensionInputBoxOptions ParseInputBoxOptions(JsonElement payload)
    {
        if (!payload.TryGetProperty("options", out var opts) || opts.ValueKind != JsonValueKind.Object)
            return new ExtensionInputBoxOptions();

        return new ExtensionInputBoxOptions(
            Title: opts.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
            Value: opts.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null,
            ValueSelectionStart: opts.TryGetProperty("valueSelectionStart", out var vs) && vs.ValueKind == JsonValueKind.Number ? vs.GetInt32() : null,
            ValueSelectionEnd: opts.TryGetProperty("valueSelectionEnd", out var ve) && ve.ValueKind == JsonValueKind.Number ? ve.GetInt32() : null,
            Prompt: opts.TryGetProperty("prompt", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null,
            PlaceHolder: opts.TryGetProperty("placeHolder", out var ph) && ph.ValueKind == JsonValueKind.String ? ph.GetString() : null,
            Password: opts.TryGetProperty("password", out var pw) && pw.ValueKind == JsonValueKind.True,
            IgnoreFocusOut: opts.TryGetProperty("ignoreFocusOut", out var ifo) && ifo.ValueKind == JsonValueKind.True,
            HasValidator: opts.TryGetProperty("hasValidator", out var hv) && hv.ValueKind == JsonValueKind.True);
    }

    private ExtensionQuickInputSessionState ParseQuickInputSessionState(JsonElement payload)
    {
        var s = payload.GetProperty("state");
        var changed = new HashSet<string>(StringComparer.Ordinal);
        if (payload.TryGetProperty("changedProperties", out var changedEl) && changedEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in changedEl.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.String && c.GetString() is { } name)
                    changed.Add(name);
            }
        }

        int sessionId = s.GetProperty("sessionId").GetInt32();
        var kind = s.TryGetProperty("kind", out var k) && string.Equals(k.GetString(), "inputBox", StringComparison.Ordinal)
            ? ExtensionQuickInputKind.InputBox
            : ExtensionQuickInputKind.QuickPick;
        long seq = s.TryGetProperty("updateSequence", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt64() : 0;
        bool visible = s.TryGetProperty("visible", out var vis) && vis.ValueKind == JsonValueKind.True;
        bool enabled = !s.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False;
        bool busy = s.TryGetProperty("busy", out var b) && b.ValueKind == JsonValueKind.True;
        bool ignoreFocusOut = !s.TryGetProperty("ignoreFocusOut", out var ifo) || ifo.ValueKind != JsonValueKind.False;
        string? title = s.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        int? step = s.TryGetProperty("step", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt32() : null;
        int? totalSteps = s.TryGetProperty("totalSteps", out var ts) && ts.ValueKind == JsonValueKind.Number ? ts.GetInt32() : null;
        string? value = s.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int? valStart = s.TryGetProperty("valueSelectionStart", out var vs) && vs.ValueKind == JsonValueKind.Number ? vs.GetInt32() : null;
        int? valEnd = s.TryGetProperty("valueSelectionEnd", out var ve) && ve.ValueKind == JsonValueKind.Number ? ve.GetInt32() : null;
        string? placeholder = s.TryGetProperty("placeholder", out var ph) && ph.ValueKind == JsonValueKind.String ? ph.GetString() : null;
        string? prompt = s.TryGetProperty("prompt", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null;
        bool password = s.TryGetProperty("password", out var pw) && pw.ValueKind == JsonValueKind.True;
        string? validationMessage = s.TryGetProperty("validationMessage", out var vm) && vm.ValueKind == JsonValueKind.String ? vm.GetString() : null;
        var validationSeverity = s.TryGetProperty("validationSeverity", out var vsev) && vsev.ValueKind == JsonValueKind.Number
            ? (ExtensionInputBoxValidationSeverity)vsev.GetInt32()
            : ExtensionInputBoxValidationSeverity.Ignore;
        bool canSelectMany = s.TryGetProperty("canSelectMany", out var csm) && csm.ValueKind == JsonValueKind.True;
        bool matchOnDesc = !s.TryGetProperty("matchOnDescription", out var md) || md.ValueKind != JsonValueKind.False;
        bool matchOnDetail = !s.TryGetProperty("matchOnDetail", out var mdet) || mdet.ValueKind != JsonValueKind.False;
        bool sortByLabel = !s.TryGetProperty("sortByLabel", out var sbl) || sbl.ValueKind != JsonValueKind.False;
        bool keepScroll = s.TryGetProperty("keepScrollPosition", out var ksp) && ksp.ValueKind == JsonValueKind.True;
        var buttons = s.TryGetProperty("buttons", out var btns) ? ParseQuickInputButtons(btns) : [];
        var items = ParseQuickPickItems(s);
        var activeHandles = ReadIntArray(s, "activeItemHandles");
        var selectedHandles = ReadIntArray(s, "selectedItemHandles");

        return new ExtensionQuickInputSessionState(
            Generation,
            sessionId,
            kind,
            seq,
            visible,
            enabled,
            busy,
            ignoreFocusOut,
            title,
            step,
            totalSteps,
            value,
            valStart,
            valEnd,
            placeholder,
            prompt,
            password,
            validationMessage,
            validationSeverity,
            canSelectMany,
            matchOnDesc,
            matchOnDetail,
            sortByLabel,
            keepScroll,
            buttons,
            items,
            activeHandles,
            selectedHandles,
            changed);
    }

    private static void WriteConfigurationModel(Utf8JsonWriter writer, ExtensionConfigurationModelData? model)
    {
        writer.WriteStartObject();
        if (model is null)
        {
            writer.WritePropertyName("values");
            writer.WriteStartObject();
            writer.WriteEndObject();
            writer.WritePropertyName("overrides");
            writer.WriteStartArray();
            writer.WriteEndArray();
            writer.WriteEndObject();
            return;
        }

        writer.WritePropertyName("values");
        WriteJsonElementDictionary(writer, model.Values);
        writer.WritePropertyName("overrides");
        writer.WriteStartArray();
        var overrides = model.EffectiveOverrides;
        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            writer.WriteStartObject();
            WriteStringArrayProperty(writer, "identifiers", ov.Identifiers);
            writer.WritePropertyName("values");
            WriteJsonElementDictionary(writer, ov.Values);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteGitStateSnapshot(Utf8JsonWriter writer, ExtensionGitStateSnapshot snapshot)
    {
        writer.WriteStartObject();
        WriteGitStateSnapshotFields(writer, snapshot);
        writer.WriteEndObject();
    }

    private static void WriteGitStateSnapshotFields(Utf8JsonWriter writer, ExtensionGitStateSnapshot snapshot)
    {
        WriteNullableString(writer, "gitPath", snapshot.GitExecutablePath);
        WriteNullableString(writer, "activeRepositoryRoot", snapshot.ActiveRepositoryRoot);
        writer.WritePropertyName("repositories");
        writer.WriteStartArray();
        for (int i = 0; i < snapshot.Repositories.Count; i++)
        {
            var repo = snapshot.Repositories[i];
            writer.WriteStartObject();
            writer.WriteString("rootPath", repo.RootPath);
            WriteNullableString(writer, "branchName", repo.BranchName);
            WriteNullableString(writer, "headOid", repo.HeadOid);
            WriteNullableString(writer, "upstreamBranch", repo.UpstreamBranch);
            writer.WriteNumber("aheadCount", repo.AheadCount);
            writer.WriteNumber("behindCount", repo.BehindCount);
            writer.WriteBoolean("isDetachedHead", repo.IsDetachedHead);
            writer.WriteString("inputBoxValue", repo.InputBoxValue ?? string.Empty);
            WriteGitFileChanges(writer, "indexChanges", repo.IndexChanges);
            WriteGitFileChanges(writer, "workingTreeChanges", repo.WorkingTreeChanges);
            WriteGitFileChanges(writer, "untrackedChanges", repo.UntrackedChanges);
            WriteGitFileChanges(writer, "mergeChanges", repo.MergeChanges);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteGitFileChanges(Utf8JsonWriter writer, string propertyName, IReadOnlyList<ExtensionGitFileChange> changes)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        for (int i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            writer.WriteStartObject();
            writer.WriteString("relativePath", c.RelativePath);
            writer.WriteString("fullPath", c.FullPath);
            WriteNullableString(writer, "originalRelativePath", c.OriginalRelativePath);
            writer.WriteNumber("status", c.Status);
            writer.WriteBoolean("isStaged", c.IsStaged);
            writer.WriteBoolean("isUntracked", c.IsUntracked);
            writer.WriteBoolean("isConflict", c.IsConflict);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteConfigurationSnapshot(Utf8JsonWriter writer, ExtensionConfigurationSnapshot snapshot)
    {
        writer.WriteStartObject();

        if (snapshot.Defaults is not null)
        {
            writer.WritePropertyName("defaults");
            WriteConfigurationModel(writer, snapshot.Defaults);
        }
        else
        {
            writer.WriteNull("defaults");
        }

        if (snapshot.UserLocal is not null)
        {
            writer.WritePropertyName("userLocal");
            WriteConfigurationModel(writer, snapshot.UserLocal);
        }
        else
        {
            writer.WriteNull("userLocal");
        }

        if (snapshot.Workspace is not null)
        {
            writer.WritePropertyName("workspace");
            WriteConfigurationModel(writer, snapshot.Workspace);
        }
        else
        {
            writer.WriteNull("workspace");
        }

        if (snapshot.Folders is { } folders)
        {
            writer.WritePropertyName("folders");
            writer.WriteStartArray();
            for (int i = 0; i < folders.Count; i++)
            {
                var f = folders[i];
                writer.WriteStartObject();
                writer.WriteString("folderUri", f.FolderUri.AbsoluteUri);
                WriteNullableString(writer, "folderName", f.FolderName);
                writer.WritePropertyName("model");
                WriteConfigurationModel(writer, f.Model);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        else
        {
            writer.WriteNull("folders");
        }

        if (snapshot.Application is not null)
        {
            writer.WritePropertyName("application");
            WriteConfigurationModel(writer, snapshot.Application);
        }
        else
        {
            writer.WriteNull("application");
        }

        if (snapshot.Policy is not null)
        {
            writer.WritePropertyName("policy");
            WriteConfigurationModel(writer, snapshot.Policy);
        }
        else
        {
            writer.WriteNull("policy");
        }

        if (snapshot.Scopes is { } scopes)
        {
            writer.WritePropertyName("scopes");
            writer.WriteStartObject();
            foreach (var kv in scopes)
                writer.WriteNumber(kv.Key, (int)kv.Value);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("scopes");
        }

        writer.WriteEndObject();
    }

    private static void WriteConfigurationChange(Utf8JsonWriter writer, ExtensionConfigurationChange change)
    {
        writer.WriteStartObject();
        WriteStringArrayProperty(writer, "keys", change.Keys);
        writer.WritePropertyName("overrides");
        writer.WriteStartArray();
        var overrides = change.EffectiveOverrides;
        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            writer.WriteStartObject();
            WriteNullableString(writer, "languageId", ov.LanguageId);
            WriteStringArrayProperty(writer, "keys", ov.Keys);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static IReadOnlyList<int> ReadIntArray(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<int>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number)
                list.Add(item.GetInt32());
        }
        return list;
    }

    private sealed class ActiveInputBox(
        int instance,
        ExtensionInputBoxSession session,
        CancellationTokenSource cts)
    {
        private readonly Lock cancelLock = new();
        private bool disposed;

        public int Instance { get; } = instance;
        public ExtensionInputBoxSession Session { get; } = session;
        public CancellationToken Token { get; } = cts.Token;

        public void Cancel()
        {
            lock (cancelLock)
            {
                if (!disposed)
                    cts.Cancel();
            }
        }

        public void CompleteAndDispose()
        {
            lock (cancelLock)
            {
                if (disposed) return;
                disposed = true;
                cts.Dispose();
            }
        }
    }

    private sealed class ActiveQuickInput(int sessionId, ExtensionQuickInputSessionHandle handle)
    {
        private readonly Lock gate = new();
        private Task callbackTail = Task.CompletedTask;
        private bool holdingInteractiveUi;

        public int SessionId { get; } = sessionId;
        public ExtensionQuickInputSessionHandle Handle { get; } = handle;

        public bool TryAcquireInteractiveHold()
        {
            lock (gate)
            {
                if (holdingInteractiveUi) return false;
                holdingInteractiveUi = true;
                return true;
            }
        }

        public bool TryReleaseInteractiveHold()
        {
            lock (gate)
            {
                if (!holdingInteractiveUi) return false;
                holdingInteractiveUi = false;
                return true;
            }
        }

        public void Enqueue(Func<Task> step)
        {
            lock (gate)
            {
                var prev = callbackTail;
                callbackTail = RunChainedAsync(prev, step);
            }
        }

        private static async Task RunChainedAsync(Task previous, Func<Task> step)
        {
            try { await previous.ConfigureAwait(false); } catch { }
            await step().ConfigureAwait(false);
        }
    }

    private sealed class ActiveQuickPick(
        int instance,
        ExtensionQuickPickSession session,
        TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>> itemsTcs,
        CancellationTokenSource cts)
    {
        private readonly Lock cancelLock = new();
        private bool disposed;

        public int Instance { get; } = instance;
        public ExtensionQuickPickSession Session { get; } = session;
        public TaskCompletionSource<IReadOnlyList<ExtensionQuickPickItem>> ItemsTcs { get; } = itemsTcs;
        public CancellationToken Token { get; } = cts.Token;

        public void Cancel()
        {
            lock (cancelLock)
            {
                if (!disposed)
                    cts.Cancel();
            }
            ItemsTcs.TrySetCanceled(Token);
        }

        public void Fault(Exception ex)
        {
            ItemsTcs.TrySetException(ex);
            lock (cancelLock)
            {
                if (!disposed)
                    cts.Cancel();
            }
        }

        public void CompleteAndDispose()
        {
            ItemsTcs.TrySetCanceled();
            lock (cancelLock)
            {
                if (disposed) return;
                disposed = true;
                cts.Dispose();
            }
        }
    }

    private sealed class PausableRequestTimeout : IDisposable
    {
        private readonly TimeSpan timeout;
        private readonly Timer timer;
        private readonly Lock gate = new();
        private bool disposed;

        public PausableRequestTimeout(TimeSpan timeout, Action onTimeout)
        {
            this.timeout = timeout;
            timer = new Timer(_ => onTimeout(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Pause()
        {
            lock (gate)
            {
                if (!disposed)
                    timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        public void Resume()
        {
            lock (gate)
            {
                if (!disposed)
                    timer.Change(timeout, Timeout.InfiniteTimeSpan);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                timer.Dispose();
            }
        }
    }

    private static string? ReadOptionalString(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propertyName, out var el)
        && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static double? ReadOptionalDouble(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propertyName, out var el)
        && el.ValueKind == JsonValueKind.Number
        && el.TryGetDouble(out var value)
        && double.IsFinite(value)
            ? value
            : null;

    private static int? ReadOptionalInt32(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propertyName, out var el)
        && el.ValueKind == JsonValueKind.Number
        && el.TryGetInt32(out var value)
            ? value
            : null;

    private static ExtensionStatusBarEntry? ParseStatusBarEntry(JsonElement payload)
    {
        var entryId = ReadOptionalString(payload, "entryId");
        if (string.IsNullOrEmpty(entryId))
            return null;

        var id = ReadOptionalString(payload, "id") ?? entryId;
        var name = ReadOptionalString(payload, "name") ?? string.Empty;
        var text = ReadOptionalString(payload, "text") ?? string.Empty;
        var tooltip = ReadOptionalString(payload, "tooltip");
        var alignment = ReadOptionalInt32(payload, "alignment") == (int)ExtensionStatusBarAlignment.Right
            ? ExtensionStatusBarAlignment.Right
            : ExtensionStatusBarAlignment.Left;
        var priority = ReadOptionalDouble(payload, "priority");
        var commandId = ReadOptionalString(payload, "commandId");
        var commandArgsJson = ReadOptionalString(payload, "commandArgumentsJson");
        var color = ReadOptionalString(payload, "color");
        var backgroundColor = ReadOptionalString(payload, "backgroundColor");
        var extensionId = ReadOptionalString(payload, "extensionId");

        return new ExtensionStatusBarEntry(
            entryId,
            id,
            name,
            text,
            tooltip,
            alignment,
            priority,
            commandId,
            commandArgsJson,
            color,
            backgroundColor,
            extensionId);
    }

    private static ExtensionTreeViewRegistration? ParseTreeViewRegistration(JsonElement payload)
    {
        var treeViewId = ReadOptionalString(payload, "treeViewId");
        if (string.IsNullOrEmpty(treeViewId))
            return null;

        bool showCollapseAll = payload.TryGetProperty("showCollapseAll", out var sca) && sca.ValueKind == JsonValueKind.True;
        bool canSelectMany = payload.TryGetProperty("canSelectMany", out var csm) && csm.ValueKind == JsonValueKind.True;
        var title = ReadOptionalString(payload, "title");
        var description = ReadOptionalString(payload, "description");
        var message = ReadOptionalString(payload, "message");
        var badgeValue = ReadOptionalInt32(payload, "badgeValue");
        var badgeTooltip = ReadOptionalString(payload, "badgeTooltip");

        return new ExtensionTreeViewRegistration(
            treeViewId,
            showCollapseAll,
            canSelectMany,
            title,
            description,
            message,
            badgeValue,
            badgeTooltip);
    }

    private static IReadOnlyList<ExtensionTreeItem> ParseTreeItems(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("items", out var itemsEl)
            || itemsEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<ExtensionTreeItem>(itemsEl.GetArrayLength());
        foreach (var item in itemsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var handle = ReadOptionalString(item, "handle") ?? string.Empty;
            var parentHandle = ReadOptionalString(item, "parentHandle");
            var label = ReadOptionalString(item, "label") ?? string.Empty;
            var description = ReadOptionalString(item, "description");
            var tooltip = ReadOptionalString(item, "tooltip");
            var collapsibleState = ReadOptionalInt32(item, "collapsibleState") ?? 0;
            var contextValue = ReadOptionalString(item, "contextValue");
            var iconId = ReadOptionalString(item, "iconId");
            var commandId = ReadOptionalString(item, "commandId");
            var commandTitle = ReadOptionalString(item, "commandTitle");
            var commandArgsJson = ReadOptionalString(item, "commandArgumentsJson");
            var resourceUri = ReadOptionalString(item, "resourceUri");

            list.Add(new ExtensionTreeItem(
                handle,
                parentHandle,
                label,
                description,
                tooltip,
                collapsibleState,
                contextValue,
                iconId,
                commandId,
                commandTitle,
                commandArgsJson,
                resourceUri));
        }

        return list;
    }

    private static ExtensionMessageRequest ParseMessageRequest(JsonElement payload)
    {
        var rawSeverity = ReadOptionalInt32(payload, "severity") ?? (int)ExtensionMessageSeverity.Info;
        var severity = rawSeverity switch
        {
            (int)ExtensionMessageSeverity.Warning => ExtensionMessageSeverity.Warning,
            (int)ExtensionMessageSeverity.Error => ExtensionMessageSeverity.Error,
            _ => ExtensionMessageSeverity.Info,
        };
        var message = ReadOptionalString(payload, "message") ?? string.Empty;
        var source = ReadOptionalString(payload, "source");
        var detail = ReadOptionalString(payload, "detail");
        bool modal = payload.TryGetProperty("modal", out var m) && m.ValueKind == JsonValueKind.True;

        var actions = new List<ExtensionMessageAction>();
        if (payload.TryGetProperty("actions", out var actionsEl) && actionsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in actionsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                int handle = ReadOptionalInt32(item, "handle") ?? actions.Count;
                string title = ReadOptionalString(item, "title") ?? string.Empty;
                bool isClose = item.TryGetProperty("isCloseAffordance", out var ca) && ca.ValueKind == JsonValueKind.True;
                actions.Add(new ExtensionMessageAction(handle, title, isClose));
            }
        }

        return new ExtensionMessageRequest(severity, message, source, detail, modal, actions);
    }

    private static ExtensionProgressUpdate? ParseProgressUpdate(JsonElement payload)
    {
        var handle = ReadOptionalInt32(payload, "handle");
        if (!handle.HasValue)
            return null;

        var title = ReadOptionalString(payload, "title");
        var message = ReadOptionalString(payload, "message");
        var increment = ReadOptionalDouble(payload, "increment");
        var location = ReadOptionalString(payload, "location");
        bool cancellable = payload.TryGetProperty("cancellable", out var c) && c.ValueKind == JsonValueKind.True;
        bool completed = payload.TryGetProperty("completed", out var done) && done.ValueKind == JsonValueKind.True;

        return new ExtensionProgressUpdate(handle.Value, title, message, increment, location, cancellable, completed);
    }

    private static ExtensionOutputChannelUpdate? ParseOutputChannelUpdate(JsonElement payload)
    {
        var channelId = ReadOptionalString(payload, "channelId");
        var kind = ReadOptionalString(payload, "kind");
        if (string.IsNullOrEmpty(channelId) || string.IsNullOrEmpty(kind))
            return null;

        var label = ReadOptionalString(payload, "label") ?? string.Empty;
        var content = ReadOptionalString(payload, "content");
        return new ExtensionOutputChannelUpdate(channelId, label, kind, content);
    }

    internal static ExtensionDiagnosticsBatch? ParseDiagnosticsBatch(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var owner = ReadOptionalString(payload, "owner");
        if (string.IsNullOrEmpty(owner))
            return null;

        if (!payload.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
            return new ExtensionDiagnosticsBatch(owner, []);

        List<ExtensionDocumentDiagnostics> entries = [with(capacity: entriesEl.GetArrayLength())];
        foreach (var entryEl in entriesEl.EnumerateArray())
        {
            if (entryEl.ValueKind != JsonValueKind.Object)
                continue;

            var uriStr = ReadOptionalString(entryEl, "uri");
            if (string.IsNullOrEmpty(uriStr) || !Uri.TryCreate(uriStr, UriKind.Absolute, out var uri))
                continue;

            IReadOnlyList<ExtensionDiagnosticMarker> markers;
            if (entryEl.TryGetProperty("markers", out var markersEl) && markersEl.ValueKind == JsonValueKind.Array && markersEl.GetArrayLength() > 0)
            {
                List<ExtensionDiagnosticMarker> markerList = [with(capacity: markersEl.GetArrayLength())];
                foreach (var m in markersEl.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object)
                        continue;

                    int rawSeverity = ReadOptionalInt32(m, "severity") ?? (int)ExtensionDiagnosticSeverity.Error;
                    var severity = rawSeverity switch
                    {
                        1 => ExtensionDiagnosticSeverity.Hint,
                        2 => ExtensionDiagnosticSeverity.Info,
                        4 => ExtensionDiagnosticSeverity.Warning,
                        _ => ExtensionDiagnosticSeverity.Error,
                    };
                    string message = ReadOptionalString(m, "message") ?? string.Empty;
                    int startLine = Math.Max(1, ReadOptionalInt32(m, "startLineNumber") ?? 1);
                    int startCol = Math.Max(1, ReadOptionalInt32(m, "startColumn") ?? 1);
                    int endLine = Math.Max(startLine, ReadOptionalInt32(m, "endLineNumber") ?? startLine);
                    int endCol = Math.Max(1, ReadOptionalInt32(m, "endColumn") ?? startCol);
                    string? code = ReadOptionalString(m, "code");
                    string? source = ReadOptionalString(m, "source");
                    string? codeTarget = ReadOptionalString(m, "codeTarget");
                    markerList.Add(new ExtensionDiagnosticMarker(severity, message, startLine, startCol, endLine, endCol, code, source, codeTarget));
                }
                markers = markerList;
            }
            else
            {
                markers = [];
            }

            entries.Add(new ExtensionDocumentDiagnostics(uri, markers));
        }

        return new ExtensionDiagnosticsBatch(owner, entries);
    }

    internal static ExtensionLanguageFeatureRegistration? ParseLanguageFeatureRegistration(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var handle = ReadOptionalInt32(payload, "handle");
        if (!handle.HasValue)
            return null;

        var kindStr = ReadOptionalString(payload, "kind");
        var kind = kindStr switch
        {
            "hover" => ExtensionLanguageFeatureKind.Hover,
            "documentFormatting" => ExtensionLanguageFeatureKind.DocumentFormatting,
            "rangeFormatting" => ExtensionLanguageFeatureKind.RangeFormatting,
            "codeActions" => ExtensionLanguageFeatureKind.CodeActions,
            "completion" => ExtensionLanguageFeatureKind.Completion,
            "definition" => ExtensionLanguageFeatureKind.Definition,
            "codeLens" => ExtensionLanguageFeatureKind.CodeLens,
            "inlayHints" => ExtensionLanguageFeatureKind.InlayHints,
            "documentSemanticTokens" => ExtensionLanguageFeatureKind.DocumentSemanticTokens,
            "documentRangeSemanticTokens" => ExtensionLanguageFeatureKind.DocumentRangeSemanticTokens,
            "references" => ExtensionLanguageFeatureKind.References,
            "typeDefinition" => ExtensionLanguageFeatureKind.TypeDefinition,
            "implementation" => ExtensionLanguageFeatureKind.Implementation,
            "declaration" => ExtensionLanguageFeatureKind.Declaration,
            "documentSymbols" => ExtensionLanguageFeatureKind.DocumentSymbols,
            "signatureHelp" => ExtensionLanguageFeatureKind.SignatureHelp,
            "rename" => ExtensionLanguageFeatureKind.Rename,
            _ => ExtensionLanguageFeatureKind.Other,
        };

        IReadOnlyList<ExtensionDocumentSelectorFilter> selectors;
        if (payload.TryGetProperty("selectors", out var selEl) && selEl.ValueKind == JsonValueKind.Array && selEl.GetArrayLength() > 0)
        {
            List<ExtensionDocumentSelectorFilter> selList = [with(capacity: selEl.GetArrayLength())];
            foreach (var item in selEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                selList.Add(new ExtensionDocumentSelectorFilter(
                    Language: ReadOptionalString(item, "language"),
                    Scheme: ReadOptionalString(item, "scheme"),
                    Pattern: ReadOptionalString(item, "pattern")));
            }
            selectors = selList;
        }
        else
        {
            selectors = [];
        }

        var triggerCharacters = ReadStringArray(payload, "triggerCharacters");
        var displayName = ReadOptionalString(payload, "displayName");
        bool supportsResolve = payload.TryGetProperty("supportsResolve", out var sr) && sr.ValueKind == JsonValueKind.True;

        ExtensionSemanticTokensLegend? semanticTokensLegend = null;
        if (payload.TryGetProperty("semanticTokensLegend", out var legEl) && legEl.ValueKind == JsonValueKind.Object)
        {
            var tokenTypes = ReadStringArray(legEl, "tokenTypes");
            var tokenModifiers = ReadStringArray(legEl, "tokenModifiers");
            if (tokenTypes.Count > 0 || tokenModifiers.Count > 0)
            {
                semanticTokensLegend = new ExtensionSemanticTokensLegend(tokenTypes, tokenModifiers);
            }
        }

        return new ExtensionLanguageFeatureRegistration(
            handle.Value,
            kind,
            selectors,
            triggerCharacters,
            displayName,
            supportsResolve,
            semanticTokensLegend);
    }

    internal static (uint[] Data, string? ResultId) ParseDocumentSemanticTokens(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return ([], null);

        var resultId = ReadOptionalString(payload, "resultId");
        if (!payload.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
            return ([], resultId);

        int len = dataEl.GetArrayLength();
        if (len == 0)
            return ([], resultId);

        var data = new uint[len];
        int i = 0;
        foreach (var el in dataEl.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetUInt32(out var val))
                data[i++] = val;
            else
                return ([], resultId);
        }

        return (data, resultId);
    }

    internal static ExtensionHoverResult? ParseHoverResult(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("hover", out var hoverEl)
            || hoverEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var contents = ReadStringArray(hoverEl, "contents");
        if (contents.Count == 0)
            return null;

        TextRange? range = hoverEl.TryGetProperty("range", out var rangeEl) && rangeEl.ValueKind == JsonValueKind.Object
            ? ParseRange(rangeEl)
            : null;

        return new ExtensionHoverResult(contents, range);
    }

    internal static IReadOnlyList<ExtensionTextEdit> ParseTextEdits(JsonElement payload, string propertyName)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty(propertyName, out var editsEl)
            || editsEl.ValueKind != JsonValueKind.Array
            || editsEl.GetArrayLength() == 0)
        {
            return [];
        }

        List<ExtensionTextEdit> list = [with(capacity: editsEl.GetArrayLength())];
        foreach (var item in editsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            int startLine = ReadOptionalInt32(item, "startLineNumber") ?? 1;
            int startCol = ReadOptionalInt32(item, "startColumn") ?? 1;
            int endLine = ReadOptionalInt32(item, "endLineNumber") ?? startLine;
            int endCol = ReadOptionalInt32(item, "endColumn") ?? startCol;
            string text = ReadOptionalString(item, "text") ?? string.Empty;
            Uri? uri = ReadOptionalString(item, "uri") is { Length: > 0 } uriStr && Uri.TryCreate(uriStr, UriKind.Absolute, out var parsed)
                ? parsed
                : null;
            list.Add(new ExtensionTextEdit(startLine, startCol, endLine, endCol, text, uri));
        }

        return list;
    }

    internal static IReadOnlyList<ExtensionCodeActionItem> ParseCodeActions(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("actions", out var actionsEl)
            || actionsEl.ValueKind != JsonValueKind.Array
            || actionsEl.GetArrayLength() == 0)
        {
            return [];
        }

        List<ExtensionCodeActionItem> list = [with(capacity: actionsEl.GetArrayLength())];
        foreach (var item in actionsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string title = ReadOptionalString(item, "title") ?? string.Empty;
            string? kind = ReadOptionalString(item, "kind");
            bool isPreferred = item.TryGetProperty("isPreferred", out var pref) && pref.ValueKind == JsonValueKind.True;
            string? commandId = ReadOptionalString(item, "commandId");
            string? commandTitle = ReadOptionalString(item, "commandTitle");
            string? commandArgs = ReadOptionalString(item, "commandArgumentsJson");
            string? disabledReason = ReadOptionalString(item, "disabledReason");
            var edits = ParseTextEdits(item, "edits");
            list.Add(new ExtensionCodeActionItem(
                title,
                kind,
                isPreferred,
                commandId,
                commandTitle,
                commandArgs,
                edits.Count > 0 ? edits : null,
                disabledReason));
        }

        return list;
    }

    internal static IReadOnlyList<ExtensionCompletionItem> ParseCompletionItems(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("items", out var itemsEl)
            || itemsEl.ValueKind != JsonValueKind.Array
            || itemsEl.GetArrayLength() == 0)
        {
            return [];
        }

        List<ExtensionCompletionItem> list = [with(capacity: itemsEl.GetArrayLength())];
        foreach (var item in itemsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string label = ReadOptionalString(item, "label") ?? string.Empty;
            int kind = ReadOptionalInt32(item, "kind") ?? 18;
            string? detail = ReadOptionalString(item, "detail");
            string? doc = ReadOptionalString(item, "documentation");
            string? insertText = ReadOptionalString(item, "insertText");
            string? filterText = ReadOptionalString(item, "filterText");
            string? sortText = ReadOptionalString(item, "sortText");
            bool preselect = item.TryGetProperty("preselect", out var pre) && pre.ValueKind == JsonValueKind.True;
            list.Add(new ExtensionCompletionItem(label, kind, detail, doc, insertText, filterText, sortText, preselect));
        }

        return list;
    }

    internal static IReadOnlyList<ExtensionLocationItem> ParseLocations(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("locations", out var locsEl)
            || locsEl.ValueKind != JsonValueKind.Array
            || locsEl.GetArrayLength() == 0)
        {
            return [];
        }

        List<ExtensionLocationItem> list = [with(capacity: locsEl.GetArrayLength())];
        foreach (var item in locsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var uriStr = ReadOptionalString(item, "uri");
            if (string.IsNullOrEmpty(uriStr) || !Uri.TryCreate(uriStr, UriKind.Absolute, out var uri))
                continue;

            int startLine = ReadOptionalInt32(item, "startLineNumber") ?? 1;
            int startCol = ReadOptionalInt32(item, "startColumn") ?? 1;
            int endLine = ReadOptionalInt32(item, "endLineNumber") ?? startLine;
            int endCol = ReadOptionalInt32(item, "endColumn") ?? startCol;
            list.Add(new ExtensionLocationItem(uri, startLine, startCol, endLine, endCol));
        }

        return list;
    }

    internal static IReadOnlyList<ExtensionDocumentSymbolItem> ParseDocumentSymbols(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("symbols", out var symsEl)
            || symsEl.ValueKind != JsonValueKind.Array
            || symsEl.GetArrayLength() == 0)
        {
            return [];
        }

        return ParseDocumentSymbolArray(symsEl, depth: 0);
    }

    private static IReadOnlyList<ExtensionDocumentSymbolItem> ParseDocumentSymbolArray(JsonElement array, int depth)
    {
        if (depth > 24 || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            return [];

        List<ExtensionDocumentSymbolItem> list = [with(capacity: array.GetArrayLength())];
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var name = ReadOptionalString(item, "name");
            if (string.IsNullOrEmpty(name))
                continue;

            var detail = ReadOptionalString(item, "detail") ?? string.Empty;
            int kind = Math.Clamp(ReadOptionalInt32(item, "kind") ?? 13, 1, 26);
            int startLine = Math.Max(1, ReadOptionalInt32(item, "startLineNumber") ?? 1);
            int startCol = Math.Max(1, ReadOptionalInt32(item, "startColumn") ?? 1);
            int endLine = Math.Max(startLine, ReadOptionalInt32(item, "endLineNumber") ?? startLine);
            int endCol = Math.Max(1, ReadOptionalInt32(item, "endColumn") ?? startCol);
            int selStartLine = Math.Max(1, ReadOptionalInt32(item, "selectionStartLineNumber") ?? startLine);
            int selStartCol = Math.Max(1, ReadOptionalInt32(item, "selectionStartColumn") ?? startCol);
            int selEndLine = Math.Max(selStartLine, ReadOptionalInt32(item, "selectionEndLineNumber") ?? endLine);
            int selEndCol = Math.Max(1, ReadOptionalInt32(item, "selectionEndColumn") ?? endCol);

            IReadOnlyList<ExtensionDocumentSymbolItem> children = item.TryGetProperty("children", out var chEl)
                ? ParseDocumentSymbolArray(chEl, depth + 1)
                : [];

            list.Add(new ExtensionDocumentSymbolItem(
                name, detail, kind,
                startLine, startCol, endLine, endCol,
                selStartLine, selStartCol, selEndLine, selEndCol,
                children));
        }
        return list;
    }

    internal static ExtensionSignatureHelpResult? ParseSignatureHelp(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("signatures", out var sigsEl)
            || sigsEl.ValueKind != JsonValueKind.Array
            || sigsEl.GetArrayLength() == 0)
        {
            return null;
        }

        List<ExtensionSignatureInformationItem> sigs = [with(capacity: sigsEl.GetArrayLength())];
        foreach (var item in sigsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var label = ReadOptionalString(item, "label");
            if (string.IsNullOrEmpty(label))
                continue;
            var doc = ReadOptionalString(item, "documentation");
            var parameters = ReadStringArray(item, "parameters");
            sigs.Add(new ExtensionSignatureInformationItem(label, doc, parameters));
        }

        if (sigs.Count == 0)
            return null;

        int activeSig = Math.Max(0, ReadOptionalInt32(payload, "activeSignature") ?? 0);
        int activeParam = Math.Max(0, ReadOptionalInt32(payload, "activeParameter") ?? 0);
        return new ExtensionSignatureHelpResult(sigs, activeSig, activeParam);
    }

    internal static ExtensionPrepareRenameResult? ParsePrepareRename(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        bool resolved = payload.TryGetProperty("resolved", out var resEl) && resEl.ValueKind == JsonValueKind.True;
        if (!resolved)
            return null;

        bool canRename = payload.TryGetProperty("canRename", out var canEl) && canEl.ValueKind == JsonValueKind.True;
        var rejectReason = ReadOptionalString(payload, "rejectReason");
        var placeholder = ReadOptionalString(payload, "placeholder");
        int startLine = ReadOptionalInt32(payload, "startLineNumber") ?? 0;
        int startCol = ReadOptionalInt32(payload, "startColumn") ?? 0;
        int endLine = ReadOptionalInt32(payload, "endLineNumber") ?? startLine;
        int endCol = ReadOptionalInt32(payload, "endColumn") ?? startCol;
        return new ExtensionPrepareRenameResult(canRename, placeholder, rejectReason, startLine, startCol, endLine, endCol);
    }

    internal static ExtensionRenameResult? ParseRenameResult(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var rejectReason = ReadOptionalString(payload, "rejectReason");
        List<ExtensionTextEdit> edits = [];
        if (payload.TryGetProperty("edits", out var editsEl) && editsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var editEl in editsEl.EnumerateArray())
            {
                if (editEl.ValueKind != JsonValueKind.Object)
                    continue;
                var uriStr = ReadOptionalString(editEl, "uri");
                Uri? editUri = !string.IsNullOrEmpty(uriStr) && Uri.TryCreate(uriStr, UriKind.Absolute, out var parsed)
                    ? parsed
                    : null;
                int startLine = Math.Max(1, ReadOptionalInt32(editEl, "startLineNumber") ?? 1);
                int startCol = Math.Max(1, ReadOptionalInt32(editEl, "startColumn") ?? 1);
                int endLine = Math.Max(startLine, ReadOptionalInt32(editEl, "endLineNumber") ?? startLine);
                int endCol = Math.Max(1, ReadOptionalInt32(editEl, "endColumn") ?? startCol);
                var text = ReadOptionalString(editEl, "text") ?? string.Empty;
                edits.Add(new ExtensionTextEdit(startLine, startCol, endLine, endCol, text, editUri));
            }
        }

        if (edits.Count == 0 && string.IsNullOrWhiteSpace(rejectReason))
            return null;

        return new ExtensionRenameResult(edits, rejectReason);
    }

    internal static IReadOnlyList<ExtensionCodeLensItem> ParseCodeLenses(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("lenses", out var lensesEl)
            || lensesEl.ValueKind != JsonValueKind.Array
            || lensesEl.GetArrayLength() == 0)
        {
            return [];
        }

        List<ExtensionCodeLensItem> list = [with(capacity: lensesEl.GetArrayLength())];
        foreach (var item in lensesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            int startLine = ReadOptionalInt32(item, "startLineNumber") ?? 1;
            int startCol = ReadOptionalInt32(item, "startColumn") ?? 1;
            int endLine = ReadOptionalInt32(item, "endLineNumber") ?? startLine;
            int endCol = ReadOptionalInt32(item, "endColumn") ?? startCol;
            string? commandId = ReadOptionalString(item, "commandId");
            string? commandTitle = ReadOptionalString(item, "commandTitle");
            string? commandArgs = ReadOptionalString(item, "commandArgumentsJson");
            list.Add(new ExtensionCodeLensItem(startLine, startCol, endLine, endCol, commandId, commandTitle, commandArgs));
        }

        return list;
    }

    internal static IReadOnlyList<ExtensionInlayHintItem> ParseInlayHints(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("hints", out var hintsEl)
            || hintsEl.ValueKind != JsonValueKind.Array
            || hintsEl.GetArrayLength() == 0)
        {
            return [];
        }

        List<ExtensionInlayHintItem> list = [with(capacity: hintsEl.GetArrayLength())];
        foreach (var item in hintsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            int line = ReadOptionalInt32(item, "lineNumber") ?? 1;
            int col = ReadOptionalInt32(item, "column") ?? 1;
            string label = ReadOptionalString(item, "label") ?? string.Empty;
            int rawKind = ReadOptionalInt32(item, "kind") ?? 0;
            var kind = rawKind switch
            {
                1 => ExtensionInlayHintKind.Type,
                2 => ExtensionInlayHintKind.Parameter,
                _ => ExtensionInlayHintKind.Other,
            };
            string? tooltip = ReadOptionalString(item, "tooltip");
            bool padLeft = item.TryGetProperty("paddingLeft", out var pl) && pl.ValueKind == JsonValueKind.True;
            bool padRight = item.TryGetProperty("paddingRight", out var pr) && pr.ValueKind == JsonValueKind.True;
            list.Add(new ExtensionInlayHintItem(line, col, label, kind, tooltip, padLeft, padRight));
        }

        return list;
    }

    internal static ExtensionDecorationAttachment? ParseDecorationAttachment(JsonElement parent, string propertyName)
    {
        if (parent.ValueKind != JsonValueKind.Object
            || !parent.TryGetProperty(propertyName, out var el)
            || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var contentText = ReadOptionalString(el, "contentText");
        var color = ReadOptionalString(el, "color");
        var bg = ReadOptionalString(el, "backgroundColor");
        var margin = ReadOptionalString(el, "margin");
        if (contentText is null && color is null && bg is null && margin is null)
            return null;

        return new ExtensionDecorationAttachment(contentText, color, bg, margin);
    }

    internal static ExtensionDecorationTypeOptions? ParseDecorationTypeOptions(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var key = ReadOptionalString(payload, "key");
        if (string.IsNullOrEmpty(key))
            return null;

        var color = ReadOptionalString(payload, "color");
        var bg = ReadOptionalString(payload, "backgroundColor");
        bool isWholeLine = payload.TryGetProperty("isWholeLine", out var wl) && wl.ValueKind == JsonValueKind.True;
        var before = ParseDecorationAttachment(payload, "before");
        var after = ParseDecorationAttachment(payload, "after");
        var border = ReadOptionalString(payload, "border");
        var overviewRulerColor = ReadOptionalString(payload, "overviewRulerColor");

        return new ExtensionDecorationTypeOptions(key, color, bg, isWholeLine, before, after, border, overviewRulerColor);
    }

    internal static ExtensionEditorDecorationsEvent? ParseEditorDecorationsEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var editorId = ReadOptionalString(payload, "editorId") ?? string.Empty;
        var docUriStr = ReadOptionalString(payload, "documentUri");
        var decorationKey = ReadOptionalString(payload, "decorationKey");
        if (string.IsNullOrEmpty(docUriStr)
            || string.IsNullOrEmpty(decorationKey)
            || !Uri.TryCreate(docUriStr, UriKind.Absolute, out var docUri))
        {
            return null;
        }

        IReadOnlyList<ExtensionDecorationRange> ranges;
        if (payload.TryGetProperty("ranges", out var rangesEl) && rangesEl.ValueKind == JsonValueKind.Array && rangesEl.GetArrayLength() > 0)
        {
            List<ExtensionDecorationRange> rangeList = [with(capacity: rangesEl.GetArrayLength())];
            foreach (var r in rangesEl.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object)
                    continue;

                int startLine = ReadOptionalInt32(r, "startLineNumber") ?? 1;
                int startCol = ReadOptionalInt32(r, "startColumn") ?? 1;
                int endLine = ReadOptionalInt32(r, "endLineNumber") ?? startLine;
                int endCol = ReadOptionalInt32(r, "endColumn") ?? startCol;
                string? hoverMessage = ReadOptionalString(r, "hoverMessage");
                var before = ParseDecorationAttachment(r, "before");
                var after = ParseDecorationAttachment(r, "after");
                rangeList.Add(new ExtensionDecorationRange(startLine, startCol, endLine, endCol, hoverMessage, before, after));
            }
            ranges = rangeList;
        }
        else
        {
            ranges = [];
        }

        return new ExtensionEditorDecorationsEvent(editorId, docUri, decorationKey, ranges);
    }

    internal static ExtensionTerminalCreatedEvent? ParseTerminalCreatedEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var id = ReadOptionalString(payload, "id");
        if (string.IsNullOrEmpty(id))
            return null;

        var name = ReadOptionalString(payload, "name") ?? string.Empty;
        var cwd = ReadOptionalString(payload, "cwd");
        var shellPath = ReadOptionalString(payload, "shellPath");

        IReadOnlyList<string>? shellArgs = null;
        if (payload.TryGetProperty("shellArgs", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
        {
            List<string> argsList = [with(capacity: argsEl.GetArrayLength())];
            foreach (var item in argsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                    argsList.Add(s);
            }
            shellArgs = argsList;
        }

        IReadOnlyDictionary<string, string?>? env = null;
        if (payload.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
        {
            Dictionary<string, string?> envMap = [with(StringComparer.Ordinal)];
            foreach (var prop in envEl.EnumerateObject())
            {
                envMap[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
            }
            env = envMap;
        }

        return new ExtensionTerminalCreatedEvent(id, name, cwd, shellPath, shellArgs, env);
    }

    internal static ExtensionTerminalSendTextEvent? ParseTerminalSendTextEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var id = ReadOptionalString(payload, "id");
        if (string.IsNullOrEmpty(id))
            return null;

        var text = ReadOptionalString(payload, "text") ?? string.Empty;
        bool addNewLine = !payload.TryGetProperty("addNewLine", out var nl) || nl.ValueKind != JsonValueKind.False;
        return new ExtensionTerminalSendTextEvent(id, text, addNewLine);
    }

    internal static ExtensionTerminalShowEvent? ParseTerminalShowEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var id = ReadOptionalString(payload, "id");
        if (string.IsNullOrEmpty(id))
            return null;

        bool preserveFocus = payload.TryGetProperty("preserveFocus", out var pf) && pf.ValueKind == JsonValueKind.True;
        return new ExtensionTerminalShowEvent(id, preserveFocus);
    }

    internal static ExtensionTestControllerRegistration? ParseTestControllerRegistration(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var controllerId = ReadOptionalString(payload, "controllerId");
        if (string.IsNullOrEmpty(controllerId))
            return null;

        var label = ReadOptionalString(payload, "label") ?? controllerId;
        bool canRefresh = payload.TryGetProperty("canRefresh", out var cr) && cr.ValueKind == JsonValueKind.True;
        return new ExtensionTestControllerRegistration(controllerId, label, canRefresh);
    }

    internal static ExtensionTestRunProfile? ParseTestRunProfile(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var controllerId = ReadOptionalString(payload, "controllerId");
        var profileId = ReadOptionalInt32(payload, "profileId");
        if (string.IsNullOrEmpty(controllerId) || !profileId.HasValue)
            return null;

        var label = ReadOptionalString(payload, "label") ?? string.Empty;
        int rawKind = ReadOptionalInt32(payload, "kind") ?? (int)ExtensionTestRunProfileKind.Run;
        var kind = rawKind switch
        {
            2 => ExtensionTestRunProfileKind.Debug,
            3 => ExtensionTestRunProfileKind.Coverage,
            _ => ExtensionTestRunProfileKind.Run,
        };
        bool isDefault = payload.TryGetProperty("isDefault", out var def) && def.ValueKind == JsonValueKind.True;
        var tag = ReadOptionalString(payload, "tag");
        bool supportsContinuous = payload.TryGetProperty("supportsContinuousRun", out var cont) && cont.ValueKind == JsonValueKind.True;

        return new ExtensionTestRunProfile(controllerId, profileId.Value, label, kind, isDefault, tag, supportsContinuous);
    }

    internal static ExtensionTestItemsChangedEvent? ParseTestItemsChangedEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var controllerId = ReadOptionalString(payload, "controllerId");
        if (string.IsNullOrEmpty(controllerId))
            return null;

        IReadOnlyList<ExtensionTestItemData> addedOrUpdated;
        if (payload.TryGetProperty("addedOrUpdated", out var itemsEl)
            && itemsEl.ValueKind == JsonValueKind.Array
            && itemsEl.GetArrayLength() > 0)
        {
            List<ExtensionTestItemData> list = [with(capacity: itemsEl.GetArrayLength())];
            foreach (var item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var id = ReadOptionalString(item, "id");
                if (string.IsNullOrEmpty(id))
                    continue;
                var localId = ReadOptionalString(item, "localId") ?? id;
                var label = ReadOptionalString(item, "label") ?? localId;
                var parentId = ReadOptionalString(item, "parentId");
                Uri? uri = ReadOptionalString(item, "uri") is { Length: > 0 } uriStr && Uri.TryCreate(uriStr, UriKind.Absolute, out var parsed)
                    ? parsed
                    : null;
                TextRange? range = item.TryGetProperty("range", out var rangeEl) && rangeEl.ValueKind == JsonValueKind.Object
                    ? ParseRange(rangeEl)
                    : null;
                var description = ReadOptionalString(item, "description");
                bool busy = item.TryGetProperty("busy", out var b) && b.ValueKind == JsonValueKind.True;
                var error = ReadOptionalString(item, "error");
                var sortText = ReadOptionalString(item, "sortText");
                var tags = ReadStringArray(item, "tags");
                list.Add(new ExtensionTestItemData(
                    id,
                    controllerId,
                    localId,
                    label,
                    parentId,
                    uri,
                    range,
                    description,
                    busy,
                    error,
                    sortText,
                    tags.Count > 0 ? tags : null));
            }
            addedOrUpdated = list;
        }
        else
        {
            addedOrUpdated = [];
        }

        var removedIds = ReadStringArray(payload, "removedIds");
        return new ExtensionTestItemsChangedEvent(controllerId, addedOrUpdated, removedIds);
    }

    internal static ExtensionTestRunStartedEvent? ParseTestRunStartedEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var runId = ReadOptionalString(payload, "runId");
        var controllerId = ReadOptionalString(payload, "controllerId");
        if (string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(controllerId))
            return null;

        var profileId = ReadOptionalInt32(payload, "profileId");
        var includeIds = ReadStringArray(payload, "includeIds");
        var excludeIds = ReadStringArray(payload, "excludeIds");
        return new ExtensionTestRunStartedEvent(runId, controllerId, profileId, includeIds, excludeIds);
    }

    internal static ExtensionTestStateUpdatedEvent? ParseTestStateUpdatedEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var runId = ReadOptionalString(payload, "runId") ?? string.Empty;
        var taskId = ReadOptionalString(payload, "taskId") ?? string.Empty;
        var testId = ReadOptionalString(payload, "testId");
        if (string.IsNullOrEmpty(testId))
            return null;

        int rawState = ReadOptionalInt32(payload, "state") ?? 0;
        var state = rawState is >= 0 and <= 6
            ? (ExtensionTestResultState)rawState
            : ExtensionTestResultState.Unset;
        var duration = ReadOptionalDouble(payload, "duration");
        var message = ReadOptionalString(payload, "message");
        return new ExtensionTestStateUpdatedEvent(runId, taskId, testId, state, duration, message);
    }

    internal static ExtensionTestRunOutputEvent? ParseTestRunOutputEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var runId = ReadOptionalString(payload, "runId") ?? string.Empty;
        var taskId = ReadOptionalString(payload, "taskId") ?? string.Empty;
        var output = ReadOptionalString(payload, "output") ?? string.Empty;
        var testId = ReadOptionalString(payload, "testId");
        Uri? locationUri = ReadOptionalString(payload, "locationUri") is { Length: > 0 } uriStr && Uri.TryCreate(uriStr, UriKind.Absolute, out var parsed)
            ? parsed
            : null;
        TextRange? locationRange = payload.TryGetProperty("locationRange", out var rangeEl) && rangeEl.ValueKind == JsonValueKind.Object
            ? ParseRange(rangeEl)
            : null;
        return new ExtensionTestRunOutputEvent(runId, taskId, output, testId, locationUri, locationRange);
    }

    internal static ExtensionTestRunFinishedEvent? ParseTestRunFinishedEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        var runId = ReadOptionalString(payload, "runId");
        if (string.IsNullOrEmpty(runId))
            return null;

        var controllerId = ReadOptionalString(payload, "controllerId");
        var errors = ReadStringArray(payload, "errors");
        return new ExtensionTestRunFinishedEvent(runId, controllerId, errors.Count > 0 ? errors : null);
    }

    internal static ExtensionTestRunResult ParseTestRunResult(JsonElement payload, string fallbackControllerId, int fallbackProfileId)
    {
        var runId = ReadOptionalString(payload, "runId") ?? string.Empty;
        var controllerId = ReadOptionalString(payload, "controllerId") ?? fallbackControllerId;
        var profileId = ReadOptionalInt32(payload, "profileId") ?? fallbackProfileId;
        var errors = ReadStringArray(payload, "errors");
        return new ExtensionTestRunResult(runId, controllerId, profileId, errors);
    }

    internal static ExtensionDebugStartRequestedEvent? ParseDebugStartRequestedEvent(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        Uri? folderUri = ReadOptionalString(payload, "folderUri") is { Length: > 0 } uriStr && Uri.TryCreate(uriStr, UriKind.Absolute, out var parsed)
            ? parsed
            : null;
        var name = ReadOptionalString(payload, "name");
        var configJson = ReadOptionalString(payload, "configJson");
        return new ExtensionDebugStartRequestedEvent(folderUri, name, configJson);
    }

    private static ExtensionLanguageServerRequest ParseLanguageServerRequest(JsonElement payload)
    {
        static string? Str(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        Dictionary<string, string>? environment = null;
        if (payload.TryGetProperty("env", out var envElement) && envElement.ValueKind == JsonValueKind.Object)
        {
            environment = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in envElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                    environment[property.Name] = property.Value.GetString()!;
            }
        }

        string? initOptions = payload.TryGetProperty("initializationOptions", out var init) &&
                              init.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? init.GetRawText()
            : null;

        return new ExtensionLanguageServerRequest(
            Id: Str(payload, "id") ?? string.Empty,
            Languages: ReadStringArray(payload, "languages"),
            Command: Str(payload, "command") ?? string.Empty,
            Args: ReadStringArray(payload, "args"),
            Environment: environment,
            InitializationOptionsJson: initOptions,
            RootMarkers: payload.TryGetProperty("rootMarkers", out _) ? ReadStringArray(payload, "rootMarkers") : null);
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.GetString() is { } str) list.Add(str);
        }
        return list;
    }
}

public sealed class WorkingCopyDocumentMirror : IAsyncDisposable
{
    private readonly IExtensionHostDocumentBridge bridge;
    private readonly WorkingCopy document;
    private readonly Uri uri;
    private readonly bool autoSubscribed;
    private readonly Lock stateLock = new();
    private readonly TaskCompletionSource openGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AsyncLocal<ExtensionTextDocumentChangeReason> scopedChangeReason = new();
    private Task queueTail;
    private bool snapshotCaptured;
    private bool openSucceeded;
    private int lastSyncedVersion;
    private int lastConfirmedVersion;
    private string lastSyncedText = "";
    private Exception? fault;
    private bool disposed;

    private WorkingCopyDocumentMirror(IExtensionHostDocumentBridge bridge, WorkingCopy document, Uri uri, bool autoSubscribed)
    {
        this.bridge = bridge;
        this.document = document;
        this.uri = uri;
        this.autoSubscribed = autoSubscribed;
        queueTail = openGate.Task;
    }

    public Uri Uri => uri;

    public int LastSyncedVersion
    {
        get { lock (stateLock) return lastSyncedVersion; }
    }

    public int LastConfirmedVersion
    {
        get { lock (stateLock) return lastConfirmedVersion; }
    }

    public Exception? Fault
    {
        get { lock (stateLock) return fault; }
    }

    public event Action<Exception>? SyncFailed;

    /// <summary>
    /// Opens a host mirror for the WorkingCopy.
    /// Pass autoSubscribe: false when the desktop workbench forwards Arc ContentChanged directly via
    /// NotifyDocumentChanged / NotifyDocumentSaved to avoid duplicate subscriptions while preserving Undo/Redo reason.
    /// </summary>
    public static async Task<WorkingCopyDocumentMirror> OpenAsync(
        IExtensionHostDocumentBridge bridge,
        WorkingCopy document,
        string languageId = "plaintext",
        CancellationToken cancellation = default,
        bool autoSubscribe = true)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(document);

        var uri = new Uri(Path.GetFullPath(document.Path));
        var mirror = new WorkingCopyDocumentMirror(bridge, document, uri, autoSubscribe);

        if (autoSubscribe)
        {
            // Subscribe before capturing the atomic snapshot; all events wait behind openGate
            // so SyncDocumentOpenAsync always reaches the host first.
            document.Changed += mirror.OnDocumentChanged;
            document.DidSave += mirror.OnDocumentSaved;
        }

        WorkingCopySnapshot snapshot;
        try
        {
            snapshot = document.CaptureSnapshot();
            lock (mirror.stateLock)
            {
                mirror.lastSyncedVersion = snapshot.Version;
                mirror.lastSyncedText = snapshot.Text;
                mirror.snapshotCaptured = true;
            }

            await bridge.SyncDocumentOpenAsync(
                uri,
                languageId,
                snapshot.Version,
                snapshot.Text,
                "\n",
                snapshot.Dirty,
                cancellation: cancellation).ConfigureAwait(false);

            lock (mirror.stateLock)
            {
                mirror.lastConfirmedVersion = snapshot.Version;
                mirror.openSucceeded = true;
            }
            mirror.openGate.TrySetResult();
            return mirror;
        }
        catch (Exception ex)
        {
            if (autoSubscribe)
            {
                document.Changed -= mirror.OnDocumentChanged;
                document.DidSave -= mirror.OnDocumentSaved;
            }
            lock (mirror.stateLock)
            {
                mirror.disposed = true;
                mirror.fault ??= ex;
            }
            mirror.openGate.TrySetResult();
            throw;
        }
    }

    /// <summary>
    /// Attaches an Undo/Redo reason to synchronous WorkingCopy.Edit(...) calls when autoSubscribe is enabled.
    /// </summary>
    public IDisposable EnterChangeReason(ExtensionTextDocumentChangeReason reason)
    {
        var previous = scopedChangeReason.Value;
        scopedChangeReason.Value = reason;
        return new ReasonScope(this, previous);
    }

    /// <summary>
    /// Pushes a document change with explicit Undo/Redo reason (e.g. forwarded from Arc EditorDocument.ContentChanged
    /// when autoSubscribe: false). Computes the minimal UTF-16 delta from the previous mirrored snapshot.
    /// </summary>
    public void NotifyDocumentChanged(
        string currentText,
        int version,
        bool isDirty,
        ExtensionTextDocumentChangeReason reason = ExtensionTextDocumentChangeReason.None)
    {
        ArgumentNullException.ThrowIfNull(currentText);
        Enqueue(async () =>
        {
            TextDocumentContentChange edit;
            lock (stateLock)
            {
                if (version <= lastSyncedVersion) return;
                edit = TextDeltaCalculator.ComputeSingleEdit(lastSyncedText, currentText);
                lastSyncedText = currentText;
                lastSyncedVersion = version;
            }
            await bridge.SyncDocumentChangeAsync(
                uri,
                version,
                [edit],
                "\n",
                isDirty,
                isUndoing: reason == ExtensionTextDocumentChangeReason.Undo,
                isRedoing: reason == ExtensionTextDocumentChangeReason.Redo).ConfigureAwait(false);
            lock (stateLock)
            {
                if (version > lastConfirmedVersion)
                    lastConfirmedVersion = version;
            }
        });
    }

    /// <summary>
    /// Pushes a document change with caller-supplied 1-based UTF-16 deltas and explicit Undo/Redo reason.
    /// </summary>
    public void NotifyDocumentChanged(
        string currentText,
        int version,
        IReadOnlyList<TextDocumentContentChange> changes,
        bool isDirty,
        ExtensionTextDocumentChangeReason reason = ExtensionTextDocumentChangeReason.None)
    {
        ArgumentNullException.ThrowIfNull(currentText);
        ArgumentNullException.ThrowIfNull(changes);
        Enqueue(async () =>
        {
            lock (stateLock)
            {
                if (version <= lastSyncedVersion) return;
                lastSyncedText = currentText;
                lastSyncedVersion = version;
            }
            await bridge.SyncDocumentChangeAsync(
                uri,
                version,
                changes,
                "\n",
                isDirty,
                isUndoing: reason == ExtensionTextDocumentChangeReason.Undo,
                isRedoing: reason == ExtensionTextDocumentChangeReason.Redo).ConfigureAwait(false);
            lock (stateLock)
            {
                if (version > lastConfirmedVersion)
                    lastConfirmedVersion = version;
            }
        });
    }

    public void NotifyDocumentChanged(
        WorkingCopyChange change,
        ExtensionTextDocumentChangeReason reason = ExtensionTextDocumentChangeReason.None)
    {
        ArgumentNullException.ThrowIfNull(change);
        NotifyDocumentChanged(change.CurrentText, change.Version, change.Dirty, reason);
    }

    public void NotifyDocumentSaved(bool isDirty)
    {
        lock (stateLock)
        {
            if (!snapshotCaptured) return;
        }
        Enqueue(() => bridge.SyncDocumentSavedAsync(uri, isDirty));
    }

    public async Task FlushAsync(CancellationToken cancellation = default)
    {
        Task tail;
        lock (stateLock) tail = queueTail;
        await tail.WaitAsync(cancellation).ConfigureAwait(false);

        Exception? captured;
        lock (stateLock) captured = fault;
        if (captured is not null)
            ExceptionDispatchInfo.Capture(captured).Throw();
    }

    /// <summary>
    /// Forces a full-content synchronization snapshot to the host (for resyncing after stale rejection).
    /// </summary>
    public async Task ResyncAsync(CancellationToken cancellation = default)
    {
        Task step;
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var previous = queueTail;
            step = RunStepAsync(previous, async () =>
            {
                var snapshot = document.CaptureSnapshot();
                TextDocumentContentChange fullReplace;
                lock (stateLock)
                {
                    var (endLine, endCol) = TextDeltaCalculator.OffsetToLineColumn(lastSyncedText, lastSyncedText.Length);
                    fullReplace = new TextDocumentContentChange(
                        new TextRange(1, 1, endLine, endCol),
                        0,
                        lastSyncedText.Length,
                        snapshot.Text);
                    lastSyncedText = snapshot.Text;
                    lastSyncedVersion = snapshot.Version;
                }

                if (bridge is ExtensionHostClient client)
                {
                    await client.SyncDocumentChangeAsync(
                        uri,
                        snapshot.Version,
                        [fullReplace],
                        "\n",
                        snapshot.Dirty,
                        isUndoing: false,
                        isRedoing: false,
                        isFlush: true,
                        isEolChange: false,
                        cancellation: cancellation).ConfigureAwait(false);
                }
                else
                {
                    await bridge.SyncDocumentChangeAsync(
                        uri,
                        snapshot.Version,
                        [fullReplace],
                        "\n",
                        snapshot.Dirty,
                        cancellation: cancellation).ConfigureAwait(false);
                }

                lock (stateLock)
                {
                    lastConfirmedVersion = snapshot.Version;
                }
            });
            queueTail = step;
        }

        await step.WaitAsync(cancellation).ConfigureAwait(false);
        Exception? captured;
        lock (stateLock) captured = fault;
        if (captured is not null)
            ExceptionDispatchInfo.Capture(captured).Throw();
    }

    private void OnDocumentChanged(WorkingCopyChange change)
    {
        var reason = scopedChangeReason.Value;
        NotifyDocumentChanged(change.CurrentText, change.Version, change.Dirty, reason);
    }

    private void OnDocumentSaved(WorkingCopySave save)
    {
        NotifyDocumentSaved(save.Dirty);
    }

    private sealed class ReasonScope(WorkingCopyDocumentMirror owner, ExtensionTextDocumentChangeReason previous) : IDisposable
    {
        private bool restored;
        public void Dispose()
        {
            if (restored) return;
            restored = true;
            owner.scopedChangeReason.Value = previous;
        }
    }

    private void Enqueue(Func<Task> action)
    {
        lock (stateLock)
        {
            if (disposed) return;
            var previous = queueTail;
            queueTail = RunStepAsync(previous, action);
        }
    }

    private async Task RunStepAsync(Task previous, Func<Task> action)
    {
        await previous.ConfigureAwait(false);
        lock (stateLock)
        {
            if (disposed || fault is not null) return;
        }

        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bool isFirstFault;
            lock (stateLock)
            {
                isFirstFault = fault is null;
                fault ??= ex;
            }
            if (isFirstFault) SyncFailed?.Invoke(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task tail;
        bool shouldClose;
        lock (stateLock)
        {
            if (disposed) return;
            disposed = true;
            tail = queueTail;
            shouldClose = openSucceeded;
        }

        if (autoSubscribed)
        {
            document.Changed -= OnDocumentChanged;
            document.DidSave -= OnDocumentSaved;
        }

        await tail.ConfigureAwait(false);

        Exception? closeError = null;
        if (shouldClose)
        {
            try
            {
                await bridge.SyncDocumentCloseAsync(uri).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                closeError = ex;
            }
        }

        Exception? syncFault;
        lock (stateLock) syncFault = fault;

        if (syncFault is not null && closeError is not null)
            throw new AggregateException("WorkingCopyDocumentMirror encountered sync and close failures.", syncFault, closeError);
        if (syncFault is not null)
            ExceptionDispatchInfo.Capture(syncFault).Throw();
        if (closeError is not null)
            ExceptionDispatchInfo.Capture(closeError).Throw();
    }
}
