using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class WorkbenchCodeActionAndRenameTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-lsp-ca-ren-");

    [Fact]
    public Task CodeAction_DirectEdit_SkipsRedundantTsCommand_LazyResolve_CommandApplyEditUnopened_AndSingleUndo() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, fileA) = CreateWorkspaceFixture("ca-flows", "app.ts", "import { base } from './math';\nconst x = formatInvoice();\n");
            var fileB = Path.Combine(wsDir, "helper.ts");
            const string originalB = "export function oldHelper() { return 1; }\n";
            await File.WriteAllTextAsync(fileB, originalB, new UTF8Encoding(false));
            WriteUserLspConfig(profileDir, "ca-lsp", ["typescript"], wsDir);

            var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileA));
            var uriB = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileB));

            var transport = new FeatureLspTestTransport();
            transport.ConfigureServer = server =>
            {
                server.OnCodeAction = _ => new JsonArray
                {
                    // 0: Direct edit + redundant _typescript.applyCodeActionCommand (matches real typescript-language-server!)
                    new JsonObject
                    {
                        ["title"] = "Update import from \"./math\"",
                        ["kind"] = "quickfix",
                        ["isPreferred"] = true,
                        ["edit"] = new JsonObject
                        {
                            ["documentChanges"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["textDocument"] = new JsonObject { ["uri"] = uriA.AbsoluteUri, ["version"] = 1 },
                                    ["edits"] = new JsonArray
                                    {
                                        new JsonObject
                                        {
                                            ["range"] = LspRange(0, 13, 0, 13),
                                            ["newText"] = ", formatInvoice",
                                        },
                                    },
                                },
                            },
                        },
                        ["command"] = new JsonObject
                        {
                            ["title"] = "Apply TS command",
                            ["command"] = "_typescript.applyCodeActionCommand",
                            ["arguments"] = new JsonArray { "noop" },
                        },
                    },
                    // 1: Lazy codeAction/resolve (no edit/command yet, has data)
                    new JsonObject
                    {
                        ["title"] = "Lazy add header comment",
                        ["kind"] = "refactor.rewrite",
                        ["data"] = new JsonObject { ["fixId"] = "lazy-header" },
                    },
                    // 2: Command-only (like pyright.organizeimports) -> triggers reverse workspace/applyEdit across open A + unopened B!
                    new JsonObject
                    {
                        ["title"] = "Organize imports across workspace",
                        ["kind"] = "source.organizeImports",
                        ["command"] = new JsonObject
                        {
                            ["title"] = "Organize imports",
                            ["command"] = "pyright.organizeimports",
                            ["arguments"] = new JsonArray { uriA.AbsoluteUri },
                        },
                    },
                };

                server.OnResolveCodeAction = rawAction =>
                {
                    var resolved = JsonNode.Parse(rawAction.GetRawText())!.AsObject();
                    resolved["edit"] = new JsonObject
                    {
                        ["changes"] = new JsonObject
                        {
                            [uriA.AbsoluteUri] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["range"] = LspRange(0, 0, 0, 0),
                                    ["newText"] = "// resolved\n",
                                },
                            },
                        },
                    };
                    return resolved;
                };

                server.OnExecuteCommandAsync = async (cmdName, _, s, ct) =>
                {
                    if (cmdName == "pyright.organizeimports")
                    {
                        var applyResp = await s.SendApplyEditAsync(new JsonObject
                        {
                            ["changes"] = new JsonObject
                            {
                                [uriA.AbsoluteUri] = new JsonArray
                                {
                                    new JsonObject { ["range"] = LspRange(0, 0, 0, 0), ["newText"] = "// organized\n" },
                                },
                                [uriB.AbsoluteUri] = new JsonArray
                                {
                                    new JsonObject { ["range"] = LspRange(0, 16, 0, 25), ["newText"] = "newHelper" },
                                },
                            },
                        }, ct).ConfigureAwait(false);
                        Assert.True(applyResp.GetProperty("applied").GetBoolean());
                    }
                    return null;
                };
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var sessionA = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriA, CancellationToken.None));
            shell.ShowSessionInGroupCore(sessionA, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(uriA) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            var server = transport.LatestServer!;
            var actions = await ui.PumpWhileWaitingAsync(host, shell.RequestLspCodeActionsAsync(uriA, 2, 11, 2, 24));
            Assert.Equal(3, actions.Count);
            Assert.True(actions[0].IsPreferred);
            Assert.True(actions[1].NeedsResolve);
            Assert.Null(actions[2].Edit);
            Assert.Equal("pyright.organizeimports", actions[2].Command!.Id);

            // 1) Direct edit + redundant _typescript.applyCodeActionCommand skipped + single-step Undo!
            var directRes = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspCodeActionAsync(uriA, actions[0]));
            Assert.True(directRes.Applied, directRes.FailureReason);
            Assert.False(directRes.CommandExecuted);
            Assert.DoesNotContain("_typescript.applyCodeActionCommand", server.ExecutedCommands);
            Assert.Equal("import { base, formatInvoice } from './math';\nconst x = formatInvoice();\n", sessionA.Buffer.GetText());
            Assert.True(sessionA.Buffer.Undo());
            Assert.Equal("import { base } from './math';\nconst x = formatInvoice();\n", sessionA.Buffer.GetText());
            await ui.DrainUiAsync(host, shell);

            // 2) Lazy codeAction/resolve -> applies edit + single-step Undo!
            var freshActions = await ui.PumpWhileWaitingAsync(host, shell.RequestLspCodeActionsAsync(uriA, 1, 1, 1, 1));
            var lazyRes = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspCodeActionAsync(uriA, freshActions[1]));
            Assert.True(lazyRes.Applied, lazyRes.FailureReason);
            Assert.Equal(1, server.ResolveCodeActionCount);
            Assert.StartsWith("// resolved\n", sessionA.Buffer.GetText(), StringComparison.Ordinal);
            Assert.True(sessionA.Buffer.Undo());
            Assert.Equal("import { base } from './math';\nconst x = formatInvoice();\n", sessionA.Buffer.GetText());
            await ui.DrainUiAsync(host, shell);

            // 3) Command-only (workspace/executeCommand -> reverse workspace/applyEdit across open A + unopened B!)
            Assert.Null(shell.FindOpenSessionByUriCore(uriB));
            var cmdActions = await ui.PumpWhileWaitingAsync(host, shell.RequestLspCodeActionsAsync(uriA, 1, 1, 1, 1));
            var cmdRes = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspCodeActionAsync(uriA, cmdActions[2]));
            await ui.DrainUiAsync(host, shell);

            Assert.True(cmdRes.Applied, cmdRes.FailureReason);
            Assert.True(cmdRes.CommandExecuted);
            Assert.Contains("pyright.organizeimports", server.ExecutedCommands);
            Assert.Equal(2, cmdRes.ModifiedFiles.Count);
            Assert.Single(cmdRes.OpenedUnopenedFiles);
            Assert.Equal("app.ts", shell.ActiveDocument!.Name); // Focus stayed on A!
            Assert.StartsWith("// organized\n", sessionA.Buffer.GetText(), StringComparison.Ordinal);

            // Unopened file B is now a dirty open buffer/tab, and DISK file B was NOT silently overwritten!
            var sessionB = shell.FindOpenSessionByUriCore(uriB);
            Assert.NotNull(sessionB);
            Assert.Equal("export function newHelper() { return 1; }\n", sessionB!.Buffer.GetText());
            Assert.True(sessionB.Document.Dirty);
            Assert.Equal(originalB, await File.ReadAllTextAsync(fileB));

            // Single-step Undo restores both A and B cleanly!
            Assert.True(sessionA.Buffer.Undo());
            Assert.True(sessionB.Buffer.Undo());
            Assert.Equal("import { base } from './math';\nconst x = formatInvoice();\n", sessionA.Buffer.GetText());
            Assert.Equal(originalB, sessionB.Buffer.GetText());
            Assert.False(sessionB.Document.Dirty);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task CodeActionUi_KeyboardNav_EscFocusRestore_AndEnterExecutes() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, fileA) = CreateWorkspaceFixture("ca-ui", "demo.ts", "const val = 1;\n");
            WriteUserLspConfig(profileDir, "ca-ui-lsp", ["typescript"], wsDir);
            var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileA));

            var transport = new FeatureLspTestTransport();
            transport.ConfigureServer = server =>
            {
                server.OnCodeAction = _ => new JsonArray
                {
                    new JsonObject
                    {
                        ["title"] = "First Fix",
                        ["kind"] = "quickfix",
                        ["isPreferred"] = true,
                        ["edit"] = new JsonObject
                        {
                            ["changes"] = new JsonObject
                            {
                                [uriA.AbsoluteUri] = new JsonArray
                                {
                                    new JsonObject { ["range"] = LspRange(0, 6, 0, 9), ["newText"] = "firstVal" },
                                },
                            },
                        },
                    },
                    new JsonObject
                    {
                        ["title"] = "Second Fix",
                        ["kind"] = "refactor",
                        ["edit"] = new JsonObject
                        {
                            ["changes"] = new JsonObject
                            {
                                [uriA.AbsoluteUri] = new JsonArray
                                {
                                    new JsonObject { ["range"] = LspRange(0, 6, 0, 9), ["newText"] = "secondVal" },
                                },
                            },
                        },
                    },
                };
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var sessionA = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriA, CancellationToken.None));
            shell.ShowSessionInGroupCore(sessionA, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(uriA) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            shell.ActiveEditor!.FocusEditor();
            host.Frame();

            // Trigger via real keyboard shortcut (Primary+.)
            host.KeyDown(host.Focused, PhysicalKey.Period, mods: Shortcuts.PrimaryModifier);
            host.Frame();
            await ui.WaitUntilAsync(host, () => shell.IsCodeActionMenuOpen);

            Assert.Equal(2, shell.VisibleCodeActions.Count);
            Assert.Equal(0, shell.SelectedCodeActionIndex);
            var items = host.FindAllBySlot("code-action-item");
            Assert.Equal(2, items.Count);
            Assert.Equal("true", items[0].GetAttribute("data-preferred"));

            // ArrowDown selects item 1; Escape cancels & restores real editor focus!
            host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
            host.Frame();
            Assert.Equal(1, shell.SelectedCodeActionIndex);

            host.KeyDown(host.Focused, PhysicalKey.Escape);
            host.Frame();
            Assert.False(shell.IsCodeActionMenuOpen);
            Assert.Equal("const val = 1;\n", sessionA.Buffer.GetText());

            // Focus was restored to active editor: typing goes into buffer!
            host.TypeText("//");
            host.Frame();
            Assert.StartsWith("//const val = 1;", sessionA.Buffer.GetText(), StringComparison.Ordinal);
            Assert.True(sessionA.Buffer.Undo());
            await ui.DrainUiAsync(host, shell);

            // Re-open, ArrowDown -> Enter executes Second Fix and restores editor focus!
            var opened = await ui.PumpWhileWaitingAsync(host, shell.OpenCodeActionsUiAsync());
            Assert.True(opened);
            await ui.DrainUiAsync(host, shell);
            host.KeyDown(host.Focused, PhysicalKey.ArrowDown);
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.Enter);
            host.Frame();

            await ui.WaitUntilAsync(host, () => !shell.IsCodeActionMenuOpen && sessionA.Buffer.GetText().Contains("secondVal", StringComparison.Ordinal));
            Assert.Equal("const secondVal = 1;\n", sessionA.Buffer.GetText());

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task CrossFileRename_PrepareAcceptReject_UnopenedFileDirtyBuffer_NoDiskWrite_Preview_AndUndo() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, fileMath) = CreateWorkspaceFixture("ren-xfile", "math.ts", "export function computeTaxRate(x: number) { return x; }\n");
            var fileApp = Path.Combine(wsDir, "app.ts");
            const string originalApp = "import { computeTaxRate } from './math';\nconst r = computeTaxRate(10);\n";
            await File.WriteAllTextAsync(fileApp, originalApp, new UTF8Encoding(false));
            WriteUserLspConfig(profileDir, "ren-lsp", ["typescript"], wsDir);

            var uriMath = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileMath));
            var uriApp = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileApp));

            var transport = new FeatureLspTestTransport();
            transport.ConfigureServer = server =>
            {
                server.OnPrepareRename = (line, ch) =>
                {
                    // Reject keyword "export" at column < 6
                    if (line == 0 && ch < 6)
                        return (null, "Cannot rename keyword 'export'.");

                    return (new JsonObject
                    {
                        ["range"] = LspRange(0, 16, 0, 30),
                        ["placeholder"] = "computeTaxRate",
                    }, null);
                };

                server.OnRename = (_, _, newName) => (new JsonObject
                {
                    ["changes"] = new JsonObject
                    {
                        [uriMath.AbsoluteUri] = new JsonArray
                        {
                            new JsonObject { ["range"] = LspRange(0, 16, 0, 30), ["newText"] = newName },
                        },
                        [uriApp.AbsoluteUri] = new JsonArray
                        {
                            new JsonObject { ["range"] = LspRange(0, 9, 0, 23), ["newText"] = newName },
                            new JsonObject { ["range"] = LspRange(1, 10, 1, 24), ["newText"] = newName },
                        },
                    },
                }, null);
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var mathSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriMath, CancellationToken.None));
            shell.ShowSessionInGroupCore(mathSession, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(uriMath) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            var server = transport.LatestServer!;

            // 1) prepareRename REJECTED at keyword (line 1, col 2) -> zero edits, textDocument/rename NEVER called, UI box NOT opened!
            var rejectedRes = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspRenameAsync(uriMath, 1, 2, "badName"));
            Assert.False(rejectedRes.Applied);
            Assert.Contains("Cannot rename keyword", rejectedRes.RejectReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, server.RenameRequestCount);
            Assert.Null(shell.FindOpenSessionByUriCore(uriApp));

            shell.ActiveEditor!.FocusEditor();
            shell.ActiveEditor.SetPosition(new TextPosition(1, 2));
            host.Frame();
            var openedRejected = await ui.PumpWhileWaitingAsync(host, shell.OpenRenameUiAsync());
            Assert.False(openedRejected);
            Assert.False(shell.IsRenameInputOpen);
            Assert.Contains("Cannot rename keyword", shell.LastError ?? "", StringComparison.OrdinalIgnoreCase);

            // 2) PreviewLspWorkspaceEdit summarizes open + unopened targets cleanly without mutating anything!
            var sampleEdit = new LanguageClientWorkspaceEdit(
                DocumentEdits:
                [
                    new LanguageClientDocumentTextEdits(uriMath, null, [new LanguageClientTextEdit(1, 17, 1, 31, "calculateTaxRate")]),
                    new LanguageClientDocumentTextEdits(uriApp, null,
                    [
                        new LanguageClientTextEdit(1, 10, 1, 24, "calculateTaxRate"),
                        new LanguageClientTextEdit(2, 11, 2, 25, "calculateTaxRate"),
                    ]),
                ],
                ResourceOperations: []);
            var preview = shell.PreviewLspWorkspaceEdit(sampleEdit);
            Assert.Equal(2, preview.FileCount);
            Assert.Equal(1, preview.UnopenedFileCount);
            Assert.Equal(3, preview.TotalEditCount);
            Assert.False(preview.HasUnsupportedOperations);

            // 3) Cross-file rename (math.ts open + app.ts UNOPENED) -> both updated, app.ts opened as dirty background tab, disk untouched!
            var renameRes = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspRenameAsync(uriMath, 1, 19, "calculateTaxRate"));
            await ui.DrainUiAsync(host, shell);

            Assert.True(renameRes.Applied, renameRes.RejectReason);
            Assert.Equal(2, renameRes.ModifiedFiles.Count);
            Assert.Single(renameRes.OpenedUnopenedFiles);
            Assert.Equal(3, renameRes.TotalEditCount);
            Assert.Equal("math.ts", shell.ActiveDocument!.Name); // Background tab did NOT steal focus!
            Assert.Equal("export function calculateTaxRate(x: number) { return x; }\n", mathSession.Buffer.GetText());

            var appSession = shell.FindOpenSessionByUriCore(uriApp);
            Assert.NotNull(appSession);
            Assert.Equal("import { calculateTaxRate } from './math';\nconst r = calculateTaxRate(10);\n", appSession!.Buffer.GetText());
            Assert.True(appSession.Document.Dirty);
            Assert.Equal(2, shell.GetDirtyOpenTabsCore().Length);

            // CRITICAL: Disk file app.ts MUST NOT have been silently written!
            Assert.Equal(originalApp, await File.ReadAllTextAsync(fileApp));

            // Single-step Undo restores BOTH files independently and clears Dirty!
            Assert.True(mathSession.Buffer.Undo());
            Assert.True(appSession.Buffer.Undo());
            Assert.Equal("export function computeTaxRate(x: number) { return x; }\n", mathSession.Buffer.GetText());
            Assert.Equal(originalApp, appSession.Buffer.GetText());
            Assert.False(mathSession.Document.Dirty);
            Assert.False(appSession.Document.Dirty);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task WorkspaceEditSafety_ResourceOps_OutsideWorkspace_Utf16Surrogate_ReadOnly_AndStaleVersion_RejectAtomically() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, fileA) = CreateWorkspaceFixture("safety", "a.ts", "const tag = 'a😀中'; computeTaxRate();\n");
            var fileB = Path.Combine(wsDir, "b.ts");
            const string originalB = "// 🚀测试\ncomputeTaxRate();\n";
            await File.WriteAllTextAsync(fileB, originalB, new UTF8Encoding(false));

            var outsideDir = Path.Combine(tempRoot.FullName, "outside-ws");
            Directory.CreateDirectory(outsideDir);
            var outsideFile = Path.Combine(outsideDir, "secret.ts");
            await File.WriteAllTextAsync(outsideFile, "computeTaxRate();\n", new UTF8Encoding(false));

            var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileA));
            var uriB = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileB));
            var uriOutside = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(outsideFile));

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, customTransport: null);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var sessionA = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriA, CancellationToken.None));
            shell.ShowSessionInGroupCore(sessionA, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            var originalA = sessionA.Buffer.GetText();

            // 1) Mixed renameFile resource operation -> ENTIRE batch rejected with ZERO mutations, B not opened!
            var withResourceOp = new LanguageClientWorkspaceEdit(
                DocumentEdits:
                [
                    new LanguageClientDocumentTextEdits(uriA, sessionA.Buffer.Version, [new LanguageClientTextEdit(1, 21, 1, 35, "renamed")]),
                    new LanguageClientDocumentTextEdits(uriB, null, [new LanguageClientTextEdit(2, 1, 2, 15, "renamed")]),
                ],
                ResourceOperations:
                [
                    new LanguageClientResourceOperation(LanguageClientResourceOperationKind.Rename, null, uriB, new Uri(Path.Combine(wsDir, "b2.ts"))),
                ]);
            var resOpResult = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspWorkspaceEditAsync(withResourceOp));
            Assert.False(resOpResult.Applied);
            Assert.Contains("rename", resOpResult.FailureReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalA, sessionA.Buffer.GetText());
            Assert.Null(shell.FindOpenSessionByUriCore(uriB));

            // 2) Unopened file OUTSIDE trusted workspace -> ENTIRE batch rejected with ZERO mutations!
            var outsideEdit = new LanguageClientWorkspaceEdit(
                DocumentEdits:
                [
                    new LanguageClientDocumentTextEdits(uriA, sessionA.Buffer.Version, [new LanguageClientTextEdit(1, 21, 1, 35, "renamed")]),
                    new LanguageClientDocumentTextEdits(uriOutside, null, [new LanguageClientTextEdit(1, 1, 1, 15, "renamed")]),
                ],
                ResourceOperations: []);
            var outsideResult = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspWorkspaceEditAsync(outsideEdit));
            Assert.False(outsideResult.Applied);
            Assert.Contains("outside", outsideResult.FailureReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalA, sessionA.Buffer.GetText());
            Assert.Null(shell.FindOpenSessionByUriCore(uriOutside));
            Assert.Equal("computeTaxRate();\n", await File.ReadAllTextAsync(outsideFile));

            // 3) UTF-16 surrogate pair boundary split in unopened file B ("// 🚀测试": col 1='/',2='/',3=' ',4=high,5=low -> col 5 splits 🚀!)
            var splitSurrogateEdit = new LanguageClientWorkspaceEdit(
                DocumentEdits:
                [
                    new LanguageClientDocumentTextEdits(uriA, sessionA.Buffer.Version, [new LanguageClientTextEdit(1, 21, 1, 35, "renamed")]),
                    new LanguageClientDocumentTextEdits(uriB, null, [new LanguageClientTextEdit(1, 5, 1, 6, "X")]),
                ],
                ResourceOperations: []);
            var surrogateResult = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspWorkspaceEditAsync(splitSurrogateEdit));
            Assert.False(surrogateResult.Applied);
            Assert.Contains("surrogate", surrogateResult.FailureReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalA, sessionA.Buffer.GetText());
            Assert.Null(shell.FindOpenSessionByUriCore(uriB)); // Clean temporary lease released!

            // 4) Stale document version on A -> ENTIRE batch rejected atomically!
            sessionA.Buffer.ApplyEdits(new EditorDocumentEditBatch(sessionA.Buffer.Version, [new EditorDocumentEdit(1, 1, 1, 1, " ")]));
            sessionA.Buffer.Undo(); // Version advanced past 1 while text restored.
            Assert.True(sessionA.Buffer.Version > 1);
            var staleVersionEdit = new LanguageClientWorkspaceEdit(
                DocumentEdits:
                [
                    new LanguageClientDocumentTextEdits(uriA, Version: 1, [new LanguageClientTextEdit(1, 21, 1, 35, "renamed")]),
                    new LanguageClientDocumentTextEdits(uriB, null, [new LanguageClientTextEdit(2, 1, 2, 15, "renamed")]),
                ],
                ResourceOperations: []);
            var staleResult = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspWorkspaceEditAsync(staleVersionEdit));
            Assert.False(staleResult.Applied);
            Assert.Contains("version", staleResult.FailureReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalA, sessionA.Buffer.GetText());
            Assert.Null(shell.FindOpenSessionByUriCore(uriB));

            // 5) Read-only buffer on A -> ENTIRE batch rejected atomically!
            sessionA.Buffer.IsReadOnly = true;
            var readOnlyEdit = new LanguageClientWorkspaceEdit(
                DocumentEdits:
                [
                    new LanguageClientDocumentTextEdits(uriA, sessionA.Buffer.Version, [new LanguageClientTextEdit(1, 21, 1, 35, "renamed")]),
                    new LanguageClientDocumentTextEdits(uriB, null, [new LanguageClientTextEdit(2, 1, 2, 15, "renamed")]),
                ],
                ResourceOperations: []);
            var readOnlyResult = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspWorkspaceEditAsync(readOnlyEdit));
            sessionA.Buffer.IsReadOnly = false;
            Assert.False(readOnlyResult.Applied);
            Assert.Contains("read-only", readOnlyResult.FailureReason ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalA, sessionA.Buffer.GetText());
            Assert.Null(shell.FindOpenSessionByUriCore(uriB));

            // 6) Valid UTF-16 coordinates right after emoji+Chinese in BOTH files succeed precisely!
            // "const tag = 'a😀中'; computeTaxRate();\n":
            // c(1)o(2)n(3)s(4)t(5) (6)t(7)a(8)g(9) (10)=(11) (12)'(13)a(14)high(15)low(16)中(17)'(18);(19) (20)c(21)..e(34) -> col 21..35!
            // "// 🚀测试\n": /(1)/(2) (3)high(4)low(5)测(6)试(7) -> replacing "测试" is col 6..8!
            var validUtf16Edit = new LanguageClientWorkspaceEdit(
                DocumentEdits:
                [
                    new LanguageClientDocumentTextEdits(uriA, sessionA.Buffer.Version, [new LanguageClientTextEdit(1, 21, 1, 35, "calcTax")]),
                    new LanguageClientDocumentTextEdits(uriB, null,
                    [
                        new LanguageClientTextEdit(1, 6, 1, 8, "通过"),
                        new LanguageClientTextEdit(2, 1, 2, 15, "calcTax"),
                    ]),
                ],
                ResourceOperations: []);
            var validRes = await ui.PumpWhileWaitingAsync(host, shell.ApplyLspWorkspaceEditAsync(validUtf16Edit));
            await ui.DrainUiAsync(host, shell);
            Assert.True(validRes.Applied, validRes.FailureReason);
            Assert.Equal("const tag = 'a😀中'; calcTax();\n", sessionA.Buffer.GetText());
            var sessionB = shell.FindOpenSessionByUriCore(uriB);
            Assert.NotNull(sessionB);
            Assert.Equal("// 🚀通过\ncalcTax();\n", sessionB!.Buffer.GetText());
            Assert.Equal(originalB, await File.ReadAllTextAsync(fileB)); // Never silently written to disk!

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task RenameUi_F2Shortcut_EscCancelFocusRestore_EnterCommit_Formatting_References_Symbols_AndEditorPaneBridges() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var (profileDir, wsDir, fileA) = CreateWorkspaceFixture("ren-ui", "a.ts", "function   oldSym() { return oldSym; }\n");
            var fileB = Path.Combine(wsDir, "b.ts");
            const string originalB = "const refVal = oldSym();\n";
            await File.WriteAllTextAsync(fileB, originalB, new UTF8Encoding(false));
            WriteUserLspConfig(profileDir, "full-lsp", ["typescript"], wsDir);

            var uriA = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileA));
            var uriB = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileB));

            var transport = new FeatureLspTestTransport();
            transport.ConfigureServer = server =>
            {
                server.OnPrepareRename = (_, _) => (new JsonObject
                {
                    ["range"] = LspRange(0, 11, 0, 17),
                    ["placeholder"] = "oldSym",
                }, null);

                server.OnRename = (_, _, newName) => (new JsonObject
                {
                    ["changes"] = new JsonObject
                    {
                        [uriA.AbsoluteUri] = new JsonArray
                        {
                            new JsonObject { ["range"] = LspRange(0, 11, 0, 17), ["newText"] = newName },
                            new JsonObject { ["range"] = LspRange(0, 29, 0, 35), ["newText"] = newName },
                        },
                        [uriB.AbsoluteUri] = new JsonArray
                        {
                            new JsonObject { ["range"] = LspRange(0, 15, 0, 21), ["newText"] = newName },
                        },
                    },
                }, null);

                server.OnFormatting = () => new JsonArray
                {
                    new JsonObject { ["range"] = LspRange(0, 8, 0, 11), ["newText"] = " " },
                };

                server.OnReferences = () => new JsonArray
                {
                    new JsonObject { ["uri"] = uriA.AbsoluteUri, ["range"] = LspRange(0, 11, 0, 17) },
                    new JsonObject { ["uri"] = uriB.AbsoluteUri, ["range"] = LspRange(0, 15, 0, 21) },
                };

                server.OnDocumentSymbol = () => new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "oldSym",
                        ["detail"] = "() => any",
                        ["kind"] = 12,
                        ["range"] = LspRange(0, 0, 0, 38),
                        ["selectionRange"] = LspRange(0, 11, 0, 17),
                    },
                };
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var sessionA = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriA, CancellationToken.None));
            shell.ShowSessionInGroupCore(sessionA, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(uriA) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            var editor = shell.ActiveEditor!;
            Assert.NotNull(editor.ExternalWorkspaceEditHandler);
            Assert.NotNull(editor.ExternalCommandHandler);

            // 1) F2 opens Rename overlay pre-filled with placeholder; Escape cancels and restores editor focus!
            editor.FocusEditor();
            editor.SetPosition(new TextPosition(1, 13));
            host.Frame();

            host.KeyDown(host.Focused, PhysicalKey.F2);
            host.Frame();
            await ui.WaitUntilAsync(host, () => shell.IsRenameInputOpen);
            Assert.Equal("oldSym", shell.RenameInputText);

            host.KeyDown(host.Focused, PhysicalKey.Escape);
            host.Frame();
            Assert.False(shell.IsRenameInputOpen);
            Assert.Equal("function   oldSym() { return oldSym; }\n", sessionA.Buffer.GetText());

            // Focus restored to editor: typing works immediately!
            host.TypeText("/*t*/");
            host.Frame();
            Assert.Contains("/*t*/", sessionA.Buffer.GetText(), StringComparison.Ordinal);
            Assert.True(sessionA.Buffer.Undo());
            await ui.DrainUiAsync(host, shell);

            // 2) Open Rename UI via F2, change input text, press Enter -> commits cross-file rename & closes overlay!
            editor.FocusEditor();
            editor.SetPosition(new TextPosition(1, 13));
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.F2);
            host.Frame();
            await ui.WaitUntilAsync(host, () => shell.IsRenameInputOpen);

            shell.SetRenameInputText("newSym");
            host.Frame();
            host.KeyDown(host.Focused, PhysicalKey.Enter);
            host.Frame();
            await ui.WaitUntilAsync(host, () => !shell.IsRenameInputOpen && sessionA.Buffer.GetText().Contains("newSym", StringComparison.Ordinal));

            Assert.Equal("function   newSym() { return newSym; }\n", sessionA.Buffer.GetText());
            var sessionB = shell.FindOpenSessionByUriCore(uriB);
            Assert.NotNull(sessionB);
            Assert.Equal("const refVal = newSym();\n", sessionB!.Buffer.GetText());
            Assert.Equal(originalB, await File.ReadAllTextAsync(fileB));

            // 3) Document Formatting (single-step Undo)
            var fmtResult = await ui.PumpWhileWaitingAsync(host, shell.FormatDocumentWithLspAsync(uriA));
            Assert.True(fmtResult.Applied, fmtResult.FailureReason);
            Assert.Equal("function newSym() { return newSym; }\n", sessionA.Buffer.GetText());
            Assert.True(sessionA.Buffer.Undo());
            Assert.Equal("function   newSym() { return newSym; }\n", sessionA.Buffer.GetText());

            // 4) Document Symbols & References
            var symbols = await ui.PumpWhileWaitingAsync(host, shell.RequestLspDocumentSymbolsAsync(uriA));
            var sym = Assert.Single(symbols);
            Assert.Equal("oldSym", sym.Name);

            var refs = await ui.PumpWhileWaitingAsync(host, shell.RequestLspReferencesAsync(uriA, 1, 13));
            Assert.Equal(2, refs.Count);

            // 5) EditorPane ExternalWorkspaceEditHandler & ExternalCommandHandler route cleanly through Workbench!
            var extEditApplied = await ui.PumpWhileWaitingAsync(host, editor.ExternalWorkspaceEditHandler!(
                new CodeEditorWorkspaceEdit(
                    [new CodeEditorDocumentTextEdits(uriA, sessionA.Buffer.Version, [new CodeEditorTextEdit(1, 1, 1, 1, "// ext\n")])],
                    []),
                "codeEditor.external",
                CancellationToken.None));
            Assert.True(extEditApplied);
            Assert.StartsWith("// ext\n", sessionA.Buffer.GetText(), StringComparison.Ordinal);

            var extCmdExecuted = await ui.PumpWhileWaitingAsync(host, editor.ExternalCommandHandler!(
                new CodeEditorCommand("server.customCmd", "Custom Cmd", ["arg1"]),
                CancellationToken.None));
            Assert.True(extCmdExecuted);
            Assert.Contains("server.customCmd", transport.LatestServer!.ExecutedCommands);

            // 6) Verify keybindings & commands registered on WorkbenchCommandService
            var regCmds = shell.GetRegisteredCommands();
            Assert.Contains(regCmds, c => c.Id == "editor.action.quickFix");
            Assert.Contains(regCmds, c => c.Id == "editor.action.refactor");
            Assert.Contains(regCmds, c => c.Id == "editor.action.sourceAction");
            Assert.Contains(regCmds, c => c.Id == "editor.action.rename");
            Assert.Contains(regCmds, c => c.Id == "editor.action.revealDefinition");
            Assert.Contains(regCmds, c => c.Id == "editor.action.goToReferences");
            Assert.Contains(regCmds, c => c.Id == "editor.action.formatDocument");
            Assert.Contains(regCmds, c => c.Id == "workbench.action.togglePanel");
            Assert.Contains(regCmds, c => c.Id == "workbench.actions.view.problems");
            Assert.Contains(regCmds, c => c.Id == "workbench.action.problems.focus");
            Assert.Contains(regCmds, c => c.Id == "editor.action.marker.next");
            Assert.Contains(regCmds, c => c.Id == "editor.action.marker.prev");
            Assert.Contains(regCmds, c => c.Id == "workbench.action.restartLanguageServers");

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task PyrightFireAndForgetApplyEdit_DrainsBeforeApplyCodeActionAndExecuteServerCommandReturn() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            const string unsortedPy = "import sys\nimport os\n\nprint(os.name, sys.version)\n";
            const string sortedPy = "import os\nimport sys\n\nprint(os.name, sys.version)\n";
            const string originalHelperPy = "import z\nimport a\n";
            const string sortedHelperPy = "import a\nimport z\n";

            var (profileDir, wsDir, fileMain) = CreateWorkspaceFixture("pyright-race", "main.py", unsortedPy);
            var fileHelper = Path.Combine(wsDir, "helper.py");
            await File.WriteAllTextAsync(fileHelper, originalHelperPy, new UTF8Encoding(false));
            WriteUserLspConfig(profileDir, "pyright-race-lsp", ["python"], wsDir);

            var uriMain = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileMain));
            var uriHelper = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(fileHelper));

            var transport = new FeatureLspTestTransport();
            transport.ConfigureServer = server =>
            {
                server.OnCodeAction = _ => new JsonArray
                {
                    new JsonObject
                    {
                        ["title"] = "Organize Imports",
                        ["kind"] = "source.organizeImports",
                        ["command"] = new JsonObject
                        {
                            ["title"] = "Organize Imports",
                            ["command"] = "pyright.organizeimports",
                            ["arguments"] = new JsonArray { uriMain.AbsoluteUri },
                        },
                    },
                };

                // Simulate Pyright's exact fire-and-forget wire timing:
                // Emit workspace/applyEdit request frame and IMMEDIATELY return workspace/executeCommand response
                // without waiting for the client's reply to workspace/applyEdit!
                server.OnExecuteCommandAsync = (cmdName, _, s, _) =>
                {
                    if (cmdName == "pyright.organizeimports")
                    {
                        s.SendApplyEditFireAndForget(new JsonObject
                        {
                            ["changes"] = new JsonObject
                            {
                                [uriMain.AbsoluteUri] = new JsonArray
                                {
                                    new JsonObject { ["range"] = LspRange(0, 0, 2, 0), ["newText"] = "import os\nimport sys\n" },
                                },
                            },
                        });
                    }
                    else if (cmdName == "pyright.organizeimports.workspace")
                    {
                        s.SendApplyEditFireAndForget(new JsonObject
                        {
                            ["changes"] = new JsonObject
                            {
                                [uriMain.AbsoluteUri] = new JsonArray
                                {
                                    new JsonObject { ["range"] = LspRange(0, 0, 2, 0), ["newText"] = "import os\nimport sys\n" },
                                },
                                [uriHelper.AbsoluteUri] = new JsonArray
                                {
                                    new JsonObject { ["range"] = LspRange(0, 0, 2, 0), ["newText"] = sortedHelperPy },
                                },
                            },
                        });
                    }

                    return Task.FromResult<JsonNode?>(null);
                };
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, isTrusted: true, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var mainSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(uriMain, CancellationToken.None));
            shell.ShowSessionInGroupCore(mainSession, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);
            await ui.WaitUntilAsync(host, () => shell.GetLanguageServerDocumentCounters(uriMain) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            // 1) ApplyLspCodeActionAsync with fire-and-forget applyEdit MUST drain completely before returning!
            var actions = await ui.PumpWhileWaitingAsync(host, shell.RequestLspCodeActionsAsync(uriMain, 1, 1, 1, 1));
            var organizeAction = Assert.Single(actions);

            // Await ApplyLspCodeActionAsync directly (NO post-return WaitUntil/Drain) and assert immediate consistency!
            var applyRes = await shell.ApplyLspCodeActionAsync(uriMain, organizeAction).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(applyRes.Applied, applyRes.FailureReason);
            Assert.True(applyRes.CommandExecuted);
            Assert.Equal(1, applyRes.TotalEditCount);
            Assert.Contains(applyRes.ModifiedFiles, u =>
                string.Equals(
                    WorkspaceEditTransactionCoordinator.CanonicalUriKey(u),
                    WorkspaceEditTransactionCoordinator.CanonicalUriKey(uriMain),
                    StringComparison.Ordinal));
            Assert.Equal(sortedPy, mainSession.Buffer.GetText());

            // Single-step Undo restores original unsorted imports cleanly!
            Assert.True(mainSession.Buffer.Undo());
            Assert.Equal(unsortedPy, mainSession.Buffer.GetText());

            // 2) Direct ExecuteLspServerCommandAsync with fire-and-forget cross-file applyEdit (open + unopened!)
            //    MUST ALSO drain through background lease opening and UI buffer commit before returning!
            Assert.Null(shell.FindOpenSessionByUriCore(uriHelper));
            var directCmd = new LanguageClientCommand(
                "pyright.organizeimports.workspace",
                "Organize Imports Workspace",
                [JsonSerializer.SerializeToElement(uriMain.AbsoluteUri)]);
            var executed = await shell.ExecuteLspServerCommandAsync(uriMain, directCmd).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(executed);

            // Immediately upon ExecuteLspServerCommandAsync returning, BOTH buffers are updated & disk file untouched!
            Assert.Equal(sortedPy, mainSession.Buffer.GetText());
            var helperSession = shell.FindOpenSessionByUriCore(uriHelper);
            Assert.NotNull(helperSession);
            Assert.Equal(sortedHelperPy, helperSession!.Buffer.GetText());
            Assert.True(helperSession.Document.Dirty);
            Assert.Equal(originalHelperPy, await File.ReadAllTextAsync(fileHelper));

            Assert.True(mainSession.Buffer.Undo());
            Assert.True(helperSession.Buffer.Undo());
            Assert.Equal(unsortedPy, mainSession.Buffer.GetText());
            Assert.Equal(originalHelperPy, helperSession.Buffer.GetText());

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private static JsonObject LspRange(int sl, int sc, int el, int ec) => new()
    {
        ["start"] = new JsonObject { ["line"] = sl, ["character"] = sc },
        ["end"] = new JsonObject { ["line"] = el, ["character"] = ec },
    };

    private (string ProfileDir, string WorkspaceDir, string FilePath) CreateWorkspaceFixture(string tag, string fileName, string content)
    {
        var profileDir = Path.Combine(tempRoot.FullName, $"{tag}-profile");
        var wsDir = Path.Combine(tempRoot.FullName, $"{tag}-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        var filePath = Path.Combine(wsDir, fileName);
        File.WriteAllText(filePath, content, new UTF8Encoding(false));
        return (profileDir, wsDir, filePath);
    }

    private void WriteUserLspConfig(string profileDir, string serverId, string[] languages, params string[] allowedRoots)
    {
        var fakeBinDir = Path.Combine(tempRoot.FullName, "fake-bins");
        Directory.CreateDirectory(fakeBinDir);
        var fakeBin = Path.Combine(fakeBinDir, serverId + "-bin");
        if (!File.Exists(fakeBin))
            File.WriteAllText(fakeBin, "mock-bin");

        File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
            {
              "awacode.languageServers": [
                {
                  "id": {{JsonSerializer.Serialize(serverId)}},
                  "languages": {{JsonSerializer.Serialize(languages)}},
                  "command": {{JsonSerializer.Serialize(fakeBin)}},
                  "args": ["--stdio"],
                  "allowedRoots": {{JsonSerializer.Serialize(allowedRoots)}}
                }
              ]
            }
            """, new UTF8Encoding(false));
    }

    private static Workbench CreateWorkbench(
        string profileDir,
        string wsDir,
        bool isTrusted,
        ILanguageServerTransport? customTransport)
    {
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            IsWorkspaceTrusted = isTrusted,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        if (customTransport is not null)
            shell.ConfigureLanguageServicesForTesting(customTransport);
        return shell;
    }

    private static Task RunOnSingleUiThreadAsync(Func<UiTestContext, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var ui = new UiTestContext();
            try
            {
                var task = body(ui);
                ui.PumpContinuationsUntilDone(task);
                task.GetAwaiter().GetResult();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "LspCodeActionRenameUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private sealed class FeatureLspTestTransport : ILanguageServerTransport
    {
        public Action<FeatureLspServerInstance>? ConfigureServer { get; set; }
        public FeatureLspServerInstance? LatestServer { get; private set; }

        public Task<LanguageServerTransportConnection> StartAsync(
            LanguageServerDefinition definition,
            string workingDirectory,
            CancellationToken cancellation = default)
        {
            var c2s = new AnonymousPipeServerStream(PipeDirection.Out);
            var c2sClient = new AnonymousPipeClientStream(PipeDirection.In, c2s.GetClientHandleAsString());
            var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cClient = new AnonymousPipeClientStream(PipeDirection.In, s2c.GetClientHandleAsString());

            var server = new FeatureLspServerInstance(c2sClient, s2c);
            ConfigureServer?.Invoke(server);
            LatestServer = server;
            server.Start();

            var conn = new LanguageServerTransportConnection(
                input: s2cClient,
                output: c2s,
                processId: 91000,
                disposeAsync: async () =>
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    try { c2s.Dispose(); } catch { }
                    try { s2cClient.Dispose(); } catch { }
                });
            return Task.FromResult(conn);
        }
    }

    private sealed class FeatureLspServerInstance(Stream inputFromClient, Stream outputToClient) : IAsyncDisposable
    {
        private readonly Lock writeLock = new();
        private readonly CancellationTokenSource cts = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pendingServerRequests = new();
        private int nextServerRequestId = 5000;
        private int resolveCodeActionCount;
        private int renameRequestCount;
        private Task? readLoop;

        public Func<JsonElement, JsonArray>? OnCodeAction { get; set; }
        public Func<JsonElement, JsonNode?>? OnResolveCodeAction { get; set; }
        public Func<string, JsonElement?, FeatureLspServerInstance, CancellationToken, Task<JsonNode?>>? OnExecuteCommandAsync { get; set; }
        public Func<int, int, (JsonNode? Result, string? Error)>? OnPrepareRename { get; set; }
        public Func<int, int, string, (JsonNode? Result, string? Error)>? OnRename { get; set; }
        public Func<JsonArray>? OnFormatting { get; set; }
        public Func<JsonArray>? OnReferences { get; set; }
        public Func<JsonArray>? OnDocumentSymbol { get; set; }

        public ConcurrentQueue<string> ExecutedCommands { get; } = new();
        public int ResolveCodeActionCount => Volatile.Read(ref resolveCodeActionCount);
        public int RenameRequestCount => Volatile.Read(ref renameRequestCount);

        public void Start() => readLoop = Task.Run(ReadLoopAsync);

        public Task<JsonElement> SendApplyEditAsync(JsonObject workspaceEdit, CancellationToken ct)
        {
            int reqId = Interlocked.Increment(ref nextServerRequestId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingServerRequests[reqId] = tcs;
            SendFrame(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["method"] = "workspace/applyEdit",
                ["params"] = new JsonObject
                {
                    ["label"] = "Server Edit",
                    ["edit"] = workspaceEdit,
                },
            });
            return tcs.Task.WaitAsync(ct);
        }

        public void SendApplyEditFireAndForget(JsonObject workspaceEdit)
        {
            int reqId = Interlocked.Increment(ref nextServerRequestId);
            SendFrame(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["method"] = "workspace/applyEdit",
                ["params"] = new JsonObject
                {
                    ["label"] = "Server Edit",
                    ["edit"] = workspaceEdit,
                },
            });
        }

        private async Task ReadLoopAsync()
        {
            var ct = cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var body = await ReadFrameAsync(inputFromClient, ct).ConfigureAwait(false);
                    if (body is null)
                        break;

                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                    {
                        if (root.TryGetProperty("id", out var respIdEl) &&
                            respIdEl.ValueKind == JsonValueKind.Number &&
                            respIdEl.TryGetInt32(out var respId) &&
                            pendingServerRequests.TryRemove(respId, out var waiter))
                        {
                            var resEl = root.TryGetProperty("result", out var r) ? r.Clone() : default;
                            waiter.TrySetResult(resEl);
                        }
                        continue;
                    }

                    var method = methodProp.GetString()!;
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var idClone = hasId ? idEl.Clone() : default;
                    var hasParams = root.TryGetProperty("params", out var paramsEl);
                    var paramsClone = hasParams ? paramsEl.Clone() : default;

                    // Dispatch workspace/executeCommand on a background task so the read loop remains free to receive
                    // the client's response to our reverse workspace/applyEdit request!
                    if (method == "workspace/executeCommand")
                    {
                        _ = Task.Run(() => HandleMessageAsync(method, hasId, idClone, hasParams, paramsClone, ct), ct);
                    }
                    else
                    {
                        await HandleMessageAsync(method, hasId, idClone, hasParams, paramsClone, ct).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
            }
        }

        private async Task HandleMessageAsync(
            string method,
            bool hasId,
            JsonElement id,
            bool hasParams,
            JsonElement parameters,
            CancellationToken ct)
        {
            switch (method)
            {
                case "initialize":
                    SendResult(id, new JsonObject
                    {
                        ["serverInfo"] = new JsonObject { ["name"] = "feature-lsp", ["version"] = "1.0" },
                        ["capabilities"] = new JsonObject
                        {
                            ["textDocumentSync"] = new JsonObject
                            {
                                ["openClose"] = true,
                                ["change"] = 2,
                                ["save"] = new JsonObject { ["includeText"] = true },
                            },
                            ["codeActionProvider"] = new JsonObject
                            {
                                ["resolveProvider"] = true,
                                ["codeActionKinds"] = new JsonArray("quickfix", "refactor", "source.organizeImports"),
                            },
                            ["renameProvider"] = new JsonObject
                            {
                                ["prepareProvider"] = true,
                            },
                            ["executeCommandProvider"] = new JsonObject
                            {
                                ["commands"] = new JsonArray("pyright.organizeimports", "_typescript.applyCodeActionCommand", "server.customCmd"),
                            },
                            ["documentFormattingProvider"] = true,
                            ["referencesProvider"] = true,
                            ["documentSymbolProvider"] = true,
                        },
                    });
                    break;

                case "textDocument/codeAction":
                    SendResult(id, OnCodeAction?.Invoke(parameters) ?? new JsonArray());
                    break;

                case "codeAction/resolve":
                    Interlocked.Increment(ref resolveCodeActionCount);
                    SendResult(id, OnResolveCodeAction?.Invoke(parameters) ?? JsonNode.Parse(parameters.GetRawText()));
                    break;

                case "workspace/executeCommand":
                {
                    var cmd = hasParams && parameters.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
                    JsonElement? args = hasParams && parameters.TryGetProperty("arguments", out var a) ? a.Clone() : null;
                    ExecutedCommands.Enqueue(cmd);
                    JsonNode? res = OnExecuteCommandAsync is not null
                        ? await OnExecuteCommandAsync(cmd, args, this, ct).ConfigureAwait(false)
                        : null;
                    SendResult(id, res);
                    break;
                }

                case "textDocument/prepareRename":
                {
                    var pos = ReadPosition(parameters);
                    if (OnPrepareRename is not null)
                    {
                        var (res, err) = OnPrepareRename(pos.Line, pos.Character);
                        if (!string.IsNullOrEmpty(err))
                            SendError(id, -32602, err);
                        else
                            SendResult(id, res);
                    }
                    else
                    {
                        SendResult(id, null);
                    }
                    break;
                }

                case "textDocument/rename":
                {
                    Interlocked.Increment(ref renameRequestCount);
                    var pos = ReadPosition(parameters);
                    var newName = parameters.TryGetProperty("newName", out var n) ? n.GetString() ?? "" : "";
                    if (OnRename is not null)
                    {
                        var (res, err) = OnRename(pos.Line, pos.Character, newName);
                        if (!string.IsNullOrEmpty(err))
                            SendError(id, -32602, err);
                        else
                            SendResult(id, res);
                    }
                    else
                    {
                        SendResult(id, null);
                    }
                    break;
                }

                case "textDocument/formatting":
                    SendResult(id, OnFormatting?.Invoke() ?? new JsonArray());
                    break;

                case "textDocument/references":
                    SendResult(id, OnReferences?.Invoke() ?? new JsonArray());
                    break;

                case "textDocument/documentSymbol":
                    SendResult(id, OnDocumentSymbol?.Invoke() ?? new JsonArray());
                    break;

                case "shutdown":
                    SendResult(id, null);
                    break;

                case "exit":
                    cts.Cancel();
                    break;
            }
        }

        private static (int Line, int Character) ReadPosition(JsonElement parameters)
        {
            if (parameters.TryGetProperty("position", out var p))
                return (p.GetProperty("line").GetInt32(), p.GetProperty("character").GetInt32());
            return (0, 0);
        }

        private void SendResult(JsonElement id, JsonNode? result) =>
            SendFrame(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = result,
            });

        private void SendError(JsonElement id, int code, string message) =>
            SendFrame(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = message,
                },
            });

        private void SendFrame(JsonObject payload)
        {
            var body = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            lock (writeLock)
            {
                try
                {
                    outputToClient.Write(header);
                    outputToClient.Write(body);
                    outputToClient.Flush();
                }
                catch
                {
                }
            }
        }

        private static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new List<byte>(64);
            var one = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                headerBytes.Add(one[0]);
                int c = headerBytes.Count;
                if (c >= 4 && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n' && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    break;
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            int contentLength = 0;
            foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                {
                    contentLength = parsed;
                    break;
                }
            }
            if (contentLength <= 0)
                return null;

            var body = new byte[contentLength];
            int read = 0;
            while (read < contentLength)
            {
                int n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
                if (n <= 0)
                    return null;
                read += n;
            }
            return Encoding.UTF8.GetString(body);
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { outputToClient.Dispose(); } catch { }
            try { inputFromClient.Dispose(); } catch { }
            if (readLoop is not null)
            {
                try { await readLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
    }

    private sealed class UiTestContext : IDispatcher, IDisposable
    {
        private readonly int uiThreadId = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<Action> uiQueue = new();
        private readonly IDispatcher? previousDispatcher;
        private readonly SynchronizationContext? previousSyncCtx;
        private readonly QueueSynchronizationContext syncContext;
        private ArcTestHost? activeHost;

        public UiTestContext()
        {
            previousDispatcher = Reactive.CurrentThreadDispatcher;
            previousSyncCtx = SynchronizationContext.Current;
            syncContext = new QueueSynchronizationContext(uiQueue);
            Reactive.CurrentThreadDispatcher = this;
            SynchronizationContext.SetSynchronizationContext(syncContext);
        }

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action)
        {
            try
            {
                uiQueue.Add(() =>
                {
                    action();
                    activeHost?.Frame();
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        public async Task DrainUiAsync(ArcTestHost host, Workbench shell)
        {
            activeHost = host;
            for (int i = 0; i < 4; i++)
            {
                await YieldOnUiAsync();
                host.Frame();
            }
            host.AdvanceClock(25);
        }

        public async Task<T> PumpWhileWaitingAsync<T>(ArcTestHost host, Task<T> task, TimeSpan? timeout = null)
        {
            activeHost = host;
            var result = await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
            return result;
        }

        public async Task WaitUntilAsync(ArcTestHost host, Func<bool> condition, TimeSpan? timeout = null)
        {
            activeHost = host;
            var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(6)).TotalMilliseconds;
            while (Environment.TickCount64 < deadline)
            {
                await YieldOnUiAsync();
                host.Frame();
                if (condition())
                    return;
                await Task.Delay(15);
            }
            await YieldOnUiAsync();
            host.Frame();
            Assert.True(condition(), "Condition did not become true before timeout.");
        }

        private Task YieldOnUiAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            syncContext.Post(static state => ((TaskCompletionSource)state!).TrySetResult(), tcs);
            return tcs.Task;
        }

        public void PumpContinuationsUntilDone(Task bodyTask)
        {
            _ = bodyTask.ContinueWith(
                static (_, state) => ((BlockingCollection<Action>)state!).CompleteAdding(),
                uiQueue,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            foreach (var work in uiQueue.GetConsumingEnumerable())
                work();
        }

        public void Dispose()
        {
            activeHost = null;
            SynchronizationContext.SetSynchronizationContext(previousSyncCtx);
            Reactive.CurrentThreadDispatcher = previousDispatcher;
            uiQueue.Dispose();
        }

        private sealed class QueueSynchronizationContext(BlockingCollection<Action> queue) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state)
            {
                try
                {
                    queue.Add(() => d(state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}
