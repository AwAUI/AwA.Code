using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Arc;
using AwA.Arc.Editor;
using AwA.Arc.Editor.Lsp;
using AwA.Code.Core.Editing;

namespace AwA.Code.Desktop.LanguageFeatures;

/// <summary>
/// A single declaration discovered in a document for CodeLens reference annotations.
/// All line and column coordinates are 1-based UTF-16 positions.
/// </summary>
public sealed record CodeLensDeclaration(
    string SymbolName,
    int LineNumber,
    int StartColumn,
    int EndColumn,
    string Kind);

/// <summary>
/// A computed reference-count CodeLens entry for a declaration in a document.
/// </summary>
public sealed record ReferenceCodeLensEntry(
    CodeLensDeclaration Declaration,
    int ReferenceCount,
    string Label);

/// <summary>
/// Fast, reflection-free, cancellation-aware declaration &amp; reference analyzer for C#, TypeScript/JavaScript,
/// and Python files. Emits localized VS Code-style reference CodeLens labels and powers
/// <c>awacode.codelens.showReferences</c> when no external LSP references provider is attached.
/// </summary>
internal sealed class WorkspaceReferenceCodeLensAnalyzer
{
    public const string ShowReferencesCommandId = "awacode.codelens.showReferences";

    private const int MaxWorkspaceFilesToScan = 160;
    private const long MaxFileSizeBytes = 256 * 1024;
    private const int MaxDeclarationsPerDocument = 120;
    private const int StackLineBufferLimit = 512;

    private static readonly string[] CSharpExtensions = [".cs"];
    private static readonly string[] TypeScriptExtensions = [".ts", ".tsx", ".js", ".jsx"];
    private static readonly string[] PythonExtensions = [".py"];

    private static readonly SearchValues<char> CStyleSpecialChars = SearchValues.Create("/\"'`@");
    private static readonly SearchValues<char> PythonSpecialChars = SearchValues.Create("#\"'");

