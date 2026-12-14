namespace AwA.Code.Core.Tasks;

public enum TaskGraphErrorKind
{
    None = 0,
    DuplicateTaskId = 1,
    MissingTask = 2,
    MissingDependency = 3,
    CyclicDependency = 4,
    AmbiguousTaskReference = 5,
    UnsupportedTask = 6,
}

/// <summary>
/// A single deduplicated node within a validated DAG <see cref="TaskGraphPlan"/>.
/// </summary>
public sealed record TaskGraphNode(
    TaskDefinition Task,
    IReadOnlyList<string> DependencyTaskIds,
    IReadOnlyList<string> DependentTaskIds,
    TaskDependsOrder DependsOrder);

/// <summary>
/// Validated acyclic execution graph for a root task and all of its transitive dependencies.
/// Shared (diamond) dependencies appear exactly once in <see cref="Nodes"/> and <see cref="TopologicalOrder"/>.
/// </summary>
public sealed record TaskGraphPlan(
    string RootTaskId,
    IReadOnlyList<TaskGraphNode> TopologicalOrder,
    IReadOnlyDictionary<string, TaskGraphNode> NodesById)
{
    public IReadOnlyList<TaskGraphNode> Nodes => TopologicalOrder;
    public TaskGraphNode RootNode => NodesById[RootTaskId];
}

/// <summary>
/// Result of planning a task DAG via <see cref="TaskGraphPlanner"/>.
/// </summary>
public sealed record TaskGraphPlanResult(
    bool Succeeded,
    TaskGraphPlan? Plan,
    TaskGraphErrorKind ErrorKind = TaskGraphErrorKind.None,
    string? ErrorMessage = null,
    IReadOnlyList<string>? FailureChain = null,
    IReadOnlyList<string>? FailureTaskIds = null)
{
    public IReadOnlyList<string> SafeFailureChain => FailureChain ?? [];
}

/// <summary>
/// Builds a deduplicated directed acyclic graph (DAG) from a task catalog by resolving
/// <see cref="TaskDefinition.Id"/> and <see cref="TaskDefinition.Label"/> references.
/// Detects missing dependencies, ambiguous references, unsupported tasks, and circular
/// dependencies with exact failure chains (e.g. <c>A -&gt; B -&gt; C -&gt; A</c>).
/// </summary>
public static class TaskGraphPlanner
{
    private enum VisitState
    {
        Unvisited = 0,
        Visiting = 1,
        Visited = 2,
    }

