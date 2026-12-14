using System.Collections.Immutable;

namespace AwA.Code.Core.Layout;

public enum SplitAxis
{
    /// <summary>Left / Right split (x axis).</summary>
    Horizontal = 0,

    /// <summary>Top / Bottom split (y axis).</summary>
    Vertical = 1,
}

public enum LayoutDropEdge
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3,
}

public enum EditorInputKind
{
    Text = 0,
    Diff = 1,
    Custom = 2,
}

public abstract record LayoutNode
{
    private protected LayoutNode()
    {
    }

    public int GetDepth() => this switch
    {
        LeafLayoutNode => 1,
        SplitLayoutNode split => 1 + Math.Max(split.First.GetDepth(), split.Second.GetDepth()),
        _ => 1,
    };

    public int CountLeaves() => this switch
    {
        LeafLayoutNode => 1,
        SplitLayoutNode split => split.First.CountLeaves() + split.Second.CountLeaves(),
        _ => 0,
    };

    public string GetFirstLeafGroupId() => this switch
    {
        LeafLayoutNode leaf => leaf.GroupId,
        SplitLayoutNode split => split.First.GetFirstLeafGroupId(),
        _ => throw new InvalidOperationException("Unsupported layout node type."),
    };

    public void CollectLeafGroupIds(ICollection<string> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        switch (this)
        {
            case LeafLayoutNode leaf:
                target.Add(leaf.GroupId);
                break;
            case SplitLayoutNode split:
                split.First.CollectLeafGroupIds(target);
                split.Second.CollectLeafGroupIds(target);
                break;
        }
    }

    public void CollectSplitIds(ICollection<string> target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (this is SplitLayoutNode split)
        {
            target.Add(split.SplitId);
            split.First.CollectSplitIds(target);
            split.Second.CollectSplitIds(target);
        }
    }

    public SplitLayoutNode? FindSplit(string splitId)
    {
        if (this is not SplitLayoutNode split)
            return null;
        if (string.Equals(split.SplitId, splitId, StringComparison.Ordinal))
            return split;
        return split.First.FindSplit(splitId) ?? split.Second.FindSplit(splitId);
    }

    public bool ContainsGroup(string groupId) => this switch
    {
        LeafLayoutNode leaf => string.Equals(leaf.GroupId, groupId, StringComparison.Ordinal),
        SplitLayoutNode split => split.First.ContainsGroup(groupId) || split.Second.ContainsGroup(groupId),
        _ => false,
    };
}

public sealed record LeafLayoutNode(string GroupId) : LayoutNode;

public sealed record SplitLayoutNode(
    string SplitId,
    SplitAxis Axis,
    double FirstShare,
    LayoutNode First,
    LayoutNode Second) : LayoutNode;

/// <summary>
/// Canonical editor input reference supporting Text, Diff, and Custom editors with canonical equivalence.
/// </summary>
public sealed record EditorInputRef(
    EditorInputKind Kind,
    string? DocumentId = null,
    string? ResourceUri = null,
    string? OriginalResourceUri = null,
    string? CustomTypeId = null)
{
    /// <summary>
    /// Indicates whether this input can be duplicated across split groups (moving an existing view is always allowed).
    /// </summary>
    public bool IsSplittable { get; init; } = true;

    public static EditorInputRef Text(string documentId, string? resourceUri = null, bool isSplittable = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        return new EditorInputRef(EditorInputKind.Text, DocumentId: documentId, ResourceUri: resourceUri)
        {
            IsSplittable = isSplittable,
        };
    }

    public static EditorInputRef Diff(
        string modifiedDocumentId,
        string originalResourceUri,
        string? modifiedResourceUri = null,
        bool isSplittable = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modifiedDocumentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalResourceUri);
        return new EditorInputRef(
            EditorInputKind.Diff,
            DocumentId: modifiedDocumentId,
            ResourceUri: modifiedResourceUri,
            OriginalResourceUri: originalResourceUri)
        {
            IsSplittable = isSplittable,
        };
    }

    public static EditorInputRef Custom(
        string customTypeId,
        string? resourceUri = null,
        string? documentId = null,
        bool isSplittable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customTypeId);
        return new EditorInputRef(
            EditorInputKind.Custom,
            DocumentId: documentId,
            ResourceUri: resourceUri,
            CustomTypeId: customTypeId)
        {
            IsSplittable = isSplittable,
        };
    }

    public bool HasIdentity => Kind switch
    {
        EditorInputKind.Text => !string.IsNullOrWhiteSpace(DocumentId) || !string.IsNullOrWhiteSpace(ResourceUri),
        EditorInputKind.Diff => (!string.IsNullOrWhiteSpace(DocumentId) || !string.IsNullOrWhiteSpace(ResourceUri))
            && !string.IsNullOrWhiteSpace(OriginalResourceUri),
        EditorInputKind.Custom => !string.IsNullOrWhiteSpace(CustomTypeId),
        _ => false,
    };

    public bool Equals(EditorInputRef? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null || Kind != other.Kind)
            return false;

        var left = GetCanonicalKey();
        var right = other.GetCanonicalKey();
        return left.Kind == right.Kind
            && string.Equals(left.Part1, right.Part1, StringComparison.Ordinal)
            && string.Equals(left.Part2, right.Part2, StringComparison.Ordinal)
            && string.Equals(left.Part3, right.Part3, StringComparison.Ordinal);
    }

    public override int GetHashCode()
    {
        var key = GetCanonicalKey();
        var hash = new HashCode();
        hash.Add(key.Kind);
        hash.Add(key.Part1, StringComparer.Ordinal);
        hash.Add(key.Part2, StringComparer.Ordinal);
        hash.Add(key.Part3, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    internal (EditorInputKind Kind, string? Part1, string? Part2, string? Part3) GetCanonicalKey()
    {
        return Kind switch
        {
            EditorInputKind.Text => NormalizeToken(DocumentId) is { } docId
                ? (EditorInputKind.Text, "doc", docId, null)
                : (EditorInputKind.Text, "uri", NormalizeResource(ResourceUri), null),

            EditorInputKind.Diff => (
                EditorInputKind.Diff,
                NormalizeToken(DocumentId) is { } modDoc
                    ? "doc:" + modDoc
                    : "uri:" + NormalizeResource(ResourceUri),
                NormalizeResource(OriginalResourceUri),
                null),

            EditorInputKind.Custom => (
                EditorInputKind.Custom,
                NormalizeToken(CustomTypeId),
                NormalizeResource(ResourceUri),
                NormalizeToken(DocumentId)),

            _ => (Kind, NormalizeToken(DocumentId), NormalizeResource(ResourceUri), NormalizeToken(CustomTypeId)),
        };
    }

    public static string? NormalizeResource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var normalized = uri.AbsoluteUri;
            return uri.IsFile && OperatingSystem.IsWindows()
                ? normalized.ToLowerInvariant()
                : normalized;
        }

        var slashNormalized = trimmed.Replace('\\', '/');
        return OperatingSystem.IsWindows()
            ? slashNormalized.ToLowerInvariant()
            : slashNormalized;
    }

    private static string? NormalizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return raw.Trim();
    }
}

