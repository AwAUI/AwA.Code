using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core;
using AwA.Code.Core.Configuration;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Foundation;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageServices;

namespace AwA.Code.Tests;

public sealed class RoslynMetadataAndInlayTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-roslyn-meta-");

    [Fact]
    public async Task LanguageClient_NegotiatesInlayHintCodeLensWorkspaceSymbolCapabilities_AndParsesMetadataLocations()
    {
        await using var server = new PipeLspServer();
        await using var client = new LanguageClient(new LanguageClientOptions
        {
            Name = "roslyn-test",
            RootUri = new Uri(tempRoot.FullName),
        });

        await server.StartClientAsync(client);

        // Verify initialize advertises inlayHint, codeLens, and workspace.symbol client capabilities.
        Assert.True(server.InitializeParams.TryGetProperty("capabilities", out var caps));
        Assert.True(caps.TryGetProperty("textDocument", out var tdCaps));
        Assert.True(tdCaps.TryGetProperty("inlayHint", out _));
        Assert.True(tdCaps.TryGetProperty("codeLens", out _));
        Assert.True(caps.TryGetProperty("workspace", out var wsCaps));
        Assert.True(wsCaps.TryGetProperty("symbol", out _));

        // Verify negotiated server capabilities.
        Assert.True(client.SupportsInlayHints);
        Assert.True(client.SupportsCodeLens);
        Assert.True(client.SupportsCodeLensResolve);
        Assert.True(client.SupportsWorkspaceSymbol);

        // Verify LspLocation parsing for Location and LocationLink across all Roslyn / csharp-ls metadata URI schemes.
        using var locationsDoc = JsonDocument.Parse("""
            [
              {
                "uri": "csharp:/metadata/projects/Demo/assemblies/System.Runtime/symbols/System.String.cs",
                "range": { "start": { "line": 12, "character": 4 }, "end": { "line": 12, "character": 10 } }
              },
              {
                "targetUri": "csharp-metadata:/projects/Demo/assemblies/System.Collections/symbols/System.Collections.Generic.List`1.cs",
                "targetRange": { "start": { "line": 20, "character": 0 }, "end": { "line": 25, "character": 1 } },
                "targetSelectionRange": { "start": { "line": 20, "character": 17 }, "end": { "line": 20, "character": 21 } }
              },
              {
                "uri": "roslyn-source-generated:/Demo/System.Text.Json.SourceGeneration/JsonContext.g.cs",
                "range": { "start": { "line": 3, "character": 0 }, "end": { "line": 3, "character": 20 } }
              },
              {
                "uri": "file:///workspace/Program.cs",
                "range": { "start": { "line": 0, "character": 0 }, "end": { "line": 0, "character": 5 } }
              }
            ]
            """);

        var parsed = LspLocation.ParseLocations(locationsDoc.RootElement);
        Assert.Equal(4, parsed.Count);

        Assert.Equal("csharp:/metadata/projects/Demo/assemblies/System.Runtime/symbols/System.String.cs", parsed[0].Uri);
        Assert.True(parsed[0].IsMetadataUri);
        Assert.Equal(12, parsed[0].Range.Start.Line);
        Assert.Equal(4, parsed[0].Range.Start.Character);

        Assert.Equal("csharp-metadata:/projects/Demo/assemblies/System.Collections/symbols/System.Collections.Generic.List`1.cs", parsed[1].Uri);
        Assert.True(parsed[1].IsMetadataUri);
        Assert.Equal(20, parsed[1].Range.Start.Line);
        Assert.Equal(17, parsed[1].Range.Start.Character);

        Assert.Equal("roslyn-source-generated:/Demo/System.Text.Json.SourceGeneration/JsonContext.g.cs", parsed[2].Uri);
        Assert.True(parsed[2].IsMetadataUri);

        Assert.Equal("file:///workspace/Program.cs", parsed[3].Uri);
        Assert.False(parsed[3].IsMetadataUri);

        await client.StopAsync();
    }

    [Fact]
    public async Task RoslynMetadata_SerializesRequest_MaterializesSanitizedReadOnlyCachedFile_AndCleansUpOnDispose()
    {
        await using var server = new PipeLspServer();
        var metadataCallCount = 0;
        var metadataUri = "csharp:/metadata/projects/MyApp/assemblies/System.Runtime/symbols/System.String.cs";
        var traversalUri = "csharp-metadata:/projects/Evil/assemblies/..%2F..%2Fetc/symbols/..%5C..%5Cpasswd";
        var generatedUri = "roslyn-source-generated:/MyApp/MyGen/GeneratedWidget.g.cs";

        server.OnRequest("csharp/metadata", parameters =>
        {
            Interlocked.Increment(ref metadataCallCount);
            Assert.True(parameters.TryGetProperty("textDocument", out var td));
            var uri = td.GetProperty("uri").GetString()!;

            if (uri == metadataUri)
            {
                return new JsonObject
                {
                    ["projectName"] = "MyApp",
                    ["assemblyName"] = "System.Runtime",
                    ["symbolName"] = "System.String",
                    ["source"] = "namespace System\n{\n    public sealed class String {}\n}\n",
                };
            }

            if (uri == traversalUri)
            {
                return new JsonObject
                {
                    ["projectName"] = "EvilProj",
                    ["assemblyName"] = "../../etc/shadow",
                    ["symbolName"] = "..\\..\\Windows\\System32\\CON",
                    ["source"] = "public class Neutralized {}\n",
                };
            }

            if (uri == generatedUri)
            {
                return new JsonObject
                {
                    ["projectName"] = "MyApp",
                    ["assemblyName"] = "MyApp.Generated",
                    ["symbolName"] = "GeneratedWidget.g.cs",
                    ["source"] = "partial class GeneratedWidget {}\n",
                };
            }

            return null;
        });

        await using var client = new LanguageClient(new LanguageClientOptions { RootUri = new Uri(tempRoot.FullName) });
        await server.StartClientAsync(client);

        // 1. Direct DTO round-trip through RequestRoslynMetadataAsync (zero reflection).
        var direct = await client.RequestRoslynMetadataAsync(new RoslynMetadataRequest(metadataUri));
        Assert.NotNull(direct);
        Assert.Equal("MyApp", direct!.ProjectName);
        Assert.Equal("System.Runtime", direct.AssemblyName);
        Assert.Equal("System.String", direct.SymbolName);
        Assert.Contains("public sealed class String", direct.Source, StringComparison.Ordinal);
        Assert.Equal(1, metadataCallCount);

        // 2. Store materialization, caching, read-only attribute/tag, path-traversal neutralization, and disposal.
        var store = new LspMetadataSourceStore("test-session-meta");
        string sessionDir = store.SessionDirectory;
        try
        {
            Assert.True(store.IsMetadataUri(metadataUri));
            Assert.True(store.IsMetadataUri(traversalUri));
            Assert.True(store.IsMetadataUri(generatedUri));
            Assert.False(store.IsMetadataUri(new Uri(Path.Combine(tempRoot.FullName, "Normal.cs")).AbsoluteUri));

            // Roslyn temp file:// metadata URI resolves directly without calling csharp/metadata.
            var roslynTempDir = Path.Combine(Path.GetTempPath(), "MetadataAsSource", "awacode-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(roslynTempDir);
            var roslynTempFile = Path.Combine(roslynTempDir, "Guid.cs");
            try
            {
                await File.WriteAllTextAsync(roslynTempFile, "namespace System { public struct Guid {} }\n", new UTF8Encoding(false));
                var roslynFileUri = new Uri(roslynTempFile).AbsoluteUri;
                Assert.True(store.IsMetadataUri(roslynFileUri));
                var callsBeforeFileResolve = metadataCallCount;
                var resolvedLocal = await store.ResolveMetadataFilePathAsync(client, roslynFileUri);
                Assert.Equal(Path.GetFullPath(roslynTempFile), resolvedLocal);
                Assert.Equal(callsBeforeFileResolve, metadataCallCount);
                Assert.True(store.IsMetadataFile(resolvedLocal));
            }
            finally
            {
                try { Directory.Delete(roslynTempDir, recursive: true); } catch { }
            }

            // First materialization of System.String.
            var callsBeforeFirst = metadataCallCount;
            var materializedPath = await store.ResolveMetadataFilePathAsync(client, metadataUri);
            Assert.NotNull(materializedPath);
            Assert.Equal(callsBeforeFirst + 1, metadataCallCount);
            Assert.True(File.Exists(materializedPath));
            Assert.Equal("System.String.cs", Path.GetFileName(materializedPath));
            Assert.True(LanguageServerConfigParser.IsPathEqualOrUnderDirectory(
                LanguageServerConfigParser.NormalizePathWithRealTarget(materializedPath!),
                LanguageServerConfigParser.NormalizePathWithRealTarget(sessionDir)));

            var content = await File.ReadAllTextAsync(materializedPath!);
            Assert.StartsWith("// [from metadata] Assembly: System.Runtime, Symbol: System.String\n", content, StringComparison.Ordinal);
            Assert.Contains("public sealed class String", content, StringComparison.Ordinal);
            Assert.True((File.GetAttributes(materializedPath!) & FileAttributes.ReadOnly) != 0);
            Assert.True(store.TryGetMetadataInfo(materializedPath, out var metaInfo));
            Assert.True(metaInfo.IsReadOnly);
            Assert.Equal("[from metadata]", metaInfo.DisplayTag);
            Assert.Equal("System.Runtime", metaInfo.AssemblyName);
            Assert.Equal("System.String", metaInfo.SymbolName);

            // Second lookup hits cache -> MUST NOT send another csharp/metadata RPC!
            var cachedPath = await store.ResolveMetadataFilePathAsync(client, metadataUri);
            Assert.Equal(materializedPath, cachedPath);
            Assert.Equal(callsBeforeFirst + 1, metadataCallCount);

            // Path traversal attack in assemblyName and symbolName -> strictly contained inside sessionDir!
            var sanitizedPath = await store.ResolveMetadataFilePathAsync(client, traversalUri);
            Assert.NotNull(sanitizedPath);
            Assert.True(File.Exists(sanitizedPath));
            Assert.EndsWith(".cs", sanitizedPath!, StringComparison.Ordinal);
            Assert.DoesNotContain("..", sanitizedPath!, StringComparison.Ordinal);
            Assert.True(LanguageServerConfigParser.IsPathEqualOrUnderDirectory(
                LanguageServerConfigParser.NormalizePathWithRealTarget(sanitizedPath!),
                LanguageServerConfigParser.NormalizePathWithRealTarget(sessionDir)));

            // Source-generated URI whose symbol already ends in .cs does not double-append .cs.cs.
            var genPath = await store.ResolveMetadataFilePathAsync(client, generatedUri);
            Assert.NotNull(genPath);
            Assert.Equal("GeneratedWidget.g.cs", Path.GetFileName(genPath));
            Assert.False(genPath!.EndsWith(".cs.cs", StringComparison.OrdinalIgnoreCase));

            Assert.True(Directory.Exists(sessionDir));
        }
        finally
        {
            store.Dispose();
        }

        // Verify Dispose() removes read-only files and deletes the entire session directory cleanly.
        Assert.False(Directory.Exists(sessionDir));
        // Double dispose is idempotent.
        store.Dispose();
        Assert.Null(await store.ResolveMetadataFilePathAsync(client, metadataUri));

        await client.StopAsync();
    }

    [Fact]
    public async Task InlayHints_ParsesStringAndLabelPartArray_KindsAndPadding()
    {
        await using var server = new PipeLspServer();
        JsonElement capturedParams = default;
        server.OnRequest("textDocument/inlayHint", parameters =>
        {
            capturedParams = parameters.Clone();
            return new JsonArray
            {
                // Kind 1 = Type, plain string label, paddingRight = true, string tooltip
                new JsonObject
                {
                    ["position"] = new JsonObject { ["line"] = 4, ["character"] = 8 },
                    ["label"] = ": List<string>",
                    ["kind"] = 1,
                    ["paddingLeft"] = false,
                    ["paddingRight"] = true,
                    ["tooltip"] = "Inferred local variable type",
                },
                // Kind 2 = Parameter, InlayHintLabelPart[] array label, paddingLeft = true, MarkupContent tooltip
                new JsonObject
                {
                    ["position"] = new JsonObject { ["line"] = 7, ["character"] = 15 },
                    ["label"] = new JsonArray
                    {
                        new JsonObject { ["value"] = "count" },
                        new JsonObject { ["value"] = ":" },
                    },
                    ["kind"] = 2,
                    ["paddingLeft"] = true,
                    ["paddingRight"] = false,
                    ["tooltip"] = new JsonObject
                    {
                        ["kind"] = "markdown",
                        ["value"] = "**int count** parameter",
                    },
                },
            };
        });

        await using var client = new LanguageClient(new LanguageClientOptions { RootUri = new Uri(tempRoot.FullName) });
        await server.StartClientAsync(client);

        var docUri = "file:///workspace/Program.cs";
        var range = new LspRange(new LspPosition(0, 0), new LspPosition(20, 0));
        var hints = await client.RequestInlayHintsAsync(docUri, range);

        Assert.Equal(docUri, capturedParams.GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(0, capturedParams.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal(20, capturedParams.GetProperty("range").GetProperty("end").GetProperty("line").GetInt32());

        Assert.Equal(2, hints.Count);

        Assert.Equal(new LspPosition(4, 8), hints[0].Position);
        Assert.Equal(": List<string>", hints[0].Label);
        Assert.Equal(1, hints[0].Kind);
        Assert.False(hints[0].PaddingLeft);
        Assert.True(hints[0].PaddingRight);
        Assert.Equal("Inferred local variable type", hints[0].Tooltip);

        Assert.Equal(new LspPosition(7, 15), hints[1].Position);
        Assert.Equal("count:", hints[1].Label);
        Assert.Equal(2, hints[1].Kind);
        Assert.True(hints[1].PaddingLeft);
        Assert.False(hints[1].PaddingRight);
        Assert.Equal("**int count** parameter", hints[1].Tooltip);

        await client.StopAsync();
    }

    [Fact]
    public async Task CodeLens_RequestAndResolve_RoundTripsPreservingRawDataJson()
    {
        await using var server = new PipeLspServer();
        JsonElement resolvedRequestParams = default;

        server.OnRequest("textDocument/codeLens", _ => new JsonArray
        {
            new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = 2, ["character"] = 4 },
                    ["end"] = new JsonObject { ["line"] = 2, ["character"] = 18 },
                },
                ["data"] = new JsonObject
                {
                    ["symbolKey"] = "M:Demo.App.Run()",
                    ["version"] = 7,
                    ["nested"] = new JsonArray("a", "b"),
                },
            },
            new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = 10, ["character"] = 4 },
                    ["end"] = new JsonObject { ["line"] = 10, ["character"] = 20 },
                },
                ["command"] = new JsonObject
                {
                    ["title"] = "Run Test",
                    ["command"] = "awacode.csharp.dotnetTest",
                    ["arguments"] = new JsonArray("Demo.Tests.RunTest"),
                },
            },
        });

        server.OnRequest("codeLens/resolve", parameters =>
        {
            resolvedRequestParams = parameters.Clone();
            var data = parameters.GetProperty("data");
            var symKey = data.GetProperty("symbolKey").GetString();
            var ver = data.GetProperty("version").GetInt32();
            return new JsonObject
            {
                ["range"] = JsonNode.Parse(parameters.GetProperty("range").GetRawText()),
                ["command"] = new JsonObject
                {
                    ["title"] = $"3 references ({symKey} v{ver})",
                    ["command"] = "editor.action.showReferences",
                    ["arguments"] = new JsonArray("file:///workspace/Program.cs", 2),
                },
                ["data"] = JsonNode.Parse(data.GetRawText()),
            };
        });

        await using var client = new LanguageClient(new LanguageClientOptions { RootUri = new Uri(tempRoot.FullName) });
        await server.StartClientAsync(client);

        var lenses = await client.RequestCodeLensesAsync("file:///workspace/Program.cs");
        Assert.Equal(2, lenses.Count);

        var unresolved = lenses[0];
        Assert.Null(unresolved.Command);
        Assert.NotNull(unresolved.RawDataJson);
        Assert.Contains("M:Demo.App.Run()", unresolved.RawDataJson!, StringComparison.Ordinal);

        var immediate = lenses[1];
        Assert.NotNull(immediate.Command);
        Assert.Equal("Run Test", immediate.Command!.Title);
        Assert.Equal("awacode.csharp.dotnetTest", immediate.Command.Command);
        Assert.Single(immediate.Command.Arguments!);
        Assert.Equal("Demo.Tests.RunTest", immediate.Command.Arguments![0].GetString());

        // Resolve the lazy CodeLens and confirm raw data JSON survived the exact round-trip.
        var resolved = await client.ResolveCodeLensAsync(unresolved);
        Assert.NotNull(resolved);
        Assert.NotNull(resolved!.Command);
        Assert.Equal("3 references (M:Demo.App.Run() v7)", resolved.Command!.Title);
        Assert.Equal("editor.action.showReferences", resolved.Command.Command);
        Assert.NotNull(resolved.RawDataJson);

        Assert.Equal("M:Demo.App.Run()", resolvedRequestParams.GetProperty("data").GetProperty("symbolKey").GetString());
        Assert.Equal(7, resolvedRequestParams.GetProperty("data").GetProperty("version").GetInt32());
        Assert.Equal(2, resolvedRequestParams.GetProperty("data").GetProperty("nested").GetArrayLength());

        await client.StopAsync();
    }

    [Fact]
    public async Task WorkspaceSymbol_ParsesSymbolInformationAndLsp317WorkspaceSymbol()
    {
        await using var server = new PipeLspServer();
        string? receivedQuery = null;

        server.OnRequest("workspace/symbol", parameters =>
        {
            receivedQuery = parameters.GetProperty("query").GetString();
            return new JsonArray
            {
                // Legacy SymbolInformation with full location.range
                new JsonObject
                {
                    ["name"] = "OrderService",
                    ["kind"] = 5, // Class
                    ["containerName"] = "MyApp.Services",
                    ["location"] = new JsonObject
                    {
                        ["uri"] = "file:///workspace/OrderService.cs",
                        ["range"] = new JsonObject
                        {
                            ["start"] = new JsonObject { ["line"] = 5, ["character"] = 13 },
                            ["end"] = new JsonObject { ["line"] = 5, ["character"] = 25 },
                        },
                    },
                },
                // LSP 3.17 WorkspaceSymbol with URI-only location (no range) and opaque data
                new JsonObject
                {
                    ["name"] = "OrderExtensions",
                    ["kind"] = 5,
                    ["containerName"] = "MyApp.Extensions",
                    ["location"] = new JsonObject
                    {
                        ["uri"] = "csharp:/metadata/projects/MyApp/assemblies/MyApp.Lib/symbols/OrderExtensions.cs",
                    },
                    ["data"] = new JsonObject { ["id"] = 42 },
                },
            };
        });

        await using var client = new LanguageClient(new LanguageClientOptions { RootUri = new Uri(tempRoot.FullName) });
        await server.StartClientAsync(client);

        var symbols = await client.RequestWorkspaceSymbolsAsync("Order");
        Assert.Equal("Order", receivedQuery);
        Assert.Equal(2, symbols.Count);

        Assert.Equal("OrderService", symbols[0].Name);
        Assert.Equal(5, symbols[0].Kind);
        Assert.Equal("MyApp.Services", symbols[0].ContainerName);
        Assert.Equal("file:///workspace/OrderService.cs", symbols[0].Uri);
        Assert.NotNull(symbols[0].Range);
        Assert.NotNull(symbols[0].Location);
        Assert.Equal(5, symbols[0].Range!.Start.Line);

        Assert.Equal("OrderExtensions", symbols[1].Name);
        Assert.Equal(5, symbols[1].Kind);
        Assert.Equal("MyApp.Extensions", symbols[1].ContainerName);
        Assert.Equal("csharp:/metadata/projects/MyApp/assemblies/MyApp.Lib/symbols/OrderExtensions.cs", symbols[1].Uri);
        Assert.Null(symbols[1].Range);
        Assert.Null(symbols[1].Location);
        Assert.NotNull(symbols[1].RawDataJson);
        Assert.Contains("42", symbols[1].RawDataJson!, StringComparison.Ordinal);

        await client.StopAsync();
    }

    [Fact]
    public async Task LanguageServerPresets_RoslynDefaultsAndCSharpBackendSelection_RespectConfigurationAndSecurityPolicy()
    {
        // 1. Verify Roslyn preset default initializationOptions enable decompilation/metadata-as-source, inlay hints, background analysis, and CodeLens.
        Assert.NotNull(LanguageServerPresets.CSharpRoslyn.DefaultInitializationOptionsJson);
        using (var roslynInit = JsonDocument.Parse(LanguageServerPresets.CSharpRoslyn.DefaultInitializationOptionsJson!))
        {
            var root = roslynInit.RootElement;
            Assert.True(root.GetProperty("csharp|decompilation.dotnet_navigate_to_decompiled_sources").GetBoolean());
            Assert.True(root.GetProperty("csharp|metadata_as_source.enable_decompilation").GetBoolean());
            Assert.True(root.GetProperty("csharp|inlay_hints.csharp_enable_inlay_hints_for_implicit_variable_types").GetBoolean());
            Assert.True(root.GetProperty("csharp|inlay_hints.dotnet_enable_inlay_hints_for_parameters").GetBoolean());
            Assert.Equal("fullSolution", root.GetProperty("csharp|background_analysis.dotnet_analyzer_diagnostics_scope").GetString());
            Assert.True(root.GetProperty("csharp|code_lens.dotnet_enable_references_code_lens").GetBoolean());
        }

        Assert.True(LanguageServerPresets.TryGetRoslynDefaultSetting("csharp|code_lens.dotnet_enable_references_code_lens", out var codeLensSetting));
        Assert.True(codeLensSetting.GetBoolean());

        var wsDir = Path.Combine(tempRoot.FullName, "cs-workspace");
        var toolsDir = Path.Combine(tempRoot.FullName, "cs-tools");
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(Path.Combine(wsDir, ".vscode"));
        Directory.CreateDirectory(toolsDir);

        var roslynExe = Path.Combine(toolsDir, "Microsoft.CodeAnalysis.LanguageServer");
        var csharpLsExe = Path.Combine(toolsDir, "csharp-ls");
        var customExe = Path.Combine(toolsDir, "my-custom-csharp-lsp");
        var evilRepoExe = Path.Combine(wsDir, "evil-csharp-lsp");
        File.WriteAllText(roslynExe, "bin");
        File.WriteAllText(csharpLsExe, "bin");
        File.WriteAllText(customExe, "bin");
        File.WriteAllText(evilRepoExe, "evil");

        // Verify Roslyn user settings example includes initializationOptions and round-trips through parser.
        var roslynExample = LanguageServerPresets.BuildUserSettingsExampleJson(
            LanguageServerPresets.CSharpRoslyn,
            roslynExe,
            [wsDir]);
        using (var exDoc = JsonDocument.Parse(roslynExample))
        {
            var parsedEx = LanguageServerConfigParser.ParseElement(
                exDoc.RootElement.GetProperty(LanguageServerConfigKeys.LanguageServers),
                [wsDir]);
            Assert.Empty(parsedEx.Diagnostics);
            var exDef = Assert.Single(parsedEx.Definitions);
            Assert.Equal("roslyn", exDef.Id);
            Assert.NotNull(exDef.InitializationOptionsJson);
            Assert.Contains("csharp|inlay_hints.", exDef.InitializationOptionsJson!, StringComparison.Ordinal);
        }

        // Helper to build a ConfigurationSnapshot with user + optional workspace settings.
        async Task<ConfigurationSnapshot> LoadSnapshotAsync(string name, string userJson, string? workspaceJson = null)
        {
            var profileDir = Path.Combine(tempRoot.FullName, "profile-" + name);
            var localWs = Path.Combine(tempRoot.FullName, "ws-" + name);
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(Path.Combine(localWs, ".vscode"));
            File.WriteAllText(Path.Combine(profileDir, "settings.json"), userJson, new UTF8Encoding(false));
            if (workspaceJson is not null)
                File.WriteAllText(Path.Combine(localWs, ".vscode", "settings.json"), workspaceJson, new UTF8Encoding(false));

            await using var cfg = new ConfigurationService(new ConfigurationServiceOptions
            {
                ProfileDirectory = profileDir,
                WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(localWs),
                IsWorkspaceTrusted = true,
            });
            cfg.RegisterDefinitions(
                "builtin.languageServices",
                0,
                [
                    LanguageServerConfigParser.CreateSettingDefinition(),
                    LanguageServerConfigParser.CreateCSharpServerBackendSettingDefinition(),
                    LanguageServerConfigParser.CreateCSharpServerPathSettingDefinition(),
                ]);
            return await cfg.LoadAsync(startWatching: false);
        }

        // 2. backend = "roslyn" selects Roslyn over csharp-ls.
        var roslynSnap = await LoadSnapshotAsync("roslyn", $$"""
            {
              "awacode.csharp.server.backend": "roslyn",
              "awacode.languageServers": {
                "csharp-ls": {
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(csharpLsExe)}},
                  "args": [],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                },
                "roslyn": {
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(roslynExe)}},
                  "args": ["--stdio"],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                }
              }
            }
            """);
        var roslynPresetRes = LanguageServerPresets.ResolveCSharpBackend(roslynSnap, [wsDir]);
        Assert.Equal(CSharpLanguageServerBackend.Roslyn, roslynPresetRes.Backend);
        Assert.Same(LanguageServerPresets.CSharpRoslyn, roslynPresetRes.PrimaryPreset);
        var roslynParsed = LanguageServerConfigParser.ParseFromConfiguration(roslynSnap, [wsDir]);
        var roslynPrimary = LanguageServerConfigParser.ResolvePrimaryServer(roslynParsed.Definitions, "csharp", wsDir, isWorkspaceTrusted: true);
        Assert.NotNull(roslynPrimary);
        Assert.Equal("roslyn", roslynPrimary!.Id);

        // 3. backend = "csharp-ls" selects csharp-ls over Roslyn.
        var csharpLsSnap = await LoadSnapshotAsync("csharpls", $$"""
            {
              "awacode.csharp.server.backend": "csharp-ls",
              "awacode.languageServers": {
                "roslyn": {
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(roslynExe)}},
                  "args": ["--stdio"],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                },
                "csharp-ls": {
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(csharpLsExe)}},
                  "args": [],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                }
              }
            }
            """);
        var csharpLsPresetRes = LanguageServerPresets.ResolveCSharpBackend(csharpLsSnap, [wsDir]);
        Assert.Equal(CSharpLanguageServerBackend.CSharpLs, csharpLsPresetRes.Backend);
        Assert.Same(LanguageServerPresets.CSharpLs, csharpLsPresetRes.PrimaryPreset);
        var csharpLsParsed = LanguageServerConfigParser.ParseFromConfiguration(csharpLsSnap, [wsDir]);
        var csharpLsPrimary = LanguageServerConfigParser.ResolvePrimaryServer(csharpLsParsed.Definitions, "csharp", wsDir, isWorkspaceTrusted: true);
        Assert.NotNull(csharpLsPrimary);
        Assert.Equal("csharp-ls", csharpLsPrimary!.Id);

        // 4. backend = "custom" with valid user-layer awacode.csharp.server.path synthesizes custom server with Roslyn init options.
        var customSnap = await LoadSnapshotAsync("custom", $$"""
            {
              "awacode.csharp.server.backend": "custom",
              "awacode.csharp.server.path": {{JsonSerializer.Serialize(customExe)}}
            }
            """);
        var customPresetRes = LanguageServerPresets.ResolveCSharpBackend(customSnap, [wsDir]);
        Assert.Equal(CSharpLanguageServerBackend.Custom, customPresetRes.Backend);
        Assert.NotNull(customPresetRes.PrimaryPreset);
        Assert.Equal("csharp-custom", customPresetRes.PrimaryPreset!.Id);
        Assert.Equal(Path.GetFullPath(customExe), customPresetRes.CustomServerPath);
        var customParsed = LanguageServerConfigParser.ParseFromConfiguration(customSnap, [wsDir]);
        Assert.Empty(customParsed.Diagnostics);
        var customPrimary = LanguageServerConfigParser.ResolvePrimaryServer(customParsed.Definitions, "csharp", wsDir, isWorkspaceTrusted: true);
        Assert.NotNull(customPrimary);
        Assert.Equal("csharp-custom", customPrimary!.Id);
        Assert.Equal(Path.GetFullPath(customExe), customPrimary.Command);

        // 5. Security invariant: workspace-layer awacode.csharp.server.path is IGNORED; repo-local path is REJECTED.
        var wsHijackSnap = await LoadSnapshotAsync(
            "hijack",
            """{ "awacode.csharp.server.backend": "custom" }""",
            workspaceJson: $$"""{ "awacode.csharp.server.path": {{JsonSerializer.Serialize(customExe)}} }""");
        var hijackRes = LanguageServerPresets.ResolveCSharpBackend(wsHijackSnap, [wsDir]);
        Assert.Null(hijackRes.PrimaryPreset);
        Assert.Equal(LanguageServerConfigRejectionReason.MissingCommand, hijackRes.CustomPathRejectionReason);

        var repoBinSnap = await LoadSnapshotAsync("repobin", $$"""
            {
              "awacode.csharp.server.backend": "custom",
              "awacode.csharp.server.path": {{JsonSerializer.Serialize(evilRepoExe)}}
            }
            """);
        var repoBinRes = LanguageServerPresets.ResolveCSharpBackend(repoBinSnap, [wsDir]);
        Assert.Null(repoBinRes.PrimaryPreset);
        Assert.Equal(LanguageServerConfigRejectionReason.CommandInsideWorkspaceRepository, repoBinRes.CustomPathRejectionReason);
    }

    [Fact]
    public async Task WorkspaceLanguageServiceManager_RoutesInlayHintsCodeLensWorkspaceSymbolsAndMetadata_AndCleansUpTempStoreOnDispose()
    {
        var profileDir = Path.Combine(tempRoot.FullName, "mgr-profile");
        var wsDir = Path.Combine(tempRoot.FullName, "mgr-ws");
        var toolsDir = Path.Combine(tempRoot.FullName, "mgr-tools");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(toolsDir);

        var roslynExe = Path.Combine(toolsDir, "Microsoft.CodeAnalysis.LanguageServer");
        var programPath = Path.Combine(wsDir, "Program.cs");
        File.WriteAllText(roslynExe, "bin");
        File.WriteAllText(programPath, "var s = string.Empty;\n");

        File.WriteAllText(Path.Combine(profileDir, "settings.json"), $$"""
            {
              "awacode.csharp.enableCodeLensReferences": false,
              "awacode.languageServers": {
                "roslyn": {
                  "enabled": true,
                  "languages": ["csharp"],
                  "command": {{JsonSerializer.Serialize(roslynExe)}},
                  "args": ["--stdio"],
                  "allowedRoots": [{{JsonSerializer.Serialize(wsDir)}}]
                }
              }
            }
            """, new UTF8Encoding(false));

        await using var config = new ConfigurationService(new ConfigurationServiceOptions
        {
            ProfileDirectory = profileDir,
            WorkspaceTarget = new SingleFolderWorkspaceConfigurationTarget(wsDir),
            IsWorkspaceTrusted = true,
        });
        config.RegisterDefinitions("builtin.languageServices", 0, [LanguageServerConfigParser.CreateSettingDefinition()]);
        var snapshot = await config.LoadAsync(startWatching: false);

        var metadataUri = "csharp:/metadata/projects/MgrDemo/assemblies/System.Runtime/symbols/System.Console.cs";
        var transport = new PipeLspTransport(server =>
        {
            server.OnRequest("textDocument/inlayHint", _ => new JsonArray
            {
                new JsonObject
                {
                    ["position"] = new JsonObject { ["line"] = 0, ["character"] = 4 },
                    ["label"] = ": string",
                    ["kind"] = 1,
                    ["paddingRight"] = true,
                },
            });
            server.OnRequest("textDocument/codeLens", _ => new JsonArray
            {
                new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 },
                        ["end"] = new JsonObject { ["line"] = 0, ["character"] = 5 },
                    },
                    ["data"] = new JsonObject { ["id"] = "lens-1" },
                },
            });
            server.OnRequest("codeLens/resolve", parameters => new JsonObject
            {
                ["range"] = JsonNode.Parse(parameters.GetProperty("range").GetRawText()),
                ["command"] = new JsonObject
                {
                    ["title"] = "2 references",
                    ["command"] = "awacode.showReferences",
                },
                ["data"] = JsonNode.Parse(parameters.GetProperty("data").GetRawText()),
            });
            server.OnRequest("workspace/symbol", _ => new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "Program",
                    ["kind"] = 5,
                    ["location"] = new JsonObject
                    {
                        ["uri"] = new Uri(programPath).AbsoluteUri,
                        ["range"] = new JsonObject
                        {
                            ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 },
                            ["end"] = new JsonObject { ["line"] = 0, ["character"] = 7 },
                        },
                    },
                },
            });
            server.OnRequest("textDocument/definition", _ => new JsonObject
            {
                ["uri"] = metadataUri,
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = 2, ["character"] = 24 },
                    ["end"] = new JsonObject { ["line"] = 2, ["character"] = 31 },
                },
            });
            server.OnRequest("csharp/metadata", _ => new JsonObject
            {
                ["projectName"] = "MgrDemo",
                ["assemblyName"] = "System.Runtime",
                ["symbolName"] = "System.Console",
                ["source"] = "namespace System\n{\n    public static class Console {}\n}\n",
            });
        });

        var documents = new Documents(new LocalTextFiles());
        var docRegistry = new DocumentSessionRegistry(documents);
        var docUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(programPath));
        using var lease = await docRegistry.OpenLeaseAsync(docUri, DocumentLeaseKind.View);
        var openSession = lease.Session;
        Assert.Equal("csharp", openSession.Buffer.LanguageId);

        var manager = new WorkspaceLanguageServiceManager(
            getConfigSnapshot: () => snapshot,
            getOpenSessions: () => [openSession],
            getFallbackWorkspaceRoot: () => wsDir,
            uiDispatcher: null,
            diagnosticSink: NullDiagnosticSink.Instance,
            scopeId: "mgr-meta-test",
            transport: transport);

        var storeDir = manager.MetadataSourceStore.SessionDirectory;
        try
        {
            manager.Start(workspaceEpoch: 1);
            Assert.True(await manager.WaitForServerReadyAsync("roslyn", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await manager.WaitForDocumentBoundAsync(docUri, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

            // Verify Roslyn default initializationOptions were sent automatically when user omitted them.
            var activeServer = transport.LatestServer!;
            Assert.True(activeServer.InitializeParams.TryGetProperty("initializationOptions", out var initOpts));
            Assert.True(initOpts.GetProperty("csharp|inlay_hints.dotnet_enable_inlay_hints_for_parameters").GetBoolean());
            Assert.True(initOpts.GetProperty("csharp|code_lens.dotnet_enable_references_code_lens").GetBoolean());

            // Verify ResolveServerConfiguration harmonizes awacode.csharp.enableCodeLensReferences=false AND falls back to Roslyn defaults.
            var def = LanguageServerConfigParser.ParseFromConfiguration(snapshot, [wsDir]).Definitions.Single();
            var overriddenCodeLens = manager.ResolveServerConfiguration(def, "csharp|code_lens.dotnet_enable_references_code_lens", null);
            Assert.NotNull(overriddenCodeLens);
            Assert.False(overriddenCodeLens!.Value.GetBoolean());
            var defaultDecompile = manager.ResolveServerConfiguration(def, "csharp|metadata_as_source.enable_decompilation", null);
            Assert.NotNull(defaultDecompile);
            Assert.True(defaultDecompile!.Value.GetBoolean());

            // Inlay hints
            var hints = await manager.RequestInlayHintsAsync(programPath, new LspRange(new LspPosition(0, 0), new LspPosition(5, 0)));
            var hint = Assert.Single(hints);
            Assert.Equal(": string", hint.Label);
            Assert.Equal(1, hint.Kind);

            // CodeLens + resolve
            var lenses = await manager.RequestCodeLensesAsync(programPath);
            var rawLens = Assert.Single(lenses);
            Assert.Contains("lens-1", rawLens.RawDataJson!, StringComparison.Ordinal);
            var resolvedLens = await manager.ResolveCodeLensAsync(programPath, rawLens);
            Assert.NotNull(resolvedLens);
            Assert.Equal("2 references", resolvedLens!.Command!.Title);

            // Workspace symbols
            var symbols = await manager.RequestWorkspaceSymbolsAsync("Prog");
            var symbol = Assert.Single(symbols);
            Assert.Equal("Program", symbol.Name);

            // Metadata Go-to-Definition resolution (explicit API + automatic RequestDefinitionAsync materialization)
            var resolvedMetaPath = await manager.ResolveMetadataDefinitionAsync(programPath, metadataUri);
            Assert.NotNull(resolvedMetaPath);
            Assert.True(File.Exists(resolvedMetaPath));
            Assert.Equal("System.Console.cs", Path.GetFileName(resolvedMetaPath));
            Assert.Contains("// [from metadata] Assembly: System.Runtime, Symbol: System.Console", await File.ReadAllTextAsync(resolvedMetaPath!));
            Assert.True(Directory.Exists(storeDir));

            var definitions = await manager.RequestDefinitionAsync(openSession, 1, 10);
            var defTarget = Assert.Single(definitions);
            Assert.True(defTarget.TargetUri.IsFile);
            Assert.Equal(Path.GetFullPath(resolvedMetaPath!), Path.GetFullPath(defTarget.TargetUri.LocalPath));
            Assert.Equal(4, defTarget.StartLineNumber); // 0-based line 2 -> 1-based line 3 + 1 prepended header line = 4
        }
        finally
        {
            await manager.DisposeAsync();
        }

        // Manager disposal must delete the metadata session directory completely (zero leaked temp files).
        Assert.False(Directory.Exists(storeDir));
    }

    public void Dispose()
    {
        try { tempRoot.Delete(recursive: true); }
        catch { }
    }

    private sealed class PipeLspTransport(Action<PipeLspServer> configure) : ILanguageServerTransport
    {
        public PipeLspServer? LatestServer { get; private set; }

        public Task<LanguageServerTransportConnection> StartAsync(
            LanguageServerDefinition definition,
            string workingDirectory,
            CancellationToken cancellation = default)
        {
            var server = new PipeLspServer();
            configure(server);
            LatestServer = server;
            server.StartBackgroundLoop();

            var conn = new LanguageServerTransportConnection(
                input: server.ClientInputStream,
                output: server.ClientOutputStream,
                processId: 4242,
                disposeAsync: server.DisposeAsync);
            return Task.FromResult(conn);
        }
    }

    private sealed class PipeLspServer : IAsyncDisposable
    {
        private readonly Pipe clientToServer = new();
        private readonly Pipe serverToClient = new();
        private readonly Stream clientInput;
        private readonly Stream clientOutput;
        private readonly Stream serverInput;
        private readonly Stream serverOutput;
        private readonly ConcurrentDictionary<string, Func<JsonElement, JsonNode?>> requestHandlers = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource cts = new();
        private readonly Lock writeLock = new();
        private Task? readLoop;

        public PipeLspServer()
        {
            clientInput = serverToClient.Reader.AsStream();
            clientOutput = clientToServer.Writer.AsStream();
            serverInput = clientToServer.Reader.AsStream();
            serverOutput = serverToClient.Writer.AsStream();
        }

        public Stream ClientInputStream => clientInput;
        public Stream ClientOutputStream => clientOutput;
        public JsonElement InitializeParams { get; private set; }

        public void OnRequest(string method, Func<JsonElement, JsonNode?> handler) =>
            requestHandlers[method] = handler;

        public void StartBackgroundLoop()
        {
            readLoop ??= Task.Run(() => ReadLoopAsync(cts.Token));
        }

        public async Task StartClientAsync(LanguageClient client, CancellationToken ct = default)
        {
            StartBackgroundLoop();
            await client.StartAsync(clientInput, clientOutput, ct).ConfigureAwait(false);
        }

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var body = await ReadFrameAsync(serverInput, ct).ConfigureAwait(false);
                    if (body is null)
                        break;

                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                        continue;

                    var method = methodProp.GetString()!;
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var idClone = hasId ? idEl.Clone() : default;
                    var paramsClone = root.TryGetProperty("params", out var paramsEl) ? paramsEl.Clone() : default;

                    HandleMessage(method, hasId, idClone, paramsClone);
                }
            }
            catch
            {
            }
        }

        private void HandleMessage(string method, bool hasId, JsonElement id, JsonElement parameters)
        {
            if (method == "initialize")
            {
                InitializeParams = parameters;
                SendResult(id, new JsonObject
                {
                    ["serverInfo"] = new JsonObject { ["name"] = "mock-roslyn", ["version"] = "1.0.0" },
                    ["capabilities"] = new JsonObject
                    {
                        ["textDocumentSync"] = new JsonObject
                        {
                            ["openClose"] = true,
                            ["change"] = 2,
                        },
                        ["definitionProvider"] = true,
                        ["inlayHintProvider"] = true,
                        ["codeLensProvider"] = new JsonObject { ["resolveProvider"] = true },
                        ["workspaceSymbolProvider"] = true,
                    },
                });
                return;
            }

            if (method == "shutdown")
            {
                SendResult(id, null);
                return;
            }

            if (method == "exit")
            {
                cts.Cancel();
                return;
            }

            if (!hasId)
                return;

            if (requestHandlers.TryGetValue(method, out var handler))
            {
                var result = handler(parameters);
                SendResult(id, result);
            }
            else
            {
                SendError(id, -32601, $"Method not found: {method}");
            }
        }

        private void SendResult(JsonElement id, JsonNode? result)
        {
            var frame = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = result,
            };
            SendFrame(frame);
        }

        private void SendError(JsonElement id, int code, string message)
        {
            var frame = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = message,
                },
            };
            SendFrame(frame);
        }

        private void SendFrame(JsonObject payload)
        {
            var body = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            lock (writeLock)
            {
                try
                {
                    serverOutput.Write(header);
                    serverOutput.Write(body);
                    serverOutput.Flush();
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
            try { await clientToServer.Writer.CompleteAsync().ConfigureAwait(false); } catch { }
            try { await serverToClient.Writer.CompleteAsync().ConfigureAwait(false); } catch { }
            if (readLoop is not null)
            {
                try { await readLoop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
    }
}
