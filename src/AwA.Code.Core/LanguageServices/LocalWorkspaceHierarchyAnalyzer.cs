using System.Buffers;
using System.Collections.Frozen;
using System.Text;
using AwA.Code.Core.Localization;

namespace AwA.Code.Core.LanguageServices;

/// <summary>
/// Fast, bounded, comment- and string-literal-aware local workspace analyzer for Call Hierarchy
/// and Type Hierarchy across C#, TypeScript/JavaScript, Python, Go, and Rust.
/// Supports unsaved in-memory editor buffers via optional <c>openDocuments</c> overrides.
/// 100% reflection-free, zero <c>RegexOptions.Compiled</c>, and Native AOT / Trimming safe.
/// </summary>
public static class LocalWorkspaceHierarchyAnalyzer
{
    public const int MaxWorkspaceFiles = 300;
    public const int MaxFileBytes = 512 * 1024;
    private const int MaxGenericArgSpanChars = 64;

    private enum SourceLanguage
    {
        Unknown = 0,
        CSharp,
        TypeScript,
        Python,
        Go,
        Rust,
    }

    private readonly record struct LineSpan(int Start, int Length);

    private sealed record TypeDecl(
        string Name,
        string SymbolKind,
        string FilePath,
        int LineNumber,
        int Column,
        int SelectionEndColumn,
        string? ContainerName,
        string Detail,
        int HeaderStartOffset,
        int BodyStartOffset,
        int BodyEndOffset,
        int BodyStartLine,
        int BodyEndLine,
        List<string> BaseTypes);

    private sealed record ImplBlock(
        string TargetTypeName,
        string? TraitName,
        string FilePath,
        int LineNumber,
        int Column,
        int BodyStartOffset,
        int BodyEndOffset);

    private sealed record CallableDecl(
        string Name,
        string SymbolKind,
        string FilePath,
        int LineNumber,
        int Column,
        int SelectionEndColumn,
        string? ContainerName,
        string Detail,
        int HeaderStartOffset,
        int HeaderEndOffset,
        int BodyStartOffset,
        int BodyEndOffset,
        int BodyStartLine,
        int BodyEndLine);

    private sealed class ParsedSourceFile(
        string filePath,
        string normalizedPathKey,
        SourceLanguage language,
        string rawText,
        string sanitizedText,
        LineSpan[] lines)
    {
        public string FilePath { get; } = filePath;
        public string NormalizedPathKey { get; } = normalizedPathKey;
        public SourceLanguage Language { get; } = language;
        public string RawText { get; } = rawText;
        public string SanitizedText { get; } = sanitizedText;
        public LineSpan[] Lines { get; } = lines;
        public List<TypeDecl> Types { get; } = [];
        public List<ImplBlock> ImplBlocks { get; } = [];
        public List<CallableDecl> Callables { get; } = [];
    }

    private readonly record struct CallOccurrence(
        string CalleeName,
        string? ReceiverName,
        bool IsConstructorNew,
        int Offset,
        int LineNumber,
        int Column);

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly SearchValues<char> NewLineChars = SearchValues.Create("\r\n");
    private static readonly SearchValues<char> BaseListCutChars = SearchValues.Create("<([");
    private static readonly SearchValues<char> HeaderStopChars = SearchValues.Create("{;");