public sealed record EditorViewSnapshot(
    int LineNumber,
    int Column,
    int? TopLineNumber = null);

public sealed record EditorViewRecord(
    string ViewId,
    EditorInputRef Input,
    bool IsPinned,
    EditorViewSnapshot? ViewState = null);

public sealed record EditorGroupRecord(
    string GroupId,
    IReadOnlyList<string> OrderedViewIds,
    string? SelectedViewId,
    string? PreviewViewId,
    IReadOnlyList<string> MruViewIds);

public sealed record EditorGridState(
    long Revision,
    LayoutNode Root,
    string ActiveGroupId,
    string? MaximizedGroupId,
    IReadOnlyDictionary<string, EditorGroupRecord> Groups,
    IReadOnlyDictionary<string, EditorViewRecord> Views)
{
    public const string DefaultInitialGroupId = "g1";

    public static EditorGridState CreateInitial(string initialGroupId = DefaultInitialGroupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initialGroupId);
        var group = new EditorGroupRecord(
            initialGroupId,
            ImmutableArray<string>.Empty,
            SelectedViewId: null,
            PreviewViewId: null,
            MruViewIds: ImmutableArray<string>.Empty);
        var groups = ImmutableDictionary<string, EditorGroupRecord>.Empty.Add(initialGroupId, group);
        return new EditorGridState(
            Revision: 0,
            Root: new LeafLayoutNode(initialGroupId),
            ActiveGroupId: initialGroupId,
            MaximizedGroupId: null,
            Groups: groups,
            Views: ImmutableDictionary<string, EditorViewRecord>.Empty);
    }

    public LayoutNode GetProjectedRoot()
    {
        if (MaximizedGroupId is not null && Groups.ContainsKey(MaximizedGroupId))
            return new LeafLayoutNode(MaximizedGroupId);
        return Root;
    }

    public IReadOnlyList<string> GetLeafGroupIds()
    {
        var leaves = new List<string>();
        Root.CollectLeafGroupIds(leaves);
        return leaves;
    }

    public EditorGroupRecord? FindGroupContainingView(string viewId)
    {
        foreach (var group in Groups.Values)
        {
            for (int i = 0; i < group.OrderedViewIds.Count; i++)
            {
                if (string.Equals(group.OrderedViewIds[i], viewId, StringComparison.Ordinal))
                    return group;
            }
        }
        return null;
    }

    public int GetDocumentReferenceCount(string documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            return 0;

        var trimmed = documentId.Trim();
        int count = 0;
        foreach (var view in Views.Values)
        {
            if (string.Equals(view.Input.DocumentId?.Trim(), trimmed, StringComparison.Ordinal))
                count++;
        }
        return count;
    }

    public IReadOnlyDictionary<string, int> GetDocumentReferenceCounts()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var view in Views.Values)
        {
            var docId = view.Input.DocumentId?.Trim();
            if (string.IsNullOrEmpty(docId))
                continue;
            counts[docId] = counts.TryGetValue(docId, out var current) ? current + 1 : 1;
        }
        return counts;
    }
}
