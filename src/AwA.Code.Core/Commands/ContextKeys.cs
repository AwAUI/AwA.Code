using System.Globalization;

namespace AwA.Code.Core.Commands;

/// <summary>
/// Well-known VS Code / workbench context key names used by declarative rules and desktop bindings.
/// </summary>
public static class ContextKeyNames
{
    public const string EditorTextFocus = "editorTextFocus";
    public const string EditorFocus = "editorFocus";
    public const string EditorReadonly = "editorReadonly";
    public const string EditorHasSelection = "editorHasSelection";
    public const string EditorHasMultipleSelections = "editorHasMultipleSelections";
    public const string EditorLangId = "editorLangId";
    public const string ActiveEditor = "activeEditor";
    public const string ActiveEditorCanSplit = "activeEditorCanSplit";
    public const string ActiveEditorGroupCount = "activeEditorGroupCount";
    public const string ActiveEditorIsDirty = "activeEditorIsDirty";
    public const string ActiveEditorIsDiff = "activeEditorIsDiff";
    public const string HasDirtyFiles = "hasDirtyFiles";
    public const string InQuickInput = "inQuickInput";
    public const string InCommandPalette = "inCommandPalette";
    public const string ModalDialogOpen = "modalDialogOpen";
    public const string SuggestWidgetVisible = "suggestWidgetVisible";
    public const string TerminalFocus = "terminalFocus";
    public const string SideBarVisible = "sideBarVisible";
    public const string ActiveViewlet = "activeViewlet";
    public const string ResourceScheme = "resourceScheme";
    public const string ResourceExtname = "resourceExtname";
    public const string IsMac = "isMac";
    public const string IsWindows = "isWindows";
    public const string IsLinux = "isLinux";
    public const string IsWorkspaceTrusted = "isWorkspaceTrusted";
}

public enum ContextValueKind
{
    Unset = 0,
    Boolean = 1,
    String = 2,
    Number = 3,
}

/// <summary>
/// Strongly typed context key value. Comparisons between different non-unset kinds
/// produce explicit type errors rather than implicit coercions.
/// </summary>
public readonly record struct ContextValue
{
    public static ContextValue Unset => default;

    public ContextValueKind Kind { get; }
    public bool BoolValue { get; }
    public string? StringValue { get; }
    public double NumberValue { get; }

    public bool IsSet => Kind != ContextValueKind.Unset;

    private ContextValue(ContextValueKind kind, bool boolValue = false, string? stringValue = null, double numberValue = 0)
    {
        Kind = kind;
        BoolValue = boolValue;
        StringValue = stringValue;
        NumberValue = numberValue;
    }

    public static ContextValue FromBoolean(bool value) => new(ContextValueKind.Boolean, boolValue: value);

    public static ContextValue FromString(string? value)
        => value is null ? Unset : new(ContextValueKind.String, stringValue: value);

    public static ContextValue FromNumber(double value)
        => double.IsNaN(value) || double.IsInfinity(value)
            ? throw new ArgumentOutOfRangeException(nameof(value), value, "Context number must be finite.")
            : new(ContextValueKind.Number, numberValue: value);

    public static implicit operator ContextValue(bool value) => FromBoolean(value);
    public static implicit operator ContextValue(string? value) => FromString(value);
    public static implicit operator ContextValue(int value) => FromNumber(value);
    public static implicit operator ContextValue(long value) => FromNumber(value);
    public static implicit operator ContextValue(double value) => FromNumber(value);

    public bool EvaluateTruthiness() => Kind switch
    {
        ContextValueKind.Unset => false,
        ContextValueKind.Boolean => BoolValue,
        ContextValueKind.String => !string.IsNullOrEmpty(StringValue),
        ContextValueKind.Number => NumberValue != 0d && !double.IsNaN(NumberValue),
        _ => false,
    };

    /// <summary>
    /// Strict equality comparison. Missing/Unset values never cause a type error;
    /// two set values of differing kinds produce a type error so rules fail closed.
    /// </summary>
    public bool TryCompareEquality(ContextValue other, out bool isEqual, out string? typeError)
    {
        if (Kind == ContextValueKind.Unset || other.Kind == ContextValueKind.Unset)
        {
            isEqual = Kind == other.Kind;
            typeError = null;
            return true;
        }

        if (Kind != other.Kind)
        {
            isEqual = false;
            typeError = $"Type mismatch comparing {Kind} with {other.Kind}.";
            return false;
        }

        isEqual = Kind switch
        {
            ContextValueKind.Boolean => BoolValue == other.BoolValue,
            ContextValueKind.String => string.Equals(StringValue, other.StringValue, StringComparison.Ordinal),
            ContextValueKind.Number => NumberValue.Equals(other.NumberValue),
            _ => false,
        };
        typeError = null;
        return true;
    }

    public override string ToString() => Kind switch
    {
        ContextValueKind.Unset => "<unset>",
        ContextValueKind.Boolean => BoolValue ? "true" : "false",
        ContextValueKind.String => $"'{StringValue}'",
        ContextValueKind.Number => NumberValue.ToString(CultureInfo.InvariantCulture),
        _ => "<unknown>",
    };
}

