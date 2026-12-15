using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace AwA.Code.Core.Editing;

/// <summary>Syntax family governing Emmet abbreviation extraction and expansion.</summary>
public enum EmmetSyntaxKind
{
    Html,
    Jsx,
    Xml,
    Css,
}

/// <summary>Formatting and syntax options for <see cref="EmmetExpander"/>.</summary>
public readonly record struct EmmetExpandOptions(
    EmmetSyntaxKind Syntax = EmmetSyntaxKind.Html,
    string IndentUnit = "  ",
    string Eol = "\n",
    string LineIndent = "",
    bool EmitSnippetTabstops = true);

/// <summary>Abbreviation span extracted before a 1-based editor caret column.</summary>
public readonly record struct EmmetExtractionResult(
    string Abbreviation,
    int StartColumn1Based,
    int EndColumn1Based);

/// <summary>Result of expanding or wrapping with an Emmet abbreviation.</summary>
public readonly record struct EmmetExpandResult(
    bool Succeeded,
    string ExpandedSnippet,
    string PlainPreview,
    EmmetSyntaxKind Syntax);

/// <summary>Parsed HTML/JSX/XML attribute on an <see cref="EmmetElementNode"/>.</summary>
public readonly record struct EmmetAttribute(
    string Name,
    string? Value,
    bool IsBoolean = false);

/// <summary>
/// Closed C# 15 AST hierarchy representing a parsed Emmet markup expression.
/// All concrete leaves are <see langword="sealed"/> so <see langword="switch"/> expressions are compiler-verified exhaustive.
/// </summary>
public closed record class EmmetNode(int RepeatCount = 1, bool HasImplicitRepeat = false);

/// <summary>Element node in an Emmet markup AST (e.g. <c>section#app.card.p-4[role="region"]{Hello}*2</c>).</summary>
public sealed record class EmmetElementNode(
    string TagName,
    bool IsImplicitTag,
    string? Id,
    IReadOnlyList<string> Classes,
    IReadOnlyList<EmmetAttribute> Attributes,
    string? TextContent,
    IReadOnlyList<EmmetNode> Children,
    bool SelfClosing = false,
    int RepeatCount = 1,
    bool HasImplicitRepeat = false) : EmmetNode(RepeatCount, HasImplicitRepeat);

/// <summary>Text-only node in an Emmet markup AST (e.g. <c>{Item $}</c> or <c>lorem10</c>).</summary>
public sealed record class EmmetTextNode(
    string Text,
    int RepeatCount = 1,
    bool HasImplicitRepeat = false,
    int LoremWordCount = 0) : EmmetNode(RepeatCount, HasImplicitRepeat);

/// <summary>Grouping node in an Emmet markup AST (e.g. <c>(header>h1)+main</c> or <c>(dt+dd)*3</c>).</summary>
public sealed record class EmmetGroupNode(
    IReadOnlyList<EmmetNode> Children,
    int RepeatCount = 1,
    bool HasImplicitRepeat = false) : EmmetNode(RepeatCount, HasImplicitRepeat);

/// <summary>
/// Pure, zero-reflection, Native AOT-safe Emmet abbreviation extractor, parser, expander, and selection wrapper
/// supporting HTML, JSX/TSX, XML/SVG/XAML, and CSS/SCSS/Less.
/// </summary>
public static class EmmetExpander
{
    private const int MaxRepeatCount = 100;
    private const int MaxTotalRenderedNodes = 500;
    private const int MaxLoremWordCount = 200;
    private const int DefaultLoremWordCount = 30;
    private const int MaxGroupNestingDepth = 32;

    private static readonly SearchValues<char> s_markupOperatorChars =
        SearchValues.Create(".#>+^*[{:!");

    private static readonly SearchValues<char> s_markupAbbrevChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-:.#>+^*$@!");

    private static readonly SearchValues<char> s_cssAbbrevChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_#.%!:+");

    private static readonly SearchValues<char> s_hexDigitChars =
        SearchValues.Create("0123456789abcdefABCDEF");

    private static readonly SearchValues<char> s_lineBreakChars =
        SearchValues.Create('\r', '\n');

    private static readonly SearchValues<char> s_snippetEscapeChars =
        SearchValues.Create('\\', '$', '}');

    private static readonly FrozenDictionary<string, EmmetSyntaxKind> s_languageIdToSyntax =
        new Dictionary<string, EmmetSyntaxKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["html"] = EmmetSyntaxKind.Html,
            ["htm"] = EmmetSyntaxKind.Html,
            ["xhtml"] = EmmetSyntaxKind.Html,
            ["razor"] = EmmetSyntaxKind.Html,
            ["cshtml"] = EmmetSyntaxKind.Html,
            ["vue"] = EmmetSyntaxKind.Html,
            ["svelte"] = EmmetSyntaxKind.Html,
            ["php"] = EmmetSyntaxKind.Html,
            ["markdown"] = EmmetSyntaxKind.Html,
            ["md"] = EmmetSyntaxKind.Html,
            ["handlebars"] = EmmetSyntaxKind.Html,
            ["astro"] = EmmetSyntaxKind.Html,
            ["typescriptreact"] = EmmetSyntaxKind.Jsx,
            ["javascriptreact"] = EmmetSyntaxKind.Jsx,
            ["tsx"] = EmmetSyntaxKind.Jsx,
            ["jsx"] = EmmetSyntaxKind.Jsx,
            ["xml"] = EmmetSyntaxKind.Xml,
            ["svg"] = EmmetSyntaxKind.Xml,
            ["xaml"] = EmmetSyntaxKind.Xml,
            ["csproj"] = EmmetSyntaxKind.Xml,
            ["msbuild"] = EmmetSyntaxKind.Xml,
            ["slnx"] = EmmetSyntaxKind.Xml,
            ["awaui"] = EmmetSyntaxKind.Xml,
            ["css"] = EmmetSyntaxKind.Css,
            ["scss"] = EmmetSyntaxKind.Css,
            ["less"] = EmmetSyntaxKind.Css,
            ["sass"] = EmmetSyntaxKind.Css,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, EmmetSyntaxKind> s_extensionToSyntax =
        new Dictionary<string, EmmetSyntaxKind>(StringComparer.OrdinalIgnoreCase)
        {
            [".html"] = EmmetSyntaxKind.Html,
            [".htm"] = EmmetSyntaxKind.Html,
            [".xhtml"] = EmmetSyntaxKind.Html,
            [".razor"] = EmmetSyntaxKind.Html,
            [".cshtml"] = EmmetSyntaxKind.Html,
            [".vue"] = EmmetSyntaxKind.Html,
            [".svelte"] = EmmetSyntaxKind.Html,
            [".php"] = EmmetSyntaxKind.Html,
            [".md"] = EmmetSyntaxKind.Html,
            [".markdown"] = EmmetSyntaxKind.Html,
            [".mdx"] = EmmetSyntaxKind.Html,
            [".astro"] = EmmetSyntaxKind.Html,
            [".tsx"] = EmmetSyntaxKind.Jsx,
            [".jsx"] = EmmetSyntaxKind.Jsx,
            [".xml"] = EmmetSyntaxKind.Xml,
            [".svg"] = EmmetSyntaxKind.Xml,
            [".xaml"] = EmmetSyntaxKind.Xml,
            [".csproj"] = EmmetSyntaxKind.Xml,
            [".fsproj"] = EmmetSyntaxKind.Xml,
            [".vbproj"] = EmmetSyntaxKind.Xml,
            [".props"] = EmmetSyntaxKind.Xml,
            [".targets"] = EmmetSyntaxKind.Xml,
            [".slnx"] = EmmetSyntaxKind.Xml,
            [".awaui"] = EmmetSyntaxKind.Xml,
            [".xsd"] = EmmetSyntaxKind.Xml,
            [".xsl"] = EmmetSyntaxKind.Xml,
            [".plist"] = EmmetSyntaxKind.Xml,
            [".css"] = EmmetSyntaxKind.Css,
            [".scss"] = EmmetSyntaxKind.Css,
            [".less"] = EmmetSyntaxKind.Css,
            [".sass"] = EmmetSyntaxKind.Css,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_voidElements =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img",
            "input", "link", "meta", "param", "source", "track", "wbr",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_inlineFormattingElements =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "abbr", "b", "bdi", "bdo", "button", "cite", "code", "data", "del",
            "dfn", "em", "i", "ins", "kbd", "label", "mark", "q", "s", "samp",
            "small", "span", "strong", "sub", "sup", "time", "u", "var", "wbr",
            "h1", "h2", "h3", "h4", "h5", "h6", "p", "li", "td", "th", "dt", "dd",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_knownHtmlTagsAndAliases =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Standard HTML5 tags
            "a", "abbr", "address", "area", "article", "aside", "audio",
            "b", "base", "bdi", "bdo", "blockquote", "body", "br", "button",
            "canvas", "caption", "cite", "code", "col", "colgroup",
            "data", "datalist", "dd", "del", "details", "dfn", "dialog", "div", "dl", "dt",
            "em", "embed",
            "fieldset", "figcaption", "figure", "footer", "form",
            "h1", "h2", "h3", "h4", "h5", "h6", "head", "header", "hgroup", "hr", "html",
            "i", "iframe", "img", "input", "ins",
            "kbd",
            "label", "legend", "li", "link",
            "main", "map", "mark", "menu", "meta", "meter",
            "nav", "noscript",
            "object", "ol", "optgroup", "option", "output",
            "p", "param", "picture", "pre", "progress",
            "q",
            "rp", "rt", "ruby",
            "s", "samp", "script", "search", "section", "select", "slot", "small", "source", "span", "strong", "style", "sub", "summary", "sup", "svg",
            "table", "tbody", "td", "template", "textarea", "tfoot", "th", "thead", "time", "title", "tr", "track",
            "u", "ul",
            "var", "video",
            "wbr",
            // Common Emmet short aliases
            "btn", "hdr", "ftr", "sect", "art", "bq", "fset", "leg", "opt", "optg",
            "fig", "figc", "pic", "tarea", "str", "lorem", "lipsum",
        }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> s_implicitTagByParent =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ul"] = "li",
            ["ol"] = "li",
            ["menu"] = "li",
            ["table"] = "tr",
            ["tbody"] = "tr",
            ["thead"] = "tr",
            ["tfoot"] = "tr",
            ["tr"] = "td",
            ["select"] = "option",
            ["optgroup"] = "option",
            ["datalist"] = "option",
            ["colgroup"] = "col",
            ["picture"] = "source",
            ["audio"] = "source",
            ["video"] = "source",
            ["dl"] = "dt",
            ["p"] = "span",
            ["a"] = "span",
            ["h1"] = "span",
            ["h2"] = "span",
            ["h3"] = "span",
            ["h4"] = "span",
            ["h5"] = "span",
            ["h6"] = "span",
            ["button"] = "span",
            ["label"] = "span",
            ["span"] = "span",
            ["em"] = "span",
            ["strong"] = "span",
            ["b"] = "span",
            ["i"] = "span",
            ["small"] = "span",
            ["code"] = "span",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly record struct DefaultAttrSpec(
        string Name,
        string? Prefix,
        string? PlaceholderDefault,
        bool EmitTabstop);

    private readonly record struct TagAliasSpec(
        string TagName,
        IReadOnlyList<DefaultAttrSpec> DefaultAttributes,
        bool ForceVoid = false,
        bool OmitInnerTabstop = false);

