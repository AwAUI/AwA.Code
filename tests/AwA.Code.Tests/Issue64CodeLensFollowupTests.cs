using AwA.Code.Desktop.LanguageFeatures;

namespace AwA.Code.Tests;

public sealed class Issue64CodeLensFollowupTests
{
    [Fact]
    public void Issue64Followup_SwitchExpressionDiscardArmThrowNew_DoesNotProduceFalsePositiveCodeLens()
    {
        var source = """
            namespace Demo.Storage;

            public sealed class StrategyFactory
            {
                public IStorageStrategy Create(StorageOptions options)
                {
                    return options.SelectionStrategy switch
                    {
                        "Sequential" => new SequentialStrategy(),
                        "RoundRobin" => new RoundRobinStrategy(),
                        "SpaceBased" => new SpaceBasedStrategy(),
                        "PriorityBased" => new PriorityBasedStrategy(),
                        _ => throw new InvalidOperationException(
                            $"不支持的存储路径选择策略: {options.SelectionStrategy}")
                    };
                }
            }
            """;

        var decls = WorkspaceReferenceCodeLensAnalyzer.ExtractDeclarations(source, "csharp", CancellationToken.None);

        Assert.Equal(2, decls.Count);
        Assert.Contains(decls, static d => d is { SymbolName: "StrategyFactory", Kind: "class" });
        Assert.Contains(decls, static d => d is { SymbolName: "Create", Kind: "method" });
        Assert.DoesNotContain(decls, static d => d.SymbolName == "InvalidOperationException");
        Assert.DoesNotContain(decls, static d => d.SymbolName is "SequentialStrategy" or "RoundRobinStrategy" or "SpaceBasedStrategy" or "PriorityBasedStrategy");

        // Even when InvalidOperationException appears >100 times in peer workspace files,
        // AnalyzeDocument must never emit a bogus "99+ references" CodeLens on the switch arm.
        var peerText = string.Join('\n', Enumerable.Repeat("throw new InvalidOperationException(\"boom\");", 120));
        var openDocs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/workspace/Peer.cs"] = peerText,
        };