/// <summary>
/// Read-only context key lookup consumed by when-expression evaluators, keybindings, menus, and command execution.
/// </summary>
public interface IContextKeyLookup
{
    long Version { get; }
    bool TryGetValue(string key, out ContextValue value);
    IReadOnlyDictionary<string, ContextValue> Snapshot();
}

/// <summary>
/// Standard shadowing hierarchy from outermost (Application) to innermost (Overlay).
/// </summary>
public enum ContextScopeLayer
{
    Application = 0,
    Workspace = 1,
    Window = 2,
    View = 3,
    Overlay = 4,
}

/// <summary>
/// Change notification carrying only keys whose effective values changed in a scope.
/// Allows consumers to recompute only dependent rules.
/// </summary>
public sealed record ContextKeyChange(
    string ScopeId,
    ContextScopeLayer Layer,
    IReadOnlySet<string> ChangedKeys,
    long Version);

/// <summary>
/// Immutable point-in-time snapshot of context keys.
/// </summary>
public sealed class ContextKeySnapshot : IContextKeyLookup
{
    public static ContextKeySnapshot Empty { get; } = new(new Dictionary<string, ContextValue>(StringComparer.Ordinal), 0);

    private readonly Dictionary<string, ContextValue> values;

    public ContextKeySnapshot(IReadOnlyDictionary<string, ContextValue> values, long version = 0)
    {
        ArgumentNullException.ThrowIfNull(values);
        this.values = new Dictionary<string, ContextValue>(values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (!string.IsNullOrWhiteSpace(key) && value.IsSet)
                this.values[key] = value;
        }
        Version = version;
    }

    public long Version { get; }

    public bool TryGetValue(string key, out ContextValue value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            value = ContextValue.Unset;
            return false;
        }

        return values.TryGetValue(key, out value);
    }

    public IReadOnlyDictionary<string, ContextValue> Snapshot() => values;
}

/// <summary>
/// Hierarchical, owner+generation guarded context key scope.
/// Inner scopes shadow parent scopes; disposing a scope or old handle cleans up without affecting newer generations.
/// </summary>
public sealed class ContextKeyScope : IContextKeyLookup, IDisposable
{
    private sealed record KeyEntry(ContextValue Value, CommandOwner Owner, long Token);

    private readonly Lock gate = new();
    private readonly Dictionary<string, KeyEntry> entries = new(StringComparer.Ordinal);
    private readonly List<ContextKeyScope> children = [];
    private readonly CommandOwner defaultOwner;
    private long nextToken;
    private long localVersion;
    private bool disposed;

    public ContextKeyScope(string scopeId, ContextScopeLayer layer, ContextKeyScope? parent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        if (parent is not null && layer < parent.Layer)
        {
            throw new ArgumentException(
                $"Child scope layer {layer} cannot be shallower than parent layer {parent.Layer}.",
                nameof(layer));
        }

        ScopeId = scopeId.Trim();
        Layer = layer;
        Parent = parent;
        defaultOwner = CommandOwner.Builtin($"scope:{ScopeId}", 1);
        parent?.AttachChild(this);
    }

    public string ScopeId { get; }
    public ContextScopeLayer Layer { get; }
    public ContextKeyScope? Parent { get; }

    public bool IsDisposed
    {
        get
        {
            lock (gate)
            {
                return disposed;
            }
        }
    }

    public long Version
    {
        get
        {
            long version;
            lock (gate)
            {
                version = localVersion;
            }

            var parent = Parent;
            while (parent is not null)
            {
                lock (parent.gate)
                {
                    version += parent.localVersion;
                }
                parent = parent.Parent;
            }

            return version;
        }
    }

    public event Action<ContextKeyChange>? Changed;

    public ContextKeyScope CreateChild(string scopeId, ContextScopeLayer layer)
        => new(scopeId, layer, this);

