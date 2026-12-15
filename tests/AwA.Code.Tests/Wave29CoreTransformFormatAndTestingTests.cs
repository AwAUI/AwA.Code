using System.Text;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Formatting;
using AwA.Code.Core.Testing;

namespace AwA.Code.Tests;

public sealed class Wave29CoreTransformFormatAndTestingTests : IDisposable
{
    private readonly DirectoryInfo _tempRoot = Directory.CreateTempSubdirectory("awacode-wave29-core-");

    private string PathIn(params string[] parts) => Path.Combine([_tempRoot.FullName, .. parts]);

    private string WriteFile(string relativePath, string content)
    {
        var fullPath = PathIn(relativePath.Split('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    public void Dispose()
    {
        try
        {
            if (_tempRoot.Exists)
            {
                _tempRoot.Delete(recursive: true);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // 1. TextTransformEngine Tests
    // =========================================================================

    [Fact]
    public void TextTransformEngine_SortLines_CaseInsensitivePrimaryWithOrdinalTiebreaker_PreservesEolAndTrailingNewline()
    {
        var ascLf = TextTransformEngine.TransformText("b\nA\na\nC\n", TextTransformKind.SortLinesAscending);
        Assert.True(ascLf.Changed);
        Assert.Equal("A\na\nb\nC\n", ascLf.Text);

        var descCrlf = TextTransformEngine.TransformText("b\r\nA\r\na\r\nC", TextTransformKind.SortLinesDescending);
        Assert.True(descCrlf.Changed);
        Assert.Equal("C\r\nb\r\na\r\nA", descCrlf.Text);

        var alreadySorted = TextTransformEngine.TransformText("A\na\nb\nC\n", TextTransformKind.SortLinesAscending);
        Assert.False(alreadySorted.Changed);
        Assert.Equal("A\na\nb\nC\n", alreadySorted.Text);
    }

    [Fact]
    public void TextTransformEngine_DeleteDuplicateLines_PreservesFirstOccurrenceOrderAndEol()
    {
        var input = "beta\r\nalpha\r\nbeta\r\ngamma\r\nalpha\r\n";
        var result = TextTransformEngine.TransformText(input, TextTransformKind.DeleteDuplicateLines);

        Assert.True(result.Changed);
        Assert.Equal("beta\r\nalpha\r\ngamma\r\n", result.Text);

        var unique = TextTransformEngine.TransformText("one\ntwo\nthree", TextTransformKind.DeleteDuplicateLines);
        Assert.False(unique.Changed);
        Assert.Equal("one\ntwo\nthree", unique.Text);
    }

    [Fact]
    public void TextTransformEngine_ReverseLines_PreservesTrailingNewlineAndNoOpOnSingleLine()
    {
        var reversed = TextTransformEngine.TransformText("first\nsecond\nthird\n", TextTransformKind.ReverseLines);
        Assert.True(reversed.Changed);
        Assert.Equal("third\nsecond\nfirst\n", reversed.Text);

        var noTrailing = TextTransformEngine.TransformText("1\r\n2\r\n3", TextTransformKind.ReverseLines);
        Assert.True(noTrailing.Changed);
        Assert.Equal("3\r\n2\r\n1", noTrailing.Text);

        var single = TextTransformEngine.TransformText("only\n", TextTransformKind.ReverseLines);
        Assert.False(single.Changed);
    }

    [Fact]
    public void TextTransformEngine_JoinLines_TrimsContinuationIndentAndHandlesEmptyLinesCleanly()
    {
        var input = "  const x = 1;  \n    const y = 2;\n\n\tconst z = 3;\n";
        var joined = TextTransformEngine.TransformText(input, TextTransformKind.JoinLines);

        Assert.True(joined.Changed);
        Assert.Equal("  const x = 1; const y = 2; const z = 3;\n", joined.Text);

        var leadingEmpty = TextTransformEngine.TransformText("\n  alpha\r\n  beta", TextTransformKind.JoinLines);
        Assert.True(leadingEmpty.Changed);
        Assert.Equal("alpha beta", leadingEmpty.Text);
    }

    [Fact]
    public void TextTransformEngine_TrimTrailingWhitespace_PreservesMixedEolsAndLeadingIndent()
    {
        var input = "  alpha   \r\n\tbeta\t \n  gamma  ";
        var result = TextTransformEngine.TransformText(input, TextTransformKind.TrimTrailingWhitespace);

        Assert.True(result.Changed);
        Assert.Equal("  alpha\r\n\tbeta\n  gamma", result.Text);

        var clean = TextTransformEngine.TransformText("  alpha\r\n\tbeta\n", TextTransformKind.TrimTrailingWhitespace);
        Assert.False(clean.Changed);
    }

    [Fact]
    public void TextTransformEngine_CaseTransforms_UpperLowerTitleSnakeAndCamelCase()
    {
        // Uppercase & Lowercase + fast no-change detection
        var up = TextTransformEngine.TransformText("hello World", TextTransformKind.TransformToUppercase);
        Assert.True(up.Changed);
        Assert.Equal("HELLO WORLD", up.Text);
        Assert.False(TextTransformEngine.TransformText("HELLO WORLD 123!", TextTransformKind.TransformToUppercase).Changed);

        var low = TextTransformEngine.TransformText("Hello WORLD", TextTransformKind.TransformToLowercase);
        Assert.True(low.Changed);
        Assert.Equal("hello world", low.Text);
        Assert.False(TextTransformEngine.TransformText("hello world 123!", TextTransformKind.TransformToLowercase).Changed);

        // Title Case
        var title = TextTransformEngine.TransformText("hello_world my-var\nFOO BAR", TextTransformKind.TransformToTitleCase);
        Assert.True(title.Changed);
        Assert.Equal("Hello_World My-Var\nFoo Bar", title.Text);
        Assert.False(TextTransformEngine.TransformText("Hello World", TextTransformKind.TransformToTitleCase).Changed);

        // Snake Case
        var snake = TextTransformEngine.TransformText(
            "HelloWorld parseHTMLDocument my-var-name FOO_BAR a - b _privateField\nXMLHttpRequest",
            TextTransformKind.TransformToSnakeCase);
        Assert.True(snake.Changed);
        Assert.Equal(
            "hello_world parse_html_document my_var_name foo_bar a - b _private_field\nxml_http_request",
            snake.Text);
        Assert.False(TextTransformEngine.TransformText("already_snake_case", TextTransformKind.TransformToSnakeCase).Changed);

        // Camel Case
        var camel = TextTransformEngine.TransformText(
            "hello_world my-var-name HelloWorld FOO_BAR parseHTMLDocument\n_private_field",
            TextTransformKind.TransformToCamelCase);
        Assert.True(camel.Changed);
        Assert.Equal(
            "helloWorld myVarName helloWorld fooBar parseHtmlDocument\n_privateField",
            camel.Text);
        Assert.False(TextTransformEngine.TransformText("alreadyCamelCase", TextTransformKind.TransformToCamelCase).Changed);
    }

    [Fact]
    public void TextTransformEngine_TransformLineRange_OnlyMutatesSpecified1BasedRange()
    {
        var doc = "header\ncharlie\nalpha\nbravo\nfooter\n";
        var sortedMiddle = TextTransformEngine.TransformLineRange(doc, 2, 4, TextTransformKind.SortLinesAscending);

        Assert.True(sortedMiddle.Changed);
        Assert.Equal("header\nalpha\nbravo\ncharlie\nfooter\n", sortedMiddle.Text);

        // Reversed bounds (4, 2) normalize cleanly.
        var reversedBounds = TextTransformEngine.TransformLineRange(doc, 4, 2, TextTransformKind.SortLinesDescending);
        Assert.True(reversedBounds.Changed);
        Assert.Equal("header\ncharlie\nbravo\nalpha\nfooter\n", reversedBounds.Text);

        // Selecting through trailing EOF empty line (line 4 on a 3-line file with trailing '\n')
        // preserves trailing newline instead of sorting empty line to line 1.
        var fullWithEof = TextTransformEngine.TransformLineRange("c\nb\na\n", 1, 4, TextTransformKind.SortLinesAscending);
        Assert.True(fullWithEof.Changed);
        Assert.Equal("a\nb\nc\n", fullWithEof.Text);
    }

    // =========================================================================
    // 2. LocalDocumentFormatter Tests
    // =========================================================================

    [Fact]
    public void LocalDocumentFormatter_CanFormat_DetectsSupportedLanguagesAndRejectsBinaryOrEmptyHints()
    {
        Assert.True(LocalDocumentFormatter.CanFormat("json"));
        Assert.True(LocalDocumentFormatter.CanFormat("jsonc"));
        Assert.True(LocalDocumentFormatter.CanFormat("xml"));
        Assert.True(LocalDocumentFormatter.CanFormat("csharp"));
        Assert.True(LocalDocumentFormatter.CanFormat("typescript"));
        Assert.True(LocalDocumentFormatter.CanFormat("python"));
        Assert.True(LocalDocumentFormatter.CanFormat("yaml"));
        Assert.True(LocalDocumentFormatter.CanFormat("markdown"));
        Assert.True(LocalDocumentFormatter.CanFormat("plaintext", "App.csproj"));
        Assert.True(LocalDocumentFormatter.CanFormat(null, "settings.json"));

        Assert.False(LocalDocumentFormatter.CanFormat(null, null));
        Assert.False(LocalDocumentFormatter.CanFormat("", ""));
        Assert.False(LocalDocumentFormatter.CanFormat("binary"));
        Assert.False(LocalDocumentFormatter.CanFormat(null, "assets/icon.png"));
    }

    [Fact]
    public void LocalDocumentFormatter_Json_RespectsExactIndentEolRawNumbersEscapingAndIdempotency()
    {
        var input = "{\"num\":1.0,\"sci\":1e10,\"text\":\"hello \\\"world\\\"\\n你好\",\"empty\":{},\"arr\":[1,2],\"emptyArr\":[]}";
        var opts = new LocalFormatOptions(TabSize: 4, InsertSpaces: true, Eol: "\r\n", InsertFinalNewline: true);

        var formatted = LocalDocumentFormatter.Format(input, "json", opts);
        Assert.True(formatted.Changed);
        Assert.Equal("json-local", formatted.FormatterName);
        Assert.Null(formatted.ErrorMessage);
        Assert.Contains("    \"num\": 1.0,\r\n", formatted.FormattedText);
        Assert.Contains("    \"sci\": 1e10,\r\n", formatted.FormattedText);
        Assert.Contains("    \"text\": \"hello \\\"world\\\"\\n你好\",\r\n", formatted.FormattedText);
        Assert.Contains("    \"empty\": {},\r\n", formatted.FormattedText);
        Assert.Contains("    \"emptyArr\": []\r\n", formatted.FormattedText);
        Assert.EndsWith("}\r\n", formatted.FormattedText);

        // Idempotent second run
        var second = LocalDocumentFormatter.Format(formatted.FormattedText, "json", opts);
        Assert.False(second.Changed);

        // Tab indentation
        var tabResult = LocalDocumentFormatter.Format("{\"a\":1}", "json", new LocalFormatOptions(TabSize: 2, InsertSpaces: false, Eol: "\n"));
        Assert.Equal("{\n\t\"a\": 1\n}\n", tabResult.FormattedText);
    }

    [Fact]
    public void LocalDocumentFormatter_JsonFallsThroughToJsonc_PreservingCommentsTrailingCommasAndUrls()
    {
        var input = """
// Workspace settings header
{
// URL must never be split as comment
"endpoint":"https://example.com//v1/*keep*/",
"nested":{"a":1,"b":[10,20,],}, // trailing inline comment
/* block comment */
"empty":{}
}
""";

        var opts = new LocalFormatOptions(TabSize: 2, InsertSpaces: true, Eol: "\n", InsertFinalNewline: true);
        // Pass "json" intentionally to verify seamless fallthrough to jsonc-local!
        var result = LocalDocumentFormatter.Format(input, "json", opts, filePath: "settings.json");

        Assert.True(result.Changed);
        Assert.Equal("jsonc-local", result.FormatterName);
        Assert.Null(result.ErrorMessage);
        Assert.Contains("// Workspace settings header\n{", result.FormattedText);
        Assert.Contains("  // URL must never be split as comment\n", result.FormattedText);
        Assert.Contains("  \"endpoint\": \"https://example.com//v1/*keep*/\",\n", result.FormattedText);
        Assert.Contains("  \"nested\": {\n    \"a\": 1,\n    \"b\": [\n      10,\n      20,\n    ],\n  }, // trailing inline comment\n", result.FormattedText);
        Assert.Contains("  /* block comment */\n", result.FormattedText);
        Assert.Contains("  \"empty\": {}\n", result.FormattedText);

        // Verify idempotency
        var second = LocalDocumentFormatter.Format(result.FormattedText, "jsonc", opts);
        Assert.False(second.Changed);
        Assert.Equal(result.FormattedText, second.FormattedText);
    }

    [Fact]
    public void LocalDocumentFormatter_MalformedJsonc_ReturnsErrorWithoutCorruptingBuffer()
    {
        var broken = "{\"a\": [1, 2}";
        var result = LocalDocumentFormatter.Format(broken, "jsonc", new LocalFormatOptions());

        Assert.False(result.Changed);
        Assert.Equal("jsonc-local", result.FormatterName);
        Assert.Equal(broken, result.FormattedText);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void LocalDocumentFormatter_XmlMsBuildAndSvg_FormatsCleanlyAndLeavesMalformedXmlUntouched()
    {
        // .csproj without original XML declaration must NOT invent <?xml ...?>
        var csproj = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><!-- target --><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>";
        var csprojResult = LocalDocumentFormatter.Format(
            csproj,
            "plaintext",
            new LocalFormatOptions(TabSize: 2, InsertSpaces: true, Eol: "\n"),
            filePath: "Demo.csproj");

        Assert.True(csprojResult.Changed);
        Assert.Equal("xml-local", csprojResult.FormatterName);
        Assert.Null(csprojResult.ErrorMessage);
        Assert.DoesNotContain("<?xml", csprojResult.FormattedText);
        Assert.Contains("  <PropertyGroup>\n    <!-- target -->\n    <TargetFramework>net11.0</TargetFramework>\n  </PropertyGroup>\n", csprojResult.FormattedText);

        // SVG with XML declaration and namespaces preserves UTF-8 declaration
        var svg = "<?xml version=\"1.0\" encoding=\"utf-8\"?><svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><rect width=\"10\" height=\"10\" /></svg>";
        var svgResult = LocalDocumentFormatter.Format(svg, "svg", new LocalFormatOptions(TabSize: 2, InsertSpaces: true, Eol: "\n"));
        Assert.True(svgResult.Changed);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<svg ", svgResult.FormattedText);
        Assert.Contains("  <rect width=\"10\" height=\"10\" />\n", svgResult.FormattedText);

        // Malformed XML must NOT corrupt the buffer
        var brokenXml = "<Project><PropertyGroup><TargetFramework>net11.0</Project>";
        var brokenResult = LocalDocumentFormatter.Format(brokenXml, "xml", new LocalFormatOptions());
        Assert.False(brokenResult.Changed);
        Assert.Equal("xml-local", brokenResult.FormatterName);
        Assert.Equal(brokenXml, brokenResult.FormattedText);
        Assert.False(string.IsNullOrWhiteSpace(brokenResult.ErrorMessage));
    }

    [Fact]
    public void LocalDocumentFormatter_BraceLanguages_IndentsSwitchAndPreservesMultilineStringsVerbatim()
    {
        var csharpInput = string.Join(
            '\n',
            "public class Demo   ",
            "{",
            "public string Run(int x)",
            "{",
            "var raw = \"\"\"",
            "    keep this { unmatched }",
            "      exact raw indent  ",
            "    \"\"\";",
            "var verbatim = @\"line1 {",
            "  keep verbatim indent\";",
            "switch (x)",
            "{",
            "case 1:",
            "return raw;",
            "default:",
            "return verbatim;",
            "}",
            "}",
            "}");

        var result = LocalDocumentFormatter.Format(
            csharpInput,
            "csharp",
            new LocalFormatOptions(TabSize: 4, InsertSpaces: true, Eol: "\n", TrimTrailingWhitespace: true, InsertFinalNewline: true));

        Assert.True(result.Changed);
        Assert.Equal("brace-local", result.FormatterName);

        var expected = string.Join(
            '\n',
            "public class Demo",
            "{",
            "    public string Run(int x)",
            "    {",
            "        var raw = \"\"\"",
            "    keep this { unmatched }",
            "      exact raw indent  ",
            "    \"\"\";",
            "        var verbatim = @\"line1 {",
            "  keep verbatim indent\";",
            "        switch (x)",
            "        {",
            "            case 1:",
            "                return raw;",
            "            default:",
            "                return verbatim;",
            "        }",
            "    }",
            "}",
            string.Empty);

        Assert.Equal(expected, result.FormattedText);

        // TypeScript template string interior lines must remain verbatim too
        var tsInput = "function render() {\nconst tpl = `\n  keep {\n    template\n`;\nreturn tpl;\n}";
        var tsResult = LocalDocumentFormatter.Format(tsInput, "typescript", new LocalFormatOptions(TabSize: 2, InsertSpaces: true, Eol: "\n"));
        Assert.Contains("  const tpl = `\n  keep {\n    template\n`;\n  return tpl;\n}\n", tsResult.FormattedText);

        // Rust lifetimes and nested block comments do not break brace indentation
        var rustInput = "fn f<'a>(s: &'a str) -> &'a str {\n/* outer /* inner } */ */\ns\n}";
        var rustResult = LocalDocumentFormatter.Format(rustInput, "rust", new LocalFormatOptions(TabSize: 4, InsertSpaces: true, Eol: "\n"));
        Assert.Contains("    /* outer /* inner } */ */\n    s\n}\n", rustResult.FormattedText);
    }

    [Fact]
    public void LocalDocumentFormatter_IndentationSensitiveLanguages_NeverCorruptLeadingIndent()
    {
        var python = "def calc(x):   \r\n    if x > 0:\t\r\n        return x  \r\n    return 0";
        var pyResult = LocalDocumentFormatter.Format(python, "python", new LocalFormatOptions(Eol: "\n", TrimTrailingWhitespace: true, InsertFinalNewline: true));

        Assert.True(pyResult.Changed);
        Assert.Equal("whitespace-local", pyResult.FormatterName);
        Assert.Equal("def calc(x):\n    if x > 0:\n        return x\n    return 0\n", pyResult.FormattedText);

        var yaml = "services:  \n  api:\n    image: app:latest\t";
        var yamlResult = LocalDocumentFormatter.Format(yaml, "yaml", new LocalFormatOptions(Eol: "\n"));
        Assert.Equal("services:\n  api:\n    image: app:latest\n", yamlResult.FormattedText);

        var makefile = "build:  \n\tdotnet build  ";
        var mkResult = LocalDocumentFormatter.Format(makefile, null, new LocalFormatOptions(Eol: "\n"), filePath: "Makefile");
        Assert.Equal("build:\n\tdotnet build\n", mkResult.FormattedText);
    }

    // =========================================================================
    // 3. WorkspaceTestDiscoveryService Tests
    // =========================================================================

    [Fact]
    public void WorkspaceTestDiscoveryService_DiscoversAllFiveLanguagesWithExactLineNumbersAndSkipsIgnoredDirs()
    {
        // 1. .NET (xUnit + NUnit + MSTest + commented/string decoys)
        WriteFile("dotnet/Demo.Tests/Demo.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.0.0" />
                <PackageReference Include="xunit" Version="2.9.3" />
              </ItemGroup>
            </Project>
            """);

        WriteFile("dotnet/Demo.Tests/CalculatorTests.cs", """
            namespace Demo.Tests;

            public sealed class CalculatorTests
            {
                // [Fact]
                // public void CommentedOut_NotDiscovered() {}

                [Fact]
                public void Add_Works()
                {
                    var decoy = "[Fact] public void StringDecoy() {}";
                }

                [Theory]
                [InlineData(1, 2)]
                public async Task Multiply_Works(int a, int b)
                {
                    await Task.CompletedTask;
                }

                [NUnit.Framework.Test]
                public void NUnit_Style() => Assert.True(true);
            }
            """);

        // 2. JS / TS
        WriteFile("web/package.json", """{"devDependencies": {"vitest": "^2.0.0"}}""");
        WriteFile("web/math.test.ts", """
            // it('commented out', () => {});
            describe('Math', () => {
                it('adds two numbers', () => {
                    const matched = /abc/.test('abc');
                });

                test.skip('subtracts later', () => {});
            });

            test('top level check', () => {});
            """);

        // 3. Python
        WriteFile("py/pyproject.toml", "[tool.pytest.ini_options]\n");
        WriteFile("py/test_calc.py", """"
            # def test_commented(): pass
            """
            def test_in_docstring():
                pass
            """

            def test_top_level():
                assert True

            class TestCalculator:
                def test_multiply(self):
                    assert 2 * 3 == 6

                async def test_divide(self):
                    assert 6 / 2 == 3
            """");

        // 4. Go
        WriteFile("goapp/go.mod", "module example.com/goapp\n\ngo 1.23\n");
        WriteFile("goapp/calc_test.go", """
            package goapp

            import "testing"

            // func TestCommented(t *testing.T) {}

            func testHelper(t *testing.T) {}

            func TestAdd(t *testing.T) {}

            func TestSubtract(_ *testing.T) {}
            """);

        // 5. Rust
        WriteFile("rustapp/Cargo.toml", "[package]\nname = \"rustapp\"\nversion = \"0.1.0\"\n");
        WriteFile("rustapp/src/lib.rs", """
            #[cfg(test)]
            mod tests {
                // #[test]
                // fn commented_test() {}

                #[test]
                fn it_works() {
                    assert_eq!(2 + 2, 4);
                }

                #[tokio::test]
                #[ignore]
                pub async fn async_works() {
                    assert!(true);
                }
            }
            """);

        // 6. Ignored directories that MUST be skipped
        WriteFile("node_modules/fake/ignored.test.js", "test('must not appear', () => {});");
        WriteFile("dotnet/Demo.Tests/bin/Debug/Ignored.cs", "class C { [Fact] public void Bad() {} }");
        WriteFile("dotnet/Demo.Tests/obj/Ignored.cs", "class C { [Fact] public void Bad() {} }");
        WriteFile(".git/test_ignored.py", "def test_bad(): pass");
        WriteFile("rustapp/target/debug/ignored.rs", "#[test] fn bad() {}");
        WriteFile(".venv/test_venv.py", "def test_bad(): pass");

        var discovery = new WorkspaceTestDiscoveryService();
        var snapshot = discovery.Discover(_tempRoot.FullName);

        Assert.Equal(5, snapshot.Roots.Count);
        Assert.Equal(
            [
                WorkspaceTestFramework.DotNet,
                WorkspaceTestFramework.Node,
                WorkspaceTestFramework.Python,
                WorkspaceTestFramework.Go,
                WorkspaceTestFramework.Rust,
            ],
            snapshot.Roots.Select(static r => r.Framework).ToArray());

        // Verify .NET leaves + exact 1-based line numbers + FQNs
        var dotNetLeaves = CollectLeaves(snapshot.Roots[0]);
        Assert.Equal(3, dotNetLeaves.Count);
        Assert.Collection(
            dotNetLeaves,
            t =>
            {
                Assert.Equal("Add_Works", t.Label);
                Assert.Equal("Demo.Tests.CalculatorTests.Add_Works", t.FullyQualifiedName);
                Assert.Equal(9, t.LineNumber);
                Assert.EndsWith("Demo.Tests.csproj", t.ProjectOrSuitePath);
            },
            t =>
            {
                Assert.Equal("Multiply_Works", t.Label);
                Assert.Equal("Demo.Tests.CalculatorTests.Multiply_Works", t.FullyQualifiedName);
                Assert.Equal(16, t.LineNumber);
            },
            t =>
            {
                Assert.Equal("NUnit_Style", t.Label);
                Assert.Equal("Demo.Tests.CalculatorTests.NUnit_Style", t.FullyQualifiedName);
                Assert.Equal(22, t.LineNumber);
            });

        // Verify JS/TS leaves (including nested describe, skipping regex.test)
        var nodeLeaves = CollectLeaves(snapshot.Roots[1]);
        Assert.Equal(3, nodeLeaves.Count);
        Assert.Contains(nodeLeaves, t => t.Label == "adds two numbers" && t.FullyQualifiedName == "Math adds two numbers" && t.LineNumber == 3);
        Assert.Contains(nodeLeaves, t => t.Label == "subtracts later" && t.FullyQualifiedName == "Math subtracts later" && t.LineNumber == 7);
        Assert.Contains(nodeLeaves, t => t.Label == "top level check" && t.FullyQualifiedName == "top level check" && t.LineNumber == 10);

        // Verify Python leaves
        var pyLeaves = CollectLeaves(snapshot.Roots[2]);
        Assert.Equal(3, pyLeaves.Count);
        Assert.Contains(pyLeaves, t => t.Label == "test_multiply" && t.FullyQualifiedName == "py/test_calc.py::TestCalculator::test_multiply" && t.LineNumber == 11);
        Assert.Contains(pyLeaves, t => t.Label == "test_divide" && t.FullyQualifiedName == "py/test_calc.py::TestCalculator::test_divide" && t.LineNumber == 14);
        Assert.Contains(pyLeaves, t => t.Label == "test_top_level" && t.FullyQualifiedName == "py/test_calc.py::test_top_level" && t.LineNumber == 7);

        // Verify Go leaves
        var goLeaves = CollectLeaves(snapshot.Roots[3]);
        Assert.Equal(2, goLeaves.Count);
        Assert.Contains(goLeaves, t => t.Label == "TestAdd" && t.LineNumber == 9);
        Assert.Contains(goLeaves, t => t.Label == "TestSubtract" && t.LineNumber == 11);

        // Verify Rust leaves
        var rustLeaves = CollectLeaves(snapshot.Roots[4]);
        Assert.Equal(2, rustLeaves.Count);
        Assert.Contains(rustLeaves, t => t.Label == "it_works" && t.FullyQualifiedName == "tests::it_works" && t.LineNumber == 7);
        Assert.Contains(rustLeaves, t => t.Label == "async_works" && t.FullyQualifiedName == "tests::async_works" && t.LineNumber == 13);

        Assert.Equal(13, snapshot.Summary.Total);
        Assert.Equal(0, snapshot.Summary.Passed);
        Assert.Equal(0, snapshot.Summary.Failed);

        // Determinism check: second scan produces identical node IDs in identical order.
        var snapshot2 = discovery.Discover(_tempRoot.FullName);
        Assert.Equal(
            CollectLeaves(snapshot).Select(static n => n.Id),
            CollectLeaves(snapshot2).Select(static n => n.Id));
    }

    [Fact]
    public void WorkspaceTestDiscoveryService_EnforcesFileCountAndFileSizeBounds()
    {
        for (var i = 0; i < 10; i++)
        {
            WriteFile($"t{i:D2}_test.go", $"package p\nimport \"testing\"\nfunc TestItem{i}(t *testing.T) {{}}\n");
        }

        // Write a file larger than a 2 KB custom limit.
        WriteFile("huge_test.go", "package p\nimport \"testing\"\n// " + new string('x', 4096) + "\nfunc TestHuge(t *testing.T) {}\n");

        // Alphabetically, huge_test.go is scanned first (and skipped by MaxFileSizeBytes),
        // followed by t00..t02_test.go before hitting MaxScannedFiles = 4.
        var bounded = new WorkspaceTestDiscoveryService(new WorkspaceTestDiscoveryOptions(MaxScannedFiles: 4, MaxFileSizeBytes: 2048));
        var snapshot = bounded.Discover(_tempRoot.FullName);
        var leaves = CollectLeaves(snapshot);

        Assert.Equal(3, leaves.Count);
        Assert.DoesNotContain(leaves, static l => l.Label == "TestHuge");

        // With generous file count bound, all 10 small files are discovered while huge_test.go is still skipped.
        var sizeOnlyBounded = new WorkspaceTestDiscoveryService(new WorkspaceTestDiscoveryOptions(MaxScannedFiles: 100, MaxFileSizeBytes: 2048));
        var sizeOnlyLeaves = CollectLeaves(sizeOnlyBounded.Discover(_tempRoot.FullName));
        Assert.Equal(10, sizeOnlyLeaves.Count);
        Assert.DoesNotContain(sizeOnlyLeaves, static l => l.Label == "TestHuge");
    }

    // =========================================================================
    // 4. WorkspaceTestRunnerService Tests (TRX, Stack Frames, Multi-Language, Cancellation)
    // =========================================================================

    [Fact]
    public void WorkspaceTestRunnerService_ParseStackFrames_HandlesDotNetJsPythonGoAndRustUnixAndWindowsPaths()
    {
        var trace = string.Join(
            '\n',
            "   at Demo.Tests.CalcTests.Add() in /Users/dev/repo/tests/CalcTests.cs:line 42",
            "   at Demo.Tests.CalcTests.Sub() in C:\\work\\my repo\\CalcTests.cs:line 88",
            "    at Object.<anonymous> (/Users/dev/web/math.test.ts:15:12)",
            "    at Context.<anonymous> (C:\\dev\\web\\math.test.ts:23:7)",
            "    at file:///Users/dev/web/entry.ts:9:3",
            "    at node:internal/timers:512:7",
            "  File \"/Users/dev/py/test_calc.py\", line 27, in test_add",
            "  File \"C:\\dev\\py\\test_calc.py\", line 31, in test_sub",
            "    calc_test.go:19: expected 4, got 5",
            "    /Users/dev/go/calc_test.go:24 +0x45",
            "thread 'tests::it_fails' panicked at src/lib.rs:51:9:");

        var frames = WorkspaceTestRunnerService.ParseStackFrames(trace);

        Assert.Equal(10, frames.Count);
        Assert.Equal(("/Users/dev/repo/tests/CalcTests.cs", 42), (frames[0].FilePath, frames[0].LineNumber));
        Assert.Equal(("C:\\work\\my repo\\CalcTests.cs", 88), (frames[1].FilePath, frames[1].LineNumber));
        Assert.Equal(("/Users/dev/web/math.test.ts", 15), (frames[2].FilePath, frames[2].LineNumber));
        Assert.Equal(("C:\\dev\\web\\math.test.ts", 23), (frames[3].FilePath, frames[3].LineNumber));
        Assert.Equal(("/Users/dev/web/entry.ts", 9), (frames[4].FilePath, frames[4].LineNumber));
        Assert.Equal(("/Users/dev/py/test_calc.py", 27), (frames[5].FilePath, frames[5].LineNumber));
        Assert.Equal(("C:\\dev\\py\\test_calc.py", 31), (frames[6].FilePath, frames[6].LineNumber));
        Assert.Equal(("calc_test.go", 19), (frames[7].FilePath, frames[7].LineNumber));
        Assert.Equal(("/Users/dev/go/calc_test.go", 24), (frames[8].FilePath, frames[8].LineNumber));
        Assert.Equal(("src/lib.rs", 51), (frames[9].FilePath, frames[9].LineNumber));
    }

    [Fact]
    public void WorkspaceTestRunnerService_ParseTrxXml_MapsDefinitionsOutcomesDurationsAndStackFrames()
    {
        const string trxXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun id="11111111-1111-1111-1111-111111111111" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="id-1" testName="Add_Works" outcome="Passed" duration="00:00:00.0155000" />
                <UnitTestResult testId="id-2" testName="Divide_Fails" outcome="Failed" duration="00:00:00.0420000">
                  <Output>
                    <ErrorInfo>
                      <Message>Assert.Equal() Failure: Expected 2, Actual 3</Message>
                      <StackTrace>   at Demo.Tests.CalcTests.Divide_Fails() in /repo/CalcTests.cs:line 31
               at Demo.Tests.Helper.Check() in C:\repo\Helper.cs:line 12</StackTrace>
                    </ErrorInfo>
                  </Output>
                </UnitTestResult>
                <UnitTestResult testId="id-3" testName="Skipped_Test" outcome="NotExecuted" duration="00:00:00.0000000" />
              </Results>
              <TestDefinitions>
                <UnitTest id="id-1" name="Add_Works">
                  <TestMethod className="Demo.Tests.CalcTests, Demo.Tests" name="Add_Works" />
                </UnitTest>
                <UnitTest id="id-2" name="Divide_Fails">
                  <TestMethod className="Demo.Tests.CalcTests, Demo.Tests" name="Divide_Fails" />
                </UnitTest>
                <UnitTest id="id-3" name="Skipped_Test">
                  <TestMethod className="Demo.Tests.CalcTests, Demo.Tests" name="Skipped_Test" />
                </UnitTest>
              </TestDefinitions>
            </TestRun>
            """;

        var outcomes = WorkspaceTestRunnerService.ParseTrxXml(trxXml);

        Assert.Equal(3, outcomes.Count);

        Assert.Equal("Demo.Tests.CalcTests.Add_Works", outcomes[0].FullyQualifiedName);
        Assert.Equal(WorkspaceTestRunState.Passed, outcomes[0].State);
        Assert.NotNull(outcomes[0].DurationMs);
        Assert.InRange(outcomes[0].DurationMs!.Value, 15.4, 15.6);

        Assert.Equal("Demo.Tests.CalcTests.Divide_Fails", outcomes[1].FullyQualifiedName);
        Assert.Equal(WorkspaceTestRunState.Failed, outcomes[1].State);
        Assert.Equal("Assert.Equal() Failure: Expected 2, Actual 3", outcomes[1].ErrorMessage);
        Assert.NotNull(outcomes[1].StackFrames);
        Assert.Equal(2, outcomes[1].StackFrames!.Count);
        Assert.Equal(("/repo/CalcTests.cs", 31), (outcomes[1].StackFrames![0].FilePath, outcomes[1].StackFrames![0].LineNumber));
        Assert.Equal(("C:\\repo\\Helper.cs", 12), (outcomes[1].StackFrames![1].FilePath, outcomes[1].StackFrames![1].LineNumber));

        Assert.Equal("Demo.Tests.CalcTests.Skipped_Test", outcomes[2].FullyQualifiedName);
        Assert.Equal(WorkspaceTestRunState.Skipped, outcomes[2].State);
    }

    [Fact]
    public async Task WorkspaceTestRunnerService_RunAsync_DotNetTrxMappingFilterAndTempFileCleanup()
    {
        var csprojPath = WriteFile("Demo.Tests/Demo.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><PackageReference Include="xunit" Version="2.9.3" /></ItemGroup>
            </Project>
            """);
        WriteFile("Demo.Tests/MathTests.cs", """
            namespace Demo.Tests;
            public class MathTests
            {
                [Fact]
                public void Pass_Case() {}

                [Fact]
                public void Fail_Case() {}

                [Fact]
                public void Skip_Case() {}
            }
            """);

        var discovery = new WorkspaceTestDiscoveryService();
        var initial = discovery.Discover(_tempRoot.FullName);
        var leaves = CollectLeaves(initial);
        Assert.Equal(3, leaves.Count);

        string? capturedTrxPath = null;
        TestProcessRequest? capturedRequest = null;

        var fakeRunner = new FakeTestProcessRunner((req, onLine, _) =>
        {
            capturedRequest = req;
            var loggerArg = req.Arguments.FirstOrDefault(static a => a.StartsWith("trx;LogFileName=", StringComparison.Ordinal));
            Assert.NotNull(loggerArg);
            capturedTrxPath = loggerArg!["trx;LogFileName=".Length..];
            onLine?.Invoke("Running dotnet test...");

            const string trx = """
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="1" testName="Pass_Case" outcome="Passed" duration="00:00:00.0100000" />
                    <UnitTestResult testId="2" testName="Fail_Case" outcome="Failed" duration="00:00:00.0250000">
                      <Output><ErrorInfo>
                        <Message>Expected 1, got 2</Message>
                        <StackTrace>   at Demo.Tests.MathTests.Fail_Case() in /tmp/MathTests.cs:line 8</StackTrace>
                      </ErrorInfo></Output>
                    </UnitTestResult>
                    <UnitTestResult testId="3" testName="Skip_Case" outcome="NotExecuted" duration="00:00:00.0000000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="1" name="Pass_Case"><TestMethod className="Demo.Tests.MathTests, Demo.Tests" name="Pass_Case" /></UnitTest>
                    <UnitTest id="2" name="Fail_Case"><TestMethod className="Demo.Tests.MathTests, Demo.Tests" name="Fail_Case" /></UnitTest>
                    <UnitTest id="3" name="Skip_Case"><TestMethod className="Demo.Tests.MathTests, Demo.Tests" name="Skip_Case" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """;
            File.WriteAllText(capturedTrxPath, trx);
            return Task.FromResult(new TestProcessResult(1, "Failed: 1", string.Empty, TimeSpan.FromMilliseconds(35)));
        });

        List<WorkspaceTestSnapshot> progressUpdates = [];
        List<string> outputLines = [];
        var runner = new WorkspaceTestRunnerService(fakeRunner);

        var finalSnapshot = await runner.RunAsync(initial, null, progressUpdates.Add, outputLines.Add, CancellationToken.None);

        Assert.NotNull(capturedRequest);
        Assert.Equal("dotnet", capturedRequest!.FileName);
        Assert.Contains("test", capturedRequest.Arguments);
        Assert.Contains(csprojPath, capturedRequest.Arguments);
        Assert.Contains("--no-restore", capturedRequest.Arguments);
        Assert.DoesNotContain("--filter", capturedRequest.Arguments);

        // Temp TRX file MUST be deleted in finally!
        Assert.NotNull(capturedTrxPath);
        Assert.False(File.Exists(capturedTrxPath));
        Assert.False(Directory.Exists(Path.GetDirectoryName(capturedTrxPath)!));

        // Progress lifecycle: Queued -> Running -> Final
        Assert.True(progressUpdates.Count >= 3);
        Assert.Equal(3, progressUpdates[0].Summary.Running);
        Assert.Single(outputLines);

        // Final summary & individual leaf assertions
        Assert.Equal(3, finalSnapshot.Summary.Total);
        Assert.Equal(1, finalSnapshot.Summary.Passed);
        Assert.Equal(1, finalSnapshot.Summary.Failed);
        Assert.Equal(1, finalSnapshot.Summary.Skipped);
        Assert.Equal(0, finalSnapshot.Summary.Running);

        var finalLeaves = CollectLeaves(finalSnapshot);
        var passLeaf = finalLeaves.Single(static l => l.Label == "Pass_Case");
        var failLeaf = finalLeaves.Single(static l => l.Label == "Fail_Case");
        var skipLeaf = finalLeaves.Single(static l => l.Label == "Skip_Case");

        Assert.Equal(WorkspaceTestRunState.Passed, passLeaf.State);
        Assert.Equal(10.0, passLeaf.DurationMs);
        Assert.Equal(WorkspaceTestRunState.Failed, failLeaf.State);
        Assert.Equal("Expected 1, got 2", failLeaf.ErrorMessage);
        Assert.NotNull(failLeaf.StackFrames);
        Assert.Equal(("/tmp/MathTests.cs", 8), (failLeaf.StackFrames![0].FilePath, failLeaf.StackFrames![0].LineNumber));
        Assert.Equal(WorkspaceTestRunState.Skipped, skipLeaf.State);

        // Targeted single-test run MUST pass --filter FullyQualifiedName~...
        TestProcessRequest? filteredReq = null;
        var filterFake = new FakeTestProcessRunner((req, _, _) =>
        {
            filteredReq = req;
            var loggerArg = req.Arguments.First(static a => a.StartsWith("trx;LogFileName=", StringComparison.Ordinal));
            var trxFile = loggerArg["trx;LogFileName=".Length..];
            File.WriteAllText(trxFile, """
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="1" testName="Pass_Case" outcome="Passed" duration="00:00:00.0050000" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="1" name="Pass_Case"><TestMethod className="Demo.Tests.MathTests, Demo.Tests" name="Pass_Case" /></UnitTest>
                  </TestDefinitions>
                </TestRun>
                """);
            return Task.FromResult(new TestProcessResult(0, string.Empty, string.Empty, TimeSpan.FromMilliseconds(5)));
        });

        var filteredRunner = new WorkspaceTestRunnerService(filterFake);
        var singleResult = await filteredRunner.RunAsync(initial, [passLeaf.Id], null, null, CancellationToken.None);

        Assert.NotNull(filteredReq);
        var filterIdx = filteredReq!.Arguments.ToList().IndexOf("--filter");
        Assert.True(filterIdx >= 0);
        Assert.Equal("FullyQualifiedName~Demo.Tests.MathTests.Pass_Case", filteredReq.Arguments[filterIdx + 1]);
        Assert.Equal(1, singleResult.Summary.Passed);
    }

    [Fact]
    public async Task WorkspaceTestRunnerService_RunAsync_NodePythonGoAndRust_ParsesOutputsAndUpdatesStates()
    {
        WriteFile("web/package.json", """{"devDependencies": {"vitest": "^2.0.0"}}""");
        WriteFile("web/calc.test.ts", """
            describe('Calc', () => {
                it('adds', () => {});
                it('fails', () => {});
            });
            """);
        WriteFile("py/test_suite.py", """
            def test_ok(): pass
            def test_bad(): pass
            """);
        WriteFile("goapp/go.mod", "module example.com/goapp\n");
        WriteFile("goapp/calc_test.go", """
            package goapp
            import "testing"
            func TestGoOk(t *testing.T) {}
            func TestGoFail(t *testing.T) {}
            """);
        WriteFile("rustapp/Cargo.toml", "[package]\nname = \"rustapp\"\nversion = \"0.1.0\"\n");
        WriteFile("rustapp/src/lib.rs", """
            mod tests {
                #[test]
                fn rust_ok() {}
                #[test]
                fn rust_fail() {}
            }
            """);

        var snapshot = new WorkspaceTestDiscoveryService().Discover(_tempRoot.FullName);
        Assert.Equal(8, snapshot.Summary.Total);

        List<TestProcessRequest> requests = [];
        var fake = new FakeTestProcessRunner((req, _, _) =>
        {
            requests.Add(req);
            return req.FileName switch
            {
                "npx" => Task.FromResult(new TestProcessResult(
                    1,
                    " ✓ Calc adds (5 ms)\n × Calc fails (11 ms)\n    at Object.<anonymous> (/web/calc.test.ts:3:5)\n",
                    string.Empty,
                    TimeSpan.FromMilliseconds(20))),
                "pytest" => Task.FromResult(new TestProcessResult(
                    1,
                    "PASSED py/test_suite.py::test_ok\nFAILED py/test_suite.py::test_bad - AssertionError: boom\n  File \"/py/test_suite.py\", line 2, in test_bad\n",
                    string.Empty,
                    TimeSpan.FromMilliseconds(20))),
                "go" => Task.FromResult(new TestProcessResult(
                    1,
                    "=== RUN   TestGoOk\n--- PASS: TestGoOk (0.01s)\n=== RUN   TestGoFail\n    calc_test.go:4: expected 1\n--- FAIL: TestGoFail (0.02s)\n",
                    string.Empty,
                    TimeSpan.FromMilliseconds(30))),
                "cargo" => Task.FromResult(new TestProcessResult(
                    1,
                    "test tests::rust_ok ... ok\ntest tests::rust_fail ... FAILED\n\n---- tests::rust_fail stdout ----\nthread 'tests::rust_fail' panicked at src/lib.rs:5:5:\nassertion failed\n\nfailures:\n    tests::rust_fail\n",
                    string.Empty,
                    TimeSpan.FromMilliseconds(40))),
                _ => throw new InvalidOperationException($"Unexpected command: {req.FileName}"),
            };
        });

        var runner = new WorkspaceTestRunnerService(fake);
        var updated = await runner.RunAsync(snapshot, null, null, null, CancellationToken.None);

        Assert.Equal(4, requests.Count);
        Assert.Contains(requests, static r => r.FileName == "npx" && r.Arguments.Contains("vitest"));
        Assert.Contains(requests, static r => r.FileName == "pytest" && r.Arguments.Contains("-q"));
        Assert.Contains(requests, static r => r.FileName == "go" && r.Arguments.Contains("-v"));
        Assert.Contains(requests, static r => r.FileName == "cargo" && r.Arguments.Contains("test"));

        Assert.Equal(8, updated.Summary.Total);
        Assert.Equal(4, updated.Summary.Passed);
        Assert.Equal(4, updated.Summary.Failed);
        Assert.Equal(0, updated.Summary.Running);

        var allLeaves = CollectLeaves(updated);
        Assert.Equal(WorkspaceTestRunState.Passed, allLeaves.Single(static l => l.Label == "adds").State);
        Assert.Equal(WorkspaceTestRunState.Failed, allLeaves.Single(static l => l.Label == "fails").State);
        Assert.NotNull(allLeaves.Single(static l => l.Label == "fails").StackFrames);

        Assert.Equal(WorkspaceTestRunState.Passed, allLeaves.Single(static l => l.Label == "test_ok").State);
        Assert.Equal(WorkspaceTestRunState.Failed, allLeaves.Single(static l => l.Label == "test_bad").State);
        Assert.Contains("AssertionError", allLeaves.Single(static l => l.Label == "test_bad").ErrorMessage);

        Assert.Equal(WorkspaceTestRunState.Passed, allLeaves.Single(static l => l.Label == "TestGoOk").State);
        var goFail = allLeaves.Single(static l => l.Label == "TestGoFail");
        Assert.Equal(WorkspaceTestRunState.Failed, goFail.State);
        Assert.NotNull(goFail.StackFrames);
        Assert.Equal(("calc_test.go", 4), (goFail.StackFrames![0].FilePath, goFail.StackFrames![0].LineNumber));

        Assert.Equal(WorkspaceTestRunState.Passed, allLeaves.Single(static l => l.Label == "rust_ok").State);
        var rustFail = allLeaves.Single(static l => l.Label == "rust_fail");
        Assert.Equal(WorkspaceTestRunState.Failed, rustFail.State);
        Assert.NotNull(rustFail.StackFrames);
        Assert.Equal(("src/lib.rs", 5), (rustFail.StackFrames![0].FilePath, rustFail.StackFrames![0].LineNumber));
    }

    [Fact]
    public async Task WorkspaceTestRunnerService_RunAsync_AggregatesTheoryRowsAndBuildsTargetedFiltersAcrossFrameworks()
    {
        WriteFile("dotnet/App.Tests/App.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><PackageReference Include="xunit" Version="2.9.3" /></ItemGroup>
            </Project>
            """);
        WriteFile("dotnet/App.Tests/TheoryTests.cs", """
            namespace App.Tests;
            public class TheoryTests
            {
                [Theory]
                [InlineData(1)]
                [InlineData(2)]
                public void Check_Value(int v) {}

                [Fact]
                public void Other_Test() {}
            }
            """);
        WriteFile("jestapp/package.json", """{"devDependencies": {"jest": "^29.0.0"}}""");
        WriteFile("jestapp/sum.spec.js", """
            test('first', () => {});
            test('second', () => {});
            """);
        WriteFile("goapp/go.mod", "module example.com/goapp\n");
        WriteFile("goapp/a_test.go", """
            package goapp
            import "testing"
            func TestOne(t *testing.T) {}
            func TestTwo(t *testing.T) {}
            """);
        WriteFile("pyapp/test_sub.py", """
            def test_alpha(): pass
            def test_beta(): pass
            """);
        WriteFile("rustapp/Cargo.toml", "[package]\nname = \"r\"\nversion = \"0.1.0\"\n");
        WriteFile("rustapp/src/lib.rs", """
            mod unit {
                #[test]
                fn one() {}
                #[test]
                fn two() {}
            }
            """);

        var snapshot = new WorkspaceTestDiscoveryService().Discover(_tempRoot.FullName);
        var leaves = CollectLeaves(snapshot);

        var theoryLeaf = leaves.Single(static l => l.Label == "Check_Value");
        var jestLeaf = leaves.Single(static l => l.Label == "first");
        var goLeaf = leaves.Single(static l => l.Label == "TestOne");
        var pyLeaf = leaves.Single(static l => l.Label == "test_alpha");
        var rustLeaf = leaves.Single(static l => l.Label == "one");

        List<TestProcessRequest> requests = [];
        var fake = new FakeTestProcessRunner((req, _, _) =>
        {
            requests.Add(req);
            if (req.FileName == "dotnet")
            {
                var loggerArg = req.Arguments.First(static a => a.StartsWith("trx;LogFileName=", StringComparison.Ordinal));
                var trxFile = loggerArg["trx;LogFileName=".Length..];
                File.WriteAllText(trxFile, """
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                      <Results>
                        <UnitTestResult testId="t1" testName="App.Tests.TheoryTests.Check_Value(v: 1)" outcome="Passed" duration="00:00:00.0100000" />
                        <UnitTestResult testId="t2" testName="App.Tests.TheoryTests.Check_Value(v: 2)" outcome="Failed" duration="00:00:00.0150000">
                          <Output><ErrorInfo>
                            <Message>Value 2 rejected</Message>
                            <StackTrace>   at App.Tests.TheoryTests.Check_Value(Int32 v) in /repo/TheoryTests.cs:line 7</StackTrace>
                          </ErrorInfo></Output>
                        </UnitTestResult>
                      </Results>
                      <TestDefinitions>
                        <UnitTest id="t1" name="Check_Value"><TestMethod className="App.Tests.TheoryTests, App.Tests" name="Check_Value" /></UnitTest>
                        <UnitTest id="t2" name="Check_Value"><TestMethod className="App.Tests.TheoryTests, App.Tests" name="Check_Value" /></UnitTest>
                      </TestDefinitions>
                    </TestRun>
                    """);
                return Task.FromResult(new TestProcessResult(1, string.Empty, string.Empty, TimeSpan.FromMilliseconds(25)));
            }

            if (req.FileName == "npx")
            {
                return Task.FromResult(new TestProcessResult(0, " ✓ first (4 ms)\n", string.Empty, TimeSpan.FromMilliseconds(4)));
            }

            if (req.FileName == "go")
            {
                return Task.FromResult(new TestProcessResult(0, "=== RUN   TestOne\n--- PASS: TestOne (0.00s)\n", string.Empty, TimeSpan.FromMilliseconds(5)));
            }

            if (req.FileName == "pytest")
            {
                return Task.FromResult(new TestProcessResult(0, "pyapp/test_sub.py::test_alpha PASSED [100%]\n", string.Empty, TimeSpan.FromMilliseconds(5)));
            }

            if (req.FileName == "cargo")
            {
                return Task.FromResult(new TestProcessResult(0, "test unit::one ... ok\n", string.Empty, TimeSpan.FromMilliseconds(5)));
            }

            throw new InvalidOperationException($"Unexpected executable: {req.FileName}");
        });

        var runner = new WorkspaceTestRunnerService(fake);
        var updated = await runner.RunAsync(
            snapshot,
            [theoryLeaf.Id, jestLeaf.Id, goLeaf.Id, pyLeaf.Id, rustLeaf.Id],
            null,
            null,
            CancellationToken.None);

        var updatedLeaves = CollectLeaves(updated);
        var updatedTheory = updatedLeaves.Single(static l => l.Label == "Check_Value");
        Assert.Equal(WorkspaceTestRunState.Failed, updatedTheory.State);
        Assert.NotNull(updatedTheory.DurationMs);
        Assert.InRange(updatedTheory.DurationMs!.Value, 24.9, 25.1);
        Assert.Equal("Value 2 rejected", updatedTheory.ErrorMessage);
        Assert.NotNull(updatedTheory.StackFrames);
        Assert.Equal(("/repo/TheoryTests.cs", 7), (updatedTheory.StackFrames![0].FilePath, updatedTheory.StackFrames![0].LineNumber));

        // Verify framework-specific targeted filter arguments
        Assert.Contains(requests, static r => r.FileName == "npx" && r.Arguments.Contains("jest") && r.Arguments.Contains("-t") && r.Arguments.Contains("first"));
        Assert.Contains(requests, static r => r.FileName == "go" && r.Arguments.Contains("-run") && r.Arguments.Contains("^(TestOne)$"));
        Assert.Contains(requests, static r => r.FileName == "pytest" && r.Arguments.Contains("-q") && r.Arguments.Contains("pyapp/test_sub.py::test_alpha"));
        Assert.Contains(requests, static r => r.FileName == "cargo" && r.Arguments.Contains("unit::one"));

        // Verify untouched siblings remain Idle
        Assert.Equal(WorkspaceTestRunState.Idle, updatedLeaves.Single(static l => l.Label == "Other_Test").State);
        Assert.Equal(WorkspaceTestRunState.Passed, updatedLeaves.Single(static l => l.Label == "first").State);
        Assert.Equal(WorkspaceTestRunState.Passed, updatedLeaves.Single(static l => l.Label == "TestOne").State);
        Assert.Equal(WorkspaceTestRunState.Passed, updatedLeaves.Single(static l => l.Label == "test_alpha").State);
        Assert.Equal(WorkspaceTestRunState.Passed, updatedLeaves.Single(static l => l.Label == "one").State);
    }

    [Fact]
    public void LocalDocumentFormatter_FormatsWorkspaceJsoncSlnxAndCssFilesByPathInference()
    {
        var workspaceFile = LocalDocumentFormatter.Format(
            "{\n// folders\n\"folders\":[{\"path\":\".\",},],}",
            languageId: null,
            new LocalFormatOptions(TabSize: 2, InsertSpaces: true, Eol: "\n"),
            filePath: "demo.code-workspace");
        Assert.Equal("jsonc-local", workspaceFile.FormatterName);
        Assert.True(workspaceFile.Changed);
        Assert.Contains("  // folders\n  \"folders\": [\n    {\n      \"path\": \".\",\n    },\n  ],\n}\n", workspaceFile.FormattedText);

        var slnx = LocalDocumentFormatter.Format(
            "<Solution><Project Path=\"src/App.csproj\" /></Solution>",
            languageId: null,
            new LocalFormatOptions(TabSize: 2, InsertSpaces: true, Eol: "\n"),
            filePath: "Demo.slnx");
        Assert.Equal("xml-local", slnx.FormatterName);
        Assert.Equal("<Solution>\n  <Project Path=\"src/App.csproj\" />\n</Solution>\n", slnx.FormattedText);

        var css = LocalDocumentFormatter.Format(
            ".btn {\n/* primary */\ncolor: red;\n&:hover {\ncolor: blue;\n}\n}",
            languageId: "scss",
            new LocalFormatOptions(TabSize: 2, InsertSpaces: true, Eol: "\n"));
        Assert.Equal("brace-local", css.FormatterName);
        Assert.Equal(".btn {\n  /* primary */\n  color: red;\n  &:hover {\n    color: blue;\n  }\n}\n", css.FormattedText);
    }

    [Fact]
    public async Task SystemTestProcessRunner_ExecutesRealCommandAndKillsProcessTreeOnCancellation()
    {
        var runner = new SystemTestProcessRunner();
        List<string> lines = [];

        var quickReq = new TestProcessRequest("dotnet", ["--version"], _tempRoot.FullName);
        var quickRes = await runner.RunAsync(quickReq, lines.Add, CancellationToken.None);

        Assert.False(quickRes.Cancelled);
        Assert.Equal(0, quickRes.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(quickRes.StandardOutput));
        Assert.NotEmpty(lines);

        // Start a long-running process and cancel promptly; verify process tree is terminated cleanly.
        var sleepReq = OperatingSystem.IsWindows()
            ? new TestProcessRequest("cmd", ["/c", "ping -n 30 127.0.0.1 >nul"], _tempRoot.FullName)
            : new TestProcessRequest("/bin/sh", ["-c", "sleep 30"], _tempRoot.FullName);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var cancelRes = await runner.RunAsync(sleepReq, null, cts.Token);

        Assert.True(cancelRes.Cancelled);
        Assert.True(cancelRes.Elapsed < TimeSpan.FromSeconds(5));
    }

    // =========================================================================
    // Test Helpers
    // =========================================================================

    private static List<WorkspaceTestNode> CollectLeaves(WorkspaceTestSnapshot snapshot)
    {
        List<WorkspaceTestNode> leaves = [];
        foreach (var root in snapshot.Roots)
        {
            CollectLeavesInto(root, leaves);
        }

        return leaves;
    }

    private static List<WorkspaceTestNode> CollectLeaves(WorkspaceTestNode root)
    {
        List<WorkspaceTestNode> leaves = [];
        CollectLeavesInto(root, leaves);
        return leaves;
    }

    private static void CollectLeavesInto(WorkspaceTestNode node, List<WorkspaceTestNode> target)
    {
        if (!node.IsContainer)
        {
            target.Add(node);
            return;
        }

        foreach (var child in node.Children)
        {
            CollectLeavesInto(child, target);
        }
    }

    private sealed class FakeTestProcessRunner(
        Func<TestProcessRequest, Action<string>?, CancellationToken, Task<TestProcessResult>> handler)
        : ITestProcessRunner
    {
        public Task<TestProcessResult> RunAsync(
            TestProcessRequest request,
            Action<string>? onOutputLine,
            CancellationToken ct) =>
            handler(request, onOutputLine, ct);
    }
}