    private static readonly FrozenSet<string> SkippedDirectories = FrozenSet.ToFrozenSet(
        [
            ".git",
            "bin",
            "obj",
            "node_modules",
            ".next",
            "dist",
            "target",
            ".venv",
            "__pycache__",
            ".vs",
            ".idea",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, SourceLanguage> ExtensionToLanguage =
        new Dictionary<string, SourceLanguage>(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = SourceLanguage.CSharp,
            [".ts"] = SourceLanguage.TypeScript,
            [".tsx"] = SourceLanguage.TypeScript,
            [".mts"] = SourceLanguage.TypeScript,
            [".cts"] = SourceLanguage.TypeScript,
            [".js"] = SourceLanguage.TypeScript,
            [".jsx"] = SourceLanguage.TypeScript,
            [".mjs"] = SourceLanguage.TypeScript,
            [".cjs"] = SourceLanguage.TypeScript,
            [".py"] = SourceLanguage.Python,
            [".pyi"] = SourceLanguage.Python,
            [".go"] = SourceLanguage.Go,
            [".rs"] = SourceLanguage.Rust,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> CallKeywords = FrozenSet.ToFrozenSet(
        [
            // Shared / C# / TS / JS / Go / Rust / Python control & expression keywords
            "if", "else", "for", "foreach", "while", "do", "switch", "case", "default",
            "try", "catch", "finally", "throw", "return", "yield", "break", "continue",
            "goto", "lock", "using", "fixed", "checked", "unchecked", "unsafe", "safe",
            "typeof", "sizeof", "nameof", "stackalloc", "await", "async", "new", "delete",
            "void", "in", "out", "ref", "is", "as", "when", "where", "with", "base", "this",
            "super", "import", "export", "from", "class", "interface", "struct", "enum",
            "record", "namespace", "function", "const", "let", "var", "type", "extends",
            "implements", "def", "lambda", "elif", "except", "raise", "assert", "pass",
            "del", "not", "and", "or", "global", "nonlocal", "match", "func", "defer",
            "go", "select", "chan", "range", "package", "fn", "impl", "trait", "mod",
            "pub", "use", "loop", "move", "mut", "crate", "self", "Self", "Some", "None",
            "Ok", "Err", "true", "false", "null", "nil", "undefined", "True", "False",
            "print", "len", "str", "int", "float", "bool", "list", "dict", "set", "tuple",
            "require", "console", "Math", "Object", "Array", "Promise", "String", "Number",
            "Boolean", "Date", "Error", "RegExp", "JSON", "Set", "Map", "Symbol",
            "make", "append", "cap", "close", "copy", "panic", "recover",
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CallKeywordsLookup =
        CallKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpTypeModifiers = FrozenSet.ToFrozenSet(
        [
            "public", "private", "protected", "internal", "static", "abstract", "sealed",
            "partial", "readonly", "ref", "unsafe", "safe", "new", "file", "closed",
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpTypeModifiersLookup =
        CSharpTypeModifiers.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpMethodModifiers = FrozenSet.ToFrozenSet(
        [
            "public", "private", "protected", "internal", "static", "abstract", "sealed",
            "virtual", "override", "extern", "unsafe", "safe", "async", "partial", "new",
            "readonly", "scoped", "required",
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpMethodModifiersLookup =
        CSharpMethodModifiers.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> CSharpNonDeclStarters = FrozenSet.ToFrozenSet(
        [
            "if", "else", "for", "foreach", "while", "do", "switch", "case", "default",
            "catch", "finally", "try", "lock", "using", "fixed", "return", "throw",
            "yield", "await", "checked", "unchecked", "new", "goto", "break", "continue",
            "where", "namespace", "class", "interface", "struct", "enum", "record",
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> CSharpNonDeclStartersLookup =
        CSharpNonDeclStarters.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> TypeScriptModifiers = FrozenSet.ToFrozenSet(
        [
            "export", "default", "declare", "abstract", "public", "private", "protected",
            "static", "readonly", "override", "async", "get", "set", "const",
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> TypeScriptModifiersLookup =
        TypeScriptModifiers.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly FrozenSet<string> TypeKeywords = FrozenSet.ToFrozenSet(
        [
            "void", "int", "uint", "long", "ulong", "short", "ushort", "byte", "sbyte",
            "float", "double", "decimal", "bool", "char", "string", "object", "dynamic",
            "var", "nint", "nuint", "number", "boolean", "any", "unknown", "never",
            "undefined", "null", "None", "str", "self", "this", "super", "true", "false",
            "public", "private", "protected", "internal", "static", "abstract", "sealed",
            "partial", "readonly", "async", "await", "return", "class", "interface",
            "struct", "enum", "record", "trait", "impl", "extends", "implements", "where",
            "new", "const", "let", "function", "def", "func", "fn", "type", "import", "export",
        ],
        StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> TypeKeywordsLookup =
        TypeKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

    // =========================================================================
    // Public API — Call Hierarchy
    // =========================================================================

    /// <summary>
    /// Prepares a Call Hierarchy root item at the caret position in <paramref name="activeFilePath"/>.
    /// Extracts the identifier under the caret (or nearest enclosing method/function declaration)
    /// and resolves its declaration first in the active file, then across workspace files if on a call site.
    /// </summary>
    public static HierarchyItem? PrepareCallHierarchy(
        string workspaceRoot,
        string activeFilePath,
        string activeFileText,
        int lineNumber1Based,
        int column1Based,
        IReadOnlyDictionary<string, string>? openDocuments = null)
    {
        if (string.IsNullOrWhiteSpace(activeFilePath) || activeFileText is null)
            return null;

        var activeLang = DetectLanguage(activeFilePath);
        if (activeLang == SourceLanguage.Unknown)
            return null;

        var files = CollectAndParseWorkspaceFiles(workspaceRoot, activeFilePath, activeFileText, openDocuments);
        var activeKey = NormalizePathKey(activeFilePath);
        var activeFile = FindFileByKey(files, activeKey);
        if (activeFile is null)
            return null;

        int clampedLine = Math.Clamp(lineNumber1Based, 1, Math.Max(1, activeFile.Lines.Length));
        int clampedCol = Math.Max(1, column1Based);

        // 1. Extract identifier under caret (checking caret column and immediately preceding character).
        var word = ExtractIdentifierAt(activeFile, clampedLine, clampedCol);

        // 2. If caret is directly on a callable declaration header line:
        for (int i = 0; i < activeFile.Callables.Count; i++)
        {
            var decl = activeFile.Callables[i];
            if (decl.LineNumber == clampedLine)
            {
                if (word is null || string.Equals(word, decl.Name, StringComparison.Ordinal) || CallKeywordsLookup.Contains(word.AsSpan()))
                    return ToCallHierarchyItem(decl, workspaceRoot);
            }
        }

        // 3. If caret is on a non-keyword identifier, resolve matching callable first in active file, then across workspace.
        if (!string.IsNullOrWhiteSpace(word) && !CallKeywordsLookup.Contains(word.AsSpan()))
        {
            var enclosingContainer = FindEnclosingType(activeFile, clampedLine)?.Name;
            var resolved = ResolveCallableDeclaration(files, activeFile, word, receiverHint: null, enclosingContainer, preferConstructor: false);
            if (resolved is not null)
                return ToCallHierarchyItem(resolved, workspaceRoot);
        }

        // 4. Fallback: nearest enclosing callable containing the caret line.
        var enclosingCallable = FindInnermostEnclosingCallable(activeFile, clampedLine);
        if (enclosingCallable is not null)
            return ToCallHierarchyItem(enclosingCallable, workspaceRoot);

        return null;
    }

    /// <summary>
    /// Scans workspace files for incoming calls to <paramref name="target"/> outside comments and string literals,
    /// attributing each call site to its enclosing method/function declaration and grouping call sites per caller.
    /// </summary>
    public static IReadOnlyList<HierarchyEdge> GetIncomingCalls(
        string workspaceRoot,
        HierarchyItem target,
        IReadOnlyDictionary<string, string>? openDocuments = null)
    {
        if (target is null || string.IsNullOrWhiteSpace(target.Name))
            return [];

        var files = CollectAndParseWorkspaceFiles(workspaceRoot, activeFilePath: null, activeFileText: null, openDocuments);
        if (files.Count == 0)
            return [];

        var targetName = target.Name;
        var targetNameSpan = targetName.AsSpan();
        var targetPathKey = string.IsNullOrWhiteSpace(target.FilePath) ? string.Empty : NormalizePathKey(target.FilePath);

        Dictionary<string, (HierarchyItem Caller, List<HierarchyLocation> Sites)> grouped = [with(StringComparer.Ordinal)];

        for (int f = 0; f < files.Count; f++)
        {
            var file = files[f];
            if (!file.SanitizedText.AsSpan().Contains(targetNameSpan, StringComparison.Ordinal))
                continue;

            bool isTargetFile = targetPathKey.Length > 0 && PathComparer.Equals(file.NormalizedPathKey, targetPathKey);
            var occurrences = ScanCallInvocationsInRange(file, 0, file.SanitizedText.Length, targetNameFilter: targetName);
            if (occurrences.Count == 0)
                continue;

            for (int i = 0; i < occurrences.Count; i++)
            {
                var occ = occurrences[i];

                // Exclude the target's own declaration site.
                if (isTargetFile && occ.LineNumber == target.LineNumber && occ.Column == target.Column)
                    continue;

                // Exclude any callable declaration site itself (e.g., `void TargetName(...)` in another type).
                if (IsCallableDeclarationNamePosition(file, occ.LineNumber, occ.Column, occ.CalleeName))
                    continue;

                // If target is a constructor, only match `new TargetName(` or explicit constructor calls, not unrelated calls.
                if (string.Equals(target.SymbolKind, "constructor", StringComparison.OrdinalIgnoreCase) && !occ.IsConstructorNew)
                {
                    // Allow Python/Rust/Go constructors without `new` keyword.
                    if (file.Language is SourceLanguage.CSharp or SourceLanguage.TypeScript)
                        continue;
                }

                // Attribute call site to innermost enclosing callable.
                var callerDecl = FindEnclosingCallableAtOffset(file, occ.Offset, occ.LineNumber, occ.Column);
                HierarchyItem callerItem;
                if (callerDecl is not null)
                {
                    callerItem = ToCallHierarchyItem(callerDecl, workspaceRoot);
                }
                else
                {
                    // Top-level script or field initializer fallback.
                    var enclosingType = FindEnclosingTypeAtOffset(file, occ.Offset);
                    if (enclosingType is not null)
                    {
                        callerItem = ToTypeHierarchyItem(enclosingType, workspaceRoot);
                    }
                    else
                    {
                        var fileName = Path.GetFileName(file.FilePath);
                        var moduleId = LspHierarchyJsonCodec.BuildStableItemId("module", file.FilePath, 1, 1, fileName);
                        callerItem = new HierarchyItem(
                            Id: moduleId,
                            Name: fileName,
                            Detail: FormatRelativeDetail(workspaceRoot, file.FilePath),
                            SymbolKind: "module",
                            FilePath: file.FilePath,
                            LineNumber: occ.LineNumber,
                            Column: occ.Column,
                            SelectionEndColumn: occ.Column + targetName.Length,
                            ContainerName: null);
                    }
                }

                var site = new HierarchyLocation(occ.LineNumber, occ.Column);
                if (!grouped.TryGetValue(callerItem.Id, out var bucket))
                {
                    bucket = (callerItem, [with(capacity: 2), site]);
                    grouped[callerItem.Id] = bucket;
                }
                else if (!bucket.Sites.Contains(site))
                {
                    bucket.Sites.Add(site);
                }
            }
        }

        if (grouped.Count == 0)
            return [];

        List<HierarchyEdge> edges = [with(capacity: grouped.Count)];
        foreach (var (_, bucket) in grouped)
        {
            bucket.Sites.Sort(static (a, b) =>
            {
                int cmp = a.LineNumber.CompareTo(b.LineNumber);
                return cmp != 0 ? cmp : a.Column.CompareTo(b.Column);
            });
            edges.Add(new HierarchyEdge(bucket.Caller, bucket.Sites, RelationLabel: null));
        }

        SortEdgesDeterministically(edges);
        return edges;
    }

    /// <summary>
    /// Extracts the body of <paramref name="caller"/>, finds all non-keyword function/method invocations
    /// inside that body, resolves each callee's declaration across the workspace, and returns grouped edges.
    /// </summary>
    public static IReadOnlyList<HierarchyEdge> GetOutgoingCalls(
        string workspaceRoot,
        HierarchyItem caller,
        IReadOnlyDictionary<string, string>? openDocuments = null)
    {
        if (caller is null || string.IsNullOrWhiteSpace(caller.Name) || string.IsNullOrWhiteSpace(caller.FilePath))
            return [];

        var files = CollectAndParseWorkspaceFiles(workspaceRoot, activeFilePath: null, activeFileText: null, openDocuments);
        if (files.Count == 0)
            return [];

        var callerPathKey = NormalizePathKey(caller.FilePath);
        var callerFile = FindFileByKey(files, callerPathKey);
        if (callerFile is null)
            return [];

        var callerDecl = FindMatchingCallable(callerFile, caller);
        if (callerDecl is null || callerDecl.BodyEndOffset <= callerDecl.BodyStartOffset)
            return [];

        var occurrences = ScanCallInvocationsInRange(
            callerFile,
            callerDecl.BodyStartOffset,
            callerDecl.BodyEndOffset,
            targetNameFilter: null);

        if (occurrences.Count == 0)
            return [];

        Dictionary<string, (HierarchyItem Callee, List<HierarchyLocation> Sites)> grouped = [with(StringComparer.Ordinal)];

        for (int i = 0; i < occurrences.Count; i++)
        {
            var occ = occurrences[i];

            // Skip nested local function declarations inside the body.
            if (IsCallableDeclarationNamePosition(callerFile, occ.LineNumber, occ.Column, occ.CalleeName))
                continue;

            var calleeDecl = ResolveCallableDeclaration(
                files,
                callerFile,
                occ.CalleeName,
                occ.ReceiverName,
                callerDecl.ContainerName,
                preferConstructor: occ.IsConstructorNew);

            if (calleeDecl is null)
                continue;

            var calleeItem = ToCallHierarchyItem(calleeDecl, workspaceRoot);
            var site = new HierarchyLocation(occ.LineNumber, occ.Column);

            if (!grouped.TryGetValue(calleeItem.Id, out var bucket))
            {
                bucket = (calleeItem, [with(capacity: 2), site]);
                grouped[calleeItem.Id] = bucket;
            }
            else if (!bucket.Sites.Contains(site))
            {
                bucket.Sites.Add(site);
            }
        }

        if (grouped.Count == 0)
            return [];

        List<HierarchyEdge> edges = [with(capacity: grouped.Count)];
        foreach (var (_, bucket) in grouped)
        {
            bucket.Sites.Sort(static (a, b) =>
            {
                int cmp = a.LineNumber.CompareTo(b.LineNumber);
                return cmp != 0 ? cmp : a.Column.CompareTo(b.Column);
            });
            edges.Add(new HierarchyEdge(bucket.Callee, bucket.Sites, RelationLabel: null));
        }

        SortEdgesDeterministically(edges);
        return edges;
    }

    // =========================================================================
    // Public API — Type Hierarchy
    // =========================================================================

    /// <summary>
    /// Prepares a Type Hierarchy root item at the caret position in <paramref name="activeFilePath"/>.
    /// Extracts the type identifier under the caret (or enclosing class/interface/struct/record/trait/enum)
    /// and resolves its declaration across the workspace.
    /// </summary>
    public static HierarchyItem? PrepareTypeHierarchy(
        string workspaceRoot,
        string activeFilePath,
        string activeFileText,
        int lineNumber1Based,
        int column1Based,
        IReadOnlyDictionary<string, string>? openDocuments = null)
    {
        if (string.IsNullOrWhiteSpace(activeFilePath) || activeFileText is null)
            return null;

        var activeLang = DetectLanguage(activeFilePath);
        if (activeLang == SourceLanguage.Unknown)
            return null;

        var files = CollectAndParseWorkspaceFiles(workspaceRoot, activeFilePath, activeFileText, openDocuments);
        var activeKey = NormalizePathKey(activeFilePath);
        var activeFile = FindFileByKey(files, activeKey);
        if (activeFile is null)
            return null;

        int clampedLine = Math.Clamp(lineNumber1Based, 1, Math.Max(1, activeFile.Lines.Length));
        int clampedCol = Math.Max(1, column1Based);

        var word = ExtractIdentifierAt(activeFile, clampedLine, clampedCol);

        // 1. If caret is on a non-keyword type identifier, resolve matching type (active file first, then workspace).
        if (!string.IsNullOrWhiteSpace(word) && !TypeKeywordsLookup.Contains(word.AsSpan()))
        {
            var resolved = ResolveTypeDeclaration(files, activeFile, word);
            if (resolved is not null)
                return ToTypeHierarchyItem(resolved, workspaceRoot);
        }

        // 2. If caret is on a type declaration line (e.g. on keyword `class` or whitespace):
        for (int i = 0; i < activeFile.Types.Count; i++)
        {
            if (activeFile.Types[i].LineNumber == clampedLine)
                return ToTypeHierarchyItem(activeFile.Types[i], workspaceRoot);
        }

        // 3. Fallback: innermost enclosing type declaration containing the caret line.
        var enclosingType = FindEnclosingType(activeFile, clampedLine);
        if (enclosingType is not null)
            return ToTypeHierarchyItem(enclosingType, workspaceRoot);

        return null;
    }

    /// <summary>
    /// Parses base classes, interfaces, and traits for <paramref name="typeItem"/> across workspace declarations
    /// (including C# partial declarations and Rust <c>impl Trait for Type</c> blocks), resolving each base type
    /// across the workspace or returning a synthetic external item whose <c>RelationLabel</c> is the localized
    /// "External base/interface" text (<c>core.misc.hierarchy.*</c>).
    /// </summary>
    public static IReadOnlyList<HierarchyEdge> GetSupertypes(
        string workspaceRoot,
        HierarchyItem typeItem,
        IReadOnlyDictionary<string, string>? openDocuments = null,
        UiLocalizer? localizer = null)
    {
        if (typeItem is null || string.IsNullOrWhiteSpace(typeItem.Name))
            return [];

        // External synthetic types have no workspace declaration to inspect further.
        if (string.IsNullOrWhiteSpace(typeItem.FilePath))
            return [];

        var files = CollectAndParseWorkspaceFiles(workspaceRoot, activeFilePath: null, activeFileText: null, openDocuments);
        if (files.Count == 0)
            return [];

        var targetPathKey = NormalizePathKey(typeItem.FilePath);
        var originFile = FindFileByKey(files, targetPathKey);

        List<(string BaseName, HierarchyLocation DeclLoc)> discoveredBases = [];
        HashSet<string> seenBaseNames = [with(StringComparer.Ordinal)];

        // Collect bases from matching type declarations (supports C# partial classes across files too).
        for (int f = 0; f < files.Count; f++)
        {
            var file = files[f];
            for (int t = 0; t < file.Types.Count; t++)
            {
                var decl = file.Types[t];
                if (!string.Equals(decl.Name, typeItem.Name, StringComparison.Ordinal))
                    continue;

                // If non-partial distinct files have same type name, prefer exact file match unless same container/partial.
                bool exactFile = PathComparer.Equals(file.NormalizedPathKey, targetPathKey);
                if (!exactFile && originFile is not null && FindMatchingType(originFile, typeItem) is not null)
                {
                    // Allow C# partial types in the same workspace to contribute base lists.
                    if (file.Language != SourceLanguage.CSharp ||
                        !file.RawText.AsSpan(file.Lines[decl.LineNumber - 1].Start, file.Lines[decl.LineNumber - 1].Length)
                            .Contains("partial", StringComparison.Ordinal))
                    {
                        continue;
                    }
                }

                var loc = new HierarchyLocation(decl.LineNumber, decl.Column);
                for (int b = 0; b < decl.BaseTypes.Count; b++)
                {
                    var baseName = decl.BaseTypes[b];
                    if (string.Equals(baseName, typeItem.Name, StringComparison.Ordinal))
                        continue;
                    if (seenBaseNames.Add(baseName))
                        discoveredBases.Add((baseName, loc));
                }
            }

            // Collect Rust `impl Trait for TargetType` supertype relations.
            for (int m = 0; m < file.ImplBlocks.Count; m++)
            {
                var impl = file.ImplBlocks[m];
                if (impl.TraitName is { Length: > 0 } traitName
                    && string.Equals(impl.TargetTypeName, typeItem.Name, StringComparison.Ordinal)
                    && !string.Equals(traitName, typeItem.Name, StringComparison.Ordinal)
                    && seenBaseNames.Add(traitName))
                {
                    discoveredBases.Add((traitName, new HierarchyLocation(impl.LineNumber, impl.Column)));
                }
            }
        }

        if (discoveredBases.Count == 0)
            return [];

        List<HierarchyEdge> workspaceEdges = [with(capacity: discoveredBases.Count)];
        List<HierarchyEdge> externalEdges = [];

        for (int i = 0; i < discoveredBases.Count; i++)
        {
            var (baseName, loc) = discoveredBases[i];
            var resolved = ResolveTypeDeclaration(files, originFile, baseName);
            if (resolved is not null)
            {
                var baseItem = ToTypeHierarchyItem(resolved, workspaceRoot);
                var relation = string.Equals(resolved.SymbolKind, "interface", StringComparison.OrdinalIgnoreCase)
                    ? localizer.Text("core.misc.hierarchy.implementsInterface", "Implements")
                    : localizer.Text("core.misc.hierarchy.extendsBaseClass", "Extends");
                workspaceEdges.Add(new HierarchyEdge(baseItem, [loc], RelationLabel: relation));
            }
            else
            {
                var inferredKind = IsLikelyInterfaceName(baseName) ? "interface" : "class";
                var synthetic = new HierarchyItem(
                    Id: $"external:type:{baseName}",
                    Name: baseName,
                    Detail: localizer.Text("core.misc.hierarchy.externalType", "External type"),
                    SymbolKind: inferredKind,
                    FilePath: string.Empty,
                    LineNumber: 1,
                    Column: 1,
                    SelectionEndColumn: 1 + baseName.Length,
                    ContainerName: "External");
                externalEdges.Add(new HierarchyEdge(synthetic, [loc], RelationLabel: localizer.Text("core.misc.hierarchy.externalBase", "External base/interface")));
            }
        }

        SortEdgesDeterministically(workspaceEdges);
        externalEdges.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Target.Name, b.Target.Name));

        if (externalEdges.Count > 0)
            workspaceEdges.AddRange(externalEdges);

        return workspaceEdges;
    }

    /// <summary>
    /// Scans all workspace types whose base-type/interface/trait list contains <paramref name="typeItem"/>'s name
    /// (with generic arguments stripped), returning <see cref="HierarchyEdge"/> entries labeled with the localized "Extends/Implements" text.
    /// </summary>
    public static IReadOnlyList<HierarchyEdge> GetSubtypes(
        string workspaceRoot,
        HierarchyItem typeItem,
        IReadOnlyDictionary<string, string>? openDocuments = null,
        UiLocalizer? localizer = null)
    {
        if (typeItem is null || string.IsNullOrWhiteSpace(typeItem.Name))
            return [];

        var files = CollectAndParseWorkspaceFiles(workspaceRoot, activeFilePath: null, activeFileText: null, openDocuments);
        if (files.Count == 0)
            return [];

        var targetName = typeItem.Name;
        var subtypeRelation = localizer.Text("core.misc.hierarchy.extendsOrImplements", "Extends/Implements");
        Dictionary<string, HierarchyEdge> byDerivedId = [with(StringComparer.Ordinal)];

        for (int f = 0; f < files.Count; f++)
        {
            var file = files[f];
            for (int t = 0; t < file.Types.Count; t++)
            {
                var decl = file.Types[t];
                if (string.Equals(decl.Name, targetName, StringComparison.Ordinal))
                    continue;

                bool inheritsOrImplements = false;
                for (int b = 0; b < decl.BaseTypes.Count; b++)
                {
                    if (string.Equals(decl.BaseTypes[b], targetName, StringComparison.Ordinal))
                    {
                        inheritsOrImplements = true;
                        break;
                    }
                }

                if (!inheritsOrImplements)
                    continue;

                var derivedItem = ToTypeHierarchyItem(decl, workspaceRoot);
                if (!byDerivedId.ContainsKey(derivedItem.Id))
                {
                    var declLoc = new HierarchyLocation(decl.LineNumber, decl.Column);
                    byDerivedId[derivedItem.Id] = new HierarchyEdge(derivedItem, [declLoc], RelationLabel: subtypeRelation);
                }
            }

            // Rust `impl TargetTrait for StructType`
            for (int m = 0; m < file.ImplBlocks.Count; m++)
            {
                var impl = file.ImplBlocks[m];
                if (impl.TraitName is null || !string.Equals(impl.TraitName, targetName, StringComparison.Ordinal))
                    continue;

                if (string.Equals(impl.TargetTypeName, targetName, StringComparison.Ordinal))
                    continue;

                var targetTypeDecl = ResolveTypeDeclaration(files, file, impl.TargetTypeName);
                HierarchyItem derivedItem;
                HierarchyLocation declLoc;
                if (targetTypeDecl is not null)
                {
                    derivedItem = ToTypeHierarchyItem(targetTypeDecl, workspaceRoot);
                    declLoc = new HierarchyLocation(targetTypeDecl.LineNumber, targetTypeDecl.Column);
                }
                else
                {
                    var id = LspHierarchyJsonCodec.BuildStableItemId("struct", file.FilePath, impl.LineNumber, impl.Column, impl.TargetTypeName);
                    derivedItem = new HierarchyItem(
                        Id: id,
                        Name: impl.TargetTypeName,
                        Detail: FormatRelativeDetail(workspaceRoot, file.FilePath),
                        SymbolKind: "struct",
                        FilePath: file.FilePath,
                        LineNumber: impl.LineNumber,
                        Column: impl.Column,
                        SelectionEndColumn: impl.Column + impl.TargetTypeName.Length,
                        ContainerName: null);
                    declLoc = new HierarchyLocation(impl.LineNumber, impl.Column);
                }

                if (!byDerivedId.ContainsKey(derivedItem.Id))
                    byDerivedId[derivedItem.Id] = new HierarchyEdge(derivedItem, [declLoc], RelationLabel: subtypeRelation);
            }
        }

        if (byDerivedId.Count == 0)
            return [];

        List<HierarchyEdge> edges = [with(capacity: byDerivedId.Count), .. byDerivedId.Values];
        SortEdgesDeterministically(edges);
        return edges;
    }

    // =========================================================================
    // Workspace File Discovery & Open-Document Overlay
    // =========================================================================

    private static List<ParsedSourceFile> CollectAndParseWorkspaceFiles(
        string? workspaceRoot,
        string? activeFilePath,
        string? activeFileText,
        IReadOnlyDictionary<string, string>? openDocuments)
    {
        Dictionary<string, (string OriginalPath, string Text)> openOverrides = [with(PathComparer)];

        if (openDocuments is not null)
        {
            foreach (var (rawPath, text) in openDocuments)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || text is null)
                    continue;
                if (DetectLanguage(rawPath) == SourceLanguage.Unknown)
                    continue;
                if (Encoding.UTF8.GetByteCount(text) > MaxFileBytes)
                    continue;

                var fullPath = SafeGetFullPath(rawPath);
                var key = NormalizePathKey(fullPath);
                openOverrides[key] = (fullPath, text);
            }
        }

        if (!string.IsNullOrWhiteSpace(activeFilePath) && activeFileText is not null)
        {
            if (DetectLanguage(activeFilePath) != SourceLanguage.Unknown &&
                Encoding.UTF8.GetByteCount(activeFileText) <= MaxFileBytes)
            {
                var fullActive = SafeGetFullPath(activeFilePath);
                var activeKey = NormalizePathKey(fullActive);
                openOverrides[activeKey] = (fullActive, activeFileText);
            }
        }

        Dictionary<string, (string FilePath, string? OverrideText)> discovered = [with(capacity: 64, PathComparer)];

        // Always include open overrides first so unsaved files are guaranteed within the 300-file cap.
        foreach (var (key, entry) in openOverrides)
        {
            if (discovered.Count >= MaxWorkspaceFiles)
                break;
            discovered[key] = (entry.OriginalPath, entry.Text);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            Queue<string> pendingDirs = new();
            pendingDirs.Enqueue(SafeGetFullPath(workspaceRoot));

            while (pendingDirs.Count > 0 && discovered.Count < MaxWorkspaceFiles)
            {
                var dir = pendingDirs.Dequeue();

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(dir);
                }
                catch
                {
                    subDirs = [];
                }

                if (subDirs.Length > 1)
                    Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < subDirs.Length; i++)
                {
                    var name = Path.GetFileName(subDirs[i]);
                    if (string.IsNullOrEmpty(name) || SkippedDirectories.Contains(name))
                        continue;
                    pendingDirs.Enqueue(subDirs[i]);
                }

                string[] dirFiles;
                try
                {
                    dirFiles = Directory.GetFiles(dir);
                }
                catch
                {
                    continue;
                }

                if (dirFiles.Length > 1)
                    Array.Sort(dirFiles, StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < dirFiles.Length && discovered.Count < MaxWorkspaceFiles; i++)
                {
                    var filePath = dirFiles[i];
                    if (DetectLanguage(filePath) == SourceLanguage.Unknown)
                        continue;

                    var fullPath = SafeGetFullPath(filePath);
                    var key = NormalizePathKey(fullPath);
                    if (discovered.ContainsKey(key))
                        continue;

                    try
                    {
                        var info = new FileInfo(fullPath);
                        if (!info.Exists || info.Length > MaxFileBytes)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    discovered[key] = (fullPath, null);
                }
            }
        }

        List<ParsedSourceFile> parsed = [with(capacity: discovered.Count)];
        foreach (var (key, entry) in discovered)
        {
            var lang = DetectLanguage(entry.FilePath);
            if (lang == SourceLanguage.Unknown)
                continue;

            string? text = entry.OverrideText;
            if (text is null)
            {
                try
                {
                    text = File.ReadAllText(entry.FilePath);
                }
                catch
                {
                    continue;
                }
            }

            parsed.Add(ParseSourceFile(entry.FilePath, key, lang, text));
        }

        parsed.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FilePath, b.FilePath));
        return parsed;
    }

    private static ParsedSourceFile ParseSourceFile(
        string filePath,
        string normalizedPathKey,
        SourceLanguage language,
        string rawText)
    {
        var lines = BuildLineSpans(rawText);
        var sanitized = SanitizeCodePreservingLayout(rawText, language);
        var file = new ParsedSourceFile(filePath, normalizedPathKey, language, rawText, sanitized, lines);

        switch (language)
        {
            case SourceLanguage.CSharp:
                ParseCSharpFile(file);
                break;
            case SourceLanguage.TypeScript:
                ParseTypeScriptFile(file);
                break;
            case SourceLanguage.Python:
                ParsePythonFile(file);
                break;
            case SourceLanguage.Go:
                ParseGoFile(file);
                break;
            case SourceLanguage.Rust:
                ParseRustFile(file);
                break;
        }

        return file;
    }

    // =========================================================================
    // Comment & String-Literal Sanitizer (Preserves Exact Line/Column Offsets)
    // =========================================================================

    private static string SanitizeCodePreservingLayout(string rawText, SourceLanguage language)
    {
        if (rawText.Length == 0)
            return string.Empty;

        var chars = rawText.ToCharArray();
        int len = chars.Length;
        int i = 0;

        while (i < len)
        {
            char c = chars[i];

            if (language == SourceLanguage.Python)
            {
                if (c == '#')
                {
                    BlankToEndOfLine(chars, ref i);
                    continue;
                }

                if (c is '"' or '\'')
                {
                    if (i + 2 < len && chars[i + 1] == c && chars[i + 2] == c)
                    {
                        BlankTripleQuotedString(chars, ref i, c);
                        continue;
                    }

                    BlankQuotedString(chars, ref i, c, allowMultiLine: false, backslashEscapes: true);
                    continue;
                }

                i++;
                continue;
            }

            // C-family line comment `//`
            if (c == '/' && i + 1 < len && chars[i + 1] == '/')
            {
                BlankToEndOfLine(chars, ref i);
                continue;
            }

            // Block comment `/* ... */` (nested for Rust)
            if (c == '/' && i + 1 < len && chars[i + 1] == '*')
            {
                BlankBlockComment(chars, ref i, nested: language == SourceLanguage.Rust);
                continue;
            }

            if (language == SourceLanguage.CSharp)
            {
                // Raw string literals `"""..."""`
                if (c == '"' && i + 2 < len && chars[i + 1] == '"' && chars[i + 2] == '"')
                {
                    BlankCSharpRawString(chars, ref i);
                    continue;
                }

                // Verbatim string `@"..."` (also covers $@"..." and @$"...")
                if (c == '@' && i + 1 < len && chars[i + 1] == '"')
                {
                    chars[i++] = ' ';
                    BlankCSharpVerbatimString(chars, ref i);
                    continue;
                }
                if (c == '@' && i + 2 < len && chars[i + 1] == '$' && chars[i + 2] == '"')
                {
                    chars[i++] = ' ';
                    chars[i++] = ' ';
                    BlankCSharpVerbatimString(chars, ref i);
                    continue;
                }

                if (c is '"' or '\'')
                {
                    BlankQuotedString(chars, ref i, c, allowMultiLine: false, backslashEscapes: true);
                    continue;
                }

                i++;
                continue;
            }

            if (language == SourceLanguage.TypeScript)
            {
                if (c == '`')
                {
                    BlankQuotedString(chars, ref i, '`', allowMultiLine: true, backslashEscapes: true);
                    continue;
                }
                if (c is '"' or '\'')
                {
                    BlankQuotedString(chars, ref i, c, allowMultiLine: false, backslashEscapes: true);
                    continue;
                }

                i++;
                continue;
            }

            if (language == SourceLanguage.Go)
            {
                if (c == '`')
                {
                    BlankQuotedString(chars, ref i, '`', allowMultiLine: true, backslashEscapes: false);
                    continue;
                }
                if (c is '"' or '\'')
                {
                    BlankQuotedString(chars, ref i, c, allowMultiLine: false, backslashEscapes: true);
                    continue;
                }

                i++;
                continue;
            }

            if (language == SourceLanguage.Rust)
            {
                // Rust raw string: r"...", r#"..."#, r##"..."##
                if (c == 'r' && (i == 0 || !IsIdentifierPart(rawText[i - 1])))
                {
                    int probe = i + 1;
                    int hashes = 0;
                    while (probe < len && chars[probe] == '#')
                    {
                        hashes++;
                        probe++;
                    }
                    if (probe < len && chars[probe] == '"')
                    {
                        BlankRustRawString(chars, ref i, hashes);
                        continue;
                    }
                }

                if (c == '"')
                {
                    BlankQuotedString(chars, ref i, '"', allowMultiLine: true, backslashEscapes: true);
                    continue;
                }

                // Rust char literal (not lifetime `'a` or `'static`)
                if (c == '\'' && TryBlankRustCharLiteral(chars, ref i))
                    continue;

                i++;
                continue;
            }

            i++;
        }

        return new string(chars);
    }

    private static void BlankToEndOfLine(char[] chars, ref int i)
    {
        while (i < chars.Length && chars[i] is not ('\r' or '\n'))
            chars[i++] = ' ';
    }

    private static void BlankBlockComment(char[] chars, ref int i, bool nested)
    {
        chars[i++] = ' ';
        chars[i++] = ' ';
        int depth = 1;
        while (i < chars.Length && depth > 0)
        {
            if (nested && chars[i] == '/' && i + 1 < chars.Length && chars[i + 1] == '*')
            {
                chars[i++] = ' ';
                chars[i++] = ' ';
                depth++;
                continue;
            }
            if (chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')
            {
                chars[i++] = ' ';
                chars[i++] = ' ';
                depth--;
                continue;
            }

            if (chars[i] is not ('\r' or '\n'))
                chars[i] = ' ';
            i++;
        }
    }

    private static void BlankQuotedString(char[] chars, ref int i, char quote, bool allowMultiLine, bool backslashEscapes)
    {
        chars[i++] = ' ';
        while (i < chars.Length)
        {
            char c = chars[i];
            if (!allowMultiLine && c is '\r' or '\n')
                break;

            if (backslashEscapes && c == '\\' && i + 1 < chars.Length)
            {
                chars[i++] = ' ';
                if (chars[i] is not ('\r' or '\n'))
                    chars[i] = ' ';
                i++;
                continue;
            }

            if (c == quote)
            {
                chars[i++] = ' ';
                break;
            }

            if (c is not ('\r' or '\n'))
                chars[i] = ' ';
            i++;
        }
    }

    private static void BlankTripleQuotedString(char[] chars, ref int i, char quote)
    {
        chars[i++] = ' ';
        chars[i++] = ' ';
        chars[i++] = ' ';
        while (i < chars.Length)
        {
            if (chars[i] == '\\' && i + 1 < chars.Length)
            {
                chars[i++] = ' ';
                if (chars[i] is not ('\r' or '\n'))
                    chars[i] = ' ';
                i++;
                continue;
            }

            if (chars[i] == quote && i + 2 < chars.Length && chars[i + 1] == quote && chars[i + 2] == quote)
            {
                chars[i++] = ' ';
                chars[i++] = ' ';
                chars[i++] = ' ';
                break;
            }

            if (chars[i] is not ('\r' or '\n'))
                chars[i] = ' ';
            i++;
        }
    }

    private static void BlankCSharpVerbatimString(char[] chars, ref int i)
    {
        if (i >= chars.Length || chars[i] != '"')
            return;

        chars[i++] = ' ';
        while (i < chars.Length)
        {
            if (chars[i] == '"')
            {
                chars[i++] = ' ';
                if (i < chars.Length && chars[i] == '"')
                {
                    chars[i++] = ' ';
                    continue;
                }
                break;
            }

            if (chars[i] is not ('\r' or '\n'))
                chars[i] = ' ';
            i++;
        }
    }

    private static void BlankCSharpRawString(char[] chars, ref int i)
    {
        int quoteCount = 0;
        while (i < chars.Length && chars[i] == '"')
        {
            chars[i++] = ' ';
            quoteCount++;
        }

        while (i < chars.Length)
        {
            if (chars[i] == '"')
            {
                int run = 0;
                while (i + run < chars.Length && chars[i + run] == '"')
                    run++;

                if (run >= quoteCount)
                {
                    for (int k = 0; k < run; k++)
                        chars[i++] = ' ';
                    break;
                }
            }

            if (chars[i] is not ('\r' or '\n'))
                chars[i] = ' ';
            i++;
        }
    }

    private static void BlankRustRawString(char[] chars, ref int i, int hashes)
    {
        // Consume 'r', hashes, and opening '"'
        chars[i++] = ' ';
        for (int h = 0; h < hashes && i < chars.Length; h++)
            chars[i++] = ' ';
        if (i < chars.Length && chars[i] == '"')
            chars[i++] = ' ';

        while (i < chars.Length)
        {
            if (chars[i] == '"')
            {
                bool closes = true;
                for (int h = 0; h < hashes; h++)
                {
                    if (i + 1 + h >= chars.Length || chars[i + 1 + h] != '#')
                    {
                        closes = false;
                        break;
                    }
                }

                if (closes)
                {
                    chars[i++] = ' ';
                    for (int h = 0; h < hashes; h++)
                        chars[i++] = ' ';
                    break;
                }
            }

            if (chars[i] is not ('\r' or '\n'))
                chars[i] = ' ';
            i++;
        }
    }

    private static bool TryBlankRustCharLiteral(char[] chars, ref int i)
    {
        int len = chars.Length;
        if (i + 2 >= len || chars[i] != '\'')
            return false;

        if (chars[i + 1] == '\\')
        {
            int j = i + 2;
            while (j < len && j < i + 12 && chars[j] is not ('\r' or '\n'))
            {
                if (chars[j] == '\'')
                {
                    for (int k = i; k <= j; k++)
                        chars[k] = ' ';
                    i = j + 1;
                    return true;
                }
                j++;
            }
            return false;
        }

        if (chars[i + 1] is not ('\r' or '\n') && chars[i + 2] == '\'')
        {
            chars[i] = ' ';
            chars[i + 1] = ' ';
            chars[i + 2] = ' ';
            i += 3;
            return true;
        }

        return false;
    }

    // =========================================================================
    // Language Parsers — C#
    // =========================================================================

    private static void ParseCSharpFile(ParsedSourceFile file)
    {
        var san = file.SanitizedText.AsSpan();
        var raw = file.RawText.AsSpan();
        var lines = file.Lines;
        string? fileNamespace = null;
        Dictionary<int, int> typeLineInlineBodyStart = [];

        // Pass 1: Discover namespace & all type declarations (class, interface, struct, enum, record).
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var lineSpan = san.Slice(lines[lineIdx].Start, lines[lineIdx].Length);
            var trimmed = lineSpan.Trim();
            if (trimmed.IsEmpty || trimmed[0] == '#' || trimmed[0] == '[')
                continue;

            if (fileNamespace is null && trimmed.StartsWith("namespace ", StringComparison.Ordinal))
            {
                var nsPart = trimmed["namespace ".Length..].Trim();
                int stop = nsPart.IndexOfAny(HeaderStopChars);
                if (stop > 0)
                    nsPart = nsPart[..stop].Trim();
                if (!nsPart.IsEmpty)
                    fileNamespace = nsPart.ToString();
                continue;
            }

            if (TryParseCSharpTypeDecl(file, lineIdx, fileNamespace, out var typeDecl))
            {
                file.Types.Add(typeDecl);
                int inlineStart = -1;
                int lineEnd = lines[lineIdx].Start + lines[lineIdx].Length;
                if (typeDecl.BodyStartOffset >= lines[lineIdx].Start && typeDecl.BodyStartOffset < lineEnd)
                    inlineStart = (typeDecl.BodyStartOffset - lines[lineIdx].Start) + 1;
                typeLineInlineBodyStart[lineIdx] = inlineStart;
            }
        }

        // Resolve nested type containers (inner class inside outer class).
        for (int i = 0; i < file.Types.Count; i++)
        {
            var inner = file.Types[i];
            TypeDecl? parent = FindEnclosingTypeForOffset(file.Types, inner.HeaderStartOffset, excludeIndex: i);
            if (parent is not null)
            {
                file.Types[i] = inner with { ContainerName = parent.Name };
            }
        }

        // Pass 2: Discover C# methods, constructors, and local functions.
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            int startInLine = 0;
            if (typeLineInlineBodyStart.TryGetValue(lineIdx, out int inlineBodyStart))
            {
                if (inlineBodyStart < 0 || inlineBodyStart >= lines[lineIdx].Length)
                    continue;
                startInLine = inlineBodyStart;
            }

            var lineSpan = san.Slice(lines[lineIdx].Start + startInLine, lines[lineIdx].Length - startInLine);
            var trimmed = lineSpan.Trim();
            if (trimmed.IsEmpty || trimmed[0] is '#' or '[' or '{' or '}')
                continue;

            if (TryParseCSharpCallableDecl(file, lineIdx, startInLine, raw, san, out var callable))
            {
                file.Callables.Add(callable);
            }
        }
    }

    private static bool TryParseCSharpTypeDecl(
        ParsedSourceFile file,
        int lineIdx,
        string? fileNamespace,
        out TypeDecl typeDecl)
    {
        typeDecl = null!;
        var san = file.SanitizedText.AsSpan();
        var lineStart = file.Lines[lineIdx].Start;
        var lineSpan = san.Slice(lineStart, file.Lines[lineIdx].Length);
        var trimmed = lineSpan.Trim();

        // Skip generic constraint lines (`where T : class, new()`).
        if (trimmed.StartsWith("where ", StringComparison.Ordinal))
            return false;

        Span<Range> tokenBuf = stackalloc Range[32];
        int tokenCount = TokenizeLeadingHeaderWords(trimmed, tokenBuf);
        if (tokenCount < 2)
            return false;

        int t = 0;
        while (t < tokenCount && CSharpTypeModifiersLookup.Contains(trimmed[tokenBuf[t]]))
            t++;

        if (t >= tokenCount)
            return false;

        var kw = trimmed[tokenBuf[t]];
        string symbolKind;
        int nameTokenIdx;

        if (kw.SequenceEqual("class"))
        {
            symbolKind = "class";
            nameTokenIdx = t + 1;
        }
        else if (kw.SequenceEqual("interface"))
        {
            symbolKind = "interface";
            nameTokenIdx = t + 1;
        }
        else if (kw.SequenceEqual("struct"))
        {
            symbolKind = "struct";
            nameTokenIdx = t + 1;
        }
        else if (kw.SequenceEqual("enum"))
        {
            symbolKind = "enum";
            nameTokenIdx = t + 1;
        }
        else if (kw.SequenceEqual("record"))
        {
            nameTokenIdx = t + 1;
            symbolKind = "class";
            if (nameTokenIdx < tokenCount)
            {
                var next = trimmed[tokenBuf[nameTokenIdx]];
                if (next.SequenceEqual("struct"))
                {
                    symbolKind = "struct";
                    nameTokenIdx++;
                }
                else if (next.SequenceEqual("class"))
                {
                    symbolKind = "class";
                    nameTokenIdx++;
                }
            }
        }
        else
        {
            return false;
        }

        if (nameTokenIdx >= tokenCount)
            return false;

        var nameSpan = StripGenericAndParenSuffix(trimmed[tokenBuf[nameTokenIdx]]);
        if (!IsValidIdentifier(nameSpan))
            return false;

        // Verify the keyword isn't preceded by ':' on this line (e.g. `where T : class`).
        int kwOffsetInTrimmed = tokenBuf[t].Start.Value;
        if (trimmed[..kwOffsetInTrimmed].Contains(':'))
            return false;

        var name = nameSpan.ToString();
        int leadingSpaces = lineSpan.Length - lineSpan.TrimStart().Length;
        int nameOffsetInLine = leadingSpaces + tokenBuf[nameTokenIdx].Start.Value;
        int col1 = nameOffsetInLine + 1;
        int endCol1 = col1 + name.Length;
        int headerStartOffset = lineStart + leadingSpaces;

        // Gather multi-line header up to `{` or `;`.
        int headerEndOffset = FindHeaderTerminatorOffset(san, headerStartOffset, maxChars: 1024, out char terminator);
        var headerSlice = san[headerStartOffset..headerEndOffset];

        var baseTypes = ExtractCSharpBaseTypes(headerSlice, name);

        int bodyStartOffset = headerEndOffset;
        int bodyEndOffset = headerEndOffset;
        int bodyStartLine = lineIdx + 1;
        int bodyEndLine = lineIdx + 1;

        if (terminator == '{' && headerEndOffset < san.Length)
        {
            bodyStartOffset = headerEndOffset;
            int closeBrace = FindMatchingBraceOffset(san, headerEndOffset);
            if (closeBrace > headerEndOffset)
            {
                bodyEndOffset = closeBrace;
                bodyEndLine = GetLineIndexAtOffset(file.Lines, closeBrace) + 1;
            }
        }

        var detail = !string.IsNullOrWhiteSpace(fileNamespace)
            ? fileNamespace
            : Path.GetFileName(file.FilePath);

        typeDecl = new TypeDecl(
            Name: name,
            SymbolKind: symbolKind,
            FilePath: file.FilePath,
            LineNumber: lineIdx + 1,
            Column: col1,
            SelectionEndColumn: endCol1,
            ContainerName: fileNamespace,
            Detail: detail,
            HeaderStartOffset: headerStartOffset,
            BodyStartOffset: bodyStartOffset,
            BodyEndOffset: bodyEndOffset,
            BodyStartLine: bodyStartLine,
            BodyEndLine: bodyEndLine,
            BaseTypes: baseTypes);
        return true;
    }

    private static bool TryParseCSharpCallableDecl(
        ParsedSourceFile file,
        int lineIdx,
        int startInLine,
        ReadOnlySpan<char> raw,
        ReadOnlySpan<char> san,
        out CallableDecl callable)
    {
        callable = null!;
        int lineStart = file.Lines[lineIdx].Start;
        int lineLen = file.Lines[lineIdx].Length;
        var lineSpan = san.Slice(lineStart + startInLine, lineLen - startInLine);
        var trimmedStart = lineSpan.TrimStart();
        if (trimmedStart.IsEmpty)
            return false;

        int leadingIndent = startInLine + (lineSpan.Length - trimmedStart.Length);
        var trimmed = trimmedStart.TrimEnd();
        if (trimmed.IsEmpty)
            return false;

        // Reject lines starting with control keywords or containing '=' before '('.
        if (TryReadLeadingIdentifier(trimmed, out var firstWord) && CSharpNonDeclStartersLookup.Contains(firstWord))
            return false;

        int openParenInTrimmed = FindFirstTopLevelChar(trimmed, '(');
        if (openParenInTrimmed <= 0)
            return false;

        var beforeParen = trimmed[..openParenInTrimmed].TrimEnd();
        if (beforeParen.IsEmpty || beforeParen.Contains('=') || beforeParen.Contains(';'))
            return false;

        // Strip trailing generic method parameter list `<T, U>` before `(`.
        int nameEndInBefore = beforeParen.Length;
        if (beforeParen[^1] == '>')
        {
            int matchingLt = FindMatchingOpenAngleBackward(beforeParen, beforeParen.Length - 1);
            if (matchingLt <= 0)
                return false;
            nameEndInBefore = matchingLt;
            while (nameEndInBefore > 0 && char.IsWhiteSpace(beforeParen[nameEndInBefore - 1]))
                nameEndInBefore--;
        }

        // Read identifier immediately before `(` (or `<...>`).
        int nameStartInBefore = nameEndInBefore;
        while (nameStartInBefore > 0 && IsIdentifierPart(beforeParen[nameStartInBefore - 1]))
            nameStartInBefore--;

        if (nameStartInBefore >= nameEndInBefore)
            return false;

        var nameSpan = beforeParen[nameStartInBefore..nameEndInBefore];
        if (!IsValidIdentifier(nameSpan) || CallKeywordsLookup.Contains(nameSpan))
            return false;

        // Inspect what precedes the method/constructor name.
        var prefix = beforeParen[..nameStartInBefore].TrimEnd();
        // Handle explicit interface implementation `void IWorker.Run()`
        bool isExplicitInterfaceImpl = false;
        if (!prefix.IsEmpty && prefix[^1] == '.')
        {
            // Walk back past `IWorker.`
            int ifaceEnd = prefix.Length - 1;
            int angleDepth = 0;
            while (ifaceEnd > 0)
            {
                char ch = prefix[ifaceEnd - 1];
                if (ch == '>') { angleDepth++; ifaceEnd--; continue; }
                if (ch == '<') { angleDepth = Math.Max(0, angleDepth - 1); ifaceEnd--; continue; }
                if (angleDepth > 0 || IsIdentifierPart(ch) || ch == '.')
                {
                    ifaceEnd--;
                    continue;
                }
                break;
            }
            prefix = prefix[..ifaceEnd].TrimEnd();
            if (prefix.IsEmpty)
                return false;
            isExplicitInterfaceImpl = true;
        }

        int headerStartOffset = lineStart + leadingIndent;
        var enclosingType = FindEnclosingTypeForOffset(file.Types, headerStartOffset, excludeIndex: -1);

        // Distinguish constructor vs method vs non-declaration.
        bool isConstructor = false;
        bool hasAbstractOrInterfaceModifier = false;

        if (prefix.IsEmpty)
        {
            // Could be a constructor without explicit access modifier (e.g. `MyClass(...)`) inside `MyClass`.
            if (enclosingType is not null && nameSpan.SequenceEqual(enclosingType.Name.AsSpan()))
                isConstructor = true;
            else
                return false;
        }
        else
        {
            Span<Range> prefixTokens = stackalloc Range[16];
            int pCount = TokenizeLeadingHeaderWords(prefix, prefixTokens);
            if (pCount == 0)
                return false;

            bool allModifiers = true;
            for (int k = 0; k < pCount; k++)
            {
                var tok = prefix[prefixTokens[k]];
                if (tok.SequenceEqual("abstract") || tok.SequenceEqual("extern") || tok.SequenceEqual("partial"))
                    hasAbstractOrInterfaceModifier = true;
                if (!CSharpMethodModifiersLookup.Contains(tok))
                    allModifiers = false;
            }

            if (allModifiers)
            {
                if (!isExplicitInterfaceImpl && enclosingType is not null && nameSpan.SequenceEqual(enclosingType.Name.AsSpan()))
                    isConstructor = true;
                else
                    return false;
            }
            else
            {
                // Verify prefix doesn't end with an operator or call separator (not a return type).
                char lastPrefixChar = prefix[^1];
                if (!(IsIdentifierPart(lastPrefixChar) || lastPrefixChar is '>' or ']' or '?' or ')' or '*'))
                    return false;

                // Reject statements like `return Foo()`, `new Foo()`, `throw Foo()`, `await Foo()`.
                var firstPrefix = prefix[prefixTokens[0]];
                if (CSharpNonDeclStartersLookup.Contains(firstPrefix))
                    return false;
            }
        }

        // Match `(...)` across potentially multiple lines.
        int openParenOffset = headerStartOffset + openParenInTrimmed;
        int closeParenOffset = FindMatchingParenOffset(san, openParenOffset);
        if (closeParenOffset < 0)
            return false;

        // Scan after `)` for `{`, `=>`, or `;` (skipping `: base(...)`, `: this(...)`, and `where ...`).
        int cursor = closeParenOffset + 1;
        int scanLimit = Math.Min(san.Length, cursor + 512);
        int bodyStartOffset = -1;
        int bodyEndOffset = -1;
        int headerEndOffset = closeParenOffset + 1;

        while (cursor < scanLimit)
        {
            char ch = san[cursor];
            if (char.IsWhiteSpace(ch))
            {
                cursor++;
                continue;
            }

            // Constructor initializer `: base(...)` or `: this(...)`
            if (isConstructor && ch == ':')
            {
                cursor++;
                while (cursor < scanLimit && san[cursor] is not ('{' or ';') && !(san[cursor] == '=' && cursor + 1 < san.Length && san[cursor + 1] == '>'))
                {
                    if (san[cursor] == '(')
                    {
                        int closeInit = FindMatchingParenOffset(san, cursor);
                        if (closeInit < 0) return false;
                        cursor = closeInit + 1;
                        continue;
                    }
                    cursor++;
                }
                continue;
            }

            // Generic constraint `where T : ...`
            if (san[cursor..].StartsWith("where", StringComparison.Ordinal) &&
                (cursor + 5 >= san.Length || !IsIdentifierPart(san[cursor + 5])))
            {
                cursor += 5;
                while (cursor < scanLimit && san[cursor] is not ('{' or ';') && !(san[cursor] == '=' && cursor + 1 < san.Length && san[cursor + 1] == '>'))
                    cursor++;
                continue;
            }

            if (ch == '{')
            {
                headerEndOffset = cursor;
                bodyStartOffset = cursor;
                bodyEndOffset = FindMatchingBraceOffset(san, cursor);
                if (bodyEndOffset < bodyStartOffset)
                    return false;
                break;
            }

            if (ch == '=' && cursor + 1 < san.Length && san[cursor + 1] == '>')
            {
                headerEndOffset = cursor + 2;
                bodyStartOffset = cursor + 2;
                bodyEndOffset = FindStatementEndOffset(san, bodyStartOffset);
                break;
            }

            if (ch == ';')
            {
                bool insideInterface = enclosingType is not null &&
                    string.Equals(enclosingType.SymbolKind, "interface", StringComparison.Ordinal);
                if (!insideInterface && !hasAbstractOrInterfaceModifier)
                    return false;

                headerEndOffset = cursor;
                bodyStartOffset = cursor;
                bodyEndOffset = cursor;
                break;
            }

            // Unexpected token right after parameter list -> not a method declaration.
            return false;
        }

        if (bodyStartOffset < 0)
            return false;

        int nameOffsetInLine = leadingIndent + nameStartInBefore;
        int col1 = nameOffsetInLine + 1;
        var name = nameSpan.ToString();
        int bodyStartLine = GetLineIndexAtOffset(file.Lines, bodyStartOffset) + 1;
        int bodyEndLine = GetLineIndexAtOffset(file.Lines, Math.Max(bodyStartOffset, bodyEndOffset)) + 1;

        var rawLine = raw.Slice(lineStart, lineLen).Trim();
        var signature = CleanSignature(rawLine);

        callable = new CallableDecl(
            Name: name,
            SymbolKind: isConstructor ? "constructor" : (enclosingType is not null ? "method" : "function"),
            FilePath: file.FilePath,
            LineNumber: lineIdx + 1,
            Column: col1,
            SelectionEndColumn: col1 + name.Length,
            ContainerName: enclosingType?.Name,
            Detail: signature,
            HeaderStartOffset: headerStartOffset,
            HeaderEndOffset: headerEndOffset,
            BodyStartOffset: bodyStartOffset,
            BodyEndOffset: bodyEndOffset,
            BodyStartLine: bodyStartLine,
            BodyEndLine: bodyEndLine);
        return true;
    }

    private static List<string> ExtractCSharpBaseTypes(ReadOnlySpan<char> header, string selfName)
    {
        List<string> bases = [];
        int parenDepth = 0;
        int angleDepth = 0;
        int colonIdx = -1;

        for (int i = 0; i < header.Length; i++)
        {
            char c = header[i];
            if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (c == '<') angleDepth++;
            else if (c == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (c == ':' && parenDepth == 0 && angleDepth == 0)
            {
                if (i + 1 < header.Length && header[i + 1] == ':')
                {
                    i++;
                    continue;
                }
                colonIdx = i;
                break;
            }
        }

        if (colonIdx < 0)
            return bases;

        var rest = header[(colonIdx + 1)..];
        int whereIdx = FindWholeWordIndex(rest, "where", 0);
        if (whereIdx >= 0)
            rest = rest[..whereIdx];

        ExtractCommaSeparatedTypeNames(rest, selfName, bases);
        return bases;
    }

    // =========================================================================
    // Language Parsers — TypeScript / JavaScript
    // =========================================================================

    private static void ParseTypeScriptFile(ParsedSourceFile file)
    {
        var san = file.SanitizedText.AsSpan();
        var raw = file.RawText.AsSpan();
        var lines = file.Lines;
        Dictionary<int, int> typeLineInlineBodyStart = [];

        // Pass 1: Types (`class`, `interface`, `enum`, `type`).
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var lineSpan = san.Slice(lines[lineIdx].Start, lines[lineIdx].Length);
            var trimmed = lineSpan.Trim();
            if (trimmed.IsEmpty)
                continue;

            if (TryParseTypeScriptTypeDecl(file, lineIdx, out var typeDecl))
            {
                file.Types.Add(typeDecl);
                int inlineStart = -1;
                int lineEnd = lines[lineIdx].Start + lines[lineIdx].Length;
                if (typeDecl.BodyStartOffset >= lines[lineIdx].Start && typeDecl.BodyStartOffset < lineEnd)
                    inlineStart = (typeDecl.BodyStartOffset - lines[lineIdx].Start) + 1;
                typeLineInlineBodyStart[lineIdx] = inlineStart;
            }
        }

        // Pass 2: Functions, arrow functions, and class/interface methods.
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            int startInLine = 0;
            if (typeLineInlineBodyStart.TryGetValue(lineIdx, out int inlineBodyStart))
            {
                if (inlineBodyStart < 0 || inlineBodyStart >= lines[lineIdx].Length)
                    continue;
                startInLine = inlineBodyStart;
            }

            var lineSpan = san.Slice(lines[lineIdx].Start + startInLine, lines[lineIdx].Length - startInLine);
            var trimmed = lineSpan.Trim();
            if (trimmed.IsEmpty || trimmed[0] is '{' or '}')
                continue;

            if (TryParseTypeScriptCallableDecl(file, lineIdx, startInLine, raw, san, out var callable))
            {
                file.Callables.Add(callable);
            }
        }
    }

    private static bool TryParseTypeScriptTypeDecl(
        ParsedSourceFile file,
        int lineIdx,
        out TypeDecl typeDecl)
    {
        typeDecl = null!;
        var san = file.SanitizedText.AsSpan();
        int lineStart = file.Lines[lineIdx].Start;
        var lineSpan = san.Slice(lineStart, file.Lines[lineIdx].Length);
        var trimmedStart = lineSpan.TrimStart();
        int leadingIndent = lineSpan.Length - trimmedStart.Length;
        var trimmed = trimmedStart.TrimEnd();

        Span<Range> tokenBuf = stackalloc Range[16];
        int tokenCount = TokenizeLeadingHeaderWords(trimmed, tokenBuf);
        if (tokenCount < 2)
            return false;

        int t = 0;
        while (t < tokenCount && TypeScriptModifiersLookup.Contains(trimmed[tokenBuf[t]]))
            t++;

        if (t + 1 >= tokenCount)
            return false;

        var kw = trimmed[tokenBuf[t]];
        string symbolKind;
        if (kw.SequenceEqual("class")) symbolKind = "class";
        else if (kw.SequenceEqual("interface")) symbolKind = "interface";
        else if (kw.SequenceEqual("enum")) symbolKind = "enum";
        else if (kw.SequenceEqual("type")) symbolKind = "type";
        else return false;

        var nameSpan = StripGenericAndParenSuffix(trimmed[tokenBuf[t + 1]]);
        if (!IsValidIdentifier(nameSpan))
            return false;

        var name = nameSpan.ToString();
        int col1 = leadingIndent + tokenBuf[t + 1].Start.Value + 1;
        int headerStartOffset = lineStart + leadingIndent;
        int headerEndOffset = FindHeaderTerminatorOffset(san, headerStartOffset, maxChars: 1024, out char terminator);
        var headerSlice = san[headerStartOffset..headerEndOffset];

        var baseTypes = ExtractTypeScriptBaseTypes(headerSlice, name);

        int bodyStartOffset = headerEndOffset;
        int bodyEndOffset = headerEndOffset;
        int bodyStartLine = lineIdx + 1;
        int bodyEndLine = lineIdx + 1;

        if (terminator == '{' && headerEndOffset < san.Length)
        {
            int closeBrace = FindMatchingBraceOffset(san, headerEndOffset);
            if (closeBrace > headerEndOffset)
            {
                bodyEndOffset = closeBrace;
                bodyEndLine = GetLineIndexAtOffset(file.Lines, closeBrace) + 1;
            }
        }

        typeDecl = new TypeDecl(
            Name: name,
            SymbolKind: symbolKind,
            FilePath: file.FilePath,
            LineNumber: lineIdx + 1,
            Column: col1,
            SelectionEndColumn: col1 + name.Length,
            ContainerName: null,
            Detail: Path.GetFileName(file.FilePath),
            HeaderStartOffset: headerStartOffset,
            BodyStartOffset: bodyStartOffset,
            BodyEndOffset: bodyEndOffset,
            BodyStartLine: bodyStartLine,
            BodyEndLine: bodyEndLine,
            BaseTypes: baseTypes);
        return true;
    }

    private static bool TryParseTypeScriptCallableDecl(
        ParsedSourceFile file,
        int lineIdx,
        int startInLine,
        ReadOnlySpan<char> raw,
        ReadOnlySpan<char> san,
        out CallableDecl callable)
    {
        callable = null!;
        int lineStart = file.Lines[lineIdx].Start;
        int lineLen = file.Lines[lineIdx].Length;
        var lineSpan = san.Slice(lineStart + startInLine, lineLen - startInLine);
        var trimmedStart = lineSpan.TrimStart();
        int leadingIndent = startInLine + (lineSpan.Length - trimmedStart.Length);
        var trimmed = trimmedStart.TrimEnd();
        int headerStartOffset = lineStart + leadingIndent;

        Span<Range> tokenBuf = stackalloc Range[16];
        int tokenCount = TokenizeLeadingHeaderWords(trimmed, tokenBuf);
        if (tokenCount == 0)
            return false;

        int t = 0;
        bool hasAbstractOrDeclare = false;
        while (t < tokenCount && TypeScriptModifiersLookup.Contains(trimmed[tokenBuf[t]]))
        {
            var mod = trimmed[tokenBuf[t]];
            if (mod.SequenceEqual("abstract") || mod.SequenceEqual("declare"))
                hasAbstractOrDeclare = true;
            if (mod.SequenceEqual("const"))
                break; // Keep `const` for arrow function detection below.
            t++;
        }

        if (t >= tokenCount)
            return false;

        var kw = trimmed[tokenBuf[t]];

        // Case 1: `[export] [async] function Name(...) { ... }`
        if (kw.SequenceEqual("function") && t + 1 < tokenCount)
        {
            var nameSpan = StripGenericAndParenSuffix(trimmed[tokenBuf[t + 1]]);
            if (!IsValidIdentifier(nameSpan))
                return false;

            int nameStart = tokenBuf[t + 1].Start.Value;
            int openParenInTrimmed = FindCharFrom(trimmed, '(', nameStart + nameSpan.Length);
            if (openParenInTrimmed < 0)
                return false;

            int closeParenOffset = FindMatchingParenOffset(san, headerStartOffset + openParenInTrimmed);
            if (closeParenOffset < 0)
                return false;

            if (!TryFindTsMethodOrFunctionBody(san, closeParenOffset + 1, allowSemicolon: hasAbstractOrDeclare, out int bodyStart, out int bodyEnd))
                return false;

            var name = nameSpan.ToString();
            int col1 = leadingIndent + nameStart + 1;
            callable = new CallableDecl(
                Name: name,
                SymbolKind: "function",
                FilePath: file.FilePath,
                LineNumber: lineIdx + 1,
                Column: col1,
                SelectionEndColumn: col1 + name.Length,
                ContainerName: FindEnclosingTypeForOffset(file.Types, headerStartOffset, -1)?.Name,
                Detail: CleanSignature(raw.Slice(lineStart, lineLen).Trim()),
                HeaderStartOffset: headerStartOffset,
                HeaderEndOffset: bodyStart,
                BodyStartOffset: bodyStart,
                BodyEndOffset: bodyEnd,
                BodyStartLine: GetLineIndexAtOffset(file.Lines, bodyStart) + 1,
                BodyEndLine: GetLineIndexAtOffset(file.Lines, Math.Max(bodyStart, bodyEnd)) + 1);
            return true;
        }

        // Case 2: `[export] (const|let|var) name = [async] (...) => { ... } | expr` or `= function(...) { ... }`
        if ((kw.SequenceEqual("const") || kw.SequenceEqual("let") || kw.SequenceEqual("var")) && t + 1 < tokenCount)
        {
            var nameSpan = trimmed[tokenBuf[t + 1]];
            if (!IsValidIdentifier(nameSpan) || CallKeywordsLookup.Contains(nameSpan))
                return false;

            int eqIdx = trimmed.IndexOf('=');
            if (eqIdx < 0 || (eqIdx + 1 < trimmed.Length && trimmed[eqIdx + 1] is '=' or '>'))
                return false;

            int arrowIdx = trimmed.IndexOf("=>", StringComparison.Ordinal);
            bool hasFnExpr = FindWholeWordIndex(trimmed[(eqIdx + 1)..], "function", 0) >= 0;
            if (arrowIdx < 0 && !hasFnExpr)
                return false;

            int bodyStart;
            int bodyEnd;
            if (arrowIdx > eqIdx)
            {
                int afterArrow = headerStartOffset + arrowIdx + 2;
                while (afterArrow < san.Length && char.IsWhiteSpace(san[afterArrow]))
                    afterArrow++;

                if (afterArrow < san.Length && san[afterArrow] == '{')
                {
                    bodyStart = afterArrow;
                    bodyEnd = FindMatchingBraceOffset(san, afterArrow);
                    if (bodyEnd < bodyStart)
                        return false;
                }
                else
                {
                    bodyStart = afterArrow;
                    bodyEnd = FindStatementEndOffset(san, bodyStart);
                }
            }
            else
            {
                int openParenInTrimmed = FindCharFrom(trimmed, '(', eqIdx + 1);
                if (openParenInTrimmed < 0)
                    return false;
                int closeParenOffset = FindMatchingParenOffset(san, headerStartOffset + openParenInTrimmed);
                if (closeParenOffset < 0)
                    return false;
                if (!TryFindTsMethodOrFunctionBody(san, closeParenOffset + 1, allowSemicolon: false, out bodyStart, out bodyEnd))
                    return false;
            }

            var name = nameSpan.ToString();
            int col1 = leadingIndent + tokenBuf[t + 1].Start.Value + 1;
            callable = new CallableDecl(
                Name: name,
                SymbolKind: "function",
                FilePath: file.FilePath,
                LineNumber: lineIdx + 1,
                Column: col1,
                SelectionEndColumn: col1 + name.Length,
                ContainerName: FindEnclosingTypeForOffset(file.Types, headerStartOffset, -1)?.Name,
                Detail: CleanSignature(raw.Slice(lineStart, lineLen).Trim()),
                HeaderStartOffset: headerStartOffset,
                HeaderEndOffset: bodyStart,
                BodyStartOffset: bodyStart,
                BodyEndOffset: bodyEnd,
                BodyStartLine: GetLineIndexAtOffset(file.Lines, bodyStart) + 1,
                BodyEndLine: GetLineIndexAtOffset(file.Lines, Math.Max(bodyStart, bodyEnd)) + 1);
            return true;
        }

        // Case 3: Class / interface method directly inside a TypeDecl (not inside another method body).
        var enclosingType = FindEnclosingTypeForOffset(file.Types, headerStartOffset, -1);
        if (enclosingType is null)
            return false;

        // Ensure we're not inside an already-parsed method body (prevents matching calls like `foo(x)`).
        for (int i = file.Callables.Count - 1; i >= 0; i--)
        {
            var existing = file.Callables[i];
            if (headerStartOffset > existing.BodyStartOffset && headerStartOffset < existing.BodyEndOffset)
                return false;
        }

        var methodNameSpan = StripGenericAndParenSuffix(trimmed[tokenBuf[t]]);
        if (methodNameSpan.EndsWith('?'))
            methodNameSpan = methodNameSpan[..^1];

        bool isCtor = methodNameSpan.SequenceEqual("constructor");
        if (!isCtor && (!IsValidIdentifier(methodNameSpan) || CallKeywordsLookup.Contains(methodNameSpan)))
            return false;

        int methodNameStart = tokenBuf[t].Start.Value;
        int afterName = methodNameStart + methodNameSpan.Length;
        while (afterName < trimmed.Length && (char.IsWhiteSpace(trimmed[afterName]) || trimmed[afterName] == '?'))
            afterName++;

        if (afterName < trimmed.Length && trimmed[afterName] == '<')
        {
            int closeAngle = FindMatchingCloseAngleForward(trimmed, afterName);
            if (closeAngle < 0)
                return false;
            afterName = closeAngle + 1;
            while (afterName < trimmed.Length && char.IsWhiteSpace(trimmed[afterName]))
                afterName++;
        }

        if (afterName >= trimmed.Length || trimmed[afterName] != '(')
            return false;

        int mCloseParen = FindMatchingParenOffset(san, headerStartOffset + afterName);
        if (mCloseParen < 0)
            return false;

        bool allowSemi = hasAbstractOrDeclare || string.Equals(enclosingType.SymbolKind, "interface", StringComparison.Ordinal);
        if (!TryFindTsMethodOrFunctionBody(san, mCloseParen + 1, allowSemicolon: allowSemi, out int mBodyStart, out int mBodyEnd))
            return false;

        var methodName = methodNameSpan.ToString();
        int mCol1 = leadingIndent + methodNameStart + 1;
        callable = new CallableDecl(
            Name: methodName,
            SymbolKind: isCtor ? "constructor" : "method",
            FilePath: file.FilePath,
            LineNumber: lineIdx + 1,
            Column: mCol1,
            SelectionEndColumn: mCol1 + methodName.Length,
            ContainerName: enclosingType.Name,
            Detail: CleanSignature(raw.Slice(lineStart, lineLen).Trim()),
            HeaderStartOffset: headerStartOffset,
            HeaderEndOffset: mBodyStart,
            BodyStartOffset: mBodyStart,
            BodyEndOffset: mBodyEnd,
            BodyStartLine: GetLineIndexAtOffset(file.Lines, mBodyStart) + 1,
            BodyEndLine: GetLineIndexAtOffset(file.Lines, Math.Max(mBodyStart, mBodyEnd)) + 1);
        return true;
    }

    private static bool TryFindTsMethodOrFunctionBody(
        ReadOnlySpan<char> san,
        int afterCloseParenOffset,
        bool allowSemicolon,
        out int bodyStartOffset,
        out int bodyEndOffset)
    {
        bodyStartOffset = -1;
        bodyEndOffset = -1;

        int cursor = afterCloseParenOffset;
        int limit = Math.Min(san.Length, cursor + 384);
        int angleDepth = 0;
        int parenDepth = 0;
        int braceTypeDepth = 0;
        bool inReturnType = false;

        while (cursor < limit)
        {
            char c = san[cursor];
            if (char.IsWhiteSpace(c))
            {
                cursor++;
                continue;
            }

            if (c == ':' && angleDepth == 0 && parenDepth == 0 && braceTypeDepth == 0)
            {
                inReturnType = true;
                cursor++;
                continue;
            }

            if (c == '<') { angleDepth++; cursor++; continue; }
            if (c == '>' && angleDepth > 0) { angleDepth--; cursor++; continue; }
            if (c == '(') { parenDepth++; cursor++; continue; }
            if (c == ')' && parenDepth > 0) { parenDepth--; cursor++; continue; }

            if (c == '{' && angleDepth == 0 && parenDepth == 0)
            {
                // Could be inline object return type `{ a: number }` if followed by `{` or `;`?
                // Simple heuristic: if inReturnType and immediately inside type annotation followed by another `{`, track it;
                // otherwise this `{` is the function body!
                int close = FindMatchingBraceOffset(san, cursor);
                if (close < 0)
                    return false;

                if (inReturnType && braceTypeDepth == 0)
                {
                    int probe = close + 1;
                    while (probe < limit && char.IsWhiteSpace(san[probe]))
                        probe++;
                    if (probe < limit && san[probe] == '{')
                    {
                        // The first `{...}` was a TS object return type; skip it and use the real body `{`.
                        cursor = probe;
                        inReturnType = false;
                        continue;
                    }
                }

                bodyStartOffset = cursor;
                bodyEndOffset = close;
                return true;
            }

            if (c == ';' && angleDepth == 0 && parenDepth == 0)
            {
                if (!allowSemicolon)
                    return false;
                bodyStartOffset = cursor;
                bodyEndOffset = cursor;
                return true;
            }

            cursor++;
        }

        return false;
    }

    private static List<string> ExtractTypeScriptBaseTypes(ReadOnlySpan<char> header, string selfName)
    {
        List<string> bases = [];
        int extIdx = FindWholeWordIndex(header, "extends", 0);
        int implIdx = FindWholeWordIndex(header, "implements", 0);

        if (extIdx >= 0)
        {
            int start = extIdx + "extends".Length;
            var extSlice = implIdx > extIdx ? header[start..implIdx] : header[start..];
            ExtractCommaSeparatedTypeNames(extSlice, selfName, bases);
        }

        if (implIdx >= 0)
        {
            int start = implIdx + "implements".Length;
            ExtractCommaSeparatedTypeNames(header[start..], selfName, bases);
        }

        return bases;
    }

    // =========================================================================
    // Language Parsers — Python
    // =========================================================================

    private static void ParsePythonFile(ParsedSourceFile file)
    {
        var san = file.SanitizedText.AsSpan();
        var raw = file.RawText.AsSpan();
        var lines = file.Lines;

        // Pass 1: Python classes.
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var lineSpan = san.Slice(lines[lineIdx].Start, lines[lineIdx].Length);
            var trimmedStart = lineSpan.TrimStart();
            if (!trimmedStart.StartsWith("class ", StringComparison.Ordinal))
                continue;

            var afterClass = trimmedStart["class ".Length..].TrimStart();
            if (!TryReadLeadingIdentifier(afterClass, out var classNameSpan))
                continue;

            int indent = MeasureIndentation(lineSpan);
            int leadingChars = lineSpan.Length - trimmedStart.Length;
            int namePosInTrimmed = trimmedStart.IndexOf(classNameSpan, StringComparison.Ordinal);
            int col1 = leadingChars + Math.Max(0, namePosInTrimmed) + 1;
            var className = classNameSpan.ToString();

            // Parse base classes inside `class Foo(Base1, Base2):`
            List<string> bases = [];
            int openParen = afterClass.IndexOf('(');
            int closeParen = openParen > 0 ? afterClass[(openParen + 1)..].IndexOf(')') : -1;
            if (openParen > 0 && closeParen > 0)
            {
                var baseSlice = afterClass.Slice(openParen + 1, closeParen);
                ExtractPythonBaseTypes(baseSlice, className, bases);
            }

            int bodyEndLineIdx = FindPythonBlockEndLineIndex(lines, san, lineIdx, indent);
            int bodyStartOffset = lines[lineIdx].Start + lines[lineIdx].Length;
            int bodyEndOffset = lines[bodyEndLineIdx].Start + lines[bodyEndLineIdx].Length;

            file.Types.Add(new TypeDecl(
                Name: className,
                SymbolKind: "class",
                FilePath: file.FilePath,
                LineNumber: lineIdx + 1,
                Column: col1,
                SelectionEndColumn: col1 + className.Length,
                ContainerName: null,
                Detail: Path.GetFileName(file.FilePath),
                HeaderStartOffset: lines[lineIdx].Start + leadingChars,
                BodyStartOffset: bodyStartOffset,
                BodyEndOffset: bodyEndOffset,
                BodyStartLine: lineIdx + 1,
                BodyEndLine: bodyEndLineIdx + 1,
                BaseTypes: bases));
        }

        // Pass 2: Python functions & methods (`def` / `async def`).
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var lineSpan = san.Slice(lines[lineIdx].Start, lines[lineIdx].Length);
            var trimmedStart = lineSpan.TrimStart();
            ReadOnlySpan<char> afterDef;
            int defKwOffset;

            if (trimmedStart.StartsWith("async def ", StringComparison.Ordinal))
            {
                defKwOffset = "async def ".Length;
                afterDef = trimmedStart[defKwOffset..].TrimStart();
            }
            else if (trimmedStart.StartsWith("def ", StringComparison.Ordinal))
            {
                defKwOffset = "def ".Length;
                afterDef = trimmedStart[defKwOffset..].TrimStart();
            }
            else
            {
                continue;
            }

            if (!TryReadLeadingIdentifier(afterDef, out var fnNameSpan))
                continue;

            int indent = MeasureIndentation(lineSpan);
            int leadingChars = lineSpan.Length - trimmedStart.Length;
            int headerStartOffset = lines[lineIdx].Start + leadingChars;

            // Find colon terminating the def header (handling multi-line parameter lists).
            int colonOffset = FindPythonDefHeaderColonOffset(san, headerStartOffset);
            if (colonOffset < 0)
                continue;

            int colonLineIdx = GetLineIndexAtOffset(lines, colonOffset);
            int bodyStartOffset = colonOffset + 1;
            int bodyEndLineIdx = FindPythonBlockEndLineIndex(lines, san, colonLineIdx, indent);
            int bodyEndOffset = lines[bodyEndLineIdx].Start + lines[bodyEndLineIdx].Length;

            // Same-line body like `def foo(x): return bar(x)`
            var sameLineTail = san[(colonOffset + 1)..(lines[colonLineIdx].Start + lines[colonLineIdx].Length)].Trim();
            if (!sameLineTail.IsEmpty && bodyEndLineIdx == colonLineIdx)
                bodyEndOffset = lines[colonLineIdx].Start + lines[colonLineIdx].Length;

            var fnName = fnNameSpan.ToString();
            int nameOffsetInTrimmed = defKwOffset + (trimmedStart[defKwOffset..].Length - afterDef.Length);
            int col1 = leadingChars + nameOffsetInTrimmed + 1;
            var enclosingClass = FindEnclosingTypeForOffset(file.Types, headerStartOffset, -1);

            string kind = fnName == "__init__"
                ? "constructor"
                : (enclosingClass is not null ? "method" : "function");

            file.Callables.Add(new CallableDecl(
                Name: fnName,
                SymbolKind: kind,
                FilePath: file.FilePath,
                LineNumber: lineIdx + 1,
                Column: col1,
                SelectionEndColumn: col1 + fnName.Length,
                ContainerName: enclosingClass?.Name,
                Detail: CleanSignature(raw.Slice(lines[lineIdx].Start, lines[lineIdx].Length).Trim()),
                HeaderStartOffset: headerStartOffset,
                HeaderEndOffset: colonOffset + 1,
                BodyStartOffset: bodyStartOffset,
                BodyEndOffset: bodyEndOffset,
                BodyStartLine: colonLineIdx + 1,
                BodyEndLine: bodyEndLineIdx + 1));
        }
    }

    private static void ExtractPythonBaseTypes(ReadOnlySpan<char> baseSlice, string selfName, List<string> target)
    {
        int depth = 0;
        int start = 0;
        for (int i = 0; i <= baseSlice.Length; i++)
        {
            if (i < baseSlice.Length)
            {
                char c = baseSlice[i];
                if (c is '(' or '[') depth++;
                else if (c is ')' or ']') depth = Math.Max(0, depth - 1);
                if (c != ',' || depth > 0)
                    continue;
            }

            var part = baseSlice[start..i].Trim();
            start = i + 1;
            if (part.IsEmpty || part.Contains('='))
                continue;

            int cut = part.IndexOfAny(BaseListCutChars);
            if (cut > 0)
                part = part[..cut].Trim();

            int dot = part.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < part.Length)
                part = part[(dot + 1)..];

            if (IsValidIdentifier(part) && !part.SequenceEqual(selfName.AsSpan()) && !part.SequenceEqual("object"))
            {
                var name = part.ToString();
                if (!target.Contains(name))
                    target.Add(name);
            }
        }
    }

    private static int FindPythonDefHeaderColonOffset(ReadOnlySpan<char> san, int startOffset)
    {
        int parenDepth = 0;
        int bracketDepth = 0;
        int limit = Math.Min(san.Length, startOffset + 1024);
        for (int i = startOffset; i < limit; i++)
        {
            char c = san[i];
            if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (c == '[') bracketDepth++;
            else if (c == ']') bracketDepth = Math.Max(0, bracketDepth - 1);
            else if (c == ':' && parenDepth == 0 && bracketDepth == 0)
                return i;
        }
        return -1;
    }

    private static int FindPythonBlockEndLineIndex(LineSpan[] lines, ReadOnlySpan<char> san, int headerLineIdx, int headerIndent)
    {
        int lastBodyLine = headerLineIdx;
        for (int i = headerLineIdx + 1; i < lines.Length; i++)
        {
            var line = san.Slice(lines[i].Start, lines[i].Length);
            if (line.IsWhiteSpace())
                continue;

            int indent = MeasureIndentation(line);
            if (indent <= headerIndent)
                break;

            lastBodyLine = i;
        }
        return lastBodyLine;
    }

    private static int MeasureIndentation(ReadOnlySpan<char> line)
    {
        int cols = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == ' ') cols++;
            else if (line[i] == '\t') cols += 4;
            else break;
        }
        return cols;
    }