    public ICommandRegistration Set(string key, ContextValue value)
        => Set(key, value, defaultOwner);

    /// <summary>
    /// Sets a key in this scope under the specified owner and generation.
    /// Returns an idempotent handle that will only remove the entry if it still matches this exact token.
    /// An older generation from the same owner is ignored and cannot overwrite a newer generation.
    /// </summary>
    public ICommandRegistration Set(string key, ContextValue value, CommandOwner owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(owner);
        owner.Validate();

        var normalizedKey = key.Trim();
        if (!value.IsSet)
        {
            Remove(normalizedKey, owner);
            return new GuardedRegistration(ScopeId, normalizedKey, owner, 0, static () => { });
        }

        long token = 0;
        bool changed = false;
        long versionSnapshot = 0;
        ContextKeyScope[] childSnapshot = [];

        lock (gate)
        {
            if (disposed)
                return new GuardedRegistration(ScopeId, normalizedKey, owner, 0, static () => { });

            if (entries.TryGetValue(normalizedKey, out var existing) &&
                existing.Owner.HasSameOwnerId(owner) &&
                owner.Generation < existing.Owner.Generation)
            {
                // Stale owner generation cannot overwrite a newer generation.
                return new GuardedRegistration(ScopeId, normalizedKey, owner, 0, static () => { });
            }

            token = ++nextToken;
            var isDifferentValue = existing is null || !existing.Value.Equals(value);
            entries[normalizedKey] = new KeyEntry(value, owner, token);
            if (isDifferentValue)
            {
                localVersion++;
                changed = true;
                versionSnapshot = Version;
                childSnapshot = children.ToArray();
            }
        }

        if (changed)
            NotifyChanged(new HashSet<string>(StringComparer.Ordinal) { normalizedKey }, versionSnapshot, childSnapshot);

        var capturedToken = token;
        return new GuardedRegistration(ScopeId, normalizedKey, owner, capturedToken, () => RevokeByToken(normalizedKey, capturedToken));
    }

    public bool Remove(string key, CommandOwner? owner = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var normalizedKey = key.Trim();
        bool removed = false;
        long versionSnapshot = 0;
        ContextKeyScope[] childSnapshot = [];

        lock (gate)
        {
            if (!entries.TryGetValue(normalizedKey, out var existing))
                return false;

            if (owner is not null)
            {
                if (!existing.Owner.HasSameOwnerId(owner) || owner.Generation < existing.Owner.Generation)
                    return false;
            }

            entries.Remove(normalizedKey);
            localVersion++;
            removed = true;
            versionSnapshot = Version;
            childSnapshot = children.ToArray();
        }

        if (removed)
            NotifyChanged(new HashSet<string>(StringComparer.Ordinal) { normalizedKey }, versionSnapshot, childSnapshot);

        return removed;
    }

    /// <summary>
    /// Revokes all keys belonging to <paramref name="ownerId"/> with generation &lt;= <paramref name="maxGeneration"/>.
    /// </summary>
    public int RevokeOwner(string ownerId, long? maxGeneration = null, bool includeChildren = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var normalizedOwner = ownerId.Trim();

        HashSet<string>? changedKeys = null;
        long versionSnapshot = 0;
        ContextKeyScope[] childSnapshot;

        lock (gate)
        {
            childSnapshot = children.ToArray();
            List<string>? toRemove = null;
            foreach (var (key, entry) in entries)
            {
                if (!entry.Owner.HasSameOwnerId(normalizedOwner))
                    continue;
                if (maxGeneration.HasValue && entry.Owner.Generation > maxGeneration.Value)
                    continue;

                toRemove ??= [];
                toRemove.Add(key);
            }

            if (toRemove is { Count: > 0 })
            {
                changedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in toRemove)
                {
                    entries.Remove(key);
                    changedKeys.Add(key);
                }
                localVersion++;
                versionSnapshot = Version;
            }
        }

        int removedCount = changedKeys?.Count ?? 0;
        if (changedKeys is { Count: > 0 })
            NotifyChanged(changedKeys, versionSnapshot, childSnapshot);

        if (includeChildren)
        {
            foreach (var child in childSnapshot)
                removedCount += child.RevokeOwner(normalizedOwner, maxGeneration, includeChildren: true);
        }

