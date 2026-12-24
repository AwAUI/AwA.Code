using System.Text.Json;
using AwA.Code.Core.Foundation;

namespace AwA.Code.Core.Configuration;

public sealed record ConfigurationServiceOptions
{
    public string? ProfileDirectory { get; init; }
    public WorkspaceConfigurationTarget WorkspaceTarget { get; init; } = EmptyWorkspaceConfigurationTarget.Instance;
    public long InitialWorkspaceEpoch { get; init; }
    public bool IsWorkspaceTrusted { get; init; }
    public ConfigurationSchemaRegistry? SchemaRegistry { get; init; }
    public IDiagnosticSink? Diagnostics { get; init; }
    public TimeSpan DebounceDelay { get; init; } = TimeSpan.FromMilliseconds(80);
    public string? ScopeId { get; init; }
}

/// <summary>
/// Core layered configuration service supporting JSONC user settings (<c>profile/settings.json</c>),
/// single-root workspace settings (<c>.vscode/settings.json</c>), multi-root <c>.code-workspace</c> manifests
/// and per-folder <c>.vscode/settings.json</c>, built-in + generic extension schemas, single/multi-language
/// override blocks, session &amp; read-only policy overrides, workspace trust gating, last-known-good syntax
/// error retention, sanitized diagnostics, and reliable debounced hot reload without mutating user directories.
/// </summary>
public sealed class ConfigurationService : IConfigurationService
{
    private const string DiagnosticCategory = "configuration";

    private readonly ConfigurationServiceOptions options;
    private readonly IDiagnosticSink diagnosticSink;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly Lock stateGate = new();

    private readonly Dictionary<string, JsonElement> sessionBaseOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, JsonElement>> sessionLanguageOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonElement> policyBaseOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, JsonElement>> policyLanguageOverrides = new(StringComparer.Ordinal);

    private FileHotReloadChannel<ConfigurationLayerData>? userChannel;
    private FileHotReloadChannel<ConfigurationLayerData>? singleWorkspaceChannel;
    private FileHotReloadChannel<ParsedCodeWorkspace>? multiRootWorkspaceChannel;
    private readonly Dictionary<string, FolderWatcherEntry> folderChannels = new(StringComparer.Ordinal);

    private ConfigurationLayerData userLayer = ConfigurationLayerData.Empty("layer:user");
    private IReadOnlyList<ConfigurationDiagnostic> userFileDiagnostics = [];

    private ConfigurationLayerData workspaceLayer = ConfigurationLayerData.Empty("layer:workspace");
    private IReadOnlyList<ConfigurationDiagnostic> workspaceFileDiagnostics = [];

    private IReadOnlyList<WorkspaceFolderDescriptor> workspaceFolders = [];
    private readonly Dictionary<string, ConfigurationLayerData> folderLayers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<ConfigurationDiagnostic>> folderFileDiagnostics = new(StringComparer.Ordinal);

    private WorkspaceConfigurationTarget currentTarget;
    private long workspaceEpoch;
    private bool isWorkspaceTrusted;
    private long stateRevision;
    private bool watchingActive;
    private bool disposed;
    private ConfigurationSnapshot currentSnapshot;
    private IReadOnlyList<ConfigurationDiagnostic> lastPublishedDiagnostics = [];

    public ConfigurationService(ConfigurationServiceOptions? options = null)
    {
        this.options = options ?? new ConfigurationServiceOptions();
        diagnosticSink = this.options.Diagnostics ?? NullDiagnosticSink.Instance;
        SchemaRegistry = this.options.SchemaRegistry ?? new ConfigurationSchemaRegistry(includeBuiltIns: true);
        currentTarget = this.options.WorkspaceTarget ?? EmptyWorkspaceConfigurationTarget.Instance;
        workspaceEpoch = this.options.InitialWorkspaceEpoch;
        isWorkspaceTrusted = this.options.IsWorkspaceTrusted;

        currentSnapshot = ConfigurationSnapshot.CreateEmpty(
            SchemaRegistry.CaptureSnapshot(),
            generation: 0,
            workspaceEpoch: workspaceEpoch,
            isWorkspaceTrusted: isWorkspaceTrusted);

        SchemaRegistry.Changed += OnSchemaChanged;
    }

    public ConfigurationSnapshot Snapshot => Volatile.Read(ref currentSnapshot);
    public ConfigurationSchemaRegistry SchemaRegistry { get; }
    public IReadOnlyList<ConfigurationDiagnostic> Diagnostics => Snapshot.Diagnostics;
    public bool IsWorkspaceTrusted { get { lock (stateGate) return isWorkspaceTrusted; } }
    public long WorkspaceEpoch { get { lock (stateGate) return workspaceEpoch; } }

    public event Action<ConfigurationChangeEvent>? Changed;
    public event Action<IReadOnlyList<ConfigurationDiagnostic>>? DiagnosticsChanged;

    public T? Get<T>(string key, Uri? resource = null, string? languageId = null, T? fallback = default) =>
        Snapshot.Get(key, resource, languageId, fallback);

    public bool TryGetRaw(string key, out JsonElement value, Uri? resource = null, string? languageId = null) =>
        Snapshot.TryGetRaw(key, out value, resource, languageId);

    public ConfigurationInspectionResult Inspect(string key, Uri? resource = null, string? languageId = null) =>
        Snapshot.Inspect(key, resource, languageId);