    // =========================================================================
    // Language Parsers — Go
    // =========================================================================

    private static void ParseGoFile(ParsedSourceFile file)
    {
        var san = file.SanitizedText.AsSpan();
        var raw = file.RawText.AsSpan();
        var lines = file.Lines;

        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            int lineStart = lines[lineIdx].Start;
            int lineLen = lines[lineIdx].Length;
            var lineSpan = san.Slice(lineStart, lineLen);
            var trimmedStart = lineSpan.TrimStart();
            int leading = lineSpan.Length - trimmedStart.Length;
            var trimmed = trimmedStart.TrimEnd();
            if (trimmed.IsEmpty)
                continue;

            // `type Name struct { ... }` / `type Name interface { ... }`
            if (trimmed.StartsWith("type ", StringComparison.Ordinal))
            {
                var afterType = trimmed["type ".Length..].TrimStart();
                if (TryReadLeadingIdentifier(afterType, out var typeNameSpan))
                {
                    var afterName = afterType[typeNameSpan.Length..].TrimStart();
                    string kind = afterName.StartsWith("interface", StringComparison.Ordinal)
                        ? "interface"
                        : "struct";
                    var typeName = typeNameSpan.ToString();
                    int col1 = leading + "type ".Length + (trimmed["type ".Length..].Length - afterType.Length) + 1;
                    int headerStart = lineStart + leading;
                    int openBrace = FindCharFrom(san, '{', headerStart);
                    int bodyStart = headerStart;
                    int bodyEnd = lineStart + lineLen;
                    int bodyEndLine = lineIdx + 1;
                    List<string> embeddedBases = [];

                    if (openBrace >= 0 && openBrace < lineStart + lineLen + 16)
                    {
                        int closeBrace = FindMatchingBraceOffset(san, openBrace);
                        if (closeBrace > openBrace)
                        {
                            bodyStart = openBrace;
                            bodyEnd = closeBrace;
                            bodyEndLine = GetLineIndexAtOffset(lines, closeBrace) + 1;

                            // Extract embedded Go types (lines with a single identifier or `*Ident`).
                            for (int bLine = lineIdx + 1; bLine < bodyEndLine - 1; bLine++)
                            {
                                var inner = san.Slice(lines[bLine].Start, lines[bLine].Length).Trim();
                                if (inner.StartsWith('*'))
                                    inner = inner[1..].TrimStart();
                                int dot = inner.LastIndexOf('.');
                                if (dot >= 0 && dot + 1 < inner.Length)
                                    inner = inner[(dot + 1)..];
                                if (IsValidIdentifier(inner) && !inner.SequenceEqual(typeNameSpan) && !TypeKeywordsLookup.Contains(inner))
                                {
                                    var bName = inner.ToString();
                                    if (!embeddedBases.Contains(bName))
                                        embeddedBases.Add(bName);
                                }
                            }
                        }
                    }

                    file.Types.Add(new TypeDecl(
                        Name: typeName,
                        SymbolKind: kind,
                        FilePath: file.FilePath,
                        LineNumber: lineIdx + 1,
                        Column: col1,
                        SelectionEndColumn: col1 + typeName.Length,
                        ContainerName: null,
                        Detail: Path.GetFileName(file.FilePath),
                        HeaderStartOffset: headerStart,
                        BodyStartOffset: bodyStart,
                        BodyEndOffset: bodyEnd,
                        BodyStartLine: lineIdx + 1,
                        BodyEndLine: bodyEndLine,
                        BaseTypes: embeddedBases));
                }
                continue;
            }

            // `func [(recv *Type)] Name(...) ... { ... }`
            if (trimmed.StartsWith("func ", StringComparison.Ordinal))
            {
                int pos = "func ".Length;
                while (pos < trimmed.Length && char.IsWhiteSpace(trimmed[pos]))
                    pos++;

                string? receiverType = null;
                if (pos < trimmed.Length && trimmed[pos] == '(')
                {
                    int closeRecv = FindMatchingParenOffset(trimmed, pos);
                    if (closeRecv < 0)
                        continue;
                    var recvContent = trimmed[(pos + 1)..closeRecv].Trim();
                    receiverType = ExtractGoReceiverTypeName(recvContent);
                    pos = closeRecv + 1;
                    while (pos < trimmed.Length && char.IsWhiteSpace(trimmed[pos]))
                        pos++;
                }

                if (!TryReadLeadingIdentifier(trimmed[pos..], out var fnNameSpan))
                    continue;

                int openBrace = FindHeaderTerminatorOffset(san, lineStart + leading + pos, 512, out char term);
                if (term != '{')
                    continue;

                int closeBrace = FindMatchingBraceOffset(san, openBrace);
                if (closeBrace < openBrace)
                    continue;

                var fnName = fnNameSpan.ToString();
                int col1 = leading + pos + 1;
                file.Callables.Add(new CallableDecl(
                    Name: fnName,
                    SymbolKind: receiverType is not null ? "method" : "function",
                    FilePath: file.FilePath,
                    LineNumber: lineIdx + 1,
                    Column: col1,
                    SelectionEndColumn: col1 + fnName.Length,
                    ContainerName: receiverType,
                    Detail: CleanSignature(raw.Slice(lineStart, lineLen).Trim()),
                    HeaderStartOffset: lineStart + leading,
                    HeaderEndOffset: openBrace,
                    BodyStartOffset: openBrace,
                    BodyEndOffset: closeBrace,
                    BodyStartLine: GetLineIndexAtOffset(lines, openBrace) + 1,
                    BodyEndLine: GetLineIndexAtOffset(lines, closeBrace) + 1));
            }
        }
    }

    private static string? ExtractGoReceiverTypeName(ReadOnlySpan<char> recv)
    {
        if (recv.IsEmpty)
            return null;
        // Take the last whitespace-delimited token, strip `*` and `[T]`
        int lastSpace = recv.LastIndexOfAny(" \t");
        var typePart = lastSpace >= 0 ? recv[(lastSpace + 1)..].Trim() : recv;
        if (typePart.StartsWith('*'))
            typePart = typePart[1..];
        int bracket = typePart.IndexOf('[');
        if (bracket > 0)
            typePart = typePart[..bracket];
        return IsValidIdentifier(typePart) ? typePart.ToString() : null;
    }

    // =========================================================================
    // Language Parsers — Rust
    // =========================================================================

    private static void ParseRustFile(ParsedSourceFile file)
    {
        var san = file.SanitizedText.AsSpan();
        var raw = file.RawText.AsSpan();
        var lines = file.Lines;

        // Pass 1: structs, enums, traits, and impl blocks.
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            int lineStart = lines[lineIdx].Start;
            int lineLen = lines[lineIdx].Length;
            var lineSpan = san.Slice(lineStart, lineLen);
            var trimmedStart = lineSpan.TrimStart();
            int leading = lineSpan.Length - trimmedStart.Length;
            var trimmed = trimmedStart.TrimEnd();
            if (trimmed.IsEmpty)
                continue;

            var rest = StripRustVisibilityPrefix(trimmed, out int visOffset);

            // `impl[<T>] [Trait for] Type { ... }`
            if (rest.StartsWith("impl", StringComparison.Ordinal) &&
                (rest.Length == 4 || !IsIdentifierPart(rest[4])))
            {
                int headerStart = lineStart + leading + visOffset;
                int openBrace = FindHeaderTerminatorOffset(san, headerStart, 512, out char term);
                if (term == '{')
                {
                    int closeBrace = FindMatchingBraceOffset(san, openBrace);
                    if (closeBrace > openBrace)
                    {
                        var implHeader = san[headerStart..openBrace];
                        if (TryParseRustImplHeader(implHeader, out var traitName, out var targetType))
                        {
                            file.ImplBlocks.Add(new ImplBlock(
                                TargetTypeName: targetType,
                                TraitName: traitName,
                                FilePath: file.FilePath,
                                LineNumber: lineIdx + 1,
                                Column: leading + visOffset + 1,
                                BodyStartOffset: openBrace,
                                BodyEndOffset: closeBrace));
                        }
                    }
                }
                continue;
            }

            string? kind = null;
            int kwLen = 0;
            if (rest.StartsWith("struct ", StringComparison.Ordinal)) { kind = "struct"; kwLen = 7; }
            else if (rest.StartsWith("enum ", StringComparison.Ordinal)) { kind = "enum"; kwLen = 5; }
            else if (rest.StartsWith("trait ", StringComparison.Ordinal)) { kind = "interface"; kwLen = 6; }

            if (kind is not null)
            {
                var afterKw = rest[kwLen..].TrimStart();
                if (TryReadLeadingIdentifier(afterKw, out var nameSpan))
                {
                    var name = nameSpan.ToString();
                    int nameOffsetInTrimmed = visOffset + kwLen + (rest[kwLen..].Length - afterKw.Length);
                    int col1 = leading + nameOffsetInTrimmed + 1;
                    int headerStart = lineStart + leading;
                    int headerEnd = FindHeaderTerminatorOffset(san, headerStart, 512, out char term);

                    List<string> bases = [];
                    if (kind == "interface")
                    {
                        ExtractRustTraitSupertraits(san[headerStart..headerEnd], name, bases);
                    }

                    int bodyStart = headerEnd;
                    int bodyEnd = headerEnd;
                    int bodyEndLine = lineIdx + 1;
                    if (term == '{')
                    {
                        int closeBrace = FindMatchingBraceOffset(san, headerEnd);
                        if (closeBrace > headerEnd)
                        {
                            bodyEnd = closeBrace;
                            bodyEndLine = GetLineIndexAtOffset(lines, closeBrace) + 1;
                        }
                    }

                    file.Types.Add(new TypeDecl(
                        Name: name,
                        SymbolKind: kind,
                        FilePath: file.FilePath,
                        LineNumber: lineIdx + 1,
                        Column: col1,
                        SelectionEndColumn: col1 + name.Length,
                        ContainerName: null,
                        Detail: Path.GetFileName(file.FilePath),
                        HeaderStartOffset: headerStart,
                        BodyStartOffset: bodyStart,
                        BodyEndOffset: bodyEnd,
                        BodyStartLine: lineIdx + 1,
                        BodyEndLine: bodyEndLine,
                        BaseTypes: bases));
                }
            }
        }

        // Pass 2: Rust `fn` items & methods.
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            int lineStart = lines[lineIdx].Start;
            int lineLen = lines[lineIdx].Length;
            var lineSpan = san.Slice(lineStart, lineLen);
            var trimmedStart = lineSpan.TrimStart();
            int leading = lineSpan.Length - trimmedStart.Length;
            var trimmed = trimmedStart.TrimEnd();
            if (trimmed.IsEmpty)
                continue;

            int fnIdx = FindWholeWordIndex(trimmed, "fn", 0);
            if (fnIdx < 0)
                continue;

            // Verify only Rust fn modifiers appear before `fn` (no `:` or `=` or `.`).
            var beforeFn = trimmed[..fnIdx].Trim();
            if (beforeFn.Contains('=') || beforeFn.Contains(';') || beforeFn.Contains('.'))
                continue;

            var afterFn = trimmed[(fnIdx + 2)..].TrimStart();
            if (!TryReadLeadingIdentifier(afterFn, out var fnNameSpan))
                continue;

            int headerStart = lineStart + leading;
            int bodyEndOrOpen = FindHeaderTerminatorOffset(san, headerStart + fnIdx, 512, out char term);
            int bodyStart;
            int bodyEnd;

            if (term == '{')
            {
                bodyStart = bodyEndOrOpen;
                bodyEnd = FindMatchingBraceOffset(san, bodyEndOrOpen);
                if (bodyEnd < bodyStart)
                    continue;
            }
            else if (term == ';')
            {
                // Trait method declaration without default body.
                bodyStart = bodyEndOrOpen;
                bodyEnd = bodyEndOrOpen;
            }
            else
            {
                continue;
            }

            string? container = FindEnclosingRustImplOrTrait(file, headerStart);
            var fnName = fnNameSpan.ToString();
            int nameOffsetInTrimmed = fnIdx + 2 + (trimmed[(fnIdx + 2)..].Length - afterFn.Length);
            int col1 = leading + nameOffsetInTrimmed + 1;

            file.Callables.Add(new CallableDecl(
                Name: fnName,
                SymbolKind: container is not null ? "method" : "function",
                FilePath: file.FilePath,
                LineNumber: lineIdx + 1,
                Column: col1,
                SelectionEndColumn: col1 + fnName.Length,
                ContainerName: container,
                Detail: CleanSignature(raw.Slice(lineStart, lineLen).Trim()),
                HeaderStartOffset: headerStart,
                HeaderEndOffset: bodyStart,
                BodyStartOffset: bodyStart,
                BodyEndOffset: bodyEnd,
                BodyStartLine: GetLineIndexAtOffset(lines, bodyStart) + 1,
                BodyEndLine: GetLineIndexAtOffset(lines, Math.Max(bodyStart, bodyEnd)) + 1));
        }
    }

    private static ReadOnlySpan<char> StripRustVisibilityPrefix(ReadOnlySpan<char> trimmed, out int offset)
    {
        offset = 0;
        if (!trimmed.StartsWith("pub", StringComparison.Ordinal))
            return trimmed;

        if (trimmed.Length == 3)
            return trimmed;

        if (trimmed[3] == '(')
        {
            int close = FindMatchingParenOffset(trimmed, 3);
            if (close > 3)
            {
                int next = close + 1;
                while (next < trimmed.Length && char.IsWhiteSpace(trimmed[next]))
                    next++;
                offset = next;
                return trimmed[next..];
            }
        }
        else if (char.IsWhiteSpace(trimmed[3]))
        {
            int next = 3;
            while (next < trimmed.Length && char.IsWhiteSpace(trimmed[next]))
                next++;
            offset = next;
            return trimmed[next..];
        }

        return trimmed;
    }

    private static bool TryParseRustImplHeader(
        ReadOnlySpan<char> header,
        out string? traitName,
        out string targetTypeName)
    {
        traitName = null;
        targetTypeName = string.Empty;

        var body = header.Trim();
        if (!body.StartsWith("impl", StringComparison.Ordinal))
            return false;

        body = body[4..].TrimStart();
        if (body.StartsWith('<'))
        {
            int closeAngle = FindMatchingCloseAngleForward(body, 0);
            if (closeAngle > 0)
                body = body[(closeAngle + 1)..].TrimStart();
        }

        int whereIdx = FindWholeWordIndex(body, "where", 0);
        if (whereIdx >= 0)
            body = body[..whereIdx].Trim();

        int forIdx = FindWholeWordIndex(body, "for", 0);
        if (forIdx > 0)
        {
            var rawTrait = CleanSimpleTypeName(body[..forIdx].Trim());
            var rawTarget = CleanSimpleTypeName(body[(forIdx + 3)..].Trim());
            if (!IsValidIdentifier(rawTarget))
                return false;
            traitName = IsValidIdentifier(rawTrait) ? rawTrait.ToString() : null;
            targetTypeName = rawTarget.ToString();
            return true;
        }

        var directTarget = CleanSimpleTypeName(body);
        if (!IsValidIdentifier(directTarget))
            return false;

        targetTypeName = directTarget.ToString();
        return true;
    }

    private static void ExtractRustTraitSupertraits(ReadOnlySpan<char> header, string selfName, List<string> bases)
    {
        int angleDepth = 0;
        int colonIdx = -1;
        for (int i = 0; i < header.Length; i++)
        {
            char c = header[i];
            if (c == '<') angleDepth++;
            else if (c == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (c == ':' && angleDepth == 0)
            {
                if (i + 1 < header.Length && header[i + 1] == ':') { i++; continue; }
                colonIdx = i;
                break;
            }
        }

        if (colonIdx < 0)
            return;

        var rest = header[(colonIdx + 1)..];
        int whereIdx = FindWholeWordIndex(rest, "where", 0);
        if (whereIdx >= 0)
            rest = rest[..whereIdx];

        int depth = 0;
        int start = 0;
        for (int i = 0; i <= rest.Length; i++)
        {
            if (i < rest.Length)
            {
                char c = rest[i];
                if (c is '<' or '(') depth++;
                else if (c is '>' or ')') depth = Math.Max(0, depth - 1);
                if (c != '+' || depth > 0)
                    continue;
            }

            var part = CleanSimpleTypeName(rest[start..i].Trim());
            start = i + 1;
            if (IsValidIdentifier(part) && !part.SequenceEqual(selfName.AsSpan()))
            {
                var name = part.ToString();
                if (!bases.Contains(name))
                    bases.Add(name);
            }
        }
    }

    private static string? FindEnclosingRustImplOrTrait(ParsedSourceFile file, int offset)
    {
        for (int i = 0; i < file.ImplBlocks.Count; i++)
        {
            var impl = file.ImplBlocks[i];
            if (offset > impl.BodyStartOffset && offset < impl.BodyEndOffset)
                return impl.TargetTypeName;
        }

        var enclosingType = FindEnclosingTypeForOffset(file.Types, offset, -1);
        return enclosingType?.Name;
    }

    // =========================================================================
    // Call Invocation Scanner (Comment/String-Free Sanitized Buffer)
    // =========================================================================

    private static List<CallOccurrence> ScanCallInvocationsInRange(
        ParsedSourceFile file,
        int startOffset,
        int endOffset,
        string? targetNameFilter)
    {
        var san = file.SanitizedText.AsSpan();
        int clampedStart = Math.Clamp(startOffset, 0, san.Length);
        int clampedEnd = Math.Clamp(endOffset, clampedStart, san.Length);
        if (clampedEnd <= clampedStart)
            return [];

        List<CallOccurrence> results = [];
        ReadOnlySpan<char> filterSpan = targetNameFilter is not null ? targetNameFilter.AsSpan() : default;
        int i = clampedStart;

        while (i < clampedEnd)
        {
            char c = san[i];
            if (!IsIdentifierStart(c))
            {
                i++;
                continue;
            }

            int identStart = i;
            i++;
            while (i < clampedEnd && IsIdentifierPart(san[i]))
                i++;

            var identSpan = san[identStart..i];

            if (!filterSpan.IsEmpty)
            {
                if (!identSpan.SequenceEqual(filterSpan))
                    continue;
            }
            else if (CallKeywordsLookup.Contains(identSpan))
            {
                continue;
            }

            // Look ahead past optional whitespace & optional generic `<...>` (<= 64 chars) for `(`.
            int probe = i;
            while (probe < clampedEnd && char.IsWhiteSpace(san[probe]))
                probe++;

            if (probe < clampedEnd && san[probe] == '<')
            {
                int closeAngle = TryMatchCallGenericArgs(san, probe, clampedEnd);
                if (closeAngle > probe)
                {
                    probe = closeAngle + 1;
                    while (probe < clampedEnd && char.IsWhiteSpace(san[probe]))
                        probe++;
                }
            }

            if (probe >= clampedEnd || san[probe] != '(')
                continue;

            // Check preceding context (`new `, `receiver.`, `Type::`).
            var (receiverName, isNew) = ExtractCallPrecedingContext(san, identStart);
            var (line1, col1) = GetLineAndColumn(file.Lines, identStart);

            results.Add(new CallOccurrence(
                CalleeName: targetNameFilter ?? identSpan.ToString(),
                ReceiverName: receiverName,
                IsConstructorNew: isNew,
                Offset: identStart,
                LineNumber: line1,
                Column: col1));
        }

        return results;
    }

    private static int TryMatchCallGenericArgs(ReadOnlySpan<char> san, int openAngleIdx, int maxEnd)
    {
        int limit = Math.Min(maxEnd, openAngleIdx + MaxGenericArgSpanChars + 2);
        int depth = 0;
        for (int i = openAngleIdx; i < limit; i++)
        {
            char c = san[i];
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
            else if (c is ';' or '{' or '}' or '\r' or '\n' or '=')
            {
                return -1;
            }
        }
        return -1;
    }

    private static (string? ReceiverName, bool IsNew) ExtractCallPrecedingContext(ReadOnlySpan<char> san, int identStart)
    {
        int p = identStart - 1;
        while (p >= 0 && char.IsWhiteSpace(san[p]))
            p--;

        if (p < 0)
            return (null, false);

        // Check `new Foo(...)`
        if (p >= 2 && san[(p - 2)..(p + 1)].SequenceEqual("new") &&
            (p == 2 || !IsIdentifierPart(san[p - 3])))
        {
            return (null, true);
        }

        // Check `receiver.Foo(...)`, `receiver?.Foo(...)`, `Type::Foo(...)`
        if (san[p] == '.')
        {
            p--;
            if (p >= 0 && san[p] == '?')
                p--;
            while (p >= 0 && char.IsWhiteSpace(san[p]))
                p--;
            if (p >= 0 && IsIdentifierPart(san[p]))
            {
                int rEnd = p + 1;
                while (p >= 0 && IsIdentifierPart(san[p]))
                    p--;
                return (san[(p + 1)..rEnd].ToString(), false);
            }
            return (null, false);
        }

        if (p >= 1 && san[p] == ':' && san[p - 1] == ':')
        {
            p -= 2;
            while (p >= 0 && char.IsWhiteSpace(san[p]))
                p--;
            if (p >= 0 && IsIdentifierPart(san[p]))
            {
                int rEnd = p + 1;
                while (p >= 0 && IsIdentifierPart(san[p]))
                    p--;
                return (san[(p + 1)..rEnd].ToString(), false);
            }
        }

        return (null, false);
    }

    // =========================================================================
    // Symbol Resolution & Disambiguation Helpers
    // =========================================================================

    private static CallableDecl? ResolveCallableDeclaration(
        List<ParsedSourceFile> files,
        ParsedSourceFile originFile,
        string name,
        string? receiverHint,
        string? enclosingContainer,
        bool preferConstructor)
    {
        CallableDecl? best = null;
        int bestScore = int.MinValue;

        string? inferredReceiverType = null;
        if (!string.IsNullOrWhiteSpace(receiverHint)
            && !string.Equals(receiverHint, "this", StringComparison.Ordinal)
            && !string.Equals(receiverHint, "self", StringComparison.Ordinal)
            && !string.Equals(receiverHint, "base", StringComparison.Ordinal))
        {
            inferredReceiverType = TryInferLocalReceiverTypeName(originFile.SanitizedText, receiverHint);
        }

        for (int f = 0; f < files.Count; f++)
        {
            var file = files[f];
            bool sameFile = ReferenceEquals(file, originFile);

            for (int c = 0; c < file.Callables.Count; c++)
            {
                var cand = file.Callables[c];
                if (!string.Equals(cand.Name, name, StringComparison.Ordinal))
                    continue;

                int score = 0;
                bool isCtor = string.Equals(cand.SymbolKind, "constructor", StringComparison.Ordinal);

                if (preferConstructor)
                {
                    if (isCtor) score += 100;
                    else score -= 50;
                }
                else if (isCtor)
                {
                    score -= 30;
                }

                if (sameFile)
                    score += 20;

                if (!string.IsNullOrWhiteSpace(receiverHint))
                {
                    if (string.Equals(receiverHint, "this", StringComparison.Ordinal) ||
                        string.Equals(receiverHint, "self", StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrWhiteSpace(enclosingContainer) &&
                            string.Equals(cand.ContainerName, enclosingContainer, StringComparison.Ordinal))
                        {
                            score += 60;
                        }
                    }
                    else
                    {
                        if (string.Equals(cand.ContainerName, receiverHint, StringComparison.Ordinal))
                            score += 70;
                        else if (inferredReceiverType is not null &&
                                 string.Equals(cand.ContainerName, inferredReceiverType, StringComparison.Ordinal))
                            score += 65;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(enclosingContainer) &&
                         string.Equals(cand.ContainerName, enclosingContainer, StringComparison.Ordinal))
                {
                    score += 40;
                }

                // Prefer concrete methods with a body over abstract/interface signatures when equal.
                if (cand.BodyEndOffset > cand.BodyStartOffset)
                    score += 5;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = cand;
                }
            }
        }

        return best;
    }

    private static string? TryInferLocalReceiverTypeName(string sanitizedText, string receiverName)
    {
        var san = sanitizedText.AsSpan();
        var recvSpan = receiverName.AsSpan();
        int idx = FindWholeWordIndex(san, recvSpan, 0);
        while (idx >= 0)
        {
            // TS/Python/Rust: `receiver: TypeName`
            int after = idx + recvSpan.Length;
            while (after < san.Length && char.IsWhiteSpace(san[after]))
                after++;
            if (after < san.Length && san[after] == ':' && (after + 1 >= san.Length || san[after + 1] != ':'))
            {
                int typeStart = after + 1;
                while (typeStart < san.Length && char.IsWhiteSpace(san[typeStart]))
                    typeStart++;
                if (typeStart < san.Length && TryReadLeadingIdentifier(san[typeStart..], out var tSpan) && !TypeKeywordsLookup.Contains(tSpan))
                    return tSpan.ToString();
            }

            // C#: `TypeName receiver`
            int before = idx - 1;
            while (before >= 0 && char.IsWhiteSpace(san[before]))
                before--;
            if (before >= 0 && san[before] == '?')
                before--;
            if (before >= 0 && san[before] == '>')
            {
                int lt = FindMatchingOpenAngleBackward(san, before);
                if (lt > 0) before = lt - 1;
            }
            if (before >= 0 && IsIdentifierPart(san[before]))
            {
                int end = before + 1;
                while (before >= 0 && IsIdentifierPart(san[before]))
                    before--;
                var tSpan = san[(before + 1)..end];
                if (IsValidIdentifier(tSpan) && !TypeKeywordsLookup.Contains(tSpan))
                    return tSpan.ToString();
            }

            idx = FindWholeWordIndex(san, recvSpan, idx + recvSpan.Length);
        }

        return null;
    }

    private static TypeDecl? ResolveTypeDeclaration(
        List<ParsedSourceFile> files,
        ParsedSourceFile? originFile,
        string typeName)
    {
        if (originFile is not null)
        {
            for (int i = 0; i < originFile.Types.Count; i++)
            {
                if (string.Equals(originFile.Types[i].Name, typeName, StringComparison.Ordinal))
                    return originFile.Types[i];
            }
        }

        for (int f = 0; f < files.Count; f++)
        {
            var file = files[f];
            if (ReferenceEquals(file, originFile))
                continue;

            for (int i = 0; i < file.Types.Count; i++)
            {
                if (string.Equals(file.Types[i].Name, typeName, StringComparison.Ordinal))
                    return file.Types[i];
            }
        }

        return null;
    }

    private static CallableDecl? FindMatchingCallable(ParsedSourceFile file, HierarchyItem item)
    {
        for (int i = 0; i < file.Callables.Count; i++)
        {
            var c = file.Callables[i];
            if (c.LineNumber == item.LineNumber && string.Equals(c.Name, item.Name, StringComparison.Ordinal))
                return c;
        }

        for (int i = 0; i < file.Callables.Count; i++)
        {
            var c = file.Callables[i];
            if (string.Equals(c.Name, item.Name, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(item.ContainerName) ||
                 string.Equals(c.ContainerName, item.ContainerName, StringComparison.Ordinal)))
            {
                return c;
            }
        }

        for (int i = 0; i < file.Callables.Count; i++)
        {
            if (string.Equals(file.Callables[i].Name, item.Name, StringComparison.Ordinal))
                return file.Callables[i];
        }

        return null;
    }

    private static TypeDecl? FindMatchingType(ParsedSourceFile file, HierarchyItem item)
    {
        for (int i = 0; i < file.Types.Count; i++)
        {
            var t = file.Types[i];
            if (t.LineNumber == item.LineNumber && string.Equals(t.Name, item.Name, StringComparison.Ordinal))
                return t;
        }

        for (int i = 0; i < file.Types.Count; i++)
        {
            if (string.Equals(file.Types[i].Name, item.Name, StringComparison.Ordinal))
                return file.Types[i];
        }

        return null;
    }

    private static bool IsCallableDeclarationNamePosition(ParsedSourceFile file, int line1, int col1, string name)
    {
        for (int i = 0; i < file.Callables.Count; i++)
        {
            var c = file.Callables[i];
            if (c.LineNumber == line1 && c.Column == col1 && string.Equals(c.Name, name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static CallableDecl? FindEnclosingCallableAtOffset(ParsedSourceFile file, int offset, int line1, int col1)
    {
        CallableDecl? best = null;
        int bestSpan = int.MaxValue;

        for (int i = 0; i < file.Callables.Count; i++)
        {
            var c = file.Callables[i];
            if (c.BodyEndOffset <= c.BodyStartOffset)
                continue;

            if (offset >= c.BodyStartOffset && offset <= c.BodyEndOffset)
            {
                int span = c.BodyEndOffset - c.BodyStartOffset;
                if (span < bestSpan)
                {
                    bestSpan = span;
                    best = c;
                }
            }
        }

        if (best is not null)
            return best;

        // Fallback for line-based containment (excluding declaration header itself).
        for (int i = 0; i < file.Callables.Count; i++)
        {
            var c = file.Callables[i];
            if (line1 >= c.LineNumber && line1 <= c.BodyEndLine)
            {
                if (line1 == c.LineNumber && col1 <= c.SelectionEndColumn)
                    continue;
                int span = Math.Max(1, c.BodyEndLine - c.LineNumber);
                if (span < bestSpan)
                {
                    bestSpan = span;
                    best = c;
                }
            }
        }

        return best;
    }

    private static CallableDecl? FindInnermostEnclosingCallable(ParsedSourceFile file, int line1)
    {
        CallableDecl? best = null;
        int bestLineSpan = int.MaxValue;

        for (int i = 0; i < file.Callables.Count; i++)
        {
            var c = file.Callables[i];
            if (line1 >= c.LineNumber && line1 <= c.BodyEndLine)
            {
                int span = c.BodyEndLine - c.LineNumber;
                if (span < bestLineSpan)
                {
                    bestLineSpan = span;
                    best = c;
                }
            }
        }

        return best;
    }

    private static TypeDecl? FindEnclosingType(ParsedSourceFile file, int line1)
    {
        TypeDecl? best = null;
        int bestLineSpan = int.MaxValue;

        for (int i = 0; i < file.Types.Count; i++)
        {
            var t = file.Types[i];
            if (line1 >= t.LineNumber && line1 <= t.BodyEndLine)
            {
                int span = t.BodyEndLine - t.LineNumber;
                if (span < bestLineSpan)
                {
                    bestLineSpan = span;
                    best = t;
                }
            }
        }

        return best;
    }

    private static TypeDecl? FindEnclosingTypeAtOffset(ParsedSourceFile file, int offset) =>
        FindEnclosingTypeForOffset(file.Types, offset, excludeIndex: -1);

    private static TypeDecl? FindEnclosingTypeForOffset(List<TypeDecl> types, int offset, int excludeIndex)
    {
        TypeDecl? best = null;
        int bestSpan = int.MaxValue;

        for (int i = 0; i < types.Count; i++)
        {
            if (i == excludeIndex)
                continue;
            var t = types[i];
            if (t.BodyEndOffset <= t.BodyStartOffset)
                continue;
            if (offset > t.BodyStartOffset && offset < t.BodyEndOffset)
            {
                int span = t.BodyEndOffset - t.BodyStartOffset;
                if (span < bestSpan)
                {
                    bestSpan = span;
                    best = t;
                }
            }
        }

        return best;
    }

    // =========================================================================
    // Low-Level Span & Offset Helpers
    // =========================================================================

    private static string? ExtractIdentifierAt(ParsedSourceFile file, int line1, int col1)
    {
        int lineIdx = line1 - 1;
        if (lineIdx < 0 || lineIdx >= file.Lines.Length)
            return null;

        var lineSpan = file.RawText.AsSpan(file.Lines[lineIdx].Start, file.Lines[lineIdx].Length);
        if (lineSpan.IsEmpty)
            return null;

        int idx = Math.Clamp(col1 - 1, 0, lineSpan.Length);
        if (idx == lineSpan.Length || !IsIdentifierPart(lineSpan[idx]))
        {
            if (idx > 0 && IsIdentifierPart(lineSpan[idx - 1]))
                idx--;
            else
                return null;
        }

        int start = idx;
        while (start > 0 && IsIdentifierPart(lineSpan[start - 1]))
            start--;

        int end = idx + 1;
        while (end < lineSpan.Length && IsIdentifierPart(lineSpan[end]))
            end++;

        var ident = lineSpan[start..end];
        return IsValidIdentifier(ident) ? ident.ToString() : null;
    }

    private static void ExtractCommaSeparatedTypeNames(ReadOnlySpan<char> listSpan, string selfName, List<string> target)
    {
        int depth = 0;
        int start = 0;

        for (int i = 0; i <= listSpan.Length; i++)
        {
            if (i < listSpan.Length)
            {
                char c = listSpan[i];
                if (c is '<' or '(' or '[') depth++;
                else if (c is '>' or ')' or ']') depth = Math.Max(0, depth - 1);
                if (c != ',' || depth > 0)
                    continue;
            }

            var cleaned = CleanSimpleTypeName(listSpan[start..i].Trim());
            start = i + 1;
            if (IsValidIdentifier(cleaned) && !cleaned.SequenceEqual(selfName.AsSpan()) && !TypeKeywordsLookup.Contains(cleaned))
            {
                var name = cleaned.ToString();
                if (!target.Contains(name))
                    target.Add(name);
            }
        }
    }

    private static ReadOnlySpan<char> CleanSimpleTypeName(ReadOnlySpan<char> raw)
    {
        var part = raw.Trim();
        if (part.IsEmpty)
            return default;

        // Strip trailing constructor args, generics, nullable markers: `IRepository<Order>` -> `IRepository`, `Base(x)` -> `Base`
        int cut = part.IndexOfAny(BaseListCutChars);
        if (cut > 0)
            part = part[..cut].Trim();

        part = part.TrimEnd('?');

        // Strip namespace/module qualifier (`System.IDisposable` -> `IDisposable`, `std::fmt::Display` -> `Display`).
        int dot = part.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < part.Length)
            part = part[(dot + 1)..];
        int colons = part.LastIndexOf("::", StringComparison.Ordinal);
        if (colons >= 0 && colons + 2 < part.Length)
            part = part[(colons + 2)..];

        return part.Trim();
    }

    private static int TokenizeLeadingHeaderWords(ReadOnlySpan<char> span, Span<Range> dest)
    {
        int count = 0;
        int i = 0;
        while (i < span.Length && count < dest.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i]))
                i++;
            if (i >= span.Length)
                break;

            // Skip leading C# attributes `[Attr(...)]`
            if (span[i] == '[')
            {
                int depth = 0;
                while (i < span.Length)
                {
                    if (span[i] == '[') depth++;
                    else if (span[i] == ']')
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                    i++;
                }
                continue;
            }

            if (span[i] is '{' or ';' or '=' or '(')
                break;

            int start = i;
            int angleDepth = 0;
            while (i < span.Length)
            {
                char c = span[i];
                if (c == '<') { angleDepth++; i++; continue; }
                if (c == '>') { angleDepth = Math.Max(0, angleDepth - 1); i++; continue; }
                if (angleDepth > 0) { i++; continue; }
                if (char.IsWhiteSpace(c) || c is '{' or ';' or '(' or ':' or ',' or '=')
                    break;
                i++;
            }

            if (i > start)
            {
                dest[count++] = new Range(start, i);
            }
            else
            {
                i++;
            }
        }
        return count;
    }

    private static int FindHeaderTerminatorOffset(ReadOnlySpan<char> san, int startOffset, int maxChars, out char terminator)
    {
        terminator = '\0';
        int limit = Math.Min(san.Length, startOffset + maxChars);
        int parenDepth = 0;
        int angleDepth = 0;

        for (int i = startOffset; i < limit; i++)
        {
            char c = san[i];
            if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (c == '<') angleDepth++;
            else if (c == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (parenDepth == 0 && angleDepth == 0 && c is '{' or ';')
            {
                terminator = c;
                return i;
            }
        }

        return limit;
    }

    private static int FindMatchingBraceOffset(ReadOnlySpan<char> san, int openBraceOffset)
    {
        if (openBraceOffset < 0 || openBraceOffset >= san.Length || san[openBraceOffset] != '{')
            return -1;

        int depth = 0;
        for (int i = openBraceOffset; i < san.Length; i++)
        {
            char c = san[i];
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return san.Length - 1;
    }

    private static int FindMatchingParenOffset(ReadOnlySpan<char> san, int openParenOffset)
    {
        if (openParenOffset < 0 || openParenOffset >= san.Length || san[openParenOffset] != '(')
            return -1;

        int depth = 0;
        for (int i = openParenOffset; i < san.Length; i++)
        {
            char c = san[i];
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    private static int FindMatchingCloseAngleForward(ReadOnlySpan<char> span, int openAngleIdx)
    {
        int depth = 0;
        for (int i = openAngleIdx; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '<') depth++;
            else if (c == '>')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
            else if (c is ';' or '{' or '}')
            {
                return -1;
            }
        }
        return -1;
    }

    private static int FindMatchingOpenAngleBackward(ReadOnlySpan<char> span, int closeAngleIdx)
    {
        int depth = 0;
        for (int i = closeAngleIdx; i >= 0; i--)
        {
            char c = span[i];
            if (c == '>') depth++;
            else if (c == '<')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
            else if (c is ';' or '{' or '}')
            {
                return -1;
            }
        }
        return -1;
    }

    private static int FindStatementEndOffset(ReadOnlySpan<char> san, int startOffset)
    {
        int parenDepth = 0;
        int braceDepth = 0;
        int bracketDepth = 0;

        for (int i = startOffset; i < san.Length; i++)
        {
            char c = san[i];
            if (c == '(') parenDepth++;
            else if (c == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (c == '{') braceDepth++;
            else if (c == '}') braceDepth = Math.Max(0, braceDepth - 1);
            else if (c == '[') bracketDepth++;
            else if (c == ']') bracketDepth = Math.Max(0, bracketDepth - 1);
            else if (parenDepth == 0 && braceDepth == 0 && bracketDepth == 0)
            {
                if (c == ';')
                    return i;
                if (c == '\n')
                {
                    // Continue if next non-whitespace token starts with `.` or binary operator (fluent chain), otherwise stop.
                    int next = i + 1;
                    while (next < san.Length && char.IsWhiteSpace(san[next]) && san[next] != '\n')
                        next++;
                    if (next >= san.Length || san[next] is not ('.' or '?' or '+' or '-' or '*' or '/' or '&' or '|' or ':'))
                        return i;
                }
            }
        }

        return san.Length;
    }

    private static int FindFirstTopLevelChar(ReadOnlySpan<char> span, char target)
    {
        int angleDepth = 0;
        int bracketDepth = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '<') angleDepth++;
            else if (c == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (c == '[') bracketDepth++;
            else if (c == ']') bracketDepth = Math.Max(0, bracketDepth - 1);
            else if (c == target && angleDepth == 0 && bracketDepth == 0)
                return i;
        }
        return -1;
    }

    private static int FindCharFrom(ReadOnlySpan<char> span, char target, int startIndex)
    {
        if (startIndex < 0 || startIndex >= span.Length)
            return -1;
        int rel = span[startIndex..].IndexOf(target);
        return rel < 0 ? -1 : startIndex + rel;
    }

    private static int FindWholeWordIndex(ReadOnlySpan<char> text, ReadOnlySpan<char> word, int startIndex)
    {
        if (word.IsEmpty || startIndex >= text.Length)
            return -1;

        int pos = startIndex;
        while (pos <= text.Length - word.Length)
        {
            int rel = text[pos..].IndexOf(word, StringComparison.Ordinal);
            if (rel < 0)
                return -1;

            int idx = pos + rel;
            bool leftOk = idx == 0 || !IsIdentifierPart(text[idx - 1]);
            int after = idx + word.Length;
            bool rightOk = after >= text.Length || !IsIdentifierPart(text[after]);
            if (leftOk && rightOk)
                return idx;

            pos = idx + 1;
        }

        return -1;
    }

    private static ReadOnlySpan<char> StripGenericAndParenSuffix(ReadOnlySpan<char> token)
    {
        int cut = token.IndexOfAny(BaseListCutChars);
        return cut > 0 ? token[..cut] : token;
    }

    private static bool TryReadLeadingIdentifier(ReadOnlySpan<char> span, out ReadOnlySpan<char> identifier)
    {
        identifier = default;
        if (span.IsEmpty || !IsIdentifierStart(span[0]))
            return false;

        int i = 1;
        while (i < span.Length && IsIdentifierPart(span[i]))
            i++;

        identifier = span[..i];
        return true;
    }

    private static bool IsValidIdentifier(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty || !IsIdentifierStart(span[0]))
            return false;

        for (int i = 1; i < span.Length; i++)
        {
            if (!IsIdentifierPart(span[i]))
                return false;
        }

        return true;
    }

    private static bool IsIdentifierStart(char c) =>
        char.IsAsciiLetter(c) || c == '_' || (!char.IsAscii(c) && char.IsLetter(c));

    private static bool IsIdentifierPart(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '_' || (!char.IsAscii(c) && char.IsLetterOrDigit(c));

    private static bool IsLikelyInterfaceName(string typeName) =>
        typeName.Length >= 2 && typeName[0] == 'I' && char.IsUpper(typeName[1]);

    private static LineSpan[] BuildLineSpans(string text)
    {
        if (text.Length == 0)
            return [new LineSpan(0, 0)];

        List<LineSpan> spans = [with(capacity: Math.Max(16, text.Length / 40))];
        var remaining = text.AsSpan();
        int offset = 0;

        while (true)
        {
            int nl = remaining.IndexOfAny(NewLineChars);
            if (nl < 0)
            {
                spans.Add(new LineSpan(offset, remaining.Length));
                break;
            }

            spans.Add(new LineSpan(offset, nl));
            int step = (remaining[nl] == '\r' && nl + 1 < remaining.Length && remaining[nl + 1] == '\n') ? 2 : 1;
            offset += nl + step;
            remaining = text.AsSpan(offset);
        }

        return [.. spans];
    }

    private static int GetLineIndexAtOffset(LineSpan[] lines, int offset)
    {
        if (lines.Length == 0)
            return 0;

        int lo = 0;
        int hi = lines.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (offset < lines[mid].Start)
            {
                hi = mid - 1;
            }
            else if (mid + 1 < lines.Length && offset >= lines[mid + 1].Start)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return Math.Clamp(lo, 0, lines.Length - 1);
    }

    private static (int Line1, int Column1) GetLineAndColumn(LineSpan[] lines, int offset)
    {
        int lineIdx = GetLineIndexAtOffset(lines, offset);
        int col = Math.Max(1, (offset - lines[lineIdx].Start) + 1);
        return (lineIdx + 1, col);
    }

    private static SourceLanguage DetectLanguage(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && ExtensionToLanguage.TryGetValue(ext, out var lang)
            ? lang
            : SourceLanguage.Unknown;
    }

    private static ParsedSourceFile? FindFileByKey(List<ParsedSourceFile> files, string normalizedKey)
    {
        for (int i = 0; i < files.Count; i++)
        {
            if (PathComparer.Equals(files[i].NormalizedPathKey, normalizedKey))
                return files[i];
        }
        return null;
    }

    private static HierarchyItem ToCallHierarchyItem(CallableDecl decl, string? workspaceRoot) =>
        new(
            Id: LspHierarchyJsonCodec.BuildStableItemId(decl.SymbolKind, decl.FilePath, decl.LineNumber, decl.Column, decl.Name),
            Name: decl.Name,
            Detail: decl.Detail,
            SymbolKind: decl.SymbolKind,
            FilePath: decl.FilePath,
            LineNumber: decl.LineNumber,
            Column: decl.Column,
            SelectionEndColumn: decl.SelectionEndColumn,
            ContainerName: decl.ContainerName ?? FormatRelativeDetail(workspaceRoot, decl.FilePath));

    private static HierarchyItem ToTypeHierarchyItem(TypeDecl decl, string? workspaceRoot) =>
        new(
            Id: LspHierarchyJsonCodec.BuildStableItemId(decl.SymbolKind, decl.FilePath, decl.LineNumber, decl.Column, decl.Name),
            Name: decl.Name,
            Detail: decl.Detail,
            SymbolKind: decl.SymbolKind,
            FilePath: decl.FilePath,
            LineNumber: decl.LineNumber,
            Column: decl.Column,
            SelectionEndColumn: decl.SelectionEndColumn,
            ContainerName: decl.ContainerName ?? FormatRelativeDetail(workspaceRoot, decl.FilePath));

    private static string FormatRelativeDetail(string? workspaceRoot, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return string.Empty;

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            try
            {
                var rel = Path.GetRelativePath(workspaceRoot, filePath);
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                    return rel.Replace('\\', '/');
            }
            catch
            {
            }
        }

        return Path.GetFileName(filePath);
    }

    private static string CleanSignature(ReadOnlySpan<char> rawLine)
    {
        var trimmed = rawLine.Trim();
        int brace = trimmed.IndexOf('{');
        if (brace > 0)
            trimmed = trimmed[..brace].TrimEnd();
        if (trimmed.Length > 120)
            trimmed = trimmed[..120];
        return trimmed.ToString();
    }

    private static void SortEdgesDeterministically(List<HierarchyEdge> edges)
    {
        edges.Sort(static (a, b) =>
        {
            int pathCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Target.FilePath, b.Target.FilePath);
            if (pathCmp != 0)
                return pathCmp;
            int lineCmp = a.Target.LineNumber.CompareTo(b.Target.LineNumber);
            if (lineCmp != 0)
                return lineCmp;
            int colCmp = a.Target.Column.CompareTo(b.Target.Column);
            if (colCmp != 0)
                return colCmp;
            return StringComparer.Ordinal.Compare(a.Target.Name, b.Target.Name);
        });
    }

    private static string SafeGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static string NormalizePathKey(string path)
    {
        var full = SafeGetFullPath(path).Replace('\\', '/');
        // Normalize macOS /private/var vs /var temp path aliases if applicable.
        if (OperatingSystem.IsMacOS() && full.StartsWith("/private/var/", StringComparison.OrdinalIgnoreCase))
            full = full["/private".Length..];
        return full;
    }
}
