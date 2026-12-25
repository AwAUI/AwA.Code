using System.Collections.Frozen;
using System.Globalization;

namespace AwA.Code.Core.Commands;

/// <summary>
/// Well-known VS Code menu location identifiers.
/// </summary>
public static class MenuIds
{
    public const string EditorContext = "editor/context";
    public const string CommandPalette = "commandPalette";
    public const string EditorTitle = "editor/title";
    public const string EditorTitleRun = "editor/title/run";
    public const string EditorTitleContext = "editor/title/context";
    public const string ExplorerContext = "explorer/context";
    public const string ViewTitle = "view/title";
    public const string ViewItemContext = "view/item/context";
    public const string ScmTitle = "scm/title";
    public const string ScmSourceControl = "scm/sourceControl";
    public const string ScmResourceGroupContext = "scm/resourceGroup/context";
    public const string ScmResourceStateContext = "scm/resourceState/context";
    public const string Menubar = "menubar";
}

public enum MenuContributionKind
{
    Command = 0,
    Submenu = 1,
}

/// <summary>
/// Submenu definition contributed by built-in workbench or an extension.
/// </summary>
public sealed record SubmenuContribution(
    string SubmenuId,
    CommandOwner Owner,
    string Label,
    string? Icon = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(SubmenuId))
            throw new ArgumentException("SubmenuId cannot be empty.", nameof(SubmenuId));
        if (Owner is null)
            throw new ArgumentNullException(nameof(Owner));
        Owner.Validate();
        if (string.IsNullOrWhiteSpace(Label))
            throw new ArgumentException("Submenu Label cannot be empty.", nameof(Label));
    }
}

