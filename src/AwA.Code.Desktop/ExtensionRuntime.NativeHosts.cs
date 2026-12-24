using System.Text.Json;
using AwA.Code.Core;
using AwA.Code.Core.Extensions;

namespace AwA.Code.Desktop;

/// <summary>
/// Native (C# NativeAOT) extension hosts: one process per extension, speaking Protocol v2 over stdio.
/// They live next to the single Node host (<see cref="activeHost"/>) and never share its generation, so
/// stopping or restarting one host never disturbs the other ones.
/// </summary>
internal sealed partial class ExtensionRuntime
{
    internal const string NativeHostsEnabledSettingKey = "extensions.native.enabled";
    internal const string PreferredHostSettingKey = "extensions.preferredHost";

    private const int NativeCrashLimit = 3;
    private static readonly TimeSpan NativeCrashWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NativeStartupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NativeDevelopmentStartupTimeout = TimeSpan.FromSeconds(120);

    private readonly SemaphoreSlim nativeLifecycleGate = new(1, 1);
    private readonly Lock nativeHostsLock = new();
    private readonly Dictionary<string, HostSession> nativeHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTimeOffset>> nativeCrashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> nativeFaults = new(StringComparer.OrdinalIgnoreCase);

    private sealed record NativeDevelopmentOverride(string ExtensionId, string Directory, string Command, IReadOnlyList<string> Arguments);
    private NativeDevelopmentOverride? nativeDevOverride;
    private bool nativeDevOverrideResolved;

