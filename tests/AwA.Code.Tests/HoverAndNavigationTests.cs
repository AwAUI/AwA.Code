using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Core.LanguageServices;
using AwA.Code.Desktop;
using AwA.Code.Desktop.LanguageFeatures;
using AwA.Code.Desktop.LanguageServices;
using AwAUI.Threading;
using AwAUI.UI;
using EditorTextRange = AwA.Arc.Editor.TextRange;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class HoverAndNavigationTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-hover-nav-");

    [Fact]
    public async Task LanguageClient_TypeDefinitionImplementationDeclaration_ParseLocationAndLocationLink_ReflectionFree()
    {
        await using var server = new PipeLspServer();
        var targetFileUri = new Uri(Path.Combine(tempRoot.FullName, "Target.cs")).AbsoluteUri;
        var metadataUri = "csharp:/metadata/projects/Demo/assemblies/System.Runtime/symbols/System.IDisposable.cs";

        server.OnRequest("textDocument/typeDefinition", parameters =>
        {
            AssertPositionRequest(parameters, expectedLine: 4, expectedChar: 12);
            // Return LocationLink[] including a Roslyn metadata URI.
            return new JsonArray
            {
                new JsonObject
                {
                    ["originSelectionRange"] = RangeNode(4, 10, 4, 16),
                    ["targetUri"] = targetFileUri,
                    ["targetRange"] = RangeNode(10, 0, 18, 1),
                    ["targetSelectionRange"] = RangeNode(10, 17, 10, 39),
                },
                new JsonObject
                {
                    ["targetUri"] = metadataUri,
                    ["targetRange"] = RangeNode(2, 0, 6, 1),
                    ["targetSelectionRange"] = RangeNode(2, 21, 2, 32),
                },
            };
        });

        server.OnRequest("textDocument/implementation", parameters =>
        {
            AssertPositionRequest(parameters, expectedLine: 7, expectedChar: 18);
            // Return Location[].
            return new JsonArray
            {
                new JsonObject
                {
                    ["uri"] = targetFileUri,
                    ["range"] = RangeNode(22, 13, 22, 35),
                },
            };
        });

        server.OnRequest("textDocument/declaration", parameters =>
        {
            AssertPositionRequest(parameters, expectedLine: 1, expectedChar: 5);
            // Return a single Location object (not wrapped in an array).
            return new JsonObject
            {
                ["uri"] = targetFileUri,
                ["range"] = RangeNode(0, 4, 0, 16),
            };
        });

        server.OnRequest("textDocument/definition", parameters =>
        {
            AssertPositionRequest(parameters, expectedLine: 2, expectedChar: 8);
            return new JsonObject
            {
                ["targetUri"] = targetFileUri,
                ["targetRange"] = RangeNode(5, 0, 8, 1),
                ["targetSelectionRange"] = RangeNode(5, 12, 5, 20),
            };
        });

        server.OnRequest("textDocument/references", parameters =>
        {
            AssertPositionRequest(parameters, expectedLine: 3, expectedChar: 6);
            Assert.True(parameters.TryGetProperty("context", out var ctx));
            Assert.True(ctx.GetProperty("includeDeclaration").GetBoolean());
            return new JsonArray
            {
                new JsonObject { ["uri"] = targetFileUri, ["range"] = RangeNode(3, 6, 3, 12) },
                new JsonObject { ["uri"] = targetFileUri, ["range"] = RangeNode(9, 4, 9, 10) },
            };
        });

        server.OnRequest("textDocument/hover", parameters =>
        {
            AssertPositionRequest(parameters, expectedLine: 4, expectedChar: 12);
            return new JsonObject
            {
                ["contents"] = new JsonObject
                {
                    ["kind"] = "markdown",
                    ["value"] = "```csharp\ninterface IGalleryAssemblyLoader\n```\nLoads gallery assemblies.",
                },
                ["range"] = RangeNode(4, 10, 4, 16),
            };
        });

        await using var client = new LanguageClient(new LanguageClientOptions
        {
            Name = "nav-lsp-test",
            RootUri = new Uri(tempRoot.FullName),
        });
        await server.StartClientAsync(client);

        Assert.True(client.SupportsTypeDefinition);
        Assert.True(client.SupportsImplementation);
        Assert.True(client.SupportsDeclaration);

        var sourceUri = new Uri(Path.Combine(tempRoot.FullName, "Caller.cs")).AbsoluteUri;

        var typeDefs = await client.RequestTypeDefinitionAsync(sourceUri, new LspPosition(4, 12));
        Assert.Equal(2, typeDefs.Count);
        Assert.Equal(targetFileUri, typeDefs[0].Uri);
        Assert.Equal(10, typeDefs[0].Range.Start.Line);
        Assert.Equal(17, typeDefs[0].Range.Start.Character);
        Assert.Equal(39, typeDefs[0].Range.End.Character);
        Assert.Equal(metadataUri, typeDefs[1].Uri);
        Assert.True(typeDefs[1].IsMetadataUri);
        Assert.Equal(2, typeDefs[1].Range.Start.Line);
        Assert.Equal(21, typeDefs[1].Range.Start.Character);

        var impls = await client.RequestImplementationAsync(sourceUri, new LspPosition(7, 18));
        var impl = Assert.Single(impls);
        Assert.Equal(targetFileUri, impl.Uri);
        Assert.Equal(22, impl.Range.Start.Line);
        Assert.Equal(13, impl.Range.Start.Character);

        var decls = await client.RequestDeclarationAsync(sourceUri, new LspPosition(1, 5));
        var decl = Assert.Single(decls);
        Assert.Equal(targetFileUri, decl.Uri);
        Assert.Equal(0, decl.Range.Start.Line);
        Assert.Equal(4, decl.Range.Start.Character);

        var defs = await client.RequestDefinitionAsync(sourceUri, new LspPosition(2, 8));
        var def = Assert.Single(defs);
        Assert.Equal(5, def.Range.Start.Line);
        Assert.Equal(12, def.Range.Start.Character);

        var refs = await client.RequestReferencesAsync(sourceUri, new LspPosition(3, 6), includeDeclaration: true);
        Assert.Equal(2, refs.Count);

        var hover = await client.RequestHoverAsync(sourceUri, new LspPosition(4, 12));
        Assert.NotNull(hover);
        Assert.Contains("IGalleryAssemblyLoader", hover!.Contents[0], StringComparison.Ordinal);
        Assert.Equal(5, hover.StartLineNumber); // 0-based line 4 -> 1-based line 5
        Assert.Equal(11, hover.StartColumn);    // 0-based char 10 -> 1-based col 11

        await client.StopAsync();
    }

    [Fact]
    public async Task WorkspaceHoverProvider_OfflineRichMarkdownForCSharpTypeScriptPythonAndKeywords_AndPrefersLsp()
    {
        var wsDir = CreateSubdir("hover-multi");

        var csFile = Path.Combine(wsDir, "GalleryModules.cs");
        var csText = """
            namespace Demo;

            /// <summary>
            /// Loads <see cref="GalleryModule"/> assemblies for the gallery host.
            /// </summary>
            /// <param name="moduleName">Target module identifier.</param>
            /// <returns>The loaded module descriptor.</returns>
            [Obsolete("Use v2")]
            public interface IGalleryAssemblyLoader
            {
                GalleryModule LoadModule(string moduleName);
            }

            public sealed class Runner
            {
                public void Run(IGalleryAssemblyLoader loader)
                {
                    _ = loader.LoadModule("core");
                }
            }
            """;
        await File.WriteAllTextAsync(csFile, csText, new UTF8Encoding(false));

        var tsFile = Path.Combine(wsDir, "greeter.ts");
        var tsText = """
            /**
             * Formats a greeting message for the active user.
             * @param name Display name of the user.
             * @returns Formatted greeting string.
             */
            export function formatGreeting(name: string): string {
              return `Hello, ${name}`;
            }

            const msg = formatGreeting("AwA");
            """;
        await File.WriteAllTextAsync(tsFile, tsText, new UTF8Encoding(false));

        var pyFile = Path.Combine(wsDir, "calc.py");
        var pyText = """"
            def compute_score(weight: int) -> int:
                """Computes the weighted relevance score for a candidate symbol."""
                return weight * 2

            result = compute_score(21)
            """";
        await File.WriteAllTextAsync(pyFile, pyText, new UTF8Encoding(false));

        var offlineHost = new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
        };
        var hoverProvider = new WorkspaceHoverProvider(offlineHost);

        // 1. C# offline hover on IGalleryAssemblyLoader usage -> signature + XML doc summary/param/returns + file location.
        using (var csDoc = new EditorDocument(new Uri(csFile), csText, "csharp"))
        {
            var pos = FindSymbolPosition(csText, "IGalleryAssemblyLoader", occurrence: 2);
            var result = await hoverProvider.ProvideHoverAsync(csDoc, pos);
            Assert.NotNull(result);
            Assert.False(result!.IsFromLsp);
            Assert.Contains("```csharp", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("public interface IGalleryAssemblyLoader", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("Loads `GalleryModule` assemblies for the gallery host.", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("`moduleName`", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("GalleryModules.cs:9", result.Markdown, StringComparison.Ordinal);

            // Built-in keyword hint ("public" / "void")
            var kwPos = FindSymbolPosition(csText, "public", occurrence: 1);
            var kwHover = await hoverProvider.ProvideHoverAsync(csDoc, kwPos);
            Assert.NotNull(kwHover);
            Assert.Contains("public", kwHover!.Markdown, StringComparison.Ordinal);
        }

        // 2. TypeScript offline hover -> JSDoc + signature + file location.
        using (var tsDoc = new EditorDocument(new Uri(tsFile), tsText, "typescript"))
        {
            var pos = FindSymbolPosition(tsText, "formatGreeting", occurrence: 2);
            var result = await hoverProvider.ProvideHoverAsync(tsDoc, pos);
            Assert.NotNull(result);
            Assert.False(result!.IsFromLsp);
            Assert.Contains("```typescript", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("export function formatGreeting(name: string): string", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("Formats a greeting message for the active user.", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("greeter.ts:6", result.Markdown, StringComparison.Ordinal);
        }

        // 3. Python offline hover -> docstring + def signature + file location.
        using (var pyDoc = new EditorDocument(new Uri(pyFile), pyText, "python"))
        {
            var pos = FindSymbolPosition(pyText, "compute_score", occurrence: 2);
            var result = await hoverProvider.ProvideHoverAsync(pyDoc, pos);
            Assert.NotNull(result);
            Assert.False(result!.IsFromLsp);
            Assert.Contains("```python", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("def compute_score(weight: int) -> int:", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("Computes the weighted relevance score", result.Markdown, StringComparison.Ordinal);
            Assert.Contains("calc.py:1", result.Markdown, StringComparison.Ordinal);
        }

        // 4. Real LSP hover takes precedence over offline fallback!
        var lspHost = new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
            RequestLspHoverAsync = (uri, line, col, ct) => Task.FromResult<LanguageClientHover?>(
                new LanguageClientHover(
                    ["```csharp\n(interface) Demo.IGalleryAssemblyLoader [from Roslyn LSP]\n```"],
                    line,
                    col,
                    line,
                    col + 22)),
        };
        var lspHoverProvider = new WorkspaceHoverProvider(lspHost);
        using (var csDoc = new EditorDocument(new Uri(csFile), csText, "csharp"))
        {
            var pos = FindSymbolPosition(csText, "IGalleryAssemblyLoader", occurrence: 2);
            var result = await lspHoverProvider.ProvideHoverAsync(csDoc, pos);
            Assert.NotNull(result);
            Assert.True(result!.IsFromLsp);
            Assert.Contains("[from Roslyn LSP]", result.Markdown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task WorkspaceDefinitionProvider_ResolvesSameFileAndCrossFile_CSharpTypeScriptPython()
    {
        var wsDir = CreateSubdir("def-multi");

        // C# cross-file
        var csDeclFile = Path.Combine(wsDir, "Contracts.cs");
        var csDeclText = """
            namespace Demo;

            public sealed record GalleryWidget(string Title);
            """;
        var csCallerFile = Path.Combine(wsDir, "Consumer.cs");
        var csCallerText = """
            namespace Demo;

            public sealed class Consumer
            {
                private readonly GalleryWidget widget = new("Home");

                public string ReadTitle() => Helper(widget);

                private static string Helper(GalleryWidget w) => w.Title;
            }
            """;
        await File.WriteAllTextAsync(csDeclFile, csDeclText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(csCallerFile, csCallerText, new UTF8Encoding(false));

        // TypeScript cross-file
        var tsDeclFile = Path.Combine(wsDir, "models.ts");
        var tsDeclText = "export interface WorkspaceCard {\n  id: string;\n}\n";
        var tsCallerFile = Path.Combine(wsDir, "app.ts");
        var tsCallerText = "import { WorkspaceCard } from './models';\nexport const renderCard = (card: WorkspaceCard) => card.id;\n";
        await File.WriteAllTextAsync(tsDeclFile, tsDeclText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(tsCallerFile, tsCallerText, new UTF8Encoding(false));

        // Python cross-file
        var pyDeclFile = Path.Combine(wsDir, "engine.py");
        var pyDeclText = "class SearchEngine:\n    pass\n";
        var pyCallerFile = Path.Combine(wsDir, "main.py");
        var pyCallerText = "from engine import SearchEngine\n\ninst = SearchEngine()\n";
        await File.WriteAllTextAsync(pyDeclFile, pyDeclText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(pyCallerFile, pyCallerText, new UTF8Encoding(false));

        var defProvider = new WorkspaceDefinitionProvider(new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
        });

        // C# same-file Helper & cross-file GalleryWidget
        using (var csDoc = new EditorDocument(new Uri(csCallerFile), csCallerText, "csharp"))
        {
            var helperLinks = await defProvider.ProvideDefinitionAsync(csDoc, FindSymbolPosition(csCallerText, "Helper", occurrence: 1));
            var helperLink = Assert.Single(helperLinks);
            Assert.Equal(Path.GetFullPath(csCallerFile), Path.GetFullPath(helperLink.TargetUri.LocalPath));
            Assert.Equal(9, helperLink.TargetSelectionRange.StartLineNumber);

            var widgetLinks = await defProvider.ProvideDefinitionAsync(csDoc, FindSymbolPosition(csCallerText, "GalleryWidget", occurrence: 1));
            var widgetLink = Assert.Single(widgetLinks);
            Assert.Equal(Path.GetFullPath(csDeclFile), Path.GetFullPath(widgetLink.TargetUri.LocalPath));
            Assert.Equal(3, widgetLink.TargetSelectionRange.StartLineNumber);
        }

        // TypeScript cross-file WorkspaceCard
        using (var tsDoc = new EditorDocument(new Uri(tsCallerFile), tsCallerText, "typescript"))
        {
            var links = await defProvider.ProvideDefinitionAsync(tsDoc, FindSymbolPosition(tsCallerText, "WorkspaceCard", occurrence: 2));
            var link = Assert.Single(links);
            Assert.Equal(Path.GetFullPath(tsDeclFile), Path.GetFullPath(link.TargetUri.LocalPath));
            Assert.Equal(1, link.TargetSelectionRange.StartLineNumber);
        }

        // Python cross-file SearchEngine
        using (var pyDoc = new EditorDocument(new Uri(pyCallerFile), pyCallerText, "python"))
        {
            var links = await defProvider.ProvideDefinitionAsync(pyDoc, FindSymbolPosition(pyCallerText, "SearchEngine", occurrence: 2));
            var link = Assert.Single(links);
            Assert.Equal(Path.GetFullPath(pyDeclFile), Path.GetFullPath(link.TargetUri.LocalPath));
            Assert.Equal(1, link.TargetSelectionRange.StartLineNumber);
        }
    }

    [Fact]
    public async Task WorkspaceTypeDefinitionProvider_ResolvesDeclaredParameterFieldAndVarNewTypes()
    {
        var wsDir = CreateSubdir("typedef-test");
        var ifaceFile = Path.Combine(wsDir, "IGalleryAssemblyLoader.cs");
        var ifaceText = """
            namespace Demo;

            public interface IGalleryAssemblyLoader
            {
                void LoadAll();
            }

            public sealed class GalleryCatalog
            {
                public int Count => 1;
            }
            """;
        var callerFile = Path.Combine(wsDir, "Bootstrap.cs");
        var callerText = """
            namespace Demo;

            public sealed class Bootstrap
            {
                private readonly IGalleryAssemblyLoader _loader;

                public Bootstrap(IGalleryAssemblyLoader loader)
                {
                    _loader = loader;
                    var catalog = new GalleryCatalog();
                    _ = catalog.Count;
                    loader.LoadAll();
                }
            }
            """;
        await File.WriteAllTextAsync(ifaceFile, ifaceText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(callerFile, callerText, new UTF8Encoding(false));

        var typeDefProvider = new WorkspaceTypeDefinitionProvider(new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
        });

        using var callerDoc = new EditorDocument(new Uri(callerFile), callerText, "csharp");

        // 1. Cursor on parameter name `loader` in `loader.LoadAll()` -> jumps to `interface IGalleryAssemblyLoader`!
        var loaderUsagePos = FindSymbolPosition(callerText, "loader", occurrence: 3);
        var loaderTypeLinks = await typeDefProvider.ProvideTypeDefinitionAsync(callerDoc, loaderUsagePos);
        var loaderType = Assert.Single(loaderTypeLinks);
        Assert.Equal(Path.GetFullPath(ifaceFile), Path.GetFullPath(loaderType.TargetUri.LocalPath));
        Assert.Equal(3, loaderType.TargetSelectionRange.StartLineNumber);

        // 2. Cursor on field `_loader` -> jumps to `interface IGalleryAssemblyLoader`!
        var fieldPos = FindSymbolPosition(callerText, "_loader", occurrence: 2);
        var fieldTypeLinks = await typeDefProvider.ProvideTypeDefinitionAsync(callerDoc, fieldPos);
        var fieldType = Assert.Single(fieldTypeLinks);
        Assert.Equal(Path.GetFullPath(ifaceFile), Path.GetFullPath(fieldType.TargetUri.LocalPath));
        Assert.Equal(3, fieldType.TargetSelectionRange.StartLineNumber);

        // 3. Cursor on `var catalog = new GalleryCatalog()` usage -> jumps to `class GalleryCatalog`!
        var catalogPos = FindSymbolPosition(callerText, "catalog", occurrence: 2);
        var catalogLinks = await typeDefProvider.ProvideTypeDefinitionAsync(callerDoc, catalogPos);
        var catalogType = Assert.Single(catalogLinks);
        Assert.Equal(Path.GetFullPath(ifaceFile), Path.GetFullPath(catalogType.TargetUri.LocalPath));
        Assert.Equal(8, catalogType.TargetSelectionRange.StartLineNumber);
    }

    [Fact]
    public async Task WorkspaceImplementationProvider_ResolvesImplementingTypesAcrossCSharpTypeScriptAndPython()
    {
        var wsDir = CreateSubdir("impl-test");

        var csIfaceFile = Path.Combine(wsDir, "IBar.cs");
        var csIfaceText = "namespace Demo;\n\npublic interface IBar\n{\n    void Execute();\n}\n";
        var csImplFile = Path.Combine(wsDir, "Foo.cs");
        var csImplText = """
            namespace Demo;

            public sealed class Foo : IBar
            {
                public void Execute() { }
            }

            public readonly struct StructBar
                : IEquatable<StructBar>,
                  IBar
            {
                public void Execute() { }
                public bool Equals(StructBar other) => true;
            }
            """;
        await File.WriteAllTextAsync(csIfaceFile, csIfaceText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(csImplFile, csImplText, new UTF8Encoding(false));

        var tsIfaceFile = Path.Combine(wsDir, "store.ts");
        var tsIfaceText = "export interface CacheStore {\n  get(k: string): string | undefined;\n}\n";
        var tsImplFile = Path.Combine(wsDir, "memoryStore.ts");
        var tsImplText = "export class MemoryCacheStore implements CacheStore {\n  get(k: string) { return k; }\n}\n";
        await File.WriteAllTextAsync(tsIfaceFile, tsIfaceText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(tsImplFile, tsImplText, new UTF8Encoding(false));

        var pyBaseFile = Path.Combine(wsDir, "base_plugin.py");
        var pyBaseText = "class BasePlugin:\n    pass\n";
        var pyImplFile = Path.Combine(wsDir, "git_plugin.py");
        var pyImplText = "class GitPlugin(BasePlugin):\n    pass\n";
        await File.WriteAllTextAsync(pyBaseFile, pyBaseText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(pyImplFile, pyImplText, new UTF8Encoding(false));

        var implProvider = new WorkspaceImplementationProvider(new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
        });

        using (var csDoc = new EditorDocument(new Uri(csIfaceFile), csIfaceText, "csharp"))
        {
            var links = await implProvider.ProvideImplementationAsync(csDoc, FindSymbolPosition(csIfaceText, "IBar", occurrence: 1));
            Assert.Equal(2, links.Count);
            Assert.Contains(links, l => Path.GetFullPath(l.TargetUri.LocalPath) == Path.GetFullPath(csImplFile) && l.TargetSelectionRange.StartLineNumber == 3);
            Assert.Contains(links, l => Path.GetFullPath(l.TargetUri.LocalPath) == Path.GetFullPath(csImplFile) && l.TargetSelectionRange.StartLineNumber == 8);
        }

        using (var tsDoc = new EditorDocument(new Uri(tsIfaceFile), tsIfaceText, "typescript"))
        {
            var links = await implProvider.ProvideImplementationAsync(tsDoc, FindSymbolPosition(tsIfaceText, "CacheStore", occurrence: 1));
            var link = Assert.Single(links);
            Assert.Equal(Path.GetFullPath(tsImplFile), Path.GetFullPath(link.TargetUri.LocalPath));
            Assert.Equal(1, link.TargetSelectionRange.StartLineNumber);
        }

        using (var pyDoc = new EditorDocument(new Uri(pyBaseFile), pyBaseText, "python"))
        {
            var links = await implProvider.ProvideImplementationAsync(pyDoc, FindSymbolPosition(pyBaseText, "BasePlugin", occurrence: 1));
            var link = Assert.Single(links);
            Assert.Equal(Path.GetFullPath(pyImplFile), Path.GetFullPath(link.TargetUri.LocalPath));
            Assert.Equal(1, link.TargetSelectionRange.StartLineNumber);
        }
    }

    [Fact]
    public async Task WorkspaceDeclarationProvider_PrefersLspAndFallsBackToHeaderOrDefinition()
    {
        var wsDir = CreateSubdir("decl-test");
        var headerFile = Path.Combine(wsDir, "math_util.hpp");
        var headerText = "int compute_delta(int a, int b);\n";
        var sourceFile = Path.Combine(wsDir, "math_util.cpp");
        var sourceText = "#include \"math_util.hpp\"\n\nint compute_delta(int a, int b) {\n    return a - b;\n}\n\nint run() { return compute_delta(5, 2); }\n";
        await File.WriteAllTextAsync(headerFile, headerText, new UTF8Encoding(false));
        await File.WriteAllTextAsync(sourceFile, sourceText, new UTF8Encoding(false));

        var offlineHost = new WorkspaceLanguageQueryHost { GetWorkspaceRoot = () => wsDir };
        var defProvider = new WorkspaceDefinitionProvider(offlineHost);
        var declProvider = new WorkspaceDeclarationProvider(offlineHost, defProvider);

        using (var cppDoc = new EditorDocument(new Uri(sourceFile), sourceText, "cpp"))
        {
            var links = await declProvider.ProvideDeclarationAsync(cppDoc, FindSymbolPosition(sourceText, "compute_delta", occurrence: 2));
            Assert.NotEmpty(links);
            Assert.Equal(Path.GetFullPath(headerFile), Path.GetFullPath(links[0].TargetUri.LocalPath));
        }

        // LSP declaration takes priority when available.
        var lspDeclUri = new Uri(headerFile);
        var lspHost = new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
            RequestLspDeclarationAsync = (uri, line, col, ct) => Task.FromResult<IReadOnlyList<LanguageClientLocation>>(
                [new LanguageClientLocation(lspDeclUri, 1, 5, 1, 18)]),
        };
        var lspDeclProvider = new WorkspaceDeclarationProvider(lspHost, new WorkspaceDefinitionProvider(lspHost));
        using (var cppDoc = new EditorDocument(new Uri(sourceFile), sourceText, "cpp"))
        {
            var links = await lspDeclProvider.ProvideDeclarationAsync(cppDoc, FindSymbolPosition(sourceText, "compute_delta", occurrence: 2));
            var link = Assert.Single(links);
            Assert.True(link.IsFromLsp);
            Assert.Equal(lspDeclUri, link.TargetUri);
        }
    }

    [Fact]
    public async Task WorkspaceReferenceProvider_FindsCrossFileReferences_SkipsCommentsAndStrings_AndRespectsIncludeDeclaration()
    {
        var wsDir = CreateSubdir("refs-test");
        var fileA = Path.Combine(wsDir, "Service.cs");
        var textA = """
            namespace Demo;

            // ComputeHash mentioned in single-line comment must be ignored
            /* ComputeHash mentioned in block comment must be ignored */
            public sealed class HashService
            {
                public const string Label = "ComputeHash in string literal must be ignored";
                public const string Verbatim = @"ComputeHash in verbatim literal must be ignored";

                public int ComputeHash(string value) => value.Length;
            }
            """;
        var fileB = Path.Combine(wsDir, "Client.cs");
        var textB = """
            namespace Demo;

            public sealed class HashClient
            {
                public int Run(HashService svc)
                {
                    // Another comment with ComputeHash
                    var a = svc.ComputeHash("ComputeHash");
                    var b = svc.ComputeHash("ok");
                    return a + b;
                }
            }
            """;
        await File.WriteAllTextAsync(fileA, textA, new UTF8Encoding(false));
        await File.WriteAllTextAsync(fileB, textB, new UTF8Encoding(false));

        var refProvider = new WorkspaceReferenceProvider(new WorkspaceLanguageQueryHost
        {
            GetWorkspaceRoot = () => wsDir,
        });

        using var docA = new EditorDocument(new Uri(fileA), textA, "csharp");
        var declPos = FindSymbolPosition(textA, "ComputeHash", occurrence: 5); // declaration line 10

        var withDecl = await refProvider.ProvideReferencesAsync(docA, declPos, includeDeclaration: true);
        Assert.Equal(3, withDecl.Count);
        Assert.Contains(withDecl, r => Path.GetFullPath(r.TargetUri.LocalPath) == Path.GetFullPath(fileA) && r.StartLineNumber == 10);
        Assert.Contains(withDecl, r => Path.GetFullPath(r.TargetUri.LocalPath) == Path.GetFullPath(fileB) && r.StartLineNumber == 8);
        Assert.Contains(withDecl, r => Path.GetFullPath(r.TargetUri.LocalPath) == Path.GetFullPath(fileB) && r.StartLineNumber == 9);

        var withoutDecl = await refProvider.ProvideReferencesAsync(docA, declPos, includeDeclaration: false);
        Assert.Equal(2, withoutDecl.Count);
        Assert.All(withoutDecl, r => Assert.Equal(Path.GetFullPath(fileB), Path.GetFullPath(r.TargetUri.LocalPath)));
    }

    [Fact]
    public Task Workbench_NavigateToLocationTarget_AllLspNavEndpoints_MetadataJump_AndRegistrationHooks() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var profileDir = CreateSubdir("wb-profile");
            var wsDir = CreateSubdir("wb-ws");

            var callerPath = Path.Combine(wsDir, "Caller.cs");
            var targetPath = Path.Combine(wsDir, "Target.cs");
            var implPath = Path.Combine(wsDir, "Impl.cs");

            await File.WriteAllTextAsync(callerPath, """
                namespace Demo;

                public sealed class Caller
                {
                    public void Invoke(ITargetService svc)
                    {
                        svc.Execute();
                    }
                }
                """, new UTF8Encoding(false));

            await File.WriteAllTextAsync(targetPath, """
                namespace Demo;

                /// <summary>Core target contract.</summary>
                public interface ITargetService
                {
                    void Execute();
                }
                """, new UTF8Encoding(false));

            await File.WriteAllTextAsync(implPath, """
                namespace Demo;

                public sealed class TargetServiceImpl : ITargetService
                {
                    public void Execute() { }
                }
                """, new UTF8Encoding(false));

            WriteUserLspConfig(profileDir, "nav-csharp", ["csharp"], wsDir);

            var callerUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(callerPath));
            var targetUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(targetPath));
            var implUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(implPath));
            var metadataUri = new Uri("csharp:/metadata/projects/Demo/assemblies/System.Runtime/symbols/System.IDisposable.cs");

            var transport = new NavigationLspTestTransport
            {
                TypeDefinitionTarget = (targetUri, 3, 17, 3, 31),   // 0-based line 3 -> 1-based line 4, col 18
                ImplementationTarget = (implUri, 2, 20, 2, 37),     // 0-based line 2 -> 1-based line 3, col 21
                DeclarationTarget = (targetUri, 5, 9, 5, 16),       // 0-based line 5 -> 1-based line 6, col 10
                ReferencesTargets =
                [
                    (callerUri, 6, 12, 6, 19),
                    (targetUri, 5, 9, 5, 16),
                    (implUri, 4, 16, 4, 23),
                ],
                MetadataSource = "namespace System\n{\n    public interface IDisposable\n    {\n        void Dispose();\n    }\n}\n",
            };

            using var host = new ArcTestHost(1360, 814);
            var shell = CreateWorkbench(profileDir, wsDir, transport);
            host.Mount(shell);
            await ui.DrainUiAsync(host, shell);

            var beforeJumps = new List<(string FilePath, int Line, int Col)>();
            var afterJumps = new List<(string FilePath, int Line, int Col)>();
            shell.OnBeforeNavigationJump = (path, line, col) => beforeJumps.Add((path, line, col));
            shell.OnAfterNavigationJump = (path, line, col) => afterJumps.Add((path, line, col));

            // Open Caller.cs and place cursor at exact origin position (line 7, col 13 on `Execute`).
            var callerSession = await ui.PumpWhileWaitingAsync(host, shell.OpenDocumentLeaseCoreAsync(callerUri, CancellationToken.None));
            var callerTab = shell.ShowSessionInGroupCore(callerSession, shell.CurrentGroupForTest());
            await ui.DrainUiAsync(host, shell);

            await ui.WaitUntilAsync(host, () =>
                shell.GetLanguageServerDocumentCounters(callerUri) is { DidOpenCount: 1, IsCurrentlyOpen: true });

            callerTab.View?.SetPosition(new TextPosition(7, 13));
            await ui.DrainUiAsync(host, shell);

            // 1. NavigateToLocationTargetAsync across files -> opens Target.cs at exact line/column & fires both hooks!
            var jumped = await ui.PumpWhileWaitingAsync(host,
                shell.NavigateToLocationTargetAsync(callerUri, targetUri, startLine: 4, startCol: 18, endLine: 4, endCol: 32));
            Assert.True(jumped);
            await ui.DrainUiAsync(host, shell);

            Assert.Single(beforeJumps);
            Assert.Equal(Path.GetFullPath(callerPath), Path.GetFullPath(beforeJumps[0].FilePath));
            Assert.Equal(7, beforeJumps[0].Line);
            Assert.Equal(13, beforeJumps[0].Col);

            Assert.Single(afterJumps);
            Assert.Equal(Path.GetFullPath(targetPath), Path.GetFullPath(afterJumps[0].FilePath));
            Assert.Equal(4, afterJumps[0].Line);
            Assert.Equal(18, afterJumps[0].Col);

            Assert.Equal("Target.cs", shell.ActiveDocument!.Name);
            var targetSel = shell.ActiveEditor!.GetSelection();
            Assert.NotNull(targetSel);
            Assert.Equal(4, targetSel!.Value.SelectionStartLineNumber);
            Assert.Equal(18, targetSel.Value.SelectionStartColumn);
            Assert.Equal(32, targetSel.Value.PositionColumn);

            // 2. NavigateToLspTypeDefinitionAsync / Implementation / Declaration via real mock LSP server!
            var typeDefJumped = await ui.PumpWhileWaitingAsync(host, shell.NavigateToLspTypeDefinitionAsync(callerUri, 5, 25));
            Assert.True(typeDefJumped);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Target.cs", shell.ActiveDocument!.Name);

            var implJumped = await ui.PumpWhileWaitingAsync(host, shell.NavigateToLspImplementationAsync(callerUri, 5, 25));
            Assert.True(implJumped);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Impl.cs", shell.ActiveDocument!.Name);
            var implSel = shell.ActiveEditor!.GetSelection();
            Assert.NotNull(implSel);
            Assert.Equal(3, implSel!.Value.SelectionStartLineNumber);
            Assert.Equal(21, implSel.Value.SelectionStartColumn);

            var declJumped = await ui.PumpWhileWaitingAsync(host, shell.NavigateToLspDeclarationAsync(callerUri, 7, 13));
            Assert.True(declJumped);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Target.cs", shell.ActiveDocument!.Name);
            var declSel = shell.ActiveEditor!.GetSelection();
            Assert.NotNull(declSel);
            Assert.Equal(6, declSel!.Value.SelectionStartLineNumber);
            Assert.Equal(10, declSel.Value.SelectionStartColumn);

            // 3. NavigateToLocationTargetAsync to Roslyn metadata URI -> materializes read-only [from metadata] file!
            var metaJumped = await ui.PumpWhileWaitingAsync(host,
                shell.NavigateToLocationTargetAsync(callerUri, metadataUri, startLine: 3, startCol: 22, endLine: 3, endCol: 33));
            Assert.True(metaJumped);
            await ui.DrainUiAsync(host, shell);

            Assert.NotNull(shell.ActiveEditor);
            var metaDoc = shell.ActiveEditor!.Document;
            Assert.NotNull(metaDoc);
            Assert.True(metaDoc!.IsReadOnly);
            Assert.Contains("[from metadata]", metaDoc.GetText(), StringComparison.Ordinal);
            Assert.Contains("interface IDisposable", metaDoc.GetText(), StringComparison.Ordinal);

            // 4. ShowReferencesInPanelAsync(title, locations) populates bottom References panel cleanly!
            var lspRefs = await ui.PumpWhileWaitingAsync(host, shell.RequestLspReferencesAsync(callerUri, 7, 13, includeDeclaration: true));
            Assert.Equal(3, lspRefs.Count);
            await ui.PumpWhileWaitingAsync(host, shell.ShowReferencesInPanelAsync("Execute", lspRefs));
            await ui.DrainUiAsync(host, shell);
            Assert.NotNull(shell.ActiveReferencesResult);
            Assert.Equal("Execute", shell.ActiveReferencesResult!.SymbolLabel);
            Assert.Equal(3, shell.ActiveReferencesResult!.TotalCount);

            // 5. EditorHoverAndNavigationRegistration.Attach hooks OnNavigateLocation & OnShowReferences cleanly and disposes cleanly!
            Assert.NotNull(callerTab.View);
            var previousNav = callerTab.View!.OnNavigateLocation;
            var previousRefs = callerTab.View!.OnShowReferences;

            var reg = EditorHoverAndNavigationRegistration.Attach(shell, callerTab.View!, callerTab);
            Assert.NotNull(callerTab.View!.OnNavigateLocation);
            Assert.NotNull(callerTab.View!.OnShowReferences);

            var hoverRes = await ui.PumpWhileWaitingAsync(host, reg.ProvideHoverAtAsync(new TextPosition(5, 25)));
            Assert.NotNull(hoverRes);
            Assert.Contains("ITargetService", hoverRes!.Markdown, StringComparison.Ordinal);

            var navCallbackOk = await ui.PumpWhileWaitingAsync(host,
                callerTab.View!.OnNavigateLocation!(new CodeEditorLocationLink(implUri, new EditorTextRange(3, 21, 3, 38), null, new EditorTextRange(3, 21, 3, 38))));
            Assert.True(navCallbackOk);
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("Impl.cs", shell.ActiveDocument!.Name);

            reg.Dispose();
            Assert.True(reg.IsDisposed);
            Assert.Equal(previousNav, callerTab.View!.OnNavigateLocation);
            Assert.Equal(previousRefs, callerTab.View!.OnShowReferences);

            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    private string CreateSubdir(string name)
    {
        var dir = Path.Combine(tempRoot.FullName, name + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static TextPosition FindSymbolPosition(string text, string symbol, int occurrence)
    {
        int found = 0;
        int searchFrom = 0;
        while (searchFrom < text.Length)
        {
            int idx = text.IndexOf(symbol, searchFrom, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Could not find occurrence #{occurrence} of '{symbol}'.");
            bool leftOk = idx == 0 || !IsIdentChar(text[idx - 1]);
            int after = idx + symbol.Length;
            bool rightOk = after >= text.Length || !IsIdentChar(text[after]);
            if (leftOk && rightOk)
            {
                found++;
                if (found == occurrence)
                {
                    int line = 1;
                    int col = 1;
                    for (int i = 0; i < idx; i++)
                    {
                        if (text[i] == '\n')
                        {
                            line++;
                            col = 1;
                        }
                        else if (text[i] != '\r')
                        {
                            col++;
                        }
                    }
                    return new TextPosition(line, col + 1);
                }
            }
            searchFrom = idx + 1;
        }
        throw new InvalidOperationException($"Occurrence #{occurrence} of '{symbol}' not found.");
    }

    private static bool IsIdentChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';

    private static void AssertPositionRequest(JsonElement parameters, int expectedLine, int expectedChar)
    {
        Assert.True(parameters.TryGetProperty("textDocument", out var td));
        Assert.True(td.TryGetProperty("uri", out _));
        Assert.True(parameters.TryGetProperty("position", out var pos));
        Assert.Equal(expectedLine, pos.GetProperty("line").GetInt32());
        Assert.Equal(expectedChar, pos.GetProperty("character").GetInt32());
    }

    private static JsonObject RangeNode(int startLine, int startChar, int endLine, int endChar) => new()
    {
        ["start"] = new JsonObject { ["line"] = startLine, ["character"] = startChar },
        ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endChar },
    };

    private static void WriteUserLspConfig(string profileDir, string serverId, string[] languages, params string[] allowedRoots)
    {
        var fakeBin = Path.Combine(profileDir, serverId + ".bin");
        File.WriteAllText(fakeBin, "placeholder", new UTF8Encoding(false));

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

    private static Workbench CreateWorkbench(string profileDir, string wsDir, ILanguageServerTransport transport)
    {
        var shell = new Workbench(new WorkbenchOptions
        {
            InitialPath = wsDir,
            ProfileDirectory = profileDir,
            IsWorkspaceTrusted = true,
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
        });
        shell.ConfigureLanguageServicesForTesting(transport, null);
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
            Name = "HoverNavUiTestThread",
        };
        thread.Start();
        return tcs.Task;
    }

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch { }
    }

    private sealed class PipeLspServer : IAsyncDisposable
    {
        private readonly Pipe clientToServer = new();
        private readonly Pipe serverToClient = new();
        private readonly ConcurrentDictionary<string, Func<JsonElement, JsonNode?>> handlers = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource cts = new();
        private readonly Lock writeLock = new();
        private Task? loopTask;

        public void OnRequest(string method, Func<JsonElement, JsonNode?> handler) => handlers[method] = handler;

        public async Task StartClientAsync(LanguageClient client)
        {
            loopTask = Task.Run(ReadLoopAsync);
            await client.StartAsync(
                serverToClient.Reader.AsStream(),
                clientToServer.Writer.AsStream(),
                cts.Token);
        }

        private async Task ReadLoopAsync()
        {
            var stream = clientToServer.Reader.AsStream();
            var ct = cts.Token;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var body = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
                    if (body is null)
                        break;

                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                        continue;

                    var method = methodProp.GetString()!;
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var hasParams = root.TryGetProperty("params", out var paramsEl);
                    var paramsClone = hasParams ? paramsEl.Clone() : default;

                    if (method == "initialize")
                    {
                        SendResult(idEl, new JsonObject
                        {
                            ["serverInfo"] = new JsonObject { ["name"] = "pipe-nav-lsp", ["version"] = "1.0" },
                            ["capabilities"] = new JsonObject
                            {
                                ["textDocumentSync"] = 2,
                                ["hoverProvider"] = true,
                                ["definitionProvider"] = true,
                                ["typeDefinitionProvider"] = true,
                                ["implementationProvider"] = true,
                                ["declarationProvider"] = true,
                                ["referencesProvider"] = true,
                            },
                        });
                    }
                    else if (method == "shutdown")
                    {
                        SendResult(idEl, null);
                    }
                    else if (method == "exit")
                    {
                        break;
                    }
                    else if (hasId && handlers.TryGetValue(method, out var handler))
                    {
                        SendResult(idEl, handler(paramsClone));
                    }
                    else if (hasId)
                    {
                        SendResult(idEl, null);
                    }
                }
            }
            catch
            {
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
            var body = Encoding.UTF8.GetBytes(frame.ToJsonString());
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            lock (writeLock)
            {
                var outStream = serverToClient.Writer.AsStream();
                outStream.Write(header);
                outStream.Write(body);
                outStream.Flush();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { cts.Cancel(); } catch { }
            try { await clientToServer.Writer.CompleteAsync().ConfigureAwait(false); } catch { }
            try { await serverToClient.Writer.CompleteAsync().ConfigureAwait(false); } catch { }
            if (loopTask is not null)
            {
                try { await loopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
    }

    private sealed class NavigationLspTestTransport : ILanguageServerTransport
    {
        private int startCount;
        public (Uri Uri, int StartLine, int StartChar, int EndLine, int EndChar)? TypeDefinitionTarget { get; set; }
        public (Uri Uri, int StartLine, int StartChar, int EndLine, int EndChar)? ImplementationTarget { get; set; }
        public (Uri Uri, int StartLine, int StartChar, int EndLine, int EndChar)? DeclarationTarget { get; set; }
        public List<(Uri Uri, int StartLine, int StartChar, int EndLine, int EndChar)> ReferencesTargets { get; set; } = [];
        public string MetadataSource { get; set; } = "namespace System { public interface IDisposable {} }\n";

        public Task<LanguageServerTransportConnection> StartAsync(
            LanguageServerDefinition definition,
            string workingDirectory,
            CancellationToken cancellation = default)
        {
            var id = Interlocked.Increment(ref startCount);
            var c2s = new AnonymousPipeServerStream(PipeDirection.Out);
            var c2sClient = new AnonymousPipeClientStream(PipeDirection.In, c2s.GetClientHandleAsString());
            var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
            var s2cClient = new AnonymousPipeClientStream(PipeDirection.In, s2c.GetClientHandleAsString());

            var server = new NavigationLspServerInstance(this, c2sClient, s2c);
            server.Start();

            var conn = new LanguageServerTransportConnection(
                input: s2cClient,
                output: c2s,
                processId: 91000 + id,
                disposeAsync: async () =>
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    try { c2s.Dispose(); } catch { }
                    try { s2cClient.Dispose(); } catch { }
                });
            return Task.FromResult(conn);
        }
    }

    private sealed class NavigationLspServerInstance(
        NavigationLspTestTransport config,
        Stream inputFromClient,
        Stream outputToClient) : IAsyncDisposable
    {
        private readonly Lock writeLock = new();
        private readonly CancellationTokenSource cts = new();
        private Task? readLoop;

        public void Start() => readLoop = Task.Run(ReadLoopAsync);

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
                        continue;

                    var method = methodProp.GetString()!;
                    var hasId = root.TryGetProperty("id", out var idEl);

                    switch (method)
                    {
                        case "initialize":
                            SendResult(idEl, new JsonObject
                            {
                                ["serverInfo"] = new JsonObject { ["name"] = "nav-wb-lsp", ["version"] = "1.0" },
                                ["capabilities"] = new JsonObject
                                {
                                    ["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 2 },
                                    ["hoverProvider"] = true,
                                    ["definitionProvider"] = true,
                                    ["typeDefinitionProvider"] = true,
                                    ["implementationProvider"] = true,
                                    ["declarationProvider"] = true,
                                    ["referencesProvider"] = true,
                                },
                            });
                            break;

                        case "textDocument/hover":
                            SendResult(idEl, new JsonObject
                            {
                                ["contents"] = new JsonObject
                                {
                                    ["kind"] = "markdown",
                                    ["value"] = "```csharp\npublic interface ITargetService\n```\nLSP hover payload.",
                                },
                            });
                            break;

                        case "textDocument/typeDefinition":
                            SendResult(idEl, config.TypeDefinitionTarget is { } td ? ToLocationLinkArray(td) : new JsonArray());
                            break;

                        case "textDocument/implementation":
                            SendResult(idEl, config.ImplementationTarget is { } im ? ToLocationArray(im) : new JsonArray());
                            break;

                        case "textDocument/declaration":
                            SendResult(idEl, config.DeclarationTarget is { } dc ? ToLocationArray(dc) : new JsonArray());
                            break;

                        case "textDocument/references":
                        {
                            var arr = new JsonArray();
                            foreach (var r in config.ReferencesTargets)
                            {
                                arr.Add(new JsonObject
                                {
                                    ["uri"] = r.Uri.AbsoluteUri,
                                    ["range"] = RangeNode(r.StartLine, r.StartChar, r.EndLine, r.EndChar),
                                });
                            }
                            SendResult(idEl, arr);
                            break;
                        }

                        case "csharp/metadata":
                            SendResult(idEl, new JsonObject
                            {
                                ["projectName"] = "Demo",
                                ["assemblyName"] = "System.Runtime",
                                ["symbolName"] = "System.IDisposable",
                                ["source"] = config.MetadataSource,
                            });
                            break;

                        case "shutdown":
                            SendResult(idEl, null);
                            break;

                        case "exit":
                            cts.Cancel();
                            break;

                        default:
                            if (hasId)
                                SendResult(idEl, null);
                            break;
                    }
                }
            }
            catch
            {
            }
        }

        private static JsonArray ToLocationArray((Uri Uri, int StartLine, int StartChar, int EndLine, int EndChar) target) =>
        [
            new JsonObject
            {
                ["uri"] = target.Uri.AbsoluteUri,
                ["range"] = RangeNode(target.StartLine, target.StartChar, target.EndLine, target.EndChar),
            },
        ];

        private static JsonArray ToLocationLinkArray((Uri Uri, int StartLine, int StartChar, int EndLine, int EndChar) target) =>
        [
            new JsonObject
            {
                ["targetUri"] = target.Uri.AbsoluteUri,
                ["targetRange"] = RangeNode(target.StartLine, 0, target.EndLine, target.EndChar),
                ["targetSelectionRange"] = RangeNode(target.StartLine, target.StartChar, target.EndLine, target.EndChar),
            },
        ];

        private void SendResult(JsonElement id, JsonNode? result)
        {
            var frame = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = result,
            };
            var body = Encoding.UTF8.GetBytes(frame.ToJsonString());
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

        public async Task PumpWhileWaitingAsync(ArcTestHost host, Task task, TimeSpan? timeout = null)
        {
            activeHost = host;
            await task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10));
            await YieldOnUiAsync();
            host.Frame();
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