/// <summary>
/// Parsed menu group and numeric order (e.g. <c>"sortLines@14"</c> -&gt; Group <c>"sortLines"</c>, Order <c>14</c>).
/// Always sorted numerically rather than lexicographically so <c>@2</c> precedes <c>@10</c>.
/// </summary>
public readonly record struct MenuGroupOrder(string GroupName, bool HasExplicitOrder, double Order)
{
    public const string NavigationGroup = "navigation";

    public static MenuGroupOrder Default => new(string.Empty, false, double.MaxValue);

    public static MenuGroupOrder Parse(string? rawGroup, double? explicitOrder = null)
    {
        if (string.IsNullOrWhiteSpace(rawGroup))
        {
            return explicitOrder.HasValue
                ? new MenuGroupOrder(string.Empty, true, explicitOrder.Value)
                : Default;
        }

        var trimmed = rawGroup.Trim();
        var atIndex = trimmed.LastIndexOf('@');
        if (atIndex >= 0)
        {
            var groupName = trimmed[..atIndex].Trim();
            var orderPart = trimmed[(atIndex + 1)..].Trim();
            if (explicitOrder.HasValue)
                return new MenuGroupOrder(groupName, true, explicitOrder.Value);

            if (double.TryParse(orderPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                !double.IsNaN(parsed) && !double.IsInfinity(parsed))
            {
                return new MenuGroupOrder(groupName, true, parsed);
            }

            return new MenuGroupOrder(groupName, false, double.MaxValue);
        }

        return explicitOrder.HasValue
            ? new MenuGroupOrder(trimmed, true, explicitOrder.Value)
            : new MenuGroupOrder(trimmed, false, double.MaxValue);
    }

    public static int CompareGroupNames(string a, string b)
    {
        var aEmpty = string.IsNullOrEmpty(a);
        var bEmpty = string.IsNullOrEmpty(b);
        if (aEmpty != bEmpty)
            return aEmpty ? 1 : -1;

        var aNav = string.Equals(a, NavigationGroup, StringComparison.OrdinalIgnoreCase);
        var bNav = string.Equals(b, NavigationGroup, StringComparison.OrdinalIgnoreCase);
        if (aNav != bNav)
            return aNav ? -1 : 1;

        return StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }
}

/// <summary>
/// Declarative menu item targeting either a command or a submenu.
/// <see cref="When"/> controls visibility only; command enablement and authorization are evaluated independently.
/// </summary>
public sealed record MenuContribution
{
    public required string ContributionId { get; init; }
    public required CommandOwner Owner { get; init; }
    public required string MenuId { get; init; }
    public required MenuContributionKind Kind { get; init; }
    public string? CommandId { get; init; }
    public string? SubmenuId { get; init; }
    public string? AltCommandId { get; init; }
    public MenuGroupOrder GroupOrder { get; init; } = MenuGroupOrder.Default;
    public WhenExpression When { get; init; } = WhenExpression.Always;
    public string? Icon { get; init; }
    public string? LabelOverride { get; init; }
    public long DeclarationOrder { get; init; }
    public IReadOnlyList<CommandDiagnostic> ParseDiagnostics { get; init; } = [];

    public string TargetId => Kind == MenuContributionKind.Command ? (CommandId ?? string.Empty) : (SubmenuId ?? string.Empty);

    public bool IsValid =>
        ParseDiagnostics.Count == 0 &&
        When.IsValid &&
        !string.IsNullOrWhiteSpace(MenuId) &&
        !string.IsNullOrWhiteSpace(TargetId);

    public static MenuContribution ForCommand(
        CommandOwner owner,
        string menuId,
        string commandId,
        string? group = null,
        string? when = null,
        double? order = null,
        string? altCommandId = null,
        string? icon = null,
        string? labelOverride = null,
        string? contributionId = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        owner.Validate();

        var diagnostics = new List<CommandDiagnostic>();
        var normalizedMenu = menuId?.Trim() ?? string.Empty;
        var normalizedCmd = commandId?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(normalizedMenu))
        {
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.InvalidDescriptor,
                CommandDiagnosticSeverity.Error,
                "Menu contribution MenuId cannot be empty."));
        }
        if (string.IsNullOrWhiteSpace(normalizedCmd))
        {
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.InvalidDescriptor,
                CommandDiagnosticSeverity.Error,
                "Command menu contribution CommandId cannot be empty."));
        }

        var parsedWhen = WhenExpression.ParseOptional(when);
        if (!parsedWhen.IsValid)
            diagnostics.AddRange(parsedWhen.ParseDiagnostics);

        return new MenuContribution
        {
            ContributionId = string.IsNullOrWhiteSpace(contributionId)
                ? $"{owner.OwnerId}:{owner.Generation}:{normalizedMenu}:cmd:{normalizedCmd}"
                : contributionId.Trim(),
            Owner = owner,
            MenuId = normalizedMenu,
            Kind = MenuContributionKind.Command,
            CommandId = normalizedCmd,
            AltCommandId = string.IsNullOrWhiteSpace(altCommandId) ? null : altCommandId.Trim(),
            GroupOrder = MenuGroupOrder.Parse(group, order),
            When = parsedWhen,
            Icon = icon,
            LabelOverride = labelOverride,
            ParseDiagnostics = diagnostics,
        };
    }

    public static MenuContribution ForSubmenu(
        CommandOwner owner,
        string menuId,
        string submenuId,
        string? group = null,
        string? when = null,
        double? order = null,
        string? icon = null,
        string? labelOverride = null,
        string? contributionId = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        owner.Validate();

        var diagnostics = new List<CommandDiagnostic>();
        var normalizedMenu = menuId?.Trim() ?? string.Empty;
        var normalizedSubmenu = submenuId?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(normalizedMenu))
        {
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.InvalidDescriptor,
                CommandDiagnosticSeverity.Error,
                "Menu contribution MenuId cannot be empty."));
        }
        if (string.IsNullOrWhiteSpace(normalizedSubmenu))
        {
            diagnostics.Add(new CommandDiagnostic(
                CommandDiagnosticCode.InvalidDescriptor,
                CommandDiagnosticSeverity.Error,
                "Submenu menu contribution SubmenuId cannot be empty."));
        }

        var parsedWhen = WhenExpression.ParseOptional(when);
        if (!parsedWhen.IsValid)
            diagnostics.AddRange(parsedWhen.ParseDiagnostics);

        return new MenuContribution
        {
            ContributionId = string.IsNullOrWhiteSpace(contributionId)
                ? $"{owner.OwnerId}:{owner.Generation}:{normalizedMenu}:sub:{normalizedSubmenu}"
                : contributionId.Trim(),
            Owner = owner,
            MenuId = normalizedMenu,
            Kind = MenuContributionKind.Submenu,
            SubmenuId = normalizedSubmenu,
            GroupOrder = MenuGroupOrder.Parse(group, order),
            When = parsedWhen,
            Icon = icon,
            LabelOverride = labelOverride,
            ParseDiagnostics = diagnostics,
        };
    }
}