        var entries = WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
            source,
            new Uri("file:///workspace/StrategyFactory.cs"),
            "csharp",
            workspaceRoot: null,
            openDocumentsByRealPath: openDocs,
            CancellationToken.None);

        Assert.Equal(2, entries.Count);
        Assert.DoesNotContain(entries, static e => e.Declaration.SymbolName == "InvalidOperationException");
    }

    [Fact]
    public void Issue64Followup_SwitchExpressionArms_AllPatternFormsAreRejected()
    {
        var source = """
            namespace Demo;

            public sealed class PatternDispatcher
            {
                public object Dispatch(object? value, Options options) =>
                    value switch
                    {
                        StrategyKind.Sequential => new SequentialStrategy(),
                        StrategyKind.PriorityBased when options.Enabled => new PriorityBasedStrategy(
                            options.Weight),
                        int n when n > 0 => CreatePositive(n),
                        > 0 and < 10 => CreateBounded(),
                        { Count: > 0 } => CreateNonEmpty(),
                        [var first, ..] => CreateFromFirst(first),
                        (int a, int b) => new PairStrategy(a, b),
                        null => throw new ArgumentNullException(nameof(value)),
                        _ => throw new InvalidOperationException(
                            "unsupported")
                    };
            }
            """;

        var decls = WorkspaceReferenceCodeLensAnalyzer.ExtractDeclarations(source, "csharp", CancellationToken.None);

        Assert.Equal(2, decls.Count);
        Assert.Contains(decls, static d => d is { SymbolName: "PatternDispatcher", Kind: "class" });
        Assert.Contains(decls, static d => d is { SymbolName: "Dispatch", Kind: "method" });
    }

    [Fact]
    public void Issue64Followup_ExpressionsStatementsLambdasAndObjectCreations_AreNeverDeclarations()
    {
        var source = """
            namespace Demo;

            public sealed class ExpressionAudit
            {
                private readonly IStorageStrategy _fallback =
                    new SequentialStrategy(
                        "default");

                public async IAsyncEnumerable<object> ExecuteAsync(
                    bool flag,
                    object? maybe,
                    int count,
                    List<int> items,
                    FileHelper file,
                    AsyncRunner async,
                    PartialRunner partial,
                    RecordItem record)
                {
                    if (flag)
                        throw new InvalidOperationException(
                            "bad flag");
                    else if (count == 0)
                        yield return new SequentialStrategy(
                            "empty");

                    foreach (var item in items)
                    {
                        await RunAsync(item);
                        yield return await CreateItemAsync(
                            item);
                    }

                    for (int i = 0; i < count; i++)
                        while (flag)
                            using (var scope = new DisposableScope(i))
                                lock (items)
                                    items.Add(i);

                    switch (count)
                    {
                        case 1:
                            yield return new RoundRobinStrategy(
                                "one");
                            break;
                    }

                    try
                    {
                        var created = flag
                            ? new SequentialStrategy(
                                "a")
                            : new RoundRobinStrategy(
                                "b");
                        var coalesced = maybe ?? new SpaceBasedStrategy(
                            "c");
                        var equalCheck = maybe == new PriorityBasedStrategy(
                            "d");
                        Invoke(
                            strategy: new SequentialStrategy(
                                "named"),
                            lambda1: x => CreateOne(x),
                            lambda2: (a, b) => new PairStrategy(a, b),
                            lambda3: _ => HandleDiscard(),
                            lambda4: static () => new SequentialStrategy(),
                            lambda5: async () => await RunAsync(0),
                            lambda6: static x => new SequentialStrategy(x),
                            lambda7: async x => await RunAsync(x),
                            lambda8: static (int a, int b) => new PairStrategy(a, b),
                            lambda9: record => HandleRecord(record));

                        file.Open(
                            "a.txt");
                        async.Run(
                            "job");
                        partial.Invoke(
                            "step");
                        record.Process(
                            1);
                        record = GetRecord(
                            2);
                    }
                    catch (Exception ex)
                    {
                        throw new System.InvalidOperationException(
                            ex.Message);
                    }
                }

                public object ReturnNew()
                {
                    return new System.Collections.Generic.List<string>(
                        16);
                }
            }
            """;

        var decls = WorkspaceReferenceCodeLensAnalyzer.ExtractDeclarations(source, "csharp", CancellationToken.None);

        Assert.Equal(3, decls.Count);
        Assert.Contains(decls, static d => d is { SymbolName: "ExpressionAudit", Kind: "class" });
        Assert.Contains(decls, static d => d is { SymbolName: "ExecuteAsync", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "ReturnNew", Kind: "method" });
    }

    [Fact]
    public void Issue64Followup_ArrowAndBraceBeforeParen_EmitPropertyInsteadOfRhsCall()
    {
        var source = """
            namespace Demo;

            public sealed class Metrics
            {
                public int Total => ComputeTotal(1, 2);
                public IStorageStrategy DefaultStrategy => new SequentialStrategy();
                public int Count { get { return ComputeCount(); } }
                public int LazyCount { get => ComputeCount(); }
                public static readonly IStorageStrategy Shared = CreateDefault();
                public const string Version = "1.0.0";
            }
            """;

        var decls = WorkspaceReferenceCodeLensAnalyzer.ExtractDeclarations(source, "csharp", CancellationToken.None);

        Assert.Contains(decls, static d => d is { SymbolName: "Metrics", Kind: "class" });
        Assert.Contains(decls, static d => d is { SymbolName: "Total", Kind: "property" });
        Assert.Contains(decls, static d => d is { SymbolName: "DefaultStrategy", Kind: "property" });
        Assert.Contains(decls, static d => d is { SymbolName: "Count", Kind: "property" });
        Assert.Contains(decls, static d => d is { SymbolName: "LazyCount", Kind: "property" });
        Assert.Contains(decls, static d => d is { SymbolName: "Version", Kind: "constant" });

        Assert.DoesNotContain(decls, static d => d.SymbolName is "ComputeTotal" or "SequentialStrategy" or "ComputeCount" or "CreateDefault");
    }

    [Fact]
    public void Issue64Followup_GenuineCSharpDeclarations_ContinueToMatchAccurately()
    {
        var source = """
            namespace Demo;

            public interface IRepository<T>
            {
                Task<T?> FindAsync(string id, CancellationToken ct = default);
                int Count(bool includeDeleted);
                static abstract T Parse(string raw);
                string Describe(int id) => id switch
                {
                    0 => "zero",
                    _ => throw new InvalidOperationException(
                        "bad id")
                };
            }

            public enum Mode
            {
                Fast,
                Safe
            }

            public struct Point
            {
                public readonly int DistanceSquared() => 0;
            }

            public record Person(string Name, int Age);
            public sealed record class Node(int Value);
            public readonly record struct SpanRange(int Start, int Length);
            file sealed class FileLocalHelper { }

            public partial class PrimaryService(string name)
            {
                public const int MaxRetries = 3;
                public required string DisplayName { get; init; }
                public string Summary => name;

                static PrimaryService() { }
                public PrimaryService() : this("default") { }
                public partial PrimaryService(int seed);

                public void Execute() { }
                public static async Task<IReadOnlyList<string?>> LoadAllAsync<TItem>(int limit) => [];
                public (bool Ok, string? Error) TryValidate(string input) => (true, null);
                public int?[]? GetNullableScores() => null;
                public unsafe byte* GetPointer() => null;
                public new void HideBase() { }
                public ref readonly int GetSlotRef(int index) => throw new NotSupportedException();
                public abstract void MustImplement();
                public partial void OnInitialized();
                public static extern int NativeInvoke(nint handle);
            }
            """;

        var decls = WorkspaceReferenceCodeLensAnalyzer.ExtractDeclarations(source, "csharp", CancellationToken.None);

        // Types
        Assert.Contains(decls, static d => d is { SymbolName: "IRepository", Kind: "interface" });
        Assert.Contains(decls, static d => d is { SymbolName: "Mode", Kind: "enum" });
        Assert.Contains(decls, static d => d is { SymbolName: "Point", Kind: "struct" });
        Assert.Contains(decls, static d => d is { SymbolName: "Person", Kind: "record" });
        Assert.Contains(decls, static d => d is { SymbolName: "Node", Kind: "record" });
        Assert.Contains(decls, static d => d is { SymbolName: "SpanRange", Kind: "record" });
        Assert.Contains(decls, static d => d is { SymbolName: "FileLocalHelper", Kind: "class" });
        Assert.Contains(decls, static d => d is { SymbolName: "PrimaryService", Kind: "class" });

        // Interface methods (and no false positive on switch arm inside interface default method)
        Assert.Contains(decls, static d => d is { SymbolName: "FindAsync", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "Count", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "Parse", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "Describe", Kind: "method" });
        Assert.DoesNotContain(decls, static d => d.SymbolName == "InvalidOperationException");

        // Struct method, constants, properties
        Assert.Contains(decls, static d => d is { SymbolName: "DistanceSquared", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "MaxRetries", Kind: "constant" });
        Assert.Contains(decls, static d => d is { SymbolName: "DisplayName", Kind: "property" });
        Assert.Contains(decls, static d => d is { SymbolName: "Summary", Kind: "property" });

        // Constructors (static, instance, C# 14 partial)
        Assert.Equal(3, decls.Count(static d => d is { SymbolName: "PrimaryService", Kind: "method" }));

        // Methods (modifiers, generics, tuples, nullable arrays, pointers, new hiding, ref readonly, abstract/partial/extern)
        Assert.Contains(decls, static d => d is { SymbolName: "Execute", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "LoadAllAsync", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "TryValidate", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "GetNullableScores", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "GetPointer", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "HideBase", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "GetSlotRef", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "MustImplement", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "OnInitialized", Kind: "method" });
        Assert.Contains(decls, static d => d is { SymbolName: "NativeInvoke", Kind: "method" });
        Assert.DoesNotContain(decls, static d => d.SymbolName == "NotSupportedException");
    }
}
