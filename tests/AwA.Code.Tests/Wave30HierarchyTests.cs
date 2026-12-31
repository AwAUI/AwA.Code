using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed partial class Wave30HierarchyTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. C# Multi-File Call Hierarchy (Incoming, Outgoing, Comments/Strings, Open Buffer Override)
    // -------------------------------------------------------------------------

    [Fact]
    public void CSharp_CallHierarchy_IncomingAndOutgoingCalls_AcrossMultipleFiles_WithExactCallSitesAndOpenDocumentOverrides()
    {
        var wsDir = CreateTempDirectory("awacode-wave30-cs-call-").FullName;

        var pricingCode = """
            namespace Shop;

            public sealed class PricingEngine
            {
                public decimal CalculateTotal(decimal subtotal)
                {
                    var tax = ComputeTax(subtotal);
                    var fee = FeeHelper.ComputeFee(subtotal);
                    // FakeCall(subtotal);
                    var label = "CalculateTotal(10) ComputeTax(20)";
                    return subtotal + tax + fee;
                }

                private decimal ComputeTax(decimal amount) => amount * 0.1m;
            }
            """;

        var feeHelperCode = """
            namespace Shop;

            public static class FeeHelper
            {
                public static decimal ComputeFee(decimal amount) => amount > 100m ? 0m : 5m;
            }
            """;

        var checkoutCode = """
            namespace Shop;

            public sealed class CheckoutService
            {
                private readonly PricingEngine engine = new();

                public decimal SubmitOrder(decimal a, decimal b)
                {
                    var first = engine.CalculateTotal(a);
                    /* engine.CalculateTotal(999); */
                    var second = engine.CalculateTotal(b);
                    return first + second;
                }

                public decimal QuickQuote(decimal x) => engine.CalculateTotal(x);
            }
            """;

        var pricingPath = WriteWorkspaceFile(wsDir, "Shop/PricingEngine.cs", pricingCode);
        var feePath = WriteWorkspaceFile(wsDir, "Shop/FeeHelper.cs", feeHelperCode);
        var checkoutPath = WriteWorkspaceFile(wsDir, "Shop/CheckoutService.cs", checkoutCode);

        // Prepare from a call site inside CheckoutService.cs (line 9: `var first = engine.CalculateTotal(a);`)
        int callSiteCol = checkoutCode.Split('\n')[8].IndexOf("CalculateTotal", StringComparison.Ordinal) + 1;
        var root = LocalWorkspaceHierarchyAnalyzer.PrepareCallHierarchy(
            wsDir,
            checkoutPath,
            checkoutCode,
            lineNumber1Based: 9,
            column1Based: callSiteCol);

        Assert.NotNull(root);
        Assert.Equal("CalculateTotal", root.Name);
        Assert.Equal("method", root.SymbolKind);
        Assert.Equal(Path.GetFullPath(pricingPath), Path.GetFullPath(root.FilePath));
        Assert.Equal(5, root.LineNumber);

        // Incoming calls across CheckoutService (SubmitOrder with 2 call sites + expression-bodied QuickQuote with 1 call site)
        var incoming = LocalWorkspaceHierarchyAnalyzer.GetIncomingCalls(wsDir, root);
        Assert.Equal(2, incoming.Count);

        var submitEdge = Assert.Single(incoming, static e => e.Target.Name == "SubmitOrder");
        Assert.Equal(Path.GetFullPath(checkoutPath), Path.GetFullPath(submitEdge.Target.FilePath));
        Assert.Equal(7, submitEdge.Target.LineNumber);
        Assert.Equal(2, submitEdge.CallSites.Count);
        Assert.Equal(9, submitEdge.CallSites[0].LineNumber);
        Assert.Equal(11, submitEdge.CallSites[1].LineNumber);

        var quickQuoteEdge = Assert.Single(incoming, static e => e.Target.Name == "QuickQuote");
        Assert.Single(quickQuoteEdge.CallSites);
        Assert.Equal(15, quickQuoteEdge.CallSites[0].LineNumber);

        // Outgoing calls from CalculateTotal -> resolves ComputeTax (same file) + ComputeFee (FeeHelper.cs), ignoring comments/strings
        var outgoing = LocalWorkspaceHierarchyAnalyzer.GetOutgoingCalls(wsDir, root);
        Assert.Equal(2, outgoing.Count);
        Assert.Contains(outgoing, e => e.Target.Name == "ComputeTax" && Path.GetFullPath(e.Target.FilePath) == Path.GetFullPath(pricingPath));
        Assert.Contains(outgoing, e => e.Target.Name == "ComputeFee" && Path.GetFullPath(e.Target.FilePath) == Path.GetFullPath(feePath));

        // Open-document override reflects unsaved in-memory caller immediately!
        var unsavedExtraCallerPath = Path.Combine(wsDir, "Shop", "CheckoutService.cs");
        var modifiedCheckout = checkoutCode + "\npublic class ExtraCaller { public decimal Run(PricingEngine e) { return e.CalculateTotal(42m); } }\n";
        Dictionary<string, string> overrides = [with(StringComparer.Ordinal)];
        overrides[unsavedExtraCallerPath] = modifiedCheckout;

        var incomingWithOverride = LocalWorkspaceHierarchyAnalyzer.GetIncomingCalls(wsDir, root, overrides);
        Assert.Equal(3, incomingWithOverride.Count);
        Assert.Contains(incomingWithOverride, static e => e.Target.Name == "Run");
    }

    // -------------------------------------------------------------------------
    // 2. Recursive 2-Level Expansion + Cycle Guard (Ping -> Pong -> Ping)
    // -------------------------------------------------------------------------

    [Fact]
    public Task CSharp_CallHierarchy_RecursiveTwoLevelExpansion_AndCycleGuard_NeverLoopsInfinitely() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave30-cycle-").FullName;

            var code = """
                namespace CycleDemo;

                public sealed class Relay
                {
                    public void Ping(int n)
                    {
                        if (n <= 0) return;
                        Pong(n - 1);
                    }

                    public void Pong(int n)
                    {
                        if (n <= 0) return;
                        Ping(n - 1);
                    }
                }
                """;
            var relayPath = WriteWorkspaceFile(wsDir, "Relay.cs", code);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir);
            host.Mount(new HierarchyViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Open Relay.cs at line 5 (`public void Ping(int n)`).
            int pingCol = code.Split('\n')[4].IndexOf("Ping", StringComparison.Ordinal) + 1;
            await ui.PumpWhileWaitingAsync(
                host,
                shell.OpenFileWithLifecycleAsync(
                    new Uri(relayPath),
                    viewColumn: null,
                    preserveFocus: false,
                    selection: new AwA.Code.Core.TextRange(5, pingCol, 5, pingCol),
                    openAsPreview: false,
                    cancellation: CancellationToken.None));
            await ui.DrainUiAsync(host, shell);

            var query = await ui.PumpWhileWaitingAsync(
                host,
                shell.ShowCallHierarchyAtActiveEditorAsync(HierarchyDirection.Outgoing));
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(query);
            Assert.Equal("Ping", query.Root.Name);
            var pongEdge = Assert.Single(query.Edges);
            Assert.Equal("Pong", pongEdge.Target.Name);

            // Expand level 1 (Pong) -> discovers Ping again as level 2 child!
            var rootKey = Workbench.BuildHierarchyRootNodeKey(query.Root);
            var pongKey = Workbench.BuildHierarchyChildNodeKey(rootKey, pongEdge.Target);
            var level2 = await ui.PumpWhileWaitingAsync(
                host,
                shell.ToggleOrExpandHierarchyNodeAsync(pongKey, pongEdge.Target));
            await ui.DrainUiAsync(host, shell);

            var cyclePingEdge = Assert.Single(level2);
            Assert.Equal("Ping", cyclePingEdge.Target.Name);

            // Level 2 node key is Ping -> Pong -> Ping, which is detected as a cycle!
            var cyclePingKey = Workbench.BuildHierarchyChildNodeKey(pongKey, cyclePingEdge.Target);
            Assert.True(Workbench.IsHierarchyCyclePath(cyclePingKey));

            // Attempting to expand the cyclic Ping node must stop immediately and NOT expand further.
            var cycleExpand = await ui.PumpWhileWaitingAsync(
                host,
                shell.ToggleOrExpandHierarchyNodeAsync(cyclePingKey, cyclePingEdge.Target));
            await ui.DrainUiAsync(host, shell);

            Assert.Empty(cycleExpand);
            Assert.False(shell.IsHierarchyNodeExpandedOnUi(cyclePingKey));

            // HierarchyView marks the cyclic row with data-cycle="true" and renders the cycle badge.
            var rows = host.FindAllBySlot("hierarchy-node-row");
            Assert.Equal(3, rows.Count);
            var cycleRow = Assert.Single(rows, static r => r.GetAttribute("data-cycle") == "true");
            Assert.Equal("Ping", cycleRow.GetAttribute("data-symbol-name"));
            Assert.Contains("循环", CollectText(cycleRow), StringComparison.Ordinal);

            shell.DisposeHierarchyOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // -------------------------------------------------------------------------
    // 3. TypeScript Multi-File Call Hierarchy (Functions, Arrow Functions & Class Methods)
    // -------------------------------------------------------------------------

    [Fact]
    public void TypeScript_CallHierarchy_IncomingAndOutgoingCalls_AcrossFunctionsArrowFunctionsAndMethods()
    {
        var wsDir = CreateTempDirectory("awacode-wave30-ts-call-").FullName;

        var mathTs = """
            export function normalize(value: number): number {
              return Math.max(0, value);
            }

            export const scaleValue = (x: number, factor: number): number => {
              const clean = normalize(x);
              return clean * factor;
            };
            """;

        var serviceTs = """
            import { normalize, scaleValue } from './math';

            export class MetricsService {
              public computeScore(raw: number): number {
                const base = normalize(raw);
                return scaleValue(base, 2);
              }
            }
            """;

        var mathPath = WriteWorkspaceFile(wsDir, "src/math.ts", mathTs);
        var servicePath = WriteWorkspaceFile(wsDir, "src/service.ts", serviceTs);

        // Prepare on `normalize` declaration (line 1 in math.ts).
        var normRoot = LocalWorkspaceHierarchyAnalyzer.PrepareCallHierarchy(
            wsDir,
            mathPath,
            mathTs,
            lineNumber1Based: 1,
            column1Based: 18);

        Assert.NotNull(normRoot);
        Assert.Equal("normalize", normRoot.Name);
        Assert.Equal("function", normRoot.SymbolKind);

        var incomingNorm = LocalWorkspaceHierarchyAnalyzer.GetIncomingCalls(wsDir, normRoot);
        Assert.Equal(2, incomingNorm.Count);
        Assert.Contains(incomingNorm, e => e.Target.Name == "scaleValue" && e.CallSites.Any(s => s.LineNumber == 6));
        Assert.Contains(incomingNorm, e => e.Target.Name == "computeScore" && e.Target.SymbolKind == "method" && e.CallSites.Any(s => s.LineNumber == 5));

        // Outgoing calls from MetricsService.computeScore -> normalize & scaleValue
        var computeRoot = LocalWorkspaceHierarchyAnalyzer.PrepareCallHierarchy(
            wsDir,
            servicePath,
            serviceTs,
            lineNumber1Based: 4,
            column1Based: 11);

        Assert.NotNull(computeRoot);
        Assert.Equal("computeScore", computeRoot.Name);
        Assert.Equal("MetricsService", computeRoot.ContainerName);

        var outgoing = LocalWorkspaceHierarchyAnalyzer.GetOutgoingCalls(wsDir, computeRoot);
        Assert.Equal(2, outgoing.Count);
        Assert.Contains(outgoing, static e => e.Target.Name == "normalize");
        Assert.Contains(outgoing, static e => e.Target.Name == "scaleValue");
    }

    // -------------------------------------------------------------------------
    // 4. C# & TypeScript Type Hierarchy (Supertypes + External IDisposable + Subtypes)
    // -------------------------------------------------------------------------

    [Fact]
    public void CSharpAndTypeScript_TypeHierarchy_SupertypesIncludingExternalIDisposable_AndSubtypesAcrossFiles()
    {
        var wsDir = CreateTempDirectory("awacode-wave30-type-").FullName;

        var csContracts = """
            using System;

            namespace Domain;

            public interface IRepository<T>
            {
                T? FindById(string id);
            }

            public abstract class BaseRepository
            {
                public virtual void Reset() { }
            }
            """;

        var csImpl = """
            using System;

            namespace Domain;

            public sealed class OrderRepository : BaseRepository, IRepository<string>, IDisposable
            {
                public string? FindById(string id) => id;
                public void Dispose() { }
            }

            public sealed class AuditRepository : BaseRepository
            {
            }
            """;

        var tsTypes = """
            export interface ITransport {
              send(data: string): void;
            }

            export abstract class BaseTransport implements ITransport {
              abstract send(data: string): void;
            }
            """;

        var tsDerived = """
            import { BaseTransport, ITransport } from './transport';

            export class HttpTransport extends BaseTransport implements ITransport, DisposableLike {
              send(data: string): void {}
            }
            """;

        var csContractsPath = WriteWorkspaceFile(wsDir, "cs/Contracts.cs", csContracts);
        var csImplPath = WriteWorkspaceFile(wsDir, "cs/Repositories.cs", csImpl);
        var tsTypesPath = WriteWorkspaceFile(wsDir, "ts/transport.ts", tsTypes);
        var tsDerivedPath = WriteWorkspaceFile(wsDir, "ts/httpTransport.ts", tsDerived);

        // --- C# Supertypes on OrderRepository ---
        var orderRepo = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(
            wsDir,
            csImplPath,
            csImpl,
            lineNumber1Based: 5,
            column1Based: 22);

        Assert.NotNull(orderRepo);
        Assert.Equal("OrderRepository", orderRepo.Name);
        Assert.Equal("class", orderRepo.SymbolKind);

        var csSupertypes = LocalWorkspaceHierarchyAnalyzer.GetSupertypes(wsDir, orderRepo);
        Assert.Equal(3, csSupertypes.Count);
        Assert.Contains(csSupertypes, e => e.Target.Name == "BaseRepository" && Path.GetFullPath(e.Target.FilePath) == Path.GetFullPath(csContractsPath));
        Assert.Contains(csSupertypes, e => e.Target.Name == "IRepository" && e.Target.SymbolKind == "interface");
        var disposableEdge = Assert.Single(csSupertypes, static e => e.Target.Name == "IDisposable");
        Assert.Equal("External base/interface", disposableEdge.RelationLabel);
        Assert.Equal(string.Empty, disposableEdge.Target.FilePath);

        // --- C# Subtypes on IRepository<T> & BaseRepository ---
        var repoInterface = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(
            wsDir,
            csContractsPath,
            csContracts,
            lineNumber1Based: 5,
            column1Based: 19);

        Assert.NotNull(repoInterface);
        Assert.Equal("IRepository", repoInterface.Name);
        Assert.Equal("interface", repoInterface.SymbolKind);

        var repoSubtypes = LocalWorkspaceHierarchyAnalyzer.GetSubtypes(wsDir, repoInterface);
        var implEdge = Assert.Single(repoSubtypes);
        Assert.Equal("OrderRepository", implEdge.Target.Name);
        Assert.Equal("Extends/Implements", implEdge.RelationLabel);
        Assert.Equal(5, implEdge.CallSites[0].LineNumber);

        var baseRepo = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(
            wsDir,
            csContractsPath,
            csContracts,
            lineNumber1Based: 10,
            column1Based: 24);
        Assert.NotNull(baseRepo);
        var baseSubtypes = LocalWorkspaceHierarchyAnalyzer.GetSubtypes(wsDir, baseRepo);
        Assert.Equal(2, baseSubtypes.Count);
        Assert.Contains(baseSubtypes, static e => e.Target.Name == "OrderRepository" && e.RelationLabel == "Extends/Implements");
        Assert.Contains(baseSubtypes, static e => e.Target.Name == "AuditRepository" && e.RelationLabel == "Extends/Implements");

        // --- TypeScript Supertypes & Subtypes ---
        var httpTransport = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(
            wsDir,
            tsDerivedPath,
            tsDerived,
            lineNumber1Based: 3,
            column1Based: 15);
        Assert.NotNull(httpTransport);
        Assert.Equal("HttpTransport", httpTransport.Name);

        var tsSupertypes = LocalWorkspaceHierarchyAnalyzer.GetSupertypes(wsDir, httpTransport);
        Assert.Equal(3, tsSupertypes.Count);
        Assert.Contains(tsSupertypes, static e => e.Target.Name == "BaseTransport");
        Assert.Contains(tsSupertypes, static e => e.Target.Name == "ITransport");
        Assert.Contains(tsSupertypes, static e => e.Target.Name == "DisposableLike" && e.RelationLabel == "External base/interface");

        var iTransport = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(
            wsDir,
            tsTypesPath,
            tsTypes,
            lineNumber1Based: 1,
            column1Based: 19);
        Assert.NotNull(iTransport);
        var tsSubtypes = LocalWorkspaceHierarchyAnalyzer.GetSubtypes(wsDir, iTransport);
        Assert.Equal(2, tsSubtypes.Count);
        Assert.Contains(tsSubtypes, static e => e.Target.Name == "BaseTransport" && e.RelationLabel == "Extends/Implements");
        Assert.Contains(tsSubtypes, static e => e.Target.Name == "HttpTransport" && e.RelationLabel == "Extends/Implements");
    }

    // -------------------------------------------------------------------------
    // 5. Python, Go & Rust Call + Type Hierarchy Smoke Verification
    // -------------------------------------------------------------------------

    [Fact]
    public void PythonGoRust_CallAndTypeHierarchy_ResolvesDeclarationsAndTraitImplementations()
    {
        var wsDir = CreateTempDirectory("awacode-wave30-polyglot-").FullName;

        var pyCode = """
            class BaseWorker:
                def run(self):
                    return helper_step()

            class FastWorker(BaseWorker):
                def execute(self):
                    return self.run()

            def helper_step():
                return 42
            """;

        var rsCode = """
            pub trait Renderer {
                fn draw(&self);
            }

            pub struct SvgRenderer;

            impl Renderer for SvgRenderer {
                fn draw(&self) {
                    emit_frame();
                }
            }

            fn emit_frame() {}
            """;

        var goCode = """
            package demo

            type Logger struct{}

            func (l *Logger) Info(msg string) {
                formatLine(msg)
            }

            func formatLine(s string) string {
                return s
            }
            """;

        var pyPath = WriteWorkspaceFile(wsDir, "worker.py", pyCode);
        var rsPath = WriteWorkspaceFile(wsDir, "render.rs", rsCode);
        var goPath = WriteWorkspaceFile(wsDir, "log.go", goCode);

        // Python type hierarchy + call hierarchy
        var pyBase = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(wsDir, pyPath, pyCode, 1, 8);
        Assert.NotNull(pyBase);
        Assert.Equal("BaseWorker", pyBase.Name);
        var pySub = Assert.Single(LocalWorkspaceHierarchyAnalyzer.GetSubtypes(wsDir, pyBase));
        Assert.Equal("FastWorker", pySub.Target.Name);

        var pyHelper = LocalWorkspaceHierarchyAnalyzer.PrepareCallHierarchy(wsDir, pyPath, pyCode, 9, 6);
        Assert.NotNull(pyHelper);
        var pyCaller = Assert.Single(LocalWorkspaceHierarchyAnalyzer.GetIncomingCalls(wsDir, pyHelper));
        Assert.Equal("run", pyCaller.Target.Name);

        // Rust trait subtypes + supertypes + outgoing call
        var rsTrait = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(wsDir, rsPath, rsCode, 1, 12);
        Assert.NotNull(rsTrait);
        Assert.Equal("Renderer", rsTrait.Name);
        var rsSub = Assert.Single(LocalWorkspaceHierarchyAnalyzer.GetSubtypes(wsDir, rsTrait));
        Assert.Equal("SvgRenderer", rsSub.Target.Name);

        var rsStruct = LocalWorkspaceHierarchyAnalyzer.PrepareTypeHierarchy(wsDir, rsPath, rsCode, 5, 13);
        Assert.NotNull(rsStruct);
        var rsSuper = Assert.Single(LocalWorkspaceHierarchyAnalyzer.GetSupertypes(wsDir, rsStruct));
        Assert.Equal("Renderer", rsSuper.Target.Name);

        var rsDraw = LocalWorkspaceHierarchyAnalyzer.PrepareCallHierarchy(wsDir, rsPath, rsCode, 8, 9);
        Assert.NotNull(rsDraw);
        var rsOut = Assert.Single(LocalWorkspaceHierarchyAnalyzer.GetOutgoingCalls(wsDir, rsDraw));
        Assert.Equal("emit_frame", rsOut.Target.Name);

        // Go method outgoing call
        var goInfo = LocalWorkspaceHierarchyAnalyzer.PrepareCallHierarchy(wsDir, goPath, goCode, 5, 20);
        Assert.NotNull(goInfo);
        Assert.Equal("Info", goInfo.Name);
        Assert.Equal("Logger", goInfo.ContainerName);
        var goOut = Assert.Single(LocalWorkspaceHierarchyAnalyzer.GetOutgoingCalls(wsDir, goInfo));
        Assert.Equal("formatLine", goOut.Target.Name);
    }

    // -------------------------------------------------------------------------
    // 6. LspHierarchyJsonCodec (Zero-Reflection Parse & Request Builder)
    // -------------------------------------------------------------------------

    [Fact]
    public void LspHierarchyJsonCodec_ParsesCallAndTypeHierarchyPayloads_AndBuildsZeroReflectionRequests()
    {
        // Request builders
        var prepareReq = LspHierarchyJsonCodec.BuildPrepareRequestJson("file:///repo/App.cs", line0Based: 14, character0Based: 8);
        using (var doc = JsonDocument.Parse(prepareReq))
        {
            Assert.Equal("file:///repo/App.cs", doc.RootElement.GetProperty("textDocument").GetProperty("uri").GetString());
            Assert.Equal(14, doc.RootElement.GetProperty("position").GetProperty("line").GetInt32());
            Assert.Equal(8, doc.RootElement.GetProperty("position").GetProperty("character").GetInt32());
        }

        // prepareCallHierarchy response (Unix + Windows URI)
        const string prepareCallJson = """
            [
              {
                "name": "ProcessOrder",
                "kind": 6,
                "detail": "Shop.OrderService",
                "uri": "file:///workspace/OrderService.cs",
                "range": { "start": { "line": 9, "character": 4 }, "end": { "line": 20, "character": 5 } },
                "selectionRange": { "start": { "line": 9, "character": 16 }, "end": { "line": 9, "character": 28 } }
              },
              {
                "name": "BuildReport",
                "kind": 12,
                "uri": "file:///C:/repo/Reports.cs",
                "selectionRange": { "start": { "line": 3, "character": 0 }, "end": { "line": 3, "character": 11 } }
              }
            ]
            """;

        IReadOnlyList<HierarchyItem> callItems;
        using (var doc = JsonDocument.Parse(prepareCallJson))
        {
            callItems = LspHierarchyJsonCodec.ParseCallHierarchyItems(doc.RootElement);
        }

        Assert.Equal(2, callItems.Count);
        Assert.Equal("ProcessOrder", callItems[0].Name);
        Assert.Equal("method", callItems[0].SymbolKind);
        Assert.Equal("Shop.OrderService", callItems[0].Detail);
        Assert.Equal("/workspace/OrderService.cs", callItems[0].FilePath.Replace('\\', '/'));
        Assert.Equal(10, callItems[0].LineNumber);
        Assert.Equal(17, callItems[0].Column);
        Assert.Equal(29, callItems[0].SelectionEndColumn);
        Assert.NotNull(callItems[0].RawLspItemJson);

        Assert.Equal("BuildReport", callItems[1].Name);
        Assert.Equal("function", callItems[1].SymbolKind);
        Assert.Contains("C:", callItems[1].FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/C:", callItems[1].FilePath, StringComparison.OrdinalIgnoreCase);

        // BuildItemRequestJson wraps raw LSP item JSON cleanly
        var itemReq = LspHierarchyJsonCodec.BuildItemRequestJson(callItems[0].RawLspItemJson!);
        using (var doc = JsonDocument.Parse(itemReq))
        {
            Assert.Equal("ProcessOrder", doc.RootElement.GetProperty("item").GetProperty("name").GetString());
        }

        // incomingCalls response
        const string incomingJson = """
            [
              {
                "from": {
                  "name": "HandleHttpPost",
                  "kind": 6,
                  "uri": "file:///workspace/Controller.cs",
                  "selectionRange": { "start": { "line": 19, "character": 12 }, "end": { "line": 19, "character": 26 } }
                },
                "fromRanges": [
                  { "start": { "line": 22, "character": 8 }, "end": { "line": 22, "character": 20 } },
                  { "start": { "line": 25, "character": 12 }, "end": { "line": 25, "character": 24 } }
                ]
              }
            ]
            """;

        using (var doc = JsonDocument.Parse(incomingJson))
        {
            var incoming = LspHierarchyJsonCodec.ParseIncomingCalls(doc.RootElement);
            var edge = Assert.Single(incoming);
            Assert.Equal("HandleHttpPost", edge.Target.Name);
            Assert.Equal("method", edge.Target.SymbolKind);
            Assert.Equal(20, edge.Target.LineNumber);
            Assert.Equal(2, edge.CallSites.Count);
            Assert.Equal(new HierarchyLocation(23, 9), edge.CallSites[0]);
            Assert.Equal(new HierarchyLocation(26, 13), edge.CallSites[1]);
        }

        // outgoingCalls response
        const string outgoingJson = """
            [
              {
                "to": {
                  "name": "SaveOrder",
                  "kind": 6,
                  "uri": "file:///workspace/Repo.cs",
                  "selectionRange": { "start": { "line": 5, "character": 16 }, "end": { "line": 5, "character": 25 } }
                },
                "fromRanges": [
                  { "start": { "line": 14, "character": 10 }, "end": { "line": 14, "character": 19 } }
                ]
              }
            ]
            """;

        using (var doc = JsonDocument.Parse(outgoingJson))
        {
            var outgoing = LspHierarchyJsonCodec.ParseOutgoingCalls(doc.RootElement);
            var edge = Assert.Single(outgoing);
            Assert.Equal("SaveOrder", edge.Target.Name);
            Assert.Equal(6, edge.Target.LineNumber);
            Assert.Equal(new HierarchyLocation(15, 11), Assert.Single(edge.CallSites));
        }

        // prepareTypeHierarchy / supertypes / subtypes
        const string typeItemsJson = """
            [
              {
                "name": "IRepository",
                "kind": 11,
                "detail": "Domain",
                "uri": "file:///workspace/Contracts.cs",
                "selectionRange": { "start": { "line": 4, "character": 17 }, "end": { "line": 4, "character": 28 } }
              },
              {
                "name": "OrderRecord",
                "kind": 23,
                "uri": "file:///workspace/Models.cs",
                "selectionRange": { "start": { "line": 2, "character": 14 }, "end": { "line": 2, "character": 25 } }
              },
              {
                "name": "OrderStatus",
                "kind": 10,
                "uri": "file:///workspace/Models.cs",
                "selectionRange": { "start": { "line": 8, "character": 12 }, "end": { "line": 8, "character": 23 } }
              }
            ]
            """;

        using (var doc = JsonDocument.Parse(typeItemsJson))
        {
            var typeItems = LspHierarchyJsonCodec.ParseTypeHierarchyItems(doc.RootElement);
            Assert.Equal(3, typeItems.Count);
            Assert.Equal("interface", typeItems[0].SymbolKind);
            Assert.Equal("struct", typeItems[1].SymbolKind);
            Assert.Equal("enum", typeItems[2].SymbolKind);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Headless ArcTestHost HierarchyView End-to-End UI & Navigation Test
    // -------------------------------------------------------------------------

    [Fact]
    public Task HierarchyView_HeadlessArcTestHost_CallAndTypeHierarchy_ToggleDirections_ExpandAndNavigateToExactLine() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave30-ui-").FullName;

            var coreCode = """
                using System;

                namespace App;

                public interface IProcessor
                {
                    int Execute(int input);
                }

                public sealed class TaxProcessor : IProcessor, IDisposable
                {
                    public int Execute(int input)
                    {
                        return RoundTax(input);
                    }

                    private int RoundTax(int raw) => raw + 1;

                    public void Dispose() { }
                }
                """;

            var callerCode = """
                namespace App;

                public sealed class BillingRunner
                {
                    private readonly TaxProcessor processor = new();

                    public int RunInvoice(int amount)
                    {
                        var first = processor.Execute(amount);
                        var second = processor.Execute(amount * 2);
                        return first + second;
                    }
                }
                """;

            var corePath = WriteWorkspaceFile(wsDir, "App/TaxProcessor.cs", coreCode);
            var callerPath = WriteWorkspaceFile(wsDir, "App/BillingRunner.cs", callerCode);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir);
            host.Mount(new HierarchyViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            // Initially renders empty state with exact instructional text.
            var emptyState = Assert.Single(host.FindAllBySlot("hierarchy-empty-state"));
            Assert.Contains(
                "在编辑器中将光标放在函数或类型上，按 Shift+Alt+H 查看调用层次结构，或执行“显示类型层次结构”。",
                CollectText(emptyState),
                StringComparison.Ordinal);

            // Open TaxProcessor.cs and place caret on `Execute` (line 12).
            int execCol = coreCode.Split('\n')[11].IndexOf("Execute", StringComparison.Ordinal) + 1;
            await ui.PumpWhileWaitingAsync(
                host,
                shell.OpenFileWithLifecycleAsync(
                    new Uri(corePath),
                    viewColumn: null,
                    preserveFocus: false,
                    selection: new AwA.Code.Core.TextRange(12, execCol, 12, execCol),
                    openAsPreview: false,
                    cancellation: CancellationToken.None));
            await ui.DrainUiAsync(host, shell);

            // 1. Trigger Call Hierarchy (Incoming) from active editor.
            var callResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.ShowCallHierarchyAtActiveEditorAsync(HierarchyDirection.Incoming));
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(callResult);
            Assert.True(shell.IsHierarchyOpen);
            var viewEl = Assert.Single(host.FindAllBySlot("hierarchy-view"));
            Assert.Equal("call", viewEl.GetAttribute("data-hierarchy-kind"));
            Assert.Equal("incoming", viewEl.GetAttribute("data-hierarchy-direction"));

            var callRows = host.FindAllBySlot("hierarchy-node-row");
            Assert.Equal(2, callRows.Count);
            Assert.Equal("Execute", callRows[0].GetAttribute("data-symbol-name"));
            Assert.Equal("RunInvoice", callRows[1].GetAttribute("data-symbol-name"));
            Assert.Contains("2 处调用", CollectText(callRows[1]), StringComparison.Ordinal);

            // 2. Click secondary direction button (`传出调用`) -> switches to Outgoing Calls and renders `RoundTax`!
            var outgoingBtn = Assert.Single(host.FindAllBySlot("hierarchy-dir-secondary"));
            host.Click(outgoingBtn);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveHierarchyDirection == HierarchyDirection.Outgoing
                && !shell.IsHierarchyLoading
                && host.FindAllBySlot("hierarchy-node-row").Any(static r => r.GetAttribute("data-symbol-name") == "RoundTax"));

            Assert.Equal("outgoing", Assert.Single(host.FindAllBySlot("hierarchy-view")).GetAttribute("data-hierarchy-direction"));
            var outRows = host.FindAllBySlot("hierarchy-node-row");
            Assert.Contains(outRows, static r => r.GetAttribute("data-symbol-name") == "RoundTax");

            // 3. Switch back to Incoming Calls via primary direction button (`传入调用`), click `RunInvoice` row -> navigates editor to BillingRunner.cs:9!
            var incomingBtn = Assert.Single(host.FindAllBySlot("hierarchy-dir-primary"));
            host.Click(incomingBtn);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveHierarchyDirection == HierarchyDirection.Incoming
                && !shell.IsHierarchyLoading
                && host.FindAllBySlot("hierarchy-node-row").Any(static r => r.GetAttribute("data-symbol-name") == "RunInvoice"));

            var runInvoiceRow = host.FindAllBySlot("hierarchy-node-row")
                .Single(static r => r.GetAttribute("data-symbol-name") == "RunInvoice");
            host.Click(runInvoiceRow);

            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null
                && shell.ActiveDocument.Path.EndsWith("BillingRunner.cs", StringComparison.OrdinalIgnoreCase)
                && shell.ActiveTabState.Peek()?.CursorLine.Peek() == 9);

            // 4. Open TaxProcessor.cs on `IProcessor` (line 5) and trigger Type Hierarchy (Subtypes).
            int ifaceCol = coreCode.Split('\n')[4].IndexOf("IProcessor", StringComparison.Ordinal) + 1;
            await ui.PumpWhileWaitingAsync(
                host,
                shell.OpenFileWithLifecycleAsync(
                    new Uri(corePath),
                    viewColumn: null,
                    preserveFocus: false,
                    selection: new AwA.Code.Core.TextRange(5, ifaceCol, 5, ifaceCol),
                    openAsPreview: false,
                    cancellation: CancellationToken.None));
            await ui.DrainUiAsync(host, shell);

            var typeResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.ShowTypeHierarchyAtActiveEditorAsync(HierarchyDirection.Subtypes));
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(typeResult);
            var typeViewEl = Assert.Single(host.FindAllBySlot("hierarchy-view"));
            Assert.Equal("type", typeViewEl.GetAttribute("data-hierarchy-kind"));
            Assert.Equal("subtypes", typeViewEl.GetAttribute("data-hierarchy-direction"));

            var subtypeRows = host.FindAllBySlot("hierarchy-node-row");
            Assert.Equal(2, subtypeRows.Count);
            Assert.Equal("IProcessor", subtypeRows[0].GetAttribute("data-symbol-name"));
            Assert.Equal("TaxProcessor", subtypeRows[1].GetAttribute("data-symbol-name"));
            Assert.Contains("继承/实现", CollectText(subtypeRows[1]), StringComparison.Ordinal);

            // 5. Clicking the `TaxProcessor` subtype row navigates directly to TaxProcessor.cs line 10!
            host.Click(subtypeRows[1]);
            await ui.WaitUntilAsync(host, () =>
                shell.ActiveDocument is not null
                && shell.ActiveDocument.Path.EndsWith("TaxProcessor.cs", StringComparison.OrdinalIgnoreCase)
                && shell.ActiveTabState.Peek()?.CursorLine.Peek() == 10);

            // 6. Trigger Type Hierarchy on TaxProcessor (Supertypes) -> shows IProcessor + external IDisposable!
            var superResult = await ui.PumpWhileWaitingAsync(
                host,
                shell.ShowTypeHierarchyAtActiveEditorAsync(HierarchyDirection.Supertypes));
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(superResult);
            Assert.Equal("supertypes", Assert.Single(host.FindAllBySlot("hierarchy-view")).GetAttribute("data-hierarchy-direction"));
            var superRows = host.FindAllBySlot("hierarchy-node-row");
            Assert.Contains(superRows, static r => r.GetAttribute("data-symbol-name") == "IProcessor");
            var extDisposableRow = Assert.Single(superRows, static r => r.GetAttribute("data-symbol-name") == "IDisposable");
            Assert.Contains("外部基类", CollectText(extDisposableRow), StringComparison.Ordinal);

            // Verify navigating to external IDisposable returns false gracefully without throwing.
            Assert.False(await ui.PumpWhileWaitingAsync(
                host,
                shell.NavigateToHierarchyItemAsync(superResult.Edges.Single(static e => e.Target.Name == "IDisposable").Target)));

            // 7. Close button closes Hierarchy state cleanly.
            var closeBtn = Assert.Single(host.FindAllBySlot("hierarchy-close-btn"));
            host.Click(closeBtn);
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.IsHierarchyOpen);

            shell.DisposeHierarchyOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // -------------------------------------------------------------------------
    // 8. Theme Switching Across Dark / Light / High Contrast Themes
    // -------------------------------------------------------------------------

    [Fact]
    public Task HierarchyView_HeadlessArcTestHost_AdaptsCleanlyAcrossAllBuiltInThemeCategories() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave30-themes-").FullName;
            WriteWorkspaceFile(wsDir, "Sample.cs", "public class Sample { public void Run() {} }");

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(wsDir);
            host.Mount(new HierarchyViewHostHarness(shell));
            await ui.DrainUiAsync(host, shell);

            string[] themeIds = ["Default Dark Modern", "Tokyo Night", "Default Light Modern", "Default High Contrast"];
            foreach (var themeId in themeIds)
            {
                shell.SetTransientPreviewColorThemeOnUi(themeId);
                await ui.DrainUiAsync(host, shell);

                var viewEl = Assert.Single(host.FindAllBySlot("hierarchy-view"));
                Assert.Equal(themeId, viewEl.GetAttribute("data-theme-id"));
            }

            shell.ClearTransientPreviewColorThemeOnUi();
            shell.DisposeHierarchyOnTeardown();
            await ui.PumpWhileWaitingAsync(host, shell.WaitForTeardownAsync());
        });

    // =========================================================================
    // Test Infrastructure & Helpers
    // =========================================================================

    private sealed partial class HierarchyViewHostHarness(Workbench shell) : Component
    {
        protected override Node Build()
        {
            bool mountedInWorkbench = shell.SecondarySideBarVisibleState.Value &&
                                      shell.SecondarySideBarViewState.Value == SecondarySideBarView.Hierarchy;
            var children = new NodeList(2);
            if (!mountedInWorkbench)
            {
                children.Add(new Div
                {
                    Key = "external-hierarchy-pane",
                    Style = "width:340px;height:100%;flex-shrink:0;display:flex;flex-direction:column;overflow:hidden;",
                    Children = [shell.BuildHierarchyViewOnUi()],
                });
            }
            children.Add(new Div
            {
                Key = "workbench-shell-pane",
                Style = "flex:1;min-width:0;height:100%;display:flex;flex-direction:column;overflow:hidden;",
                Children = [shell],
            });
            return new Div
            {
                Style = "width:100%;height:100%;display:flex;flex-direction:row;overflow:hidden;",
                Children = children,
            };
        }
    }

    private DirectoryInfo CreateTempDirectory(string prefix)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")));
        tempDirectories.Add(dir);
        return dir;
    }

    private static string WriteWorkspaceFile(string root, string relativePath, string content)
    {
        var fullPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllText(fullPath, content, Utf8NoBom);
        return fullPath;
    }

    private Workbench CreateTestWorkbench(string initialPath)
    {
        var profileDir = CreateTempDirectory("awacode-wave30-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            DisplayLocaleOverride = "zh-CN",
            InitialPath = initialPath,
            InitialSidebarView = "files",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            IsWorkspaceTrusted = true,
            ProfileDirectory = profileDir,
        });
    }

    private static string CollectText(Element element)
    {
        var sb = new StringBuilder();
        Collect(element, sb);
        return sb.ToString();

        static void Collect(Element node, StringBuilder target)
        {
            if (node is TextElement text && !string.IsNullOrEmpty(text.Content))
                target.Append(text.Content);
            foreach (var child in node.Children)
                Collect(child, target);
        }
    }

    private static Task RunOnSingleUiThreadAsync(Func<SingleUiThreadPump, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ArcControls.Register();
            ArcTheme.Register();
            _ = ArcThemeManager.MotionLevel;

            var pump = new SingleUiThreadPump();
            var prevCtx = SynchronizationContext.Current;
            var prevDispatcher = Reactive.CurrentThreadDispatcher;
            SynchronizationContext.SetSynchronizationContext(pump);
            Reactive.CurrentThreadDispatcher = pump;

            try
            {
                var task = body(pump);
                while (!task.IsCompleted)
                {
                    pump.DrainPending();
                    if (!task.IsCompleted)
                        Thread.Sleep(5);
                }

                pump.DrainPending();
                task.GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                Reactive.CurrentThreadDispatcher = prevDispatcher;
            }
        })
        {
            IsBackground = true,
            Name = "Wave30HierarchyTests-UI",
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class SingleUiThreadPump : SynchronizationContext, IDispatcher
    {
        private readonly ConcurrentQueue<Action> queue = new();
        private readonly int threadId = Environment.CurrentManagedThreadId;

        public bool CheckAccess() => Environment.CurrentManagedThreadId == threadId;

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            queue.Enqueue(action);
        }

        public override void Post(SendOrPostCallback d, object? state) =>
            queue.Enqueue(() => d(state));

        public void DrainPending()
        {
            int guard = 0;
            while (queue.TryDequeue(out var work) && guard++ < 4096)
                work();
        }

        public Task DrainUiAsync(ArcTestHost host, Workbench shell, int frames = 4)
        {
            for (int i = 0; i < frames; i++)
            {
                DrainPending();
                host.Frame();
                DrainPending();
            }
            _ = shell;
            return Task.CompletedTask;
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (!task.IsCompleted)
            {
                DrainPending();
                host.Frame();
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for async Workbench hierarchy task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            return await task;
        }

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (!task.IsCompleted)
            {
                DrainPending();
                host.Frame();
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Timed out waiting for async Workbench hierarchy task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            await task;
        }

        public async Task WaitUntilAsync(
            ArcTestHost host,
            Func<bool> condition,
            TimeSpan? timeout = null,
            Func<string>? diagnostics = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (true)
            {
                DrainPending();
                host.Frame();
                DrainPending();
                if (condition())
                    return;
                if (DateTime.UtcNow > deadline)
                {
                    var msg = diagnostics is not null ? diagnostics() : "Condition was not met before timeout.";
                    throw new TimeoutException($"WaitUntilAsync timed out: {msg}");
                }
                await Task.Delay(10);
            }
        }
    }

    public void Dispose()
    {
        for (int i = 0; i < tempDirectories.Count; i++)
        {
            try
            {
                if (tempDirectories[i].Exists)
                    tempDirectories[i].Delete(recursive: true);
            }
            catch
            {
            }
        }
    }
}