public sealed record ResolvedMenuItem(
    MenuContributionKind Kind,
    string Id,
    string Label,
    string? Category,
    string? Icon,
    string GroupName,
    double Order,
    bool IsEnabled,
    CommandDiagnosticCode? DisabledCode,
    string? DisabledReason,
    CommandOwner ContributionOwner,
    CommandOwner? CommandOwner = null,
    KeyChordSequence? Keybinding = null,
    string? KeybindingLabel = null,
    IReadOnlyList<ResolvedMenuGroup>? SubmenuGroups = null,
    string? AltCommandId = null);

public sealed record ResolvedMenuGroup(
    string GroupName,
    IReadOnlyList<ResolvedMenuItem> Items);

public sealed record ResolvedMenu(
    string MenuId,
    IReadOnlyList<ResolvedMenuGroup> Groups,
    IReadOnlyList<CommandDiagnostic> Diagnostics)
{
    public bool IsEmpty => Groups.Count == 0;
}

public sealed record MenuResolutionOptions
{
    public static MenuResolutionOptions Default { get; } = new();

    public bool IncludeEmptySubmenus { get; init; }
    public WhenEvaluationOptions? WhenOptions { get; init; }

    /// <summary>
    /// Optional synchronous permission preview used only to render disabled state in menus.
    /// Real command execution always performs its own authorization re-check.
    /// </summary>
    public Func<CommandDescriptor, CommandAuthorizationDecision>? SyncPermissionPreview { get; init; }
}

/// <summary>
/// Window-scoped menu and submenu registry and pure resolver.
/// Resolves menus without activating extensions, enforces independent visibility vs enablement,
/// sorts groups and numeric orders, detects and breaks submenu cycles, and handles duplicates and revocation.
/// </summary>
public sealed class MenuPlatform : IDisposable
{
    private sealed record SubmenuEntry(SubmenuContribution Descriptor, long Token);
    private sealed record ItemEntry(MenuContribution Contribution, long Token);

    private readonly Lock gate = new();
    private readonly Dictionary<string, SubmenuEntry> submenus = new(StringComparer.Ordinal);
    private readonly List<ItemEntry> items = [];
    private long nextToken;
    private long nextDeclarationOrder;
    private long version;
    private CompiledMenuIndex? compiledIndex;
    private long compiledIndexBuildCount;
    private bool disposed;

    public MenuPlatform(string scopeId = "menus")
    {
        ScopeId = string.IsNullOrWhiteSpace(scopeId) ? "menus" : scopeId.Trim();
    }

    public string ScopeId { get; }
    public long Version => Volatile.Read(ref version);
    internal long CompiledIndexBuildCount => Interlocked.Read(ref compiledIndexBuildCount);

    /// <summary>
    /// Registers a submenu definition with owner+generation conflict and replacement rules.
    /// </summary>
    public CommandRegistrationResult TryRegisterSubmenu(SubmenuContribution submenu)
    {
        ArgumentNullException.ThrowIfNull(submenu);
        submenu.Validate();

        var submenuId = submenu.SubmenuId.Trim();
        var normalized = string.Equals(submenuId, submenu.SubmenuId, StringComparison.Ordinal)
            ? submenu
            : submenu with { SubmenuId = submenuId };

        long token;
        lock (gate)
        {
            if (disposed)
            {
                return new CommandRegistrationResult(
                    Succeeded: false,
                    Registration: null,
                    Diagnostic: new CommandDiagnostic(
                        CommandDiagnosticCode.WindowDisposed,
                        CommandDiagnosticSeverity.Error,
                        $"Cannot register submenu '{submenuId}' on a disposed menu platform.",
                        SourceId: submenuId));
            }

            if (submenus.TryGetValue(submenuId, out var existing))
            {
                if (!existing.Descriptor.Owner.HasSameOwnerId(normalized.Owner))
                {
                    return new CommandRegistrationResult(
                        Succeeded: false,
                        Registration: null,
                        Diagnostic: new CommandDiagnostic(
                            CommandDiagnosticCode.OwnerConflict,
                            CommandDiagnosticSeverity.Error,
                            $"Submenu '{submenuId}' is already registered by owner '{existing.Descriptor.Owner.OwnerId}' (gen {existing.Descriptor.Owner.Generation}); rejected conflicting owner '{normalized.Owner.OwnerId}' (gen {normalized.Owner.Generation}).",
                            SourceId: submenuId),
                        ConflictingOwner: existing.Descriptor.Owner);
                }

                if (normalized.Owner.Generation <= existing.Descriptor.Owner.Generation)
                {
                    return new CommandRegistrationResult(
                        Succeeded: false,
                        Registration: null,
                        Diagnostic: new CommandDiagnostic(
                            CommandDiagnosticCode.StaleRegistration,
                            CommandDiagnosticSeverity.Warning,
                            $"Rejected stale submenu registration '{submenuId}' from owner '{normalized.Owner.OwnerId}' (incoming gen {normalized.Owner.Generation} <= active gen {existing.Descriptor.Owner.Generation}).",
                            SourceId: submenuId),
                        ConflictingOwner: existing.Descriptor.Owner);
                }
            }

            token = ++nextToken;
            submenus[submenuId] = new SubmenuEntry(normalized, token);
            Volatile.Write(ref compiledIndex, null);
            Interlocked.Increment(ref version);
        }

        var capturedToken = token;
        return new CommandRegistrationResult(
            Succeeded: true,
            Registration: new GuardedRegistration(ScopeId, submenuId, normalized.Owner, capturedToken, () => RevokeSubmenuByToken(submenuId, capturedToken)));
    }