    public static TaskGraphPlanResult Plan(
        IReadOnlyList<TaskDefinition> catalog,
        string rootTaskIdOrLabel,
        string? preferredWorkspaceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (string.IsNullOrWhiteSpace(rootTaskIdOrLabel))
        {
            return new TaskGraphPlanResult(
                Succeeded: false,
                Plan: null,
                ErrorKind: TaskGraphErrorKind.MissingTask,
                ErrorMessage: "Target task identifier or label must not be empty.",
                FailureChain: []);
        }

        var byId = new Dictionary<string, TaskDefinition>(StringComparer.Ordinal);
        var byLabel = new Dictionary<string, List<TaskDefinition>>(StringComparer.Ordinal);

        for (int i = 0; i < catalog.Count; i++)
        {
            var task = catalog[i] ?? throw new ArgumentNullException(nameof(catalog), $"Task catalog entry at index {i} is null.");
            if (!byId.TryAdd(task.Id, task))
            {
                return new TaskGraphPlanResult(
                    Succeeded: false,
                    Plan: null,
                    ErrorKind: TaskGraphErrorKind.DuplicateTaskId,
                    ErrorMessage: $"Duplicate task ID '{task.Id}' found in task catalog.",
                    FailureChain: [task.Label],
                    FailureTaskIds: [task.Id]);
            }

            if (!byLabel.TryGetValue(task.Label, out var labelList))
            {
                labelList = [];
                byLabel[task.Label] = labelList;
            }
            labelList.Add(task);
        }

        var targetRef = rootTaskIdOrLabel.Trim();
        var rootLookup = ResolveReference(targetRef, preferredWorkspaceRoot, byId, byLabel);
        if (rootLookup.Status == LookupStatus.Missing)
        {
            return new TaskGraphPlanResult(
                Succeeded: false,
                Plan: null,
                ErrorKind: TaskGraphErrorKind.MissingTask,
                ErrorMessage: $"Task '{targetRef}' was not found.",
                FailureChain: [targetRef]);
        }

        if (rootLookup.Status == LookupStatus.Ambiguous)
        {
            return new TaskGraphPlanResult(
                Succeeded: false,
                Plan: null,
                ErrorKind: TaskGraphErrorKind.AmbiguousTaskReference,
                ErrorMessage: $"Task label '{targetRef}' is ambiguous across multiple workspace roots; specify the task ID.",
                FailureChain: [targetRef]);
        }

        var rootTask = rootLookup.Task!;
        var states = new Dictionary<string, VisitState>(StringComparer.Ordinal);
        var pathStack = new List<TaskDefinition>();
        var topoOrder = new List<TaskDefinition>();
        var depsByTaskId = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var dependentsByTaskId = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        TaskGraphPlanResult? failure = null;

        void Visit(TaskDefinition current)
        {
            if (failure is not null)
                return;

            if (!current.IsSupported)
            {
                var chain = BuildChain(pathStack, current.Label);
                var ids = BuildIdChain(pathStack, current.Id);
                failure = new TaskGraphPlanResult(
                    Succeeded: false,
                    Plan: null,
                    ErrorKind: TaskGraphErrorKind.UnsupportedTask,
                    ErrorMessage: current.UnsupportedReason ?? $"Task '{current.Label}' is not supported.",
                    FailureChain: chain,
                    FailureTaskIds: ids);
                return;
            }

            states[current.Id] = VisitState.Visiting;
            pathStack.Add(current);

            var resolvedDepIds = new List<string>();
            HashSet<string> seenDepsForNode = [with(StringComparer.Ordinal)];

            for (int i = 0; i < current.DependsOn.Count; i++)
            {
                var depRef = current.DependsOn[i]?.Trim();
                if (string.IsNullOrEmpty(depRef))
                    continue;

                var depLookup = ResolveReference(depRef, current.WorkspaceRoot, byId, byLabel);
                if (depLookup.Status == LookupStatus.Missing)
                {
                    var chain = BuildChain(pathStack, depRef);
                    var ids = BuildIdChain(pathStack, depRef);
                    failure = new TaskGraphPlanResult(
                        Succeeded: false,
                        Plan: null,
                        ErrorKind: TaskGraphErrorKind.MissingDependency,
                        ErrorMessage: $"Missing dependency '{depRef}' in chain: {string.Join(" -> ", chain)}",
                        FailureChain: chain,
                        FailureTaskIds: ids);
                    return;
                }

                if (depLookup.Status == LookupStatus.Ambiguous)
                {
                    var chain = BuildChain(pathStack, depRef);
                    var ids = BuildIdChain(pathStack, depRef);
                    failure = new TaskGraphPlanResult(
                        Succeeded: false,
                        Plan: null,
                        ErrorKind: TaskGraphErrorKind.AmbiguousTaskReference,
                        ErrorMessage: $"Ambiguous dependency '{depRef}' in chain: {string.Join(" -> ", chain)}",
                        FailureChain: chain,
                        FailureTaskIds: ids);
                    return;
                }

                var depTask = depLookup.Task!;
                states.TryGetValue(depTask.Id, out var depState);

                if (depState == VisitState.Visiting)
                {
                    int cycleStart = -1;
                    for (int s = 0; s < pathStack.Count; s++)
                    {
                        if (string.Equals(pathStack[s].Id, depTask.Id, StringComparison.Ordinal))
                        {
                            cycleStart = s;
                            break;
                        }
                    }

                    var cycleLabels = new List<string>();
                    var cycleIds = new List<string>();
                    if (cycleStart >= 0)
                    {
                        for (int s = cycleStart; s < pathStack.Count; s++)
                        {
                            cycleLabels.Add(pathStack[s].Label);
                            cycleIds.Add(pathStack[s].Id);
                        }
                    }
                    cycleLabels.Add(depTask.Label);
                    cycleIds.Add(depTask.Id);

                    failure = new TaskGraphPlanResult(
                        Succeeded: false,
                        Plan: null,
                        ErrorKind: TaskGraphErrorKind.CyclicDependency,
                        ErrorMessage: $"Circular task dependency detected: {string.Join(" -> ", cycleLabels)}",
                        FailureChain: cycleLabels,
                        FailureTaskIds: cycleIds);
                    return;
                }

                if (seenDepsForNode.Add(depTask.Id))
                {
                    resolvedDepIds.Add(depTask.Id);
                    if (!dependentsByTaskId.TryGetValue(depTask.Id, out var depDependents))
                    {
                        depDependents = [];
                        dependentsByTaskId[depTask.Id] = depDependents;
                    }
                    depDependents.Add(current.Id);
                }

                if (depState == VisitState.Unvisited)
                {
                    Visit(depTask);
                    if (failure is not null)
                        return;
                }
            }

            pathStack.RemoveAt(pathStack.Count - 1);
            states[current.Id] = VisitState.Visited;
            depsByTaskId[current.Id] = resolvedDepIds;
            topoOrder.Add(current);
        }

        Visit(rootTask);

        if (failure is not null)
            return failure;

        var nodes = new List<TaskGraphNode>(topoOrder.Count);
        var nodesById = new Dictionary<string, TaskGraphNode>(topoOrder.Count, StringComparer.Ordinal);

        for (int i = 0; i < topoOrder.Count; i++)
        {
            var task = topoOrder[i];
            var deps = depsByTaskId.TryGetValue(task.Id, out var depList)
                ? depList.AsReadOnly()
                : (IReadOnlyList<string>)[];
            var dependents = dependentsByTaskId.TryGetValue(task.Id, out var dependentList)
                ? dependentList.AsReadOnly()
                : (IReadOnlyList<string>)[];

            var node = new TaskGraphNode(
                Task: task,
                DependencyTaskIds: deps,
                DependentTaskIds: dependents,
                DependsOrder: task.DependsOrder);
            nodes.Add(node);
            nodesById[task.Id] = node;
        }

        var plan = new TaskGraphPlan(
            RootTaskId: rootTask.Id,
            TopologicalOrder: nodes.AsReadOnly(),
            NodesById: nodesById.AsReadOnly());

        return new TaskGraphPlanResult(
            Succeeded: true,
            Plan: plan,
            ErrorKind: TaskGraphErrorKind.None);
    }