    private static readonly EnumerationOptions WorkspaceDirectoryEnumerationOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static readonly FrozenSet<string> IgnoredDirectoryNames = new[]
    {
        ".git",
        ".vs",
        ".vscode",
        ".idea",
        ".venv",
        "venv",
        "bin",
        "obj",
        "node_modules",
        "dist",
        "build",
        "out",
        "artifacts",
        "__pycache__",
        ".next",
        "TestResults",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> IgnoredDirectoryNamesLookup =
        IgnoredDirectoryNames.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpControlKeywords = new[]
    {
        "_", "if", "else", "for", "foreach", "while", "do", "switch", "case", "catch", "finally",
        "using", "lock", "fixed", "checked", "unchecked", "return", "throw", "yield", "await",
        "new", "nameof", "typeof", "sizeof", "stackalloc", "default", "when", "where", "try", "goto", "break",
        "continue", "base", "this", "get", "set", "init", "add", "remove", "var", "class",
        "struct", "interface", "record", "enum", "namespace", "delegate", "event", "operator",
        "implicit", "explicit", "true", "false", "null", "is", "as", "in", "out", "ref",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpControlKeywordsLookup =
        CSharpControlKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> TypeScriptControlKeywords = new[]
    {
        "if", "else", "for", "while", "do", "switch", "case", "catch", "finally", "try",
        "return", "throw", "new", "typeof", "instanceof", "void", "delete", "await", "yield",
        "import", "export", "from", "super", "this", "constructor", "function", "class",
        "interface", "type", "enum", "const", "let", "var", "default", "break", "continue",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> TypeScriptControlKeywordsLookup =
        TypeScriptControlKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpTypeModifiers = new[]
    {
        "public", "internal", "protected", "private", "static", "readonly",
        "abstract", "sealed", "unsafe", "partial", "new", "ref", "file", "closed",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpTypeModifiersLookup =
        CSharpTypeModifiers.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpMemberModifiers = new[]
    {
        "public", "internal", "protected", "private", "static", "readonly", "const",
        "virtual", "override", "abstract", "sealed", "extern", "unsafe", "async",
        "partial", "new", "required", "volatile", "ref",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpMemberModifiersLookup =
        CSharpMemberModifiers.GetAlternateLookup<ReadOnlySpan<char>>();

    public static bool IsSupportedLanguage(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
            return false;

        var trimmed = languageId.AsSpan().Trim();
        return trimmed.Equals("csharp", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("typescript", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("typescriptreact", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("javascript", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("javascriptreact", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("python", StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatReferenceLabel(int count) =>
        count > 99
            ? "99+ references"
            : count == 1
                ? "1 reference"
                : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, count)} references");

    /// <summary>
    /// Extracts declarations and counts references across the current document plus bounded same-language
    /// workspace files (preferring open in-memory document snapshots over disk content).
    /// </summary>
    public static IReadOnlyList<ReferenceCodeLensEntry> AnalyzeDocument(
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, string>? openDocumentsByRealPath,
        CancellationToken ct,
        Func<int, string>? referenceLabelFormatter = null)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(documentText) || !IsSupportedLanguage(languageId))
            return [];

        var declarations = ExtractDeclarations(documentText, languageId, ct);
        if (declarations.Count == 0)
            return [];

        var counts = new Dictionary<string, int>(declarations.Count, StringComparer.Ordinal);
        HashSet<(int Line, int StartCol)> docDeclPositions = [with(capacity: declarations.Count)];
        for (int i = 0; i < declarations.Count; i++)
        {
            var decl = declarations[i];
            counts.TryAdd(decl.SymbolName, 0);
            docDeclPositions.Add((decl.LineNumber, decl.StartColumn));
        }

        bool isPython = languageId.AsSpan().Trim().Equals("python", StringComparison.OrdinalIgnoreCase);

        // Count all identifier occurrences in the current document without allocating per-token strings.
        CountOccurrencesInText(documentText, isPython, counts, docDeclPositions, ct);

        // Count occurrences in bounded peer workspace files of compatible extensions.
        var currentPath = documentUri.IsFile ? NormalizePathKey(documentUri.LocalPath) : null;
        var extensions = GetExtensionsForLanguage(languageId);
        int estimatedScanned = (openDocumentsByRealPath?.Count ?? 0) + 1;
        HashSet<string> scannedPaths = [with(capacity: estimatedScanned, comparer: StringComparer.Ordinal)];
        if (currentPath is not null)
            scannedPaths.Add(currentPath);

        if (openDocumentsByRealPath is not null)
        {
            foreach (var (pathKey, text) in openDocumentsByRealPath)
            {
                ct.ThrowIfCancellationRequested();
                if (!scannedPaths.Add(pathKey) || !HasAnyExtension(pathKey.AsSpan(), extensions))
                    continue;
                CountOccurrencesInText(text, isPython, counts, excludedPositions: null, ct);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            int filesScanned = 0;
            using var reader = new PooledSmallTextFileReader();
            foreach (var filePath in EnumerateWorkspaceFiles(workspaceRoot!, extensions, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (filesScanned >= MaxWorkspaceFilesToScan)
                    break;

                var pathKey = NormalizePathKey(filePath);
                if (!scannedPaths.Add(pathKey))
                    continue;

                if (!reader.TryRead(filePath, out var text))
                    continue;

                filesScanned++;
                CountOccurrencesInText(text, isPython, counts, excludedPositions: null, ct);
            }
        }

        var formatLabel = referenceLabelFormatter ?? FormatReferenceLabel;
        var entries = new ReferenceCodeLensEntry[declarations.Count];
        for (int i = 0; i < declarations.Count; i++)
        {
            var decl = declarations[i];
            int refCount = counts.TryGetValue(decl.SymbolName, out var c) ? Math.Max(0, c) : 0;
            entries[i] = new ReferenceCodeLensEntry(decl, refCount, formatLabel(refCount));
        }
        return entries;
    }

    /// <summary>
    /// Collects all reference locations for <paramref name="symbolName"/> across the active document
    /// and bounded same-language workspace files so clicking a CodeLens populates the References panel.
    /// </summary>
    public static IReadOnlyList<LanguageClientLocation> FindReferenceLocations(
        string symbolName,
        string documentText,
        Uri documentUri,
        string languageId,
        string? workspaceRoot,
        IReadOnlyDictionary<string, (Uri CanonicalUri, string Text)>? openDocumentsByRealPath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(symbolName))
            return [];

        bool isPython = languageId.AsSpan().Trim().Equals("python", StringComparison.OrdinalIgnoreCase);
        List<LanguageClientLocation> results = [with(capacity: 16)];
        HashSet<string> scannedPaths = [with(StringComparer.Ordinal)];

        CollectLocationsInText(documentText, documentUri, isPython, symbolName, results, ct);
        if (documentUri.IsFile)
            scannedPaths.Add(NormalizePathKey(documentUri.LocalPath));

        var extensions = GetExtensionsForLanguage(languageId);

        if (openDocumentsByRealPath is not null)
        {
            foreach (var (pathKey, (uri, text)) in openDocumentsByRealPath)
            {
                ct.ThrowIfCancellationRequested();
                if (!scannedPaths.Add(pathKey) || !HasAnyExtension(pathKey.AsSpan(), extensions))
                    continue;
                CollectLocationsInText(text, uri, isPython, symbolName, results, ct);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            int filesScanned = 0;
            using var reader = new PooledSmallTextFileReader();
            foreach (var filePath in EnumerateWorkspaceFiles(workspaceRoot!, extensions, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (filesScanned >= MaxWorkspaceFilesToScan)
                    break;

                var pathKey = NormalizePathKey(filePath);
                if (!scannedPaths.Add(pathKey))
                    continue;

                if (!reader.TryRead(filePath, out var text))
                    continue;

                filesScanned++;
                Uri fileUri;
                try
                {
                    fileUri = WorkspaceEditTransactionCoordinator.CanonicalizeUri(new Uri(Path.GetFullPath(filePath)));
                }
                catch
                {
                    continue;
                }
                CollectLocationsInText(text, fileUri, isPython, symbolName, results, ct);
            }
        }

        return results;
    }

    /// <summary>
    /// Extracts top-level and member declarations from source text for C#, TypeScript/JavaScript, or Python.
    /// </summary>
    public static IReadOnlyList<CodeLensDeclaration> ExtractDeclarations(
        string text,
        string languageId,
        CancellationToken ct = default)
    {
        var trimmed = languageId.AsSpan().Trim();
        if (trimmed.Equals("csharp", StringComparison.OrdinalIgnoreCase))
            return ExtractCSharpDeclarations(text, ct);
        if (trimmed.Equals("typescript", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("typescriptreact", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("javascript", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("javascriptreact", StringComparison.OrdinalIgnoreCase))
        {
            return ExtractTypeScriptDeclarations(text, ct);
        }
        if (trimmed.Equals("python", StringComparison.OrdinalIgnoreCase))
            return ExtractPythonDeclarations(text, ct);
        return [];
    }

    private static IReadOnlyList<CodeLensDeclaration> ExtractCSharpDeclarations(string text, CancellationToken ct)
    {
        List<CodeLensDeclaration> decls = [with(capacity: 16)];
        bool inBlockComment = false;
        bool inVerbatimString = false;
        int rawQuoteCount = 0;
        int braceDepth = 0;
        var typeScopeStack = new Stack<(int OpenBraceDepth, bool IsInterface)>();

        Span<char> stackBuf = stackalloc char[StackLineBufferLimit];
        char[]? rentedBuf = null;
        int lineNumber = 0;

        try
        {
            foreach (var rawLine in EnumerateSourceLines(text.AsSpan()))
            {
                if (decls.Count >= MaxDeclarationsPerDocument)
                    break;

                lineNumber++;
                if ((lineNumber & 63) == 1)
                    ct.ThrowIfCancellationRequested();

                var codeLine = StripCStyleLine(
                    rawLine,
                    stackBuf,
                    ref rentedBuf,
                    ref inBlockComment,
                    ref inVerbatimString,
                    ref rawQuoteCount);
                var trimmed = codeLine.Trim();

                int lineBraceDepthBefore = braceDepth;
                bool insideInterface = typeScopeStack.Count > 0 && typeScopeStack.Peek().IsInterface &&
                                       lineBraceDepthBefore == typeScopeStack.Peek().OpenBraceDepth;

                if (trimmed.Length > 0 &&
                    trimmed[0] != '#' &&
                    trimmed[0] != '[')
                {
                    if (TryMatchCSharpTypeDeclaration(codeLine, lineNumber, out var typeDecl, out bool isInterface))
                    {
                        decls.Add(typeDecl);
                        if (trimmed[^1] != ';')
                        {
                            int openDepth = lineBraceDepthBefore + 1;
                            typeScopeStack.Push((openDepth, isInterface));
                        }
                    }
                    else if (TryMatchCSharpMemberDeclaration(codeLine, trimmed, lineNumber, insideInterface, out var memberDecl))
                    {
                        decls.Add(memberDecl);
                    }
                }

                // Advance brace depth for the line and pop closed type scopes.
                for (int c = 0; c < codeLine.Length; c++)
                {
                    char ch = codeLine[c];
                    if (ch == '{')
                        braceDepth++;
                    else if (ch == '}')
                    {
                        braceDepth = Math.Max(0, braceDepth - 1);
                        while (typeScopeStack.Count > 0 && braceDepth < typeScopeStack.Peek().OpenBraceDepth)
                            typeScopeStack.Pop();
                    }
                }
            }
        }
        finally
        {
            if (rentedBuf is not null)
                ArrayPool<char>.Shared.Return(rentedBuf);
        }

        return decls;
    }

    private static bool TryMatchCSharpTypeDeclaration(
        ReadOnlySpan<char> codeLine,
        int lineNumber,
        out CodeLensDeclaration declaration,
        out bool isInterface)
    {
        declaration = null!;
        isInterface = false;

        int pos = 0;
        SkipWhitespace(codeLine, ref pos);
        if (pos >= codeLine.Length || !IsIdentStart(codeLine[pos]))
            return false;

        while (pos < codeLine.Length && IsIdentStart(codeLine[pos]))
        {
            int start = pos;
            ReadIdentifier(codeLine, ref pos);
            var tok = codeLine[start..pos];

            if (tok is "class" or "interface" or "struct" or "enum" or "record")
            {
                // Type keyword must be followed strictly by whitespace (rejects `record.Foo`, `record = ...`, `record(...)`, `record => ...`).
                if (pos >= codeLine.Length || !char.IsWhiteSpace(codeLine[pos]))
                    return false;

                SkipWhitespace(codeLine, ref pos);
                if (pos >= codeLine.Length || !IsIdentStart(codeLine[pos]))
                    return false;

                int nameStart = pos;
                ReadIdentifier(codeLine, ref pos);
                var nameSpan = codeLine[nameStart..pos];

                if (tok is "record" && nameSpan is "class" or "struct")
                {
                    if (pos >= codeLine.Length || !char.IsWhiteSpace(codeLine[pos]))
                        return false;

                    SkipWhitespace(codeLine, ref pos);
                    if (pos >= codeLine.Length || !IsIdentStart(codeLine[pos]))
                        return false;

                    nameStart = pos;
                    ReadIdentifier(codeLine, ref pos);
                    nameSpan = codeLine[nameStart..pos];
                }

                if (CSharpControlKeywordsLookup.Contains(nameSpan) || CSharpTypeModifiersLookup.Contains(nameSpan))
                    return false;

                // Validate what follows the type name: EOL, generic `<`, primary ctor `(`, base list `:`, body `{`, `;`, or `where`.
                SkipWhitespace(codeLine, ref pos);
                if (pos < codeLine.Length)
                {
                    char next = codeLine[pos];
                    if (next is not ('<' or '(' or ':' or '{' or ';'))
                    {
                        if (!codeLine[pos..].StartsWith("where", StringComparison.Ordinal) ||
                            (pos + 5 < codeLine.Length && IsIdentPart(codeLine[pos + 5])))
                        {
                            return false;
                        }
                    }
                }

                isInterface = tok is "interface";
                declaration = new CodeLensDeclaration(
                    SymbolName: nameSpan.ToString(),
                    LineNumber: lineNumber,
                    StartColumn: nameStart + 1,
                    EndColumn: nameStart + nameSpan.Length + 1,
                    Kind: InternTypeKind(tok));
                return true;
            }

            if (!CSharpTypeModifiersLookup.Contains(tok))
                return false;

            // Preceding modifiers must be separated by whitespace (rejects `partial.class`, etc.).
            if (pos >= codeLine.Length || !char.IsWhiteSpace(codeLine[pos]))
                return false;

            SkipWhitespace(codeLine, ref pos);
        }

        return false;
    }

    private static bool TryMatchCSharpMemberDeclaration(
        ReadOnlySpan<char> codeLine,
        ReadOnlySpan<char> trimmed,
        int lineNumber,
        bool insideInterface,
        out CodeLensDeclaration declaration)
    {
        declaration = null!;

        int pos = 0;
        SkipWhitespace(codeLine, ref pos);
        if (pos >= codeLine.Length)
            return false;

        // 1. Parse leading member modifiers strictly from the beginning of the declaration.
        //    Modifiers inside expressions (e.g. `_ => throw new InvalidOperationException(`, `x => new Foo(x)`,
        //    `return new Bar(`, `cond ? new Foo() : ...`) are NEVER treated as declaration modifiers.
        bool hasModifier = false;
        bool hasPublicInternalProtected = false;
        bool isConst = false;
        bool isAbstractOrPartialOrExtern = false;
        bool hasNonMethodModifier = false;
        bool hasNonConstructorModifier = false;

        while (pos < codeLine.Length && IsIdentStart(codeLine[pos]))
        {
            int start = pos;
            int end = pos;
            ReadIdentifier(codeLine, ref end);
            var tok = codeLine[start..end];

            if (!CSharpMemberModifiersLookup.Contains(tok))
                break;

            // A real C# modifier is always followed by whitespace (rejects `async.Run(`, `partial(x)`, `new()`, etc.).
            if (end >= codeLine.Length || !char.IsWhiteSpace(codeLine[end]))
                break;

            hasModifier = true;
            if (tok is "public" or "internal" or "protected")
                hasPublicInternalProtected = true;
            if (tok is "const")
                isConst = true;
            if (tok is "abstract" or "partial" or "extern")
                isAbstractOrPartialOrExtern = true;
            if (tok is "const" or "required" or "volatile")
                hasNonMethodModifier = true;
            if (tok is "new" or "virtual" or "override" or "abstract" or "sealed" or "async" or "readonly" or "ref")
                hasNonConstructorModifier = true;

            pos = end;
            SkipWhitespace(codeLine, ref pos);
        }

        if (!hasModifier && !insideInterface)
            return false;

        if (pos >= codeLine.Length)
            return false;

        // 2. Parse the first type/name expression after leading modifiers:
        //    - Constructor: `<Modifiers> <ConstructorName>(`
        //    - Method:      `<Modifiers?> <ReturnType> <MethodName>[<TArgs>](`
        //    - Const/Prop:  `<Modifiers> <Type> <MemberName> (= | => | {)`
        if (!TryParseCSharpTypeExpression(
                codeLine,
                ref pos,
                out var firstIdent,
                out int firstIdentStart,
                out bool firstIsSimpleIdent))
        {
            return false;
        }

        SkipWhitespace(codeLine, ref pos);
        if (pos >= codeLine.Length)
            return false;

        // 2a. Constructor declaration: `<Modifiers> <ConstructorName>(`
        //     Rejects `new Foo(`, `new Ns.Foo<T>(`, `async () =>`, `static (x) =>`, etc.
        if (codeLine[pos] == '(')
        {
            if (!insideInterface &&
                hasModifier &&
                !hasNonMethodModifier &&
                !hasNonConstructorModifier &&
                firstIsSimpleIdent &&
                !firstIdent.IsEmpty)
            {
                bool endsWithSemicolon = trimmed[^1] == ';';
                var afterParen = codeLine[(pos + 1)..];
                bool hasArrowOrBody = afterParen.Contains("=>", StringComparison.Ordinal) || afterParen.Contains('{');
                bool isDeclarationLine = !endsWithSemicolon || isAbstractOrPartialOrExtern || hasArrowOrBody;
                if (isDeclarationLine)
                {
                    declaration = new CodeLensDeclaration(
                        SymbolName: firstIdent.ToString(),
                        LineNumber: lineNumber,
                        StartColumn: firstIdentStart + 1,
                        EndColumn: firstIdentStart + firstIdent.Length + 1,
                        Kind: "method");
                    return true;
                }
            }

            return false;
        }

        // 2b. Member name after return/member type: `<Type> <MemberName>...`
        //     Immediately rejects `=>`, `=`, `{`, `:`, `?`, control keywords, etc.
        if (!TryParseCSharpMemberName(codeLine, ref pos, out var memberName, out int memberNameStart, out bool hadGenericTypeArgs))
            return false;

        SkipWhitespace(codeLine, ref pos);
        if (pos >= codeLine.Length)
            return false;

        // 2c. Method declaration: `<Modifiers?> <ReturnType> <MethodName>[<T>](`
        if (codeLine[pos] == '(')
        {
            if (!hasNonMethodModifier)
            {
                bool endsWithSemicolon = trimmed[^1] == ';';
                var afterParen = codeLine[(pos + 1)..];
                bool hasArrowOrBody = afterParen.Contains("=>", StringComparison.Ordinal) || afterParen.Contains('{');
                bool isDeclarationLine = !endsWithSemicolon || insideInterface || isAbstractOrPartialOrExtern || hasArrowOrBody;
                if (isDeclarationLine)
                {
                    declaration = new CodeLensDeclaration(
                        SymbolName: memberName.ToString(),
                        LineNumber: lineNumber,
                        StartColumn: memberNameStart + 1,
                        EndColumn: memberNameStart + memberName.Length + 1,
                        Kind: "method");
                    return true;
                }
            }

            return false;
        }

        // 2d. Public/internal/protected const or property:
        //     `public const string X = ...`, `public int Prop { get; }`, `public string Prop => ...`
        if (hasPublicInternalProtected && !hadGenericTypeArgs)
        {
            bool isArrow = codeLine[pos..].StartsWith("=>", StringComparison.Ordinal);
            bool isEquals = codeLine[pos] == '=' && !isArrow && (pos + 1 >= codeLine.Length || codeLine[pos + 1] != '=');
            bool isBrace = codeLine[pos] == '{';

            bool isProperty = isArrow ||
                              (isBrace && (codeLine[pos..].Contains("get", StringComparison.Ordinal) ||
                                           codeLine[pos..].Contains("set", StringComparison.Ordinal) ||
                                           codeLine[pos..].Contains("init", StringComparison.Ordinal)));

            if ((isConst && isEquals) || isProperty)
            {
                declaration = new CodeLensDeclaration(
                    SymbolName: memberName.ToString(),
                    LineNumber: lineNumber,
                    StartColumn: memberNameStart + 1,
                    EndColumn: memberNameStart + memberName.Length + 1,
                    Kind: isConst ? "constant" : "property");
                return true;
            }
        }

        return false;
    }

    private static bool TryParseCSharpTypeExpression(
        ReadOnlySpan<char> line,
        ref int pos,
        out ReadOnlySpan<char> lastIdent,
        out int lastIdentStart,
        out bool isSimpleIdentifier)
    {
        lastIdent = default;
        lastIdentStart = -1;
        isSimpleIdentifier = false;

        if (pos >= line.Length)
            return false;

        if (line[pos] == '(')
        {
            // Tuple return/member type: `(int A, string? B)[]?`
            if (!TrySkipBalancedTypeGroup(line, ref pos, '(', ')'))
                return false;
        }
        else if (IsIdentStart(line[pos]))
        {
            isSimpleIdentifier = true;
            while (true)
            {
                if (pos >= line.Length || !IsIdentStart(line[pos]))
                    return false;

                int start = pos;
                ReadIdentifier(line, ref pos);
                var seg = line[start..pos];

                if (CSharpControlKeywordsLookup.Contains(seg) || CSharpMemberModifiersLookup.Contains(seg))
                    return false;

                lastIdent = seg;
                lastIdentStart = start;

                if (pos < line.Length && line[pos] == '<')
                {
                    isSimpleIdentifier = false;
                    if (!TrySkipBalancedTypeGroup(line, ref pos, '<', '>'))
                        return false;
                }

                if (pos + 1 < line.Length && line[pos] == ':' && line[pos + 1] == ':')
                {
                    isSimpleIdentifier = false;
                    pos += 2;
                    continue;
                }

                if (pos < line.Length && line[pos] == '.')
                {
                    isSimpleIdentifier = false;
                    pos++;
                    continue;
                }

                break;
            }
        }
        else
        {
            return false;
        }

        // Optional attached type suffixes: nullable `?`, pointer `*`, array rank `[]` / `[,]`.
        while (pos < line.Length)
        {
            char ch = line[pos];
            if (ch == '?')
            {
                // Reject null-coalescing `??` and null-conditional `?.`.
                if (pos + 1 < line.Length && line[pos + 1] is '?' or '.')
                    return false;
                isSimpleIdentifier = false;
                pos++;
            }
            else if (ch == '*')
            {
                isSimpleIdentifier = false;
                pos++;
            }
            else if (ch == '[')
            {
                isSimpleIdentifier = false;
                pos++;
                while (pos < line.Length && line[pos] != ']')
                {
                    if (line[pos] != ',' && !char.IsWhiteSpace(line[pos]))
                        return false;
                    pos++;
                }
                if (pos >= line.Length)
                    return false;
                pos++; // consume ']'
            }
            else
            {
                break;
            }
        }

        return true;
    }

    private static bool TryParseCSharpMemberName(
        ReadOnlySpan<char> line,
        ref int pos,
        out ReadOnlySpan<char> name,
        out int nameStart,
        out bool hadGenericTypeArgs)
    {
        name = default;
        nameStart = -1;
        hadGenericTypeArgs = false;

        while (true)
        {
            if (pos >= line.Length || !IsIdentStart(line[pos]))
                return false;

            int start = pos;
            ReadIdentifier(line, ref pos);
            var seg = line[start..pos];

            if (CSharpControlKeywordsLookup.Contains(seg) || CSharpMemberModifiersLookup.Contains(seg))
                return false;

            name = seg;
            nameStart = start;

            if (pos < line.Length && line[pos] == '<')
            {
                if (!TrySkipBalancedTypeGroup(line, ref pos, '<', '>'))
                    return false;
                hadGenericTypeArgs = true;
            }

            if (pos + 1 < line.Length && line[pos] == ':' && line[pos + 1] == ':')
            {
                pos += 2;
                hadGenericTypeArgs = false;
                continue;
            }

            if (pos < line.Length && line[pos] == '.')
            {
                pos++;
                hadGenericTypeArgs = false;
                continue;
            }

            return true;
        }
    }

    private static bool TrySkipBalancedTypeGroup(ReadOnlySpan<char> line, ref int pos, char open, char close)
    {
        if (pos >= line.Length || line[pos] != open)
            return false;

        int depth = 0;
        while (pos < line.Length)
        {
            char ch = line[pos];
            if (ch == open)
            {
                depth++;
            }
            else if (ch == close)
            {
                depth--;
                pos++;
                if (depth == 0)
                    return true;
                continue;
            }
            else if (!IsIdentPart(ch) &&
                     !char.IsWhiteSpace(ch) &&
                     ch is not (',' or '.' or ':' or '?' or '[' or ']' or '(' or ')' or '<' or '>' or '*'))
            {
                return false;
            }
            pos++;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SkipWhitespace(ReadOnlySpan<char> line, ref int pos)
    {
        while (pos < line.Length && char.IsWhiteSpace(line[pos]))
            pos++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadIdentifier(ReadOnlySpan<char> line, ref int pos)
    {
        pos++;
        while (pos < line.Length && IsIdentPart(line[pos]))
            pos++;
    }

    private static IReadOnlyList<CodeLensDeclaration> ExtractTypeScriptDeclarations(string text, CancellationToken ct)
    {
        List<CodeLensDeclaration> decls = [with(capacity: 16)];
        List<WordSpan> tokens = [with(capacity: 32)];
        bool inBlockComment = false;
        bool inVerbatimString = false;
        int rawQuoteCount = 0;
        int braceDepth = 0;
        var classScopeDepths = new Stack<int>();

        Span<char> stackBuf = stackalloc char[StackLineBufferLimit];
        char[]? rentedBuf = null;
        int lineNumber = 0;

        try
        {
            foreach (var rawLine in EnumerateSourceLines(text.AsSpan()))
            {
                if (decls.Count >= MaxDeclarationsPerDocument)
                    break;

                lineNumber++;
                if ((lineNumber & 63) == 1)
                    ct.ThrowIfCancellationRequested();

                var codeLine = StripCStyleLine(
                    rawLine,
                    stackBuf,
                    ref rentedBuf,
                    ref inBlockComment,
                    ref inVerbatimString,
                    ref rawQuoteCount);
                var trimmed = codeLine.Trim();

                if (trimmed.Length > 0)
                {
                    TokenizeLineWords(codeLine, tokens);
                    if (tokens.Count >= 2)
                    {
                        int idx = 0;
                        bool exported = false;
                        while (idx < tokens.Count)
                        {
                            var mod = SliceToken(codeLine, tokens[idx]);
                            if (mod is not ("export" or "default" or "declare" or "abstract" or "async"))
                                break;
                            if (mod is "export")
                                exported = true;
                            idx++;
                        }

                        if (idx + 1 < tokens.Count &&
                            SliceToken(codeLine, tokens[idx]) is "class" or "interface" or "enum" or "type" or "function")
                        {
                            var kindSpan = SliceToken(codeLine, tokens[idx]);
                            var nameTok = tokens[idx + 1];
                            var nameSpan = SliceToken(codeLine, nameTok);
                            if (IsValidIdentifier(nameSpan) && !TypeScriptControlKeywordsLookup.Contains(nameSpan))
                            {
                                decls.Add(new CodeLensDeclaration(
                                    SymbolName: nameSpan.ToString(),
                                    LineNumber: lineNumber,
                                    StartColumn: nameTok.StartIndex + 1,
                                    EndColumn: nameTok.StartIndex + nameTok.Length + 1,
                                    Kind: InternTypeScriptKind(kindSpan)));

                                if (kindSpan is "class" or "interface")
                                    classScopeDepths.Push(braceDepth + 1);
                            }
                        }
                        else if (exported && idx + 1 < tokens.Count &&
                                 SliceToken(codeLine, tokens[idx]) is "const" or "let" or "var")
                        {
                            var nameTok = tokens[idx + 1];
                            var nameSpan = SliceToken(codeLine, nameTok);
                            if (IsValidIdentifier(nameSpan) && !TypeScriptControlKeywordsLookup.Contains(nameSpan))
                            {
                                decls.Add(new CodeLensDeclaration(
                                    SymbolName: nameSpan.ToString(),
                                    LineNumber: lineNumber,
                                    StartColumn: nameTok.StartIndex + 1,
                                    EndColumn: nameTok.StartIndex + nameTok.Length + 1,
                                    Kind: "constant"));
                            }
                        }
                        else if (classScopeDepths.Count > 0 && braceDepth == classScopeDepths.Peek())
                        {
                            // Class / interface method declaration.
                            int parenIdx = FindMethodParameterListOpenParen(codeLine);
                            if (parenIdx > 0 &&
                                TryExtractIdentifierBeforeMethodParen(codeLine, parenIdx, out var methodName, out var startIdx) &&
                                !TypeScriptControlKeywordsLookup.Contains(methodName))
                            {
                                decls.Add(new CodeLensDeclaration(
                                    SymbolName: methodName.ToString(),
                                    LineNumber: lineNumber,
                                    StartColumn: startIdx + 1,
                                    EndColumn: startIdx + methodName.Length + 1,
                                    Kind: "method"));
                            }
                        }
                    }
                }

                for (int c = 0; c < codeLine.Length; c++)
                {
                    char ch = codeLine[c];
                    if (ch == '{')
                        braceDepth++;
                    else if (ch == '}')
                    {
                        braceDepth = Math.Max(0, braceDepth - 1);
                        while (classScopeDepths.Count > 0 && braceDepth < classScopeDepths.Peek())
                            classScopeDepths.Pop();
                    }
                }
            }
        }
        finally
        {
            if (rentedBuf is not null)
                ArrayPool<char>.Shared.Return(rentedBuf);
        }

        return decls;
    }

    private static IReadOnlyList<CodeLensDeclaration> ExtractPythonDeclarations(string text, CancellationToken ct)
    {
        List<CodeLensDeclaration> decls = [with(capacity: 16)];
        List<WordSpan> tokens = [with(capacity: 16)];
        char tripleQuote = '\0';
        int lineNumber = 0;

        foreach (var rawLine in EnumerateSourceLines(text.AsSpan()))
        {
            if (decls.Count >= MaxDeclarationsPerDocument)
                break;

            lineNumber++;
            if ((lineNumber & 63) == 1)
                ct.ThrowIfCancellationRequested();

            var stripped = StripPythonCommentAndUpdateTripleQuote(rawLine, ref tripleQuote);
            var trimmed = stripped.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] == '@')
                continue;

            TokenizeLineWords(stripped, tokens);
            if (tokens.Count >= 2)
            {
                var first = SliceToken(stripped, tokens[0]);
                if (first is "class")
                {
                    var nameTok = tokens[1];
                    var nameSpan = SliceToken(stripped, nameTok);
                    if (IsValidIdentifier(nameSpan))
                    {
                        decls.Add(new CodeLensDeclaration(
                            nameSpan.ToString(),
                            lineNumber,
                            nameTok.StartIndex + 1,
                            nameTok.StartIndex + nameTok.Length + 1,
                            "class"));
                    }
                }
                else if (first is "def")
                {
                    var nameTok = tokens[1];
                    var nameSpan = SliceToken(stripped, nameTok);
                    if (IsValidIdentifier(nameSpan))
                    {
                        decls.Add(new CodeLensDeclaration(
                            nameSpan.ToString(),
                            lineNumber,
                            nameTok.StartIndex + 1,
                            nameTok.StartIndex + nameTok.Length + 1,
                            "function"));
                    }
                }
                else if (tokens.Count >= 3 && first is "async" && SliceToken(stripped, tokens[1]) is "def")
                {
                    var nameTok = tokens[2];
                    var nameSpan = SliceToken(stripped, nameTok);
                    if (IsValidIdentifier(nameSpan))
                    {
                        decls.Add(new CodeLensDeclaration(
                            nameSpan.ToString(),
                            lineNumber,
                            nameTok.StartIndex + 1,
                            nameTok.StartIndex + nameTok.Length + 1,
                            "function"));
                    }
                }
            }
        }

        return decls;
    }

    private static void CountOccurrencesInText(
        ReadOnlySpan<char> text,
        bool isPython,
        Dictionary<string, int> counts,
        HashSet<(int Line, int StartCol)>? excludedPositions,
        CancellationToken ct)
    {
        var countsLookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();

        if (isPython)
        {
            CountPythonOccurrencesInText(text, countsLookup, excludedPositions, ct);
        }
        else
        {
            CountCStyleOccurrencesInText(text, countsLookup, excludedPositions, ct);
        }
    }

    private static void CountCStyleOccurrencesInText(
        ReadOnlySpan<char> source,
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> countsLookup,
        HashSet<(int Line, int StartCol)>? excludedPositions,
        CancellationToken ct)
    {
        bool inBlockComment = false;
        bool inVerbatimString = false;
        int rawQuoteCount = 0;
        int lineNumber = 0;

        lineLoop: foreach (var line in EnumerateSourceLines(source))
        {
            lineNumber++;
            if ((lineNumber & 63) == 1)
                ct.ThrowIfCancellationRequested();

            int i = 0;
            int len = line.Length;
            while (i < len)
            {
                if (inBlockComment)
                {
                    int closeIdx = line[i..].IndexOf("*/", StringComparison.Ordinal);
                    if (closeIdx < 0)
                        continue lineLoop;
                    i += closeIdx + 2;
                    inBlockComment = false;
                    continue;
                }

                if (rawQuoteCount > 0)
                {
                    while (i < len)
                    {
                        int q = line[i..].IndexOf('"');
                        if (q < 0)
                            continue lineLoop;
                        i += q;
                        int run = CountConsecutiveQuotes(line, i);
                        i += run;
                        if (run >= rawQuoteCount)
                        {
                            rawQuoteCount = 0;
                            break;
                        }
                    }
                    continue;
                }

                if (inVerbatimString)
                {
                    while (i < len)
                    {
                        int q = line[i..].IndexOf('"');
                        if (q < 0)
                            continue lineLoop;
                        i += q + 1;
                        if (i < len && line[i] == '"')
                        {
                            i++;
                            continue;
                        }
                        inVerbatimString = false;
                        break;
                    }
                    continue;
                }

                char ch = line[i];

                if (ch == '/' && i + 1 < len)
                {
                    char next = line[i + 1];
                    if (next == '/')
                        continue lineLoop;
                    if (next == '*')
                    {
                        inBlockComment = true;
                        i += 2;
                        continue;
                    }
                }

                if (ch == '@')
                {
                    if (i + 1 < len && line[i + 1] == '"')
                    {
                        inVerbatimString = true;
                        i += 2;
                        continue;
                    }
                    if (i + 2 < len && line[i + 1] == '$' && line[i + 2] == '"')
                    {
                        inVerbatimString = true;
                        i += 3;
                        continue;
                    }
                }

                if (ch == '"')
                {
                    int run = CountConsecutiveQuotes(line, i);
                    if (run >= 3)
                    {
                        rawQuoteCount = run;
                        i += run;
                        continue;
                    }

                    i++;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', '"');
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    continue;
                }

                if (ch is '\'' or '`')
                {
                    char quote = ch;
                    i++;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', quote);
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    continue;
                }

                if (IsIdentStart(ch))
                {
                    int start = i;
                    i++;
                    while (i < len && IsIdentPart(line[i]))
                        i++;

                    var word = line[start..i];
                    ref int countRef = ref CollectionsMarshal.GetValueRefOrNullRef(countsLookup, word);
                    if (!Unsafe.IsNullRef(ref countRef))
                    {
                        if (excludedPositions is null || !excludedPositions.Contains((lineNumber, start + 1)))
                            countRef++;
                    }
                    continue;
                }

                i++;
            }
        }
    }

    private static void CountPythonOccurrencesInText(
        ReadOnlySpan<char> source,
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> countsLookup,
        HashSet<(int Line, int StartCol)>? excludedPositions,
        CancellationToken ct)
    {
        char tripleQuote = '\0';
        int lineNumber = 0;

        lineLoop: foreach (var line in EnumerateSourceLines(source))
        {
            lineNumber++;
            if ((lineNumber & 63) == 1)
                ct.ThrowIfCancellationRequested();

            int i = 0;
            int len = line.Length;
            while (i < len)
            {
                if (tripleQuote != '\0')
                {
                    char qChar = tripleQuote;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', qChar);
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        if (i + 2 < len && line[i + 1] == qChar && line[i + 2] == qChar)
                        {
                            i += 3;
                            tripleQuote = '\0';
                            break;
                        }
                        i++;
                    }
                    continue;
                }

                char ch = line[i];

                if (ch == '#')
                    continue lineLoop;

                if (ch is '"' or '\'')
                {
                    if (i + 2 < len && line[i + 1] == ch && line[i + 2] == ch)
                    {
                        tripleQuote = ch;
                        i += 3;
                        continue;
                    }

                    char quote = ch;
                    i++;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', quote);
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    continue;
                }

                if (IsIdentStart(ch))
                {
                    int start = i;
                    i++;
                    while (i < len && IsIdentPart(line[i]))
                        i++;

                    var word = line[start..i];
                    ref int countRef = ref CollectionsMarshal.GetValueRefOrNullRef(countsLookup, word);
                    if (!Unsafe.IsNullRef(ref countRef))
                    {
                        if (excludedPositions is null || !excludedPositions.Contains((lineNumber, start + 1)))
                            countRef++;
                    }
                    continue;
                }

                i++;
            }
        }
    }

    private static void CollectLocationsInText(
        ReadOnlySpan<char> source,
        Uri uri,
        bool isPython,
        string symbolName,
        List<LanguageClientLocation> results,
        CancellationToken ct)
    {
        var targetSpan = symbolName.AsSpan();

        if (isPython)
        {
            CollectPythonLocationsInText(source, uri, targetSpan, results, ct);
        }
        else
        {
            CollectCStyleLocationsInText(source, uri, targetSpan, results, ct);
        }
    }

    private static void CollectCStyleLocationsInText(
        ReadOnlySpan<char> source,
        Uri uri,
        ReadOnlySpan<char> targetSymbol,
        List<LanguageClientLocation> results,
        CancellationToken ct)
    {
        bool inBlockComment = false;
        bool inVerbatimString = false;
        int rawQuoteCount = 0;
        int lineNumber = 0;

        lineLoop: foreach (var line in EnumerateSourceLines(source))
        {
            lineNumber++;
            if ((lineNumber & 63) == 1)
                ct.ThrowIfCancellationRequested();

            int i = 0;
            int len = line.Length;
            while (i < len)
            {
                if (inBlockComment)
                {
                    int closeIdx = line[i..].IndexOf("*/", StringComparison.Ordinal);
                    if (closeIdx < 0)
                        continue lineLoop;
                    i += closeIdx + 2;
                    inBlockComment = false;
                    continue;
                }

                if (rawQuoteCount > 0)
                {
                    while (i < len)
                    {
                        int q = line[i..].IndexOf('"');
                        if (q < 0)
                            continue lineLoop;
                        i += q;
                        int run = CountConsecutiveQuotes(line, i);
                        i += run;
                        if (run >= rawQuoteCount)
                        {
                            rawQuoteCount = 0;
                            break;
                        }
                    }
                    continue;
                }

                if (inVerbatimString)
                {
                    while (i < len)
                    {
                        int q = line[i..].IndexOf('"');
                        if (q < 0)
                            continue lineLoop;
                        i += q + 1;
                        if (i < len && line[i] == '"')
                        {
                            i++;
                            continue;
                        }
                        inVerbatimString = false;
                        break;
                    }
                    continue;
                }

                char ch = line[i];

                if (ch == '/' && i + 1 < len)
                {
                    char next = line[i + 1];
                    if (next == '/')
                        continue lineLoop;
                    if (next == '*')
                    {
                        inBlockComment = true;
                        i += 2;
                        continue;
                    }
                }

                if (ch == '@')
                {
                    if (i + 1 < len && line[i + 1] == '"')
                    {
                        inVerbatimString = true;
                        i += 2;
                        continue;
                    }
                    if (i + 2 < len && line[i + 1] == '$' && line[i + 2] == '"')
                    {
                        inVerbatimString = true;
                        i += 3;
                        continue;
                    }
                }

                if (ch == '"')
                {
                    int run = CountConsecutiveQuotes(line, i);
                    if (run >= 3)
                    {
                        rawQuoteCount = run;
                        i += run;
                        continue;
                    }

                    i++;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', '"');
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    continue;
                }

                if (ch is '\'' or '`')
                {
                    char quote = ch;
                    i++;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', quote);
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    continue;
                }

                if (IsIdentStart(ch))
                {
                    int start = i;
                    i++;
                    while (i < len && IsIdentPart(line[i]))
                        i++;

                    int wordLen = i - start;
                    if (wordLen == targetSymbol.Length && line.Slice(start, wordLen).SequenceEqual(targetSymbol))
                    {
                        results.Add(new LanguageClientLocation(
                            TargetUri: uri,
                            StartLineNumber: lineNumber,
                            StartColumn: start + 1,
                            EndLineNumber: lineNumber,
                            EndColumn: start + wordLen + 1));
                    }
                    continue;
                }

                i++;
            }
        }
    }

    private static void CollectPythonLocationsInText(
        ReadOnlySpan<char> source,
        Uri uri,
        ReadOnlySpan<char> targetSymbol,
        List<LanguageClientLocation> results,
        CancellationToken ct)
    {
        char tripleQuote = '\0';
        int lineNumber = 0;

        lineLoop: foreach (var line in EnumerateSourceLines(source))
        {
            lineNumber++;
            if ((lineNumber & 63) == 1)
                ct.ThrowIfCancellationRequested();

            int i = 0;
            int len = line.Length;
            while (i < len)
            {
                if (tripleQuote != '\0')
                {
                    char qChar = tripleQuote;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', qChar);
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        if (i + 2 < len && line[i + 1] == qChar && line[i + 2] == qChar)
                        {
                            i += 3;
                            tripleQuote = '\0';
                            break;
                        }
                        i++;
                    }
                    continue;
                }

                char ch = line[i];

                if (ch == '#')
                    continue lineLoop;

                if (ch is '"' or '\'')
                {
                    if (i + 2 < len && line[i + 1] == ch && line[i + 2] == ch)
                    {
                        tripleQuote = ch;
                        i += 3;
                        continue;
                    }

                    char quote = ch;
                    i++;
                    while (i < len)
                    {
                        int nextSpecial = line[i..].IndexOfAny('\\', quote);
                        if (nextSpecial < 0)
                            continue lineLoop;
                        i += nextSpecial;
                        if (line[i] == '\\')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    continue;
                }

                if (IsIdentStart(ch))
                {
                    int start = i;
                    i++;
                    while (i < len && IsIdentPart(line[i]))
                        i++;

                    int wordLen = i - start;
                    if (wordLen == targetSymbol.Length && line.Slice(start, wordLen).SequenceEqual(targetSymbol))
                    {
                        results.Add(new LanguageClientLocation(
                            TargetUri: uri,
                            StartLineNumber: lineNumber,
                            StartColumn: start + 1,
                            EndLineNumber: lineNumber,
                            EndColumn: start + wordLen + 1));
                    }
                    continue;
                }

                i++;
            }
        }
    }

    private static IEnumerable<string> EnumerateWorkspaceFiles(
        string root,
        string[] extensions,
        CancellationToken ct)
    {
        var pending = new Queue<string>();
        pending.Enqueue(root);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Dequeue();

            FileSystemEnumerable<(string FullPath, bool IsDirectory)> entries;
            try
            {
                entries = new FileSystemEnumerable<(string FullPath, bool IsDirectory)>(
                    dir,
                    static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory),
                    WorkspaceDirectoryEnumerationOptions)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                        entry.IsDirectory
                            ? !entry.FileName.IsEmpty && !IgnoredDirectoryNamesLookup.Contains(entry.FileName)
                            : HasAnyExtension(entry.FileName, extensions),
                };
            }
            catch
            {
                continue;
            }

            IEnumerator<(string FullPath, bool IsDirectory)> enumerator;
            try
            {
                enumerator = entries.GetEnumerator();
            }
            catch
            {
                continue;
            }

            using (enumerator)
            {
                while (TryMoveNextEntry(enumerator, out var item))
                {
                    if (item.IsDirectory)
                        pending.Enqueue(item.FullPath);
                    else
                        yield return item.FullPath;
                }
            }
        }
    }

    private static bool TryMoveNextEntry(
        IEnumerator<(string FullPath, bool IsDirectory)> enumerator,
        out (string FullPath, bool IsDirectory) item)
    {
        try
        {
            if (enumerator.MoveNext())
            {
                item = enumerator.Current;
                return true;
            }
        }
        catch
        {
        }

        item = default;
        return false;
    }

    /// <summary>
    /// Reads bounded (&lt;= <see cref="MaxFileSizeBytes"/>) peer workspace files into a byte/char buffer pair
    /// rented once per scan, so counting references across up to <see cref="MaxWorkspaceFilesToScan"/> files
    /// allocates no per-file strings. <see cref="File.ReadAllText(string, Encoding)"/> used to materialize
    /// each file three times (StringBuilder chunks, a char[] copy and the final string), which made every
    /// CodeLens refresh allocate ~5x the scanned bytes (~24 MB per editor open in a typical C# workspace).
    /// Decoding mirrors <c>ReadAllText</c>: UTF-8/UTF-16 byte-order marks are honoured, otherwise UTF-8
    /// with replacement characters.
    /// </summary>
    private sealed class PooledSmallTextFileReader : IDisposable
    {
        private byte[]? bytes;
        private char[]? chars;

        public bool TryRead(string filePath, out ReadOnlySpan<char> text)
        {
            text = default;
            int length;
            try
            {
                using var handle = File.OpenHandle(
                    filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long fileLength = RandomAccess.GetLength(handle);
                if (fileLength > MaxFileSizeBytes)
                    return false;

                length = (int)fileLength;
                EnsureCapacity(ref bytes, length);
                int total = 0;
                while (total < length)
                {
                    int n = RandomAccess.Read(handle, bytes.AsSpan(total, length - total), total);
                    if (n == 0)
                        break;
                    total += n;
                }
                length = total;
            }
            catch
            {
                return false;
            }

            ReadOnlySpan<byte> data = bytes.AsSpan(0, length);
            Encoding encoding = Encoding.UTF8;
            if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                data = data[3..];
            }
            else if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            {
                encoding = Encoding.Unicode;
                data = data[2..];
            }
            else if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            {
                encoding = Encoding.BigEndianUnicode;
                data = data[2..];
            }

            EnsureCapacity(ref chars, encoding.GetCharCount(data));
            int charCount = encoding.GetChars(data, chars);
            text = chars.AsSpan(0, charCount);
            return true;
        }

        public void Dispose()
        {
            if (bytes is not null)
                ArrayPool<byte>.Shared.Return(bytes);
            if (chars is not null)
                ArrayPool<char>.Shared.Return(chars);
            bytes = null;
            chars = null;
        }

        private static void EnsureCapacity<T>([NotNull] ref T[]? buffer, int required)
        {
            if (buffer is not null && buffer.Length >= required)
                return;
            if (buffer is not null)
                ArrayPool<T>.Shared.Return(buffer);
            buffer = ArrayPool<T>.Shared.Rent(Math.Max(required, 16 * 1024));
        }
    }

    private static string[] GetExtensionsForLanguage(string languageId)
    {
        var trimmed = languageId.AsSpan().Trim();
        if (trimmed.Equals("csharp", StringComparison.OrdinalIgnoreCase))
            return CSharpExtensions;
        if (trimmed.Equals("typescript", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("typescriptreact", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("javascript", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("javascriptreact", StringComparison.OrdinalIgnoreCase))
        {
            return TypeScriptExtensions;
        }
        if (trimmed.Equals("python", StringComparison.OrdinalIgnoreCase))
            return PythonExtensions;
        return [];
    }

    private static bool HasAnyExtension(ReadOnlySpan<char> path, string[] extensions)
    {
        for (int i = 0; i < extensions.Length; i++)
        {
            if (path.EndsWith(extensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static string NormalizePathKey(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { full = path; }
        return OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
    }

    private static ReadOnlySpan<char> StripCStyleLine(
        ReadOnlySpan<char> rawLine,
        Span<char> stackBuf,
        ref char[]? rentedBuf,
        ref bool inBlockComment,
        ref bool inVerbatimString,
        ref int rawQuoteCount)
    {
        if (rawLine.IsEmpty)
            return rawLine;

        if (!inBlockComment && !inVerbatimString && rawQuoteCount == 0 && !rawLine.ContainsAny(CStyleSpecialChars))
            return rawLine;

        Span<char> chars;
        if (rawLine.Length <= stackBuf.Length)
        {
            chars = stackBuf[..rawLine.Length];
        }
        else
        {
            if (rentedBuf is null || rentedBuf.Length < rawLine.Length)
            {
                if (rentedBuf is not null)
                    ArrayPool<char>.Shared.Return(rentedBuf);
                rentedBuf = ArrayPool<char>.Shared.Rent(rawLine.Length);
            }
            chars = rentedBuf.AsSpan(0, rawLine.Length);
        }

        rawLine.CopyTo(chars);
        bool inString = false;
        char quote = '\0';

        for (int i = 0; i < chars.Length; i++)
        {
            if (inBlockComment)
            {
                if (chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')
                {
                    chars[i] = ' ';
                    chars[i + 1] = ' ';
                    i++;
                    inBlockComment = false;
                }
                else
                {
                    chars[i] = ' ';
                }
                continue;
            }

            if (rawQuoteCount > 0)
            {
                if (chars[i] == '"')
                {
                    int run = CountConsecutiveQuotes(chars, i);
                    chars.Slice(i, run).Fill(' ');
                    i += run - 1;
                    if (run >= rawQuoteCount)
                        rawQuoteCount = 0;
                }
                else
                {
                    chars[i] = ' ';
                }
                continue;
            }

            if (inVerbatimString)
            {
                if (chars[i] == '"')
                {
                    chars[i] = ' ';
                    if (i + 1 < chars.Length && chars[i + 1] == '"')
                    {
                        chars[i + 1] = ' ';
                        i++;
                    }
                    else
                    {
                        inVerbatimString = false;
                    }
                }
                else
                {
                    chars[i] = ' ';
                }
                continue;
            }

            if (inString)
            {
                char ch = chars[i];
                chars[i] = ' ';
                if (ch == '\\' && i + 1 < chars.Length)
                {
                    chars[i + 1] = ' ';
                    i++;
                }
                else if (ch == quote)
                {
                    inString = false;
                }
                continue;
            }

            if (chars[i] == '/' && i + 1 < chars.Length)
            {
                if (chars[i + 1] == '/')
                {
                    chars[i..].Fill(' ');
                    break;
                }
                if (chars[i + 1] == '*')
                {
                    chars[i] = ' ';
                    chars[i + 1] = ' ';
                    i++;
                    inBlockComment = true;
                    continue;
                }
            }

            if (chars[i] == '@')
            {
                if (i + 1 < chars.Length && chars[i + 1] == '"')
                {
                    chars[i] = ' ';
                    chars[i + 1] = ' ';
                    i++;
                    inVerbatimString = true;
                    continue;
                }
                if (i + 2 < chars.Length && chars[i + 1] == '$' && chars[i + 2] == '"')
                {
                    chars[i] = ' ';
                    chars[i + 1] = ' ';
                    chars[i + 2] = ' ';
                    i += 2;
                    inVerbatimString = true;
                    continue;
                }
            }

            if (chars[i] == '"')
            {
                int run = CountConsecutiveQuotes(chars, i);
                if (run >= 3)
                {
                    rawQuoteCount = run;
                    chars.Slice(i, run).Fill(' ');
                    i += run - 1;
                    continue;
                }

                quote = '"';
                chars[i] = ' ';
                inString = true;
                continue;
            }

            if (chars[i] is '\'' or '`')
            {
                quote = chars[i];
                chars[i] = ' ';
                inString = true;
            }
        }

        return chars;
    }

    private static ReadOnlySpan<char> StripPythonCommentAndUpdateTripleQuote(
        ReadOnlySpan<char> line,
        ref char tripleQuote)
    {
        if (line.IsEmpty)
            return line;

        if (tripleQuote == '\0' && !line.ContainsAny(PythonSpecialChars))
            return line;

        bool startedInTripleQuote = tripleQuote != '\0';
        bool inString = false;
        char quote = '\0';
        int i = 0;

        while (i < line.Length)
        {
            if (tripleQuote != '\0')
            {
                char qChar = tripleQuote;
                int nextSpecial = line[i..].IndexOfAny('\\', qChar);
                if (nextSpecial < 0)
                    return ReadOnlySpan<char>.Empty;
                i += nextSpecial;
                if (line[i] == '\\')
                {
                    i += 2;
                    continue;
                }
                if (i + 2 < line.Length && line[i + 1] == qChar && line[i + 2] == qChar)
                {
                    i += 3;
                    tripleQuote = '\0';
                    continue;
                }
                i++;
                continue;
            }

            char ch = line[i];
            if (inString)
            {
                if (ch == '\\' && i + 1 < line.Length)
                {
                    i += 2;
                    continue;
                }
                if (ch == quote)
                    inString = false;
                i++;
                continue;
            }

            if (ch is '"' or '\'')
            {
                if (i + 2 < line.Length && line[i + 1] == ch && line[i + 2] == ch)
                {
                    tripleQuote = ch;
                    i += 3;
                    continue;
                }
                inString = true;
                quote = ch;
                i++;
                continue;
            }

            if (ch == '#')
                return startedInTripleQuote ? ReadOnlySpan<char>.Empty : line[..i];

            i++;
        }

        return startedInTripleQuote ? ReadOnlySpan<char>.Empty : line;
    }

    private readonly record struct WordSpan(int StartIndex, int Length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> SliceToken(ReadOnlySpan<char> line, WordSpan tok) =>
        line.Slice(tok.StartIndex, tok.Length);

    private static void TokenizeLineWords(ReadOnlySpan<char> line, List<WordSpan> list)
    {
        list.Clear();
        int i = 0;
        while (i < line.Length)
        {
            if (!IsIdentStart(line[i]))
            {
                i++;
                continue;
            }
            int start = i;
            i++;
            while (i < line.Length && IsIdentPart(line[i]))
                i++;
            list.Add(new WordSpan(start, i - start));
        }
    }

    private static int FindMethodParameterListOpenParen(ReadOnlySpan<char> codeLine)
    {
        int angleDepth = 0;
        for (int i = 0; i < codeLine.Length; i++)
        {
            char ch = codeLine[i];
            if (ch == '<') angleDepth++;
            else if (ch == '>' && angleDepth > 0) angleDepth--;
            else if (ch == '(' && angleDepth == 0)
                return i;
        }
        return -1;
    }

    private static bool TryExtractIdentifierBeforeMethodParen(
        ReadOnlySpan<char> codeLine,
        int parenIdx,
        out ReadOnlySpan<char> name,
        out int startIndex)
    {
        name = default;
        startIndex = -1;

        int pos = parenIdx - 1;
        while (pos >= 0 && char.IsWhiteSpace(codeLine[pos]))
            pos--;

        // Skip generic type arguments `<T, U>` before `(`.
        if (pos >= 0 && codeLine[pos] == '>')
        {
            int depth = 0;
            while (pos >= 0)
            {
                if (codeLine[pos] == '>') depth++;
                else if (codeLine[pos] == '<')
                {
                    depth--;
                    if (depth == 0)
                    {
                        pos--;
                        break;
                    }
                }
                pos--;
            }
            while (pos >= 0 && char.IsWhiteSpace(codeLine[pos]))
                pos--;
        }

        if (pos < 0 || !IsIdentPart(codeLine[pos]))
            return false;

        int end = pos + 1;
        while (pos >= 0 && IsIdentPart(codeLine[pos]))
            pos--;
        startIndex = pos + 1;

        if (startIndex >= end || !IsIdentStart(codeLine[startIndex]))
            return false;

        name = codeLine[startIndex..end];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountConsecutiveQuotes(ReadOnlySpan<char> span, int start)
    {
        int run = 0;
        while (start + run < span.Length && span[start + run] == '"')
            run++;
        return run;
    }

    private static string InternTypeKind(ReadOnlySpan<char> kind) => kind switch
    {
        "class" => "class",
        "interface" => "interface",
        "struct" => "struct",
        "enum" => "enum",
        "record" => "record",
        _ => kind.ToString(),
    };

    private static string InternTypeScriptKind(ReadOnlySpan<char> kind) => kind switch
    {
        "class" => "class",
        "interface" => "interface",
        "enum" => "enum",
        "type" => "type",
        "function" => "function",
        _ => kind.ToString(),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidIdentifier(ReadOnlySpan<char> s) =>
        s.Length > 0 && IsIdentStart(s[0]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdentStart(char ch) =>
        ch == '_' || char.IsLetter(ch);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdentPart(char ch) =>
        ch == '_' || char.IsLetterOrDigit(ch);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SourceLineEnumerator EnumerateSourceLines(ReadOnlySpan<char> text) => new(text);

    /// <summary>
    /// Zero-copy line enumerator splitting strictly on LF, CRLF, and CR to match editor 1-based UTF-16 line numbers.
    /// </summary>
    private ref struct SourceLineEnumerator(ReadOnlySpan<char> remaining)
    {
        private ReadOnlySpan<char> remaining = remaining;
        private bool isEnumeratorActive = true;

        public ReadOnlySpan<char> Current { get; private set; } = default;

        public readonly SourceLineEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (!isEnumeratorActive)
                return false;

            int idx = remaining.IndexOfAny('\r', '\n');
            if (idx < 0)
            {
                Current = remaining;
                remaining = default;
                isEnumeratorActive = false;
                return true;
            }

            Current = remaining[..idx];
            int advance = idx + 1;
            if (remaining[idx] == '\r' && advance < remaining.Length && remaining[advance] == '\n')
                advance++;
            remaining = remaining[advance..];
            return true;
        }
    }
}

/// <summary>
/// Live reflection-free <see cref="ICodeEditorCodeLensProvider"/> that scans C#, TypeScript/JavaScript,
/// and Python declarations and computes document + bounded workspace reference counts off the UI thread,
/// formatting localized VS Code-style reference labels bound to
/// <see cref="WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId"/>, and optionally merges
/// live LSP <c>textDocument/codeLens</c> results without slowing down local fallback.
/// </summary>
public sealed class WorkspaceReferenceCodeLensProvider : ICodeEditorCodeLensProvider
{
    private const int LspCodeLensTimeoutMs = 400;
    private const int MaxLspCodeLensesToResolve = 40;

    private readonly Func<(string? WorkspaceRoot, IReadOnlyDictionary<string, string>? OpenDocumentsByRealPath)> contextProvider;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<LspCodeLens>>>? lspCodeLensFetcher;
    private readonly Func<string, LspCodeLens, CancellationToken, Task<LspCodeLens?>>? lspCodeLensResolver;
    private readonly Func<int, string>? referenceLabelFormatter;
    private readonly Func<Uri, bool>? shouldYieldToActiveLspCodeLens;

    public WorkspaceReferenceCodeLensProvider(
        Func<(string? WorkspaceRoot, IReadOnlyDictionary<string, string>? OpenDocumentsByRealPath)> contextProvider,
        Func<string, CancellationToken, Task<IReadOnlyList<LspCodeLens>>>? lspCodeLensFetcher = null,
        Func<string, LspCodeLens, CancellationToken, Task<LspCodeLens?>>? lspCodeLensResolver = null,
        Func<int, string>? referenceLabelFormatter = null,
        Func<Uri, bool>? shouldYieldToActiveLspCodeLens = null)
    {
        ArgumentNullException.ThrowIfNull(contextProvider);
        this.contextProvider = contextProvider;
        this.lspCodeLensFetcher = lspCodeLensFetcher;
        this.lspCodeLensResolver = lspCodeLensResolver;
        this.referenceLabelFormatter = referenceLabelFormatter;
        this.shouldYieldToActiveLspCodeLens = shouldYieldToActiveLspCodeLens;
    }

    /// <summary>Raised when peer workspace files change and CodeLens counts should be refreshed.</summary>
    public event Action? Changed;

    /// <summary>Signals attached <see cref="CodeEditor"/> views to recompute CodeLens reference counts.</summary>
    public void NotifyChanged() => Changed?.Invoke();

    public async ValueTask<IReadOnlyList<CodeEditorCodeLens>?> ProvideCodeLensesAsync(
        EditorDocument document,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || document.IsDisposed)
            return null;

        var languageId = document.LanguageId;
        var documentUri = document.Resource;
        bool arcLspHandlesCodeLens = shouldYieldToActiveLspCodeLens?.Invoke(documentUri) == true;
        bool supportsLocal = WorkspaceReferenceCodeLensAnalyzer.IsSupportedLanguage(languageId);
        if (!supportsLocal && (lspCodeLensFetcher is null || arcLspHandlesCodeLens))
            return [];

        // 1. Try active LSP CodeLens FIRST without eagerly snapshotting open documents or scanning 160 disk files.
        // Resume on caller's SynchronizationContext (UI thread) so downstream fallback & Arc CodeLensController stay UI-safe.
        List<CodeEditorCodeLens>? lspDeduped = null;
        HashSet<(int Line, string Title)>? seenLenses = null;
        bool lspProvidedReferenceLens = false;

        if (lspCodeLensFetcher is not null && documentUri.IsFile)
        {
            var lspLenses = await FetchLspCodeLensesBoundedAsync(documentUri.LocalPath, cancellationToken);
            if (cancellationToken.IsCancellationRequested || document.IsDisposed)
                return [];

            if (lspLenses.Count > 0)
            {
                lspDeduped = arcLspHandlesCodeLens ? null : [with(capacity: lspLenses.Count)];
                seenLenses = [with(capacity: lspLenses.Count)];
                for (int i = 0; i < lspLenses.Count; i++)
                {
                    var lens = lspLenses[i];
                    if (lens.Command is not { Title.Length: > 0 } cmd)
                        continue;
                    int line = Math.Max(1, lens.Range.StartLineNumber);
                    if (seenLenses.Add((line, cmd.Title)))
                    {
                        lspDeduped?.Add(lens);
                        if (!lspProvidedReferenceLens && IsReferenceCodeLens(cmd))
                            lspProvidedReferenceLens = true;
                    }
                }

                // When LSP already supplies reference CodeLenses, skip the 160-file local scan completely.
                // When AwA.Arc's native LSP CodeLens provider is already bound on this document, yield []
                // so LSP reference lenses are never rendered twice ("0 个引用 | 0 个引用").
                if (lspProvidedReferenceLens)
                    return arcLspHandlesCodeLens ? [] : (lspDeduped ?? []);
            }
        }

        if (!supportsLocal || cancellationToken.IsCancellationRequested || document.IsDisposed)
            return lspDeduped ?? [];

        // 2. Local reference fallback runs when LSP is unavailable or only returned non-reference action lenses.
        // Skip local heuristic full-document regex/token scans on very large files (>512 KiB or >12,000 lines)
        // so opening and editing huge files never allocates multi-megabyte snapshots or stalls background CPUs
        // (external LSP CodeLens above continues to work at any file size).
        const int MaxLocalAnalysisDocumentChars = 512 * 1024;
        const int MaxLocalAnalysisLineCount = 12_000;
        if (document.Length > MaxLocalAnalysisDocumentChars || document.LineCount > MaxLocalAnalysisLineCount)
            return lspDeduped ?? [];

        var documentText = document.GetText();
        if (string.IsNullOrEmpty(documentText))
            return lspDeduped ?? [];

        var (workspaceRoot, openDocs) = contextProvider();
        var entries = await Task.Run(
            () => WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
                documentText,
                documentUri,
                languageId,
                workspaceRoot,
                openDocs,
                cancellationToken,
                referenceLabelFormatter),
            cancellationToken);

        if (cancellationToken.IsCancellationRequested || entries.Count == 0)
            return lspDeduped ?? [];

        List<CodeEditorCodeLens> merged = lspDeduped is { Count: > 0 }
            ? [with(capacity: lspDeduped.Count + entries.Count), .. lspDeduped]
            : [with(capacity: entries.Count)];
        seenLenses ??= [with(capacity: entries.Count)];
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var decl = entry.Declaration;
            if (!seenLenses.Add((decl.LineNumber, entry.Label)))
                continue;

            var range = new TextRange(decl.LineNumber, decl.StartColumn, decl.LineNumber, decl.EndColumn);
            var command = new CodeEditorCommand(
                Id: WorkspaceReferenceCodeLensAnalyzer.ShowReferencesCommandId,
                Title: entry.Label,
                Arguments: [documentUri.AbsoluteUri, decl.LineNumber, decl.StartColumn, decl.SymbolName]);
            merged.Add(new CodeEditorCodeLens(
                Range: range,
                Command: command,
                Id: $"refs:{decl.Kind}:{decl.SymbolName}:{decl.LineNumber}"));
        }

        return merged;
    }

    private static bool IsReferenceCodeLens(CodeEditorCommand command)
    {
        if (!string.IsNullOrEmpty(command.Id) &&
            command.Id.Contains("reference", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(command.Title) &&
            (command.Title.Contains("reference", StringComparison.OrdinalIgnoreCase) ||
             command.Title.Contains("个引用", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private async Task<IReadOnlyList<CodeEditorCodeLens>> FetchLspCodeLensesBoundedAsync(
        string filePath,
        CancellationToken outerCt)
    {
        if (lspCodeLensFetcher is null || string.IsNullOrWhiteSpace(filePath))
            return [];

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        linkedCts.CancelAfter(LspCodeLensTimeoutMs);
        var ct = linkedCts.Token;

        try
        {
            var rawLenses = await lspCodeLensFetcher(filePath, ct).ConfigureAwait(false);
            if (rawLenses.Count == 0 || ct.IsCancellationRequested)
                return [];

            List<CodeEditorCodeLens> converted = [with(capacity: rawLenses.Count)];
            int resolvedCount = 0;

            for (int i = 0; i < rawLenses.Count; i++)
            {
                if (ct.IsCancellationRequested)
                    break;

                var item = rawLenses[i];
                if (item.Command is null && lspCodeLensResolver is not null && resolvedCount < MaxLspCodeLensesToResolve)
                {
                    resolvedCount++;
                    try
                    {
                        item = await lspCodeLensResolver(filePath, item, ct).ConfigureAwait(false) ?? item;
                    }
                    catch
                    {
                        continue;
                    }
                }

                if (item.Command is not { Title.Length: > 0 } cmd)
                    continue;

                var range = new TextRange(
                    Math.Max(1, item.Range.Start.Line + 1),
                    Math.Max(1, item.Range.Start.Character + 1),
                    Math.Max(1, item.Range.End.Line + 1),
                    Math.Max(1, item.Range.End.Character + 1));

                object?[]? args = null;
                if (cmd.Arguments is { Count: > 0 } jsonArgs)
                {
                    args = new object?[jsonArgs.Count];
                    for (int a = 0; a < jsonArgs.Count; a++)
                        args[a] = jsonArgs[a];
                }

                converted.Add(new CodeEditorCodeLens(
                    Range: range,
                    Command: new CodeEditorCommand(cmd.Command, cmd.Title, args),
                    Id: $"lsp:{range.StartLineNumber}:{i}"));
            }

            return converted;
        }
        catch
        {
            // Never let LSP CodeLens latency or transient server errors degrade local fallback.
            return [];
        }
    }
}