    private static readonly FrozenDictionary<string, TagAliasSpec> s_tagAliases =
        new Dictionary<string, TagAliasSpec>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = new("a", [new("href", null, null, EmitTabstop: true)]),
            ["a:link"] = new("a", [new("href", "http://", null, EmitTabstop: true)]),
            ["a:mail"] = new("a", [new("href", "mailto:", null, EmitTabstop: true)]),
            ["a:tel"] = new("a", [new("href", "tel:+", null, EmitTabstop: true)]),
            ["img"] = new("img", [new("src", null, null, EmitTabstop: true), new("alt", null, null, EmitTabstop: true)], ForceVoid: true),
            ["input"] = new("input", [new("type", null, "text", EmitTabstop: false)], ForceVoid: true),
            ["input:text"] = new("input", [new("type", null, "text", EmitTabstop: false)], ForceVoid: true),
            ["input:t"] = new("input", [new("type", null, "text", EmitTabstop: false)], ForceVoid: true),
            ["input:checkbox"] = new("input", [new("type", null, "checkbox", EmitTabstop: false)], ForceVoid: true),
            ["input:c"] = new("input", [new("type", null, "checkbox", EmitTabstop: false)], ForceVoid: true),
            ["input:radio"] = new("input", [new("type", null, "radio", EmitTabstop: false)], ForceVoid: true),
            ["input:r"] = new("input", [new("type", null, "radio", EmitTabstop: false)], ForceVoid: true),
            ["input:email"] = new("input", [new("type", null, "email", EmitTabstop: false)], ForceVoid: true),
            ["input:password"] = new("input", [new("type", null, "password", EmitTabstop: false)], ForceVoid: true),
            ["input:p"] = new("input", [new("type", null, "password", EmitTabstop: false)], ForceVoid: true),
            ["input:number"] = new("input", [new("type", null, "number", EmitTabstop: false)], ForceVoid: true),
            ["input:submit"] = new("input", [new("type", null, "submit", EmitTabstop: false)], ForceVoid: true),
            ["input:s"] = new("input", [new("type", null, "submit", EmitTabstop: false)], ForceVoid: true),
            ["input:hidden"] = new("input", [new("type", null, "hidden", EmitTabstop: false)], ForceVoid: true),
            ["input:file"] = new("input", [new("type", null, "file", EmitTabstop: false)], ForceVoid: true),
            ["input:date"] = new("input", [new("type", null, "date", EmitTabstop: false)], ForceVoid: true),
            ["input:search"] = new("input", [new("type", null, "search", EmitTabstop: false)], ForceVoid: true),
            ["input:tel"] = new("input", [new("type", null, "tel", EmitTabstop: false)], ForceVoid: true),
            ["input:url"] = new("input", [new("type", null, "url", EmitTabstop: false)], ForceVoid: true),
            ["input:range"] = new("input", [new("type", null, "range", EmitTabstop: false)], ForceVoid: true),
            ["input:button"] = new("input", [new("type", null, "button", EmitTabstop: false)], ForceVoid: true),
            ["input:reset"] = new("input", [new("type", null, "reset", EmitTabstop: false)], ForceVoid: true),
            ["link"] = new("link", [new("rel", null, "stylesheet", EmitTabstop: false), new("href", null, "style.css", EmitTabstop: true)], ForceVoid: true),
            ["link:css"] = new("link", [new("rel", null, "stylesheet", EmitTabstop: false), new("href", null, "style.css", EmitTabstop: true)], ForceVoid: true),
            ["link:favicon"] = new("link", [new("rel", null, "shortcut icon", EmitTabstop: false), new("href", null, "favicon.ico", EmitTabstop: true), new("type", null, "image/x-icon", EmitTabstop: false)], ForceVoid: true),
            ["script:src"] = new("script", [new("src", null, null, EmitTabstop: true)], OmitInnerTabstop: true),
            ["meta:utf"] = new("meta", [new("charset", null, "UTF-8", EmitTabstop: false)], ForceVoid: true),
            ["meta:vp"] = new("meta", [new("name", null, "viewport", EmitTabstop: false), new("content", null, "width=device-width, initial-scale=1.0", EmitTabstop: false)], ForceVoid: true),
            ["label"] = new("label", [new("for", null, null, EmitTabstop: true)]),
            ["form"] = new("form", [new("action", null, null, EmitTabstop: true)]),
            ["form:get"] = new("form", [new("action", null, null, EmitTabstop: true), new("method", null, "get", EmitTabstop: false)]),
            ["form:post"] = new("form", [new("action", null, null, EmitTabstop: true), new("method", null, "post", EmitTabstop: false)]),
            ["iframe"] = new("iframe", [new("src", null, null, EmitTabstop: true)]),
            ["btn"] = new("button", []),
            ["btn:s"] = new("button", [new("type", null, "submit", EmitTabstop: false)]),
            ["btn:r"] = new("button", [new("type", null, "reset", EmitTabstop: false)]),
            ["btn:b"] = new("button", [new("type", null, "button", EmitTabstop: false)]),
            ["hdr"] = new("header", []),
            ["ftr"] = new("footer", []),
            ["sect"] = new("section", []),
            ["art"] = new("article", []),
            ["bq"] = new("blockquote", []),
            ["fset"] = new("fieldset", []),
            ["leg"] = new("legend", []),
            ["opt"] = new("option", []),
            ["optg"] = new("optgroup", []),
            ["fig"] = new("figure", []),
            ["figc"] = new("figcaption", []),
            ["pic"] = new("picture", []),
            ["tarea"] = new("textarea", []),
            ["str"] = new("strong", []),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] s_loremWords =
    [
        "lorem", "ipsum", "dolor", "sit", "amet", "consectetur", "adipiscing", "elit",
        "sed", "do", "eiusmod", "tempor", "incididunt", "ut", "labore", "et", "dolore",
        "magna", "aliqua", "enim", "ad", "minim", "veniam", "quis", "nostrud",
        "exercitation", "ullamco", "laboris", "nisi", "aliquip", "ex", "ea", "commodo",
        "consequat", "duis", "aute", "irure", "in", "reprehenderit", "voluptate", "velit",
        "esse", "cillum", "eu", "fugiat", "nulla", "pariatur", "excepteur", "sint",
        "occaecat", "cupidatat", "non", "proident", "sunt", "culpa", "qui", "officia",
        "deserunt", "mollit", "anim", "id", "est", "laborum",
    ];

    // -------------------------------------------------------------------------
    // CSS Abbreviation Tables (100+ static declarations + dynamic prefix rules)
    // -------------------------------------------------------------------------

    private static readonly FrozenDictionary<string, (string Property, string Value)> s_cssStaticDeclarations =
        new Dictionary<string, (string Property, string Value)>(StringComparer.OrdinalIgnoreCase)
        {
            // Display
            ["df"] = ("display", "flex"),
            ["d:f"] = ("display", "flex"),
            ["dif"] = ("display", "inline-flex"),
            ["d:if"] = ("display", "inline-flex"),
            ["dg"] = ("display", "grid"),
            ["d:g"] = ("display", "grid"),
            ["dig"] = ("display", "inline-grid"),
            ["d:ig"] = ("display", "inline-grid"),
            ["db"] = ("display", "block"),
            ["d:b"] = ("display", "block"),
            ["di"] = ("display", "inline"),
            ["d:i"] = ("display", "inline"),
            ["dib"] = ("display", "inline-block"),
            ["d:ib"] = ("display", "inline-block"),
            ["dn"] = ("display", "none"),
            ["d:n"] = ("display", "none"),
            ["dt"] = ("display", "table"),
            ["d:t"] = ("display", "table"),
            ["dc"] = ("display", "contents"),
            ["d:c"] = ("display", "contents"),

            // Flex & Grid alignment
            ["fdc"] = ("flex-direction", "column"),
            ["fxd:c"] = ("flex-direction", "column"),
            ["fdcr"] = ("flex-direction", "column-reverse"),
            ["fdr"] = ("flex-direction", "row"),
            ["fxd:r"] = ("flex-direction", "row"),
            ["fdrr"] = ("flex-direction", "row-reverse"),
            ["fw"] = ("flex-wrap", "wrap"),
            ["fxw:w"] = ("flex-wrap", "wrap"),
            ["fwnw"] = ("flex-wrap", "nowrap"),
            ["fxw:n"] = ("flex-wrap", "nowrap"),
            ["fwr"] = ("flex-wrap", "wrap-reverse"),
            ["f1"] = ("flex", "1"),
            ["fx1"] = ("flex", "1"),
            ["f0"] = ("flex", "0"),
            ["fa"] = ("flex", "auto"),
            ["fn"] = ("flex", "none"),
            ["fg1"] = ("flex-grow", "1"),
            ["fg0"] = ("flex-grow", "0"),
            ["fs0"] = ("flex-shrink", "0"),
            ["fs1"] = ("flex-shrink", "1"),
            ["aic"] = ("align-items", "center"),
            ["ai:c"] = ("align-items", "center"),
            ["aifs"] = ("align-items", "flex-start"),
            ["ai:fs"] = ("align-items", "flex-start"),
            ["aife"] = ("align-items", "flex-end"),
            ["ai:fe"] = ("align-items", "flex-end"),
            ["ais"] = ("align-items", "stretch"),
            ["ai:s"] = ("align-items", "stretch"),
            ["aib"] = ("align-items", "baseline"),
            ["ai:b"] = ("align-items", "baseline"),
            ["asc"] = ("align-self", "center"),
            ["asfs"] = ("align-self", "flex-start"),
            ["asfe"] = ("align-self", "flex-end"),
            ["ass"] = ("align-self", "stretch"),
            ["acc"] = ("align-content", "center"),
            ["acsb"] = ("align-content", "space-between"),
            ["jcc"] = ("justify-content", "center"),
            ["jc:c"] = ("justify-content", "center"),
            ["jcsb"] = ("justify-content", "space-between"),
            ["jc:sb"] = ("justify-content", "space-between"),
            ["jcsa"] = ("justify-content", "space-around"),
            ["jc:sa"] = ("justify-content", "space-around"),
            ["jcse"] = ("justify-content", "space-evenly"),
            ["jc:se"] = ("justify-content", "space-evenly"),
            ["jcfe"] = ("justify-content", "flex-end"),
            ["jc:fe"] = ("justify-content", "flex-end"),
            ["jcfs"] = ("justify-content", "flex-start"),
            ["jc:fs"] = ("justify-content", "flex-start"),
            ["pic"] = ("place-items", "center"),
            ["pcc"] = ("place-content", "center"),

            // Box model & sizing
            ["bxz"] = ("box-sizing", "border-box"),
            ["bxz:bb"] = ("box-sizing", "border-box"),
            ["bxzcb"] = ("box-sizing", "content-box"),
            ["bxz:cb"] = ("box-sizing", "content-box"),
            ["ma"] = ("margin", "auto"),
            ["m:a"] = ("margin", "auto"),
            ["m0a"] = ("margin", "0 auto"),
            ["wa"] = ("width", "auto"),
            ["w:a"] = ("width", "auto"),
            ["ha"] = ("height", "auto"),
            ["h:a"] = ("height", "auto"),
            ["wf"] = ("width", "100%"),
            ["hf"] = ("height", "100%"),

            // Positioning & visibility
            ["posr"] = ("position", "relative"),
            ["pos:r"] = ("position", "relative"),
            ["posa"] = ("position", "absolute"),
            ["pos:a"] = ("position", "absolute"),
            ["posf"] = ("position", "fixed"),
            ["pos:f"] = ("position", "fixed"),
            ["poss"] = ("position", "static"),
            ["pos:s"] = ("position", "static"),
            ["posst"] = ("position", "sticky"),
            ["pos:st"] = ("position", "sticky"),
            ["vh"] = ("visibility", "hidden"),
            ["v:h"] = ("visibility", "hidden"),
            ["vv"] = ("visibility", "visible"),
            ["v:v"] = ("visibility", "visible"),

            // Borders, background, outline
            ["bd1"] = ("border", "1px solid #000"),
            ["bdn"] = ("border", "none"),
            ["bd:n"] = ("border", "none"),
            ["oln"] = ("outline", "none"),
            ["ol:n"] = ("outline", "none"),
            ["bgn"] = ("background", "none"),
            ["bg:n"] = ("background", "none"),
            ["bgt"] = ("background", "transparent"),
            ["bgct"] = ("background-color", "transparent"),
            ["bgrn"] = ("background-repeat", "no-repeat"),
            ["bgsc"] = ("background-size", "cover"),
            ["bgsct"] = ("background-size", "contain"),
            ["bgpc"] = ("background-position", "center"),

            // Typography
            ["fwb"] = ("font-weight", "bold"),
            ["fw:b"] = ("font-weight", "bold"),
            ["fwn"] = ("font-weight", "normal"),
            ["fw:n"] = ("font-weight", "normal"),
            ["fsi"] = ("font-style", "italic"),
            ["fs:i"] = ("font-style", "italic"),
            ["fsn"] = ("font-style", "normal"),
            ["fs:n"] = ("font-style", "normal"),
            ["tac"] = ("text-align", "center"),
            ["ta:c"] = ("text-align", "center"),
            ["tal"] = ("text-align", "left"),
            ["ta:l"] = ("text-align", "left"),
            ["tar"] = ("text-align", "right"),
            ["ta:r"] = ("text-align", "right"),
            ["taj"] = ("text-align", "justify"),
            ["ta:j"] = ("text-align", "justify"),
            ["tdn"] = ("text-decoration", "none"),
            ["td:n"] = ("text-decoration", "none"),
            ["tdu"] = ("text-decoration", "underline"),
            ["td:u"] = ("text-decoration", "underline"),
            ["tdlt"] = ("text-decoration", "line-through"),
            ["ttup"] = ("text-transform", "uppercase"),
            ["ttu"] = ("text-transform", "uppercase"),
            ["tt:u"] = ("text-transform", "uppercase"),
            ["ttlo"] = ("text-transform", "lowercase"),
            ["ttl"] = ("text-transform", "lowercase"),
            ["tt:l"] = ("text-transform", "lowercase"),
            ["ttc"] = ("text-transform", "capitalize"),
            ["tt:c"] = ("text-transform", "capitalize"),
            ["ttn"] = ("text-transform", "none"),
            ["tt:n"] = ("text-transform", "none"),
            ["wsnw"] = ("white-space", "nowrap"),
            ["whs:nw"] = ("white-space", "nowrap"),
            ["wsp"] = ("white-space", "pre"),
            ["wspw"] = ("white-space", "pre-wrap"),
            ["toe"] = ("text-overflow", "ellipsis"),
            ["vam"] = ("vertical-align", "middle"),
            ["va:m"] = ("vertical-align", "middle"),
            ["vat"] = ("vertical-align", "top"),
            ["va:t"] = ("vertical-align", "top"),
            ["vab"] = ("vertical-align", "bottom"),
            ["va:b"] = ("vertical-align", "bottom"),
            ["lsn"] = ("list-style", "none"),
            ["lis:n"] = ("list-style", "none"),

            // Overflow
            ["ovh"] = ("overflow", "hidden"),
            ["ov:h"] = ("overflow", "hidden"),
            ["ova"] = ("overflow", "auto"),
            ["ov:a"] = ("overflow", "auto"),
            ["ovs"] = ("overflow", "scroll"),
            ["ov:s"] = ("overflow", "scroll"),
            ["ovv"] = ("overflow", "visible"),
            ["ov:v"] = ("overflow", "visible"),
            ["ovxh"] = ("overflow-x", "hidden"),
            ["ovxa"] = ("overflow-x", "auto"),
            ["ovyh"] = ("overflow-y", "hidden"),
            ["ovya"] = ("overflow-y", "auto"),

            // Interaction & layout misc
            ["cp"] = ("cursor", "pointer"),
            ["cur:p"] = ("cursor", "pointer"),
            ["cd"] = ("cursor", "default"),
            ["cur:d"] = ("cursor", "default"),
            ["cm"] = ("cursor", "move"),
            ["cur:m"] = ("cursor", "move"),
            ["cna"] = ("cursor", "not-allowed"),
            ["usn"] = ("user-select", "none"),
            ["usa"] = ("user-select", "all"),
            ["pe"] = ("pointer-events", "none"),
            ["pen"] = ("pointer-events", "none"),
            ["pea"] = ("pointer-events", "auto"),
            ["fl"] = ("float", "left"),
            ["fl:l"] = ("float", "left"),
            ["fr"] = ("float", "right"),
            ["fl:r"] = ("float", "right"),
            ["fln"] = ("float", "none"),
            ["clb"] = ("clear", "both"),
            ["ofc"] = ("object-fit", "cover"),
            ["ofct"] = ("object-fit", "contain"),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly record struct CssNumericPropertySpec(
        string Prefix,
        string Property,
        bool Unitless,
        bool AllowMultiValue,
        bool PreferVwForV);

    // Ordered longest-prefix-first so e.g. "gap" matches before "g", "miw" before "m", "fz" before "f".
    private static readonly CssNumericPropertySpec[] s_cssNumericPrefixes =
    [
        new("rgap", "row-gap", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("cgap", "column-gap", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("bdrs", "border-radius", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("gap", "gap", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("miw", "min-width", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("mih", "min-height", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("maw", "max-width", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("mah", "max-height", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("ins", "inset", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("bdw", "border-width", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("lts", "letter-spacing", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("fxb", "flex-basis", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("fxg", "flex-grow", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("fxs", "flex-shrink", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("ord", "order", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("mw", "max-width", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("mh", "max-height", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("mt", "margin-top", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("mr", "margin-right", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("mb", "margin-bottom", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("ml", "margin-left", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("mx", "margin-inline", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("my", "margin-block", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("pt", "padding-top", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("pr", "padding-right", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("pb", "padding-bottom", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("pl", "padding-left", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("px", "padding-inline", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("py", "padding-block", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("br", "border-radius", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("fz", "font-size", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("fw", "font-weight", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("lh", "line-height", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("ls", "letter-spacing", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("op", "opacity", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("zi", "z-index", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("rg", "row-gap", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("cg", "column-gap", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("fb", "flex-basis", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("fg", "flex-grow", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("fs", "flex-shrink", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("fx", "flex", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("m", "margin", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("p", "padding", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("w", "width", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("h", "height", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("t", "top", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("r", "right", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("b", "bottom", Unitless: false, AllowMultiValue: false, PreferVwForV: false),
        new("l", "left", Unitless: false, AllowMultiValue: false, PreferVwForV: true),
        new("g", "gap", Unitless: false, AllowMultiValue: true, PreferVwForV: false),
        new("z", "z-index", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
        new("f", "flex", Unitless: true, AllowMultiValue: false, PreferVwForV: false),
    ];

    private static readonly (string Prefix, string Property)[] s_cssColorPrefixes =
    [
        ("fill", "fill"),
        ("bgc", "background-color"),
        ("bdc", "border-color"),
        ("stk", "stroke"),
        ("bg", "background"),
        ("c", "color"),
    ];

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Resolves whether a document language ID or file path supports Emmet expansion, returning its
    /// <see cref="EmmetSyntaxKind"/> (<see cref="EmmetSyntaxKind.Html"/>, <see cref="EmmetSyntaxKind.Jsx"/>,
    /// <see cref="EmmetSyntaxKind.Xml"/>, or <see cref="EmmetSyntaxKind.Css"/>).
    /// </summary>
    public static bool TryResolveSyntax(string? languageId, string? filePath, out EmmetSyntaxKind syntax)
    {
        if (!string.IsNullOrWhiteSpace(languageId))
        {
            var trimmedId = languageId.Trim();
            if (s_languageIdToSyntax.TryGetValue(trimmedId, out syntax))
                return true;

            // Respect explicit non-Emmet language modes (e.g. csharp, typescript, json) unless plaintext.
            if (!string.Equals(trimmedId, "plaintext", StringComparison.OrdinalIgnoreCase))
            {
                syntax = default;
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var ext = Path.GetExtension(filePath.Trim());
            if (!string.IsNullOrEmpty(ext) && s_extensionToSyntax.TryGetValue(ext, out syntax))
                return true;
        }

        syntax = default;
        return false;
    }

    /// <summary>
    /// Safely extracts an Emmet abbreviation ending immediately before <paramref name="caretColumn1Based"/> on
    /// <paramref name="lineText"/>, balancing brackets and rejecting comments, strings, unclosed tags, single punctuation,
    /// and plain prose.
    /// </summary>
    public static bool TryExtractAbbreviation(
        string lineText,
        int caretColumn1Based,
        EmmetSyntaxKind syntax,
        out EmmetExtractionResult extraction)
    {
        extraction = default;
        if (string.IsNullOrEmpty(lineText) || caretColumn1Based <= 1 || caretColumn1Based > lineText.Length + 1)
            return false;

        int end = caretColumn1Based - 1;
        ReadOnlySpan<char> line = lineText.AsSpan();

        // Caret must not be immediately after whitespace or inside the middle of an identifier word.
        if (char.IsWhiteSpace(line[end - 1]))
            return false;
        if (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_'))
            return false;

        // Forward lexical pass across line[..end] to identify comments, quotes, open HTML tags, and tag-close '>' positions.
        var scan = ScanLinePrefixLexicalState(line[..end], syntax);
        if (scan.InLineComment || scan.InBlockComment || scan.InHtmlComment || scan.InOpenTag)
            return false;

        if (syntax == EmmetSyntaxKind.Css)
            return TryExtractCssAbbreviation(lineText, end, in scan, out extraction);

        return TryExtractMarkupAbbreviation(lineText, end, syntax, in scan, out extraction);
    }

    /// <summary>Expands a standalone Emmet markup or CSS abbreviation.</summary>
    public static EmmetExpandResult Expand(string abbreviation, EmmetExpandOptions options)
    {
        if (string.IsNullOrWhiteSpace(abbreviation))
            return Failed(options.Syntax);

        var trimmed = abbreviation.Trim();
        var normalizedOptions = NormalizeOptions(options);

        if (normalizedOptions.Syntax == EmmetSyntaxKind.Css)
            return ExpandCss(trimmed, normalizedOptions);

        // Special HTML5 document boilerplate abbreviations: `!` and `html:5`.
        if (trimmed is "!" || string.Equals(trimmed, "html:5", StringComparison.OrdinalIgnoreCase))
            return ExpandHtml5Document(normalizedOptions);

        if (!TryParseMarkupAst(trimmed, allowImplicitRepeat: false, out var roots) || roots.Count == 0)
            return Failed(normalizedOptions.Syntax);

        var renderer = new MarkupRenderer(normalizedOptions, wrapMode: WrapRenderContext.None);
        if (!renderer.RenderRoots(roots))
            return Failed(normalizedOptions.Syntax);

        return new EmmetExpandResult(
            Succeeded: true,
            ExpandedSnippet: renderer.GetSnippetText(),
            PlainPreview: renderer.GetPlainPreviewText(),
            Syntax: normalizedOptions.Syntax);
    }

    /// <summary>
    /// Wraps <paramref name="selectedText"/> using <paramref name="abbreviation"/>, placing the content into the
    /// deepest innermost element or — when the abbreviation uses an implicit <c>*</c> multiplier such as <c>ul&gt;li*</c> —
    /// wrapping each non-empty line in its own repeated element.
    /// </summary>
    public static EmmetExpandResult WrapWithAbbreviation(
        string abbreviation,
        string selectedText,
        EmmetExpandOptions options)
    {
        if (string.IsNullOrWhiteSpace(abbreviation))
            return Failed(options.Syntax);

        var normalizedOptions = NormalizeOptions(options);
        if (normalizedOptions.Syntax == EmmetSyntaxKind.Css)
            return Failed(normalizedOptions.Syntax);

        var trimmed = abbreviation.Trim();
        if (!TryParseMarkupAst(trimmed, allowImplicitRepeat: true, out var roots) || roots.Count == 0)
            return Failed(normalizedOptions.Syntax);

        var rawText = selectedText ?? string.Empty;
        bool hasImplicitRepeat = ContainsImplicitRepeat(roots);

        if (hasImplicitRepeat)
        {
            var nonEmptyLines = ExtractNonEmptyTrimmedLines(rawText);
            if (nonEmptyLines.Count == 0)
                nonEmptyLines.Add(string.Empty);

            int clampedCount = Math.Min(nonEmptyLines.Count, MaxRepeatCount);
            if (nonEmptyLines.Count > clampedCount)
                nonEmptyLines.RemoveRange(clampedCount, nonEmptyLines.Count - clampedCount);

            var rewritten = ApplyImplicitRepeatCount(roots, nonEmptyLines.Count);
            var wrapCtx = WrapRenderContext.ForLineByLine(nonEmptyLines);
            var renderer = new MarkupRenderer(normalizedOptions, wrapCtx);
            if (!renderer.RenderRoots(rewritten))
                return Failed(normalizedOptions.Syntax);

            return new EmmetExpandResult(
                Succeeded: true,
                ExpandedSnippet: renderer.GetSnippetText(),
                PlainPreview: renderer.GetPlainPreviewText(),
                Syntax: normalizedOptions.Syntax);
        }

        // Single-wrapper mode: check explicit `$#` placeholder first, else target deepest non-void element.
        if (ContainsWrapPlaceholder(roots))
        {
            var wrapCtx = WrapRenderContext.ForSinglePlaceholder(rawText);
            var renderer = new MarkupRenderer(normalizedOptions, wrapCtx);
            if (!renderer.RenderRoots(roots))
                return Failed(normalizedOptions.Syntax);

            return new EmmetExpandResult(
                Succeeded: true,
                ExpandedSnippet: renderer.GetSnippetText(),
                PlainPreview: renderer.GetPlainPreviewText(),
                Syntax: normalizedOptions.Syntax);
        }

        var targetElement = FindDeepestWrappableElement(roots);
        if (targetElement is null)
            return Failed(normalizedOptions.Syntax);

        var singleWrapCtx = WrapRenderContext.ForSingleElement(targetElement, rawText);
        var singleRenderer = new MarkupRenderer(normalizedOptions, singleWrapCtx);
        if (!singleRenderer.RenderRoots(roots))
            return Failed(normalizedOptions.Syntax);

        return new EmmetExpandResult(
            Succeeded: true,
            ExpandedSnippet: singleRenderer.GetSnippetText(),
            PlainPreview: singleRenderer.GetPlainPreviewText(),
            Syntax: normalizedOptions.Syntax);
    }

    // -------------------------------------------------------------------------
    // Extraction Helpers
    // -------------------------------------------------------------------------

    private readonly struct LinePrefixScanResult(
        bool inLineComment,
        bool inBlockComment,
        bool inHtmlComment,
        bool inOpenTag,
        bool inStandaloneString,
        int quoteOpenIndex,
        HashSet<int>? htmlTagCloseIndices)
    {
        public bool InLineComment { get; } = inLineComment;
        public bool InBlockComment { get; } = inBlockComment;
        public bool InHtmlComment { get; } = inHtmlComment;
        public bool InOpenTag { get; } = inOpenTag;
        public bool InStandaloneString { get; } = inStandaloneString;
        public int QuoteOpenIndex { get; } = quoteOpenIndex;
        public HashSet<int>? HtmlTagCloseIndices { get; } = htmlTagCloseIndices;

        public bool IsHtmlTagCloseAt(int index) =>
            HtmlTagCloseIndices is not null && HtmlTagCloseIndices.Contains(index);
    }

    private static LinePrefixScanResult ScanLinePrefixLexicalState(ReadOnlySpan<char> prefix, EmmetSyntaxKind syntax)
    {
        bool inLineComment = false;
        bool inBlockComment = false;
        bool inHtmlComment = false;
        bool inOpenTag = false;
        char openTagQuote = '\0';
        char standaloneQuote = '\0';
        int standaloneQuoteIndex = -1;
        int emmetSquareDepth = 0;
        int emmetCurlyDepth = 0;
        char emmetAttrQuote = '\0';
        HashSet<int>? htmlTagCloses = null;

        for (int i = 0; i < prefix.Length; i++)
        {
            char c = prefix[i];

            if (inLineComment)
                break;

            if (inBlockComment)
            {
                if (c == '*' && i + 1 < prefix.Length && prefix[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                continue;
            }

            if (inHtmlComment)
            {
                if (c == '-' && i + 2 < prefix.Length && prefix[i + 1] == '-' && prefix[i + 2] == '>')
                {
                    inHtmlComment = false;
                    i += 2;
                }
                continue;
            }

            if (inOpenTag)
            {
                if (openTagQuote != '\0')
                {
                    if (c == '\\' && i + 1 < prefix.Length)
                    {
                        i++;
                        continue;
                    }
                    if (c == openTagQuote)
                        openTagQuote = '\0';
                }
                else
                {
                    if (c is '"' or '\'')
                    {
                        openTagQuote = c;
                    }
                    else if (c == '>')
                    {
                        inOpenTag = false;
                        htmlTagCloses ??= [];
                        htmlTagCloses.Add(i);
                    }
                }
                continue;
            }

            // Inside Emmet `[...]` attribute block (only outside standalone quotes and for markup syntaxes).
            if (syntax != EmmetSyntaxKind.Css && standaloneQuote == '\0' && emmetSquareDepth > 0)
            {
                if (emmetAttrQuote != '\0')
                {
                    if (c == '\\' && i + 1 < prefix.Length)
                    {
                        i++;
                        continue;
                    }
                    if (c == emmetAttrQuote)
                        emmetAttrQuote = '\0';
                }
                else
                {
                    if (c is '"' or '\'')
                        emmetAttrQuote = c;
                    else if (c == '[')
                        emmetSquareDepth++;
                    else if (c == ']')
                        emmetSquareDepth--;
                }
                continue;
            }

            // Inside Emmet `{...}` text block (markup syntaxes).
            if (syntax != EmmetSyntaxKind.Css && standaloneQuote == '\0' && emmetCurlyDepth > 0)
            {
                if (c == '\\' && i + 1 < prefix.Length)
                {
                    i++;
                    continue;
                }
                if (c == '{')
                    emmetCurlyDepth++;
                else if (c == '}')
                    emmetCurlyDepth--;
                continue;
            }

            if (standaloneQuote != '\0')
            {
                if (c == '\\' && i + 1 < prefix.Length)
                {
                    i++;
                    continue;
                }
                if (c == standaloneQuote)
                {
                    standaloneQuote = '\0';
                    standaloneQuoteIndex = -1;
                }
                continue;
            }

            // Comment openers
            if (syntax != EmmetSyntaxKind.Css &&
                c == '<' &&
                i + 3 < prefix.Length &&
                prefix[i + 1] == '!' &&
                prefix[i + 2] == '-' &&
                prefix[i + 3] == '-')
            {
                inHtmlComment = true;
                i += 3;
                continue;
            }

            if (c == '/' && i + 1 < prefix.Length && prefix[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '/' && i + 1 < prefix.Length && prefix[i + 1] == '/')
            {
                // Avoid misclassifying protocol schemes like "http://" or "https://" as line comments.
                if (i == 0 || prefix[i - 1] != ':')
                {
                    inLineComment = true;
                    break;
                }
            }

            // HTML/JSX/XML opening/closing tag detection (`<div`, `</div`, `<!DOCTYPE`, `<?xml`).
            if (syntax != EmmetSyntaxKind.Css &&
                c == '<' &&
                i + 1 < prefix.Length &&
                (char.IsAsciiLetter(prefix[i + 1]) || prefix[i + 1] is '/' or '!' or '?'))
            {
                inOpenTag = true;
                openTagQuote = '\0';
                continue;
            }

            // Emmet attribute/text bracket tracking when directly attached to a token or starting an implicit element.
            if (syntax != EmmetSyntaxKind.Css &&
                c == '[' &&
                (i == 0 || char.IsWhiteSpace(prefix[i - 1]) || IsPotentialEmmetBracketHost(prefix[i - 1]) || prefix[i - 1] is '>' or '+' or '^' or '('))
            {
                emmetSquareDepth = 1;
                emmetAttrQuote = '\0';
                continue;
            }

            if (syntax != EmmetSyntaxKind.Css && c == '{' && (i == 0 || IsPotentialEmmetCurlyHost(prefix[i - 1])))
            {
                emmetCurlyDepth = 1;
                continue;
            }

            if (c is '"' or '\'' or '`')
            {
                standaloneQuote = c;
                standaloneQuoteIndex = i;
            }
        }

        return new LinePrefixScanResult(
            inLineComment,
            inBlockComment,
            inHtmlComment,
            inOpenTag,
            standaloneQuote != '\0',
            standaloneQuoteIndex,
            htmlTagCloses);
    }

    private static bool IsPotentialEmmetBracketHost(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ']' or '}' or ')';

    private static bool IsPotentialEmmetCurlyHost(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ']' or '}' or ')' or '>' or '+' or '^' or ' ' or '\t';

    private static bool TryExtractCssAbbreviation(
        string lineText,
        int end,
        in LinePrefixScanResult scan,
        out EmmetExtractionResult extraction)
    {
        extraction = default;
        if (scan.InStandaloneString)
            return false;

        ReadOnlySpan<char> line = lineText.AsSpan();
        int start = end;
        while (start > 0 && s_cssAbbrevChars.Contains(line[start - 1]))
            start--;

        if (start >= end)
            return false;

        // Boundary check: CSS property abbreviation must be at line start or after whitespace, '{', or ';'.
        if (start > 0 && !char.IsWhiteSpace(line[start - 1]) && line[start - 1] is not '{' and not ';')
            return false;

        // Must start with an ASCII letter (rejects `.card` class selectors, `#app` ID selectors, `12px` bare values).
        if (!char.IsAsciiLetter(line[start]))
            return false;

        var candidate = lineText[start..end];
        var expanded = ExpandCss(candidate, new EmmetExpandOptions(Syntax: EmmetSyntaxKind.Css, EmitSnippetTabstops: false));
        if (!expanded.Succeeded)
            return false;

        extraction = new EmmetExtractionResult(candidate, start + 1, end + 1);
        return true;
    }

    private static bool TryExtractMarkupAbbreviation(
        string lineText,
        int end,
        EmmetSyntaxKind syntax,
        in LinePrefixScanResult scan,
        out EmmetExtractionResult extraction)
    {
        extraction = default;
        ReadOnlySpan<char> line = lineText.AsSpan();

        int squareDepth = 0;
        int curlyDepth = 0;
        int parenDepth = 0;
        char attrQuote = '\0';
        int start = end;

        for (int i = end - 1; i >= 0; i--)
        {
            char c = line[i];

            if (squareDepth > 0)
            {
                if (attrQuote != '\0')
                {
                    if (c == attrQuote && !IsEscapedBackward(line, i))
                        attrQuote = '\0';
                    start = i;
                    continue;
                }

                if (c is '"' or '\'' && !IsEscapedBackward(line, i))
                {
                    attrQuote = c;
                    start = i;
                    continue;
                }

                if (c == ']' && !IsEscapedBackward(line, i))
                {
                    squareDepth++;
                    start = i;
                    continue;
                }

                if (c == '[' && !IsEscapedBackward(line, i))
                {
                    squareDepth--;
                    start = i;
                    continue;
                }

                start = i;
                continue;
            }

            if (curlyDepth > 0)
            {
                if (c == '}' && !IsEscapedBackward(line, i))
                {
                    curlyDepth++;
                    start = i;
                    continue;
                }

                if (c == '{' && !IsEscapedBackward(line, i))
                {
                    curlyDepth--;
                    start = i;
                    continue;
                }

                start = i;
                continue;
            }

            // Outside `[...]` and `{...}`
            if (c == ']')
            {
                squareDepth++;
                start = i;
                continue;
            }

            if (c == '}')
            {
                curlyDepth++;
                start = i;
                continue;
            }

            if (c == ')')
            {
                parenDepth++;
                start = i;
                continue;
            }

            if (c == '(')
            {
                if (parenDepth > 0)
                {
                    parenDepth--;
                    start = i;
                    continue;
                }
                break;
            }

            if (c is '[' or '{')
                break;

            if (char.IsWhiteSpace(c))
                break;

            // Stop at HTML tag closing `>` or JS/TS arrow `=>`.
            if (c == '>')
            {
                if (scan.IsHtmlTagCloseAt(i) || (i > 0 && line[i - 1] == '='))
                    break;

                start = i;
                continue;
            }

            // `!` is only valid as the standalone HTML5 boilerplate `!` (not `!isLoading` or `Hello!`).
            if (c == '!')
            {
                if (i == end - 1 && (i == 0 || char.IsWhiteSpace(line[i - 1]) || scan.IsHtmlTagCloseAt(i - 1)))
                {
                    start = i;
                }
                break;
            }

            if (s_markupAbbrevChars.Contains(c))
            {
                start = i;
                continue;
            }

            break;
        }

        if (squareDepth != 0 || curlyDepth != 0 || parenDepth != 0 || attrQuote != '\0')
            return false;

        if (start >= end)
            return false;

        // Reject abbreviations inside an unclosed standalone string literal opened before `start`.
        if (scan.InStandaloneString && scan.QuoteOpenIndex < start)
            return false;

        // Validate left boundary before `start`: only start-of-line, whitespace, HTML tag close `>`, `(`, or `{`.
        if (start > 0)
        {
            char prev = line[start - 1];
            bool validBoundary = char.IsWhiteSpace(prev) ||
                                 (prev == '>' && scan.IsHtmlTagCloseAt(start - 1)) ||
                                 prev is '(' or '{';
            if (!validBoundary)
                return false;
        }

        var candidate = lineText[start..end];
        if (!IsSafeMarkupCandidate(candidate, line[..start], syntax, in scan))
            return false;

        // Final consistency check: candidate must actually expand cleanly.
        var expanded = Expand(candidate, new EmmetExpandOptions(Syntax: syntax, EmitSnippetTabstops: false));
        if (!expanded.Succeeded)
            return false;

        extraction = new EmmetExtractionResult(candidate, start + 1, end + 1);
        return true;
    }

    private static bool IsSafeMarkupCandidate(
        string candidate,
        ReadOnlySpan<char> beforeCandidate,
        EmmetSyntaxKind syntax,
        in LinePrefixScanResult scan)
    {
        if (candidate.Length == 0)
            return false;

        if (candidate is "!")
            return syntax != EmmetSyntaxKind.Xml;

        if (string.Equals(candidate, "html:5", StringComparison.OrdinalIgnoreCase))
            return true;

        ReadOnlySpan<char> span = candidate.AsSpan();

        // Reject pure digits or pure punctuation (no ASCII letters and no `{...}` text node).
        bool hasAsciiLetter = false;
        for (int i = 0; i < span.Length; i++)
        {
            if (char.IsAsciiLetter(span[i]))
            {
                hasAsciiLetter = true;
                break;
            }
        }

        if (!hasAsciiLetter && !span.Contains('{'))
            return false;

        bool hasEmmetOperator = span.ContainsAny(s_markupOperatorChars);
        if (!hasEmmetOperator)
        {
            // Bare word with no Emmet operators: guard aggressively against plain prose and code keywords!
            if (IsPrecededByProseOnLine(beforeCandidate, in scan))
                return false;

            if (TryParseLoremWordCount(span, out _))
                return true;

            if (syntax == EmmetSyntaxKind.Xml)
                return char.IsAsciiLetter(span[0]);

            return s_knownHtmlTagsAndAliases.Contains(candidate);
        }

        return true;
    }

    private static bool IsPrecededByProseOnLine(ReadOnlySpan<char> before, in LinePrefixScanResult scan)
    {
        int i = before.Length - 1;
        while (i >= 0 && char.IsWhiteSpace(before[i]))
            i--;

        if (i < 0)
            return false;

        // Allowed non-prose hosts immediately preceding a bare tag: HTML closing `>`, `(`, `{`, `=>`.
        char lastNonWs = before[i];
        if (lastNonWs == '>' && (scan.IsHtmlTagCloseAt(i) || (i > 0 && before[i - 1] == '=')))
            return false;
        if (lastNonWs is '(' or '{')
            return false;

        // Any other preceding text on the same line (e.g. "Hello world", "This is a", "const p") is prose/code.
        return true;
    }

    private static bool IsEscapedBackward(ReadOnlySpan<char> text, int index)
    {
        int backslashes = 0;
        for (int j = index - 1; j >= 0 && text[j] == '\\'; j--)
            backslashes++;
        return (backslashes & 1) == 1;
    }

    // -------------------------------------------------------------------------
    // HTML5 Boilerplate
    // -------------------------------------------------------------------------

    private static EmmetExpandResult ExpandHtml5Document(EmmetExpandOptions options)
    {
        var eol = options.Eol;
        var indent = options.IndentUnit;
        var lineIndent = options.LineIndent;
        var selfClose = options.Syntax is EmmetSyntaxKind.Jsx or EmmetSyntaxKind.Xml ? " /" : "";

        var snippetSb = new StringBuilder(256);
        var plainSb = new StringBuilder(256);

        void AppendBoth(string s)
        {
            snippetSb.Append(s);
            plainSb.Append(s);
        }

        void AppendNewLine(int depth = 0)
        {
            snippetSb.Append(eol).Append(lineIndent);
            plainSb.Append(eol).Append(lineIndent);
            for (int i = 0; i < depth; i++)
            {
                snippetSb.Append(indent);
                plainSb.Append(indent);
            }
        }

        AppendBoth("<!DOCTYPE html>");
        AppendNewLine();
        AppendBoth("<html lang=\"en\">");
        AppendNewLine();
        AppendBoth("<head>");
        AppendNewLine(1);
        AppendBoth($"<meta charset=\"UTF-8\"{selfClose}>");
        AppendNewLine(1);
        AppendBoth($"<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\"{selfClose}>");
        AppendNewLine(1);
        AppendBoth("<title>");
        if (options.EmitSnippetTabstops)
            snippetSb.Append("${1:Document}");
        else
            snippetSb.Append("Document");
        plainSb.Append("Document");
        AppendBoth("</title>");
        AppendNewLine();
        AppendBoth("</head>");
        AppendNewLine();
        AppendBoth("<body>");
        AppendNewLine(1);
        if (options.EmitSnippetTabstops)
            snippetSb.Append("$0");
        AppendNewLine();
        AppendBoth("</body>");
        AppendNewLine();
        AppendBoth("</html>");

        return new EmmetExpandResult(
            Succeeded: true,
            ExpandedSnippet: snippetSb.ToString(),
            PlainPreview: plainSb.ToString(),
            Syntax: options.Syntax);
    }

    // -------------------------------------------------------------------------
    // Markup Parser -> C# 15 Closed AST
    // -------------------------------------------------------------------------

    private sealed class MutableElementBuilder
    {
        public string TagName = string.Empty;
        public bool IsImplicitTag;
        public string? Id;
        public List<string>? Classes;
        public List<EmmetAttribute>? Attributes;
        public string? TextContent;
        public List<MutableNodeBuilder> Children = [];
        public bool SelfClosing;
        public int RepeatCount = 1;
        public bool HasImplicitRepeat;
    }

    private sealed class MutableNodeBuilder
    {
        public MutableElementBuilder? Element;
        public string? Text;
        public int LoremWordCount;
        public List<MutableNodeBuilder>? GroupChildren;
        public int RepeatCount = 1;
        public bool HasImplicitRepeat;

        public EmmetNode Freeze()
        {
            if (Element is { } el)
            {
                List<EmmetNode> frozenChildren = el.Children.Count > 0
                    ? [with(capacity: el.Children.Count)]
                    : [];
                for (int i = 0; i < el.Children.Count; i++)
                    frozenChildren.Add(el.Children[i].Freeze());

                return new EmmetElementNode(
                    TagName: el.TagName,
                    IsImplicitTag: el.IsImplicitTag,
                    Id: el.Id,
                    Classes: el.Classes is not null ? el.Classes : [],
                    Attributes: el.Attributes is not null ? el.Attributes : [],
                    TextContent: el.TextContent,
                    Children: frozenChildren,
                    SelfClosing: el.SelfClosing,
                    RepeatCount: el.RepeatCount,
                    HasImplicitRepeat: el.HasImplicitRepeat);
            }

            if (GroupChildren is { } gc)
            {
                List<EmmetNode> frozenChildren = gc.Count > 0
                    ? [with(capacity: gc.Count)]
                    : [];
                for (int i = 0; i < gc.Count; i++)
                    frozenChildren.Add(gc[i].Freeze());

                return new EmmetGroupNode(
                    Children: frozenChildren,
                    RepeatCount: RepeatCount,
                    HasImplicitRepeat: HasImplicitRepeat);
            }

            return new EmmetTextNode(
                Text: Text ?? string.Empty,
                RepeatCount: RepeatCount,
                HasImplicitRepeat: HasImplicitRepeat,
                LoremWordCount: LoremWordCount);
        }
    }

    private ref struct MarkupParser(ReadOnlySpan<char> input, bool allowImplicitRepeat)
    {
        private readonly ReadOnlySpan<char> _input = input;
        private readonly bool _allowImplicitRepeat = allowImplicitRepeat;
        private int _pos = 0;
        private int _groupDepth = 0;

        public bool IsAtEnd => _pos >= _input.Length;

        public bool TryParseSequence(bool stopAtCloseParen, out List<MutableNodeBuilder> roots)
        {
            roots = [];
            List<List<MutableNodeBuilder>> containerStack = [with(capacity: 8), roots];
            MutableNodeBuilder? lastNode = null;

            while (_pos < _input.Length)
            {
                if (stopAtCloseParen && _input[_pos] == ')')
                    break;

                if (lastNode is not null)
                {
                    char op = _input[_pos];
                    if (op == '>')
                    {
                        _pos++;
                        var childTarget = ResolveChildTargetList(lastNode);
                        if (childTarget is null)
                            return false;
                        containerStack.Add(childTarget);
                    }
                    else if (op == '+')
                    {
                        _pos++;
                    }
                    else if (op == '^')
                    {
                        while (_pos < _input.Length && _input[_pos] == '^')
                        {
                            _pos++;
                            if (containerStack.Count > 1)
                                containerStack.RemoveAt(containerStack.Count - 1);
                        }

                        // Tolerate optional trailing `+` after `^` (e.g. `^+div`) or stop cleanly at `)`.
                        if (_pos < _input.Length && _input[_pos] == '+')
                            _pos++;
                        if (_pos >= _input.Length || (stopAtCloseParen && _input[_pos] == ')'))
                            return false;
                    }
                    else
                    {
                        return false;
                    }
                }

                if (_pos >= _input.Length || (stopAtCloseParen && _input[_pos] == ')'))
                    return false;

                if (!TryParseItem(out var item))
                    return false;

                containerStack[^1].Add(item);
                lastNode = item;
            }

            return roots.Count > 0;
        }

        private static List<MutableNodeBuilder>? ResolveChildTargetList(MutableNodeBuilder node)
        {
            if (node.Element is { } el)
                return el.Children;

            if (node.GroupChildren is { Count: > 0 } group)
            {
                // Attach `>` after a group to the last element inside the group if present, else the group itself.
                for (int i = group.Count - 1; i >= 0; i--)
                {
                    if (group[i].Element is { } groupEl)
                        return groupEl.Children;
                }
                return group;
            }

            return null;
        }

        private bool TryParseItem(out MutableNodeBuilder node)
        {
            node = null!;
            if (_pos >= _input.Length)
                return false;

            char c = _input[_pos];
            if (c == '(')
                return TryParseGroup(out node);
            if (c == '{')
                return TryParseStandaloneText(out node);

            return TryParseElement(out node);
        }

        private bool TryParseGroup(out MutableNodeBuilder node)
        {
            node = null!;
            if (_groupDepth >= MaxGroupNestingDepth)
                return false;

            _pos++; // consume '('
            _groupDepth++;
            bool parsed = TryParseSequence(stopAtCloseParen: true, out var children);
            _groupDepth--;

            if (!parsed || _pos >= _input.Length || _input[_pos] != ')')
                return false;

            _pos++; // consume ')'

            if (!TryParseOptionalMultiplier(out int repeatCount, out bool hasImplicitRepeat))
                return false;

            node = new MutableNodeBuilder
            {
                GroupChildren = children,
                RepeatCount = repeatCount,
                HasImplicitRepeat = hasImplicitRepeat,
            };
            return true;
        }

        private bool TryParseStandaloneText(out MutableNodeBuilder node)
        {
            node = null!;
            if (!TryParseCurlyText(out var text))
                return false;

            if (!TryParseOptionalMultiplier(out int repeatCount, out bool hasImplicitRepeat))
                return false;

            node = new MutableNodeBuilder
            {
                Text = text,
                RepeatCount = repeatCount,
                HasImplicitRepeat = hasImplicitRepeat,
            };
            return true;
        }

        private bool TryParseElement(out MutableNodeBuilder node)
        {
            node = null!;
            string tagName = string.Empty;
            bool hasTag = false;

            if (_pos < _input.Length && char.IsAsciiLetter(_input[_pos]))
            {
                int tagStart = _pos;
                _pos++;
                while (_pos < _input.Length && IsTagNameChar(_input[_pos]))
                    _pos++;

                tagName = _input[tagStart.._pos].ToString();
                hasTag = true;
            }

            string? id = null;
            List<string>? classes = null;
            List<EmmetAttribute>? attributes = null;
            string? textContent = null;
            bool selfClosing = false;
            bool hasModifier = false;

            while (_pos < _input.Length)
            {
                char c = _input[_pos];
                if (c == '#')
                {
                    _pos++;
                    if (!TryParseIdentifierWithNumbering(allowTailwindColonSlash: false, out var parsedId))
                        return false;
                    id = parsedId;
                    hasModifier = true;
                }
                else if (c == '.')
                {
                    _pos++;
                    if (!TryParseIdentifierWithNumbering(allowTailwindColonSlash: true, out var parsedClass))
                        return false;
                    classes ??= [];
                    classes.Add(parsedClass);
                    hasModifier = true;
                }
                else if (c == '[')
                {
                    if (!TryParseAttributeBlock(out var parsedAttrs))
                        return false;
                    attributes ??= [with(capacity: parsedAttrs.Count)];
                    attributes.AddRange(parsedAttrs);
                    hasModifier = true;
                }
                else if (c == '{')
                {
                    if (!TryParseCurlyText(out var parsedText))
                        return false;
                    textContent = textContent is null ? parsedText : textContent + parsedText;
                    hasModifier = true;
                }
                else if (c == '/')
                {
                    _pos++;
                    selfClosing = true;
                    break;
                }
                else
                {
                    break;
                }
            }

            if (!hasTag && !hasModifier)
                return false;

            if (!TryParseOptionalMultiplier(out int repeatCount, out bool hasImplicitRepeat))
                return false;

            // Support VS Code Emmet shorthand where `{text}` or `[attr]` follows `*N` (e.g. `ul>li.item-$*3{Feature $}`).
            while (_pos < _input.Length && _input[_pos] is '{' or '[')
            {
                if (_input[_pos] == '{')
                {
                    if (!TryParseCurlyText(out var trailingText))
                        return false;
                    textContent = textContent is null ? trailingText : textContent + trailingText;
                    hasModifier = true;
                }
                else
                {
                    if (!TryParseAttributeBlock(out var trailingAttrs))
                        return false;
                    attributes ??= [with(capacity: trailingAttrs.Count)];
                    attributes.AddRange(trailingAttrs);
                    hasModifier = true;
                }
            }

            // Special-case `lorem` / `loremN` generator.
            if (hasTag && TryParseLoremWordCount(tagName.AsSpan(), out int loremWords))
            {
                if (!hasModifier && !selfClosing)
                {
                    node = new MutableNodeBuilder
                    {
                        Text = string.Empty,
                        LoremWordCount = loremWords,
                        RepeatCount = repeatCount,
                        HasImplicitRepeat = hasImplicitRepeat,
                    };
                    return true;
                }

                // `lorem5.intro` wraps lorem text inside an implicit element with the modifier(s).
                var loremChild = new MutableNodeBuilder
                {
                    Text = string.Empty,
                    LoremWordCount = loremWords,
                };
                var wrapper = new MutableElementBuilder
                {
                    TagName = string.Empty,
                    IsImplicitTag = true,
                    Id = id,
                    Classes = classes,
                    Attributes = attributes,
                    SelfClosing = selfClosing,
                    RepeatCount = repeatCount,
                    HasImplicitRepeat = hasImplicitRepeat,
                };
                wrapper.Children.Add(loremChild);
                node = new MutableNodeBuilder { Element = wrapper };
                return true;
            }

            var element = new MutableElementBuilder
            {
                TagName = tagName,
                IsImplicitTag = !hasTag,
                Id = id,
                Classes = classes,
                Attributes = attributes,
                TextContent = textContent,
                SelfClosing = selfClosing,
                RepeatCount = repeatCount,
                HasImplicitRepeat = hasImplicitRepeat,
            };

            node = new MutableNodeBuilder { Element = element };
            return true;
        }

        private bool TryParseIdentifierWithNumbering(bool allowTailwindColonSlash, out string value)
        {
            value = string.Empty;
            int start = _pos;

            while (_pos < _input.Length)
            {
                char c = _input[_pos];
                if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                {
                    _pos++;
                    continue;
                }

                if (allowTailwindColonSlash && c is ':' or '/')
                {
                    // Do not swallow trailing `/` self-closing marker if it is the last char or followed by an operator.
                    if (c == '/' && (_pos + 1 >= _input.Length || _input[_pos + 1] is '*' or '>' or '+' or '^' or ')'))
                        break;
                    _pos++;
                    continue;
                }

                if (c == '$')
                {
                    _pos++;
                    // Allow `$#` wrap placeholder inside class/id
                    if (_pos < _input.Length && _input[_pos] == '#')
                    {
                        _pos++;
                        continue;
                    }
                    // Consume any consecutive `$`
                    while (_pos < _input.Length && _input[_pos] == '$')
                        _pos++;
                    // Optional `@[-][digits]` numbering modifier
                    if (_pos < _input.Length && _input[_pos] == '@')
                    {
                        _pos++;
                        if (_pos < _input.Length && _input[_pos] == '-')
                            _pos++;
                        while (_pos < _input.Length && char.IsAsciiDigit(_input[_pos]))
                            _pos++;
                    }
                    continue;
                }

                break;
            }

            if (_pos == start)
                return false;

            value = _input[start.._pos].ToString();
            return true;
        }

        private bool TryParseAttributeBlock(out List<EmmetAttribute> attrs)
        {
            attrs = [];
            if (_pos >= _input.Length || _input[_pos] != '[')
                return false;
            _pos++; // consume '['

            while (_pos < _input.Length)
            {
                while (_pos < _input.Length && char.IsWhiteSpace(_input[_pos]))
                    _pos++;

                if (_pos >= _input.Length)
                    return false;

                if (_input[_pos] == ']')
                {
                    _pos++;
                    return attrs.Count > 0;
                }

                int nameStart = _pos;
                while (_pos < _input.Length &&
                       !char.IsWhiteSpace(_input[_pos]) &&
                       _input[_pos] is not '=' and not ']' and not '"' and not '\'')
                {
                    _pos++;
                }

                if (_pos == nameStart)
                    return false;

                var attrName = _input[nameStart.._pos].ToString();

                while (_pos < _input.Length && char.IsWhiteSpace(_input[_pos]))
                    _pos++;

                if (_pos < _input.Length && _input[_pos] == '=')
                {
                    _pos++; // consume '='
                    while (_pos < _input.Length && char.IsWhiteSpace(_input[_pos]))
                        _pos++;

                    if (_pos >= _input.Length)
                        return false;

                    string attrVal;
                    if (_input[_pos] is '"' or '\'')
                    {
                        char quote = _input[_pos++];
                        var sb = new StringBuilder();
                        bool closed = false;
                        while (_pos < _input.Length)
                        {
                            char ch = _input[_pos++];
                            if (ch == '\\' && _pos < _input.Length && (_input[_pos] == quote || _input[_pos] == '\\'))
                            {
                                sb.Append(_input[_pos++]);
                                continue;
                            }
                            if (ch == quote)
                            {
                                closed = true;
                                break;
                            }
                            sb.Append(ch);
                        }
                        if (!closed)
                            return false;
                        attrVal = sb.ToString();
                    }
                    else
                    {
                        int valStart = _pos;
                        while (_pos < _input.Length && !char.IsWhiteSpace(_input[_pos]) && _input[_pos] != ']')
                            _pos++;
                        attrVal = _input[valStart.._pos].ToString();
                    }

                    attrs.Add(new EmmetAttribute(attrName, attrVal, IsBoolean: false));
                }
                else
                {
                    attrs.Add(new EmmetAttribute(attrName, null, IsBoolean: true));
                }
            }

            return false;
        }

        private bool TryParseCurlyText(out string text)
        {
            text = string.Empty;
            if (_pos >= _input.Length || _input[_pos] != '{')
                return false;

            _pos++; // consume '{'
            int depth = 1;
            var sb = new StringBuilder();

            while (_pos < _input.Length)
            {
                char ch = _input[_pos++];
                if (ch == '\\' && _pos < _input.Length && _input[_pos] is '{' or '}' or '\\')
                {
                    sb.Append(_input[_pos++]);
                    continue;
                }

                if (ch == '{')
                {
                    depth++;
                    sb.Append(ch);
                }
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        text = sb.ToString();
                        return true;
                    }
                    sb.Append(ch);
                }
                else
                {
                    sb.Append(ch);
                }
            }

            return false;
        }

        private bool TryParseOptionalMultiplier(out int repeatCount, out bool hasImplicitRepeat)
        {
            repeatCount = 1;
            hasImplicitRepeat = false;

            if (_pos >= _input.Length || _input[_pos] != '*')
                return true;

            _pos++; // consume '*'

            int numStart = _pos;
            while (_pos < _input.Length && char.IsAsciiDigit(_input[_pos]))
                _pos++;

            if (_pos == numStart)
            {
                if (!_allowImplicitRepeat)
                    return false;

                hasImplicitRepeat = true;
                repeatCount = 1;
                return true;
            }

            if (!long.TryParse(_input[numStart.._pos], NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ||
                parsed <= 0)
            {
                return false;
            }

            repeatCount = parsed > MaxRepeatCount ? MaxRepeatCount : (int)parsed;
            return true;
        }

        private static bool IsTagNameChar(char c) =>
            char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':';
    }

    private static bool TryParseMarkupAst(string abbreviation, bool allowImplicitRepeat, out List<EmmetNode> roots)
    {
        roots = [];
        var parser = new MarkupParser(abbreviation.AsSpan(), allowImplicitRepeat);
        if (!parser.TryParseSequence(stopAtCloseParen: false, out var mutableRoots) || !parser.IsAtEnd)
            return false;

        roots = [with(capacity: mutableRoots.Count)];
        for (int i = 0; i < mutableRoots.Count; i++)
            roots.Add(mutableRoots[i].Freeze());
        return roots.Count > 0;
    }

    private static bool TryParseLoremWordCount(ReadOnlySpan<char> tagName, out int wordCount)
    {
        wordCount = 0;
        ReadOnlySpan<char> rest;
        if (tagName.StartsWith("lorem", StringComparison.OrdinalIgnoreCase))
            rest = tagName[5..];
        else if (tagName.StartsWith("lipsum", StringComparison.OrdinalIgnoreCase))
            rest = tagName[6..];
        else
            return false;

        if (rest.Length == 0)
        {
            wordCount = DefaultLoremWordCount;
            return true;
        }

        if (!int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
            return false;

        wordCount = Math.Min(parsed, MaxLoremWordCount);
        return true;
    }

    // -------------------------------------------------------------------------
    // Wrap AST Helpers (Exhaustive C# 15 Closed-Hierarchy Traversals)
    // -------------------------------------------------------------------------

    private readonly struct WrapRenderContext
    {
        public static readonly WrapRenderContext None = default;

        public bool IsLineByLine { get; init; }
        public IReadOnlyList<string>? Lines { get; init; }
        public bool HasSinglePlaceholder { get; init; }
        public string? SingleContent { get; init; }
        public EmmetElementNode? SingleTargetElement { get; init; }

        public static WrapRenderContext ForLineByLine(IReadOnlyList<string> lines) =>
            new() { IsLineByLine = true, Lines = lines };

        public static WrapRenderContext ForSinglePlaceholder(string content) =>
            new() { HasSinglePlaceholder = true, SingleContent = content };

        public static WrapRenderContext ForSingleElement(EmmetElementNode target, string content) =>
            new() { SingleTargetElement = target, SingleContent = content };
    }

    private static bool ContainsImplicitRepeat(IReadOnlyList<EmmetNode> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            if (NodeContainsImplicitRepeat(nodes[i]))
                return true;
        }
        return false;
    }

    private static bool NodeContainsImplicitRepeat(EmmetNode node) =>
        node.HasImplicitRepeat || node switch
        {
            EmmetElementNode el => ContainsImplicitRepeat(el.Children),
            EmmetTextNode => false,
            EmmetGroupNode grp => ContainsImplicitRepeat(grp.Children),
        };

    private static List<EmmetNode> ApplyImplicitRepeatCount(IReadOnlyList<EmmetNode> nodes, int count)
    {
        List<EmmetNode> result = [with(capacity: nodes.Count)];
        for (int i = 0; i < nodes.Count; i++)
            result.Add(RewriteImplicitRepeatNode(nodes[i], count));
        return result;
    }

    private static EmmetNode RewriteImplicitRepeatNode(EmmetNode node, int count) => node switch
    {
        EmmetElementNode el => el with
        {
            RepeatCount = el.HasImplicitRepeat ? count : el.RepeatCount,
            Children = el.Children.Count > 0 ? ApplyImplicitRepeatCount(el.Children, count) : el.Children,
        },
        EmmetTextNode txt => txt with
        {
            RepeatCount = txt.HasImplicitRepeat ? count : txt.RepeatCount,
        },
        EmmetGroupNode grp => grp with
        {
            RepeatCount = grp.HasImplicitRepeat ? count : grp.RepeatCount,
            Children = grp.Children.Count > 0 ? ApplyImplicitRepeatCount(grp.Children, count) : grp.Children,
        },
    };

    private static bool ContainsWrapPlaceholder(IReadOnlyList<EmmetNode> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            if (NodeContainsWrapPlaceholder(nodes[i]))
                return true;
        }
        return false;
    }

    private static bool NodeContainsWrapPlaceholder(EmmetNode node) => node switch
    {
        EmmetElementNode el =>
            (el.Id is not null && el.Id.Contains("$#", StringComparison.Ordinal)) ||
            (el.TextContent is not null && el.TextContent.Contains("$#", StringComparison.Ordinal)) ||
            ListContainsWrapPlaceholder(el.Classes) ||
            AttrsContainWrapPlaceholder(el.Attributes) ||
            ContainsWrapPlaceholder(el.Children),
        EmmetTextNode txt => txt.Text.Contains("$#", StringComparison.Ordinal),
        EmmetGroupNode grp => ContainsWrapPlaceholder(grp.Children),
    };

    private static bool ListContainsWrapPlaceholder(IReadOnlyList<string> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Contains("$#", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool AttrsContainWrapPlaceholder(IReadOnlyList<EmmetAttribute> attrs)
    {
        for (int i = 0; i < attrs.Count; i++)
        {
            if (attrs[i].Value is { } v && v.Contains("$#", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static EmmetElementNode? FindDeepestWrappableElement(IReadOnlyList<EmmetNode> nodes)
    {
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            var found = FindDeepestWrappableInNode(nodes[i]);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static EmmetElementNode? FindDeepestWrappableInNode(EmmetNode node) => node switch
    {
        EmmetElementNode el => FindDeepestInElement(el),
        EmmetTextNode => null,
        EmmetGroupNode grp => FindDeepestWrappableElement(grp.Children),
    };

    private static EmmetElementNode? FindDeepestInElement(EmmetElementNode el)
    {
        if (el.Children.Count > 0)
        {
            var inner = FindDeepestWrappableElement(el.Children);
            if (inner is not null)
                return inner;
        }

        if (el.SelfClosing)
            return null;

        var resolvedTag = el.IsImplicitTag ? "div" : ResolveAliasTagName(el.TagName);
        if (s_voidElements.Contains(resolvedTag))
            return null;

        return el;
    }

    private static string ResolveAliasTagName(string rawTag) =>
        s_tagAliases.TryGetValue(rawTag, out var spec) ? spec.TagName : rawTag;

    // -------------------------------------------------------------------------
    // Markup Renderer (Single-Pass Dual Snippet + Plain Preview Builder)
    // -------------------------------------------------------------------------

    private sealed class MarkupRenderer(EmmetExpandOptions options, WrapRenderContext wrapMode)
    {
        private readonly EmmetExpandOptions _options = options;
        private readonly WrapRenderContext _wrapMode = wrapMode;
        private readonly StringBuilder _snippet = new(128);
        private readonly StringBuilder _plain = new(128);
        private int _nextTabstop = 1;
        private int _renderedNodes;
        private bool _hasOutput;

        public string GetSnippetText() => _snippet.ToString();
        public string GetPlainPreviewText() => _plain.ToString();

        public bool RenderRoots(IReadOnlyList<EmmetNode> roots)
        {
            bool ok = RenderNodeList(
                roots,
                parentTagName: null,
                depth: 0,
                itemIndex1Based: 1,
                itemTotalCount: 1,
                activeLineWrapText: null,
                activeLineWrapTarget: null,
                multilineSiblings: true);
            return ok && _hasOutput;
        }

        private bool RenderNodeList(
            IReadOnlyList<EmmetNode> nodes,
            string? parentTagName,
            int depth,
            int itemIndex1Based,
            int itemTotalCount,
            string? activeLineWrapText,
            EmmetElementNode? activeLineWrapTarget,
            bool multilineSiblings)
        {
            bool emittedAny = false;
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                int repeatCount = Math.Clamp(node.RepeatCount, 1, MaxRepeatCount);
                bool ownsIteration = repeatCount > 1 || node.HasImplicitRepeat;

                for (int iter = 0; iter < repeatCount; iter++)
                {
                    if (++_renderedNodes > MaxTotalRenderedNodes)
                        return false;

                    int effectiveIndex = ownsIteration ? iter + 1 : itemIndex1Based;
                    int effectiveTotal = ownsIteration ? repeatCount : itemTotalCount;

                    string? lineWrapText = activeLineWrapText;
                    EmmetElementNode? lineWrapTarget = activeLineWrapTarget;
                    if (_wrapMode.IsLineByLine && node.HasImplicitRepeat && _wrapMode.Lines is { } lines && iter < lines.Count)
                    {
                        lineWrapText = lines[iter];
                        lineWrapTarget = NodeContainsWrapPlaceholder(node)
                            ? null
                            : FindDeepestWrappableInNode(node);
                    }

                    if (emittedAny && multilineSiblings)
                        AppendNewLine(depth);

                    bool rendered = RenderSingleNodeInstance(
                        node,
                        parentTagName,
                        depth,
                        effectiveIndex,
                        effectiveTotal,
                        lineWrapText,
                        lineWrapTarget,
                        multilineSiblings);
                    if (!rendered)
                        return false;

                    emittedAny = true;
                }
            }

            return true;
        }

        private bool RenderSingleNodeInstance(
            EmmetNode node,
            string? parentTagName,
            int depth,
            int itemIndex1Based,
            int itemTotalCount,
            string? activeLineWrapText,
            EmmetElementNode? activeLineWrapTarget,
            bool multilineSiblings) => node switch
            {
                EmmetElementNode el => RenderElement(
                    el,
                    parentTagName,
                    depth,
                    itemIndex1Based,
                    itemTotalCount,
                    activeLineWrapText,
                    activeLineWrapTarget),
                EmmetTextNode txt => RenderText(
                    txt,
                    itemIndex1Based,
                    itemTotalCount,
                    activeLineWrapText),
                EmmetGroupNode grp => RenderNodeList(
                    grp.Children,
                    parentTagName,
                    depth,
                    itemIndex1Based,
                    itemTotalCount,
                    activeLineWrapText,
                    activeLineWrapTarget,
                    multilineSiblings),
            };

        private bool RenderElement(
            EmmetElementNode el,
            string? parentTagName,
            int depth,
            int itemIndex1Based,
            int itemTotalCount,
            string? activeLineWrapText,
            EmmetElementNode? activeLineWrapTarget)
        {
            string? wrapReplacement = ResolveWrapPlaceholderText(activeLineWrapText);
            string tagName;
            IReadOnlyList<DefaultAttrSpec> aliasDefaults = [];
            bool forceVoid = false;
            bool omitInnerTabstop = false;

            if (el.IsImplicitTag)
            {
                tagName = ResolveImplicitTagName(parentTagName);
            }
            else if (s_tagAliases.TryGetValue(el.TagName, out var aliasSpec))
            {
                tagName = aliasSpec.TagName;
                aliasDefaults = aliasSpec.DefaultAttributes;
                forceVoid = aliasSpec.ForceVoid;
                omitInnerTabstop = aliasSpec.OmitInnerTabstop;
            }
            else
            {
                tagName = el.TagName;
            }

            bool isVoid = el.SelfClosing || forceVoid || s_voidElements.Contains(tagName);
            bool useSelfClosingSlash = el.SelfClosing || (isVoid && _options.Syntax is EmmetSyntaxKind.Jsx or EmmetSyntaxKind.Xml);

            AppendLiteral("<");
            AppendLiteral(tagName);

            // Track user-supplied attribute names so defaults are overridden cleanly without duplication.
            HashSet<string>? userAttrNames = null;
            if (el.Attributes.Count > 0)
            {
                userAttrNames = [with(StringComparer.OrdinalIgnoreCase)];
                for (int i = 0; i < el.Attributes.Count; i++)
                    userAttrNames.Add(MapAttributeName(el.Attributes[i].Name));
            }

            // 1. `id`
            if (!string.IsNullOrEmpty(el.Id))
            {
                var expandedId = SubstituteTextTokens(el.Id, itemIndex1Based, itemTotalCount, wrapReplacement);
                AppendLiteral(" id=\"");
                AppendLiteral(expandedId);
                AppendLiteral("\"");
            }

            // 2. `class` (or `className` in JSX)
            if (el.Classes.Count > 0)
            {
                var classAttrName = _options.Syntax == EmmetSyntaxKind.Jsx ? "className" : "class";
                AppendLiteral(" ");
                AppendLiteral(classAttrName);
                AppendLiteral("=\"");
                for (int i = 0; i < el.Classes.Count; i++)
                {
                    if (i > 0)
                        AppendLiteral(" ");
                    AppendLiteral(SubstituteTextTokens(el.Classes[i], itemIndex1Based, itemTotalCount, wrapReplacement));
                }
                AppendLiteral("\"");
            }

            // 3. Tag alias default attributes (skipped if explicitly overridden by user `[...]`).
            for (int i = 0; i < aliasDefaults.Count; i++)
            {
                var def = aliasDefaults[i];
                var mappedName = MapAttributeName(def.Name);
                if (userAttrNames is not null && userAttrNames.Contains(mappedName))
                    continue;

                AppendLiteral(" ");
                AppendLiteral(mappedName);
                AppendLiteral("=\"");
                if (!string.IsNullOrEmpty(def.Prefix))
                    AppendLiteral(def.Prefix);

                if (def.EmitTabstop)
                    AppendTabstop(_nextTabstop++, def.PlaceholderDefault);
                else if (!string.IsNullOrEmpty(def.PlaceholderDefault))
                    AppendLiteral(def.PlaceholderDefault);

                AppendLiteral("\"");
            }

            // 4. Explicit user `[...]` attributes.
            for (int i = 0; i < el.Attributes.Count; i++)
            {
                var attr = el.Attributes[i];
                var mappedName = MapAttributeName(attr.Name);
                AppendLiteral(" ");
                AppendLiteral(mappedName);
                if (!attr.IsBoolean)
                {
                    AppendLiteral("=\"");
                    if (string.IsNullOrEmpty(attr.Value))
                    {
                        AppendTabstop(_nextTabstop++);
                    }
                    else
                    {
                        AppendLiteral(SubstituteTextTokens(attr.Value, itemIndex1Based, itemTotalCount, wrapReplacement));
                    }
                    AppendLiteral("\"");
                }
            }

            if (isVoid)
            {
                AppendLiteral(useSelfClosingSlash ? " />" : ">");
                return true;
            }

            AppendLiteral(">");

            // Check if this element is the single-wrap or line-wrap content target!
            string? injectedWrapContent = null;
            if (ReferenceEquals(el, activeLineWrapTarget) && activeLineWrapText is not null)
                injectedWrapContent = activeLineWrapText;
            else if (ReferenceEquals(el, _wrapMode.SingleTargetElement) && _wrapMode.SingleContent is not null)
                injectedWrapContent = _wrapMode.SingleContent;

            bool hasText = el.TextContent is not null;
            bool hasChildren = el.Children.Count > 0;

            if (injectedWrapContent is not null)
            {
                if (hasText)
                    AppendLiteral(SubstituteTextTokens(el.TextContent!, itemIndex1Based, itemTotalCount, wrapReplacement));

                RenderWrappedContentInsideElement(injectedWrapContent, depth);
                AppendLiteral("</");
                AppendLiteral(tagName);
                AppendLiteral(">");
                return true;
            }

            if (!hasText && !hasChildren)
            {
                if (!omitInnerTabstop)
                    AppendTabstop(_nextTabstop++);
                AppendLiteral("</");
                AppendLiteral(tagName);
                AppendLiteral(">");
                return true;
            }

            if (hasText && !hasChildren)
            {
                AppendLiteral(SubstituteTextTokens(el.TextContent!, itemIndex1Based, itemTotalCount, wrapReplacement));
                AppendLiteral("</");
                AppendLiteral(tagName);
                AppendLiteral(">");
                return true;
            }

            // Element has child nodes (possibly preceded by inline text).
            bool multilineChildren = ShouldFormatChildrenMultiline(tagName, el.Children);
            if (hasText)
            {
                if (multilineChildren)
                    AppendNewLine(depth + 1);
                AppendLiteral(SubstituteTextTokens(el.TextContent!, itemIndex1Based, itemTotalCount, wrapReplacement));
            }

            if (multilineChildren)
                AppendNewLine(depth + 1);

            bool ok = RenderNodeList(
                el.Children,
                parentTagName: tagName,
                depth: multilineChildren ? depth + 1 : depth,
                itemIndex1Based: itemIndex1Based,
                itemTotalCount: itemTotalCount,
                activeLineWrapText: activeLineWrapText,
                activeLineWrapTarget: activeLineWrapTarget,
                multilineSiblings: multilineChildren);
            if (!ok)
                return false;

            if (multilineChildren)
                AppendNewLine(depth);

            AppendLiteral("</");
            AppendLiteral(tagName);
            AppendLiteral(">");
            return true;
        }

        private bool RenderText(
            EmmetTextNode txt,
            int itemIndex1Based,
            int itemTotalCount,
            string? activeLineWrapText)
        {
            if (txt.LoremWordCount > 0)
            {
                var lorem = GenerateDeterministicLorem(txt.LoremWordCount, itemIndex1Based);
                AppendLiteral(lorem);
                return true;
            }

            var wrapReplacement = ResolveWrapPlaceholderText(activeLineWrapText);
            var expanded = SubstituteTextTokens(txt.Text, itemIndex1Based, itemTotalCount, wrapReplacement);
            AppendLiteral(expanded);
            return true;
        }

        private void RenderWrappedContentInsideElement(string content, int parentDepth)
        {
            if (content.AsSpan().IndexOfAny(s_lineBreakChars) < 0)
            {
                AppendLiteral(content);
                return;
            }

            var lines = SplitRawLines(content);
            var dedented = DedentCommonLeadingWhitespace(lines);

            for (int i = 0; i < dedented.Count; i++)
            {
                AppendNewLine(parentDepth + 1);
                AppendLiteral(dedented[i]);
            }

            AppendNewLine(parentDepth);
        }

        private string? ResolveWrapPlaceholderText(string? activeLineWrapText)
        {
            if (activeLineWrapText is not null)
                return activeLineWrapText;
            if (_wrapMode.HasSinglePlaceholder)
                return _wrapMode.SingleContent;
            return null;
        }

        private string MapAttributeName(string name)
        {
            if (_options.Syntax == EmmetSyntaxKind.Jsx)
            {
                if (string.Equals(name, "class", StringComparison.OrdinalIgnoreCase))
                    return "className";
                if (string.Equals(name, "for", StringComparison.OrdinalIgnoreCase))
                    return "htmlFor";
            }

            return name;
        }

        private bool ShouldFormatChildrenMultiline(string parentTagName, IReadOnlyList<EmmetNode> children)
        {
            int expandedCount = 0;
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                expandedCount += Math.Clamp(child.RepeatCount, 1, MaxRepeatCount);
                if (expandedCount > 1)
                    return true;

                if (NodeRequiresMultiline(child, parentTagName))
                    return true;
            }

            // Single child: keep inline if it's a text/lorem node, or if both parent and child are inline elements.
            if (children.Count == 1 && children[0] is EmmetTextNode)
                return false;

            if (children.Count == 1 && children[0] is EmmetElementNode singleEl)
            {
                var childTag = singleEl.IsImplicitTag
                    ? ResolveImplicitTagName(parentTagName)
                    : ResolveAliasTagName(singleEl.TagName);
                if (s_inlineFormattingElements.Contains(parentTagName) && s_inlineFormattingElements.Contains(childTag))
                    return false;
            }

            return true;
        }

        private static bool NodeRequiresMultiline(EmmetNode node, string? parentTagName) => node switch
        {
            EmmetTextNode => false,
            EmmetGroupNode grp => grp.Children.Count > 1 || grp.RepeatCount > 1 ||
                                  (grp.Children.Count == 1 && NodeRequiresMultiline(grp.Children[0], parentTagName)),
            EmmetElementNode el => el.Children.Count > 0 && !(el.Children.Count == 1 && el.Children[0] is EmmetTextNode),
        };

        private void AppendLiteral(string text)
        {
            if (text.Length == 0)
                return;

            _hasOutput = true;
            _plain.Append(text);

            if (!_options.EmitSnippetTabstops || text.AsSpan().IndexOfAny(s_snippetEscapeChars) < 0)
            {
                _snippet.Append(text);
                return;
            }

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch is '\\' or '$' or '}')
                    _snippet.Append('\\');
                _snippet.Append(ch);
            }
        }

        private void AppendTabstop(int index, string? defaultValue = null)
        {
            _hasOutput = true;
            if (!string.IsNullOrEmpty(defaultValue))
                _plain.Append(defaultValue);

            if (!_options.EmitSnippetTabstops)
            {
                if (!string.IsNullOrEmpty(defaultValue))
                    _snippet.Append(defaultValue);
                return;
            }

            if (string.IsNullOrEmpty(defaultValue))
            {
                _snippet.Append('$').Append(index);
            }
            else
            {
                _snippet.Append("${").Append(index).Append(':');
                for (int i = 0; i < defaultValue.Length; i++)
                {
                    char ch = defaultValue[i];
                    if (ch is '\\' or '$' or '}')
                        _snippet.Append('\\');
                    _snippet.Append(ch);
                }
                _snippet.Append('}');
            }
        }

        private void AppendNewLine(int depth)
        {
            _hasOutput = true;
            _snippet.Append(_options.Eol).Append(_options.LineIndent);
            _plain.Append(_options.Eol).Append(_options.LineIndent);
            for (int i = 0; i < depth; i++)
            {
                _snippet.Append(_options.IndentUnit);
                _plain.Append(_options.IndentUnit);
            }
        }
    }

    private static string ResolveImplicitTagName(string? parentTagName)
    {
        if (!string.IsNullOrEmpty(parentTagName) &&
            s_implicitTagByParent.TryGetValue(parentTagName, out var mapped))
        {
            return mapped;
        }
        return "div";
    }

    private static string SubstituteTextTokens(
        string template,
        int itemIndex1Based,
        int itemTotalCount,
        string? wrapReplacement)
    {
        if (template.Length == 0 || !template.Contains('$'))
            return template;

        var sb = new StringBuilder(template.Length + 8);
        ReadOnlySpan<char> span = template.AsSpan();

        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '\\' && i + 1 < span.Length && span[i + 1] == '$')
            {
                sb.Append('$');
                i++;
                continue;
            }

            if (c != '$')
            {
                sb.Append(c);
                continue;
            }

            // Wrap placeholder `$#`
            if (i + 1 < span.Length && span[i + 1] == '#')
            {
                if (wrapReplacement is not null)
                    sb.Append(wrapReplacement);
                i++;
                continue;
            }

            // Count consecutive `$` for zero-padding width
            int padWidth = 1;
            while (i + 1 < span.Length && span[i + 1] == '$')
            {
                padWidth++;
                i++;
            }

            bool descending = false;
            int startBase = 1;
            if (i + 1 < span.Length && span[i + 1] == '@')
            {
                int look = i + 2;
                if (look < span.Length && span[look] == '-')
                {
                    descending = true;
                    look++;
                }

                int digitsStart = look;
                while (look < span.Length && char.IsAsciiDigit(span[look]))
                    look++;

                if (look > digitsStart &&
                    int.TryParse(span[digitsStart..look], NumberStyles.None, CultureInfo.InvariantCulture, out int customStart))
                {
                    startBase = customStart;
                }

                // Consume `@[-][digits]`
                i = look - 1;
            }

            int number = descending
                ? startBase + (itemTotalCount - itemIndex1Based)
                : startBase + (itemIndex1Based - 1);

            AppendZeroPaddedInt(sb, number, padWidth);
        }

        return sb.ToString();
    }

    private static void AppendZeroPaddedInt(StringBuilder sb, int value, int padWidth)
    {
        Span<char> buffer = stackalloc char[16];
        if (!value.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
        {
            sb.Append(value.ToString(CultureInfo.InvariantCulture));
            return;
        }

        int zeros = padWidth - written;
        for (int i = 0; i < zeros; i++)
            sb.Append('0');
        sb.Append(buffer[..written]);
    }

    private static string GenerateDeterministicLorem(int wordCount, int iterationIndex1Based)
    {
        int count = Math.Clamp(wordCount, 1, MaxLoremWordCount);
        int startOffset = iterationIndex1Based <= 1
            ? 0
            : ((iterationIndex1Based - 1) * count) % s_loremWords.Length;

        var sb = new StringBuilder(count * 7);
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
                sb.Append(' ');

            var word = s_loremWords[(startOffset + i) % s_loremWords.Length];
            if (i == 0)
            {
                sb.Append(char.ToUpperInvariant(word[0]));
                if (word.Length > 1)
                    sb.Append(word.AsSpan(1));
            }
            else
            {
                sb.Append(word);
            }

            // Natural comma placement on longer passages (never on the final word).
            if (count >= 8 && i == 4 && i < count - 2)
                sb.Append(',');
        }

        sb.Append('.');
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // CSS Expander
    // -------------------------------------------------------------------------

    private static EmmetExpandResult ExpandCss(string abbreviation, EmmetExpandOptions options)
    {
        if (string.IsNullOrWhiteSpace(abbreviation))
            return Failed(EmmetSyntaxKind.Css);

        // Support `+`-joined compound CSS declarations (e.g. `df+aic+jcc`).
        if (abbreviation.Contains('+'))
        {
            var parts = abbreviation.Split('+');
            var sb = new StringBuilder(parts.Length * 24);
            for (int i = 0; i < parts.Length; i++)
            {
                if (!TryExpandSingleCssDeclaration(parts[i].AsSpan().Trim(), out var decl))
                    return Failed(EmmetSyntaxKind.Css);
                if (i > 0)
                    sb.Append(options.Eol).Append(options.LineIndent);
                sb.Append(decl);
            }

            var joined = sb.ToString();
            return new EmmetExpandResult(true, joined, joined, EmmetSyntaxKind.Css);
        }

        if (!TryExpandSingleCssDeclaration(abbreviation.AsSpan().Trim(), out var declaration))
            return Failed(EmmetSyntaxKind.Css);

        return new EmmetExpandResult(true, declaration, declaration, EmmetSyntaxKind.Css);
    }

    private static bool TryExpandSingleCssDeclaration(ReadOnlySpan<char> raw, out string declaration)
    {
        declaration = string.Empty;
        if (raw.IsEmpty)
            return false;

        bool important = false;
        if (raw[^1] == '!')
        {
            important = true;
            raw = raw[..^1];
            if (raw.IsEmpty)
                return false;
        }

        string? property = null;
        string? value = null;

        // 1. Exact lookup in FrozenDictionary (100+ common CSS abbreviations)
        var lookup = s_cssStaticDeclarations.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(raw, out var staticDecl))
        {
            property = staticDecl.Property;
            value = staticDecl.Value;
        }
        // 2. Color abbreviations: `c#fff`, `bgc#1f1f1f`, `bg#000`, `bdc#333`, `fill#fff`, `stk#000`
        else if (TryParseCssColorDeclaration(raw, out var colorProp, out var colorVal))
        {
            property = colorProp;
            value = colorVal;
        }
        // 3. Border numeric shorthand: `bd1`, `bd2`, `bd1#ccc`
        else if (TryParseCssBorderShorthand(raw, out var borderVal))
        {
            property = "border";
            value = borderVal;
        }
        // 4. Dynamic numeric / multi-value / unit abbreviations: `m10-20`, `w100p`, `h100vh`, `fz14`, `op.5`, `lh1.5`, `g12`, `z10`
        else if (TryParseCssNumericDeclaration(raw, out var numProp, out var numVal))
        {
            property = numProp;
            value = numVal;
        }

        if (property is null || value is null)
            return false;

        declaration = important
            ? $"{property}: {value} !important;"
            : $"{property}: {value};";
        return true;
    }

    private static bool TryParseCssColorDeclaration(ReadOnlySpan<char> raw, out string property, out string value)
    {
        property = string.Empty;
        value = string.Empty;

        int hashIdx = raw.IndexOf('#');
        if (hashIdx <= 0 || hashIdx >= raw.Length - 1)
            return false;

        var prefix = raw[..hashIdx];
        var hex = raw[(hashIdx + 1)..];
        if (!TryFormatCssHexColor(hex, out var formattedColor))
            return false;

        for (int i = 0; i < s_cssColorPrefixes.Length; i++)
        {
            if (prefix.Equals(s_cssColorPrefixes[i].Prefix, StringComparison.OrdinalIgnoreCase))
            {
                property = s_cssColorPrefixes[i].Property;
                value = formattedColor;
                return true;
            }
        }

        return false;
    }

    private static bool TryFormatCssHexColor(ReadOnlySpan<char> hex, out string formatted)
    {
        formatted = string.Empty;
        if (hex.Length is not (1 or 2 or 3 or 4 or 6 or 8))
            return false;

        for (int i = 0; i < hex.Length; i++)
        {
            if (!s_hexDigitChars.Contains(hex[i]))
                return false;
        }

        formatted = hex.Length switch
        {
            1 => string.Create(4, hex[0], static (dst, ch) =>
            {
                dst[0] = '#';
                dst[1] = ch;
                dst[2] = ch;
                dst[3] = ch;
            }),
            2 => string.Create(7, (hex[0], hex[1]), static (dst, pair) =>
            {
                dst[0] = '#';
                dst[1] = pair.Item1;
                dst[2] = pair.Item2;
                dst[3] = pair.Item1;
                dst[4] = pair.Item2;
                dst[5] = pair.Item1;
                dst[6] = pair.Item2;
            }),
            _ => $"#{hex.ToString()}",
        };
        return true;
    }

    private static bool TryParseCssBorderShorthand(ReadOnlySpan<char> raw, out string value)
    {
        value = string.Empty;
        if (raw.Length < 3 || !raw.StartsWith("bd", StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = raw[2..];
        if (!char.IsAsciiDigit(rest[0]))
            return false;

        int hashIdx = rest.IndexOf('#');
        var widthPart = hashIdx >= 0 ? rest[..hashIdx] : rest;
        if (!TryParseSingleCssNumericToken(widthPart, unitless: false, preferVwForV: false, out var formattedWidth))
            return false;

        string color = "#000";
        if (hashIdx >= 0)
        {
            if (!TryFormatCssHexColor(rest[(hashIdx + 1)..], out color))
                return false;
        }

        value = $"{formattedWidth} solid {color}";
        return true;
    }

    private static bool TryParseCssNumericDeclaration(ReadOnlySpan<char> raw, out string property, out string value)
    {
        property = string.Empty;
        value = string.Empty;

        for (int i = 0; i < s_cssNumericPrefixes.Length; i++)
        {
            var spec = s_cssNumericPrefixes[i];
            if (raw.Length <= spec.Prefix.Length ||
                !raw.StartsWith(spec.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = raw[spec.Prefix.Length..];
            // Next character must start a numeric value (`0`..`9`, `.`, `-`, or `:` separator).
            if (rest[0] == ':')
            {
                rest = rest[1..];
                if (rest.IsEmpty)
                    continue;
            }

            if (!(char.IsAsciiDigit(rest[0]) || rest[0] is '.' or '-'))
                continue;

            if (spec.AllowMultiValue)
            {
                if (TryParseMultiCssNumericValue(rest, spec.Unitless, spec.PreferVwForV, out var formattedMulti))
                {
                    property = spec.Property;
                    value = formattedMulti;
                    return true;
                }
            }
            else
            {
                if (TryParseSingleCssNumericToken(rest, spec.Unitless, spec.PreferVwForV, out var formattedSingle))
                {
                    property = spec.Property;
                    value = formattedSingle;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryParseMultiCssNumericValue(
        ReadOnlySpan<char> rest,
        bool unitless,
        bool preferVwForV,
        out string formatted)
    {
        formatted = string.Empty;
        var sb = new StringBuilder(rest.Length + 12);
        int pos = 0;
        int tokenCount = 0;

        while (pos < rest.Length)
        {
            if (tokenCount >= 4)
                return false;

            int tokenStart = pos;
            if (rest[pos] == '-')
                pos++;

            if (pos < rest.Length && (rest[pos] is 'a' or 'A') && (pos + 1 == rest.Length || rest[pos + 1] == '-'))
            {
                if (tokenStart != pos) // "-a" is invalid
                    return false;
                pos++;
                if (tokenCount > 0)
                    sb.Append(' ');
                sb.Append("auto");
                tokenCount++;
            }
            else
            {
                while (pos < rest.Length && rest[pos] != '-')
                    pos++;

                var token = rest[tokenStart..pos];
                if (!TryParseSingleCssNumericToken(token, unitless, preferVwForV, out var part))
                    return false;

                if (tokenCount > 0)
                    sb.Append(' ');
                sb.Append(part);
                tokenCount++;
            }

            if (pos < rest.Length)
            {
                if (rest[pos] != '-')
                    return false;
                pos++; // consume separator '-'
                if (pos >= rest.Length)
                    return false; // trailing '-' is invalid
            }
        }

        if (tokenCount == 0)
            return false;

        formatted = sb.ToString();
        return true;
    }

    private static bool TryParseSingleCssNumericToken(
        ReadOnlySpan<char> token,
        bool unitless,
        bool preferVwForV,
        out string formatted)
    {
        formatted = string.Empty;
        if (token.IsEmpty)
            return false;

        int pos = 0;
        bool negative = false;
        if (token[pos] == '-')
        {
            negative = true;
            pos++;
            if (pos >= token.Length)
                return false;
        }

        int numStart = pos;
        bool hasDigits = false;
        bool hasDot = false;

        while (pos < token.Length)
        {
            char c = token[pos];
            if (char.IsAsciiDigit(c))
            {
                hasDigits = true;
                pos++;
            }
            else if (c == '.' && !hasDot)
            {
                hasDot = true;
                pos++;
            }
            else
            {
                break;
            }
        }

        if (!hasDigits || (hasDot && token[pos - 1] == '.'))
            return false;

        var numberSpan = token[numStart..pos];
        var unitSpan = token[pos..];

        string normalizedNumber = numberSpan[0] == '.'
            ? (negative ? $"-0{numberSpan.ToString()}" : $"0{numberSpan.ToString()}")
            : (negative ? $"-{numberSpan.ToString()}" : numberSpan.ToString());

        bool isZero = double.TryParse(normalizedNumber, NumberStyles.Float, CultureInfo.InvariantCulture, out double numericVal) &&
                      numericVal == 0d;

        if (unitSpan.IsEmpty)
        {
            if (unitless || isZero)
            {
                formatted = normalizedNumber;
                return true;
            }

            formatted = hasDot ? $"{normalizedNumber}em" : $"{normalizedNumber}px";
            return true;
        }

        if (!TryResolveCssUnit(unitSpan, preferVwForV, out var resolvedUnit))
            return false;

        formatted = $"{normalizedNumber}{resolvedUnit}";
        return true;
    }

    private static bool TryResolveCssUnit(ReadOnlySpan<char> unitSpan, bool preferVwForV, out string resolvedUnit)
    {
        resolvedUnit = string.Empty;
        if (unitSpan.Equals("p", StringComparison.OrdinalIgnoreCase) || unitSpan.Equals("%", StringComparison.Ordinal))
        {
            resolvedUnit = "%";
            return true;
        }
        if (unitSpan.Equals("e", StringComparison.OrdinalIgnoreCase) || unitSpan.Equals("em", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "em";
            return true;
        }
        if (unitSpan.Equals("r", StringComparison.OrdinalIgnoreCase) || unitSpan.Equals("rem", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "rem";
            return true;
        }
        if (unitSpan.Equals("v", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = preferVwForV ? "vw" : "vh";
            return true;
        }
        if (unitSpan.Equals("px", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "px";
            return true;
        }
        if (unitSpan.Equals("vh", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "vh";
            return true;
        }
        if (unitSpan.Equals("vw", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "vw";
            return true;
        }
        if (unitSpan.Equals("vmin", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "vmin";
            return true;
        }
        if (unitSpan.Equals("vmax", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "vmax";
            return true;
        }
        if (unitSpan.Equals("dvh", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "dvh";
            return true;
        }
        if (unitSpan.Equals("svh", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "svh";
            return true;
        }
        if (unitSpan.Equals("ch", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "ch";
            return true;
        }
        if (unitSpan.Equals("fr", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "fr";
            return true;
        }
        if (unitSpan.Equals("pt", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "pt";
            return true;
        }
        if (unitSpan.Equals("s", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "s";
            return true;
        }
        if (unitSpan.Equals("ms", StringComparison.OrdinalIgnoreCase))
        {
            resolvedUnit = "ms";
            return true;
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // Shared Utilities
    // -------------------------------------------------------------------------

    private static EmmetExpandOptions NormalizeOptions(EmmetExpandOptions options) =>
        new(
            Syntax: options.Syntax,
            IndentUnit: string.IsNullOrEmpty(options.IndentUnit) ? "  " : options.IndentUnit,
            Eol: options.Eol is "\r\n" or "\n" ? options.Eol : "\n",
            LineIndent: options.LineIndent ?? string.Empty,
            EmitSnippetTabstops: options.EmitSnippetTabstops);

    private static EmmetExpandResult Failed(EmmetSyntaxKind syntax) =>
        new(Succeeded: false, ExpandedSnippet: string.Empty, PlainPreview: string.Empty, Syntax: syntax);

    private static List<string> ExtractNonEmptyTrimmedLines(string text)
    {
        var raw = SplitRawLines(text);
        List<string> lines = [with(capacity: raw.Count)];
        for (int i = 0; i < raw.Count; i++)
        {
            var trimmed = raw[i].Trim();
            if (trimmed.Length > 0)
                lines.Add(trimmed);
        }
        return lines;
    }

    private static List<string> SplitRawLines(string text)
    {
        List<string> lines = [];
        ReadOnlySpan<char> span = text.AsSpan();
        int lineStart = 0;

        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] == '\r')
            {
                lines.Add(text[lineStart..i]);
                if (i + 1 < span.Length && span[i + 1] == '\n')
                    i++;
                lineStart = i + 1;
            }
            else if (span[i] == '\n')
            {
                lines.Add(text[lineStart..i]);
                lineStart = i + 1;
            }
        }

        lines.Add(text[lineStart..]);
        return lines;
    }

    private static List<string> DedentCommonLeadingWhitespace(List<string> lines)
    {
        int minIndent = int.MaxValue;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            int ws = 0;
            while (ws < line.Length && (line[ws] == ' ' || line[ws] == '\t'))
                ws++;

            if (ws < line.Length && ws < minIndent)
                minIndent = ws;
        }

        if (minIndent is 0 or int.MaxValue)
            return lines;

        List<string> dedented = [with(capacity: lines.Count)];
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            dedented.Add(line.Length >= minIndent ? line[minIndent..] : string.Empty);
        }
        return dedented;
    }
}