    public ICommandRegistration RegisterSubmenu(SubmenuContribution submenu)
    {
        var result = TryRegisterSubmenu(submenu);
        if (!result.Succeeded || result.Registration is null)
        {
            throw new CommandRegistrationException(
                result.Diagnostic ?? new CommandDiagnostic(
                    CommandDiagnosticCode.InvalidDescriptor,
                    CommandDiagnosticSeverity.Error,
                    $"Failed to register submenu '{submenu.SubmenuId}'."),
                result.ConflictingOwner);
        }
        return result.Registration;
    }

    /// <summary>
    /// Registers a menu item contribution. Same owner upgrading to a strictly newer generation replaces
    /// its earlier contribution for the same <c>(MenuId, Kind, TargetId)</c>; old handles cannot remove newer generations.
    /// </summary>
    public ICommandRegistration RegisterItem(MenuContribution contribution)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        ArgumentNullException.ThrowIfNull(contribution.Owner);
        contribution.Owner.Validate();

        long token;
        lock (gate)
        {
            if (disposed)
                return new GuardedRegistration(ScopeId, contribution.ContributionId, contribution.Owner, 0, static () => { });

            // If the same owner already contributed this exact (MenuId, Kind, TargetId) with a newer generation, ignore stale registration.
            bool hasNewerFromSameOwner = items.Any(e =>
                e.Contribution.Owner.HasSameOwnerId(contribution.Owner) &&
                string.Equals(e.Contribution.MenuId, contribution.MenuId, StringComparison.Ordinal) &&
                e.Contribution.Kind == contribution.Kind &&
                string.Equals(e.Contribution.TargetId, contribution.TargetId, StringComparison.Ordinal) &&
                e.Contribution.Owner.Generation > contribution.Owner.Generation);

            if (hasNewerFromSameOwner)
                return new GuardedRegistration(ScopeId, contribution.ContributionId, contribution.Owner, 0, static () => { });

            // Upgrade: remove older generations from the same owner for the same (MenuId, Kind, TargetId).
            items.RemoveAll(e =>
                e.Contribution.Owner.HasSameOwnerId(contribution.Owner) &&
                string.Equals(e.Contribution.MenuId, contribution.MenuId, StringComparison.Ordinal) &&
                e.Contribution.Kind == contribution.Kind &&
                string.Equals(e.Contribution.TargetId, contribution.TargetId, StringComparison.Ordinal) &&
                e.Contribution.Owner.Generation < contribution.Owner.Generation);

            token = ++nextToken;
            var order = contribution.DeclarationOrder > 0 ? contribution.DeclarationOrder : ++nextDeclarationOrder;
            if (order > nextDeclarationOrder)
                nextDeclarationOrder = order;

            items.Add(new ItemEntry(contribution with { DeclarationOrder = order }, token));
            Volatile.Write(ref compiledIndex, null);
            Interlocked.Increment(ref version);
        }

