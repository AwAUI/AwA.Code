using System.Collections.Concurrent;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Tests;
using AwA.Code.Core;
using AwA.Code.Core.Editing;
using AwA.Code.Desktop;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;

namespace AwA.Code.Tests;

[Collection("Test collection for AwA.Code.Tests.WorkbenchTests")]
public sealed class Wave30EmmetTests : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly List<DirectoryInfo> tempDirectories = [];

    // -------------------------------------------------------------------------
    // 1. Core HTML Expansion: Boilerplate, Implicit Tags, Numbering, Operators,
    //    Attributes, Text, Aliases, Void Tags, Lorem, Safety Clamps, Closed AST
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("!")]
    [InlineData("html:5")]
    public void Expand_Html5Boilerplate_EmitsDoctypeMetaTitleAndBodyTabstops(string abbreviation)
    {
        var result = EmmetExpander.Expand(
            abbreviation,
            new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Html, IndentUnit: "\t", Eol: "\n"));

        Assert.True(result.Succeeded);
        Assert.Equal(EmmetSyntaxKind.Html, result.Syntax);
        Assert.Contains("<!DOCTYPE html>", result.ExpandedSnippet, StringComparison.Ordinal);
        Assert.Contains("<meta charset=\"UTF-8\">", result.ExpandedSnippet, StringComparison.Ordinal);
        Assert.Contains("name=\"viewport\"", result.ExpandedSnippet, StringComparison.Ordinal);
        Assert.Contains("<title>${1:Document}</title>", result.ExpandedSnippet, StringComparison.Ordinal);
        Assert.Contains("<body>\n\t$0\n</body>", result.ExpandedSnippet, StringComparison.Ordinal);

        Assert.Contains("<title>Document</title>", result.PlainPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("$0", result.PlainPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("${1:", result.PlainPreview, StringComparison.Ordinal);
    }

    [Fact]
    public void Expand_ImplicitTags_ResolveContextuallyFromParentElement()
    {
        var opts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Html, IndentUnit: "  ", Eol: "\n");

        var card = EmmetExpander.Expand(".card", opts);
        Assert.True(card.Succeeded);
        Assert.Equal("<div class=\"card\">$1</div>", card.ExpandedSnippet);
        Assert.Equal("<div class=\"card\"></div>", card.PlainPreview);

        var app = EmmetExpander.Expand("#app", opts);
        Assert.True(app.Succeeded);
        Assert.Equal("<div id=\"app\">$1</div>", app.ExpandedSnippet);

        var list = EmmetExpander.Expand("ul>.item*3", opts);
        Assert.True(list.Succeeded);
        Assert.Equal(
            "<ul>\n  <li class=\"item\"></li>\n  <li class=\"item\"></li>\n  <li class=\"item\"></li>\n</ul>",
            list.PlainPreview);

        var table = EmmetExpander.Expand("table>.row>.cell*2", opts);
        Assert.True(table.Succeeded);
        Assert.Equal(
            "<table>\n  <tr class=\"row\">\n    <td class=\"cell\"></td>\n    <td class=\"cell\"></td>\n  </tr>\n</table>",
            table.PlainPreview);

        var tbody = EmmetExpander.Expand("tbody>.r", opts);
        Assert.True(tbody.Succeeded);
        Assert.Equal("<tbody>\n  <tr class=\"r\"></tr>\n</tbody>", tbody.PlainPreview);

        var inlineSpanParents = new[] { "p", "a", "h1", "h6", "button", "label" };
        foreach (var parent in inlineSpanParents)
        {
            var res = EmmetExpander.Expand($"{parent}>.hl", opts);
            Assert.True(res.Succeeded, $"Expected {parent}>.hl to expand.");
            Assert.Contains("<span class=\"hl\"></span>", res.PlainPreview, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Expand_ClassesIdsAttributesTextOperatorsGroupingAndClimbUp()
    {
        var opts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Html, IndentUnit: "  ", Eol: "\n");

        var multi = EmmetExpander.Expand("section#app.card.p-4", opts);
        Assert.True(multi.Succeeded);
        Assert.Equal("<section id=\"app\" class=\"card p-4\">$1</section>", multi.ExpandedSnippet);
        Assert.Equal("<section id=\"app\" class=\"card p-4\"></section>", multi.PlainPreview);

        var attrs = EmmetExpander.Expand("a[href=\"/docs\" target=\"_blank\" disabled]{Docs}", opts);
        Assert.True(attrs.Succeeded);
        Assert.Equal("<a href=\"/docs\" target=\"_blank\" disabled>Docs</a>", attrs.ExpandedSnippet);
        Assert.Equal("<a href=\"/docs\" target=\"_blank\" disabled>Docs</a>", attrs.PlainPreview);

        var climbUp = EmmetExpander.Expand("div>header>h1+nav>a*2^^main>p", opts);
        Assert.True(climbUp.Succeeded);
        Assert.Equal(
            "<div>\n" +
            "  <header>\n" +
            "    <h1></h1>\n" +
            "    <nav>\n" +
            "      <a href=\"\"></a>\n" +
            "      <a href=\"\"></a>\n" +
            "    </nav>\n" +
            "  </header>\n" +
            "  <main>\n" +
            "    <p></p>\n" +
            "  </main>\n" +
            "</div>",
            climbUp.PlainPreview);

        var grouped = EmmetExpander.Expand("(header>h1)+(main>p)+footer", opts);
        Assert.True(grouped.Succeeded);
        Assert.Equal(
            "<header>\n  <h1></h1>\n</header>\n<main>\n  <p></p>\n</main>\n<footer></footer>",
            grouped.PlainPreview);

        var repeatedGroup = EmmetExpander.Expand("(dt{Term $}+dd{Def $})*2", opts);
        Assert.True(repeatedGroup.Succeeded);
        Assert.Equal(
            "<dt>Term 1</dt>\n<dd>Def 1</dd>\n<dt>Term 2</dt>\n<dd>Def 2</dd>",
            repeatedGroup.PlainPreview);
    }

    [Fact]
    public void Expand_ItemNumbering_SupportsPaddingReverseCustomStartAndClampGuard()
    {
        var opts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Html, IndentUnit: "  ", Eol: "\n");

        var padded = EmmetExpander.Expand("ul>li.item-$$*3", opts);
        Assert.True(padded.Succeeded);
        Assert.Equal(
            "<ul>\n  <li class=\"item-01\"></li>\n  <li class=\"item-02\"></li>\n  <li class=\"item-03\"></li>\n</ul>",
            padded.PlainPreview);

        var triplePad = EmmetExpander.Expand("li.n-$$$*2", opts);
        Assert.True(triplePad.Succeeded);
        Assert.Equal("<li class=\"n-001\"></li>\n<li class=\"n-002\"></li>", triplePad.PlainPreview);

        var reverse = EmmetExpander.Expand("ul>li.item-$@-*3", opts);
        Assert.True(reverse.Succeeded);
        Assert.Equal(
            "<ul>\n  <li class=\"item-3\"></li>\n  <li class=\"item-2\"></li>\n  <li class=\"item-1\"></li>\n</ul>",
            reverse.PlainPreview);

        var customStart = EmmetExpander.Expand("ul>li.item-$@5*3", opts);
        Assert.True(customStart.Succeeded);
        Assert.Equal(
            "<ul>\n  <li class=\"item-5\"></li>\n  <li class=\"item-6\"></li>\n  <li class=\"item-7\"></li>\n</ul>",
            customStart.PlainPreview);

        var reverseCustomStart = EmmetExpander.Expand("ul>li.item-$@-5*3", opts);
        Assert.True(reverseCustomStart.Succeeded);
        Assert.Equal(
            "<ul>\n  <li class=\"item-7\"></li>\n  <li class=\"item-6\"></li>\n  <li class=\"item-5\"></li>\n</ul>",
            reverseCustomStart.PlainPreview);

        var textNumbering = EmmetExpander.Expand("ul>li{Item $}*3", opts);
        Assert.True(textNumbering.Succeeded);
        Assert.Equal(
            "<ul>\n  <li>Item 1</li>\n  <li>Item 2</li>\n  <li>Item 3</li>\n</ul>",
            textNumbering.PlainPreview);

        // Escaped literal `$` inside `{...}` renders as `$` in PlainPreview and `\$` in snippet mode!
        var escapedDollar = EmmetExpander.Expand(@"p{Price \$5}", opts);
        Assert.True(escapedDollar.Succeeded);
        Assert.Equal("<p>Price $5</p>", escapedDollar.PlainPreview);
        Assert.Equal(@"<p>Price \$5</p>", escapedDollar.ExpandedSnippet);

        // XML custom tags & explicit self-closing `/`
        var xmlRes = EmmetExpander.Expand(
            "ItemGroup>PackageReference[Include=\"AwA\" Version=\"1.0\"]/",
            new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Xml, IndentUnit: "  ", Eol: "\n"));
        Assert.True(xmlRes.Succeeded);
        Assert.Equal(
            "<ItemGroup>\n  <PackageReference Include=\"AwA\" Version=\"1.0\" />\n</ItemGroup>",
            xmlRes.PlainPreview);

        // OOM clamp: *999999 must clamp safely to 100 items instead of allocating 1M nodes!
        var clamped = EmmetExpander.Expand("li*999999", opts);
        Assert.True(clamped.Succeeded);
        Assert.Equal(100, clamped.PlainPreview.Split('\n').Length);

        // Nested OOM bomb: (ul>li*50)*50 exceeds MaxTotalRenderedNodes (500) and fails cleanly without OOM!
        var nestedBomb = EmmetExpander.Expand("(ul>li*50)*50", opts);
        Assert.False(nestedBomb.Succeeded);
    }

    [Fact]
    public void Expand_TagAliasesVoidElementsAndDeterministicLorem()
    {
        var htmlOpts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Html, IndentUnit: "  ", Eol: "\n");
        var xmlOpts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Xml, IndentUnit: "  ", Eol: "\n");

        Assert.Equal("<a href=\"$1\">$2</a>", EmmetExpander.Expand("a", htmlOpts).ExpandedSnippet);
        Assert.Equal("<a href=\"http://$1\">$2</a>", EmmetExpander.Expand("a:link", htmlOpts).ExpandedSnippet);
        Assert.Equal("<a href=\"mailto:$1\">$2</a>", EmmetExpander.Expand("a:mail", htmlOpts).ExpandedSnippet);
        Assert.Equal("<img src=\"$1\" alt=\"$2\">", EmmetExpander.Expand("img", htmlOpts).ExpandedSnippet);
        Assert.Equal("<img src=\"$1\" alt=\"$2\" />", EmmetExpander.Expand("img", xmlOpts).ExpandedSnippet);
        Assert.Equal("<input type=\"text\">", EmmetExpander.Expand("input:text", htmlOpts).ExpandedSnippet);
        Assert.Equal("<input type=\"checkbox\">", EmmetExpander.Expand("input:checkbox", htmlOpts).ExpandedSnippet);
        Assert.Equal("<input type=\"email\">", EmmetExpander.Expand("input:email", htmlOpts).ExpandedSnippet);
        Assert.Equal("<input type=\"password\">", EmmetExpander.Expand("input:password", htmlOpts).ExpandedSnippet);
        Assert.Equal("<input type=\"number\">", EmmetExpander.Expand("input:number", htmlOpts).ExpandedSnippet);
        Assert.Equal("<input type=\"submit\">", EmmetExpander.Expand("input:submit", htmlOpts).ExpandedSnippet);
        Assert.Equal("<link rel=\"stylesheet\" href=\"${1:style.css}\">", EmmetExpander.Expand("link:css", htmlOpts).ExpandedSnippet);
        Assert.Equal("<link rel=\"stylesheet\" href=\"style.css\">", EmmetExpander.Expand("link:css", htmlOpts).PlainPreview);
        Assert.Equal("<script src=\"$1\"></script>", EmmetExpander.Expand("script:src", htmlOpts).ExpandedSnippet);
        Assert.Equal("<button>$1</button>", EmmetExpander.Expand("btn", htmlOpts).ExpandedSnippet);
        Assert.Equal("<header>$1</header>", EmmetExpander.Expand("hdr", htmlOpts).ExpandedSnippet);
        Assert.Equal("<footer>$1</footer>", EmmetExpander.Expand("ftr", htmlOpts).ExpandedSnippet);
        Assert.Equal("<section>$1</section>", EmmetExpander.Expand("sect", htmlOpts).ExpandedSnippet);
        Assert.Equal("<article>$1</article>", EmmetExpander.Expand("art", htmlOpts).ExpandedSnippet);
        Assert.Equal("<blockquote>$1</blockquote>", EmmetExpander.Expand("bq", htmlOpts).ExpandedSnippet);

        // Void elements: no closing tag in HTML, self-closing in XML.
        foreach (var voidTag in new[] { "area", "base", "br", "col", "embed", "hr", "meta", "param", "source", "track", "wbr" })
        {
            Assert.Equal($"<{voidTag}>", EmmetExpander.Expand(voidTag, htmlOpts).PlainPreview);
            Assert.Equal($"<{voidTag} />", EmmetExpander.Expand(voidTag, xmlOpts).PlainPreview);
        }

        // Deterministic Lorem Ipsum generator.
        var lorem5 = EmmetExpander.Expand("lorem5", htmlOpts);
        Assert.True(lorem5.Succeeded);
        Assert.Equal("Lorem ipsum dolor sit amet.", lorem5.PlainPreview);
        Assert.Equal(5, lorem5.PlainPreview.Split(' ').Length);

        var pLorem5 = EmmetExpander.Expand("p>lorem5", htmlOpts);
        Assert.True(pLorem5.Succeeded);
        Assert.Equal("<p>Lorem ipsum dolor sit amet.</p>", pLorem5.PlainPreview);

        var lorem10a = EmmetExpander.Expand("lorem10", htmlOpts);
        var lorem10b = EmmetExpander.Expand("lorem10", htmlOpts);
        Assert.True(lorem10a.Succeeded);
        Assert.Equal(lorem10a.PlainPreview, lorem10b.PlainPreview);
        Assert.Equal(10, lorem10a.PlainPreview.Split(' ').Length);
    }

    [Fact]
    public void ClosedEmmetAst_SupportsExhaustiveCSharp15SwitchWithoutDiscard()
    {
        EmmetNode[] nodes =
        [
            new EmmetElementNode("div", false, null, ["card"], [], null, []),
            new EmmetTextNode("hello"),
            new EmmetGroupNode([]),
        ];

        string[] kinds = new string[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            // Exhaustive C# 15 switch over `closed record class EmmetNode` (no `_ =>` needed).
            kinds[i] = nodes[i] switch
            {
                EmmetElementNode el => $"el:{el.TagName}",
                EmmetTextNode txt => $"txt:{txt.Text}",
                EmmetGroupNode => "grp",
            };
        }

        Assert.Equal(["el:div", "txt:hello", "grp"], kinds);
    }

    // -------------------------------------------------------------------------
    // 2. JSX (`typescriptreact` / `javascriptreact`) & Syntax Resolution
    // -------------------------------------------------------------------------

    [Fact]
    public void Expand_Jsx_EmitsClassNameHtmlForAndSelfClosingVoidTags()
    {
        var jsxOpts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Jsx, IndentUnit: "  ", Eol: "\n");

        var card = EmmetExpander.Expand("section#app.card.p-4", jsxOpts);
        Assert.True(card.Succeeded);
        Assert.Equal("<section id=\"app\" className=\"card p-4\">$1</section>", card.ExpandedSnippet);

        var explicitClass = EmmetExpander.Expand("div[class=\"hero\"]", jsxOpts);
        Assert.True(explicitClass.Succeeded);
        Assert.Equal("<div className=\"hero\">$1</div>", explicitClass.ExpandedSnippet);

        var label = EmmetExpander.Expand("label.field[for=\"email\"]{Email}", jsxOpts);
        Assert.True(label.Succeeded);
        Assert.Equal("<label className=\"field\" htmlFor=\"email\">Email</label>", label.PlainPreview);

        var defaultLabel = EmmetExpander.Expand("label", jsxOpts);
        Assert.True(defaultLabel.Succeeded);
        Assert.Equal("<label htmlFor=\"$1\">$2</label>", defaultLabel.ExpandedSnippet);

        var input = EmmetExpander.Expand("input:text", jsxOpts);
        Assert.True(input.Succeeded);
        Assert.Equal("<input type=\"text\" />", input.ExpandedSnippet);
        Assert.Equal("<input type=\"text\" />", input.PlainPreview);

        var formField = EmmetExpander.Expand("div.field>label[for=\"name\"]{Name}+input:text#name", jsxOpts);
        Assert.True(formField.Succeeded);
        Assert.Equal(
            "<div className=\"field\">\n  <label htmlFor=\"name\">Name</label>\n  <input id=\"name\" type=\"text\" />\n</div>",
            formField.PlainPreview);
    }

    [Theory]
    [InlineData("html", null, true, EmmetSyntaxKind.Html)]
    [InlineData("htm", null, true, EmmetSyntaxKind.Html)]
    [InlineData("razor", null, true, EmmetSyntaxKind.Html)]
    [InlineData("cshtml", null, true, EmmetSyntaxKind.Html)]
    [InlineData("vue", null, true, EmmetSyntaxKind.Html)]
    [InlineData("svelte", null, true, EmmetSyntaxKind.Html)]
    [InlineData("php", null, true, EmmetSyntaxKind.Html)]
    [InlineData("markdown", null, true, EmmetSyntaxKind.Html)]
    [InlineData("plaintext", "App.vue", true, EmmetSyntaxKind.Html)]
    [InlineData("typescriptreact", null, true, EmmetSyntaxKind.Jsx)]
    [InlineData("javascriptreact", null, true, EmmetSyntaxKind.Jsx)]
    [InlineData(null, "Component.tsx", true, EmmetSyntaxKind.Jsx)]
    [InlineData(null, "Component.jsx", true, EmmetSyntaxKind.Jsx)]
    [InlineData("xml", null, true, EmmetSyntaxKind.Xml)]
    [InlineData("svg", null, true, EmmetSyntaxKind.Xml)]
    [InlineData("xaml", null, true, EmmetSyntaxKind.Xml)]
    [InlineData("csproj", null, true, EmmetSyntaxKind.Xml)]
    [InlineData("msbuild", null, true, EmmetSyntaxKind.Xml)]
    [InlineData("slnx", null, true, EmmetSyntaxKind.Xml)]
    [InlineData("css", null, true, EmmetSyntaxKind.Css)]
    [InlineData("scss", null, true, EmmetSyntaxKind.Css)]
    [InlineData("less", null, true, EmmetSyntaxKind.Css)]
    [InlineData("csharp", "Program.cs", false, EmmetSyntaxKind.Html)]
    [InlineData("typescript", "index.ts", false, EmmetSyntaxKind.Html)]
    [InlineData("json", "package.json", false, EmmetSyntaxKind.Html)]
    [InlineData("python", "main.py", false, EmmetSyntaxKind.Html)]
    public void TryResolveSyntax_MapsAllSupportedLanguagesAndRejectsUnsupportedOnes(
        string? languageId,
        string? filePath,
        bool expectedSupported,
        EmmetSyntaxKind expectedSyntax)
    {
        bool resolved = EmmetExpander.TryResolveSyntax(languageId, filePath, out var actualSyntax);
        Assert.Equal(expectedSupported, resolved);
        if (expectedSupported)
            Assert.Equal(expectedSyntax, actualSyntax);
    }

    // -------------------------------------------------------------------------
    // 3. CSS Abbreviations (Static, Box Model, Units, Colors, !important)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("df", "display: flex;")]
    [InlineData("dif", "display: inline-flex;")]
    [InlineData("dg", "display: grid;")]
    [InlineData("db", "display: block;")]
    [InlineData("di", "display: inline;")]
    [InlineData("dib", "display: inline-block;")]
    [InlineData("dn", "display: none;")]
    [InlineData("fdc", "flex-direction: column;")]
    [InlineData("fdr", "flex-direction: row;")]
    [InlineData("fw", "flex-wrap: wrap;")]
    [InlineData("f1", "flex: 1;")]
    [InlineData("aic", "align-items: center;")]
    [InlineData("aifs", "align-items: flex-start;")]
    [InlineData("aife", "align-items: flex-end;")]
    [InlineData("jcc", "justify-content: center;")]
    [InlineData("jcsb", "justify-content: space-between;")]
    [InlineData("jcsa", "justify-content: space-around;")]
    [InlineData("jcfe", "justify-content: flex-end;")]
    [InlineData("jcfs", "justify-content: flex-start;")]
    [InlineData("g12", "gap: 12px;")]
    [InlineData("gap12", "gap: 12px;")]
    [InlineData("m0", "margin: 0;")]
    [InlineData("m10", "margin: 10px;")]
    [InlineData("m10-20", "margin: 10px 20px;")]
    [InlineData("m0-a", "margin: 0 auto;")]
    [InlineData("mt8", "margin-top: 8px;")]
    [InlineData("mr8", "margin-right: 8px;")]
    [InlineData("mb8", "margin-bottom: 8px;")]
    [InlineData("ml8", "margin-left: 8px;")]
    [InlineData("p12", "padding: 12px;")]
    [InlineData("p8-16", "padding: 8px 16px;")]
    [InlineData("pt4", "padding-top: 4px;")]
    [InlineData("pr4", "padding-right: 4px;")]
    [InlineData("pb4", "padding-bottom: 4px;")]
    [InlineData("pl4", "padding-left: 4px;")]
    [InlineData("w100p", "width: 100%;")]
    [InlineData("w200", "width: 200px;")]
    [InlineData("h100vh", "height: 100vh;")]
    [InlineData("w50vw", "width: 50vw;")]
    [InlineData("p1.5r", "padding: 1.5rem;")]
    [InlineData("m2e", "margin: 2em;")]
    [InlineData("mw960", "max-width: 960px;")]
    [InlineData("miw200", "min-width: 200px;")]
    [InlineData("mih0", "min-height: 0;")]
    [InlineData("bxz", "box-sizing: border-box;")]
    [InlineData("posr", "position: relative;")]
    [InlineData("posa", "position: absolute;")]
    [InlineData("posf", "position: fixed;")]
    [InlineData("poss", "position: static;")]
    [InlineData("t0", "top: 0;")]
    [InlineData("r0", "right: 0;")]
    [InlineData("b0", "bottom: 0;")]
    [InlineData("l0", "left: 0;")]
    [InlineData("z10", "z-index: 10;")]
    [InlineData("c#fff", "color: #fff;")]
    [InlineData("c#0", "color: #000;")]
    [InlineData("bgc#1f1f1f", "background-color: #1f1f1f;")]
    [InlineData("bg#000", "background: #000;")]
    [InlineData("bd1", "border: 1px solid #000;")]
    [InlineData("bdn", "border: none;")]
    [InlineData("br8", "border-radius: 8px;")]
    [InlineData("fz14", "font-size: 14px;")]
    [InlineData("fw600", "font-weight: 600;")]
    [InlineData("fwb", "font-weight: bold;")]
    [InlineData("lh1.5", "line-height: 1.5;")]
    [InlineData("tac", "text-align: center;")]
    [InlineData("tal", "text-align: left;")]
    [InlineData("tar", "text-align: right;")]
    [InlineData("tdn", "text-decoration: none;")]
    [InlineData("ttup", "text-transform: uppercase;")]
    [InlineData("ovh", "overflow: hidden;")]
    [InlineData("ova", "overflow: auto;")]
    [InlineData("op.5", "opacity: 0.5;")]
    [InlineData("cp", "cursor: pointer;")]
    [InlineData("usn", "user-select: none;")]
    [InlineData("pe", "pointer-events: none;")]
    [InlineData("m0!", "margin: 0 !important;")]
    [InlineData("df!", "display: flex !important;")]
    [InlineData("bgc#1f1f1f!", "background-color: #1f1f1f !important;")]
    public void Expand_CssAbbreviations_ProduceExactDeclarations(string abbr, string expected)
    {
        var result = EmmetExpander.Expand(abbr, new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Css));
        Assert.True(result.Succeeded, $"Expected CSS abbreviation '{abbr}' to expand.");
        Assert.Equal(EmmetSyntaxKind.Css, result.Syntax);
        Assert.Equal(expected, result.ExpandedSnippet);
        Assert.Equal(expected, result.PlainPreview);
    }

    [Fact]
    public void Expand_CssCompoundDeclarationsAndInvalidTokens()
    {
        var compound = EmmetExpander.Expand(
            "df+aic+jcsb",
            new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Css, Eol: "\n", LineIndent: "  "));
        Assert.True(compound.Succeeded);
        Assert.Equal("display: flex;\n  align-items: center;\n  justify-content: space-between;", compound.PlainPreview);

        Assert.False(EmmetExpander.Expand("body", new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Css)).Succeeded);
        Assert.False(EmmetExpander.Expand(".card", new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Css)).Succeeded);
        Assert.False(EmmetExpander.Expand("#app", new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Css)).Succeeded);
    }

    // -------------------------------------------------------------------------
    // 4. WrapWithAbbreviation (Single Wrapper, Multiline Dedent, Line-by-Line *)
    // -------------------------------------------------------------------------

    [Fact]
    public void WrapWithAbbreviation_SupportsSingleWrapperAndLineByLineImplicitRepeat()
    {
        var htmlOpts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Html, IndentUnit: "  ", Eol: "\n");

        var singleLine = EmmetExpander.WrapWithAbbreviation("div.box>section", "Hello World", htmlOpts);
        Assert.True(singleLine.Succeeded);
        Assert.Equal(
            "<div class=\"box\">\n  <section>Hello World</section>\n</div>",
            singleLine.PlainPreview);

        var multiLine = EmmetExpander.WrapWithAbbreviation(
            "div.box>section",
            "    <p>Line 1</p>\n    <p>Line 2</p>",
            htmlOpts);
        Assert.True(multiLine.Succeeded);
        Assert.Equal(
            "<div class=\"box\">\n  <section>\n    <p>Line 1</p>\n    <p>Line 2</p>\n  </section>\n</div>",
            multiLine.PlainPreview);

        var lineByLine = EmmetExpander.WrapWithAbbreviation(
            "ul>li*",
            "Apple\n\n  Banana  \nCherry\n",
            htmlOpts);
        Assert.True(lineByLine.Succeeded);
        Assert.Equal(
            "<ul>\n  <li>Apple</li>\n  <li>Banana</li>\n  <li>Cherry</li>\n</ul>",
            lineByLine.PlainPreview);

        var numberedLineByLine = EmmetExpander.WrapWithAbbreviation(
            "ul>li.item-$$*>a[href=\"#\"]",
            "Home\nDocs",
            htmlOpts);
        Assert.True(numberedLineByLine.Succeeded);
        Assert.Equal(
            "<ul>\n  <li class=\"item-01\"><a href=\"#\">Home</a></li>\n  <li class=\"item-02\"><a href=\"#\">Docs</a></li>\n</ul>",
            numberedLineByLine.PlainPreview);

        var jsxWrap = EmmetExpander.WrapWithAbbreviation(
            "div.card>label[for=\"x\"]",
            "Username",
            new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Jsx, IndentUnit: "  ", Eol: "\n"));
        Assert.True(jsxWrap.Succeeded);
        Assert.Equal(
            "<div className=\"card\">\n  <label htmlFor=\"x\">Username</label>\n</div>",
            jsxWrap.PlainPreview);

        var explicitPlaceholder = EmmetExpander.WrapWithAbbreviation(
            "ul>li{Item $: $#}*",
            "Alpha\nBeta",
            htmlOpts);
        Assert.True(explicitPlaceholder.Succeeded);
        Assert.Equal(
            "<ul>\n  <li>Item 1: Alpha</li>\n  <li>Item 2: Beta</li>\n</ul>",
            explicitPlaceholder.PlainPreview);

        var singlePlaceholder = EmmetExpander.WrapWithAbbreviation(
            "a[href=\"$#\"]{$#}",
            "https://awaui.com",
            htmlOpts);
        Assert.True(singlePlaceholder.Succeeded);
        Assert.Equal(
            "<a href=\"https://awaui.com\">https://awaui.com</a>",
            singlePlaceholder.PlainPreview);

        // CSS does not support markup wrapping.
        Assert.False(EmmetExpander.WrapWithAbbreviation("div", "color: red;", new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Css)).Succeeded);
    }

    // -------------------------------------------------------------------------
    // 5. Safe Extraction Guards
    // -------------------------------------------------------------------------

    [Fact]
    public void TryExtractAbbreviation_ExtractsValidSpansAndRejectsUnsafeContexts()
    {
        // Valid extractions
        Assert.True(EmmetExpander.TryExtractAbbreviation("  ul>li.item-$$*3", 18, EmmetSyntaxKind.Html, out var ext1));
        Assert.Equal("ul>li.item-$$*3", ext1.Abbreviation);
        Assert.Equal(3, ext1.StartColumn1Based);
        Assert.Equal(18, ext1.EndColumn1Based);

        Assert.True(EmmetExpander.TryExtractAbbreviation("<div>span.badge</div>", 16, EmmetSyntaxKind.Html, out var ext2));
        Assert.Equal("span.badge", ext2.Abbreviation);
        Assert.Equal(6, ext2.StartColumn1Based);
        Assert.Equal(16, ext2.EndColumn1Based);

        var attrLine = "  a[href=\"/docs\" target=\"_blank\"]{Read more}";
        Assert.True(EmmetExpander.TryExtractAbbreviation(attrLine, attrLine.Length + 1, EmmetSyntaxKind.Html, out var ext3));
        Assert.Equal("a[href=\"/docs\" target=\"_blank\"]{Read more}", ext3.Abbreviation);
        Assert.Equal(3, ext3.StartColumn1Based);

        Assert.True(EmmetExpander.TryExtractAbbreviation("  return (div.card)", 19, EmmetSyntaxKind.Jsx, out var ext4));
        Assert.Equal("div.card", ext4.Abbreviation);
        Assert.Equal(11, ext4.StartColumn1Based);
        Assert.Equal(19, ext4.EndColumn1Based);

        Assert.True(EmmetExpander.TryExtractAbbreviation("  bgc#1f1f1f", 13, EmmetSyntaxKind.Css, out var ext5));
        Assert.Equal("bgc#1f1f1f", ext5.Abbreviation);
        Assert.Equal(3, ext5.StartColumn1Based);

        Assert.True(EmmetExpander.TryExtractAbbreviation("  !", 4, EmmetSyntaxKind.Html, out var ext6));
        Assert.Equal("!", ext6.Abbreviation);
        Assert.Equal(3, ext6.StartColumn1Based);

        // Unsafe / rejected contexts
        Assert.False(EmmetExpander.TryExtractAbbreviation("  // div.card", 14, EmmetSyntaxKind.Jsx, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  // ul>li*3", 13, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  /* df", 8, EmmetSyntaxKind.Css, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  <!-- div.card", 16, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  <div class=\"foo", 18, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  <input type=\"text\"", 21, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  const s = \"div.card", 22, EmmetSyntaxKind.Jsx, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  Hello world", 14, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  This is a", 12, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  .", 4, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  #", 4, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  >", 4, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  http://example.com", 21, EmmetSyntaxKind.Html, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  body", 7, EmmetSyntaxKind.Css, out _));
        Assert.False(EmmetExpander.TryExtractAbbreviation("  .card", 8, EmmetSyntaxKind.Css, out _));
    }

    // -------------------------------------------------------------------------
    // 6. Desktop Headless ArcTestHost Integration Tests
    // -------------------------------------------------------------------------

    [Fact]
    public Task Desktop_HtmlTsxCssAndCSharpTabs_ExpandWithSingleStepUndoAndRespectTabKeySetting() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave30-emmet-ws-").FullName;
            var profileDir = CreateTempDirectory("awacode-wave30-emmet-profile-").FullName;

            var htmlInitial = "  ul>li.item-$$*2\n";
            var tsxInitial = "    div.card>label[for=\"email\"]{Email}+input:text\n";
            var cssInitial = ".box {\n  bgc#1f1f1f\n  m0!\n}\n";
            var csInitial = "var x = div.card;\n";

            var htmlPath = WriteWorkspaceFile(wsDir, "index.html", htmlInitial);
            var tsxPath = WriteWorkspaceFile(wsDir, "App.tsx", tsxInitial);
            var cssPath = WriteWorkspaceFile(wsDir, "styles.css", cssInitial);
            var csPath = WriteWorkspaceFile(wsDir, "Program.cs", csInitial);

            // Configure tabSize=2 so expected indentation is deterministic.
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                "{\n  \"editor.tabSize\": 2,\n  \"editor.insertSpaces\": true,\n  \"editor.detectIndentation\": false\n}\n",
                Utf8NoBom);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(htmlPath, profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            // 1) HTML tab: preview + expand via live CodeEditor.InsertSnippet + single-step Undo!
            var htmlTab = shell.ActiveTabState.Peek()!;
            var htmlBuf = htmlTab.Session.Buffer;
            htmlTab.ApplySelections([ExtensionSelection.Collapsed(1, 18)], source: "test");
            await ui.DrainUiAsync(host, shell);

            var htmlPreview = shell.GetEmmetPreviewAtActiveEditorOnUi();
            Assert.NotNull(htmlPreview);
            Assert.Equal("ul>li.item-$$*2", htmlPreview.Value.Abbreviation);
            Assert.Equal(EmmetSyntaxKind.Html, htmlPreview.Value.Syntax);
            Assert.Equal(3, htmlPreview.Value.StartColumn1Based);
            Assert.Equal(18, htmlPreview.Value.EndColumn1Based);

            Assert.True(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: true));
            await ui.DrainUiAsync(host, shell);

            Assert.Equal(
                "  <ul>\n    <li class=\"item-01\"></li>\n    <li class=\"item-02\"></li>\n  </ul>\n",
                htmlBuf.GetText());
            Assert.True(shell.ActiveEditor!.IsInSnippetMode, "Expected Emmet tabstops to activate snippet mode.");

            // While in snippet mode, fromTabKey=true must yield to snippet placeholder navigation (not re-expand).
            Assert.False(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: true));

            // Single Undo restores exact original abbreviation!
            Assert.True(shell.ActiveEditor.Undo());
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(htmlInitial, htmlBuf.GetText());

            // Non-empty selection must NEVER be swallowed when fromTabKey == true!
            htmlTab.ApplySelections([new ExtensionSelection(1, 3, 1, 18)], source: "test");
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: true));
            Assert.Equal(htmlInitial, htmlBuf.GetText());

            // Respect `emmet.triggerExpansionOnTab = false` when fromTabKey == true, while explicit expand still works.
            File.WriteAllText(
                shell.UserSettingsFilePath,
                "{\n  \"editor.tabSize\": 2,\n  \"editor.insertSpaces\": true,\n  \"editor.detectIndentation\": false,\n  \"emmet.triggerExpansionOnTab\": false\n}\n",
                Utf8NoBom);
            await ui.PumpWhileWaitingAsync(host, shell.ReloadConfigurationAsync());
            await ui.DrainUiAsync(host, shell);

            htmlTab.ApplySelections([ExtensionSelection.Collapsed(1, 18)], source: "test");
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: true));
            Assert.Equal(htmlInitial, htmlBuf.GetText());

            // Explicit command invocation (fromTabKey: false) still expands cleanly!
            Assert.True(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: false));
            await ui.DrainUiAsync(host, shell);
            Assert.Contains("<li class=\"item-01\"></li>", htmlBuf.GetText(), StringComparison.Ordinal);
            Assert.True(htmlBuf.Undo());
            Assert.Equal(htmlInitial, htmlBuf.GetText());

            // 2) TSX tab: JSX `className`, `htmlFor`, `<input type="text" />` + single-step Undo!
            shell.OpenRecentPathFromWelcomeOnUi(tsxPath);
            await ui.WaitUntilAsync(host, () => string.Equals(shell.ActiveTabState.Peek()?.Document.Path, tsxPath, StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);
            var tsxTab = shell.ActiveTabState.Peek()!;
            var tsxBuf = tsxTab.Session.Buffer;
            tsxTab.ApplySelections([ExtensionSelection.Collapsed(1, tsxBuf.GetLineContent(1).Length + 1)], source: "test");
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: false));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(
                "    <div className=\"card\">\n" +
                "      <label htmlFor=\"email\">Email</label>\n" +
                "      <input type=\"text\" />\n" +
                "    </div>\n",
                tsxBuf.GetText());
            Assert.True(shell.ActiveEditor!.Undo());
            Assert.Equal(tsxInitial, tsxBuf.GetText());

            // 3) CSS tab: expands `bgc#1f1f1f` and `m0!` + single-step Undo!
            shell.OpenRecentPathFromWelcomeOnUi(cssPath);
            await ui.WaitUntilAsync(host, () => string.Equals(shell.ActiveTabState.Peek()?.Document.Path, cssPath, StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);
            var cssTab = shell.ActiveTabState.Peek()!;
            var cssBuf = cssTab.Session.Buffer;

            cssTab.ApplySelections([ExtensionSelection.Collapsed(2, 13)], source: "test");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: false));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("  background-color: #1f1f1f;", cssBuf.GetLineContent(2));
            Assert.True(shell.ActiveEditor!.Undo());
            Assert.Equal(cssInitial, cssBuf.GetText());

            cssTab.ApplySelections([ExtensionSelection.Collapsed(3, 6)], source: "test");
            await ui.DrainUiAsync(host, shell);
            Assert.True(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: false));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal("  margin: 0 !important;", cssBuf.GetLineContent(3));
            Assert.True(cssBuf.Undo());
            Assert.Equal(cssInitial, cssBuf.GetText());

            // 4) C# tab: unsupported syntax -> preview null & expand returns false!
            shell.OpenRecentPathFromWelcomeOnUi(csPath);
            await ui.WaitUntilAsync(host, () => string.Equals(shell.ActiveTabState.Peek()?.Document.Path, csPath, StringComparison.OrdinalIgnoreCase));
            await ui.DrainUiAsync(host, shell);
            var csTab = shell.ActiveTabState.Peek()!;
            csTab.ApplySelections([ExtensionSelection.Collapsed(1, 17)], source: "test");
            await ui.DrainUiAsync(host, shell);

            Assert.Null(shell.GetEmmetPreviewAtActiveEditorOnUi());
            Assert.False(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: false));
            Assert.Equal(csInitial, csTab.Session.Buffer.GetText());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public Task Desktop_WrapSelectionAndPromptInputBox_WrapAtomicallyAndRespectReadOnlyGuard() =>
        RunOnSingleUiThreadAsync(async ui =>
        {
            var wsDir = CreateTempDirectory("awacode-wave30-wrap-ws-").FullName;
            var profileDir = CreateTempDirectory("awacode-wave30-wrap-profile-").FullName;

            var initial = "  Alpha\n  Beta\n  Gamma\n";
            var htmlPath = WriteWorkspaceFile(wsDir, "list.html", initial);
            File.WriteAllText(
                Path.Combine(profileDir, "settings.json"),
                "{\n  \"editor.tabSize\": 2,\n  \"editor.insertSpaces\": true,\n  \"editor.detectIndentation\": false\n}\n",
                Utf8NoBom);

            using var host = new ArcTestHost(1280, 800);
            var shell = CreateTestWorkbench(htmlPath, profileDir);
            host.Mount(shell);
            await ui.WaitUntilAsync(host, () => shell.ActiveEditor is not null);
            await ui.DrainUiAsync(host, shell);

            var tab = shell.ActiveTabState.Peek()!;
            var buffer = tab.Session.Buffer;

            // 1) Multi-line selection wrapped with `ul>li*` in 1 atomic undoable batch!
            tab.ApplySelections([new ExtensionSelection(1, 1, 4, 1)], source: "test");
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.WrapSelectionWithEmmetOnUi("ul>li*"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(
                "  <ul>\n    <li>Alpha</li>\n    <li>Beta</li>\n    <li>Gamma</li>\n  </ul>\n",
                buffer.GetText());

            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 2) Caret-only (empty selection) wraps current line preserving indentation!
            tab.ApplySelections([ExtensionSelection.Collapsed(2, 4)], source: "test");
            await ui.DrainUiAsync(host, shell);

            Assert.True(shell.WrapSelectionWithEmmetOnUi("div.box>section"));
            await ui.DrainUiAsync(host, shell);
            Assert.Equal(
                "  Alpha\n  <div class=\"box\">\n    <section>Beta</section>\n  </div>\n  Gamma\n",
                buffer.GetText());
            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 3) Interactive InputBox prompt `OpenEmmetWrapWithAbbreviationPromptOnUi`!
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 3)], source: "test");
            await ui.DrainUiAsync(host, shell);

            shell.OpenEmmetWrapWithAbbreviationPromptOnUi();
            await ui.WaitUntilAsync(host, () => shell.IsInputBoxOpen);

            var inputEl = Assert.IsType<InputElement>(host.FindBySlot("inputbox-input"));
            inputEl.Focus();
            host.Frame();
            host.TypeText("strong.hl");
            host.Frame();
            Assert.Equal("strong.hl", inputEl.Value);

            host.KeyDown(host.Focused, PhysicalKey.Enter);
            await ui.WaitUntilAsync(host, () => !shell.IsInputBoxOpen);
            await ui.WaitUntilAsync(host, () => buffer.GetLineContent(1) == "  <strong class=\"hl\">Alpha</strong>");

            Assert.True(buffer.Undo());
            Assert.Equal(initial, buffer.GetText());

            // 4) Read-only tab guard: rejects both expand and wrap cleanly.
            buffer.IsReadOnly = true;
            tab.ApplySelections([ExtensionSelection.Collapsed(1, 8)], source: "test");
            await ui.DrainUiAsync(host, shell);
            Assert.False(shell.TryExpandEmmetAtActiveEditorOnUi(fromTabKey: false));
            Assert.False(shell.WrapSelectionWithEmmetOnUi("div.box"));
            Assert.Equal(initial, buffer.GetText());

            Assert.Empty(host.Diagnostics);
            host.Dispose();
            await shell.WaitForTeardownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        });

    [Fact]
    public void Expand_Html_MultiplierBeforeCurlyTextAndAttributes_MatchesVsCodeEmmet()
    {
        const string abbr = "section.hero>h1{AwA Code}+ul.features>li.item-$*3{Feature $}";
        Assert.True(EmmetExpander.TryExtractAbbreviation(abbr, abbr.Length + 1, EmmetSyntaxKind.Html, out var extracted));
        Assert.Equal(abbr, extracted.Abbreviation);

        var htmlOpts = new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Html, IndentUnit: "  ", Eol: "\n", EmitSnippetTabstops: false);
        var result = EmmetExpander.Expand(abbr, htmlOpts);
        Assert.True(result.Succeeded);
        Assert.Equal(
            "<section class=\"hero\">\n" +
            "  <h1>AwA Code</h1>\n" +
            "  <ul class=\"features\">\n" +
            "    <li class=\"item-1\">Feature 1</li>\n" +
            "    <li class=\"item-2\">Feature 2</li>\n" +
            "    <li class=\"item-3\">Feature 3</li>\n" +
            "  </ul>\n" +
            "</section>",
            result.PlainPreview);

        var withAttr = EmmetExpander.Expand("a*2[href=#]{Link $}", htmlOpts);
        Assert.True(withAttr.Succeeded);
        Assert.Equal(
            "<a href=\"#\">Link 1</a>\n" +
            "<a href=\"#\">Link 2</a>",
            withAttr.PlainPreview);
    }

    // -------------------------------------------------------------------------
    // Test Harness Helpers
    // -------------------------------------------------------------------------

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

    private Workbench CreateTestWorkbench(string initialPath, string? profileDirOverride = null)
    {
        var profileDir = profileDirOverride ?? CreateTempDirectory("awacode-wave30-profile-").FullName;
        return new Workbench(new WorkbenchOptions
        {
            InitialPath = initialPath,
            InitialSidebarView = "files",
            DisableExtensionHost = true,
            DisableConfigurationWatching = true,
            ProfileDirectory = profileDir,
        });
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
            Name = "Wave30EmmetTests-UI",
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
                    throw new TimeoutException("Timed out waiting for async Workbench task.");
                await Task.Delay(5);
            }
            DrainPending();
            host.Frame();
            return await task;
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
