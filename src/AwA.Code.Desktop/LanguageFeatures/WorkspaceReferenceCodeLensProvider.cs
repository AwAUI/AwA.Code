using System.Globalization;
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
/// and Python files. Emits VS Code Chinese reference CodeLens labels (<c>"{count} 个引用"</c>) and powers
/// <c>awacode.codelens.showReferences</c> when no external LSP references provider is attached.
/// </summary>
internal sealed class WorkspaceReferenceCodeLensAnalyzer
{
    public const string ShowReferencesCommandId = "awacode.codelens.showReferences";

    private const int MaxWorkspaceFilesToScan = 160;
    private const long MaxFileSizeBytes = 256 * 1024;
    private const int MaxDeclarationsPerDocument = 120;

    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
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
    };

    private static readonly HashSet<string> CSharpControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "catch", "finally",
        "using", "lock", "fixed", "checked", "unchecked", "return", "throw", "yield", "await",
        "new", "nameof", "typeof", "sizeof", "default", "when", "where", "try", "goto", "break",
        "continue", "base", "this", "get", "set", "init", "add", "remove", "var", "class",
        "struct", "interface", "record", "enum", "namespace", "delegate", "event", "operator",
        "implicit", "explicit", "true", "false", "null", "is", "as", "in", "out", "ref",
    };

    private static readonly HashSet<string> TypeScriptControlKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "while", "do", "switch", "case", "catch", "finally", "try",
        "return", "throw", "new", "typeof", "instanceof", "void", "delete", "await", "yield",
        "import", "export", "from", "super", "this", "constructor", "function", "class",
        "interface", "type", "enum", "const", "let", "var", "default", "break", "continue",
    };

    private static readonly HashSet<string> CSharpMemberModifiers = new(StringComparer.Ordinal)
    {
        "public", "internal", "protected", "private", "static", "readonly", "const",
        "virtual", "override", "abstract", "sealed", "extern", "unsafe", "async",
        "partial", "new", "required", "volatile", "ref", "file",
    };

    public static bool IsSupportedLanguage(string? languageId) => languageId?.Trim().ToLowerInvariant() switch
    {
        "csharp" or "typescript" or "typescriptreact" or "javascript" or "javascriptreact" or "python" => true,
        _ => false,
    };

    public static string FormatReferenceLabel(int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, count)} 个引用");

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
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(documentText) || !IsSupportedLanguage(languageId))
            return [];

        var declarations = ExtractDeclarations(documentText, languageId, ct);
        if (declarations.Count == 0)
            return [];

        var symbolSet = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < declarations.Count; i++)
            symbolSet.Add(declarations[i].SymbolName);

        var counts = new Dictionary<string, int>(symbolSet.Count, StringComparer.Ordinal);
        foreach (var sym in symbolSet)
            counts[sym] = 0;

        bool isPython = string.Equals(languageId, "python", StringComparison.OrdinalIgnoreCase);

        // Count all identifier occurrences in the current document.
        var docDeclPositions = new HashSet<(int Line, int StartCol)>();
        for (int i = 0; i < declarations.Count; i++)
            docDeclPositions.Add((declarations[i].LineNumber, declarations[i].StartColumn));

        CountOccurrencesInText(documentText, isPython, symbolSet, counts, docDeclPositions, ct);

        // Count occurrences in bounded peer workspace files of compatible extensions.
        var currentPath = documentUri.IsFile ? NormalizePathKey(documentUri.LocalPath) : null;
        var extensions = GetExtensionsForLanguage(languageId);
        var scannedPaths = new HashSet<string>(StringComparer.Ordinal);
        if (currentPath is not null)
            scannedPaths.Add(currentPath);

        if (openDocumentsByRealPath is not null)
        {
            foreach (var (pathKey, text) in openDocumentsByRealPath)
            {
                ct.ThrowIfCancellationRequested();
                if (!scannedPaths.Add(pathKey) || !HasAnyExtension(pathKey, extensions))
                    continue;
                CountOccurrencesInText(text, isPython, symbolSet, counts, excludedPositions: null, ct);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            int filesScanned = 0;
            foreach (var filePath in EnumerateWorkspaceFiles(workspaceRoot!, extensions, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (filesScanned >= MaxWorkspaceFilesToScan)
                    break;

                var pathKey = NormalizePathKey(filePath);
                if (!scannedPaths.Add(pathKey))
                    continue;

                var text = TryReadSmallTextFile(filePath);
                if (text is null)
                    continue;

                filesScanned++;
                CountOccurrencesInText(text, isPython, symbolSet, counts, excludedPositions: null, ct);
            }
        }

        var entries = new ReferenceCodeLensEntry[declarations.Count];
        for (int i = 0; i < declarations.Count; i++)
        {
            var decl = declarations[i];
            int refCount = counts.TryGetValue(decl.SymbolName, out var c) ? Math.Max(0, c) : 0;
            entries[i] = new ReferenceCodeLensEntry(decl, refCount, FormatReferenceLabel(refCount));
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

        bool isPython = string.Equals(languageId, "python", StringComparison.OrdinalIgnoreCase);
        var results = new List<LanguageClientLocation>();
        var scannedPaths = new HashSet<string>(StringComparer.Ordinal);

        CollectLocationsInText(documentText, documentUri, isPython, symbolName, results, ct);
        if (documentUri.IsFile)
            scannedPaths.Add(NormalizePathKey(documentUri.LocalPath));

        var extensions = GetExtensionsForLanguage(languageId);

        if (openDocumentsByRealPath is not null)
        {
            foreach (var (pathKey, (uri, text)) in openDocumentsByRealPath)
            {
                ct.ThrowIfCancellationRequested();
                if (!scannedPaths.Add(pathKey) || !HasAnyExtension(pathKey, extensions))
                    continue;
                CollectLocationsInText(text, uri, isPython, symbolName, results, ct);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            int filesScanned = 0;
            foreach (var filePath in EnumerateWorkspaceFiles(workspaceRoot!, extensions, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (filesScanned >= MaxWorkspaceFilesToScan)
                    break;

                var pathKey = NormalizePathKey(filePath);
                if (!scannedPaths.Add(pathKey))
                    continue;

                var text = TryReadSmallTextFile(filePath);
                if (text is null)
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
        var normalizedLang = languageId.Trim().ToLowerInvariant();
        return normalizedLang switch
        {
            "csharp" => ExtractCSharpDeclarations(text, ct),
            "typescript" or "typescriptreact" or "javascript" or "javascriptreact" => ExtractTypeScriptDeclarations(text, ct),
            "python" => ExtractPythonDeclarations(text, ct),
            _ => [],
        };
    }

    private static IReadOnlyList<CodeLensDeclaration> ExtractCSharpDeclarations(string text, CancellationToken ct)
    {
        var lines = SplitLines(text);
        var decls = new List<CodeLensDeclaration>();
        bool inBlockComment = false;
        int braceDepth = 0;
        var typeScopeStack = new Stack<(int OpenBraceDepth, bool IsInterface)>();

        for (int lineIdx = 0; lineIdx < lines.Length && decls.Count < MaxDeclarationsPerDocument; lineIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var rawLine = lines[lineIdx];
            var codeLine = StripCStyleCommentsAndStrings(rawLine, ref inBlockComment);
            var trimmed = codeLine.Trim();
            int lineNumber = lineIdx + 1;

            int lineBraceDepthBefore = braceDepth;
            bool insideInterface = typeScopeStack.Count > 0 && typeScopeStack.Peek().IsInterface &&
                                   lineBraceDepthBefore == typeScopeStack.Peek().OpenBraceDepth;

            if (trimmed.Length > 0 &&
                !trimmed.StartsWith('#') &&
                !trimmed.StartsWith('['))
            {
                if (TryMatchCSharpTypeDeclaration(codeLine, lineNumber, out var typeDecl, out bool isInterface))
                {
                    decls.Add(typeDecl);
                    // Track scope depth where the type body opens.
                    if (!trimmed.EndsWith(';'))
                    {
                        int openDepth = trimmed.Contains('{') ? lineBraceDepthBefore + 1 : lineBraceDepthBefore + 1;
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
                if (codeLine[c] == '{')
                    braceDepth++;
                else if (codeLine[c] == '}')
                {
                    braceDepth = Math.Max(0, braceDepth - 1);
                    while (typeScopeStack.Count > 0 && braceDepth < typeScopeStack.Peek().OpenBraceDepth)
                        typeScopeStack.Pop();
                }
            }
        }

        return decls;
    }

    private static bool TryMatchCSharpTypeDeclaration(
        string codeLine,
        int lineNumber,
        out CodeLensDeclaration declaration,
        out bool isInterface)
    {
        declaration = null!;
        isInterface = false;
        var tokens = TokenizeLineWords(codeLine);
        if (tokens.Count < 2)
            return false;

        for (int i = 0; i < tokens.Count - 1; i++)
        {
            var tok = tokens[i].Text;
            if (tok is "class" or "interface" or "struct" or "enum" or "record")
            {
                // All preceding tokens must be valid modifiers (or attribute remnants).
                bool allModifiers = true;
                for (int p = 0; p < i; p++)
                {
                    if (!CSharpMemberModifiers.Contains(tokens[p].Text))
                    {
                        allModifiers = false;
                        break;
                    }
                }
                if (!allModifiers)
                    return false;

                int nameIdx = i + 1;
                if (tok == "record" && nameIdx + 1 < tokens.Count &&
                    tokens[nameIdx].Text is "class" or "struct")
                {
                    nameIdx++;
                }

                if (nameIdx < tokens.Count && IsValidIdentifier(tokens[nameIdx].Text) &&
                    !CSharpControlKeywords.Contains(tokens[nameIdx].Text))
                {
                    var nameTok = tokens[nameIdx];
                    isInterface = tok == "interface";
                    declaration = new CodeLensDeclaration(
                        SymbolName: nameTok.Text,
                        LineNumber: lineNumber,
                        StartColumn: nameTok.StartIndex + 1,
                        EndColumn: nameTok.StartIndex + nameTok.Text.Length + 1,
                        Kind: tok);
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryMatchCSharpMemberDeclaration(
        string codeLine,
        string trimmed,
        int lineNumber,
        bool insideInterface,
        out CodeLensDeclaration declaration)
    {
        declaration = null!;

        // 1. Public/internal/protected const or property declarations (matches #图3 `public const string SpecialAssembly = ...`)
        var tokens = TokenizeLineWords(codeLine);
        if (tokens.Count < 2)
            return false;

        bool hasVisibilityModifier = tokens[0].Text is "public" or "internal" or "protected" or "private";

        // Skip statements (assignments, return, throw, var, using, namespace, etc.)
        if (CSharpControlKeywords.Contains(tokens[0].Text) && !hasVisibilityModifier)
            return false;
        if (tokens[0].Text is "namespace" or "using" or "return" or "throw" or "yield" or "await")
            return false;

        // Check for method declaration: identifier immediately followed by '(' (or '<...>(')
        int parenIdx = FindMethodParameterListOpenParen(codeLine);
        if (parenIdx > 0)
        {
            // Must not be a statement call like `Foo();` unless inside interface or abstract/partial/extern.
            bool hasModifier = false;
            bool isAbstractOrPartialOrExtern = false;
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].StartIndex >= parenIdx)
                    break;
                if (CSharpMemberModifiers.Contains(tokens[i].Text))
                {
                    hasModifier = true;
                    if (tokens[i].Text is "abstract" or "partial" or "extern")
                        isAbstractOrPartialOrExtern = true;
                }
            }

            if (hasModifier || insideInterface)
            {
                bool endsWithSemicolon = trimmed.EndsWith(';');
                bool hasArrowOrBody = trimmed.Contains("=>", StringComparison.Ordinal) || trimmed.Contains('{');
                bool isDeclarationLine = !endsWithSemicolon || insideInterface || isAbstractOrPartialOrExtern || hasArrowOrBody;
                // Exclude assignment RHS like `public static readonly Foo Bar = Create();`
                int eqIdx = IndexOfNonArrowEquals(codeLine);
                if (isDeclarationLine && (eqIdx < 0 || eqIdx > parenIdx))
                {
                    if (TryExtractIdentifierBeforeMethodParen(codeLine, parenIdx, out var methodName, out var startIdx) &&
                        !CSharpControlKeywords.Contains(methodName))
                    {
                        declaration = new CodeLensDeclaration(
                            SymbolName: methodName,
                            LineNumber: lineNumber,
                            StartColumn: startIdx + 1,
                            EndColumn: startIdx + methodName.Length + 1,
                            Kind: "method");
                        return true;
                    }
                }
            }
        }

        // Check for public/internal/protected const or property (`public const string X = ...`, `public int Prop { get; }`, `public string Prop => ...`)
        if (tokens[0].Text is "public" or "internal" or "protected")
        {
            bool isConst = false;
            int idx = 0;
            while (idx < tokens.Count && CSharpMemberModifiers.Contains(tokens[idx].Text))
            {
                if (tokens[idx].Text == "const")
                    isConst = true;
                idx++;
            }

            bool isProperty = trimmed.Contains("=>", StringComparison.Ordinal) ||
                              (trimmed.Contains('{') && (trimmed.Contains("get", StringComparison.Ordinal) || trimmed.Contains("set", StringComparison.Ordinal) || trimmed.Contains("init", StringComparison.Ordinal)));

            if (isConst || isProperty)
            {
                // Find the identifier immediately before `=`, `=>`, or `{`.
                int stopPos = FindMemberNameDelimiter(codeLine);
                if (stopPos > 0 && TryExtractLastIdentifierBefore(codeLine, stopPos, out var memberName, out var memberStart) &&
                    !CSharpControlKeywords.Contains(memberName) &&
                    !CSharpMemberModifiers.Contains(memberName))
                {
                    declaration = new CodeLensDeclaration(
                        SymbolName: memberName,
                        LineNumber: lineNumber,
                        StartColumn: memberStart + 1,
                        EndColumn: memberStart + memberName.Length + 1,
                        Kind: isConst ? "constant" : "property");
                    return true;
                }
            }
        }

        return false;
    }

    private static IReadOnlyList<CodeLensDeclaration> ExtractTypeScriptDeclarations(string text, CancellationToken ct)
    {
        var lines = SplitLines(text);
        var decls = new List<CodeLensDeclaration>();
        bool inBlockComment = false;
        int braceDepth = 0;
        var classScopeDepths = new Stack<int>();

        for (int lineIdx = 0; lineIdx < lines.Length && decls.Count < MaxDeclarationsPerDocument; lineIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var rawLine = lines[lineIdx];
            var codeLine = StripCStyleCommentsAndStrings(rawLine, ref inBlockComment);
            var trimmed = codeLine.Trim();
            int lineNumber = lineIdx + 1;

            if (trimmed.Length > 0)
            {
                var tokens = TokenizeLineWords(codeLine);
                if (tokens.Count >= 2)
                {
                    int idx = 0;
                    bool exported = false;
                    while (idx < tokens.Count && tokens[idx].Text is "export" or "default" or "declare" or "abstract" or "async")
                    {
                        if (tokens[idx].Text == "export") exported = true;
                        idx++;
                    }

                    if (idx + 1 < tokens.Count && tokens[idx].Text is "class" or "interface" or "enum" or "type" or "function")
                    {
                        var kind = tokens[idx].Text;
                        var nameTok = tokens[idx + 1];
                        if (IsValidIdentifier(nameTok.Text) && !TypeScriptControlKeywords.Contains(nameTok.Text))
                        {
                            decls.Add(new CodeLensDeclaration(
                                SymbolName: nameTok.Text,
                                LineNumber: lineNumber,
                                StartColumn: nameTok.StartIndex + 1,
                                EndColumn: nameTok.StartIndex + nameTok.Text.Length + 1,
                                Kind: kind));

                            if (kind is "class" or "interface")
                                classScopeDepths.Push(braceDepth + 1);
                        }
                    }
                    else if (exported && idx + 1 < tokens.Count && tokens[idx].Text is "const" or "let" or "var")
                    {
                        var nameTok = tokens[idx + 1];
                        if (IsValidIdentifier(nameTok.Text) && !TypeScriptControlKeywords.Contains(nameTok.Text))
                        {
                            decls.Add(new CodeLensDeclaration(
                                SymbolName: nameTok.Text,
                                LineNumber: lineNumber,
                                StartColumn: nameTok.StartIndex + 1,
                                EndColumn: nameTok.StartIndex + nameTok.Text.Length + 1,
                                Kind: "constant"));
                        }
                    }
                    else if (classScopeDepths.Count > 0 && braceDepth == classScopeDepths.Peek())
                    {
                        // Class / interface method declaration.
                        int parenIdx = FindMethodParameterListOpenParen(codeLine);
                        if (parenIdx > 0 &&
                            TryExtractIdentifierBeforeMethodParen(codeLine, parenIdx, out var methodName, out var startIdx) &&
                            !TypeScriptControlKeywords.Contains(methodName))
                        {
                            decls.Add(new CodeLensDeclaration(
                                SymbolName: methodName,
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
                if (codeLine[c] == '{')
                    braceDepth++;
                else if (codeLine[c] == '}')
                {
                    braceDepth = Math.Max(0, braceDepth - 1);
                    while (classScopeDepths.Count > 0 && braceDepth < classScopeDepths.Peek())
                        classScopeDepths.Pop();
                }
            }
        }

        return decls;
    }

    private static IReadOnlyList<CodeLensDeclaration> ExtractPythonDeclarations(string text, CancellationToken ct)
    {
        var lines = SplitLines(text);
        var decls = new List<CodeLensDeclaration>();

        for (int lineIdx = 0; lineIdx < lines.Length && decls.Count < MaxDeclarationsPerDocument; lineIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var rawLine = lines[lineIdx];
            var stripped = StripPythonComment(rawLine);
            var trimmed = stripped.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('@'))
                continue;

            int lineNumber = lineIdx + 1;
            var tokens = TokenizeLineWords(stripped);
            if (tokens.Count >= 2)
            {
                if (tokens[0].Text == "class" && IsValidIdentifier(tokens[1].Text))
                {
                    var nameTok = tokens[1];
                    decls.Add(new CodeLensDeclaration(
                        nameTok.Text,
                        lineNumber,
                        nameTok.StartIndex + 1,
                        nameTok.StartIndex + nameTok.Text.Length + 1,
                        "class"));
                }
                else if (tokens[0].Text == "def" && IsValidIdentifier(tokens[1].Text))
                {
                    var nameTok = tokens[1];
                    decls.Add(new CodeLensDeclaration(
                        nameTok.Text,
                        lineNumber,
                        nameTok.StartIndex + 1,
                        nameTok.StartIndex + nameTok.Text.Length + 1,
                        "function"));
                }
                else if (tokens.Count >= 3 && tokens[0].Text == "async" && tokens[1].Text == "def" && IsValidIdentifier(tokens[2].Text))
                {
                    var nameTok = tokens[2];
                    decls.Add(new CodeLensDeclaration(
                        nameTok.Text,
                        lineNumber,
                        nameTok.StartIndex + 1,
                        nameTok.StartIndex + nameTok.Text.Length + 1,
                        "function"));
                }
            }
        }

        return decls;
    }

    private static void CountOccurrencesInText(
        string text,
        bool isPython,
        HashSet<string> symbols,
        Dictionary<string, int> counts,
        HashSet<(int Line, int StartCol)>? excludedPositions,
        CancellationToken ct)
    {
        var lines = SplitLines(text);
        bool inBlockComment = false;
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            if ((lineIdx & 63) == 0)
                ct.ThrowIfCancellationRequested();

            var clean = isPython
                ? StripPythonCommentAndStrings(lines[lineIdx])
                : StripCStyleCommentsAndStrings(lines[lineIdx], ref inBlockComment);

            int i = 0;
            while (i < clean.Length)
            {
                if (!IsIdentStart(clean[i]))
                {
                    i++;
                    continue;
                }

                int start = i;
                i++;
                while (i < clean.Length && IsIdentPart(clean[i]))
                    i++;

                var word = clean[start..i];
                if (!symbols.Contains(word))
                    continue;

                if (excludedPositions is not null && excludedPositions.Contains((lineIdx + 1, start + 1)))
                    continue;

                counts[word] = counts[word] + 1;
            }
        }
    }

    private static void CollectLocationsInText(
        string text,
        Uri uri,
        bool isPython,
        string symbolName,
        List<LanguageClientLocation> results,
        CancellationToken ct)
    {
        var lines = SplitLines(text);
        bool inBlockComment = false;
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            if ((lineIdx & 63) == 0)
                ct.ThrowIfCancellationRequested();

            var clean = isPython
                ? StripPythonCommentAndStrings(lines[lineIdx])
                : StripCStyleCommentsAndStrings(lines[lineIdx], ref inBlockComment);

            int i = 0;
            while (i < clean.Length)
            {
                if (!IsIdentStart(clean[i]))
                {
                    i++;
                    continue;
                }

                int start = i;
                i++;
                while (i < clean.Length && IsIdentPart(clean[i]))
                    i++;

                int len = i - start;
                if (len == symbolName.Length &&
                    string.Compare(clean, start, symbolName, 0, len, StringComparison.Ordinal) == 0)
                {
                    int lineNumber = lineIdx + 1;
                    results.Add(new LanguageClientLocation(
                        TargetUri: uri,
                        StartLineNumber: lineNumber,
                        StartColumn: start + 1,
                        EndLineNumber: lineNumber,
                        EndColumn: start + len + 1));
                }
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

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }

            for (int i = 0; i < files.Length; i++)
            {
                if (HasAnyExtension(files[i], extensions))
                    yield return files[i];
            }

            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch { continue; }

            for (int i = 0; i < subdirs.Length; i++)
            {
                var name = Path.GetFileName(subdirs[i]);
                if (!string.IsNullOrEmpty(name) && !IgnoredDirectoryNames.Contains(name))
                    pending.Enqueue(subdirs[i]);
            }
        }
    }

    private static string? TryReadSmallTextFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length > MaxFileSizeBytes)
                return null;
            return File.ReadAllText(filePath, Encoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    private static string[] GetExtensionsForLanguage(string languageId) => languageId.Trim().ToLowerInvariant() switch
    {
        "csharp" => [".cs"],
        "typescript" or "typescriptreact" or "javascript" or "javascriptreact" => [".ts", ".tsx", ".js", ".jsx"],
        "python" => [".py"],
        _ => [],
    };

    private static bool HasAnyExtension(string path, string[] extensions)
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

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string StripCStyleCommentsAndStrings(string line, ref bool inBlockComment)
    {
        var chars = line.ToCharArray();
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
                    for (int j = i; j < chars.Length; j++)
                        chars[j] = ' ';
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

            if (chars[i] is '"' or '\'' or '`')
            {
                quote = chars[i];
                chars[i] = ' ';
                inString = true;
            }
        }

        return new string(chars);
    }

    private static string StripPythonComment(string line)
    {
        bool inString = false;
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inString)
            {
                if (ch == '\\' && i + 1 < line.Length) { i++; continue; }
                if (ch == quote) inString = false;
                continue;
            }
            if (ch is '"' or '\'') { inString = true; quote = ch; continue; }
            if (ch == '#') return line[..i];
        }
        return line;
    }

    private static string StripPythonCommentAndStrings(string line)
    {
        var chars = line.ToCharArray();
        bool inString = false;
        char quote = '\0';
        for (int i = 0; i < chars.Length; i++)
        {
            char ch = chars[i];
            if (inString)
            {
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

            if (ch == '#')
            {
                for (int j = i; j < chars.Length; j++)
                    chars[j] = ' ';
                break;
            }

            if (ch is '"' or '\'')
            {
                inString = true;
                quote = ch;
                chars[i] = ' ';
            }
        }
        return new string(chars);
    }

    private readonly record struct LineWordToken(string Text, int StartIndex);

    private static List<LineWordToken> TokenizeLineWords(string line)
    {
        var list = new List<LineWordToken>();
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
            list.Add(new LineWordToken(line[start..i], start));
        }
        return list;
    }

    private static int FindMethodParameterListOpenParen(string codeLine)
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

    private static int IndexOfNonArrowEquals(string codeLine)
    {
        for (int i = 0; i < codeLine.Length; i++)
        {
            if (codeLine[i] != '=')
                continue;
            bool nextGt = i + 1 < codeLine.Length && codeLine[i + 1] == '>';
            bool nextEq = i + 1 < codeLine.Length && codeLine[i + 1] == '=';
            bool prevSpecial = i > 0 && codeLine[i - 1] is '=' or '!' or '<' or '>';
            if (!nextGt && !nextEq && !prevSpecial)
                return i;
        }
        return -1;
    }

    private static int FindMemberNameDelimiter(string codeLine)
    {
        int eq = IndexOfNonArrowEquals(codeLine);
        int arrow = codeLine.IndexOf("=>", StringComparison.Ordinal);
        int brace = codeLine.IndexOf('{');

        int best = int.MaxValue;
        if (eq >= 0) best = Math.Min(best, eq);
        if (arrow >= 0) best = Math.Min(best, arrow);
        if (brace >= 0) best = Math.Min(best, brace);
        return best == int.MaxValue ? -1 : best;
    }

    private static bool TryExtractIdentifierBeforeMethodParen(
        string codeLine,
        int parenIdx,
        out string name,
        out int startIndex)
    {
        name = string.Empty;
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

    private static bool TryExtractLastIdentifierBefore(
        string codeLine,
        int stopPos,
        out string name,
        out int startIndex)
    {
        name = string.Empty;
        startIndex = -1;
        int pos = stopPos - 1;
        while (pos >= 0 && char.IsWhiteSpace(codeLine[pos]))
            pos--;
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

    private static bool IsValidIdentifier(string s) =>
        s.Length > 0 && IsIdentStart(s[0]);

    private static bool IsIdentStart(char ch) =>
        ch == '_' || char.IsLetter(ch);

    private static bool IsIdentPart(char ch) =>
        ch == '_' || char.IsLetterOrDigit(ch);
}

/// <summary>
/// Live reflection-free <see cref="ICodeEditorCodeLensProvider"/> that scans C#, TypeScript/JavaScript,
/// and Python declarations and computes document + bounded workspace reference counts off the UI thread,
/// formatting VS Code Chinese reference labels (<c>"{count} 个引用"</c>) bound to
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

    public WorkspaceReferenceCodeLensProvider(
        Func<(string? WorkspaceRoot, IReadOnlyDictionary<string, string>? OpenDocumentsByRealPath)> contextProvider,
        Func<string, CancellationToken, Task<IReadOnlyList<LspCodeLens>>>? lspCodeLensFetcher = null,
        Func<string, LspCodeLens, CancellationToken, Task<LspCodeLens?>>? lspCodeLensResolver = null)
    {
        ArgumentNullException.ThrowIfNull(contextProvider);
        this.contextProvider = contextProvider;
        this.lspCodeLensFetcher = lspCodeLensFetcher;
        this.lspCodeLensResolver = lspCodeLensResolver;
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
        bool supportsLocal = WorkspaceReferenceCodeLensAnalyzer.IsSupportedLanguage(languageId);
        if (!supportsLocal && lspCodeLensFetcher is null)
            return [];

        // Capture document & open-workspace snapshot on the caller thread before offloading scanning.
        var documentText = document.GetText();
        if (string.IsNullOrEmpty(documentText))
            return [];

        var (workspaceRoot, openDocs) = contextProvider();

        Task<IReadOnlyList<ReferenceCodeLensEntry>> localTask = supportsLocal
            ? Task.Run(
                () => WorkspaceReferenceCodeLensAnalyzer.AnalyzeDocument(
                    documentText,
                    documentUri,
                    languageId,
                    workspaceRoot,
                    openDocs,
                    cancellationToken),
                cancellationToken)
            : Task.FromResult<IReadOnlyList<ReferenceCodeLensEntry>>([]);

        Task<IReadOnlyList<CodeEditorCodeLens>> lspTask = lspCodeLensFetcher is not null && documentUri.IsFile
            ? FetchLspCodeLensesBoundedAsync(documentUri.LocalPath, cancellationToken)
            : Task.FromResult<IReadOnlyList<CodeEditorCodeLens>>([]);

        // Resume on the caller's SynchronizationContext (UI thread) so downstream Arc CodeLensController
        // never mutates ViewModel / ViewModelEventDispatcher from a thread-pool thread.
        var entries = await localTask;
        var lspLenses = await lspTask;

        if (cancellationToken.IsCancellationRequested)
            return [];

        if (entries.Count == 0 && lspLenses.Count == 0)
            return [];

        var merged = new List<CodeEditorCodeLens>(entries.Count + lspLenses.Count);
        var seenLineTitles = new HashSet<(int Line, string Title)>();
        var lspRefLines = new HashSet<int>();

        for (int i = 0; i < lspLenses.Count; i++)
        {
            var lens = lspLenses[i];
            if (lens.Command is not { Title.Length: > 0 } cmd)
                continue;
            int line = Math.Max(1, lens.Range.StartLineNumber);
            if (!seenLineTitles.Add((line, cmd.Title)))
                continue;
            if (IsReferenceCountLabel(cmd.Title))
                lspRefLines.Add(line);
            merged.Add(lens);
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var decl = entry.Declaration;
            if (lspRefLines.Contains(decl.LineNumber))
                continue;
            if (!seenLineTitles.Add((decl.LineNumber, entry.Label)))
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

            var converted = new List<CodeEditorCodeLens>(rawLenses.Count);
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

    private static bool IsReferenceCountLabel(string title) =>
        title.Contains("引用", StringComparison.Ordinal) ||
        title.Contains("reference", StringComparison.OrdinalIgnoreCase);
}