    public async ValueTask<ConfigurationSnapshot> LoadAsync(
        bool startWatching = true,
        CancellationToken cancellation = default)
    {
        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            watchingActive = startWatching;

            await EnsureUserChannelLoadedLockedAsync(startWatching, cancellation).ConfigureAwait(false);
            await ConfigureWorkspaceChannelsLockedAsync(currentTarget, startWatching, cancellation).ConfigureAwait(false);

            RebuildAndPublishSnapshot();
            return Snapshot;
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async ValueTask<ConfigurationSnapshot> ReloadAsync(CancellationToken cancellation = default)
    {
        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (userChannel is not null)
                await userChannel.ReloadAsync(cancellation).ConfigureAwait(false);

            if (singleWorkspaceChannel is not null)
                await singleWorkspaceChannel.ReloadAsync(cancellation).ConfigureAwait(false);

            if (multiRootWorkspaceChannel is not null)
            {
                await multiRootWorkspaceChannel.ReloadAsync(cancellation).ConfigureAwait(false);
                await ReconcileMultiRootFolderChannelsLockedAsync(watchingActive, cancellation).ConfigureAwait(false);
            }

            foreach (var entry in folderChannels.Values.ToArray())
                await entry.Channel.ReloadAsync(cancellation).ConfigureAwait(false);

            RebuildAndPublishSnapshot();
            return Snapshot;
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async ValueTask<ConfigurationSnapshot> UpdateWorkspaceAsync(
        WorkspaceConfigurationTarget target,
        long newWorkspaceEpoch,
        bool trusted,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        await lifecycleGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            lock (stateGate)
            {
                currentTarget = target;
                workspaceEpoch = newWorkspaceEpoch;
                isWorkspaceTrusted = trusted;
                stateRevision++;
            }

            await ConfigureWorkspaceChannelsLockedAsync(target, watchingActive, cancellation).ConfigureAwait(false);
            RebuildAndPublishSnapshot();
            return Snapshot;
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public ValueTask<ConfigurationSnapshot> SetWorkspaceTrustedAsync(
        bool isTrusted,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        bool changed;
        lock (stateGate)
        {
            changed = isWorkspaceTrusted != isTrusted;
            isWorkspaceTrusted = isTrusted;
            if (changed)
                stateRevision++;
        }

        if (changed)
            RebuildAndPublishSnapshot();

        return ValueTask.FromResult(Snapshot);
    }

    public void SetSessionOverride(string key, JsonElement value, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!ConfigurationKeyRules.IsValidSettingKey(key))
            throw new ArgumentException("Invalid configuration setting key.", nameof(key));
        ThrowIfDisposed();

        var cloned = value.Clone();
        lock (stateGate)
        {
            if (string.IsNullOrWhiteSpace(languageId))
            {
                sessionBaseOverrides[key] = cloned;
            }
            else
            {
                var lang = ConfigurationKeyRules.NormalizeLanguageId(languageId);
                if (!sessionLanguageOverrides.TryGetValue(lang, out var map))
                    sessionLanguageOverrides[lang] = map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                map[key] = cloned;
            }
            stateRevision++;
        }

        RebuildAndPublishSnapshot();
    }

    public bool ClearSessionOverride(string key, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ThrowIfDisposed();

        bool removed;
        lock (stateGate)
        {
            if (string.IsNullOrWhiteSpace(languageId))
            {
                removed = sessionBaseOverrides.Remove(key);
            }
            else
            {
                var lang = ConfigurationKeyRules.NormalizeLanguageId(languageId);
                removed = sessionLanguageOverrides.TryGetValue(lang, out var map) && map.Remove(key);
                if (removed && map!.Count == 0)
                    sessionLanguageOverrides.Remove(lang);
            }
            if (removed)
                stateRevision++;
        }

        if (removed)
            RebuildAndPublishSnapshot();
        return removed;
    }

    public void ClearAllSessionOverrides()
    {
        ThrowIfDisposed();
        bool hadAny;
        lock (stateGate)
        {
            hadAny = sessionBaseOverrides.Count > 0 || sessionLanguageOverrides.Count > 0;
            sessionBaseOverrides.Clear();
            sessionLanguageOverrides.Clear();
            if (hadAny)
                stateRevision++;
        }

        if (hadAny)
            RebuildAndPublishSnapshot();
    }

    public void SetPolicyOverride(string key, JsonElement value, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!ConfigurationKeyRules.IsValidSettingKey(key))
            throw new ArgumentException("Invalid configuration setting key.", nameof(key));
        ThrowIfDisposed();

        var cloned = value.Clone();
        lock (stateGate)
        {
            if (string.IsNullOrWhiteSpace(languageId))
            {
                policyBaseOverrides[key] = cloned;
            }
            else
            {
                var lang = ConfigurationKeyRules.NormalizeLanguageId(languageId);
                if (!policyLanguageOverrides.TryGetValue(lang, out var map))
                    policyLanguageOverrides[lang] = map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                map[key] = cloned;
            }
            stateRevision++;
        }

        RebuildAndPublishSnapshot();
    }

    public bool ClearPolicyOverride(string key, string? languageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ThrowIfDisposed();

        bool removed;
        lock (stateGate)
        {
            if (string.IsNullOrWhiteSpace(languageId))
            {
                removed = policyBaseOverrides.Remove(key);
            }
            else
            {
                var lang = ConfigurationKeyRules.NormalizeLanguageId(languageId);
                removed = policyLanguageOverrides.TryGetValue(lang, out var map) && map.Remove(key);
                if (removed && map!.Count == 0)
                    policyLanguageOverrides.Remove(lang);
            }
            if (removed)
                stateRevision++;
        }

        if (removed)
            RebuildAndPublishSnapshot();
        return removed;
    }

    public void ClearAllPolicyOverrides()
    {
        ThrowIfDisposed();
        bool hadAny;
        lock (stateGate)
        {
            hadAny = policyBaseOverrides.Count > 0 || policyLanguageOverrides.Count > 0;
            policyBaseOverrides.Clear();
            policyLanguageOverrides.Clear();
            if (hadAny)
                stateRevision++;
        }

        if (hadAny)
            RebuildAndPublishSnapshot();
    }

    public IDisposable RegisterDefinitions(
        string ownerId,
        long ownerGeneration,
        IReadOnlyList<SettingDefinition> definitions,
        IReadOnlyList<ConfigurationDefaultOverride>? defaultOverrides = null)
    {
        ThrowIfDisposed();
        return SchemaRegistry.RegisterOwner(ownerId, ownerGeneration, definitions, defaultOverrides);
    }

    private async Task EnsureUserChannelLoadedLockedAsync(bool startWatching, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.ProfileDirectory))
            return;