    /// <summary>Extension ids currently running in a live native host.</summary>
    public IReadOnlyList<string> RunningNativeExtensions
    {
        get
        {
            lock (nativeHostsLock)
                return nativeHosts.Where(static kv => IsLiveSessionUnlocked(kv.Value)).Select(static kv => kv.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    internal bool IsNativeExtensionFaulted(string extensionId, out string? reason)
    {
        lock (nativeHostsLock)
            return nativeFaults.TryGetValue(extensionId, out reason);
    }

    /// <summary>An explicit (re-)trust re-pins the native executable and gives a faulted extension a fresh start.</summary>
    private void ClearNativeFault(string extensionId)
    {
        lock (nativeHostsLock)
        {
            nativeFaults.Remove(extensionId);
            nativeCrashes.Remove(extensionId);
        }
    }

    /// <summary>
    /// Host selection. Native-only extensions always use the native host; dual-entry extensions default to it
    /// unless <c>extensions.native.enabled</c> is false or <c>extensions.preferredHost[id]</c> is <c>"node"</c>.
    /// </summary>
    internal bool ShouldRunInNativeHost(InstalledExtensionDescriptor ext)
    {
        if (!ext.CanActivateInNativeHost)
            return false;
        if (!ext.HasNodeMainEntry)
            return true;

        var config = owner.ConfigurationSnapshot;
        if (!config.Get(NativeHostsEnabledSettingKey, fallback: true))
            return false;

        if (config.TryGetRaw(PreferredHostSettingKey, out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in map.EnumerateObject())
            {
                if (string.Equals(prop.Name, ext.ExtensionId, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    return !string.Equals(prop.Value.GetString(), "node", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return true;
    }

    private bool IsNativeCandidate(InstalledExtensionDescriptor ext) =>
        ext.IsEnabled && IsTrusted(ext) && ShouldRunInNativeHost(ext) &&
        (owner.IsWorkspaceTrusted || !ext.Manifest.Views.Any(static v => v.Kind == ExtensionViewKind.Webview));

    private static bool IsLiveSessionUnlocked(HostSession session) =>
        !session.Stopping && session.Client.IsConnected;

    private bool IsLiveNativeSession(HostSession host)
    {
        if (host.Kind != ExtensionHostKind.Native || host.NativeExtensionId is null)
            return false;
        lock (nativeHostsLock)
            return nativeHosts.TryGetValue(host.NativeExtensionId, out var current) && ReferenceEquals(current, host);
    }

    private static string ComputeNativeSignature(InstalledExtensionDescriptor ext, NativeDevelopmentOverride? dev) =>
        $"{ext.ExtensionId.ToLowerInvariant()}@{ext.PackageSha256.ToLowerInvariant()}@{Path.GetFullPath(ext.EntryDirectory)}@{ext.ResolvedNativeEntryPath}" +
        (dev is null ? "" : $"@dev:{dev.Directory}");

    /// <summary>Owning extension of <paramref name="commandId"/> when that extension runs in the native host.</summary>
    private InstalledExtensionDescriptor? ResolveNativeCommandOwner(
        ExtensionCatalogSnapshot snapshot,
        string commandId,
        ExtensionCommandBinding? expectedBinding)
    {
        if (expectedBinding is { IsDynamicHost: false })
        {
            var bound = snapshot.FindExtension(expectedBinding.OwnerId);
            return bound is not null && IsNativeCandidate(bound) ? bound : null;
        }

        var contributed = snapshot.AvailableCommands
            .FirstOrDefault(c => string.Equals(c.CommandId, commandId, StringComparison.Ordinal));
        if (contributed is not null)
        {
            var ext = snapshot.FindExtension(contributed.ExtensionId);
            return ext is not null && IsNativeCandidate(ext) ? ext : null;
        }

        // Commands registered at runtime by a live native host (not declared in contributes.commands).
        lock (nativeHostsLock)
        {
            foreach (var (id, session) in nativeHosts)
            {
                if (!IsLiveSessionUnlocked(session))
                    continue;
                bool present;
                lock (session.StateLock)
                    present = session.DynamicCommands.Contains(commandId);
                if (present)
                    return snapshot.FindExtension(id);
            }
        }

        return null;
    }

    private async Task<ExtensionCommandResult> ExecuteNativeCommandAsync(
        InstalledExtensionDescriptor ext,
        string commandId,
        object?[]? args,
        CancellationToken cancellation)
    {
        var host = await EnsureNativeHostStartedAsync(ext, "onCommand:" + commandId, cancellation).ConfigureAwait(false);
        if (host.DocumentSync != "none")
        {
            // Commands read activeTextEditor/selection: publish pending workbench state first.
            await SyncWorkbenchStateAsync(host, cancellation).ConfigureAwait(false);
            await FlushHostSyncAsync(host, cancellation).ConfigureAwait(false);
        }
        try
        {
            // The SDK activates lazily on onCommand:<id> when the command is not registered yet.
            var result = await host.Client.ExecuteCommandAsync(commandId, args, cancellation).ConfigureAwait(false);
            host.Activated = true;
            owner.NotifyExtensionRuntimeChanged();
            return result;
        }
        catch (ExtensionHostDisconnectedException ex)
        {
            SetHostError(owner.L("extensionHost.disconnected", ex.Reason));
            owner.NotifyExtensionRuntimeChanged();
            throw;
        }
    }

    /// <summary>
    /// Returns a live, activated native host for <paramref name="ext"/>, starting it when needed.
    /// <paramref name="reason"/> is the activation event that triggered the start (<c>onCommand:x</c>, <c>*</c>…).
    /// </summary>
    private async Task<HostSession> EnsureNativeHostStartedAsync(
        InstalledExtensionDescriptor ext,
        string reason,
        CancellationToken cancellation)
    {
        var dev = ResolveNativeDevelopmentOverride(ext.ExtensionId);
        var signature = ComputeNativeSignature(ext, dev);
        if (TryGetReusableNativeHost(ext.ExtensionId, signature) is { } fast)
            return fast;

        await nativeLifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var workspace = owner.ConfigurationSnapshot;
            if (disposed || owner.IsTeardownStarted || workspace.WorkspaceEpoch != owner.WorkspaceEpoch)
                throw new OperationCanceledException("Workbench is closing or changing workspaces.");

            if (TryGetReusableNativeHost(ext.ExtensionId, signature) is { } current)
                return current;

            // The caller's snapshot may be stale (concurrent disable/upgrade/setting change): re-validate under the gate.
            var latest = manager.GetSnapshot().FindExtension(ext.ExtensionId);
            if (latest is null || !IsNativeCandidate(latest) ||
                !string.Equals(ComputeNativeSignature(latest, dev), signature, StringComparison.Ordinal))
            {
                throw new OperationCanceledException($"Native extension '{ext.ExtensionId}' changed before it could start.");
            }

            if (IsNativeExtensionFaulted(ext.ExtensionId, out var fault))
                throw new InvalidOperationException(fault);

            if (options.DisableExtensionHost)
                throw new InvalidOperationException(owner.L("extensionHost.stopDisabled"));

            // Installed binaries are re-hashed against the digest pinned at trust time (development commands are not).
            if (dev is null)
            {
                var check = await trustStore.VerifyNativeExecutableAsync(latest, cancellation).ConfigureAwait(false);
                if (check == NativeExecutableCheck.Mismatch)
                {
                    var changed = owner.L("extrt.nativeExecutableChanged", ext.ExtensionId);
                    lock (nativeHostsLock)
                        nativeFaults[ext.ExtensionId] = changed;
                    owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native:{ext.ExtensionId}] {changed}");
                    owner.NotifyExtensionRuntimeChanged();
                    throw new InvalidOperationException(changed);
                }
                if (check == NativeExecutableCheck.Pinned)
                {
                    owner.AppendOutputLine(
                        Workbench.ExtensionHostOutputChannel,
                        $"[native:{ext.ExtensionId}] Recorded the native executable SHA-256 for launch-time verification.");
                }
            }

            await StopNativeHostLockedAsync(ext.ExtensionId, notice: null).ConfigureAwait(false);
            var session = await StartNativeHostLockedAsync(ext, dev, signature, workspace, cancellation).ConfigureAwait(false);

            // Mirror the relevant documents/editors before activate() so workspace.TextDocuments and
            // window.ActiveTextEditor are populated when the extension's Activate runs.
            if (session.DocumentSync != "none")
            {
                await SyncWorkbenchStateAsync(session, cancellation).ConfigureAwait(false);
                await FlushHostSyncAsync(session, cancellation).ConfigureAwait(false);
            }

            await ActivateNativeHostAsync(session, reason, cancellation).ConfigureAwait(false);
            return session;
        }
        finally
        {
            nativeLifecycleGate.Release();
        }
    }

    /// <summary>Languages a <c>selector</c> host mirrors: every <c>onLanguage:X</c> activation event.</summary>
    private static IEnumerable<string> NativeDocumentLanguages(InstalledExtensionDescriptor ext)
    {
        const string prefix = "onLanguage:";
        foreach (var activationEvent in ext.Manifest.ActivationEvents)
        {
            if (activationEvent.StartsWith(prefix, StringComparison.Ordinal) && activationEvent.Length > prefix.Length)
                yield return activationEvent[prefix.Length..];
        }
    }

    /// <summary>
    /// A native extension registers a language server it resolved itself (typically one bundled in its package). Only ids
    /// the extension declared in <c>contributes.awacode.languageServers</c> are accepted, the languages must stay within
    /// the declared ones, and the command is validated like a user-configured server.
    /// </summary>
    private string? HandleRegisterLanguageServer(HostSession? session, ExtensionLanguageServerRequest request)
    {
        if (session is null || session.Stopping || session.NativeExtensionId is not { } extensionId)
            return "The native extension host is not running.";

        var ext = manager.GetSnapshot().FindExtension(extensionId);
        if (ext is null || !ext.IsEnabled)
            return $"Extension '{extensionId}' is not installed or not enabled.";

        var declared = ext.Manifest.LanguageServers.FirstOrDefault(
            s => string.Equals(s.Id, request.Id, StringComparison.OrdinalIgnoreCase));
        if (declared is null)
            return $"Language server '{request.Id}' is not declared in contributes.awacode.languageServers of {extensionId}.";
        if (declared.LanguageIds.Count > 0 &&
            request.Languages.Any(l => !declared.LanguageIds.Contains(l, StringComparer.OrdinalIgnoreCase)))
        {
            return $"Language server '{request.Id}' may only serve its declared languages ({string.Join(", ", declared.LanguageIds)}).";
        }

        IReadOnlyList<string> roots = owner.WorkspaceFolderPath is { Length: > 0 } root ? [root] : [];
        if (!AwA.Code.Core.LanguageServices.LanguageServerConfigParser.TryBuildExtensionDefinition(
                extensionId, request.Id, request.Languages, request.Command, request.Args, request.Environment,
                request.InitializationOptionsJson, request.RootMarkers, roots, out _, out var reason))
        {
            return $"Language server '{request.Id}' was rejected: {reason}.";
        }

        owner.SetExtensionLanguageServer(extensionId, request);
        owner.AppendOutputLine(
            Workbench.ExtensionHostOutputChannel,
            $"[native:{extensionId}] Registered language server '{request.Id}' for {string.Join(", ", request.Languages)}.");
        return null;
    }

    private Task HandleUnregisterLanguageServerAsync(HostSession? session, string id)
    {
        if (session?.NativeExtensionId is { } extensionId)
            owner.RemoveExtensionLanguageServers(extensionId, id);
        return Task.CompletedTask;
    }

    private HostSession? TryGetReusableNativeHost(string extensionId, string signature)
    {
        lock (nativeHostsLock)
        {
            if (nativeHosts.TryGetValue(extensionId, out var current) &&
                IsLiveSessionUnlocked(current) &&
                current.WorkspaceEpoch == owner.WorkspaceEpoch &&
                current.WorkspaceTrusted == owner.IsWorkspaceTrusted &&
                string.Equals(current.LoadedSignature, signature, StringComparison.Ordinal))
            {
                return current;
            }
        }
        return null;
    }

    private async Task<HostSession> StartNativeHostLockedAsync(
        InstalledExtensionDescriptor ext,
        NativeDevelopmentOverride? dev,
        string signature,
        AwA.Code.Core.Configuration.ConfigurationSnapshot workspace,
        CancellationToken cancellation)
    {
        var entryDir = Path.GetFullPath(ext.EntryDirectory);
        var hostDataDir = Path.Combine(ProfileDirectory, "host-data", "native", SanitizeForPath(ext.ExtensionId));
        Directory.CreateDirectory(hostDataDir);

        NativeExtensionHostLaunch launch = dev is not null
            ? new NativeExtensionHostLaunch(ext.ExtensionId, dev.Command, dev.Arguments, dev.Directory, IsDevelopment: true)
            : new NativeExtensionHostLaunch(ext.ExtensionId, ext.ResolvedNativeEntryPath!, [], entryDir, IsDevelopment: false);

        HostSession? createdSession = null;
        var callbacks = new ExtensionHostCallbackHandlers
        {
            ExecuteWorkbenchCommandAsync = (req, ct) => HandleExecuteWorkbenchCommandAsync(createdSession, req, ct),
            ShowQuickPickAsync = (session, ct) => HandleShowQuickPickAsync(createdSession, session, ct),
            ShowInputBoxAsync = (session, ct) => HandleShowInputBoxAsync(createdSession, session, ct),
            ApplyWorkspaceEditAsync = (req, ct) => HandleApplyWorkspaceEditAsync(createdSession, req, ct),
            ApplyTextEditorEditsAsync = (req, ct) => HandleApplyTextEditorEditsAsync(createdSession, req, ct),
            ShowTextDocumentAsync = (req, ct) => HandleShowTextDocumentAsync(createdSession, req, ct),
            OpenDocumentAsync = (req, ct) => HandleOpenDocumentAsync(createdSession, req, ct),
            SaveDocumentAsync = (uri, ct) => HandleSaveDocumentAsync(createdSession, uri, ct),
            SetSelectionsAsync = (req, ct) => HandleSetSelectionsAsync(createdSession, req, ct),
            CreateOrUpdateQuickInputAsync = (handle, state, ct) => HandleCreateOrUpdateQuickInputAsync(createdSession, handle, state, ct),
            DisposeQuickInputAsync = (gen, sid, ct) => HandleDisposeQuickInputAsync(createdSession, gen, sid, ct),
            RegisterLanguageServerAsync = (req, ct) => Task.FromResult(HandleRegisterLanguageServer(createdSession, req)),
            UnregisterLanguageServerAsync = (id, ct) => HandleUnregisterLanguageServerAsync(createdSession, id),
        };

        var initialConfig = Volatile.Read(ref latestConfigurationSnapshot);
        CollectInitialConfiguration(ref initialConfig);

        var launchOptions = new ExtensionHostLaunchOptions
        {
            Native = launch,
            ExtensionPaths = [entryDir],
            UiLocale = owner.DisplayLocale.EffectiveLanguage,
            Localizer = owner.Localizer,
            WorkspaceFolder = owner.WorkspaceFolderPath,
            IsWorkspaceTrusted = workspace.IsWorkspaceTrusted,
            RequiredCapabilities = ExtensionHostCapabilities.NativeRequired,
            InitialConfiguration = initialConfig,
            DataDirectory = hostDataDir,
            StartupTimeout = dev is not null ? NativeDevelopmentStartupTimeout : NativeStartupTimeout,
            Callbacks = callbacks,
        };

        var client = options.HostClientFactory is not null
            ? options.HostClientFactory(launchOptions)
            : new ExtensionHostClient(launchOptions);

        createdSession = new HostSession
        {
            Client = client,
            Generation = client.Generation,
            WorkspaceEpoch = workspace.WorkspaceEpoch,
            WorkspaceTrusted = workspace.IsWorkspaceTrusted,
            LoadedSignature = signature,
            BundleDirectory = entryDir,
            Kind = ExtensionHostKind.Native,
            NativeExtensionId = ext.ExtensionId,
        };

        var session = createdSession;
        string logPrefix = $"[native:{ext.ExtensionId}]";
        client.CommandRegistered += evt => OnHostCommandRegistered(session, evt);
        client.CommandUnregistered += evt => OnHostCommandUnregistered(session, evt);
        client.Disconnected += evt => OnNativeHostDisconnected(session, evt);
        client.StderrReceived += line => owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"{logPrefix} {line}");

        lock (nativeHostsLock)
            nativeHosts[ext.ExtensionId] = session;
        AttachUiContributionBridge(session);
        AttachNativeLanguageAndDiagnosticsBridge(session);
        AttachNativeTerminalDebugBridge(session);

        owner.AppendOutputLine(
            Workbench.ExtensionHostOutputChannel,
            $"{logPrefix} Starting native extension host (generation=#{client.Generation}, executable={launch.ExecutablePath}{(launch.IsDevelopment ? ", development" : "")})...");

        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var info = await client.StartAsync(cancellation).ConfigureAwait(false);
            session.DocumentSync = info.DocumentSync;
            lock (session.StateLock)
            {
                foreach (var language in NativeDocumentLanguages(ext))
                    session.DocumentLanguages.Add(language);
            }
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
            owner.AppendOutputLine(
                Workbench.ExtensionHostOutputChannel,
                $"{logPrefix} Native extension host started (generation=#{info.Generation}, pid={info.HostPid}, sdk={info.SdkVersion ?? "?"}, protocol=v{info.ProtocolVersion}, documentSync={info.DocumentSync}, startup={elapsed.TotalMilliseconds:0} ms).");
        }
        catch (Exception ex)
        {
            session.Stopping = true;
            lock (nativeHostsLock)
            {
                if (nativeHosts.TryGetValue(ext.ExtensionId, out var registered) && ReferenceEquals(registered, session))
                    nativeHosts.Remove(ext.ExtensionId);
            }
            ResetUiContributionsForGeneration(session.Generation);
            ResetNativeLanguageAndDiagnostics(session);
            ResetNativeTerminalDebug(session);
            var capturedStderr = client.LastStderr.Trim();
            if (!string.IsNullOrWhiteSpace(capturedStderr) && !ex.Message.Contains(capturedStderr, StringComparison.Ordinal))
                owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"{logPrefix} {capturedStderr}");
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            SetHostError(owner.L("extensionHost.startFailed", $"{ext.ExtensionId}: {ex.Message}"));
            owner.NotifyExtensionRuntimeChanged();
            throw;
        }

        owner.NotifyExtensionRuntimeChanged();
        return session;
    }

    private async Task ActivateNativeHostAsync(HostSession session, string reason, CancellationToken cancellation)
    {
        if (session.Activated)
            return;

        // onCommand activation is performed by the SDK while handling executeCommand; everything else is explicit.
        if (reason.StartsWith("onCommand:", StringComparison.Ordinal))
            return;

        var commands = await session.Client.ActivateAsync(reason, cancellation).ConfigureAwait(false);
        lock (session.StateLock)
        {
            foreach (var command in commands)
                session.DynamicCommands.Add(command);
        }
        session.Activated = true;
        owner.NotifyExtensionRuntimeChanged();
    }

    private void OnNativeHostDisconnected(HostSession session, ExtensionHostDisconnectedEvent evt)
    {
        if (evt.Generation != session.Generation || session.NativeExtensionId is not { } extensionId)
            return;

        bool wasRegistered;
        lock (nativeHostsLock)
        {
            wasRegistered = nativeHosts.TryGetValue(extensionId, out var current) && ReferenceEquals(current, session);
            if (wasRegistered)
                nativeHosts.Remove(extensionId);
        }

        bool intentional = session.Stopping;
        session.Stopping = true;
        lock (session.StateLock)
            session.DynamicCommands.Clear();

        if (disposed)
            return;

        owner.CancelQuickPicksForGeneration(evt.Generation);
        GetQuickInputUiAdapter()?.CancelQuickInputsForGeneration(evt.Generation);
        ResetUiContributionsForGeneration(evt.Generation);
        ResetNativeLanguageAndDiagnostics(session);
        ResetNativeTerminalDebug(session);

        if (!wasRegistered || intentional)
        {
            owner.NotifyExtensionRuntimeChanged();
            return;
        }

        // Unexpected exit: record the crash, fault after NativeCrashLimit crashes in NativeCrashWindow.
        int crashCount;
        var now = DateTimeOffset.UtcNow;
        lock (nativeHostsLock)
        {
            if (!nativeCrashes.TryGetValue(extensionId, out var history))
                nativeCrashes[extensionId] = history = [];
            history.RemoveAll(t => now - t > NativeCrashWindow);
            history.Add(now);
            crashCount = history.Count;
            if (crashCount >= NativeCrashLimit)
                nativeFaults[extensionId] = owner.L("extrt.nativeHostFaulted", extensionId, crashCount);
        }

        owner.AppendOutputLine(
            Workbench.ExtensionHostOutputChannel,
            $"[native:{extensionId}] Native extension host exited unexpectedly (generation=#{evt.Generation}, exitCode={evt.ExitCode?.ToString() ?? "?"}, reason={evt.Reason}).");
        SetHostError(owner.L("extrt.hostDisconnectedGeneration", evt.Generation, evt.Reason));
        owner.NotifyExtensionRuntimeChanged();

        if (crashCount < NativeCrashLimit && !owner.IsTeardownStarted)
            _ = RestartNativeHostAfterCrashAsync(extensionId, crashCount);
    }

    private async Task RestartNativeHostAfterCrashAsync(string extensionId, int crashCount)
    {
        try
        {
            // Backoff: 1 s, 4 s.
            await Task.Delay(TimeSpan.FromSeconds(crashCount * crashCount)).ConfigureAwait(false);
            if (disposed || owner.IsTeardownStarted)
                return;

            var ext = manager.GetSnapshot().FindExtension(extensionId);
            if (ext is null || !IsNativeCandidate(ext) || GetEagerActivationEvent(ext) is not { } reason)
                return; // Lazy extensions restart on their next activation event.

            await EnsureNativeHostStartedAsync(ext, reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or ExtensionHostBridgeException or TimeoutException or IOException)
        {
            owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native:{extensionId}] Restart failed: {ex.Message}");
        }
    }

    private static string? GetEagerActivationEvent(InstalledExtensionDescriptor ext)
    {
        foreach (var evt in ext.Manifest.ActivationEvents)
        {
            if (evt is "*" or "onStartupFinished")
                return evt;
        }
        return null;
    }

    /// <summary>
    /// Stops native hosts whose extension is gone, disabled, untrusted, upgraded or switched to Node (awaited),
    /// then starts the ones declaring <c>*</c> / <c>onStartupFinished</c> in the background.
    /// </summary>
    internal async Task ReconcileNativeHostsAsync(ExtensionCatalogSnapshot snapshot, CancellationToken cancellation)
    {
        await StopStaleNativeHostsAsync(snapshot, cancellation).ConfigureAwait(false);
        ScheduleNativeStartupActivation(snapshot);
    }

    private async Task StopStaleNativeHostsAsync(ExtensionCatalogSnapshot snapshot, CancellationToken cancellation)
    {
        if (disposed)
            return;

        List<string> toStop = [];
        lock (nativeHostsLock)
        {
            foreach (var (id, session) in nativeHosts)
            {
                var ext = snapshot.FindExtension(id);
                if (ext is null || !IsNativeCandidate(ext) ||
                    !string.Equals(session.LoadedSignature, ComputeNativeSignature(ext, ResolveNativeDevelopmentOverride(id)), StringComparison.Ordinal))
                {
                    toStop.Add(id);
                }
            }
            // A changed package clears an earlier crash fault.
            foreach (var id in nativeFaults.Keys.ToArray())
            {
                var ext = snapshot.FindExtension(id);
                if (ext is null || !ext.IsEnabled)
                {
                    nativeFaults.Remove(id);
                    nativeCrashes.Remove(id);
                }
            }
        }

        if (toStop.Count > 0)
        {
            await nativeLifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                foreach (var id in toStop)
                    await StopNativeHostLockedAsync(id, owner.L("extrt.hostStoppedConfigChanged")).ConfigureAwait(false);
            }
            finally
            {
                nativeLifecycleGate.Release();
            }
        }
    }

    private async Task StartEagerNativeHostsAsync(ExtensionCatalogSnapshot snapshot, CancellationToken cancellation)
    {
        if (disposed || options.DisableExtensionHost || owner.IsTeardownStarted)
            return;

        HashSet<string>? openLanguages = null;
        foreach (var ext in snapshot.AvailableExtensions)
        {
            if (!IsNativeCandidate(ext) || IsNativeExtensionFaulted(ext.ExtensionId, out _))
                continue;

            var reason = GetEagerActivationEvent(ext);
            if (reason is null && HasLanguageActivationEvent(ext))
            {
                openLanguages ??= await CaptureOpenLanguagesAsync(cancellation).ConfigureAwait(false);
                reason = openLanguages.Select(language => MatchLanguageActivationEvent(ext, language)).FirstOrDefault(r => r is not null);
            }
            reason ??= MatchWorkspaceContains(ext, cancellation);
            if (reason is null)
                continue;
            try
            {
                await EnsureNativeHostStartedAsync(ext, reason, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stale snapshot, teardown or workspace change: a newer reconcile owns this extension.
            }
            catch (Exception ex)
            {
                owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native:{ext.ExtensionId}] Activation failed: {ex.Message}");
            }
        }
    }

    private async Task<HashSet<string>> CaptureOpenLanguagesAsync(CancellationToken cancellation)
    {
        try
        {
            return await owner.InvokeOnUiAsync(() => owner.GetAllOpenSessions()
                .Where(static s => !s.IsDisposed)
                .Select(static s => s.Buffer.LanguageId)
                .ToHashSet(StringComparer.Ordinal), cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return [];
        }
    }

    private static bool HasLanguageActivationEvent(InstalledExtensionDescriptor ext) =>
        ext.Manifest.ActivationEvents.Any(static e => e == "onLanguage" || e.StartsWith("onLanguage:", StringComparison.Ordinal));

    /// <summary>The activation event (<c>onLanguage:X</c> or bare <c>onLanguage</c>) that <paramref name="languageId"/> triggers, if any.</summary>
    private static string? MatchLanguageActivationEvent(InstalledExtensionDescriptor ext, string languageId)
    {
        const string prefix = "onLanguage:";
        foreach (var activationEvent in ext.Manifest.ActivationEvents)
        {
            if (activationEvent == "onLanguage")
                return prefix + languageId;
            if (activationEvent.StartsWith(prefix, StringComparison.Ordinal) &&
                activationEvent.AsSpan(prefix.Length).SequenceEqual(languageId))
                return activationEvent;
        }
        return null;
    }

    /// <summary>Bounded scan of the workspace folder for <c>workspaceContains:</c> patterns (background thread only).</summary>
    private string? MatchWorkspaceContains(InstalledExtensionDescriptor ext, CancellationToken cancellation)
    {
        var patterns = WorkspaceContainsScanner.GetPatterns(ext.Manifest.ActivationEvents);
        if (patterns.Count == 0 || owner.WorkspaceFolderPath is not { Length: > 0 } folder)
            return null;
        try
        {
            return WorkspaceContainsScanner.FindFirstMatch(folder, patterns, cancellation: cancellation) is { } match
                ? WorkspaceContainsScanner.ActivationPrefix + match
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>onLanguage</c> dispatcher for native extensions: starts (or activates) every native candidate
    /// whose activation events match <paramref name="languageId"/>. Called on the UI thread.
    /// </summary>
    private void DispatchNativeLanguageActivation(string languageId)
    {
        if (disposed || options.DisableExtensionHost || owner.IsTeardownStarted || string.IsNullOrEmpty(languageId))
            return;

        var snapshot = manager.GetSnapshot();
        foreach (var ext in snapshot.AvailableExtensions)
        {
            if (!IsNativeCandidate(ext) || MatchLanguageActivationEvent(ext, languageId) is not { } reason)
                continue;
            if (IsNativeExtensionFaulted(ext.ExtensionId, out _))
                continue;
            if (FindLiveNativeHost(ext.ExtensionId) is { Activated: true })
                continue;

            var candidate = ext;
            _ = Task.Run(async () =>
            {
                try
                {
                    var session = await EnsureNativeHostStartedAsync(candidate, reason, CancellationToken.None).ConfigureAwait(false);
                    // Already running (e.g. started by a command): activate explicitly; the SDK ignores repeats.
                    await ActivateNativeHostAsync(session, reason, CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native:{candidate.ExtensionId}] Activation failed: {ex.Message}");
                }
            });
        }
    }

    private HostSession? FindLiveNativeHost(string extensionId)
    {
        lock (nativeHostsLock)
            return nativeHosts.TryGetValue(extensionId, out var session) && IsLiveSessionUnlocked(session) ? session : null;
    }

    /// <summary>
    /// Starts native extensions after the catalog loads: eager ones (<c>*</c> / <c>onStartupFinished</c>), those whose
    /// <c>onLanguage</c> matches an already open document and those whose <c>workspaceContains</c> pattern matches.
    /// </summary>
    internal void ScheduleNativeStartupActivation(ExtensionCatalogSnapshot snapshot)
    {
        if (disposed || options.DisableExtensionHost)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await StopStaleNativeHostsAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                await StartEagerNativeHostsAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native] Startup activation failed: {ex.Message}");
            }
        });
    }

    private async Task StopNativeHostLockedAsync(string extensionId, string? notice)
    {
        HostSession? old;
        lock (nativeHostsLock)
        {
            if (!nativeHosts.Remove(extensionId, out old))
                return;
        }

        old.Stopping = true;
        lock (old.StateLock)
            old.DynamicCommands.Clear();

        try
        {
            await old.Client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Process cleanup already ran.
        }

        owner.CancelQuickPicksForGeneration(old.Generation);
        GetQuickInputUiAdapter()?.CancelQuickInputsForGeneration(old.Generation);
        ResetUiContributionsForGeneration(old.Generation);
        ResetNativeLanguageAndDiagnostics(old);
        ResetNativeTerminalDebug(old);
        if (!string.IsNullOrWhiteSpace(notice))
            owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native:{extensionId}] {notice}");
        owner.NotifyExtensionRuntimeChanged();
    }

