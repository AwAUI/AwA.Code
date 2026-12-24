using System.Globalization;
using System.Text.Json;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Foundation;
using AwAUI.UI;
using CoreCommandDescriptor = AwA.Code.Core.Commands.CommandDescriptor;
using FoundationDiagnosticSeverity = AwA.Code.Core.Foundation.DiagnosticSeverity;

namespace AwA.Code.Desktop.Commanding;

internal sealed class WorkbenchCommandService :
    ICommandWindowLifetime,
    ICommandAuthorizationGuard,
    ICommandTargetValidator,
    ICommandDiagnosticSink,
    IDisposable
{
    private sealed record SyncedExtensionOwner(
        string ExtensionId,
        long CatalogGeneration,
        long CommandOwnerGeneration,
        string PackageSha256,
        string EntryDirectory,
        ExtensionCommandBinding Binding);

    private readonly Workbench owner;
    private readonly Lock syncGate = new();
    private readonly Dictionary<string, SyncedExtensionOwner> syncedExtensions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string OwnerId, long OwnerGeneration), ExtensionCommandBinding> bindingByCommandOwner = new();
    private readonly Dictionary<string, long> nextOwnerGenerationById = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CommandExecutionTrace> recentTraces = [];
    private Dictionary<string, ContextValue> configContextValues = new(StringComparer.Ordinal);
    private long configContextGeneration;

    private long focusEpoch = 1;
    private long lastCatalogVersion = -1;
    private long lastTrustRevision = -1;
    private long lastDynamicHostGeneration = -1;
    private string lastDynamicSignature = "";
    private bool builtInContributionsRegistered;
    private bool disposed;

    public WorkbenchCommandService(Workbench owner)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));

        ContextScope = new ContextKeyScope($"window:{owner.WindowId.Value}", ContextScopeLayer.Window);
        Commands = new WindowCommandPlatform(
            lifetime: this,
            contextKeys: ContextScope,
            authorizationGuard: this,
            targetValidator: this,
            diagnosticSink: this);
        Keybindings = new KeybindingPlatform(KeybindingPlatforms.Current());
        UserKeybindings = new UserKeybindingsManager(Keybindings);
        Menus = new MenuPlatform();
        Keybindings.RulesChanged += OnKeybindingsRulesChanged;

        RegisterBuiltInContributions();
        builtInContributionsRegistered = true;
        if (owner.Configuration is { Snapshot: { } initialConfigSnapshot })
            ApplyConfigurationSnapshot(initialConfigSnapshot);
        SyncContributions();
    }

    public ContextKeyScope ContextScope { get; }
    public WindowCommandPlatform Commands { get; }
    public KeybindingPlatform Keybindings { get; }
    public UserKeybindingsManager UserKeybindings { get; }
    public MenuPlatform Menus { get; }

    public string WindowId => owner.WindowId.Value;
    public long WorkspaceEpoch => owner.WorkspaceEpoch;
    public long FocusEpoch => Volatile.Read(ref focusEpoch);
    public bool IsAlive => !disposed && owner.WindowScope.IsActive && owner.UiDispatcher.IsAlive;
    public CancellationToken ShutdownToken => owner.WindowScope.LifetimeToken;

    public IReadOnlyList<CommandExecutionTrace> GetRecentTraces()
    {
        lock (syncGate)
            return recentTraces.ToArray();
    }

    public long NotifyFocusChanged()
    {
        var next = Interlocked.Increment(ref focusEpoch);
        Keybindings.ClearPendingChord(ChordClearReason.FocusChanged);
        owner.UpdatePendingChordHint(null);
        owner.ClosePeekViewIfSourceTabInactiveOnUi();
        return next;
    }

    public void SyncContributions(bool force = false)
    {
        if (disposed)
            return;

        var catalog = owner.ExtensionCatalog;
        var hostStatus = owner.GetCurrentHostStatusSnapshot();
        var trustRev = owner.ExtensionTrustRevision;
        var dynamicSig = hostStatus.IsRunning && hostStatus.Generation > 0
            ? $"{hostStatus.Generation}:{string.Join('\u001F', hostStatus.DynamicCommands)}"
            : "";

        lock (syncGate)
        {
            if (disposed)
                return;

            if (!force &&
                catalog.CatalogVersion == lastCatalogVersion &&
                trustRev == lastTrustRevision &&
                hostStatus.Generation == lastDynamicHostGeneration &&
                string.Equals(dynamicSig, lastDynamicSignature, StringComparison.Ordinal))
            {
                return;
            }

            SyncExtensionContributionsLocked(catalog);
            SyncDynamicHostCommandsLocked(hostStatus);

            lastCatalogVersion = catalog.CatalogVersion;
            lastTrustRevision = trustRev;
            lastDynamicHostGeneration = hostStatus.Generation;
            lastDynamicSignature = dynamicSig;
        }
    }

    public ContextKeySnapshot CaptureContextSnapshotOnUi(EditorTab? explicitTarget = null, bool forEditorContextMenu = false)
    {
        var values = owner.CollectContextValuesOnUi(explicitTarget, forEditorContextMenu);
        return new ContextKeySnapshot(values, ContextScope.Version);
    }

    public void RefreshWindowContextKeysOnUi()
    {
        if (disposed)
            return;

        var values = owner.CollectContextValuesOnUi(explicitTarget: null, forEditorContextMenu: false);
        var scopeOwner = CommandOwner.Builtin("workbench.context", 1);
        var existing = ContextScope.Snapshot();
        foreach (var key in existing.Keys)
        {
            if (!values.ContainsKey(key))
                ContextScope.Remove(key, scopeOwner);
        }

        foreach (var (key, value) in values)
        {
            ContextScope.Set(key, value, scopeOwner);
        }
    }

    public void ApplyConfigurationContextKeys(IReadOnlyDictionary<string, ContextValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (disposed)
            return;

        var normalized = new Dictionary<string, ContextValue>(values.Count, StringComparer.Ordinal);
        foreach (var (rawKey, value) in values)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || !value.IsSet)
                continue;
            var key = NormalizeConfigContextKey(rawKey);
            normalized[key] = value;
        }

        CommitConfigContextValues(normalized);
    }

    public void ApplyConfigurationContextKeys(IReadOnlyDictionary<string, JsonElement> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (disposed)
            return;

        var normalized = new Dictionary<string, ContextValue>(values.Count, StringComparer.Ordinal);
        foreach (var (rawKey, elem) in values)
        {
            if (string.IsNullOrWhiteSpace(rawKey))
                continue;
            FlattenJsonConfigValue(NormalizeConfigContextKey(rawKey), elem, normalized, depth: 0);
        }

        CommitConfigContextValues(normalized);
    }

    public void ApplyConfigurationContextKeys(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (disposed)
            return;

        var normalized = new Dictionary<string, ContextValue>(values.Count, StringComparer.Ordinal);
        foreach (var (rawKey, rawVal) in values)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || rawVal is null)
                continue;

            var key = NormalizeConfigContextKey(rawKey);
            if (rawVal is JsonElement elem)
            {
                FlattenJsonConfigValue(key, elem, normalized, depth: 0);
            }
            else if (TryConvertObjectToContextValue(rawVal, out var ctxVal))
            {
                normalized[key] = ctxVal;
            }
        }

        CommitConfigContextValues(normalized);
    }

    public void ApplyConfigurationSnapshot(
        ConfigurationSnapshot snapshot,
        Uri? resource = null,
        string? languageId = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (disposed)
            return;

        var candidateKeys = new HashSet<string>(snapshot.Schema.Definitions.Keys, StringComparer.Ordinal);
        var hostInit = snapshot.ToHostInitData();
        AddLayerKeys(candidateKeys, hostInit.Defaults.Keys);
        AddLayerKeys(candidateKeys, hostInit.Policy.Keys);
        AddLayerKeys(candidateKeys, hostInit.Application.Keys);
        AddLayerKeys(candidateKeys, hostInit.UserLocal.Keys);
        AddLayerKeys(candidateKeys, hostInit.UserRemote.Keys);
        AddLayerKeys(candidateKeys, hostInit.Workspace.Keys);
        AddLayerKeys(candidateKeys, hostInit.SessionOverrides.Keys);
        foreach (var folder in hostInit.Folders)
            AddLayerKeys(candidateKeys, folder.Model.Keys);

        var normalized = new Dictionary<string, ContextValue>(candidateKeys.Count, StringComparer.Ordinal);
        foreach (var key in candidateKeys)
        {
            if (snapshot.TryGetRaw(key, out var rawValue, resource, languageId))
                FlattenJsonConfigValue(NormalizeConfigContextKey(key), rawValue, normalized, depth: 0);
        }

        CommitConfigContextValues(normalized);
    }

    public void CopyConfigContextValuesInto(Dictionary<string, ContextValue> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (syncGate)
        {
            foreach (var (key, value) in configContextValues)
                target[key] = value;
        }
    }

    private void CommitConfigContextValues(Dictionary<string, ContextValue> normalized)
    {
        long nextGen;
        lock (syncGate)
        {
            if (disposed)
                return;
            configContextValues = normalized;
            nextGen = ++configContextGeneration;
        }

        var configOwner = CommandOwner.Builtin("workbench.config", nextGen);
        ContextScope.RevokeOwner("workbench.config", maxGeneration: nextGen - 1, includeChildren: false);
        foreach (var (key, value) in normalized)
            ContextScope.Set(key, value, configOwner);

        owner.NotifyKeybindingsChanged();
    }

    private static string NormalizeConfigContextKey(string rawKey)
    {
        var trimmed = rawKey.Trim();
        return trimmed.StartsWith("config.", StringComparison.Ordinal)
            ? trimmed
            : $"config.{trimmed}";
    }

    private static void AddLayerKeys(HashSet<string> target, IReadOnlyList<string> keys)
    {
        for (int i = 0; i < keys.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(keys[i]))
                target.Add(keys[i]);
        }
    }

    private static void FlattenJsonConfigValue(
        string key,
        JsonElement element,
        Dictionary<string, ContextValue> target,
        int depth)
    {
        if (depth > 8)
            return;

        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                target[key] = ContextValue.FromBoolean(true);
                break;
            case JsonValueKind.False:
                target[key] = ContextValue.FromBoolean(false);
                break;
            case JsonValueKind.String:
                if (element.GetString() is { } str)
                    target[key] = ContextValue.FromString(str);
                break;
            case JsonValueKind.Number:
                if (element.TryGetDouble(out var number) && !double.IsNaN(number) && !double.IsInfinity(number))
                    target[key] = ContextValue.FromNumber(number);
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (!string.IsNullOrWhiteSpace(prop.Name))
                        FlattenJsonConfigValue($"{key}.{prop.Name}", prop.Value, target, depth + 1);
                }
                break;
        }
    }

    private static bool TryConvertObjectToContextValue(object rawVal, out ContextValue value)
    {
        switch (rawVal)
        {
            case ContextValue cv when cv.IsSet:
                value = cv;
                return true;
            case bool b:
                value = ContextValue.FromBoolean(b);
                return true;
            case string s:
                value = ContextValue.FromString(s);
                return true;
            case int i:
                value = ContextValue.FromNumber(i);
                return true;
            case long l:
                value = ContextValue.FromNumber(l);
                return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d):
                value = ContextValue.FromNumber(d);
                return true;
            case float f when !float.IsNaN(f) && !float.IsInfinity(f):
                value = ContextValue.FromNumber(f);
                return true;
            case decimal m:
                value = ContextValue.FromNumber((double)m);
                return true;
            default:
                value = ContextValue.Unset;
                return false;
        }
    }

    private void OnKeybindingsRulesChanged(long rulesVersion)
    {
        if (disposed)
            return;

        owner.UpdatePendingChordHint(null);
        owner.NotifyKeybindingsChanged();
        if (builtInContributionsRegistered)
            owner.BumpKeybindingsUiRevisionOnUi();
    }

    public ResolvedMenu ResolveEditorContextMenuOnUi(EditorTab targetTab, out ContextKeySnapshot context)
    {
        SyncContributions();
        context = CaptureContextSnapshotOnUi(explicitTarget: targetTab, forEditorContextMenu: true);
        var targetContext = context;
        return Menus.ResolveMenu(
            MenuIds.EditorContext,
            targetContext,
            Commands,
            Keybindings,
            new MenuResolutionOptions
            {
                IncludeEmptySubmenus = false,
                SyncPermissionPreview = descriptor => PreviewCommandAuthorization(descriptor, targetTab),
            });
    }

    public string? GetPrimaryShortcutLabel(string commandId, IContextKeyLookup? context = null)
    {
        var bindings = Keybindings.GetEffectiveBindingsForCommand(commandId, context);
        if (bindings.Count == 0 || bindings[0].Sequence is not { } seq)
            return null;
        return seq.Format(Keybindings.HostPlatform);
    }

    public async ValueTask<CommandResult> ExecuteAsync(
        string commandId,
        CommandOrigin origin,
        CommandTarget? target = null,
        IReadOnlyList<object?>? arguments = null,
        string? expectedOwnerId = null,
        long? expectedOwnerGeneration = null,
        IContextKeyLookup? contextOverride = null,
        string? dispatchId = null,
        CancellationToken cancellation = default)
    {
        SyncContributions();

        // Guard against user keybinding overrides (or direct invocations) targeting a disabled,
        // untrusted, or unavailable extension command without ever starting the extension host.
        if (!Commands.TryGetDescriptor(commandId, out _))
        {
            var blockedExtensionResult = TryCreateBlockedExtensionCommandResult(commandId, origin);
            if (blockedExtensionResult is not null)
            {
                RecordExecution(new CommandExecutionTrace(
                    blockedExtensionResult.CorrelationId,
                    blockedExtensionResult.CommandId,
                    blockedExtensionResult.Origin,
                    blockedExtensionResult.Status,
                    blockedExtensionResult.DiagnosticCode,
                    blockedExtensionResult.Owner?.OwnerId,
                    blockedExtensionResult.Owner?.Generation,
                    TimeSpan.Zero,
                    blockedExtensionResult.EffectiveDiagnostics));
                return blockedExtensionResult;
            }
        }

        var effectiveContext = contextOverride;
        if (effectiveContext is null)
        {
            try
            {
                effectiveContext = await owner.InvokeOnUiAsync(
                    () => (IContextKeyLookup)CaptureContextSnapshotOnUi(explicitTarget: null, forEditorContextMenu: false),
                    cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new CommandResult(
                    CommandResultStatus.Cancelled,
                    commandId,
                    origin,
                    "cmd-cancelled",
                    CommandDiagnosticCode.Cancelled,
                    "命令在捕获上下文前已取消。");
            }
            catch (ObjectDisposedException)
            {
                return new CommandResult(
                    CommandResultStatus.Stale,
                    commandId,
                    origin,
                    "cmd-disposed",
                    CommandDiagnosticCode.WindowDisposed,
                    owner.L("cmdAuth.windowClosedIgnored"));
            }
        }

        var invocation = new CommandInvocation
        {
            CommandId = commandId,
            Origin = origin,
            WindowId = WindowId,
            WorkspaceEpoch = WorkspaceEpoch,
            Target = target,
            Arguments = arguments,
            ExpectedOwnerId = expectedOwnerId,
            ExpectedOwnerGeneration = expectedOwnerGeneration,
            ContextOverride = effectiveContext,
            DispatchId = dispatchId,
            CancellationToken = cancellation,
        };

        return await Commands.ExecuteAsync(invocation).ConfigureAwait(false);
    }

    public ValueTask<CommandAuthorizationDecision> AuthorizeAsync(
        CommandAuthorizationRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsAlive)
        {
            return ValueTask.FromResult(CommandAuthorizationDecision.Deny(
                CommandDiagnosticCode.WindowDisposed,
                owner.L("cmdAuth.windowClosedRejected")));
        }

        if (request.Descriptor.Owner.Source is CommandSourceKind.Extension or CommandSourceKind.DynamicHost)
        {
            var binding = ResolveExpectedBinding(request.Descriptor.Owner, request.Invocation);
            var validation = owner.ValidateExtensionCommandForExecution(
                request.Descriptor.Id,
                binding,
                out var failureMessage);

            if (validation != ExtensionCommandValidationStatus.Valid)
            {
                var code = validation switch
                {
                    ExtensionCommandValidationStatus.Disabled => CommandDiagnosticCode.CommandDisabled,
                    ExtensionCommandValidationStatus.Untrusted => CommandDiagnosticCode.ExtensionUntrusted,
                    ExtensionCommandValidationStatus.StaleGeneration => CommandDiagnosticCode.RegistrationGenerationMismatch,
                    ExtensionCommandValidationStatus.Disposed => CommandDiagnosticCode.WindowDisposed,
                    ExtensionCommandValidationStatus.NotFound => CommandDiagnosticCode.CommandNotFound,
                    _ => CommandDiagnosticCode.Unauthorized,
                };
                return ValueTask.FromResult(CommandAuthorizationDecision.Deny(code, failureMessage));
            }
        }

        if (request.Descriptor.RequiresWritePermission)
        {
            return AuthorizeWritePermissionAsync(request.Invocation.Target, cancellationToken);
        }

        return ValueTask.FromResult(CommandAuthorizationDecision.Allow);
    }

    private async ValueTask<CommandAuthorizationDecision> AuthorizeWritePermissionAsync(
        CommandTarget? target,
        CancellationToken cancellationToken)
    {
        try
        {
            var isReadOnly = await owner.InvokeOnUiAsync(
                () => owner.IsTargetReadOnlyOnUi(target),
                cancellationToken).ConfigureAwait(false);
            if (isReadOnly)
            {
                return CommandAuthorizationDecision.Deny(
                    CommandDiagnosticCode.TargetReadOnly,
                    owner.L("cmdAuth.targetReadOnly"));
            }
            return CommandAuthorizationDecision.Allow;
        }
        catch (ObjectDisposedException)
        {
            return CommandAuthorizationDecision.Deny(CommandDiagnosticCode.WindowDisposed, owner.L("cmdAuth.windowClosed"));
        }
    }

    public async ValueTask<CommandTargetValidationResult> ValidateTargetAsync(
        CommandDescriptor descriptor,
        CommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.Target is null)
            return CommandTargetValidationResult.Valid;

        if (!IsAlive)
            return CommandTargetValidationResult.Stale(CommandDiagnosticCode.WindowDisposed, owner.L("cmdAuth.windowClosed"));

        try
        {
            var valid = await owner.InvokeOnUiAsync(
                () => owner.IsCapturedTargetStillValidOnUi(invocation.Target),
                cancellationToken).ConfigureAwait(false);
            return valid
                ? CommandTargetValidationResult.Valid
                : CommandTargetValidationResult.Stale(CommandDiagnosticCode.TargetStale, owner.L("cmdAuth.targetStale"));
        }
        catch (ObjectDisposedException)
        {
            return CommandTargetValidationResult.Stale(CommandDiagnosticCode.WindowDisposed, owner.L("cmdAuth.windowClosed"));
        }
    }

    public void RecordExecution(CommandExecutionTrace trace)
    {
        lock (syncGate)
        {
            recentTraces.Add(trace);
            if (recentTraces.Count > 256)
                recentTraces.RemoveAt(0);
        }

        var severity = trace.Status switch
        {
            CommandResultStatus.Failed => FoundationDiagnosticSeverity.Error,
            CommandResultStatus.Stale or CommandResultStatus.Unauthorized or CommandResultStatus.Rejected => FoundationDiagnosticSeverity.Warning,
            _ => FoundationDiagnosticSeverity.Info,
        };

        owner.Diagnostics.RecordEvent(
            DiagnosticCategories.Commands,
            $"command.{trace.Status.ToString().ToLowerInvariant()}",
            severity,
            scopeId: WindowId,
            epoch: WorkspaceEpoch,
            duration: trace.Duration,
            errorKind: trace.DiagnosticCode == CommandDiagnosticCode.None ? null : trace.DiagnosticCode.ToString(),
            anonymousTargetId: DiagnosticSanitizer.SanitizeToken(trace.CommandId),
            operationId: trace.CorrelationId);
    }

    public void Dispose()
    {
        lock (syncGate)
        {
            if (disposed)
                return;
            disposed = true;
            syncedExtensions.Clear();
            bindingByCommandOwner.Clear();
        }

        Keybindings.RulesChanged -= OnKeybindingsRulesChanged;
        Keybindings.Dispose();
        Menus.Dispose();
        Commands.Dispose();
        ContextScope.Dispose();
    }

    private CommandResult? TryCreateBlockedExtensionCommandResult(string commandId, CommandOrigin origin)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return null;

        var normalizedId = commandId.Trim();
        var catalog = owner.ExtensionCatalog;
        foreach (var ext in catalog.Extensions)
        {
            bool declaresCommand = false;
            foreach (var contributed in ext.Commands)
            {
                if (string.Equals(contributed.CommandId, normalizedId, StringComparison.Ordinal))
                {
                    declaresCommand = true;
                    break;
                }
            }

            if (!declaresCommand)
                continue;

            var extOwner = CommandOwner.Extension(ext.ExtensionId, Math.Max(1, ext.Generation));
            if (!ext.IsEnabled || !ext.IsAvailable)
            {
                return new CommandResult(
                    CommandResultStatus.Disabled,
                    normalizedId,
                    origin,
                    $"cmd-ext-disabled-{Guid.NewGuid():N}",
                    CommandDiagnosticCode.CommandDisabled,
                    owner.L("cmdAuth.extensionDisabled", ext.ExtensionId),
                    Owner: extOwner);
            }

            if (!owner.IsExtensionDescriptorTrusted(ext))
            {
                return new CommandResult(
                    CommandResultStatus.Unauthorized,
                    normalizedId,
                    origin,
                    $"cmd-ext-untrusted-{Guid.NewGuid():N}",
                    CommandDiagnosticCode.ExtensionUntrusted,
                    owner.L("cmdAuth.extensionUntrusted", ext.ExtensionId),
                    Owner: extOwner);
            }
        }

        return null;
    }

    private CommandAuthorizationDecision PreviewCommandAuthorization(CommandDescriptor descriptor, EditorTab targetTab)
    {
        if (descriptor.RequiresWritePermission && owner.IsTabReadOnlyOnUi(targetTab))
            return CommandAuthorizationDecision.Deny(CommandDiagnosticCode.TargetReadOnly, owner.L("scm.readOnly"));

        if (descriptor.Owner.Source is CommandSourceKind.Extension or CommandSourceKind.DynamicHost)
        {
            var binding = ResolveExpectedBinding(descriptor.Owner, invocation: null);
            var status = owner.ValidateExtensionCommandForExecution(descriptor.Id, binding, out var reason);
            if (status != ExtensionCommandValidationStatus.Valid)
                return CommandAuthorizationDecision.Deny(CommandDiagnosticCode.ExtensionUntrusted, reason);
        }

        return CommandAuthorizationDecision.Allow;
    }

    private ExtensionCommandBinding? ResolveExpectedBinding(CommandOwner ownerIdentity, CommandInvocation? invocation)
    {
        lock (syncGate)
        {
            if (invocation?.ExpectedOwnerId is { Length: > 0 } expOwner &&
                invocation.ExpectedOwnerGeneration is long expGen)
            {
                if (bindingByCommandOwner.TryGetValue((expOwner, expGen), out var exact))
                    return exact;

                return new ExtensionCommandBinding(
                    OwnerId: expOwner,
                    Generation: expGen,
                    IsDynamicHost: ownerIdentity.Source == CommandSourceKind.DynamicHost);
            }

            if (bindingByCommandOwner.TryGetValue((ownerIdentity.OwnerId, ownerIdentity.Generation), out var byOwner))
                return byOwner;
        }

        if (ownerIdentity.Source == CommandSourceKind.DynamicHost)
            return new ExtensionCommandBinding(ownerIdentity.OwnerId, ownerIdentity.Generation, IsDynamicHost: true);

        return null;
    }

    private void SyncExtensionContributionsLocked(ExtensionCatalogSnapshot catalog)
    {
        var trustedMap = new Dictionary<string, InstalledExtensionDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in catalog.AvailableExtensions)
        {
            if (ext.IsEnabled && owner.IsExtensionDescriptorTrusted(ext))
                trustedMap[ext.ExtensionId] = ext;
        }

        // 1. Revoke removed, disabled, untrusted, or modified extensions.
        var toRemove = new List<string>();
        foreach (var (extId, synced) in syncedExtensions)
        {
            if (!trustedMap.TryGetValue(extId, out var live) ||
                live.Generation != synced.CatalogGeneration ||
                !string.Equals(live.PackageSha256, synced.PackageSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(live.EntryDirectory), synced.EntryDirectory, StringComparison.Ordinal))
            {
                toRemove.Add(extId);
            }
        }

        foreach (var extId in toRemove)
        {
            syncedExtensions.Remove(extId);
            Commands.RevokeOwner(extId);
            Keybindings.RevokeOwner(extId);
            Menus.RevokeOwner(extId);
        }

        // 2. Register newly trusted/updated extensions declaratively without starting the host.
        var trustedCommands = owner.GetTrustedAvailableCommands(catalog);
        var trustedKeybindings = owner.GetTrustedAvailableKeybindings(catalog);
        var trustedMenus = owner.GetTrustedAvailableMenus(catalog);
        var trustedSubmenus = owner.GetTrustedAvailableSubmenus(catalog);

        foreach (var (extId, ext) in trustedMap)
        {
            if (syncedExtensions.ContainsKey(extId))
                continue;

            var cmdOwnerGen = nextOwnerGenerationById.TryGetValue(extId, out var prevGen) ? prevGen + 1 : Math.Max(1, ext.Generation);
            nextOwnerGenerationById[extId] = cmdOwnerGen;

            var cmdOwner = CommandOwner.Extension(ext.ExtensionId, cmdOwnerGen);
            var fullEntryDir = Path.GetFullPath(ext.EntryDirectory);
            var binding = new ExtensionCommandBinding(
                OwnerId: ext.ExtensionId,
                Generation: ext.Generation,
                PackageSha256: ext.PackageSha256,
                EntryDirectory: fullEntryDir,
                IsDynamicHost: false);

            bindingByCommandOwner[(cmdOwner.OwnerId, cmdOwner.Generation)] = binding;

            foreach (var cmd in trustedCommands)
            {
                if (!string.Equals(cmd.ExtensionId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var capturedCmdId = cmd.CommandId;
                var capturedBinding = binding;
                var descriptor = new CoreCommandDescriptor
                {
                    Id = capturedCmdId,
                    Owner = cmdOwner,
                    Title = cmd.Title,
                    Category = cmd.Category,
                    ShortTitle = cmd.ShortTitle,
                    Enablement = WhenExpression.ParseOptional(cmd.Enablement),
                };

                Commands.TryRegister(descriptor, ctx => ExecuteContributedExtensionCommandAsync(ctx, capturedCmdId, capturedBinding));
            }

            foreach (var kb in trustedKeybindings)
            {
                if (!string.Equals(kb.ExtensionId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var rule = KeybindingRule.FromRaw(
                    owner: cmdOwner,
                    rawCommandId: kb.CommandId,
                    key: kb.Key,
                    mac: kb.Mac,
                    win: kb.Win,
                    linux: kb.Linux,
                    when: kb.When,
                    source: KeybindingSource.Extension,
                    targetPlatform: Keybindings.HostPlatform,
                    ruleId: $"{ext.ExtensionId}:{cmdOwnerGen}:kb:{kb.DeclarationOrder}:{kb.CommandId}",
                    arguments: DesktopKeyMapper.ParseArgumentsJson(kb.ArgsJson));

                Keybindings.Register(rule);
            }

            foreach (var sub in trustedSubmenus)
            {
                if (!string.Equals(sub.ExtensionId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                Menus.TryRegisterSubmenu(new SubmenuContribution(
                    SubmenuId: sub.SubmenuId,
                    Owner: cmdOwner,
                    Label: sub.Label,
                    Icon: sub.Icon));
            }

            foreach (var menu in trustedMenus)
            {
                if (!string.Equals(menu.ExtensionId, ext.ExtensionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var rawGroup = !string.IsNullOrWhiteSpace(menu.Group) ? menu.Group : menu.GroupName;
                double? explicitOrder = menu.GroupOrder.HasValue ? menu.GroupOrder.Value : null;
                var contribId = $"{ext.ExtensionId}:{cmdOwnerGen}:menu:{menu.DeclarationOrder}:{menu.MenuId}:{menu.TargetId}";

                var contribution = menu.Kind == ExtensionMenuItemKind.Submenu
                    ? MenuContribution.ForSubmenu(
                        owner: cmdOwner,
                        menuId: menu.MenuId,
                        submenuId: menu.SubmenuId ?? string.Empty,
                        group: rawGroup,
                        when: menu.When,
                        order: explicitOrder,
                        contributionId: contribId)
                    : MenuContribution.ForCommand(
                        owner: cmdOwner,
                        menuId: menu.MenuId,
                        commandId: menu.CommandId ?? string.Empty,
                        group: rawGroup,
                        when: menu.When,
                        order: explicitOrder,
                        altCommandId: menu.AltCommandId,
                        contributionId: contribId);

                Menus.RegisterItem(contribution);
            }

            syncedExtensions[extId] = new SyncedExtensionOwner(
                ext.ExtensionId,
                ext.Generation,
                cmdOwnerGen,
                ext.PackageSha256,
                fullEntryDir,
                binding);
        }
    }

    private void SyncDynamicHostCommandsLocked(ExtensionHostStatusSnapshot hostStatus)
    {
        if (lastDynamicHostGeneration > 0 &&
            (!hostStatus.IsRunning || hostStatus.Generation != lastDynamicHostGeneration))
        {
            Commands.RevokeOwner($"extHost:{lastDynamicHostGeneration}");
        }

        if (!hostStatus.IsRunning || hostStatus.Generation <= 0)
            return;

        var dynOwner = CommandOwner.DynamicHost(hostStatus.Generation);
        var binding = new ExtensionCommandBinding(dynOwner.OwnerId, hostStatus.Generation, IsDynamicHost: true);
        bindingByCommandOwner[(dynOwner.OwnerId, dynOwner.Generation)] = binding;

        // Reconcile current dynamic command set for this generation.
        var desired = new HashSet<string>(hostStatus.DynamicCommands, StringComparer.Ordinal);
        foreach (var existing in Commands.Snapshot())
        {
            if (existing.Owner.Source == CommandSourceKind.DynamicHost &&
                existing.Owner.HasSameOwnerId(dynOwner) &&
                !desired.Contains(existing.Id))
            {
                // Revoke stale dynamic commands removed from the running host.
                Commands.RevokeOwner(dynOwner.OwnerId, dynOwner.Generation);
                break;
            }
        }

        foreach (var cmdId in hostStatus.DynamicCommands)
        {
            if (Commands.TryGetDescriptor(cmdId, out _))
                continue;

            var capturedCmdId = cmdId;
            var descriptor = new CoreCommandDescriptor
            {
                Id = capturedCmdId,
                Owner = dynOwner,
                Title = capturedCmdId,
            };
            Commands.TryRegister(descriptor, ctx => ExecuteContributedExtensionCommandAsync(ctx, capturedCmdId, binding));
        }
    }

    private async ValueTask<object?> ExecuteContributedExtensionCommandAsync(
        CommandExecutionContext context,
        string commandId,
        ExtensionCommandBinding binding)
    {
        if (!context.IsStillValid(out var staleCode))
            throw new OperationCanceledException($"Command '{commandId}' became stale ({staleCode}) before execution.");

        if (context.Invocation.Target is { EditorId: { Length: > 0 } } target)
        {
            var focusedTarget = await owner.InvokeOnUiAsync(
                () => owner.ActivateCapturedTargetPreservingSelectionOnUi(target),
                context.CancellationToken).ConfigureAwait(false);
            if (!focusedTarget)
                throw new InvalidOperationException("目标编辑器视图在执行前已关闭或失效。");
        }

        var args = context.Invocation.Arguments is { Count: > 0 } list ? list.ToArray() : null;
        return await owner.ExecuteBoundExtensionCommandAsync(commandId, args, binding, context.CancellationToken).ConfigureAwait(false);
    }

    private void RegisterBuiltInContributions()
    {
        var builtinOwner = CommandOwner.Builtin("workbench", 1);
        const string noOverlay = "!inQuickInput && !inCommandPalette && !modalDialogOpen";

        // Display locale is fixed for the process lifetime; resolve built-in titles once at registration
        // so menus/palette honor the display language, falling back to the zh default when a key is missing.
        string CmdTitle(string commandId, string zhFallback)
        {
            var localized = owner.Localizer.Get("command." + commandId);
            return string.IsNullOrEmpty(localized) ? zhFallback : localized;
        }

        void RegisterUi(
            string id,
            string title,
            Action<CommandExecutionContext> action,
            string? enablement = null,
            bool requiresWrite = false,
            CommandConcurrencyPolicy concurrency = CommandConcurrencyPolicy.AllowConcurrent,
            CommandConcurrencyScope concurrencyScope = CommandConcurrencyScope.Command,
            string? keybinding = null,
            string? keyWhen = null)
        {
            var desc = new CoreCommandDescriptor
            {
                Id = id,
                Owner = builtinOwner,
                Title = CmdTitle(id, title),
                Enablement = WhenExpression.ParseOptional(enablement),
                RequiresWritePermission = requiresWrite,
                Concurrency = concurrency,
                ConcurrencyScope = concurrencyScope,
            };

            Commands.Register(desc, async ctx =>
            {
                await owner.InvokeOnUiAsync(() =>
                {
                    if (!ctx.IsStillValid(out _))
                        return false;
                    action(ctx);
                    return true;
                }, ctx.CancellationToken).ConfigureAwait(false);
                return null;
            });

            if (!string.IsNullOrWhiteSpace(keybinding))
            {
                Keybindings.Register(KeybindingRule.FromRaw(
                    owner: builtinOwner,
                    rawCommandId: id,
                    key: keybinding,
                    mac: null,
                    win: null,
                    linux: null,
                    when: keyWhen ?? noOverlay,
                    source: KeybindingSource.Builtin,
                    targetPlatform: Keybindings.HostPlatform));
            }
        }

        RegisterUi(
            "workbench.action.showCommands",
            "视图: 显示所有命令",
            _ => owner.OpenCommandPaletteOnUi(),
            keybinding: "f1",
            keyWhen: noOverlay);
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.showCommands",
            key: "primary+shift+p",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform,
            ruleId: "workbench:1:showCommands:primary+shift+p"));

        RegisterUi(
            "workbench.action.files.openFile",
            "文件: 打开文件",
            _ => owner.OpenFilePickerFromCommandOnUi(),
            keybinding: "primary+o",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.files.openFolder",
            "文件: 打开文件夹",
            _ => owner.OpenFolderPickerFromCommandOnUi());

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.closeFolder",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.closeFolder", "文件: 关闭文件夹"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.CloseFolderAsync(discardDirty: false, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.closeFolder",
            key: "primary+k f",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform,
            ruleId: "workbench:1:closeFolder:primary+k f"));

        RegisterUi(
            "workbench.action.quickOpen",
            "文件: 快速打开...",
            _ => owner.OpenQuickOpen(""),
            keybinding: "primary+p",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.gotoLine",
            "编辑: 转到行/列...",
            _ => owner.OpenQuickOpen(":"),
            keybinding: "primary+g",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.gotoSymbol",
            "编辑: 转到文件中的符号...",
            _ => owner.OpenQuickOpen("@"),
            keybinding: "primary+shift+o",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.findInFiles",
            "搜索: 在文件中查找",
            _ => owner.OpenSearchSidebarFromCommandOnUi(expandReplace: false),
            keybinding: "primary+shift+f",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.replaceInFiles",
            "搜索: 在文件中替换",
            _ => owner.OpenSearchSidebarFromCommandOnUi(expandReplace: true),
            keybinding: "primary+shift+h",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.view.scm",
            "视图: 显示源代码管理",
            _ => owner.OpenSourceControlSidebarFromCommandOnUi(),
            keybinding: "ctrl+shift+g",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.view.debug",
            "视图: 显示运行和调试",
            _ => owner.OpenDebugSidebarFromCommandOnUi(),
            keybinding: "primary+shift+d",
            keyWhen: noOverlay);

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.debug.start",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.debug.start", "调试: 启动/继续调试"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.StartOrContinueDebugFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.debug.start",
            key: "f5",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.debug.stop",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.debug.stop", "调试: 停止"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                await owner.StopDebugAsync(ctx.CancellationToken).ConfigureAwait(false);
                return null;
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.debug.stop",
            key: "shift+f5",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.debug.restart",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.debug.restart", "调试: 重启"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.RestartDebugSessionAsync(ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.debug.restart",
            key: "primary+shift+f5",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.debug.pause",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.debug.pause", "调试: 暂停"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.PauseDebugAsync(ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.debug.pause",
            key: "f6",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.debug.stepOver",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.debug.stepOver", "调试: 单步跳过"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.StepOverDebugAsync(ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.debug.stepOver",
            key: "f10",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.debug.stepInto",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.debug.stepInto", "调试: 单步调试"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.StepIntoDebugAsync(ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.debug.stepInto",
            key: "f11",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.debug.stepOut",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.debug.stepOut", "调试: 单步跳出"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.StepOutDebugAsync(ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.debug.stepOut",
            key: "shift+f11",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        // Intentionally registered without a default F9 keybinding so third-party extensions (e.g. Sort Lines)
        // and user keybindings retain clean bare-F9 dispatch without collision.
        RegisterUi(
            "editor.debug.action.toggleBreakpoint",
            "调试: 切换断点",
            ctx => owner.ToggleBreakpointOnTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "workbench.debug.action.toggleRepl",
            "视图: 切换调试控制台",
            _ => owner.ToggleBottomPanelTab(Workbench.DebugConsoleBottomPanelTabId));

        RegisterUi(
            "workbench.action.debug.configure",
            "调试: 打开/创建 launch.json",
            _ => owner.TriggerOpenOrCreateLaunchJsonFromUi());

        RegisterUi(
            "debug.addConfiguration",
            "调试: 添加配置...",
            _ => owner.TriggerCreateOrAddLaunchConfigFromUi());

        RegisterUi(
            "workbench.action.tasks.runTask",
            "任务: 运行任务",
            _ => owner.OpenRunTaskQuickPickOnUi());

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.tasks.build",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.tasks.build", "任务: 运行生成任务"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                if (!owner.IsWorkspaceTrusted &&
                    ctx.Invocation.Origin is CommandOrigin.Keybinding or CommandOrigin.Palette or CommandOrigin.Toolbar or CommandOrigin.Menu)
                {
                    await owner.InvokeOnUiAsync(() =>
                    {
                        owner.TriggerRunDefaultBuildTaskFromUi();
                        return true;
                    }, ctx.CancellationToken).ConfigureAwait(false);
                    return null;
                }
                return await owner.RunDefaultBuildTaskAsync(ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.tasks.build",
            key: "primary+shift+b",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.tasks.reRunTask",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.tasks.reRunTask", "任务: 重新运行上一个任务"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.ReRunLastTaskAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.tasks.terminate",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.tasks.terminate", "任务: 终止运行中的任务"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                await owner.TerminateActiveTasksAsync(ctx.CancellationToken).ConfigureAwait(false);
                return null;
            });

        RegisterUi(
            Workbench.ConfigureLocaleCommand,
            owner.L("locale.title"),
            _ => owner.OpenDisplayLanguagePickerOnUi());

        RegisterUi(
            "workbench.action.openSettings",
            "首选项: 打开设置",
            _ => owner.OpenSettingsOnUi(),
            keybinding: "primary+,",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.openSettings2",
            "首选项: 打开设置 (UI)",
            _ => owner.OpenSettingsOnUi());

        RegisterUi(
            "workbench.action.openSettingsEditor",
            "首选项: 在编辑器标签页中打开设置",
            _ => owner.OpenSettingsEditorTabFromCommandOnUi());

        RegisterUi(
            "workbench.action.toggleManageMenu",
            "工作台: 打开管理菜单",
            _ => owner.ToggleManageMenuOnUi());

        RegisterUi(
            "workbench.action.manageTrust",
            "工作区: 管理工作区信任",
            _ => owner.ManageWorkspaceTrustFromUi());

        RegisterUi(
            "workbench.action.clearNotifications",
            "通知: 清除所有通知",
            _ => owner.ClearAllNotificationsOnUi());

        RegisterUi(
            "update.checkForUpdates",
            "检查更新...",
            _ => owner.TriggerCheckForUpdatesFromUi());

        RegisterUi(
            "update.downloadUpdate",
            "下载更新",
            _ => owner.DownloadUpdateFromUi());

        RegisterUi(
            "update.restartToUpdate",
            "重启以更新",
            _ => owner.RestartToUpdateFromUi());

        RegisterUi(
            "update.showCurrentReleaseNotes",
            "显示发行说明",
            _ => owner.ShowReleaseNotesOnUi());

        RegisterUi(
            "workbench.action.showAboutDialog",
            "帮助: 关于 AwA Code",
            _ => owner.OpenAboutDialogOnUi());

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.developer.showMemoryStatus",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.developer.showMemoryStatus", "开发者: 显示性能与内存占用"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.InvokeOnUiAsync(
                    () => owner.ShowMemoryStatusFromDeveloperCommandOnUi(),
                    ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.developer.trimMemory",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.developer.trimMemory", "开发者: 释放内存缓存"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.InvokeOnUiAsync(
                    () => owner.TrimMemoryCachesFromDeveloperCommandOnUi(),
                    ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.installCommandLine",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.installCommandLine", "Shell 命令: 在 PATH 中安装 'awacode' 命令 (Install 'awacode' command in PATH)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.InstallShellCommandInPathAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.uninstallCommandLine",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.uninstallCommandLine", "Shell 命令: 从 PATH 中卸载 'awacode' 命令 (Uninstall 'awacode' command from PATH)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.UninstallShellCommandFromPathAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "vscode.open",
                Owner = builtinOwner,
                Title = CmdTitle("vscode.open", "打开资源 (vscode.open)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.ExecuteVsCodeOpenCommandAsync(ctx.Invocation.Arguments, ctx.CancellationToken)
                    .ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId,
                Owner = builtinOwner,
                Title = CmdTitle(LanguageFeatures.WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId, "CodeLens: 显示引用"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return Array.Empty<object>();
                return await owner.ShowCodeLensReferencesFromCommandAsync(ctx.Invocation.Arguments, ctx.CancellationToken).ConfigureAwait(false);
            });

        RegisterUi(
            "workbench.action.openSettingsJson",
            "首选项: 打开用户设置 (JSON)",
            _ => owner.OpenSettingsJsonInEditorOnUi(workspaceScope: false));

        RegisterUi(
            "workbench.action.openWorkspaceSettingsFile",
            "首选项: 打开工作区设置 (JSON)",
            _ => owner.OpenSettingsJsonInEditorOnUi(workspaceScope: true));

        RegisterUi(
            "workbench.action.openGlobalKeybindingsFile",
            "首选项: 打开键盘快捷方式 (JSON)",
            _ => owner.OpenKeybindingsJsonFileOnUi());

        RegisterUi(
            "explorer.newFile",
            "资源管理器: 新建文件",
            _ => owner.StartExplorerNewFileFromCommandOnUi());

        RegisterUi(
            "explorer.newFolder",
            "资源管理器: 新建文件夹",
            _ => owner.StartExplorerNewFolderFromCommandOnUi());

        const string explorerFocus = "explorerResourceFocus";
        RegisterUi("explorer.rename", "资源管理器: 重命名", _ => owner.RunFocusedExplorerActionOnUi("rename"),
            enablement: explorerFocus, keybinding: "f2", keyWhen: $"{noOverlay} && {explorerFocus}");
        RegisterUi("explorer.delete", "资源管理器: 删除", _ => owner.RunFocusedExplorerActionOnUi("delete"),
            enablement: explorerFocus,
            keybinding: OperatingSystem.IsMacOS() ? "primary+backspace" : "delete", keyWhen: $"{noOverlay} && {explorerFocus}");
        RegisterUi("explorer.cut", "资源管理器: 剪切", _ => owner.RunFocusedExplorerActionOnUi("cut"),
            enablement: explorerFocus, keybinding: "primary+x", keyWhen: $"{noOverlay} && {explorerFocus}");
        RegisterUi("explorer.copy", "资源管理器: 复制", _ => owner.RunFocusedExplorerActionOnUi("copy"),
            enablement: explorerFocus, keybinding: "primary+c", keyWhen: $"{noOverlay} && {explorerFocus}");
        RegisterUi("explorer.paste", "资源管理器: 粘贴", _ => owner.RunFocusedExplorerActionOnUi("paste"),
            enablement: $"{explorerFocus} && explorerHasFileClipboard",
            keybinding: "primary+v", keyWhen: $"{noOverlay} && {explorerFocus} && explorerHasFileClipboard");

        RegisterUi(
            "workbench.action.files.save",
            "文件: 保存",
            ctx => owner.SaveTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff && !editorReadonly",
            requiresWrite: true,
            concurrency: CommandConcurrencyPolicy.QueuePerKey,
            concurrencyScope: CommandConcurrencyScope.Document,
            keybinding: "primary+s",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "actions.find",
            "编辑: 查找",
            ctx => owner.ShowFindOnTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "editor.action.triggerSuggest",
            "编辑: 触发建议",
            ctx => owner.TriggerSuggestOnTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff && !editorReadonly",
            requiresWrite: true);

        RegisterUi(
            "editor.action.triggerParameterHints",
            "触发参数提示",
            ctx => owner.TriggerParameterHintsOnTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff",
            keybinding: "primary+shift+space",
            keyWhen: $"{noOverlay} && editorTextFocus");

        RegisterUi(
            "editor.action.insertSnippet",
            "插入代码片段...",
            ctx => owner.OpenInsertSnippetQuickPickOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff && !editorReadonly",
            requiresWrite: true);

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.showHover",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.showHover", "编辑: 显示悬停"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.ShowHoverOnTargetTabFromCommandAsync(ctx.Invocation.Target, explicitPosition: null, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.showHover",
            key: "primary+k primary+i",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.quickFix",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.quickFix", "编辑: 快速修复..."),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff && !editorReadonly"),
                RequiresWritePermission = true,
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.OpenCodeActionsUiFromCommandAsync(ctx.Invocation.Target, onlyKind: null, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.quickFix",
            key: "primary+.",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus && !editorReadonly",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.refactor",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.refactor", "编辑: 重构..."),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff && !editorReadonly"),
                RequiresWritePermission = true,
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.OpenCodeActionsUiFromCommandAsync(ctx.Invocation.Target, onlyKind: "refactor", ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.sourceAction",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.sourceAction", "编辑: 源代码操作..."),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff && !editorReadonly"),
                RequiresWritePermission = true,
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.OpenCodeActionsUiFromCommandAsync(ctx.Invocation.Target, onlyKind: "source", ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.rename",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.rename", "编辑: 重命名符号"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff && !editorReadonly"),
                RequiresWritePermission = true,
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.OpenRenameUiFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.rename",
            key: "f2",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus && !editorReadonly",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.revealDefinition",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.revealDefinition", "编辑: 转到定义"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.RevealDefinitionOnTargetTabFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.revealDefinition",
            key: "f12",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.goToReferences",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.goToReferences", "编辑: 转到引用"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return Array.Empty<object>();
                return await owner.GoToReferencesAndShowPanelFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.goToReferences",
            key: "shift+alt+f12",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.referenceSearch.trigger",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.referenceSearch.trigger", "编辑: 速览引用"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.PeekReferencesOnTargetTabFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.referenceSearch.trigger",
            key: "shift+f12",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.formatDocument",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.formatDocument", "编辑: 格式化文档"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff && !editorReadonly"),
                RequiresWritePermission = true,
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.FormatActiveDocumentWithFallbackAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.formatDocument",
            key: "shift+alt+f",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus && !editorReadonly",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        RegisterUi(
            "workbench.action.togglePanel",
            "视图: 切换底部面板",
            _ => owner.ToggleBottomPanel(),
            keybinding: "primary+j",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.actions.view.problems",
            "视图: 问题",
            _ => owner.OpenProblemsPanel(),
            keybinding: "primary+shift+m",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.problems.focus",
            "视图: 聚焦问题面板",
            _ => owner.OpenProblemsPanel());

        RegisterUi(
            "workbench.action.closePanel",
            "视图: 关闭底部面板",
            _ => owner.CloseBottomPanel());

        RegisterUi(
            "workbench.action.output.toggleOutput",
            "视图: 切换输出",
            _ => owner.ToggleBottomPanelTab(Workbench.OutputBottomPanelTabId));

        RegisterUi(
            "workbench.action.terminal.toggleTerminal",
            "视图: 切换终端",
            _ => owner.ToggleTerminalFromCommandOnUi(),
            keybinding: "ctrl+`",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.terminal.new",
            "终端: 创建新终端",
            _ => owner.NewTerminalFromCommandOnUi(),
            keybinding: "ctrl+shift+`",
            keyWhen: noOverlay);

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.refresh",
                Owner = builtinOwner,
                Title = CmdTitle("git.refresh", "Git: 刷新"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.RefreshGitStatusFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.stageAll",
                Owner = builtinOwner,
                Title = CmdTitle("git.stageAll", "Git: 暂存所有更改"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.StageAllGitChangesFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.unstageAll",
                Owner = builtinOwner,
                Title = CmdTitle("git.unstageAll", "Git: 取消暂存所有更改"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.UnstageAllGitChangesFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.marker.next",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.marker.next", "编辑: 转到下一个问题"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.NavigateToNextProblemAsync(backwards: false, currentFileOnly: false, cancellation: ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.marker.next",
            key: "f8",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.marker.prev",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.marker.prev", "编辑: 转到上一个问题"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.NavigateToNextProblemAsync(backwards: true, currentFileOnly: false, cancellation: ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.marker.prev",
            key: "shift+f8",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.restartLanguageServers",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.restartLanguageServers", "语言服务器: 重启语言服务器"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                await owner.RestartLanguageServersFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
                return null;
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.trustWorkspace",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.trustWorkspace", "工作区: 信任当前工作区"),
                Enablement = WhenExpression.ParseOptional("!isWorkspaceTrusted"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                await owner.TrustWorkspaceFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
                return null;
            });

        RegisterUi(
            "workbench.action.compareSaved",
            "文件: 与已保存版本比较",
            ctx => owner.CompareTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "workbench.action.returnToEditor",
            "视图: 返回编辑器",
            ctx => owner.ReturnToEditorFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && activeEditorIsDiff");

        RegisterUi(
            "workbench.action.splitEditorRight",
            "视图: 向右拆分编辑器",
            ctx => owner.SplitTargetTabRightFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && activeEditorCanSplit && !activeEditorIsDiff",
            keybinding: "primary+\\",
            keyWhen: $"{noOverlay} && activeEditor && activeEditorCanSplit && !activeEditorIsDiff");

        RegisterUi(
            "workbench.action.splitEditorDown",
            "视图: 向下拆分编辑器",
            ctx => owner.SplitTargetTabDownFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && activeEditorCanSplit && !activeEditorIsDiff");

        RegisterUi(
            "workbench.action.closeActiveEditor",
            "文件: 关闭编辑器",
            ctx => owner.CloseTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor",
            keybinding: "primary+w",
            keyWhen: $"{noOverlay} && activeEditor");

        RegisterUi(
            "workbench.action.focusFirstEditorGroup",
            "视图: 聚焦第一个编辑器组",
            _ => owner.FocusEditorGroupFromCommandOnUi(0),
            enablement: "activeEditorGroupCount != 1",
            keybinding: "primary+1",
            keyWhen: $"{noOverlay} && activeEditorGroupCount != 1");

        RegisterUi(
            "workbench.action.focusSecondEditorGroup",
            "视图: 聚焦第二个编辑器组",
            _ => owner.FocusEditorGroupFromCommandOnUi(1),
            enablement: "activeEditorGroupCount != 1",
            keybinding: "primary+2",
            keyWhen: $"{noOverlay} && activeEditorGroupCount != 1");

        RegisterUi(
            "workbench.action.toggleEditorGroupLayout",
            "视图: 切换编辑器组布局",
            _ => owner.ToggleEditorGroupLayoutFromCommandOnUi(),
            enablement: "activeEditorGroupCount != 1");

        RegisterUi(
            "workbench.action.toggleMaximizeEditorGroup",
            "视图: 最大化/还原当前编辑器组",
            _ => owner.ToggleMaximizeActiveGroupOnUi(),
            enablement: "activeEditorGroupCount != 1");

        RegisterUi(
            "workbench.action.evenEditorWidths",
            "视图: 等分编辑器组尺寸",
            _ => owner.EqualizeAllSplitsOnUi(),
            enablement: "activeEditorGroupCount != 1");

        RegisterUi(
            "workbench.action.files.saveAll",
            "文件: 全部保存",
            _ => owner.SaveAllDirtyFromCommandOnUi(),
            enablement: "hasDirtyFiles");

        RegisterUi(
            "workbench.action.files.newUntitledFile",
            "文件: 新建无标题文本文件",
            _ => owner.CreateNewUntitledFileOnUi(),
            keybinding: "primary+n",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.showWelcomePage",
            "帮助: 欢迎",
            _ => owner.OpenWelcomeTabOnUi());

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.files.saveAs",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.files.saveAs", "文件: 另存为..."),
                Enablement = WhenExpression.ParseOptional("activeEditor"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.SaveActiveTabAsAsync(explicitTab: null, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.files.saveAs",
            key: "primary+shift+s",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.files.revert",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.files.revert", "文件: 恢复文件"),
                Enablement = WhenExpression.ParseOptional("activeEditor"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.RevertActiveTabFromDiskAsync(explicitTab: null, ctx.CancellationToken).ConfigureAwait(false);
            });

        RegisterUi(
            "workbench.action.reopenClosedEditor",
            "视图: 重新打开已关闭的编辑器",
            _ => owner.ReopenLastClosedTabOnUi(),
            keybinding: "primary+shift+t",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.pinEditor",
            "视图: 固定编辑器",
            ctx => owner.PinTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor");

        RegisterUi(
            "workbench.action.unpinEditor",
            "视图: 取消固定编辑器",
            ctx => owner.UnpinTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor");

        RegisterUi(
            "workbench.view.extensions",
            "视图: 打开扩展",
            _ => owner.ShowExtensionsSidebarFromCommandOnUi());

        RegisterUi(
            "workbench.action.toggleSidebarVisibility",
            "视图: 切换主侧栏",
            _ => owner.ToggleSidebarFromCommandOnUi(),
            keybinding: "primary+b",
            keyWhen: noOverlay);

        RegisterUi(
            "editor.action.toggleWordWrap",
            "视图: 切换自动换行",
            _ => owner.ToggleWordWrapFromCommandOnUi());

        RegisterUi(
            "editor.action.toggleMinimap",
            "视图: 切换缩略图",
            _ => owner.ToggleMinimapFromCommandOnUi());

        RegisterUi(
            "undo",
            "编辑: 撤销",
            ctx => owner.UndoTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff && !editorReadonly",
            requiresWrite: true);

        RegisterUi(
            "default:undo",
            "编辑: 撤销",
            ctx => owner.UndoTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff && !editorReadonly",
            requiresWrite: true);

        RegisterUi(
            "redo",
            "编辑: 重做",
            ctx => owner.RedoTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff && !editorReadonly",
            requiresWrite: true);

        RegisterUi(
            "default:redo",
            "编辑: 重做",
            ctx => owner.RedoTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff && !editorReadonly",
            requiresWrite: true);

        // Additional Wave 13 navigation & window zoom commands (registered after primary view toggles so default palette order stays compact).
        RegisterUi(
            "workbench.action.showAllSymbols",
            "编辑: 转到工作区中的符号...",
            _ => owner.OpenQuickOpen("#"),
            keybinding: "primary+t",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.navigateBack",
            "导航: 后退",
            _ => owner.NavigateBackOnUi());
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.navigateBack",
            key: "alt+left",
            mac: "ctrl+-",
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        RegisterUi(
            "workbench.action.navigateForward",
            "导航: 前进",
            _ => owner.NavigateForwardOnUi());
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.navigateForward",
            key: "alt+right",
            mac: "ctrl+shift+-",
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        RegisterUi(
            "workbench.action.zoomIn",
            "视图: 放大",
            _ => owner.ZoomInOnUi(),
            keybinding: "primary+=",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.zoomOut",
            "视图: 缩小",
            _ => owner.ZoomOutOnUi(),
            keybinding: "primary+-",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.zoomReset",
            "视图: 重置缩放",
            _ => owner.ZoomResetOnUi(),
            keybinding: "primary+0",
            keyWhen: noOverlay);

        RegisterUi(
            "editor.action.jumpToBracket",
            "编辑: 转到括号",
            ctx => owner.JumpToBracketOnTargetTabFromCommandOnUi(ctx.Invocation.Target),
            enablement: "activeEditor && !activeEditorIsDiff",
            keybinding: "primary+shift+\\",
            keyWhen: $"{noOverlay} && editorTextFocus");

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.peekDefinition",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.peekDefinition", "编辑: 速览定义"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.PeekDefinitionOnTargetTabFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.peekDefinition",
            key: "alt+f12",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.goToTypeDefinition",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.goToTypeDefinition", "编辑: 转到类型定义"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.GoToTypeDefinitionOnTargetTabFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.goToImplementation",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.goToImplementation", "编辑: 转到实现"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.GoToImplementationOnTargetTabFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "editor.action.goToImplementation",
            key: "primary+f12",
            mac: null,
            win: null,
            linux: null,
            when: $"{noOverlay} && editorTextFocus",
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "editor.action.revealDeclaration",
                Owner = builtinOwner,
                Title = CmdTitle("editor.action.revealDeclaration", "编辑: 转到声明"),
                Enablement = WhenExpression.ParseOptional("activeEditor && !activeEditorIsDiff"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return false;
                return await owner.RevealDeclarationOnTargetTabFromCommandAsync(ctx.Invocation.Target, ctx.CancellationToken).ConfigureAwait(false);
            });

        // Wave 15: Visual Keyboard Shortcuts Editor, Recent Workspaces, Git Pro, and Arc Pro Editor Actions.
        RegisterUi(
            "workbench.action.openGlobalKeybindings",
            "首选项: 打开键盘快捷方式",
            _ => owner.OpenKeybindingsEditorTabOnUi(),
            keybinding: "primary+k primary+s",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.openRecent",
            "文件: 打开最近的文件...",
            _ => owner.OpenRecentQuickPickOnUi(),
            keybinding: "ctrl+r",
            keyWhen: noOverlay);

        RegisterUi(
            "git.checkout",
            "Git: 签出到 / 切换分支...",
            _ => owner.OpenGitBranchQuickPickOnUi());

        RegisterUi(
            "git.mergeBranch",
            "Git: 合并分支...",
            _ => owner.OpenGitMergeBranchQuickPickOnUi());

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.abortMerge",
                Owner = builtinOwner,
                Title = CmdTitle("git.abortMerge", "Git: 中止合并 (Abort Merge)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.AbortGitMergeAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        RegisterUi(
            "git.toggleViewMode",
            "Git: 切换更改树形 / 列表视图",
            _ => owner.ToggleGitScmTreeViewOnUi());

        RegisterUi(
            "git.toggleInlineBlame",
            "Git: 切换行内 Git Blame 注释",
            _ => owner.ToggleGitInlineBlameOnUi());

        RegisterUi(
            "git.viewFileHistory",
            "Git: 查看文件历史记录",
            _ => owner.OpenFileHistoryForPathOnUi());

        RegisterUi(
            "git.stash",
            "Git: 储藏 (Stash)...",
            _ => owner.OpenGitStashQuickPickOnUi());

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.fetch",
                Owner = builtinOwner,
                Title = CmdTitle("git.fetch", "Git: 获取 (Fetch)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.FetchGitAsync(prune: false, ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.pull",
                Owner = builtinOwner,
                Title = CmdTitle("git.pull", "Git: 拉取 (Pull)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.PullGitAsync(rebase: false, ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.push",
                Owner = builtinOwner,
                Title = CmdTitle("git.push", "Git: 推送 (Push)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.PushGitFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.commitAmend",
                Owner = builtinOwner,
                Title = CmdTitle("git.commitAmend", "Git: 修改上次提交 (Amend)"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.AmendGitCommitFromCommandAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.undoCommit",
                Owner = builtinOwner,
                Title = CmdTitle("git.undoCommit", "Git: 撤销上次提交"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.UndoLastGitCommitAsync(ctx.CancellationToken).ConfigureAwait(false);
            });

        const string editorReadEnablement = "activeEditor && !activeEditorIsDiff";
        const string editorWriteEnablement = "activeEditor && !activeEditorIsDiff && !editorReadonly";
        const string editorReadKeyWhen = $"{noOverlay} && editorTextFocus";
        const string editorWriteKeyWhen = $"{noOverlay} && editorTextFocus && !editorReadonly";

        RegisterUi(
            "editor.fold",
            "折叠",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.FoldAtCursor()),
            enablement: editorReadEnablement,
            keybinding: "primary+alt+[",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.unfold",
            "展开",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.UnfoldAtCursor()),
            enablement: editorReadEnablement,
            keybinding: "primary+alt+]",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.foldAll",
            "全部折叠",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.FoldAll()),
            enablement: editorReadEnablement,
            keybinding: "primary+k primary+0",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.unfoldAll",
            "全部展开",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.UnfoldAll()),
            enablement: editorReadEnablement,
            keybinding: "primary+k primary+j",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.foldLevel1",
            "折叠级别 1",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.FoldLevel(1)),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.foldLevel2",
            "折叠级别 2",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.FoldLevel(2)),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.action.addSelectionToNextFindMatch",
            "将选择添加到下一个查找匹配项",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.AddSelectionToNextFindMatch()),
            enablement: editorReadEnablement,
            keybinding: "primary+d",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.action.selectHighlights",
            "选择所有匹配项",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.SelectAllOccurrences()),
            enablement: editorReadEnablement,
            keybinding: "primary+shift+l",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.action.insertCursorAbove",
            "在上面添加光标",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.AddCursorAbove()),
            enablement: editorReadEnablement,
            keybinding: "primary+alt+up",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.action.insertCursorBelow",
            "在下面添加光标",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.AddCursorBelow()),
            enablement: editorReadEnablement,
            keybinding: "primary+alt+down",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "cursorUndo",
            "撤消光标操作",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: false, static e => e.UndoCursorSelection()),
            enablement: editorReadEnablement,
            keybinding: "primary+u",
            keyWhen: editorReadKeyWhen);

        RegisterUi(
            "editor.action.commentLine",
            "切换行注释",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.ToggleLineComment()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "primary+/",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.blockComment",
            "切换块注释",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.ToggleBlockComment()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "shift+alt+a",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.moveLinesUpAction",
            "向上移动行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.MoveLinesUp()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "alt+up",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.moveLinesDownAction",
            "向下移动行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.MoveLinesDown()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "alt+down",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.copyLinesUpAction",
            "向上复制行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.CopyLinesUp()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "shift+alt+up",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.copyLinesDownAction",
            "向下复制行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.CopyLinesDown()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "shift+alt+down",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.deleteLines",
            "删除行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.DeleteLines()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "primary+shift+k",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.insertLineAfter",
            "在下面插入行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.InsertLineBelow()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "primary+enter",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.insertLineBefore",
            "在上面插入行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.InsertLineAbove()),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "primary+shift+enter",
            keyWhen: editorWriteKeyWhen);

        RegisterUi(
            "editor.action.sortLinesAscending",
            "按升序排列行",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.SortLinesAscending()),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.trimTrailingWhitespace",
            "裁剪尾随空格",
            ctx => owner.RunEditorActionOnTargetTabFromCommandOnUi(ctx.Invocation.Target, requiresWritable: true, static e => e.TrimTrailingWhitespace()),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        // Wave 17: Status Bar Pickers (Language Mode, EOL, Encoding, Indentation).
        RegisterUi(
            "workbench.action.editor.changeLanguageMode",
            "更改语言模式",
            _ => owner.OpenLanguageModePickerOnUi(),
            enablement: editorReadEnablement,
            keybinding: "primary+k m",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.editor.changeEOL",
            "更改行尾序列",
            _ => owner.OpenEndOfLinePickerOnUi(),
            enablement: editorReadEnablement);

        RegisterUi(
            "workbench.action.editor.changeEncoding",
            "更改文件编码",
            _ => owner.OpenEncodingPickerOnUi(),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.action.changeIndentation",
            "更改缩进",
            _ => owner.OpenIndentationPickerOnUi(),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.action.indentationToSpaces",
            "将缩进转换为空格",
            _ => owner.ConvertActiveTabIndentationToSpacesOnUi(),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.indentationToTabs",
            "将缩进转换为制表符",
            _ => owner.ConvertActiveTabIndentationToTabsOnUi(),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        // Wave 20: Live Markdown Preview & Multi-Root `.code-workspace` File Support.
        RegisterUi(
            "markdown.showPreviewToSide",
            "Markdown: 打开侧边预览",
            ctx => owner.OpenMarkdownPreviewFromCommandOnUi(ctx.Invocation.Target, toSide: true),
            enablement: editorReadEnablement,
            keybinding: "primary+k v",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff && editorLangId == 'markdown'");

        RegisterUi(
            "markdown.showPreview",
            "Markdown: 打开预览",
            ctx => owner.OpenMarkdownPreviewFromCommandOnUi(ctx.Invocation.Target, toSide: false),
            enablement: editorReadEnablement,
            keybinding: "primary+shift+v",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff && editorLangId == 'markdown'");

        RegisterUi(
            "markdown.openEditor",
            "Markdown: 打开实时编辑器",
            ctx => owner.OpenMarkdownPreviewFromCommandOnUi(ctx.Invocation.Target, toSide: false, liveEditor: true),
            enablement: editorWriteEnablement,
            requiresWrite: true,
            keybinding: "primary+alt+m",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff && editorLangId == 'markdown'");

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.openWorkspaceFile",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.openWorkspaceFile", "文件: 打开工作区文件 (.code-workspace)..."),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.OpenCodeWorkspaceFileFromCommandAsync(ctx.Invocation.Arguments, ctx.CancellationToken)
                    .ConfigureAwait(false);
            });

        // Wave 27 (Batch 2): Multi-Window, Secondary Side Bar, Multi-Root Workspace, Split Terminal & Per-Hunk Git Diff.
        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "workbench.action.newWindow",
                Owner = builtinOwner,
                Title = CmdTitle("workbench.action.newWindow", "文件: 新建窗口"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                string? initialPathArg = ctx.Invocation.Arguments is { Count: > 0 } args && args[0] is string p && !string.IsNullOrWhiteSpace(p)
                    ? p
                    : null;
                return await owner.OpenNewWindowAsync(initialPathArg, ctx.CancellationToken).ConfigureAwait(false);
            });
        Keybindings.Register(KeybindingRule.FromRaw(
            owner: builtinOwner,
            rawCommandId: "workbench.action.newWindow",
            key: "primary+shift+n",
            mac: null,
            win: null,
            linux: null,
            when: noOverlay,
            source: KeybindingSource.Builtin,
            targetPlatform: Keybindings.HostPlatform));

        RegisterUi(
            "workbench.action.toggleAuxiliaryBar",
            "视图: 切换辅助侧栏",
            _ => owner.ToggleSecondarySideBarOnUi(),
            keybinding: "ctrl+alt+b",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.terminal.split",
            "终端: 拆分终端",
            _ => owner.TriggerSplitActiveTerminalFromUi(),
            keybinding: "ctrl+shift+5",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.terminal.rename",
            "终端: 重命名当前终端",
            _ =>
            {
                if (owner.ActiveTerminalId is { Length: > 0 } termId)
                    owner.BeginRenameTerminalOnUi(termId);
            });

        RegisterUi(
            "workbench.action.terminal.clear",
            "终端: 清空终端",
            _ => owner.ClearActiveTerminalOnUi());

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.stageSelectedRanges",
                Owner = builtinOwner,
                Title = CmdTitle("git.stageSelectedRanges", "Git: 暂存当前块"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.StageActiveGitDiffHunkAsync(hunkIndex: null, ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.unstageSelectedRanges",
                Owner = builtinOwner,
                Title = CmdTitle("git.unstageSelectedRanges", "Git: 取消暂存当前块"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.UnstageActiveGitDiffHunkAsync(hunkIndex: null, ctx.CancellationToken).ConfigureAwait(false);
            });

        Commands.Register(
            new CoreCommandDescriptor
            {
                Id = "git.revertSelectedRanges",
                Owner = builtinOwner,
                Title = CmdTitle("git.revertSelectedRanges", "Git: 还原当前块"),
            },
            async ctx =>
            {
                if (!ctx.IsStillValid(out _))
                    return null;
                return await owner.RevertActiveGitDiffHunkAsync(hunkIndex: null, ctx.CancellationToken).ConfigureAwait(false);
            });

        RegisterUi(
            "workbench.action.addRootFolder",
            "工作区: 将文件夹添加到工作区...",
            _ => owner.PickAndAddFolderToWorkspaceOnUi());

        RegisterUi(
            "workbench.action.removeRootFolder",
            "工作区: 从工作区移除文件夹",
            _ => owner.OpenRemoveRootFolderQuickPickOnUi());

        RegisterUi(
            "workbench.action.saveWorkspaceAs",
            "文件: 将工作区另存为...",
            _ => owner.PickAndSaveWorkspaceAsOnUi());

        // Wave 28: Daily-Driver UX (Git Gutter Peek Diff, Gutter Conditional/Logpoint Breakpoint, Explorer Filter, VS Code Importer).
        RegisterUi(
            "editor.action.dirtydiff.next",
            "编辑器: 转到下一处更改 (Peek Diff)",
            _ => owner.NavigateGitGutterPeekFromCommandOnUi(+1),
            enablement: editorReadEnablement,
            keybinding: "alt+f3",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "editor.action.dirtydiff.previous",
            "编辑器: 转到上一处更改 (Peek Diff)",
            _ => owner.NavigateGitGutterPeekFromCommandOnUi(-1),
            enablement: editorReadEnablement,
            keybinding: "shift+alt+f3",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "editor.debug.action.conditionalBreakpoint",
            "调试: 添加/编辑条件断点...",
            _ => owner.OpenGutterBreakpointEditorAtActiveEditorOnUi(GutterBreakpointEditMode.Condition),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.debug.action.addLogPoint",
            "调试: 添加日志点 (Logpoint)...",
            _ => owner.OpenGutterBreakpointEditorAtActiveEditorOnUi(GutterBreakpointEditMode.LogMessage),
            enablement: editorReadEnablement);

        RegisterUi(
            "explorer.filter",
            "资源管理器: 筛选文件",
            _ => owner.OpenExplorerFilterFromCommandOnUi());

        RegisterUi(
            "workbench.action.importVsCodeConfig",
            "文件: 从 VS Code / Cursor 等导入配置...",
            _ => owner.OpenVsCodeImportDialogOnUi());

        // Wave 29: Zen Mode, Centered Layout, 9-Theme Live Color Picker, Native Testing Explorer, Text Transforms & Clipboard Diff.
        RegisterUi(
            "workbench.action.selectTheme",
            "首选项: 颜色主题",
            _ => owner.OpenColorThemePickerOnUi(),
            keybinding: "primary+k primary+t",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.toggleZenMode",
            "视图: 切换禅模式",
            _ => owner.ToggleZenModeOnUi(),
            keybinding: "primary+k z",
            keyWhen: noOverlay);

        RegisterUi(
            "workbench.action.toggleCenteredLayout",
            "视图: 切换居中布局",
            _ => owner.ToggleCenteredEditorLayoutOnUi());

        RegisterUi(
            "workbench.files.action.compareWithClipboard",
            "文件: 将活动文件与剪贴板比较",
            _ => owner.CompareActiveFileWithClipboardOnUi(),
            enablement: editorReadEnablement,
            keybinding: "primary+k c",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "workbench.view.testing",
            "视图: 显示测试",
            _ => owner.OpenTestingViewOnUi());

        RegisterUi(
            "testing.refreshTests",
            "测试: 刷新测试",
            _ => owner.TriggerRefreshWorkspaceTestsFromUi());

        RegisterUi(
            "testing.runAll",
            "测试: 运行所有测试",
            _ => owner.TriggerRunAllWorkspaceTestsFromUi());

        RegisterUi(
            "testing.reRunFailTests",
            "测试: 重新运行失败的测试",
            _ => owner.TriggerRunFailedWorkspaceTestsFromUi());

        RegisterUi(
            "testing.cancelRun",
            "测试: 取消测试运行",
            _ => owner.CancelWorkspaceTestRunOnUi());

        RegisterUi(
            "editor.action.sortLinesDescending",
            "按降序排列行",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.SortLinesDescending, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.deleteDuplicateLines",
            "删除重复行",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.DeleteDuplicateLines, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.reverseLines",
            "反转行顺序",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.ReverseLines, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.joinLines",
            "合并行",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.JoinLines, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.transformToUppercase",
            "转换为大写",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.TransformToUppercase, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.transformToLowercase",
            "转换为小写",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.TransformToLowercase, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.transformToTitleCase",
            "转换为首字母大写 (Title Case)",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.TransformToTitleCase, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.transformToSnakeCase",
            "转换为蛇形命名 (snake_case)",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.TransformToSnakeCase, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.action.transformToCamelCase",
            "转换为小驼峰命名 (camelCase)",
            ctx => owner.ExecuteTextTransformOnUi(AwA.Code.Core.Editing.TextTransformKind.TransformToCamelCase, ctx.Invocation.Target),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        // Wave 30: Emmet Expansion, Call & Type Hierarchy, Git Graph Visual History, Extensions One-Click Update Check.
        RegisterUi(
            "editor.emmet.action.expandAbbreviation",
            "Emmet: 展开缩写",
            ctx => owner.TryExpandEmmetAtActiveEditorOnUi(ctx.Invocation.Target, fromTabKey: false),
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.emmet.action.wrapWithAbbreviation",
            "Emmet: 使用缩写包裹...",
            ctx =>
            {
                if (ctx.Invocation.Arguments is { Count: > 0 } args && args[0] is string abbr && !string.IsNullOrWhiteSpace(abbr))
                    owner.WrapSelectionWithEmmetOnUi(abbr, ctx.Invocation.Target);
                else
                    owner.OpenEmmetWrapWithAbbreviationPromptOnUi(ctx.Invocation.Target);
            },
            enablement: editorWriteEnablement,
            requiresWrite: true);

        RegisterUi(
            "editor.showCallHierarchy",
            "调用层次结构: 显示调用层次结构",
            ctx => owner.TriggerShowCallHierarchyFromUi(AwA.Code.Core.LanguageServices.HierarchyDirection.Incoming, ctx.Invocation.Target),
            enablement: editorReadEnablement,
            keybinding: "shift+alt+h",
            keyWhen: $"{noOverlay} && activeEditor && !activeEditorIsDiff");

        RegisterUi(
            "editor.showIncomingCalls",
            "调用层次结构: 显示传入调用",
            ctx => owner.TriggerShowCallHierarchyFromUi(AwA.Code.Core.LanguageServices.HierarchyDirection.Incoming, ctx.Invocation.Target),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.showOutgoingCalls",
            "调用层次结构: 显示传出调用",
            ctx => owner.TriggerShowCallHierarchyFromUi(AwA.Code.Core.LanguageServices.HierarchyDirection.Outgoing, ctx.Invocation.Target),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.showTypeHierarchy",
            "类型层次结构: 显示类型层次结构",
            ctx => owner.TriggerShowTypeHierarchyFromUi(AwA.Code.Core.LanguageServices.HierarchyDirection.Subtypes, ctx.Invocation.Target),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.showSupertypes",
            "类型层次结构: 显示超类型",
            ctx => owner.TriggerShowTypeHierarchyFromUi(AwA.Code.Core.LanguageServices.HierarchyDirection.Supertypes, ctx.Invocation.Target),
            enablement: editorReadEnablement);

        RegisterUi(
            "editor.showSubtypes",
            "类型层次结构: 显示子类型",
            ctx => owner.TriggerShowTypeHierarchyFromUi(AwA.Code.Core.LanguageServices.HierarchyDirection.Subtypes, ctx.Invocation.Target),
            enablement: editorReadEnablement);

        RegisterUi(
            "git.viewGraph",
            "Git: 查看提交历史图 (Git Graph)",
            _ => owner.OpenGitGraphOnUi());

        RegisterUi(
            "workbench.extensions.action.checkForUpdates",
            "扩展: 检查扩展更新",
            _ => owner.TriggerCheckAllExtensionUpdatesFromUi(notifyUser: true));

        RegisterUi(
            "workbench.extensions.action.updateAllExtensions",
            "扩展: 更新所有扩展",
            _ => owner.TriggerUpdateAllExtensionsFromUi());

        RegisterUi(
            "workbench.extensions.action.showOutdatedExtensions",
            "扩展: 显示过时的扩展 (@outdated)",
            _ => owner.ShowOutdatedExtensionsOnUi());

        RegisterUi(
            "editor.action.copyPathWithLineRange",
            owner.L("editor.context.copyPathWithLineRange"),
            _ => owner.CopyActiveEditorPathWithLineRangeOnUi(),
            enablement: "editorTextFocus");

        // Built-in editor/context menu items (grouped cleanly alongside any extension-contributed menus).
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "undo",
            group: "1_modification@1", when: "editorTextFocus && !editorReadonly", labelOverride: owner.L("editor.context.undo")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "redo",
            group: "1_modification@2", when: "editorTextFocus && !editorReadonly", labelOverride: owner.L("editor.context.redo")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.quickFix",
            group: "1_modification@3", when: "editorTextFocus && !editorReadonly", labelOverride: owner.L("editor.context.quickFix")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.rename",
            group: "1_modification@4", when: "editorTextFocus && !editorReadonly", labelOverride: owner.L("editor.context.rename")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.formatDocument",
            group: "1_modification@5", when: "editorTextFocus && !editorReadonly", labelOverride: owner.L("editor.context.formatDocument")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "actions.find",
            group: "2_navigation@1", when: "editorTextFocus", labelOverride: owner.L("editor.context.find")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.revealDefinition",
            group: "2_navigation@2", when: "editorTextFocus", labelOverride: owner.L("editor.context.revealDefinition")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.peekDefinition",
            group: "2_navigation@3", when: "editorTextFocus", labelOverride: owner.L("editor.context.peekDefinition")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.goToTypeDefinition",
            group: "2_navigation@4", when: "editorTextFocus", labelOverride: owner.L("editor.context.goToTypeDefinition")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.goToImplementation",
            group: "2_navigation@5", when: "editorTextFocus", labelOverride: owner.L("editor.context.goToImplementation")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.revealDeclaration",
            group: "2_navigation@6", when: "editorTextFocus", labelOverride: owner.L("editor.context.revealDeclaration")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.referenceSearch.trigger",
            group: "2_navigation@7", when: "editorTextFocus", labelOverride: owner.L("editor.context.peekReferences")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.goToReferences",
            group: "2_navigation@8", when: "editorTextFocus", labelOverride: owner.L("editor.context.findAllReferences")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.showCallHierarchy",
            group: "2_navigation@9", when: "editorTextFocus", labelOverride: owner.L("editor.context.showCallHierarchy")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.showTypeHierarchy",
            group: "2_navigation@10", when: "editorTextFocus", labelOverride: owner.L("editor.context.showTypeHierarchy")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "editor.action.copyPathWithLineRange",
            group: "8_file@0", when: "editorTextFocus", labelOverride: owner.L("editor.context.copyPathWithLineRange")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "workbench.action.files.save",
            group: "8_file@1", when: "editorTextFocus && !editorReadonly", labelOverride: owner.L("editor.context.save")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "workbench.action.splitEditorRight",
            group: "8_file@2", when: "editorTextFocus && activeEditorCanSplit", labelOverride: owner.L("editor.context.splitRight")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "git.viewFileHistory",
            group: "8_file@3", when: "editorTextFocus", labelOverride: owner.L("editor.context.viewFileHistory")));
        Menus.RegisterItem(MenuContribution.ForCommand(
            builtinOwner, MenuIds.EditorContext, "workbench.action.showCommands",
            group: "z_commands@1", when: "editorTextFocus", labelOverride: owner.L("editor.context.showCommands")));
    }
}