        if (userChannel is null)
        {
            var settingsPath = Path.Combine(Path.GetFullPath(options.ProfileDirectory), "settings.json");
            var anonId = DiagnosticSanitizer.AnonymizePath(settingsPath) ?? "layer:user";
            var channel = new FileHotReloadChannel<ConfigurationLayerData>(
                settingsPath,
                ConfigurationLayerData.Empty(anonId),
                ParseSettingsLayer,
                CreateWatcherOptions());

            channel.Reloaded += outcome => OnUserChannelReloaded(channel, outcome);
            userChannel = channel;
            var initial = await channel.LoadAsync(startWatching, ct).ConfigureAwait(false);
            ApplyUserOutcome(channel, initial);
        }
        else if (startWatching)
        {
            userChannel.StartWatching();
        }
    }

    private async Task ConfigureWorkspaceChannelsLockedAsync(
        WorkspaceConfigurationTarget target,
        bool startWatching,
        CancellationToken ct)
    {
        await DisposeWorkspaceChannelsLockedAsync().ConfigureAwait(false);

        lock (stateGate)
        {
            workspaceLayer = ConfigurationLayerData.Empty("layer:workspace");
            workspaceFileDiagnostics = [];
            workspaceFolders = [];
            folderLayers.Clear();
            folderFileDiagnostics.Clear();
            stateRevision++;
        }

        switch (target)
        {
            case EmptyWorkspaceConfigurationTarget:
                break;

            case SingleFolderWorkspaceConfigurationTarget single:
            {
                var folderFullPath = Path.GetFullPath(single.FolderPath);
                var folderUri = new Uri(folderFullPath);
                var folderName = Path.GetFileName(folderFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(folderName))
                    folderName = folderFullPath;

                lock (stateGate)
                {
                    workspaceFolders = [new WorkspaceFolderDescriptor(folderUri, folderFullPath, folderName)];
                    stateRevision++;
                }

                var wsSettingsPath = Path.Combine(folderFullPath, ".vscode", "settings.json");
                var anonId = DiagnosticSanitizer.AnonymizePath(wsSettingsPath) ?? "layer:workspace";
                var channel = new FileHotReloadChannel<ConfigurationLayerData>(
                    wsSettingsPath,
                    ConfigurationLayerData.Empty(anonId),
                    ParseSettingsLayer,
                    CreateWatcherOptions());

                channel.Reloaded += outcome => OnSingleWorkspaceChannelReloaded(channel, outcome);
                singleWorkspaceChannel = channel;
                var initial = await channel.LoadAsync(startWatching, ct).ConfigureAwait(false);
                ApplySingleWorkspaceOutcome(channel, initial);
                break;
            }

            case MultiRootWorkspaceFileConfigurationTarget multi:
            {
                var wsFilePath = Path.GetFullPath(multi.WorkspaceFilePath);
                var wsDir = Path.GetDirectoryName(wsFilePath) ?? Environment.CurrentDirectory;
                var anonId = DiagnosticSanitizer.AnonymizePath(wsFilePath) ?? "layer:workspace";
                var channel = new FileHotReloadChannel<ParsedCodeWorkspace>(
                    wsFilePath,
                    ParsedCodeWorkspace.Empty(anonId),
                    content => ParseCodeWorkspaceFile(content, wsDir),
                    CreateWatcherOptions());

                channel.Reloaded += outcome => OnMultiRootWorkspaceChannelReloaded(channel, outcome);
                multiRootWorkspaceChannel = channel;
                var initial = await channel.LoadAsync(startWatching, ct).ConfigureAwait(false);
                ApplyMultiRootWorkspaceOutcome(channel, initial);
                await ReconcileMultiRootFolderChannelsLockedAsync(startWatching, ct).ConfigureAwait(false);
                break;
            }

            case MultiRootFoldersConfigurationTarget dynamicMulti:
            {
                List<WorkspaceFolderDescriptor> normalizedFolders = [with(capacity: dynamicMulti.Folders.Count)];
                HashSet<string> seenKeys = [with(capacity: dynamicMulti.Folders.Count, StringComparer.Ordinal)];
                for (int i = 0; i < dynamicMulti.Folders.Count; i++)
                {
                    var entry = dynamicMulti.Folders[i];
                    if (string.IsNullOrWhiteSpace(entry.FullPath))
                        continue;

                    string fullPath;
                    try
                    {
                        fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.FullPath));
                    }
                    catch
                    {
                        continue;
                    }

                    var key = ConfigurationSnapshot.CanonicalFolderKey(fullPath);
                    if (!seenKeys.Add(key))
                        continue;

                    var name = !string.IsNullOrWhiteSpace(entry.Name)
                        ? entry.Name.Trim()
                        : (Path.GetFileName(fullPath) is { Length: > 0 } baseName ? baseName : fullPath);
                    normalizedFolders.Add(new WorkspaceFolderDescriptor(new Uri(fullPath), fullPath, name));
                }

                lock (stateGate)
                {
                    workspaceFolders = normalizedFolders;
                    stateRevision++;
                }

                if (!string.IsNullOrWhiteSpace(dynamicMulti.SourceWorkspaceFilePath))
                {
                    var wsFilePath = Path.GetFullPath(dynamicMulti.SourceWorkspaceFilePath);
                    var wsDir = Path.GetDirectoryName(wsFilePath) ?? Environment.CurrentDirectory;
                    var anonId = DiagnosticSanitizer.AnonymizePath(wsFilePath) ?? "layer:workspace";
                    var channel = new FileHotReloadChannel<ParsedCodeWorkspace>(
                        wsFilePath,
                        ParsedCodeWorkspace.Empty(anonId),
                        content => ParseCodeWorkspaceFile(content, wsDir),
                        CreateWatcherOptions());

                    channel.Reloaded += outcome => OnMultiRootWorkspaceChannelReloaded(channel, outcome);
                    multiRootWorkspaceChannel = channel;
                    var initial = await channel.LoadAsync(startWatching, ct).ConfigureAwait(false);
                    ApplyMultiRootWorkspaceOutcome(channel, initial);
                }

                await ReconcileMultiRootFolderChannelsLockedAsync(startWatching, ct).ConfigureAwait(false);
                break;
            }
        }
    }

    private async Task ReconcileMultiRootFolderChannelsLockedAsync(bool startWatching, CancellationToken ct)
    {
        WorkspaceFolderDescriptor[] desiredFolders;
        lock (stateGate)
            desiredFolders = workspaceFolders.ToArray();

        var desiredKeys = new Dictionary<string, WorkspaceFolderDescriptor>(StringComparer.Ordinal);
        foreach (var f in desiredFolders)
            desiredKeys[ConfigurationSnapshot.CanonicalFolderKey(f.FullPath)] = f;

        // Dispose channels for removed folders.
        var removedKeys = folderChannels.Keys.Where(k => !desiredKeys.ContainsKey(k)).ToArray();
        foreach (var key in removedKeys)
        {
            if (folderChannels.Remove(key, out var entry))
                await entry.Channel.DisposeAsync().ConfigureAwait(false);

            lock (stateGate)
            {
                folderLayers.Remove(key);
                folderFileDiagnostics.Remove(key);
                stateRevision++;
            }
        }

        // Create and load channels for newly added folders (deduplicated by canonical path).
        foreach (var (folderKey, descriptor) in desiredKeys)
        {
            if (folderChannels.ContainsKey(folderKey))
                continue;

            var settingsPath = Path.Combine(descriptor.FullPath, ".vscode", "settings.json");
            var anonId = DiagnosticSanitizer.AnonymizePath(settingsPath) ?? "layer:folder";
            var anonFolderId = DiagnosticSanitizer.AnonymizePath(descriptor.FullPath);
            var channel = new FileHotReloadChannel<ConfigurationLayerData>(
                settingsPath,
                ConfigurationLayerData.Empty(anonId),
                ParseSettingsLayer,
                CreateWatcherOptions());

            var entry = new FolderWatcherEntry(folderKey, descriptor, anonFolderId, channel);
            channel.Reloaded += outcome => OnFolderChannelReloaded(entry, outcome);
            folderChannels[folderKey] = entry;

            var initial = await channel.LoadAsync(startWatching, ct).ConfigureAwait(false);
            ApplyFolderOutcome(entry, initial);
        }
    }

    private async Task DisposeWorkspaceChannelsLockedAsync()
    {
        if (singleWorkspaceChannel is { } single)
        {
            singleWorkspaceChannel = null;
            await single.DisposeAsync().ConfigureAwait(false);
        }

        if (multiRootWorkspaceChannel is { } multi)
        {
            multiRootWorkspaceChannel = null;
            await multi.DisposeAsync().ConfigureAwait(false);
        }

        var existingFolders = folderChannels.Values.ToArray();
        folderChannels.Clear();
        foreach (var entry in existingFolders)
            await entry.Channel.DisposeAsync().ConfigureAwait(false);
    }

    private void OnUserChannelReloaded(
        FileHotReloadChannel<ConfigurationLayerData> channel,
        FileReloadOutcome<ConfigurationLayerData> outcome)
    {
        if (Volatile.Read(ref disposed))
            return;
        if (ApplyUserOutcome(channel, outcome))
            RebuildAndPublishSnapshot();
    }

    private bool ApplyUserOutcome(
        FileHotReloadChannel<ConfigurationLayerData> channel,
        FileReloadOutcome<ConfigurationLayerData> outcome)
    {
        lock (stateGate)
        {
            if (disposed || !ReferenceEquals(userChannel, channel))
                return false;

            switch (outcome)
            {
                case FileReloadApplied<ConfigurationLayerData> applied:
                    userLayer = applied.Snapshot;
                    userFileDiagnostics = [];
                    stateRevision++;
                    return true;
                case FileReloadRetainedPrevious<ConfigurationLayerData> retained:
                    userFileDiagnostics = ConvertDiagnostics(ConfigurationLayer.User, retained.Diagnostics, null);
                    stateRevision++;
                    return true;
                case FileReloadUnchanged<ConfigurationLayerData>:
                case FileReloadCancelled<ConfigurationLayerData>:
                    return false;
            }
        }
        return false;
    }

    private void OnSingleWorkspaceChannelReloaded(
        FileHotReloadChannel<ConfigurationLayerData> channel,
        FileReloadOutcome<ConfigurationLayerData> outcome)
    {
        if (Volatile.Read(ref disposed))
            return;
        if (ApplySingleWorkspaceOutcome(channel, outcome))
            RebuildAndPublishSnapshot();
    }

    private bool ApplySingleWorkspaceOutcome(
        FileHotReloadChannel<ConfigurationLayerData> channel,
        FileReloadOutcome<ConfigurationLayerData> outcome)
    {
        lock (stateGate)
        {
            if (disposed || !ReferenceEquals(singleWorkspaceChannel, channel))
                return false;

            switch (outcome)
            {
                case FileReloadApplied<ConfigurationLayerData> applied:
                    workspaceLayer = applied.Snapshot;
                    workspaceFileDiagnostics = [];
                    stateRevision++;
                    return true;
                case FileReloadRetainedPrevious<ConfigurationLayerData> retained:
                    workspaceFileDiagnostics = ConvertDiagnostics(ConfigurationLayer.Workspace, retained.Diagnostics, null);
                    stateRevision++;
                    return true;
                case FileReloadUnchanged<ConfigurationLayerData>:
                case FileReloadCancelled<ConfigurationLayerData>:
                    return false;
            }
        }
        return false;
    }

    private void OnMultiRootWorkspaceChannelReloaded(
        FileHotReloadChannel<ParsedCodeWorkspace> channel,
        FileReloadOutcome<ParsedCodeWorkspace> outcome)
    {
        if (Volatile.Read(ref disposed))
            return;

        if (!ApplyMultiRootWorkspaceOutcome(channel, outcome))
            return;

        RebuildAndPublishSnapshot();

        // Reconcile per-folder watchers asynchronously without blocking the watcher callback thread.
        _ = Task.Run(async () =>
        {
            try
            {
                await lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (disposed || !ReferenceEquals(multiRootWorkspaceChannel, channel))
                        return;
                    await ReconcileMultiRootFolderChannelsLockedAsync(watchingActive, CancellationToken.None).ConfigureAwait(false);
                    RebuildAndPublishSnapshot();
                }
                finally
                {
                    lifecycleGate.Release();
                }
            }
            catch (Exception ex)
            {
                diagnosticSink.RecordException(
                    DiagnosticCategory,
                    "reconcile_folders_failed",
                    ex,
                    scopeId: options.ScopeId,
                    epoch: WorkspaceEpoch);
            }
        });
    }

    private bool ApplyMultiRootWorkspaceOutcome(
        FileHotReloadChannel<ParsedCodeWorkspace> channel,
        FileReloadOutcome<ParsedCodeWorkspace> outcome)
    {
        lock (stateGate)
        {
            if (disposed || !ReferenceEquals(multiRootWorkspaceChannel, channel))
                return false;

            switch (outcome)
            {
                case FileReloadApplied<ParsedCodeWorkspace> applied:
                    workspaceLayer = applied.Snapshot.Settings;
                    if (currentTarget is not MultiRootFoldersConfigurationTarget)
                        workspaceFolders = applied.Snapshot.Folders;
                    workspaceFileDiagnostics = [];
                    stateRevision++;
                    return true;
                case FileReloadRetainedPrevious<ParsedCodeWorkspace> retained:
                    workspaceFileDiagnostics = ConvertDiagnostics(ConfigurationLayer.Workspace, retained.Diagnostics, null);
                    stateRevision++;
                    return true;
                case FileReloadUnchanged<ParsedCodeWorkspace>:
                case FileReloadCancelled<ParsedCodeWorkspace>:
                    return false;
            }
        }
        return false;
    }

    private void OnFolderChannelReloaded(
        FolderWatcherEntry entry,
        FileReloadOutcome<ConfigurationLayerData> outcome)
    {
        if (Volatile.Read(ref disposed))
            return;
        if (ApplyFolderOutcome(entry, outcome))
            RebuildAndPublishSnapshot();
    }

    private bool ApplyFolderOutcome(
        FolderWatcherEntry entry,
        FileReloadOutcome<ConfigurationLayerData> outcome)
    {
        lock (stateGate)
        {
            if (disposed || !folderChannels.TryGetValue(entry.FolderKey, out var active) || !ReferenceEquals(active, entry))
                return false;

            switch (outcome)
            {
                case FileReloadApplied<ConfigurationLayerData> applied:
                    folderLayers[entry.FolderKey] = applied.Snapshot;
                    folderFileDiagnostics.Remove(entry.FolderKey);
                    stateRevision++;
                    return true;
                case FileReloadRetainedPrevious<ConfigurationLayerData> retained:
                    folderFileDiagnostics[entry.FolderKey] = ConvertDiagnostics(
                        ConfigurationLayer.WorkspaceFolder,
                        retained.Diagnostics,
                        entry.AnonymousFolderId);
                    stateRevision++;
                    return true;
                case FileReloadUnchanged<ConfigurationLayerData>:
                case FileReloadCancelled<ConfigurationLayerData>:
                    return false;
            }
        }
        return false;
    }

    private void OnSchemaChanged()
    {
        if (Volatile.Read(ref disposed))
            return;

        lock (stateGate)
        {
            if (disposed)
                return;
            stateRevision++;
        }

        RebuildAndPublishSnapshot();
    }

    private void RebuildAndPublishSnapshot()
    {
        ConfigurationChangeEvent change;
        bool diagnosticsChanged;
        IReadOnlyList<ConfigurationDiagnostic> allDiagnostics;

        while (true)
        {
            long capturedStateRev;
            ConfigurationSnapshot previous;
            long capturedWorkspaceEpoch;
            bool capturedIsTrusted;
            ConfigurationLayerData capturedUserLayer;
            ConfigurationLayerData capturedWorkspaceLayer;
            IReadOnlyList<ConfigurationDiagnostic> capturedUserFileDiags;
            IReadOnlyList<ConfigurationDiagnostic> capturedWorkspaceFileDiags;
            Dictionary<string, ConfigurationLayerData> folderLayersCopy;
            WorkspaceFolderDescriptor[] foldersCopy;
            List<IReadOnlyList<ConfigurationDiagnostic>> folderFileDiagsCopy;
            ConfigurationLayerData sessionLayer;
            ConfigurationLayerData policyLayer;

            lock (stateGate)
            {
                if (disposed)
                    return;

                capturedStateRev = stateRevision;
                previous = currentSnapshot;
                capturedWorkspaceEpoch = workspaceEpoch;
                capturedIsTrusted = isWorkspaceTrusted;
                capturedUserLayer = userLayer;
                capturedWorkspaceLayer = workspaceLayer;
                capturedUserFileDiags = userFileDiagnostics;
                capturedWorkspaceFileDiags = workspaceFileDiagnostics;
                folderLayersCopy = new Dictionary<string, ConfigurationLayerData>(folderLayers, StringComparer.Ordinal);
                foldersCopy = workspaceFolders.ToArray();
                folderFileDiagsCopy = new List<IReadOnlyList<ConfigurationDiagnostic>>(folderFileDiagnostics.Count);
                foreach (var list in folderFileDiagnostics.Values)
                    folderFileDiagsCopy.Add(list);
                sessionLayer = BuildInMemoryLayer(sessionBaseOverrides, sessionLanguageOverrides, "layer:session");
                policyLayer = BuildInMemoryLayer(policyBaseOverrides, policyLanguageOverrides, "layer:policy");
            }

            // Perform schema capture, validation diagnostics, snapshot construction, and diff OUTSIDE stateGate.
            var schema = SchemaRegistry.CaptureSnapshot();
            var diagnosticsList = new List<ConfigurationDiagnostic>();
            diagnosticsList.AddRange(capturedUserFileDiags);
            diagnosticsList.AddRange(capturedWorkspaceFileDiags);
            for (int i = 0; i < folderFileDiagsCopy.Count; i++)
                diagnosticsList.AddRange(folderFileDiagsCopy[i]);

            CollectValidationDiagnostics(capturedUserLayer, ConfigurationLayer.User, schema, null, diagnosticsList);
            CollectValidationDiagnostics(capturedWorkspaceLayer, ConfigurationLayer.Workspace, schema, null, diagnosticsList);
            foreach (var (folderKey, fl) in folderLayersCopy)
            {
                WorkspaceFolderDescriptor? folderDesc = null;
                for (int i = 0; i < foldersCopy.Length; i++)
                {
                    if (ConfigurationSnapshot.CanonicalFolderKey(foldersCopy[i].FullPath) == folderKey)
                    {
                        folderDesc = foldersCopy[i];
                        break;
                    }
                }
                var anonFolderId = folderDesc is not null ? DiagnosticSanitizer.AnonymizePath(folderDesc.FullPath) : null;
                CollectValidationDiagnostics(fl, ConfigurationLayer.WorkspaceFolder, schema, anonFolderId, diagnosticsList);
            }

            allDiagnostics = diagnosticsList;
            long candidateGen = previous.Generation + 1;

            var next = new ConfigurationSnapshot(
                generation: candidateGen,
                workspaceEpoch: capturedWorkspaceEpoch,
                isWorkspaceTrusted: capturedIsTrusted,
                schema: schema,
                userLayer: capturedUserLayer,
                workspaceLayer: capturedWorkspaceLayer,
                folderLayers: folderLayersCopy,
                workspaceFolders: foldersCopy,
                sessionLayer: sessionLayer,
                policyLayer: policyLayer,
                diagnostics: allDiagnostics);

            change = ConfigurationSnapshot.ComputeChangeEvent(previous, next);

            if (SchemaRegistry.Version != schema.Version)
                continue;

            bool committed = false;
            diagnosticsChanged = false;
            lock (stateGate)
            {
                if (disposed)
                    return;

                if (stateRevision == capturedStateRev && ReferenceEquals(currentSnapshot, previous))
                {
                    Volatile.Write(ref currentSnapshot, next);

                    diagnosticsChanged = !AreDiagnosticsEqual(lastPublishedDiagnostics, allDiagnostics);
                    if (diagnosticsChanged)
                        lastPublishedDiagnostics = allDiagnostics;
                    committed = true;
                }
            }

            if (committed)
                break;
        }

        if (change.HasChanges)
        {
            InvokeSafely(() => Changed?.Invoke(change), "changed_subscriber_failed");
        }

        if (diagnosticsChanged)
        {
            InvokeSafely(() => DiagnosticsChanged?.Invoke(allDiagnostics), "diagnostics_subscriber_failed");
        }
    }

    private static ConfigurationLayerData BuildInMemoryLayer(
        Dictionary<string, JsonElement> baseOverrides,
        Dictionary<string, Dictionary<string, JsonElement>> langOverrides,
        string sourceId)
    {
        var baseCopy = new Dictionary<string, JsonElement>(baseOverrides, StringComparer.Ordinal);
        var blocks = new List<ConfigurationLanguageBlock>(langOverrides.Count);
        foreach (var (lang, map) in langOverrides.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (map.Count > 0)
                blocks.Add(new ConfigurationLanguageBlock([lang], new Dictionary<string, JsonElement>(map, StringComparer.Ordinal)));
        }
        return new ConfigurationLayerData(baseCopy, blocks, [], sourceId);
    }

    private static void CollectValidationDiagnostics(
        ConfigurationLayerData layerData,
        ConfigurationLayer layer,
        ConfigurationSchemaSnapshot schema,
        string? anonFolderId,
        List<ConfigurationDiagnostic> output)
    {
        foreach (var (key, value) in layerData.Values)
        {
            var def = schema.FindDefinition(key);
            if (def is null || def.TryValidate(value, out var code))
                continue;

            var loc = layerData.KeyLocations.TryGetValue(key, out var found)
                ? found
                : new JsoncLocation(1, 1, 0, 1);
            output.Add(new ConfigurationDiagnostic(
                Layer: layer,
                AnonymousSourceId: layerData.AnonymousSourceId,
                Code: code,
                Line: loc.Line,
                Column: loc.Column,
                Offset: loc.Offset,
                Length: loc.Length,
                Severity: DiagnosticSeverity.Warning,
                SettingKey: key,
                AnonymousFolderId: anonFolderId));
        }

        foreach (var block in layerData.LanguageBlocks)
        {
            foreach (var (key, value) in block.Values)
            {
                var def = schema.FindDefinition(key);
                if (def is null || def.TryValidate(value, out var code))
                    continue;

                output.Add(new ConfigurationDiagnostic(
                    Layer: layer,
                    AnonymousSourceId: layerData.AnonymousSourceId,
                    Code: code,
                    Line: 1,
                    Column: 1,
                    Offset: 0,
                    Length: 1,
                    Severity: DiagnosticSeverity.Warning,
                    SettingKey: key,
                    AnonymousFolderId: anonFolderId));
            }
        }
    }

    private static FileParseResult<ConfigurationLayerData> ParseSettingsLayer(FileContentSnapshot content)
    {
        if (!content.Exists || content.Utf8Bytes is null)
            return FileParseResult<ConfigurationLayerData>.Ok(ConfigurationLayerData.Empty(content.AnonymousSourceId));

        var parsed = JsoncParser.ParseBytes(content.Utf8Bytes, content.AnonymousSourceId);
        if (!parsed.Succeeded)
            return FileParseResult<ConfigurationLayerData>.Failed(parsed.Diagnostics, "JsoncSyntaxError");

        if (parsed.IsEmpty)
        {
            return FileParseResult<ConfigurationLayerData>.Ok(new ConfigurationLayerData(
                new Dictionary<string, JsonElement>(0, StringComparer.Ordinal),
                [],
                parsed.Comments,
                content.AnonymousSourceId,
                parsed.TopLevelPropertyLocations));
        }

        if (parsed.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            return FileParseResult<ConfigurationLayerData>.Failed(
                [new JsoncDiagnostic(JsoncErrorCode.UnexpectedRootKind, 1, 1, 0, 1, content.AnonymousSourceId)],
                "UnexpectedRootKind");
        }

        var layer = ExtractLayerFromObject(root, parsed.Comments, content.AnonymousSourceId, parsed.TopLevelPropertyLocations);
        return FileParseResult<ConfigurationLayerData>.Ok(layer);
    }

    private static FileParseResult<ParsedCodeWorkspace> ParseCodeWorkspaceFile(
        FileContentSnapshot content,
        string workspaceFileDirectory)
    {
        if (!content.Exists || content.Utf8Bytes is null)
            return FileParseResult<ParsedCodeWorkspace>.Ok(ParsedCodeWorkspace.Empty(content.AnonymousSourceId));

        var parsed = JsoncParser.ParseBytes(content.Utf8Bytes, content.AnonymousSourceId);
        if (!parsed.Succeeded)
            return FileParseResult<ParsedCodeWorkspace>.Failed(parsed.Diagnostics, "JsoncSyntaxError");

        if (parsed.IsEmpty)
            return FileParseResult<ParsedCodeWorkspace>.Ok(ParsedCodeWorkspace.Empty(content.AnonymousSourceId, parsed.Comments));

        if (parsed.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            return FileParseResult<ParsedCodeWorkspace>.Failed(
                [new JsoncDiagnostic(JsoncErrorCode.UnexpectedRootKind, 1, 1, 0, 1, content.AnonymousSourceId)],
                "UnexpectedRootKind");
        }

        var folders = new List<WorkspaceFolderDescriptor>();
        HashSet<string> seenFolderKeys = [with(StringComparer.Ordinal)];

        if (root.TryGetProperty("folders", out var foldersProp))
        {
            if (foldersProp.ValueKind != JsonValueKind.Array)
            {
                return FileParseResult<ParsedCodeWorkspace>.Failed(
                    [new JsoncDiagnostic(JsoncErrorCode.UnexpectedRootKind, 1, 1, 0, 1, content.AnonymousSourceId)],
                    "WorkspaceFileInvalid");
            }

            foreach (var item in foldersProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                if (!item.TryGetProperty("path", out var pathProp) || pathProp.ValueKind != JsonValueKind.String)
                    continue;

                var rawPath = pathProp.GetString();
                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                string fullPath;
                try
                {
                    fullPath = Path.IsPathRooted(rawPath)
                        ? Path.GetFullPath(rawPath)
                        : Path.GetFullPath(Path.Combine(workspaceFileDirectory, rawPath));
                }
                catch
                {
                    continue;
                }

                var canonicalKey = ConfigurationSnapshot.CanonicalFolderKey(fullPath);
                if (!seenFolderKeys.Add(canonicalKey))
                    continue;

                string? explicitName = item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                    ? nameProp.GetString()
                    : null;
                var displayName = !string.IsNullOrWhiteSpace(explicitName)
                    ? explicitName.Trim()
                    : Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(displayName))
                    displayName = fullPath;

                folders.Add(new WorkspaceFolderDescriptor(new Uri(fullPath), fullPath, displayName));
            }
        }

        ConfigurationLayerData settings = ConfigurationLayerData.Empty(content.AnonymousSourceId);
        if (root.TryGetProperty("settings", out var settingsProp))
        {
            if (settingsProp.ValueKind != JsonValueKind.Object)
            {
                return FileParseResult<ParsedCodeWorkspace>.Failed(
                    [new JsoncDiagnostic(JsoncErrorCode.UnexpectedRootKind, 1, 1, 0, 1, content.AnonymousSourceId)],
                    "WorkspaceFileInvalid");
            }

            settings = ExtractLayerFromObject(settingsProp, parsed.Comments, content.AnonymousSourceId, JsoncParseResult.EmptyPropertyLocations);
        }
        else if (parsed.Comments.Count > 0)
        {
            settings = settings with { PreservedComments = parsed.Comments };
        }

        return FileParseResult<ParsedCodeWorkspace>.Ok(new ParsedCodeWorkspace(folders, settings));
    }

    private static ConfigurationLayerData ExtractLayerFromObject(
        JsonElement obj,
        IReadOnlyList<JsoncCommentSpan> comments,
        string anonymousSourceId,
        IReadOnlyDictionary<string, JsoncLocation> keyLocations)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var languageBlocks = new List<ConfigurationLanguageBlock>();

        foreach (var prop in obj.EnumerateObject())
        {
            if (ConfigurationKeyRules.TryParseLanguageOverrideBlockKey(prop.Name, out var languageIds))
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var blockValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var inner in prop.Value.EnumerateObject())
                {
                    if (ConfigurationKeyRules.IsValidSettingKey(inner.Name))
                        blockValues[inner.Name] = inner.Value.Clone();
                }

                if (blockValues.Count > 0)
                    languageBlocks.Add(new ConfigurationLanguageBlock(languageIds, blockValues));
                continue;
            }

            if (ConfigurationKeyRules.IsValidSettingKey(prop.Name))
                values[prop.Name] = prop.Value.Clone();
        }

        return new ConfigurationLayerData(values, languageBlocks, comments, anonymousSourceId, keyLocations);
    }

    private static IReadOnlyList<ConfigurationDiagnostic> ConvertDiagnostics(
        ConfigurationLayer layer,
        IReadOnlyList<JsoncDiagnostic> rawDiagnostics,
        string? anonFolderId)
    {
        if (rawDiagnostics.Count == 0)
            return [];

        var list = new ConfigurationDiagnostic[rawDiagnostics.Count];
        for (int i = 0; i < rawDiagnostics.Count; i++)
        {
            var d = rawDiagnostics[i];
            var code = d.Code == JsoncErrorCode.UnexpectedRootKind
                ? ConfigurationDiagnosticCode.UnexpectedRootKind
                : ConfigurationDiagnosticCode.JsoncSyntaxError;
            list[i] = new ConfigurationDiagnostic(
                Layer: layer,
                AnonymousSourceId: d.AnonymousSourceId ?? "source:unknown",
                Code: code,
                Line: d.Line,
                Column: d.Column,
                Offset: d.Offset,
                Length: d.Length,
                Severity: DiagnosticSeverity.Error,
                SettingKey: null,
                AnonymousFolderId: anonFolderId);
        }
        return list;
    }

    private static bool AreDiagnosticsEqual(
        IReadOnlyList<ConfigurationDiagnostic> left,
        IReadOnlyList<ConfigurationDiagnostic> right)
    {
        if (left.Count != right.Count)
            return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!Equals(left[i], right[i]))
                return false;
        }
        return true;
    }

    private ReliableFileWatcherOptions CreateWatcherOptions() => new()
    {
        DebounceDelay = options.DebounceDelay,
        Diagnostics = diagnosticSink,
        DiagnosticCategory = DiagnosticCategory,
        ScopeId = options.ScopeId,
        Epoch = WorkspaceEpoch,
    };

    private void InvokeSafely(Action callback, string eventName)
    {
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            diagnosticSink.RecordException(
                DiagnosticCategory,
                eventName,
                ex,
                scopeId: options.ScopeId,
                epoch: WorkspaceEpoch);
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref disposed))
            throw new ObjectDisposedException(nameof(ConfigurationService));
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
                return;
            disposed = true;
            watchingActive = false;
            SchemaRegistry.Changed -= OnSchemaChanged;

            if (userChannel is { } user)
            {
                userChannel = null;
                await user.DisposeAsync().ConfigureAwait(false);
            }

            await DisposeWorkspaceChannelsLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
        lifecycleGate.Dispose();
    }

    private sealed record ParsedCodeWorkspace(
        IReadOnlyList<WorkspaceFolderDescriptor> Folders,
        ConfigurationLayerData Settings)
    {
        public static ParsedCodeWorkspace Empty(
            string anonymousSourceId,
            IReadOnlyList<JsoncCommentSpan>? comments = null) =>
            new([], ConfigurationLayerData.Empty(anonymousSourceId) with { PreservedComments = comments ?? [] });
    }

    private sealed record FolderWatcherEntry(
        string FolderKey,
        WorkspaceFolderDescriptor Descriptor,
        string? AnonymousFolderId,
        FileHotReloadChannel<ConfigurationLayerData> Channel);
}