        return removedCount;
    }

    /// <summary>
    /// Clears all keys set directly in this scope (e.g., transient focus keys on focus leave).
    /// Parent scope keys remain intact and become visible again where previously shadowed.
    /// </summary>
    public int Clear()
    {
        HashSet<string>? changedKeys = null;
        long versionSnapshot = 0;
        ContextKeyScope[] childSnapshot = [];

        lock (gate)
        {
            if (entries.Count == 0)
                return 0;

            changedKeys = new HashSet<string>(entries.Keys, StringComparer.Ordinal);
            entries.Clear();
            localVersion++;
            versionSnapshot = Version;
            childSnapshot = children.ToArray();
        }

        NotifyChanged(changedKeys, versionSnapshot, childSnapshot);
        return changedKeys.Count;
    }

    public bool TryGetValue(string key, out ContextValue value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            value = ContextValue.Unset;
            return false;
        }

        var normalizedKey = key.Trim();
        lock (gate)
        {
            if (!disposed && entries.TryGetValue(normalizedKey, out var entry))
            {
                value = entry.Value;
                return true;
            }
        }

        if (Parent is not null)
            return Parent.TryGetValue(normalizedKey, out value);

        value = ContextValue.Unset;
        return false;
    }

    public IReadOnlyDictionary<string, ContextValue> Snapshot()
    {
        var merged = new Dictionary<string, ContextValue>(StringComparer.Ordinal);
        CollectInto(merged);
        return merged;
    }

    public ContextKeySnapshot CreateImmutableSnapshot()
        => new(Snapshot(), Version);

    public void Dispose()
    {
        HashSet<string>? removedKeys = null;
        long versionSnapshot = 0;
        ContextKeyScope[] childSnapshot;

        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            if (entries.Count > 0)
            {
                removedKeys = new HashSet<string>(entries.Keys, StringComparer.Ordinal);
                entries.Clear();
                localVersion++;
            }

            versionSnapshot = Version;
            childSnapshot = children.ToArray();
            children.Clear();
        }

        Parent?.DetachChild(this);

        if (removedKeys is { Count: > 0 })
            NotifySelfChanged(removedKeys, versionSnapshot);

        foreach (var child in childSnapshot)
            child.Dispose();
    }

    private void CollectInto(Dictionary<string, ContextValue> target)
    {
        Parent?.CollectInto(target);
        lock (gate)
        {
            if (disposed)
                return;

            foreach (var (key, entry) in entries)
                target[key] = entry.Value;
        }
    }

    private void RevokeByToken(string key, long token)
    {
        bool removed = false;
        long versionSnapshot = 0;
        ContextKeyScope[] childSnapshot = [];

        lock (gate)
        {
            if (entries.TryGetValue(key, out var existing) && existing.Token == token)
            {
                entries.Remove(key);
                localVersion++;
                removed = true;
                versionSnapshot = Version;
                childSnapshot = children.ToArray();
            }
        }

        if (removed)
            NotifyChanged(new HashSet<string>(StringComparer.Ordinal) { key }, versionSnapshot, childSnapshot);
    }

    private void AttachChild(ContextKeyScope child)
    {
        lock (gate)
        {
            if (!disposed)
                children.Add(child);
        }
    }

    private void DetachChild(ContextKeyScope child)
    {
        lock (gate)
        {
            children.Remove(child);
        }
    }

    private void NotifyChanged(IReadOnlySet<string> changedKeys, long version, ContextKeyScope[] childSnapshot)
    {
        NotifySelfChanged(changedKeys, version);
        foreach (var child in childSnapshot)
            child.PropagateAncestorChange(changedKeys);
    }

    private void PropagateAncestorChange(IReadOnlySet<string> ancestorChangedKeys)
    {
        HashSet<string>? visibleChanged = null;
        long versionSnapshot = 0;
        ContextKeyScope[] childSnapshot;

        lock (gate)
        {
            if (disposed)
                return;

            foreach (var key in ancestorChangedKeys)
            {
                if (!entries.ContainsKey(key))
                {
                    visibleChanged ??= new HashSet<string>(StringComparer.Ordinal);
                    visibleChanged.Add(key);
                }
            }

            if (visibleChanged is null || visibleChanged.Count == 0)
                return;

            versionSnapshot = Version;
            childSnapshot = children.ToArray();
        }

        NotifyChanged(visibleChanged, versionSnapshot, childSnapshot);
    }

    private void NotifySelfChanged(IReadOnlySet<string> changedKeys, long version)
    {
        var handlers = Changed;
        if (handlers is null)
            return;

        var change = new ContextKeyChange(ScopeId, Layer, changedKeys, version);
        foreach (Action<ContextKeyChange> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(change);
            }
            catch
            {
                // Subscriber failures must never roll back committed context state.
            }
        }
    }
}
