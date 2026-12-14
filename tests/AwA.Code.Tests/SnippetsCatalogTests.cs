using System.Text;
using AwA.Code.Core.Snippets;

namespace AwA.Code.Tests;

public sealed class SnippetsCatalogTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-snippets-");

    private string WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(tempRoot.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return Path.GetFullPath(fullPath);
    }

    [Fact]
    public void ParseSnippetFileJson_HandlesJsoncCommentsTrailingCommasArrayPrefixesBodiesScopesAndCorruptJson()
    {
        const string jsonc = """
            // User snippet file with JSONC comments and trailing commas
            {
              /* Multi-prefix, array body, multi-language scope */
              "Log Helper": {
                "scope": "csharp, TypeScript, ts",
                "prefix": ["logh", "lh", "logh"],
                "body": [
                  "// $TM_FILENAME_BASE",
                  "Console.WriteLine(${1:\"hello\"});$0",
                ],
                "description": "Structured log snippet",
              },
              "Global Header": {
                "prefix": "hdr",
                "body": "// Copyright $CURRENT_YEAR $0",
                "description": ["Line 1", "Line 2"],
              },
              "Missing Body Ignored": {
                "prefix": "bad",
              },
            }
            """;

        var parsed = SnippetCatalogService.ParseSnippetFileJson(jsonc, SnippetSourceKind.User, sourceLabel: "user:test.code-snippets");
        Assert.Equal(2, parsed.Count);

        var logHelper = Assert.Single(parsed, static s => s.Name == "Log Helper");
        Assert.Equal(["logh", "lh"], logHelper.Prefixes);
        Assert.Equal("// $TM_FILENAME_BASE\nConsole.WriteLine(${1:\"hello\"});$0", logHelper.Body);
        Assert.Equal(["csharp", "typescript"], logHelper.Scopes);
        Assert.Equal("Structured log snippet", logHelper.Description);
        Assert.Equal(SnippetSourceKind.User, logHelper.Source);

        var globalHeader = Assert.Single(parsed, static s => s.Name == "Global Header");
        Assert.Equal(["hdr"], globalHeader.Prefixes);
        Assert.Empty(globalHeader.Scopes);
        Assert.True(globalHeader.IsGlobalScope);
        Assert.Equal("Line 1\nLine 2", globalHeader.Description);

        // Malformed / corrupt JSON must return empty cleanly without throwing.
        Assert.Empty(SnippetCatalogService.ParseSnippetFileJson("{ \"broken\": [ 1, 2 "));
        Assert.Empty(SnippetCatalogService.ParseSnippetFileJson("[]"));
        Assert.Empty(SnippetCatalogService.ParseSnippetFileJson(null));

        var corruptPath = WriteFile("corrupt.code-snippets", "{ not valid json");
        Assert.Empty(SnippetCatalogService.LoadSnippetFile(corruptPath));
        Assert.Empty(SnippetCatalogService.LoadSnippetFile(Path.Combine(tempRoot.FullName, "does-not-exist.code-snippets")));
    }

    [Fact]
    public void DiscoverExtensionSnippetFiles_LoadsRealOrSynthetic50Snippets_AndBlocksPathTraversal()
    {
        // 1. Verify synthetic 50-snippet extension + strict path-traversal rejection.
        WriteFile("outside-secret.code-snippets", """
            {
              "Escaped": { "prefix": "evil", "body": "should never load" }
            }
            """);

        var extRoot = Path.Combine(tempRoot.FullName, "extensions", "demo-ext");
        var sb = new StringBuilder();
        sb.AppendLine("{");
        for (int i = 0; i < 50; i++)
        {
            sb.AppendLine($"  \"Synth Snippet {i}\": {{ \"prefix\": \"syn{i}\", \"body\": \"var x{i} = ${{1:{i}}};$0\", \"description\": \"Synthetic #{i}\" }},");
        }
        sb.AppendLine("}");
        WriteFile("extensions/demo-ext/snippets/csharp.code-snippets", sb.ToString());
        WriteFile("extensions/demo-ext/package.json", """
            {
              "publisher": "awacode",
              "name": "demo-csharp",
              "contributes": {
                "snippets": [
                  { "language": "csharp", "path": "./snippets/csharp.code-snippets" },
                  { "language": "csharp", "path": "../../outside-secret.code-snippets" },
                  { "language": "csharp", "path": "/etc/passwd" },
                  { "language": "csharp", "path": "./snippets/missing.code-snippets" }
                ]
              }
            }
            """);

        var discovered = SnippetCatalogService.DiscoverExtensionSnippetFiles(extRoot);
        var single = Assert.Single(discovered);
        Assert.Equal("awacode.demo-csharp", single.ExtensionId);
        Assert.Equal("csharp", single.LanguageId);
        Assert.EndsWith(Path.Combine("snippets", "csharp.code-snippets"), single.SnippetFilePath, StringComparison.Ordinal);

        var loadedSynthetic = SnippetCatalogService.LoadSnippetFile(single.SnippetFilePath, SnippetSourceKind.Extension, single.LanguageId, single.ExtensionId);
        Assert.Equal(50, loadedSynthetic.Count);
        Assert.DoesNotContain(loadedSynthetic, static s => s.Name == "Escaped");

        // 2. If real awa-csharp extension exists in sibling repo, verify its real snippets load cleanly!
        const string realAwaCSharpRoot = "/Users/token/code/AwA.Extensions/extensions/awa-csharp";
        if (Directory.Exists(realAwaCSharpRoot))
        {
            var realContributions = SnippetCatalogService.DiscoverExtensionSnippetFiles(realAwaCSharpRoot);
            Assert.NotEmpty(realContributions);
            var realCSharpContrib = Assert.Single(realContributions, static c => c.LanguageId == "csharp");
            var realSnippets = SnippetCatalogService.LoadSnippetFile(
                realCSharpContrib.SnippetFilePath,
                SnippetSourceKind.Extension,
                realCSharpContrib.LanguageId,
                realCSharpContrib.ExtensionId);

            Assert.True(realSnippets.Count >= 50, $"Expected >= 50 snippets from awa-csharp, loaded {realSnippets.Count}");
            Assert.Contains(realSnippets, static s => s.Prefixes.Contains("prop"));
            Assert.Contains(realSnippets, static s => s.Prefixes.Contains("union"));
            Assert.Contains(realSnippets, static s => s.Prefixes.Contains("class"));
        }
    }

    [Fact]
    public void LoadCatalog_EnforcesUserWorkspaceExtensionBuiltInPrecedence_AndBuiltInLanguages()
    {
        var profileDir = Path.Combine(tempRoot.FullName, "profile");
        var workspaceDir = Path.Combine(tempRoot.FullName, "workspace");

        // User language file (overrides Auto Property from Workspace/Extension/BuiltIn) + global snippet.
        WriteFile("profile/snippets/csharp.json", """
            {
              "Auto Property": {
                "prefix": "prop",
                "body": "public required ${1:string} ${2:UserProp} { get; init; }$0",
                "description": "User prop override"
              }
            }
            """);
        WriteFile("profile/snippets/global.code-snippets", """
            {
              "Todo Comment": {
                "prefix": "todo",
                "body": "${LINE_COMMENT://} TODO: ${1:task}$0",
                "description": "Global TODO"
              }
            }
            """);

        // Workspace snippets (overrides Auto Property below User, overrides Constructor above Extension/BuiltIn).
        WriteFile("workspace/.vscode/team.code-snippets", """
            {
              "Auto Property": {
                "scope": "csharp",
                "prefix": "prop",
                "body": "public ${1:int} ${2:WorkspaceProp} { get; set; }$0"
              },
              "Constructor": {
                "scope": "csharp",
                "prefix": "ctor",
                "body": "public ${1:${TM_FILENAME_BASE}}(ILogger logger)\n{\n    $0\n}"
              }
            }
            """);

        // Extension snippet (overrides Console WriteLine above BuiltIn, shadowed by Workspace for Constructor).
        var extSnippetFile = WriteFile("ext/cs.code-snippets", """
            {
              "Constructor": {
                "prefix": "ctor",
                "body": "// ext ctor"
              },
              "Console WriteLine": {
                "prefix": "cw",
                "body": "System.Console.WriteLine(${1:ext});$0"
              }
            }
            """);

        var service = new SnippetCatalogService();
        service.LoadCatalog(
            profileDir,
            workspaceDir,
            [new ExtensionSnippetContribution("awacode.csharp", "csharp", extSnippetFile)]);

        var cs = service.GetSnippetsForLanguage("csharp");

        // User > Workspace > Extension > BuiltIn
        var prop = Assert.Single(cs, static s => s.Name == "Auto Property");
        Assert.Equal(SnippetSourceKind.User, prop.Source);
        Assert.Contains("UserProp", prop.Body, StringComparison.Ordinal);

        var ctor = Assert.Single(cs, static s => s.Name == "Constructor");
        Assert.Equal(SnippetSourceKind.Workspace, ctor.Source);
        Assert.Contains("ILogger", ctor.Body, StringComparison.Ordinal);

        var cw = Assert.Single(cs, static s => s.Name == "Console WriteLine");
        Assert.Equal(SnippetSourceKind.Extension, cw.Source);
        Assert.Contains("System.Console.WriteLine", cw.Body, StringComparison.Ordinal);

        var foreachBuiltIn = Assert.Single(cs, static s => s.Name == "Foreach Loop");
        Assert.Equal(SnippetSourceKind.BuiltIn, foreachBuiltIn.Source);

        // Verify all required built-in prefixes exist per language.
        var csPrefixes = cs.SelectMany(static s => s.Prefixes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in new[] { "prop", "ctor", "cw", "class", "record", "if", "try", "foreach", "async", "todo" })
            Assert.Contains(p, csPrefixes);

        var tsPrefixes = service.GetSnippetsForLanguage("typescript").SelectMany(static s => s.Prefixes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in new[] { "log", "fn", "afn", "imp", "try", "iface", "todo" })
            Assert.Contains(p, tsPrefixes);
        Assert.DoesNotContain("foreach", tsPrefixes); // C#-scoped snippets must not leak into TS.

        var jsPrefixes = service.GetSnippetsForLanguage("javascript").SelectMany(static s => s.Prefixes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in new[] { "log", "fn", "afn", "imp", "try", "todo" })
            Assert.Contains(p, jsPrefixes);

        var pyPrefixes = service.GetSnippetsForLanguage("python").SelectMany(static s => s.Prefixes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in new[] { "def", "cls", "main", "try", "for", "todo" })
            Assert.Contains(p, pyPrefixes);

        var cppPrefixes = service.GetSnippetsForLanguage("cpp").SelectMany(static s => s.Prefixes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in new[] { "main", "for", "struct", "inc", "todo" })
            Assert.Contains(p, cppPrefixes);

        var cPrefixes = service.GetSnippetsForLanguage("c").SelectMany(static s => s.Prefixes).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in new[] { "main", "for", "struct", "inc", "todo" })
            Assert.Contains(p, cPrefixes);
    }

    [Fact]
    public void ExpandVariables_AndStripPlaceholdersForPlainPreview_PreserveTabStopsAndExpandAllVars()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 14, 9, 5, 3, TimeSpan.Zero);
        var filePath = Path.Combine(tempRoot.FullName, "src", "OrderService.cs");

        var ctx = new SnippetVariableContext(
            FilePath: filePath,
            SelectedText: null,
            ClipboardText: "copiedValue",
            LineNumber: 42,
            LineComment: "//",
            Now: fixedNow);

        // 1. Nested variable inside tab-stop default + fallback variable + date/time + line + clipboard + preserved tab-stops + escaped \$.
        const string template =
            "$LINE_COMMENT File: $TM_FILENAME ($TM_FILENAME_BASE) at $TM_DIRECTORY [$TM_FILEPATH]\n" +
            "$LINE_COMMENT Date: $CURRENT_YEAR-$CURRENT_MONTH-$CURRENT_DATE $CURRENT_HOUR:$CURRENT_MINUTE:$CURRENT_SECOND ($CURRENT_YEAR_SHORT) L$TM_CURRENT_LINE_NUMBER/$TM_LINE_NUMBER/$TM_LINE_INDEX\n" +
            "public ${2|sealed,abstract|} class ${1:${TM_FILENAME_BASE}}\n" +
            "{\n" +
            "    // Clip: ${CLIPBOARD}, Selected: ${TM_SELECTED_TEXT:fallback}, Escaped: \\$TM_FILENAME\n" +
            "    public ${3:int} ${4:MyProperty} { get; set; }$0\n" +
            "}";

        var expanded = SnippetCatalogService.ExpandVariables(template, ctx);

        Assert.Contains("// File: OrderService.cs (OrderService) at ", expanded, StringComparison.Ordinal);
        Assert.Contains($"[{filePath}]", expanded, StringComparison.Ordinal);
        Assert.Contains("// Date: 2026-12-14 09:05:03 (26) L42/42/41", expanded, StringComparison.Ordinal);
        Assert.Contains("public ${2|sealed,abstract|} class ${1:OrderService}", expanded, StringComparison.Ordinal);
        Assert.Contains("Clip: copiedValue, Selected: fallback, Escaped: \\$TM_FILENAME", expanded, StringComparison.Ordinal);
        Assert.Contains("public ${3:int} ${4:MyProperty} { get; set; }$0", expanded, StringComparison.Ordinal);

        // When SelectedText IS supplied, ${TM_SELECTED_TEXT:fallback} resolves to SelectedText instead of fallback.
        var withSelection = SnippetCatalogService.ExpandVariables(
            "try { ${1:${TM_SELECTED_TEXT:fallback}} } catch { $0 }",
            ctx with { SelectedText = "Run();" });
        Assert.Equal("try { ${1:Run();} } catch { $0 }", withSelection);

        // 2. StripPlaceholdersForPlainPreview produces clean documentation preview text.
        Assert.Equal(
            "public int MyProperty { get; set; }",
            SnippetCatalogService.StripPlaceholdersForPlainPreview("public ${1:int} ${2:MyProperty} { get; set; }$0"));

        var plainPreview = SnippetCatalogService.StripPlaceholdersForPlainPreview(
            "public ${2|sealed,abstract|} class ${1:${TM_FILENAME_BASE}}\n{\n    public ${3:int} ${4:Count} { get; set; }$0\n}",
            ctx);
        Assert.Equal("public sealed class OrderService\n{\n    public int Count { get; set; }\n}", plainPreview);
    }

    public void Dispose()
    {
        try
        {
            if (tempRoot.Exists)
                tempRoot.Delete(recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