        var capturedToken = token;
        return new GuardedRegistration(ScopeId, contribution.ContributionId, contribution.Owner, capturedToken, () => RevokeItemByToken(capturedToken));
    }

    /// <summary>
    /// Revokes all submenu definitions and menu items owned by <paramref name="ownerId"/> with generation &lt;= <paramref name="maxGeneration"/>.
    /// </summary>
    public int RevokeOwner(string ownerId, long? maxGeneration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var normalizedOwner = ownerId.Trim();

        lock (gate)
        {
            int removed = 0;

            List<string>? submenusToRemove = null;
            foreach (var (id, entry) in submenus)
            {
                if (!entry.Descriptor.Owner.HasSameOwnerId(normalizedOwner))
                    continue;
                if (maxGeneration.HasValue && entry.Descriptor.Owner.Generation > maxGeneration.Value)
                    continue;

                submenusToRemove ??= [];
                submenusToRemove.Add(id);
            }

            if (submenusToRemove is { Count: > 0 })
            {
                foreach (var id in submenusToRemove)
                {
                    if (submenus.Remove(id))
                        removed++;
                }
            }

            removed += items.RemoveAll(e =>
                e.Contribution.Owner.HasSameOwnerId(normalizedOwner) &&
                (!maxGeneration.HasValue || e.Contribution.Owner.Generation <= maxGeneration.Value));

            if (removed > 0)
            {
                Volatile.Write(ref compiledIndex, null);
                Interlocked.Increment(ref version);
            }

            return removed;
        }
    }

    /// <summary>
    /// Evaluates whether <paramref name="commandId"/> should be visible in the Command Palette according to
    /// <see cref="MenuIds.CommandPalette"/> menu contributions (defaults to true when no rule targets the command).
    /// </summary>
    public bool IsVisibleInCommandPalette(
        string commandId,
        IContextKeyLookup context,
        out IReadOnlyList<CommandDiagnostic> diagnostics,
        WhenEvaluationOptions? whenOptions = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(commandId))
        {
            diagnostics = [];
            return false;
        }

        var normalizedCmd = commandId.Trim();
        var index = GetOrBuildCompiledIndex();
        if (!index.CommandPaletteByCommandId.TryGetValue(normalizedCmd, out var paletteRules) || paletteRules.Length == 0)
        {
            diagnostics = [];
            return true;
        }

        // Visible if any valid commandPalette rule matches (matches VS Code semantics; invalid rules fail closed with diagnostics).
        List<CommandDiagnostic>? diagList = null;
        bool anyMatched = false;
        for (int i = 0; i < paletteRules.Length; i++)
        {
            var rule = paletteRules[i];
            if (!rule.IsValid)
            {
                diagList ??= [];
                diagList.AddRange(rule.ParseDiagnostics);
                continue;
            }

            var eval = rule.When.Evaluate(context, whenOptions);
            if (eval.HasErrors)
            {
                diagList ??= [];
                diagList.AddRange(eval.Diagnostics);
                continue;
            }

            if (eval.IsMatch)
                anyMatched = true;
        }

        diagnostics = diagList is null ? [] : diagList;
        return anyMatched;
    }

    /// <summary>
    /// Purely resolves a menu location into sorted groups and items without activating any extension.
    /// </summary>
    public ResolvedMenu ResolveMenu(
        string menuId,
        IContextKeyLookup context,
        ICommandCatalog commands,
        KeybindingPlatform? keybindings = null,
        MenuResolutionOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(menuId);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(commands);

        var normalizedMenu = menuId.Trim();
        var effectiveOptions = options ?? MenuResolutionOptions.Default;
        var index = GetOrBuildCompiledIndex();

        var diagnostics = new List<CommandDiagnostic>();
        var ancestors = new HashSet<string>(StringComparer.Ordinal) { normalizedMenu };
        var groups = ResolveMenuCore(
            normalizedMenu,
            context,
            commands,
            keybindings,
            effectiveOptions,
            index,
            ancestors,
            diagnostics);

        return new ResolvedMenu(normalizedMenu, groups, diagnostics);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            submenus.Clear();
            items.Clear();
            Volatile.Write(ref compiledIndex, null);
            Interlocked.Increment(ref version);
        }
    }

    private IReadOnlyList<ResolvedMenuGroup> ResolveMenuCore(
        string menuId,
        IContextKeyLookup context,
        ICommandCatalog commands,
        KeybindingPlatform? keybindings,
        MenuResolutionOptions options,
        CompiledMenuIndex index,
        HashSet<string> ancestors,
        List<CommandDiagnostic> diagnostics)
    {
        if (!index.ItemsByMenuId.TryGetValue(menuId, out var matchingContributions) || matchingContributions.Length == 0)
            return [];

        var seenTargets = new HashSet<(MenuContributionKind Kind, string TargetId)>();
        var visibleEntries = new List<(MenuContribution Contribution, ResolvedMenuItem Item)>();

        for (int idx = 0; idx < matchingContributions.Length; idx++)
        {
            var contribution = matchingContributions[idx];
            if (!contribution.IsValid)
            {
                diagnostics.AddRange(contribution.ParseDiagnostics);
                continue;
            }

            // Evaluate visibility 'when' clause (visibility ONLY — never grants authorization).
            var whenEval = contribution.When.Evaluate(context, options.WhenOptions);
            if (whenEval.HasErrors)
            {
                diagnostics.AddRange(whenEval.Diagnostics);
                continue;
            }

            if (!whenEval.IsMatch)
                continue;

            var targetKey = (contribution.Kind, contribution.TargetId);
            if (!seenTargets.Add(targetKey))
            {
                diagnostics.Add(new CommandDiagnostic(
                    CommandDiagnosticCode.DuplicateMenuContribution,
                    CommandDiagnosticSeverity.Warning,
                    $"Duplicate {contribution.Kind} contribution '{contribution.TargetId}' in menu '{menuId}' from owner '{contribution.Owner.OwnerId}' (gen {contribution.Owner.Generation}) was skipped.",
                    SourceId: contribution.ContributionId));
                continue;
            }

            if (contribution.Kind == MenuContributionKind.Command)
            {
                var commandId = contribution.CommandId!;
                if (!commands.TryGetDescriptor(commandId, out var descriptor))
                {
                    diagnostics.Add(new CommandDiagnostic(
                        CommandDiagnosticCode.MissingMenuCommand,
                        CommandDiagnosticSeverity.Warning,
                        $"Menu '{menuId}' references unregistered or unloaded command '{commandId}'.",
                        SourceId: contribution.ContributionId));
                    continue;
                }

                // Evaluate independent command enablement.
                bool isEnabled = true;
                CommandDiagnosticCode? disabledCode = null;
                string? disabledReason = null;

                var enableEval = descriptor.Enablement.Evaluate(context, options.WhenOptions);
                if (enableEval.HasErrors)
                {
                    isEnabled = false;
                    disabledCode = CommandDiagnosticCode.EnablementExpressionInvalid;
                    disabledReason = "Command enablement expression is invalid.";
                    diagnostics.AddRange(enableEval.Diagnostics);
                }
                else if (!enableEval.IsMatch)
                {
                    isEnabled = false;
                    disabledCode = CommandDiagnosticCode.CommandDisabled;
                    disabledReason = "Command is currently disabled by enablement condition.";
                }
                else if (options.SyncPermissionPreview is not null)
                {
                    var perm = options.SyncPermissionPreview(descriptor);
                    if (!perm.IsAllowed)
                    {
                        isEnabled = false;
                        disabledCode = perm.Code == CommandDiagnosticCode.None
                            ? CommandDiagnosticCode.Unauthorized
                            : perm.Code;
                        disabledReason = perm.Reason ?? "Command is not authorized.";
                    }
                }

                KeyChordSequence? effectiveBinding = null;
                string? bindingLabel = null;
                if (keybindings is not null)
                {
                    var activeBindings = keybindings.GetEffectiveBindingsForCommand(commandId, context);
                    if (activeBindings.Count > 0 && activeBindings[0].Sequence is { } seq)
                    {
                        effectiveBinding = seq;
                        bindingLabel = seq.Format(keybindings.HostPlatform);
                    }
                }

                var label = !string.IsNullOrWhiteSpace(contribution.LabelOverride)
                    ? contribution.LabelOverride
                    : !string.IsNullOrWhiteSpace(descriptor.ShortTitle)
                        ? descriptor.ShortTitle
                        : descriptor.Title;

                visibleEntries.Add((contribution, new ResolvedMenuItem(
                    Kind: MenuContributionKind.Command,
                    Id: commandId,
                    Label: label,
                    Category: descriptor.Category,
                    Icon: contribution.Icon ?? descriptor.Icon,
                    GroupName: contribution.GroupOrder.GroupName,
                    Order: contribution.GroupOrder.Order,
                    IsEnabled: isEnabled,
                    DisabledCode: disabledCode,
                    DisabledReason: disabledReason,
                    ContributionOwner: contribution.Owner,
                    CommandOwner: descriptor.Owner,
                    Keybinding: effectiveBinding,
                    KeybindingLabel: bindingLabel,
                    SubmenuGroups: null,
                    AltCommandId: contribution.AltCommandId)));
            }
            else
            {
                var submenuId = contribution.SubmenuId!;
                if (!index.Submenus.TryGetValue(submenuId, out var submenuDescriptor))
                {
                    diagnostics.Add(new CommandDiagnostic(
                        CommandDiagnosticCode.MissingSubmenu,
                        CommandDiagnosticSeverity.Warning,
                        $"Menu '{menuId}' references missing submenu '{submenuId}'.",
                        SourceId: contribution.ContributionId));
                    continue;
                }

                if (!ancestors.Add(submenuId))
                {
                    diagnostics.Add(new CommandDiagnostic(
                        CommandDiagnosticCode.SubmenuCycleDetected,
                        CommandDiagnosticSeverity.Error,
                        $"Detected submenu cycle referencing '{submenuId}' from menu '{menuId}'.",
                        SourceId: contribution.ContributionId));
                    continue;
                }

                IReadOnlyList<ResolvedMenuGroup> nestedGroups;
                try
                {
                    nestedGroups = ResolveMenuCore(
                        submenuId,
                        context,
                        commands,
                        keybindings,
                        options,
                        index,
                        ancestors,
                        diagnostics);
                }
                finally
                {
                    ancestors.Remove(submenuId);
                }

                if (nestedGroups.Count == 0 && !options.IncludeEmptySubmenus)
                    continue;

                var label = !string.IsNullOrWhiteSpace(contribution.LabelOverride)
                    ? contribution.LabelOverride
                    : submenuDescriptor.Label;

                visibleEntries.Add((contribution, new ResolvedMenuItem(
                    Kind: MenuContributionKind.Submenu,
                    Id: submenuId,
                    Label: label,
                    Category: null,
                    Icon: contribution.Icon ?? submenuDescriptor.Icon,
                    GroupName: contribution.GroupOrder.GroupName,
                    Order: contribution.GroupOrder.Order,
                    IsEnabled: nestedGroups.Count > 0,
                    DisabledCode: null,
                    DisabledReason: null,
                    ContributionOwner: contribution.Owner,
                    CommandOwner: submenuDescriptor.Owner,
                    SubmenuGroups: nestedGroups)));
            }
        }

        if (visibleEntries.Count == 0)
            return [];

        // Group items and sort groups + items numerically by Order, then stable Id, then DeclarationOrder.
        var grouped = new Dictionary<string, List<(MenuContribution Contribution, ResolvedMenuItem Item)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in visibleEntries)
        {
            var groupKey = entry.Contribution.GroupOrder.GroupName;
            if (!grouped.TryGetValue(groupKey, out var bucket))
            {
                bucket = [];
                grouped[groupKey] = bucket;
            }
            bucket.Add(entry);
        }

        var sortedGroupNames = grouped.Keys.ToList();
        sortedGroupNames.Sort(MenuGroupOrder.CompareGroupNames);

        var resultGroups = new List<ResolvedMenuGroup>(sortedGroupNames.Count);
        foreach (var groupName in sortedGroupNames)
        {
            var bucket = grouped[groupName];
            bucket.Sort(static (a, b) =>
            {
                var aHas = a.Contribution.GroupOrder.HasExplicitOrder;
                var bHas = b.Contribution.GroupOrder.HasExplicitOrder;
                if (aHas != bHas)
                    return aHas ? -1 : 1;

                var orderCmp = a.Contribution.GroupOrder.Order.CompareTo(b.Contribution.GroupOrder.Order);
                if (orderCmp != 0)
                    return orderCmp;

                var idCmp = StringComparer.Ordinal.Compare(a.Item.Id, b.Item.Id);
                if (idCmp != 0)
                    return idCmp;

                return a.Contribution.DeclarationOrder.CompareTo(b.Contribution.DeclarationOrder);
            });

            var resolvedItems = new ResolvedMenuItem[bucket.Count];
            for (int i = 0; i < bucket.Count; i++)
                resolvedItems[i] = bucket[i].Item;

            resultGroups.Add(new ResolvedMenuGroup(groupName, resolvedItems));
        }

        return resultGroups;
    }

    private void RevokeSubmenuByToken(string submenuId, long token)
    {
        lock (gate)
        {
            if (submenus.TryGetValue(submenuId, out var existing) && existing.Token == token)
            {
                submenus.Remove(submenuId);
                Volatile.Write(ref compiledIndex, null);
                Interlocked.Increment(ref version);
            }
        }
    }

    private void RevokeItemByToken(long token)
    {
        lock (gate)
        {
            if (items.RemoveAll(e => e.Token == token) > 0)
            {
                Volatile.Write(ref compiledIndex, null);
                Interlocked.Increment(ref version);
            }
        }
    }

    private CompiledMenuIndex GetOrBuildCompiledIndex()
    {
        long currentVersion = Volatile.Read(ref version);
        var cached = Volatile.Read(ref compiledIndex);
        if (cached is not null && cached.Version == currentVersion)
            return cached;

        KeyValuePair<string, SubmenuContribution>[] submenuSnapshot;
        MenuContribution[] itemSnapshot;
        lock (gate)
        {
            currentVersion = version;
            if (compiledIndex is not null && compiledIndex.Version == currentVersion)
                return compiledIndex;

            submenuSnapshot = submenus.Count == 0
                ? []
                : new KeyValuePair<string, SubmenuContribution>[submenus.Count];
            int si = 0;
            foreach (var (id, entry) in submenus)
                submenuSnapshot[si++] = new KeyValuePair<string, SubmenuContribution>(id, entry.Descriptor);

            itemSnapshot = items.Count == 0
                ? []
                : new MenuContribution[items.Count];
            for (int i = 0; i < items.Count; i++)
                itemSnapshot[i] = items[i].Contribution;
        }

        var built = CompiledMenuIndex.Build(currentVersion, submenuSnapshot, itemSnapshot);
        Interlocked.Increment(ref compiledIndexBuildCount);

        lock (gate)
        {
            if (version == currentVersion)
                Volatile.Write(ref compiledIndex, built);
        }

        return built;
    }

    private sealed class CompiledMenuIndex(
        long version,
        FrozenDictionary<string, SubmenuContribution> submenus,
        FrozenDictionary<string, MenuContribution[]> itemsByMenuId,
        FrozenDictionary<string, MenuContribution[]> commandPaletteByCommandId)
    {
        public long Version { get; } = version;
        public FrozenDictionary<string, SubmenuContribution> Submenus { get; } = submenus;
        public FrozenDictionary<string, MenuContribution[]> ItemsByMenuId { get; } = itemsByMenuId;
        public FrozenDictionary<string, MenuContribution[]> CommandPaletteByCommandId { get; } = commandPaletteByCommandId;

        public static CompiledMenuIndex Build(
            long version,
            KeyValuePair<string, SubmenuContribution>[] submenuSnapshot,
            MenuContribution[] itemSnapshot)
        {
            var frozenSubmenus = submenuSnapshot.Length > 0
                ? submenuSnapshot.ToFrozenDictionary(StringComparer.Ordinal)
                : FrozenDictionary<string, SubmenuContribution>.Empty;

            if (itemSnapshot.Length == 0)
            {
                return new CompiledMenuIndex(
                    version,
                    frozenSubmenus,
                    FrozenDictionary<string, MenuContribution[]>.Empty,
                    FrozenDictionary<string, MenuContribution[]>.Empty);
            }

            var byMenu = new Dictionary<string, List<MenuContribution>>(StringComparer.Ordinal);
            var paletteByCmd = new Dictionary<string, List<MenuContribution>>(StringComparer.Ordinal);

            for (int i = 0; i < itemSnapshot.Length; i++)
            {
                var item = itemSnapshot[i];
                if (!byMenu.TryGetValue(item.MenuId, out var menuList))
                {
                    menuList = [with(capacity: 4)];
                    byMenu[item.MenuId] = menuList;
                }
                menuList.Add(item);

                if (string.Equals(item.MenuId, MenuIds.CommandPalette, StringComparison.Ordinal) &&
                    item.Kind == MenuContributionKind.Command &&
                    !string.IsNullOrEmpty(item.CommandId))
                {
                    if (!paletteByCmd.TryGetValue(item.CommandId, out var cmdList))
                    {
                        cmdList = [with(capacity: 2)];
                        paletteByCmd[item.CommandId] = cmdList;
                    }
                    cmdList.Add(item);
                }
            }

            foreach (var list in byMenu.Values)
            {
                if (list.Count <= 1)
                    continue;

                // Deterministic deduplication order: highest source, then highest generation, then latest declaration.
                list.Sort(static (a, b) =>
                {
                    var srcCmp = b.Owner.Source.CompareTo(a.Owner.Source);
                    if (srcCmp != 0)
                        return srcCmp;

                    var genCmp = b.Owner.Generation.CompareTo(a.Owner.Generation);
                    if (genCmp != 0)
                        return genCmp;

                    return b.DeclarationOrder.CompareTo(a.DeclarationOrder);
                });
            }

            return new CompiledMenuIndex(
                version,
                frozenSubmenus,
                byMenu.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.Ordinal),
                paletteByCmd.Count > 0
                    ? paletteByCmd.ToFrozenDictionary(static kv => kv.Key, static kv => kv.Value.ToArray(), StringComparer.Ordinal)
                    : FrozenDictionary<string, MenuContribution[]>.Empty);
        }
    }
}