    private async Task StopAllNativeHostsAsync()
    {
        string[] ids;
        lock (nativeHostsLock)
            ids = nativeHosts.Keys.ToArray();
        if (ids.Length == 0)
            return;

        await nativeLifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(ids.Select(id => StopNativeHostLockedAsync(id, notice: null))).ConfigureAwait(false);
        }
        finally
        {
            nativeLifecycleGate.Release();
        }
    }

    private HostSession[] SnapshotLiveNativeHosts()
    {
        lock (nativeHostsLock)
            return nativeHosts.Values.Where(IsLiveSessionUnlocked).ToArray();
    }

    private async Task SyncNativeConfigurationChangedAsync(
        ExtensionConfigurationSnapshot snapshot,
        ExtensionConfigurationChange? change,
        CancellationToken cancellation)
    {
        foreach (var host in SnapshotLiveNativeHosts())
        {
            try
            {
                await host.Client.SyncConfigurationChangedAsync(snapshot, change, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ExtensionHostDisconnectedException) { }
            catch (Exception ex)
            {
                owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native:{host.NativeExtensionId}] {owner.L("extrt.syncConfigFailed", ex.Message)}");
            }
        }

        // extensions.native.enabled / extensions.preferredHost may move extensions between hosts.
        await ReconcileNativeHostsAsync(manager.GetSnapshot(), cancellation).ConfigureAwait(false);
    }

    private async Task SyncNativeWorkspaceFoldersAsync(
        IReadOnlyList<ExtensionWorkspaceFolderData> folders,
        CancellationToken cancellation)
    {
        foreach (var host in SnapshotLiveNativeHosts())
        {
            try
            {
                await host.Client.UpdateWorkspaceFoldersAsync(folders, cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ExtensionHostDisconnectedException) { }
            catch (Exception ex)
            {
                owner.AppendOutputLine(
                    Workbench.ExtensionHostOutputChannel,
                    $"[native:{host.NativeExtensionId}] failed to sync workspaceFolders: {ex.Message}");
            }
        }
    }

    private async Task SyncNativeWorkspaceTrustAsync()
    {
        var snapshot = owner.ConfigurationSnapshot;
        List<string> toStop = [];
        foreach (var host in SnapshotLiveNativeHosts())
        {
            if (host.WorkspaceEpoch != owner.WorkspaceEpoch || host.WorkspaceEpoch != snapshot.WorkspaceEpoch ||
                (host.WorkspaceTrusted && !snapshot.IsWorkspaceTrusted))
            {
                toStop.Add(host.NativeExtensionId!);
                continue;
            }

            if (host.WorkspaceTrusted || !snapshot.IsWorkspaceTrusted)
                continue;

            try
            {
                await host.Client.GrantWorkspaceTrustAsync().ConfigureAwait(false);
                host.WorkspaceTrusted = true;
            }
            catch
            {
                toStop.Add(host.NativeExtensionId!);
            }
        }

        if (toStop.Count == 0)
            return;

        await nativeLifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var id in toStop)
                await StopNativeHostLockedAsync(id, notice: null).ConfigureAwait(false);
        }
        finally
        {
            nativeLifecycleGate.Release();
        }

        // New workspace / trust context: eager extensions start again in it.
        ScheduleNativeStartupActivation(manager.GetSnapshot());
    }

    private NativeDevelopmentOverride? ResolveNativeDevelopmentOverride(string extensionId)
    {
        if (!Volatile.Read(ref nativeDevOverrideResolved))
        {
            var resolved = TryReadNativeDevelopmentOverride(options.NativeExtensionDevelopmentPath, out var error);
            if (error is not null)
                owner.AppendOutputLine(Workbench.ExtensionHostOutputChannel, $"[native] --native-extension-dev ignored: {error}");
            Volatile.Write(ref nativeDevOverride, resolved);
            Volatile.Write(ref nativeDevOverrideResolved, true);
        }

        var dev = Volatile.Read(ref nativeDevOverride);
        return dev is not null && string.Equals(dev.ExtensionId, extensionId, StringComparison.OrdinalIgnoreCase) ? dev : null;
    }

    /// <summary>
    /// Reads <c>publisher</c>, <c>name</c> and <c>awa.nativeMain.dev</c> from <c>&lt;dir&gt;/package.json</c>.
    /// Without a <c>dev</c> block the development folder's <c>awa.nativeMain.path</c> build output is launched directly.
    /// </summary>
    private static NativeDevelopmentOverride? TryReadNativeDevelopmentOverride(string? directory, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        var dir = Path.GetFullPath(directory);
        var packageJson = Path.Combine(dir, "package.json");
        if (!File.Exists(packageJson))
        {
            error = $"'{packageJson}' does not exist.";
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(packageJson));
            var root = doc.RootElement;
            if (!root.TryGetProperty("publisher", out var publisherEl) || publisherEl.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            {
                error = "package.json must declare publisher and name.";
                return null;
            }

            var extensionId = $"{publisherEl.GetString()}.{nameEl.GetString()}";
            if (!root.TryGetProperty("awa", out var awa) || awa.ValueKind != JsonValueKind.Object ||
                !awa.TryGetProperty("nativeMain", out var nativeMain))
            {
                error = "package.json has no awa.nativeMain.";
                return null;
            }

            if (nativeMain.ValueKind == JsonValueKind.Object &&
                nativeMain.TryGetProperty("dev", out var devEl) && devEl.ValueKind == JsonValueKind.Object &&
                devEl.TryGetProperty("command", out var commandEl) && commandEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(commandEl.GetString()))
            {
                List<string> args = [];
                if (devEl.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in argsEl.EnumerateArray())
                    {
                        if (a.ValueKind == JsonValueKind.String)
                            args.Add(a.GetString()!);
                    }
                }
                return new NativeDevelopmentOverride(extensionId, dir, commandEl.GetString()!, args);
            }

            string? relative = nativeMain.ValueKind switch
            {
                JsonValueKind.String => nativeMain.GetString(),
                JsonValueKind.Object when nativeMain.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String => p.GetString(),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(relative))
            {
                error = "awa.nativeMain needs dev.command or a single path for development mode.";
                return null;
            }

            var exe = Path.GetFullPath(Path.Combine(dir, relative));
            if (OperatingSystem.IsWindows() && !File.Exists(exe) && File.Exists(exe + ".exe"))
                exe += ".exe";
            if (!File.Exists(exe))
            {
                error = $"'{exe}' does not exist; build the extension first.";
                return null;
            }
            return new NativeDevelopmentOverride(extensionId, dir, exe, []);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    private static string SanitizeForPath(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Create(value.Length, value, (span, src) =>
        {
            for (int i = 0; i < src.Length; i++)
                span[i] = Array.IndexOf(invalid, src[i]) >= 0 ? '_' : src[i];
        });
    }
}