    private enum LookupStatus
    {
        Found,
        Missing,
        Ambiguous,
    }

    private readonly record struct LookupResult(LookupStatus Status, TaskDefinition? Task);

    private static LookupResult ResolveReference(
        string reference,
        string? preferredWorkspaceRoot,
        Dictionary<string, TaskDefinition> byId,
        Dictionary<string, List<TaskDefinition>> byLabel)
    {
        if (byId.TryGetValue(reference, out var exactById))
            return new LookupResult(LookupStatus.Found, exactById);

        if (!byLabel.TryGetValue(reference, out var candidates) || candidates.Count == 0)
            return new LookupResult(LookupStatus.Missing, null);

        if (candidates.Count == 1)
            return new LookupResult(LookupStatus.Found, candidates[0]);

        if (!string.IsNullOrWhiteSpace(preferredWorkspaceRoot))
        {
            var pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            TaskDefinition? sameRootMatch = null;
            int sameRootCount = 0;

            for (int i = 0; i < candidates.Count; i++)
            {
                if (string.Equals(candidates[i].WorkspaceRoot, preferredWorkspaceRoot, pathComparison))
                {
                    sameRootMatch = candidates[i];
                    sameRootCount++;
                }
            }

            if (sameRootCount == 1)
                return new LookupResult(LookupStatus.Found, sameRootMatch);
        }

        return new LookupResult(LookupStatus.Ambiguous, null);
    }

    private static IReadOnlyList<string> BuildChain(List<TaskDefinition> stack, string terminalLabel)
    {
        var chain = new List<string>(stack.Count + 1);
        for (int i = 0; i < stack.Count; i++)
            chain.Add(stack[i].Label);
        chain.Add(terminalLabel);
        return chain;
    }

    private static IReadOnlyList<string> BuildIdChain(List<TaskDefinition> stack, string terminalId)
    {
        var chain = new List<string>(stack.Count + 1);
        for (int i = 0; i < stack.Count; i++)
            chain.Add(stack[i].Id);
        chain.Add(terminalId);
        return chain;
    }
}
