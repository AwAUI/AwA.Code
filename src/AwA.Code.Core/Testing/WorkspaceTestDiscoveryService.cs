using System.Buffers;
using System.Collections.Frozen;

namespace AwA.Code.Core.Testing;

/// <summary>Configuration bounds for <see cref="WorkspaceTestDiscoveryService"/>.</summary>
public readonly record struct WorkspaceTestDiscoveryOptions(
    int MaxScannedFiles = 1500,
    long MaxFileSizeBytes = 2L * 1024 * 1024);

/// <summary>
/// Fast, zero-reflection, bounded multi-language workspace test discovery engine supporting
/// .NET (xUnit/NUnit/MSTest), JS/TS (Vitest/Jest/Node), Python (pytest/unittest), Go, and Rust.
/// </summary>
public sealed class WorkspaceTestDiscoveryService
{
    public const int DefaultMaxScannedFiles = 1500;
    public const long DefaultMaxFileSizeBytes = 2L * 1024 * 1024;

    private static readonly FrozenSet<string> s_skippedDirectories = new[]
    {
        ".git",
        ".hg",
        ".svn",
        "bin",
        "obj",
        "node_modules",
        ".next",
        ".nuxt",
        "dist",
        "build",
        "out",
        "target",
        ".venv",
        "venv",
        "__pycache__",
        ".pytest_cache",
        ".mypy_cache",
        ".tox",
        ".vs",
        ".idea",
        "TestResults",
        "artifacts",
        "coverage",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> s_csharpTestAttributeNames = new[]
    {
        "Fact",
        "FactAttribute",
        "Theory",
        "TheoryAttribute",
        "Test",
        "TestAttribute",
        "TestCase",
        "TestCaseAttribute",
        "TestMethod",
        "TestMethodAttribute",
        "DataTestMethod",
        "DataTestMethodAttribute",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> s_csharpDeclarationSkipKeywords = new[]
    {
        "public", "private", "protected", "internal", "static", "async", "virtual", "override",
        "sealed", "new", "unsafe", "extern", "partial", "readonly", "ref", "required",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> s_jsTestExtensions = new[]
    {
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly SearchValues<char> s_lineBreakChars = SearchValues.Create('\r', '\n');

    private readonly WorkspaceTestDiscoveryOptions _options;

    public WorkspaceTestDiscoveryService(WorkspaceTestDiscoveryOptions? options = null)
    {
        var opt = options ?? new WorkspaceTestDiscoveryOptions(DefaultMaxScannedFiles, DefaultMaxFileSizeBytes);
        _options = new WorkspaceTestDiscoveryOptions(
            Math.Max(1, opt.MaxScannedFiles),
            Math.Max(1024, opt.MaxFileSizeBytes));
    }

    /// <summary>Asynchronously discovers tests under <paramref name="workspaceRoot"/>.</summary>
    public Task<WorkspaceTestSnapshot> DiscoverAsync(string workspaceRoot, CancellationToken ct = default) =>
        Task.Run(() => Discover(workspaceRoot, ct), ct);

    /// <summary>Synchronously discovers tests under <paramref name="workspaceRoot"/> and returns a deterministic snapshot.</summary>
    public WorkspaceTestSnapshot Discover(string workspaceRoot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        var normalizedRoot = Path.GetFullPath(workspaceRoot);
        if (!Directory.Exists(normalizedRoot))
        {
            return WorkspaceTestSnapshot.Empty(normalizedRoot);
        }

        // Collect candidate files in deterministic BFS/DFS order within configured scan bounds.
        List<string> csprojFiles = [];
        List<string> csFiles = [];
        List<string> jsTestFiles = [];
        List<string> pythonTestFiles = [];
        List<string> goTestFiles = [];
        List<string> rustFiles = [];
        HashSet<string> packageJsonDirs = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> goModDirs = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> cargoTomlDirs = [with(StringComparer.OrdinalIgnoreCase)];
        HashSet<string> pythonProjectDirs = [with(StringComparer.OrdinalIgnoreCase)];

        var scannedFiles = 0;
        Stack<string> pendingDirs = [];
        pendingDirs.Push(normalizedRoot);

        scanLoop:
        while (pendingDirs.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pendingDirs.Pop();

            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(entries, StringComparer.OrdinalIgnoreCase);

            List<string> subDirs = [];
            for (var i = 0; i < entries.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entries[i];

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    var dirName = Path.GetFileName(entry);
                    if (!s_skippedDirectories.Contains(dirName))
                    {
                        subDirs.Add(entry);
                    }

                    continue;
                }

                if (scannedFiles >= _options.MaxScannedFiles)
                {
                    break scanLoop;
                }

                scannedFiles++;
                var fileName = Path.GetFileName(entry);
                var ext = Path.GetExtension(fileName);

                if (string.Equals(fileName, "package.json", StringComparison.OrdinalIgnoreCase))
                {
                    packageJsonDirs.Add(dir);
                    continue;
                }

                if (string.Equals(fileName, "go.mod", StringComparison.OrdinalIgnoreCase))
                {
                    goModDirs.Add(dir);
                    continue;
                }

                if (string.Equals(fileName, "Cargo.toml", StringComparison.OrdinalIgnoreCase))
                {
                    cargoTomlDirs.Add(dir);
                    continue;
                }

                if (string.Equals(fileName, "pyproject.toml", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileName, "pytest.ini", StringComparison.OrdinalIgnoreCase))
                {
                    pythonProjectDirs.Add(dir);
                    continue;
                }

                if (string.Equals(ext, ".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    csprojFiles.Add(entry);
                }
                else if (string.Equals(ext, ".cs", StringComparison.OrdinalIgnoreCase))
                {
                    csFiles.Add(entry);
                }
                else if (IsJsOrTsTestFile(fileName, ext))
                {
                    jsTestFiles.Add(entry);
                }
                else if (IsPythonTestFile(fileName, ext))
                {
                    pythonTestFiles.Add(entry);
                }
                else if (fileName.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase))
                {
                    goTestFiles.Add(entry);
                }
                else if (string.Equals(ext, ".rs", StringComparison.OrdinalIgnoreCase))
                {
                    rustFiles.Add(entry);
                }
            }

            // Push subdirectories in reverse order so DFS pops them in ascending alphabetical order.
            for (var i = subDirs.Count - 1; i >= 0; i--)
            {
                pendingDirs.Push(subDirs[i]);
            }
        }

        List<WorkspaceTestNode> roots = [];

        var dotNetRoot = DiscoverDotNet(normalizedRoot, csprojFiles, csFiles, ct);
        if (dotNetRoot is not null)
        {
            roots.Add(dotNetRoot);
        }

        var nodeRoot = DiscoverNode(normalizedRoot, jsTestFiles, packageJsonDirs, ct);
        if (nodeRoot is not null)
        {
            roots.Add(nodeRoot);
        }

        var pythonRoot = DiscoverPython(normalizedRoot, pythonTestFiles, pythonProjectDirs, ct);
        if (pythonRoot is not null)
        {
            roots.Add(pythonRoot);
        }

        var goRoot = DiscoverGo(normalizedRoot, goTestFiles, goModDirs, ct);
        if (goRoot is not null)
        {
            roots.Add(goRoot);
        }

        var rustRoot = DiscoverRust(normalizedRoot, rustFiles, cargoTomlDirs, ct);
        if (rustRoot is not null)
        {
            roots.Add(rustRoot);
        }

        var summary = WorkspaceTestRunSummary.FromRoots(roots);
        return new WorkspaceTestSnapshot(normalizedRoot, roots, summary, DateTimeOffset.UtcNow);
    }

    // -------------------------------------------------------------------------
    // .NET Discovery
    // -------------------------------------------------------------------------

    private readonly record struct DiscoveredCSharpTest(
        string? NamespaceName,
        string ClassName,
        int ClassLineNumber,
        string MethodName,
        int MethodLineNumber,
        string FullyQualifiedName);

    private WorkspaceTestNode? DiscoverDotNet(
        string workspaceRoot,
        List<string> csprojFiles,
        List<string> csFiles,
        CancellationToken ct)
    {
        if (csFiles.Count == 0 && csprojFiles.Count == 0)
        {
            return null;
        }

        Dictionary<string, string> testCsprojByDir = [with(StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, string> allCsprojByDir = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (var csproj in csprojFiles)
        {
            ct.ThrowIfCancellationRequested();
            var dir = Path.GetDirectoryName(csproj);
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            allCsprojByDir.TryAdd(dir, csproj);
            if (TryReadBoundedText(csproj, out var content) && IsDotNetTestProject(content.AsSpan()))
            {
                testCsprojByDir.TryAdd(dir, csproj);
            }
        }

        // Group discovered tests by project -> (file, class) -> test cases.
        Dictionary<string, Dictionary<(string FilePath, string ClassKey, int ClassLine), List<DiscoveredCSharpTest>>> byProject =
            [with(StringComparer.OrdinalIgnoreCase)];

        foreach (var csFile in csFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadBoundedText(csFile, out var content))
            {
                continue;
            }

            if (!MightContainCSharpTests(content.AsSpan()))
            {
                continue;
            }

            var tests = ScanCSharpTests(content.AsSpan());
            if (tests.Count == 0)
            {
                continue;
            }

            var projectPath = FindNearestAncestorValue(Path.GetDirectoryName(csFile), workspaceRoot, testCsprojByDir)
                ?? FindNearestAncestorValue(Path.GetDirectoryName(csFile), workspaceRoot, allCsprojByDir)
                ?? workspaceRoot;

            if (!byProject.TryGetValue(projectPath, out var byClass))
            {
                byClass = [];
                byProject[projectPath] = byClass;
            }

            foreach (var test in tests)
            {
                var classFqn = string.IsNullOrEmpty(test.NamespaceName)
                    ? test.ClassName
                    : $"{test.NamespaceName}.{test.ClassName}";
                var key = (csFile, classFqn, test.ClassLineNumber);
                if (!byClass.TryGetValue(key, out var list))
                {
                    list = [];
                    byClass[key] = list;
                }

                list.Add(test);
            }
        }

        if (byProject.Count == 0)
        {
            return null;
        }

        List<WorkspaceTestNode> projectNodes = [with(capacity: byProject.Count)];
        foreach (var (projectPath, classes) in byProject.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var projectLabel = projectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(projectPath)
                : Path.GetFileName(projectPath);
            var projectRel = MakeRelativeIdPath(workspaceRoot, projectPath);
            var projectId = $"dotnet:{projectRel}";

            List<WorkspaceTestNode> classNodes = [with(capacity: classes.Count)];
            foreach (var ((filePath, classFqn, classLine), methods) in classes
                .OrderBy(static kv => kv.Key.ClassKey, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static kv => kv.Key.FilePath, StringComparer.OrdinalIgnoreCase))
            {
                methods.Sort(static (a, b) =>
                {
                    var lineCmp = a.MethodLineNumber.CompareTo(b.MethodLineNumber);
                    return lineCmp != 0 ? lineCmp : CompareLabel(a.MethodName, b.MethodName);
                });

                List<WorkspaceTestNode> methodNodes = [with(capacity: methods.Count)];
                foreach (var m in methods)
                {
                    methodNodes.Add(new WorkspaceTestNode(
                        Id: $"dotnet:{projectRel}:{m.FullyQualifiedName}@{m.MethodLineNumber}",
                        Label: m.MethodName,
                        Detail: null,
                        Framework: WorkspaceTestFramework.DotNet,
                        ProjectOrSuitePath: projectPath,
                        FilePath: filePath,
                        LineNumber: m.MethodLineNumber,
                        FullyQualifiedName: m.FullyQualifiedName,
                        IsContainer: false,
                        Children: []));
                }

                var shortClassName = ExtractShortName(classFqn);
                classNodes.Add(new WorkspaceTestNode(
                    Id: $"dotnet:{projectRel}:{classFqn}",
                    Label: shortClassName,
                    Detail: MakeRelativeIdPath(workspaceRoot, filePath),
                    Framework: WorkspaceTestFramework.DotNet,
                    ProjectOrSuitePath: projectPath,
                    FilePath: filePath,
                    LineNumber: classLine,
                    FullyQualifiedName: classFqn,
                    IsContainer: true,
                    Children: methodNodes));
            }

            projectNodes.Add(new WorkspaceTestNode(
                Id: projectId,
                Label: projectLabel,
                Detail: projectRel,
                Framework: WorkspaceTestFramework.DotNet,
                ProjectOrSuitePath: projectPath,
                FilePath: projectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? projectPath : null,
                LineNumber: 1,
                FullyQualifiedName: null,
                IsContainer: true,
                Children: classNodes));
        }

        return new WorkspaceTestNode(
            Id: "framework:dotnet",
            Label: ".NET",
            Detail: $"{projectNodes.Count} project(s)",
            Framework: WorkspaceTestFramework.DotNet,
            ProjectOrSuitePath: workspaceRoot,
            FilePath: null,
            LineNumber: 1,
            FullyQualifiedName: null,
            IsContainer: true,
            Children: projectNodes);
    }

    private static bool IsDotNetTestProject(ReadOnlySpan<char> csproj) =>
        csproj.Contains("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)
        || csproj.Contains("xunit", StringComparison.OrdinalIgnoreCase)
        || csproj.Contains("nunit", StringComparison.OrdinalIgnoreCase)
        || csproj.Contains("mstest", StringComparison.OrdinalIgnoreCase);

    private static bool MightContainCSharpTests(ReadOnlySpan<char> source) =>
        source.Contains("Fact", StringComparison.Ordinal)
        || source.Contains("Theory", StringComparison.Ordinal)
        || source.Contains("Test", StringComparison.Ordinal);

    private enum CSharpScopeKind
    {
        Namespace,
        Type,
        Block,
    }

    private readonly record struct CSharpScope(CSharpScopeKind Kind, string? Name, int LineNumber);

    private static List<DiscoveredCSharpTest> ScanCSharpTests(ReadOnlySpan<char> span)
    {
        List<DiscoveredCSharpTest> results = [];
        Stack<CSharpScope> scopes = [];

        string? fileScopedNamespace = null;
        string? pendingNamespace = null;
        string? pendingTypeName = null;
        var pendingTypeLine = 1;

        var hasTestAttribute = false;
        string? lastIdentifier = null;
        var lastIdentifierLine = 1;

        var i = 0;
        var line = 1;

        while (i < span.Length)
        {
            var c = span[i];

            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Skip comments and string/char literals while maintaining exact line count.
            if (TrySkipCSharpTriviaOrLiteral(span, ref i, ref line))
            {
                continue;
            }

            var inMethodBody = IsInsideCSharpMethodBody(scopes);

            if (c == '{')
            {
                if (pendingNamespace is not null)
                {
                    scopes.Push(new CSharpScope(CSharpScopeKind.Namespace, pendingNamespace, line));
                    pendingNamespace = null;
                }
                else if (pendingTypeName is not null)
                {
                    scopes.Push(new CSharpScope(CSharpScopeKind.Type, pendingTypeName, pendingTypeLine));
                    pendingTypeName = null;
                }
                else
                {
                    scopes.Push(new CSharpScope(CSharpScopeKind.Block, null, line));
                }

                hasTestAttribute = false;
                lastIdentifier = null;
                i++;
                continue;
            }

            if (c == '}')
            {
                if (scopes.Count > 0)
                {
                    scopes.Pop();
                }

                hasTestAttribute = false;
                lastIdentifier = null;
                i++;
                continue;
            }

            if (c == ';')
            {
                if (pendingNamespace is not null)
                {
                    fileScopedNamespace = pendingNamespace;
                    pendingNamespace = null;
                }

                pendingTypeName = null;
                hasTestAttribute = false;
                lastIdentifier = null;
                i++;
                continue;
            }

            if (c == '[' && !inMethodBody)
            {
                var attrStart = i;
                SkipBalancedBracket(span, ref i, ref line, '[', ']', isCSharp: true);
                var attrSpan = span[attrStart..i];
                if (ContainsCSharpTestAttribute(attrSpan))
                {
                    hasTestAttribute = true;
                }

                continue;
            }

            if (c == '(' && hasTestAttribute && !inMethodBody && lastIdentifier is not null)
            {
                var candidateMethod = lastIdentifier;
                var candidateLine = lastIdentifierLine;

                SkipBalancedBracket(span, ref i, ref line, '(', ')', isCSharp: true);

                // Peek ahead after ')' to confirm this is a method declaration ('{', '=>', or 'where'),
                // rather than a tuple return type like '(int a, int b) MyTest()'.
                var lookIdx = i;
                var lookLine = line;
                SkipCSharpWhitespaceAndComments(span, ref lookIdx, ref lookLine);

                var isMethodSignature = lookIdx < span.Length && (
                    span[lookIdx] == '{'
                    || (span[lookIdx] == '=' && lookIdx + 1 < span.Length && span[lookIdx + 1] == '>')
                    || MatchesKeywordAt(span, lookIdx, "where"));

                if (isMethodSignature)
                {
                    var ns = BuildCSharpNamespace(fileScopedNamespace, scopes);
                    var cls = BuildCSharpTypeName(scopes);
                    var fqn = BuildCSharpFqn(ns, cls, candidateMethod);
                    var clsLine = FindNearestTypeLine(scopes, candidateLine);
                    results.Add(new DiscoveredCSharpTest(
                        ns,
                        string.IsNullOrEmpty(cls) ? "<Global>" : cls,
                        clsLine,
                        candidateMethod,
                        candidateLine,
                        fqn));

                    hasTestAttribute = false;
                    lastIdentifier = null;
                }

                continue;
            }

            // Skip generic type argument lists on method names e.g. MyTest<T>(...) without losing lastIdentifier.
            if (c == '<' && hasTestAttribute && !inMethodBody && lastIdentifier is not null)
            {
                var saveI = i;
                var saveLine = line;
                if (TrySkipAngleBrackets(span, ref i, ref line))
                {
                    continue;
                }

                i = saveI;
                line = saveLine;
            }

            if (IsIdentifierStart(c) || c == '@')
            {
                var identLine = line;
                var identStart = i;
                if (c == '@')
                {
                    i++;
                }

                while (i < span.Length && IsIdentifierPart(span[i]))
                {
                    i++;
                }

                var token = span[identStart..i];

                if (!inMethodBody)
                {
                    if (token.SequenceEqual("namespace"))
                    {
                        SkipCSharpWhitespaceAndComments(span, ref i, ref line);
                        var ns = ReadDottedIdentifier(span, ref i, ref line);
                        if (!string.IsNullOrEmpty(ns))
                        {
                            pendingNamespace = ns;
                        }

                        hasTestAttribute = false;
                        lastIdentifier = null;
                        continue;
                    }

                    if (token.SequenceEqual("class") || token.SequenceEqual("struct") || token.SequenceEqual("record"))
                    {
                        var saveIdx = i;
                        var saveLn = line;
                        SkipCSharpWhitespaceAndComments(span, ref i, ref line);

                        if (token.SequenceEqual("record"))
                        {
                            if (MatchesKeywordAt(span, i, "class"))
                            {
                                i += 5;
                                SkipCSharpWhitespaceAndComments(span, ref i, ref line);
                            }
                            else if (MatchesKeywordAt(span, i, "struct"))
                            {
                                i += 6;
                                SkipCSharpWhitespaceAndComments(span, ref i, ref line);
                            }
                        }

                        var typeName = ReadSingleIdentifier(span, ref i);
                        if (!string.IsNullOrEmpty(typeName))
                        {
                            pendingTypeName = typeName;
                            pendingTypeLine = identLine;
                            hasTestAttribute = false;
                            lastIdentifier = null;
                            continue;
                        }

                        i = saveIdx;
                        line = saveLn;
                    }

                    if (token.SequenceEqual("interface") || token.SequenceEqual("enum"))
                    {
                        hasTestAttribute = false;
                        lastIdentifier = null;
                        continue;
                    }

                    if (hasTestAttribute)
                    {
                        var clean = token.Length > 0 && token[0] == '@' ? token[1..] : token;
                        var identStr = clean.ToString();
                        if (!s_csharpDeclarationSkipKeywords.Contains(identStr))
                        {
                            lastIdentifier = identStr;
                            lastIdentifierLine = identLine;
                        }
                    }
                }

                continue;
            }

            i++;
        }

        return results;
    }

    private static bool ContainsCSharpTestAttribute(ReadOnlySpan<char> attrListSpan)
    {
        // Strip outer '[' and ']'.
        if (attrListSpan.Length < 2)
        {
            return false;
        }

        var inner = attrListSpan[1..^1];
        var i = 0;
        var parenDepth = 0;
        var expectingAttrName = true;

        while (i < inner.Length)
        {
            var c = inner[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '(')
            {
                parenDepth++;
                expectingAttrName = false;
                i++;
                continue;
            }

            if (c == ')')
            {
                parenDepth = Math.Max(0, parenDepth - 1);
                i++;
                continue;
            }

            if (c == '"' || c == '\'')
            {
                var dummyLine = 1;
                if (!TrySkipCSharpTriviaOrLiteral(inner, ref i, ref dummyLine))
                {
                    i++;
                }

                continue;
            }

            if (parenDepth == 0 && c == ',')
            {
                expectingAttrName = true;
                i++;
                continue;
            }

            if (parenDepth == 0 && expectingAttrName && (IsIdentifierStart(c) || c == '@'))
            {
                var segStart = i;
                while (i < inner.Length && (IsIdentifierPart(inner[i]) || inner[i] is '.' or ':' or '@'))
                {
                    i++;
                }

                var raw = inner[segStart..i];
                // Handle target specifiers like [method: Fact].
                var colonIdx = raw.LastIndexOf(':');
                if (colonIdx >= 0)
                {
                    raw = raw[(colonIdx + 1)..];
                    if (raw.Length == 0)
                    {
                        continue;
                    }
                }

                var dotIdx = raw.LastIndexOf('.');
                var simpleName = dotIdx >= 0 ? raw[(dotIdx + 1)..] : raw;
                if (simpleName.Length > 0 && simpleName[0] == '@')
                {
                    simpleName = simpleName[1..];
                }

                if (s_csharpTestAttributeNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(simpleName))
                {
                    return true;
                }

                expectingAttrName = false;
                continue;
            }

            i++;
        }

        return false;
    }

    private static bool IsInsideCSharpMethodBody(Stack<CSharpScope> scopes)
    {
        foreach (var scope in scopes)
        {
            if (scope.Kind == CSharpScopeKind.Block)
            {
                return true;
            }
        }

        return false;
    }

    private static string? BuildCSharpNamespace(string? fileScoped, Stack<CSharpScope> scopes)
    {
        List<string> parts = [];
        if (!string.IsNullOrEmpty(fileScoped))
        {
            parts.Add(fileScoped);
        }

        List<string> blockParts = [];
        foreach (var s in scopes)
        {
            if (s.Kind == CSharpScopeKind.Namespace && !string.IsNullOrEmpty(s.Name))
            {
                blockParts.Add(s.Name);
            }
        }

        for (var idx = blockParts.Count - 1; idx >= 0; idx--)
        {
            parts.Add(blockParts[idx]);
        }

        return parts.Count == 0 ? null : string.Join('.', parts);
    }

    private static string BuildCSharpTypeName(Stack<CSharpScope> scopes)
    {
        List<string> types = [];
        foreach (var s in scopes)
        {
            if (s.Kind == CSharpScopeKind.Type && !string.IsNullOrEmpty(s.Name))
            {
                types.Add(s.Name);
            }
        }

        if (types.Count == 0)
        {
            return string.Empty;
        }

        types.Reverse();
        return string.Join('+', types);
    }

    private static int FindNearestTypeLine(Stack<CSharpScope> scopes, int fallbackLine)
    {
        foreach (var s in scopes)
        {
            if (s.Kind == CSharpScopeKind.Type)
            {
                return s.LineNumber;
            }
        }

        return fallbackLine;
    }

    private static string BuildCSharpFqn(string? ns, string cls, string method)
    {
        if (string.IsNullOrEmpty(ns))
        {
            return string.IsNullOrEmpty(cls) ? method : $"{cls}.{method}";
        }

        return string.IsNullOrEmpty(cls) ? $"{ns}.{method}" : $"{ns}.{cls}.{method}";
    }

    // -------------------------------------------------------------------------
    // JS / TS Discovery
    // -------------------------------------------------------------------------

    private sealed class JsSuiteBuilder(string label, int lineNumber)
    {
        public string Label { get; } = label;
        public int LineNumber { get; } = lineNumber;
        public int OpenBraceDepth { get; set; } = -1;
        public List<JsSuiteBuilder> ChildSuites { get; } = [];
        public List<(string Label, int LineNumber, string Fqn)> Tests { get; } = [];
    }

    private WorkspaceTestNode? DiscoverNode(
        string workspaceRoot,
        List<string> jsTestFiles,
        HashSet<string> packageJsonDirs,
        CancellationToken ct)
    {
        if (jsTestFiles.Count == 0)
        {
            return null;
        }

        List<WorkspaceTestNode> fileNodes = [];
        foreach (var file in jsTestFiles.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadBoundedText(file, out var content))
            {
                continue;
            }

            var rootSuite = ScanJavaScriptTests(content.AsSpan());
            if (rootSuite.ChildSuites.Count == 0 && rootSuite.Tests.Count == 0)
            {
                continue;
            }

            var suiteDir = FindNearestAncestorDir(Path.GetDirectoryName(file), workspaceRoot, packageJsonDirs)
                ?? workspaceRoot;
            var relPath = MakeRelativeIdPath(workspaceRoot, file);
            var children = BuildJsChildNodes(rootSuite, relPath, suiteDir, file, parentKey: relPath);

            if (children.Count == 0)
            {
                continue;
            }

            fileNodes.Add(new WorkspaceTestNode(
                Id: $"node:{relPath}",
                Label: Path.GetFileName(file),
                Detail: relPath,
                Framework: WorkspaceTestFramework.Node,
                ProjectOrSuitePath: suiteDir,
                FilePath: file,
                LineNumber: 1,
                FullyQualifiedName: relPath,
                IsContainer: true,
                Children: children));
        }

        if (fileNodes.Count == 0)
        {
            return null;
        }

        return new WorkspaceTestNode(
            Id: "framework:node",
            Label: "JavaScript / TypeScript",
            Detail: $"{fileNodes.Count} file(s)",
            Framework: WorkspaceTestFramework.Node,
            ProjectOrSuitePath: workspaceRoot,
            FilePath: null,
            LineNumber: 1,
            FullyQualifiedName: null,
            IsContainer: true,
            Children: fileNodes);
    }

    private static List<WorkspaceTestNode> BuildJsChildNodes(
        JsSuiteBuilder builder,
        string relPath,
        string suiteDir,
        string filePath,
        string parentKey)
    {
        List<WorkspaceTestNode> nodes = [];

        foreach (var suite in builder.ChildSuites)
        {
            var suiteKey = $"{parentKey}::{suite.Label}@{suite.LineNumber}";
            var children = BuildJsChildNodes(suite, relPath, suiteDir, filePath, suiteKey);
            if (children.Count == 0)
            {
                continue;
            }

            nodes.Add(new WorkspaceTestNode(
                Id: $"node:suite:{suiteKey}",
                Label: suite.Label,
                Detail: null,
                Framework: WorkspaceTestFramework.Node,
                ProjectOrSuitePath: suiteDir,
                FilePath: filePath,
                LineNumber: suite.LineNumber,
                FullyQualifiedName: suite.Label,
                IsContainer: true,
                Children: children));
        }

        foreach (var (label, lineNumber, fqn) in builder.Tests)
        {
            nodes.Add(new WorkspaceTestNode(
                Id: $"node:test:{parentKey}::{label}@{lineNumber}",
                Label: label,
                Detail: null,
                Framework: WorkspaceTestFramework.Node,
                ProjectOrSuitePath: suiteDir,
                FilePath: filePath,
                LineNumber: lineNumber,
                FullyQualifiedName: fqn,
                IsContainer: false,
                Children: []));
        }

        return nodes;
    }

    private static JsSuiteBuilder ScanJavaScriptTests(ReadOnlySpan<char> span)
    {
        var fileRoot = new JsSuiteBuilder(string.Empty, 1);
        List<JsSuiteBuilder> activeSuites = [];
        JsSuiteBuilder? pendingSuite = null;

        var braceDepth = 0;
        var i = 0;
        var line = 1;
        char lastSignificantChar = '\0';

        while (i < span.Length)
        {
            var c = span[i];

            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < span.Length)
            {
                if (span[i + 1] == '/')
                {
                    SkipToEndOfLine(span, ref i);
                    continue;
                }

                if (span[i + 1] == '*')
                {
                    SkipBlockComment(span, ref i, ref line, nested: false);
                    continue;
                }
            }

            if (c is '"' or '\'' or '`')
            {
                SkipJsString(span, ref i, ref line, c);
                lastSignificantChar = c;
                continue;
            }

            if (c == '{')
            {
                braceDepth++;
                if (pendingSuite is not null)
                {
                    pendingSuite.OpenBraceDepth = braceDepth;
                    activeSuites.Add(pendingSuite);
                    pendingSuite = null;
                }

                lastSignificantChar = '{';
                i++;
                continue;
            }

            if (c == '}')
            {
                while (activeSuites.Count > 0 && activeSuites[^1].OpenBraceDepth == braceDepth)
                {
                    activeSuites.RemoveAt(activeSuites.Count - 1);
                }

                braceDepth = Math.Max(0, braceDepth - 1);
                lastSignificantChar = '}';
                i++;
                continue;
            }

            if (IsIdentifierStart(c))
            {
                var callLine = line;
                var start = i;
                while (i < span.Length && IsIdentifierPart(span[i]))
                {
                    i++;
                }

                var ident = span[start..i];
                var precededByDot = lastSignificantChar == '.';
                lastSignificantChar = ident[^1];

                if (!precededByDot && (ident.SequenceEqual("describe") || ident.SequenceEqual("suite")
                    || ident.SequenceEqual("it") || ident.SequenceEqual("test")))
                {
                    var isSuite = ident.SequenceEqual("describe") || ident.SequenceEqual("suite");
                    var saveI = i;
                    var saveLine = line;

                    if (TryReadJsCallTitle(span, ref i, ref line, out var title))
                    {
                        var parent = activeSuites.Count > 0 ? activeSuites[^1] : fileRoot;
                        if (isSuite)
                        {
                            var suite = new JsSuiteBuilder(title, callLine);
                            parent.ChildSuites.Add(suite);
                            pendingSuite = suite;
                        }
                        else
                        {
                            var fqn = activeSuites.Count == 0
                                ? title
                                : $"{string.Join(' ', activeSuites.Select(static s => s.Label))} {title}";
                            parent.Tests.Add((title, callLine, fqn));
                        }

                        lastSignificantChar = title.Length > 0 ? '"' : '(';
                        continue;
                    }

                    i = saveI;
                    line = saveLine;
                }

                continue;
            }

            lastSignificantChar = c;
            i++;
        }

        return fileRoot;
    }

    private static bool TryReadJsCallTitle(ReadOnlySpan<char> span, ref int i, ref int line, out string title)
    {
        title = string.Empty;
        SkipJsWhitespaceAndComments(span, ref i, ref line);

        // Allow modifier chains such as .only, .skip, .todo, .concurrent, .each(...)
        while (i < span.Length && span[i] == '.')
        {
            i++;
            SkipJsWhitespaceAndComments(span, ref i, ref line);
            var modStart = i;
            while (i < span.Length && IsIdentifierPart(span[i]))
            {
                i++;
            }

            var mod = span[modStart..i];
            if (mod.Length == 0)
            {
                return false;
            }

            SkipJsWhitespaceAndComments(span, ref i, ref line);
            if (mod.SequenceEqual("each") && i < span.Length && span[i] == '(')
            {
                SkipBalancedBracket(span, ref i, ref line, '(', ')', isCSharp: false);
                SkipJsWhitespaceAndComments(span, ref i, ref line);
            }
        }

        if (i >= span.Length || span[i] != '(')
        {
            return false;
        }

        i++; // consume '('
        SkipJsWhitespaceAndComments(span, ref i, ref line);

        if (i >= span.Length || span[i] is not ('"' or '\'' or '`'))
        {
            return false;
        }

        var quote = span[i];
        var strStart = i + 1;
        SkipJsString(span, ref i, ref line, quote);
        var strEnd = Math.Max(strStart, i - 1);
        title = UnescapeSimpleString(span[strStart..strEnd]);
        return title.Length > 0;
    }

    // -------------------------------------------------------------------------
    // Python Discovery
    // -------------------------------------------------------------------------

    private readonly record struct PythonClassFrame(string Name, int Indent, int LineNumber, List<(string Name, int LineNumber)> Tests);

    private WorkspaceTestNode? DiscoverPython(
        string workspaceRoot,
        List<string> pythonTestFiles,
        HashSet<string> pythonProjectDirs,
        CancellationToken ct)
    {
        if (pythonTestFiles.Count == 0)
        {
            return null;
        }

        List<WorkspaceTestNode> fileNodes = [];
        foreach (var file in pythonTestFiles.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadBoundedText(file, out var content))
            {
                continue;
            }

            var (classes, topLevelTests) = ScanPythonTests(content.AsSpan());
            if (classes.Count == 0 && topLevelTests.Count == 0)
            {
                continue;
            }

            var projectDir = FindNearestAncestorDir(Path.GetDirectoryName(file), workspaceRoot, pythonProjectDirs)
                ?? workspaceRoot;
            var relPath = MakeRelativeIdPath(workspaceRoot, file);
            List<WorkspaceTestNode> children = [];

            foreach (var cls in classes)
            {
                if (cls.Tests.Count == 0)
                {
                    continue;
                }

                List<WorkspaceTestNode> methodNodes = [with(capacity: cls.Tests.Count)];
                foreach (var (methodName, methodLine) in cls.Tests)
                {
                    var fqn = $"{relPath}::{cls.Name}::{methodName}";
                    methodNodes.Add(new WorkspaceTestNode(
                        Id: $"python:{fqn}@{methodLine}",
                        Label: methodName,
                        Detail: null,
                        Framework: WorkspaceTestFramework.Python,
                        ProjectOrSuitePath: projectDir,
                        FilePath: file,
                        LineNumber: methodLine,
                        FullyQualifiedName: fqn,
                        IsContainer: false,
                        Children: []));
                }

                var classFqn = $"{relPath}::{cls.Name}";
                children.Add(new WorkspaceTestNode(
                    Id: $"python:{classFqn}",
                    Label: cls.Name,
                    Detail: null,
                    Framework: WorkspaceTestFramework.Python,
                    ProjectOrSuitePath: projectDir,
                    FilePath: file,
                    LineNumber: cls.LineNumber,
                    FullyQualifiedName: classFqn,
                    IsContainer: true,
                    Children: methodNodes));
            }

            foreach (var (funcName, funcLine) in topLevelTests)
            {
                var fqn = $"{relPath}::{funcName}";
                children.Add(new WorkspaceTestNode(
                    Id: $"python:{fqn}@{funcLine}",
                    Label: funcName,
                    Detail: null,
                    Framework: WorkspaceTestFramework.Python,
                    ProjectOrSuitePath: projectDir,
                    FilePath: file,
                    LineNumber: funcLine,
                    FullyQualifiedName: fqn,
                    IsContainer: false,
                    Children: []));
            }

            if (children.Count == 0)
            {
                continue;
            }

            fileNodes.Add(new WorkspaceTestNode(
                Id: $"python:{relPath}",
                Label: Path.GetFileName(file),
                Detail: relPath,
                Framework: WorkspaceTestFramework.Python,
                ProjectOrSuitePath: projectDir,
                FilePath: file,
                LineNumber: 1,
                FullyQualifiedName: relPath,
                IsContainer: true,
                Children: children));
        }

        if (fileNodes.Count == 0)
        {
            return null;
        }

        return new WorkspaceTestNode(
            Id: "framework:python",
            Label: "Python",
            Detail: $"{fileNodes.Count} file(s)",
            Framework: WorkspaceTestFramework.Python,
            ProjectOrSuitePath: workspaceRoot,
            FilePath: null,
            LineNumber: 1,
            FullyQualifiedName: null,
            IsContainer: true,
            Children: fileNodes);
    }

    private static (List<PythonClassFrame> Classes, List<(string Name, int LineNumber)> TopLevelTests) ScanPythonTests(
        ReadOnlySpan<char> span)
    {
        List<PythonClassFrame> allClasses = [];
        List<PythonClassFrame> activeClasses = [];
        List<(string Name, int LineNumber)> topLevelTests = [];

        char? activeTripleQuote = null;
        var pos = 0;
        var lineNumber = 0;

        while (pos < span.Length)
        {
            lineNumber++;
            var relBreak = span[pos..].IndexOfAny(s_lineBreakChars);
            ReadOnlySpan<char> line;
            if (relBreak < 0)
            {
                line = span[pos..];
                pos = span.Length;
            }
            else
            {
                line = span.Slice(pos, relBreak);
                var breakIdx = pos + relBreak;
                pos = span[breakIdx] == '\r' && breakIdx + 1 < span.Length && span[breakIdx + 1] == '\n'
                    ? breakIdx + 2
                    : breakIdx + 1;
            }

            if (activeTripleQuote is not null)
            {
                UpdatePythonTripleQuoteState(line, ref activeTripleQuote);
                continue;
            }

            var indent = MeasurePythonIndent(line, out var contentStart);
            var trimmed = line[contentStart..];
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            while (activeClasses.Count > 0 && activeClasses[^1].Indent >= indent)
            {
                activeClasses.RemoveAt(activeClasses.Count - 1);
            }

            if (TryMatchPythonTestClass(trimmed, out var className))
            {
                var frame = new PythonClassFrame(className, indent, lineNumber, []);
                allClasses.Add(frame);
                activeClasses.Add(frame);
            }
            else if (TryMatchPythonTestDef(trimmed, out var funcName))
            {
                if (activeClasses.Count > 0 && indent > activeClasses[^1].Indent)
                {
                    activeClasses[^1].Tests.Add((funcName, lineNumber));
                }
                else
                {
                    topLevelTests.Add((funcName, lineNumber));
                }
            }

            UpdatePythonTripleQuoteState(trimmed, ref activeTripleQuote);
        }

        return (allClasses, topLevelTests);
    }

    private static int MeasurePythonIndent(ReadOnlySpan<char> line, out int contentStart)
    {
        var indent = 0;
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == ' ')
            {
                indent++;
                i++;
            }
            else if (line[i] == '\t')
            {
                indent += 4;
                i++;
            }
            else
            {
                break;
            }
        }

        contentStart = i;
        return indent;
    }

    private static bool TryMatchPythonTestClass(ReadOnlySpan<char> trimmed, out string className)
    {
        className = string.Empty;
        if (!trimmed.StartsWith("class", StringComparison.Ordinal) || trimmed.Length <= 6 || trimmed[5] is not (' ' or '\t'))
        {
            return false;
        }

        var i = 6;
        while (i < trimmed.Length && trimmed[i] is ' ' or '\t')
        {
            i++;
        }

        var start = i;
        while (i < trimmed.Length && IsIdentifierPart(trimmed[i]))
        {
            i++;
        }

        var name = trimmed[start..i];
        if (!name.StartsWith("Test", StringComparison.Ordinal))
        {
            return false;
        }

        while (i < trimmed.Length && trimmed[i] is ' ' or '\t')
        {
            i++;
        }

        if (i < trimmed.Length && trimmed[i] is ':' or '(')
        {
            className = name.ToString();
            return true;
        }

        return false;
    }

    private static bool TryMatchPythonTestDef(ReadOnlySpan<char> trimmed, out string funcName)
    {
        funcName = string.Empty;
        var rest = trimmed;

        if (rest.StartsWith("async", StringComparison.Ordinal) && rest.Length > 6 && rest[5] is ' ' or '\t')
        {
            rest = rest[6..].TrimStart(" \t");
        }

        if (!rest.StartsWith("def", StringComparison.Ordinal) || rest.Length <= 4 || rest[3] is not (' ' or '\t'))
        {
            return false;
        }

        var i = 4;
        while (i < rest.Length && rest[i] is ' ' or '\t')
        {
            i++;
        }

        var start = i;
        while (i < rest.Length && IsIdentifierPart(rest[i]))
        {
            i++;
        }

        var name = rest[start..i];
        if (!name.StartsWith("test_", StringComparison.Ordinal))
        {
            return false;
        }

        while (i < rest.Length && rest[i] is ' ' or '\t')
        {
            i++;
        }

        if (i < rest.Length && rest[i] == '(')
        {
            funcName = name.ToString();
            return true;
        }

        return false;
    }

    private static void UpdatePythonTripleQuoteState(ReadOnlySpan<char> line, ref char? activeTripleQuote)
    {
        var i = 0;
        while (i < line.Length)
        {
            if (activeTripleQuote is char quote)
            {
                if (line[i] == '\\')
                {
                    i += Math.Min(2, line.Length - i);
                    continue;
                }

                if (i + 2 < line.Length && line[i] == quote && line[i + 1] == quote && line[i + 2] == quote)
                {
                    activeTripleQuote = null;
                    i += 3;
                    continue;
                }

                i++;
                continue;
            }

            if (line[i] == '#')
            {
                return;
            }

            if (line[i] is '"' or '\'')
            {
                var q = line[i];
                if (i + 2 < line.Length && line[i + 1] == q && line[i + 2] == q)
                {
                    activeTripleQuote = q;
                    i += 3;
                    continue;
                }

                // Single-line string literal
                i++;
                while (i < line.Length)
                {
                    if (line[i] == '\\')
                    {
                        i += Math.Min(2, line.Length - i);
                        continue;
                    }

                    if (line[i] == q)
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            i++;
        }
    }

    // -------------------------------------------------------------------------
    // Go Discovery
    // -------------------------------------------------------------------------

    private WorkspaceTestNode? DiscoverGo(
        string workspaceRoot,
        List<string> goTestFiles,
        HashSet<string> goModDirs,
        CancellationToken ct)
    {
        if (goTestFiles.Count == 0)
        {
            return null;
        }

        List<WorkspaceTestNode> fileNodes = [];
        foreach (var file in goTestFiles.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadBoundedText(file, out var content))
            {
                continue;
            }

            var tests = ScanGoTests(content.AsSpan());
            if (tests.Count == 0)
            {
                continue;
            }

            var moduleDir = FindNearestAncestorDir(Path.GetDirectoryName(file), workspaceRoot, goModDirs)
                ?? Path.GetDirectoryName(file)
                ?? workspaceRoot;
            var relPath = MakeRelativeIdPath(workspaceRoot, file);

            List<WorkspaceTestNode> leafNodes = [with(capacity: tests.Count)];
            foreach (var (funcName, lineNumber) in tests)
            {
                leafNodes.Add(new WorkspaceTestNode(
                    Id: $"go:{relPath}:{funcName}@{lineNumber}",
                    Label: funcName,
                    Detail: null,
                    Framework: WorkspaceTestFramework.Go,
                    ProjectOrSuitePath: moduleDir,
                    FilePath: file,
                    LineNumber: lineNumber,
                    FullyQualifiedName: funcName,
                    IsContainer: false,
                    Children: []));
            }

            fileNodes.Add(new WorkspaceTestNode(
                Id: $"go:{relPath}",
                Label: Path.GetFileName(file),
                Detail: relPath,
                Framework: WorkspaceTestFramework.Go,
                ProjectOrSuitePath: moduleDir,
                FilePath: file,
                LineNumber: 1,
                FullyQualifiedName: relPath,
                IsContainer: true,
                Children: leafNodes));
        }

        if (fileNodes.Count == 0)
        {
            return null;
        }

        return new WorkspaceTestNode(
            Id: "framework:go",
            Label: "Go",
            Detail: $"{fileNodes.Count} file(s)",
            Framework: WorkspaceTestFramework.Go,
            ProjectOrSuitePath: workspaceRoot,
            FilePath: null,
            LineNumber: 1,
            FullyQualifiedName: null,
            IsContainer: true,
            Children: fileNodes);
    }

    private static List<(string FuncName, int LineNumber)> ScanGoTests(ReadOnlySpan<char> span)
    {
        List<(string FuncName, int LineNumber)> results = [];
        var i = 0;
        var line = 1;
        var braceDepth = 0;

        while (i < span.Length)
        {
            var c = span[i];
            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < span.Length)
            {
                if (span[i + 1] == '/')
                {
                    SkipToEndOfLine(span, ref i);
                    continue;
                }

                if (span[i + 1] == '*')
                {
                    SkipBlockComment(span, ref i, ref line, nested: false);
                    continue;
                }
            }

            if (c == '"')
            {
                SkipSimpleQuoted(span, ref i, ref line, '"');
                continue;
            }

            if (c == '\'')
            {
                SkipSimpleQuoted(span, ref i, ref line, '\'');
                continue;
            }

            if (c == '`')
            {
                i++;
                while (i < span.Length)
                {
                    if (span[i] == '\n')
                    {
                        line++;
                    }

                    if (span[i] == '`')
                    {
                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            if (c == '{')
            {
                braceDepth++;
                i++;
                continue;
            }

            if (c == '}')
            {
                braceDepth = Math.Max(0, braceDepth - 1);
                i++;
                continue;
            }

            if (braceDepth == 0 && IsIdentifierStart(c))
            {
                var funcLine = line;
                var start = i;
                while (i < span.Length && IsIdentifierPart(span[i]))
                {
                    i++;
                }

                var ident = span[start..i];
                if (ident.SequenceEqual("func"))
                {
                    SkipJsWhitespaceAndComments(span, ref i, ref line);
                    var name = ReadSingleIdentifier(span, ref i);
                    if (IsGoTestFunctionName(name))
                    {
                        SkipJsWhitespaceAndComments(span, ref i, ref line);
                        if (i < span.Length && span[i] == '(')
                        {
                            var paramStart = i;
                            SkipBalancedBracket(span, ref i, ref line, '(', ')', isCSharp: false);
                            var paramSlice = span[paramStart..i];
                            if (IsGoTestingTParameter(paramSlice))
                            {
                                results.Add((name, funcLine));
                            }
                        }
                    }
                }

                continue;
            }

            i++;
        }

        return results;
    }

    private static bool IsGoTestFunctionName(string name)
    {
        if (!name.StartsWith("Test", StringComparison.Ordinal))
        {
            return false;
        }

        // Go spec: TestXxx where first rune after Test is not a lowercase ASCII letter.
        return name.Length == 4 || name[4] is not (>= 'a' and <= 'z');
    }

    private static bool IsGoTestingTParameter(ReadOnlySpan<char> paramSlice) =>
        paramSlice.Contains("*testing.T", StringComparison.Ordinal)
        || (paramSlice.Contains('*') && paramSlice.Contains("testing.T", StringComparison.Ordinal));

    // -------------------------------------------------------------------------
    // Rust Discovery
    // -------------------------------------------------------------------------

    private WorkspaceTestNode? DiscoverRust(
        string workspaceRoot,
        List<string> rustFiles,
        HashSet<string> cargoTomlDirs,
        CancellationToken ct)
    {
        if (rustFiles.Count == 0)
        {
            return null;
        }

        List<WorkspaceTestNode> fileNodes = [];
        foreach (var file in rustFiles.OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadBoundedText(file, out var content))
            {
                continue;
            }

            if (!content.AsSpan().Contains("test", StringComparison.Ordinal))
            {
                continue;
            }

            var tests = ScanRustTests(content.AsSpan());
            if (tests.Count == 0)
            {
                continue;
            }

            var crateDir = FindNearestAncestorDir(Path.GetDirectoryName(file), workspaceRoot, cargoTomlDirs)
                ?? Path.GetDirectoryName(file)
                ?? workspaceRoot;
            var relPath = MakeRelativeIdPath(workspaceRoot, file);

            List<WorkspaceTestNode> leafNodes = [with(capacity: tests.Count)];
            foreach (var (fnName, fqn, lineNumber) in tests)
            {
                leafNodes.Add(new WorkspaceTestNode(
                    Id: $"rust:{relPath}:{fqn}@{lineNumber}",
                    Label: fnName,
                    Detail: fqn != fnName ? fqn : null,
                    Framework: WorkspaceTestFramework.Rust,
                    ProjectOrSuitePath: crateDir,
                    FilePath: file,
                    LineNumber: lineNumber,
                    FullyQualifiedName: fqn,
                    IsContainer: false,
                    Children: []));
            }

            fileNodes.Add(new WorkspaceTestNode(
                Id: $"rust:{relPath}",
                Label: Path.GetFileName(file),
                Detail: relPath,
                Framework: WorkspaceTestFramework.Rust,
                ProjectOrSuitePath: crateDir,
                FilePath: file,
                LineNumber: 1,
                FullyQualifiedName: relPath,
                IsContainer: true,
                Children: leafNodes));
        }

        if (fileNodes.Count == 0)
        {
            return null;
        }

        return new WorkspaceTestNode(
            Id: "framework:rust",
            Label: "Rust",
            Detail: $"{fileNodes.Count} file(s)",
            Framework: WorkspaceTestFramework.Rust,
            ProjectOrSuitePath: workspaceRoot,
            FilePath: null,
            LineNumber: 1,
            FullyQualifiedName: null,
            IsContainer: true,
            Children: fileNodes);
    }

    private readonly record struct RustScope(string? ModName);

    private static List<(string FnName, string Fqn, int LineNumber)> ScanRustTests(ReadOnlySpan<char> span)
    {
        List<(string FnName, string Fqn, int LineNumber)> results = [];
        Stack<RustScope> scopes = [];
        string? pendingModName = null;
        var hasTestAttr = false;

        var i = 0;
        var line = 1;

        while (i < span.Length)
        {
            var c = span[i];
            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < span.Length)
            {
                if (span[i + 1] == '/')
                {
                    SkipToEndOfLine(span, ref i);
                    continue;
                }

                if (span[i + 1] == '*')
                {
                    SkipBlockComment(span, ref i, ref line, nested: true);
                    continue;
                }
            }

            if (c == '"')
            {
                SkipSimpleQuoted(span, ref i, ref line, '"');
                continue;
            }

            // Rust raw string r#"..."# / br#"..."#
            if ((c == 'r' || (c == 'b' && i + 1 < span.Length && span[i + 1] == 'r'))
                && TrySkipRustRawString(span, ref i, ref line))
            {
                continue;
            }

            if (c == '#' && i + 1 < span.Length && span[i + 1] == '[')
            {
                i++; // point at '['
                var attrStart = i;
                SkipBalancedBracket(span, ref i, ref line, '[', ']', isCSharp: false);
                var attrSpan = span[attrStart..i];
                if (IsRustTestAttribute(attrSpan))
                {
                    hasTestAttr = true;
                }

                continue;
            }

            if (c == '{')
            {
                scopes.Push(new RustScope(pendingModName));
                pendingModName = null;
                hasTestAttr = false;
                i++;
                continue;
            }

            if (c == '}')
            {
                if (scopes.Count > 0)
                {
                    scopes.Pop();
                }

                hasTestAttr = false;
                i++;
                continue;
            }

            if (c == ';')
            {
                pendingModName = null;
                hasTestAttr = false;
                i++;
                continue;
            }

            if (IsIdentifierStart(c))
            {
                var startLine = line;
                var start = i;
                while (i < span.Length && IsIdentifierPart(span[i]))
                {
                    i++;
                }

                var ident = span[start..i];
                if (ident.SequenceEqual("mod"))
                {
                    SkipJsWhitespaceAndComments(span, ref i, ref line);
                    var modName = ReadSingleIdentifier(span, ref i);
                    if (!string.IsNullOrEmpty(modName))
                    {
                        pendingModName = modName;
                    }

                    hasTestAttr = false;
                    continue;
                }

                if (ident.SequenceEqual("fn") && hasTestAttr)
                {
                    SkipJsWhitespaceAndComments(span, ref i, ref line);
                    var fnLine = line;
                    var fnName = ReadSingleIdentifier(span, ref i);
                    if (!string.IsNullOrEmpty(fnName))
                    {
                        var fqn = BuildRustFqn(scopes, fnName);
                        results.Add((fnName, fqn, fnLine > 0 ? fnLine : startLine));
                    }

                    hasTestAttr = false;
                    continue;
                }

                if (ident.SequenceEqual("struct") || ident.SequenceEqual("enum")
                    || ident.SequenceEqual("trait") || ident.SequenceEqual("impl")
                    || ident.SequenceEqual("type") || ident.SequenceEqual("const") || ident.SequenceEqual("static"))
                {
                    hasTestAttr = false;
                }

                continue;
            }

            i++;
        }

        return results;
    }

    private static bool IsRustTestAttribute(ReadOnlySpan<char> attrSpan)
    {
        if (attrSpan.Length < 2)
        {
            return false;
        }

        var inner = attrSpan[1..^1].Trim();
        // Strip optional attribute arguments e.g. tokio::test(flavor = "multi_thread") -> tokio::test
        var parenIdx = inner.IndexOf('(');
        var path = (parenIdx >= 0 ? inner[..parenIdx] : inner).Trim();

        if (path.SequenceEqual("test") || path.SequenceEqual("rstest"))
        {
            return true;
        }

        return path.EndsWith("::test", StringComparison.Ordinal);
    }

    private static string BuildRustFqn(Stack<RustScope> scopes, string fnName)
    {
        List<string> mods = [];
        foreach (var s in scopes)
        {
            if (!string.IsNullOrEmpty(s.ModName))
            {
                mods.Add(s.ModName);
            }
        }

        if (mods.Count == 0)
        {
            return fnName;
        }

        mods.Reverse();
        mods.Add(fnName);
        return string.Join("::", mods);
    }

    private static bool TrySkipRustRawString(ReadOnlySpan<char> span, ref int i, ref int line)
    {
        var pos = i;
        if (pos > 0 && IsIdentifierPart(span[pos - 1]))
        {
            return false;
        }

        if (span[pos] == 'b' && pos + 1 < span.Length && span[pos + 1] == 'r')
        {
            pos += 2;
        }
        else if (span[pos] == 'r')
        {
            pos++;
        }
        else
        {
            return false;
        }

        var hashes = 0;
        while (pos < span.Length && span[pos] == '#')
        {
            hashes++;
            pos++;
        }

        if (pos >= span.Length || span[pos] != '"')
        {
            return false;
        }

        pos++; // consume opening '"'
        while (pos < span.Length)
        {
            if (span[pos] == '\n')
            {
                line++;
            }

            if (span[pos] == '"')
            {
                var closingHashes = 0;
                while (pos + 1 + closingHashes < span.Length
                    && closingHashes < hashes
                    && span[pos + 1 + closingHashes] == '#')
                {
                    closingHashes++;
                }

                if (closingHashes == hashes)
                {
                    i = pos + 1 + hashes;
                    return true;
                }
            }

            pos++;
        }

        i = span.Length;
        return true;
    }

    // -------------------------------------------------------------------------
    // Shared File, Path, and Lexer Utilities
    // -------------------------------------------------------------------------

    private bool TryReadBoundedText(string filePath, out string content)
    {
        content = string.Empty;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length > _options.MaxFileSizeBytes)
            {
                return false;
            }

            content = File.ReadAllText(filePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsJsOrTsTestFile(string fileName, string ext)
    {
        if (string.IsNullOrEmpty(ext) || !s_jsTestExtensions.Contains(ext))
        {
            return false;
        }

        var stem = fileName.AsSpan(0, fileName.Length - ext.Length);
        return stem.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith(".spec", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPythonTestFile(string fileName, string ext)
    {
        if (!string.Equals(ext, ".py", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = fileName.AsSpan(0, fileName.Length - ext.Length);
        return stem.StartsWith("test_", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindNearestAncestorValue(
        string? startDir,
        string workspaceRoot,
        Dictionary<string, string> lookup)
    {
        var current = startDir;
        while (!string.IsNullOrEmpty(current))
        {
            if (lookup.TryGetValue(current, out var value))
            {
                return value;
            }

            if (string.Equals(current, workspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        return null;
    }

    private static string? FindNearestAncestorDir(
        string? startDir,
        string workspaceRoot,
        HashSet<string> dirs)
    {
        var current = startDir;
        while (!string.IsNullOrEmpty(current))
        {
            if (dirs.Contains(current))
            {
                return current;
            }

            if (string.Equals(current, workspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        return null;
    }

    private static string MakeRelativeIdPath(string workspaceRoot, string fullPath)
    {
        var rel = Path.GetRelativePath(workspaceRoot, fullPath).Replace('\\', '/');
        return rel == "." ? Path.GetFileName(fullPath) : rel;
    }

    private static string ExtractShortName(string qualifiedName)
    {
        var idx = qualifiedName.LastIndexOf('.');
        return idx >= 0 ? qualifiedName[(idx + 1)..] : qualifiedName;
    }

    private static int CompareLabel(string a, string b)
    {
        var cmp = StringComparer.OrdinalIgnoreCase.Compare(a, b);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a, b);
    }

    private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsIdentifierPart(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool MatchesKeywordAt(ReadOnlySpan<char> span, int index, string keyword)
    {
        if (index + keyword.Length > span.Length)
        {
            return false;
        }

        if (!span.Slice(index, keyword.Length).SequenceEqual(keyword))
        {
            return false;
        }

        var after = index + keyword.Length;
        return after >= span.Length || !IsIdentifierPart(span[after]);
    }

    private static string ReadSingleIdentifier(ReadOnlySpan<char> span, ref int i)
    {
        var start = i;
        if (i < span.Length && span[i] == '@')
        {
            i++;
        }

        if (i >= span.Length || !IsIdentifierStart(span[i]))
        {
            i = start;
            return string.Empty;
        }

        var nameStart = i;
        while (i < span.Length && IsIdentifierPart(span[i]))
        {
            i++;
        }

        return span[nameStart..i].ToString();
    }

    private static string ReadDottedIdentifier(ReadOnlySpan<char> span, ref int i, ref int line)
    {
        var start = i;
        while (i < span.Length)
        {
            if (IsIdentifierPart(span[i]) || span[i] == '.')
            {
                i++;
                continue;
            }

            if (span[i] == '\n')
            {
                line++;
                break;
            }

            break;
        }

        return span[start..i].Trim('.').ToString();
    }

    private static bool TrySkipAngleBrackets(ReadOnlySpan<char> span, ref int i, ref int line)
    {
        if (i >= span.Length || span[i] != '<')
        {
            return false;
        }

        var depth = 0;
        var pos = i;
        var ln = line;
        while (pos < span.Length)
        {
            var c = span[pos];
            if (c == '<')
            {
                depth++;
                pos++;
            }
            else if (c == '>')
            {
                depth--;
                pos++;
                if (depth == 0)
                {
                    i = pos;
                    line = ln;
                    return true;
                }
            }
            else if (c is ';' or '{' or '}' or '(' or ')')
            {
                return false;
            }
            else
            {
                if (c == '\n')
                {
                    ln++;
                }

                pos++;
            }
        }

        return false;
    }

    private static bool TrySkipCSharpTriviaOrLiteral(ReadOnlySpan<char> span, ref int i, ref int line)
    {
        var c = span[i];
        if (c == '/' && i + 1 < span.Length)
        {
            if (span[i + 1] == '/')
            {
                SkipToEndOfLine(span, ref i);
                return true;
            }

            if (span[i + 1] == '*')
            {
                SkipBlockComment(span, ref i, ref line, nested: false);
                return true;
            }
        }

        // C# raw string literal ("""...""", $"""...""")
        if (c is '$' or '"')
        {
            var pos = i;
            while (pos < span.Length && span[pos] == '$')
            {
                pos++;
            }

            if (pos < span.Length && span[pos] == '"')
            {
                var quotes = 0;
                while (pos + quotes < span.Length && span[pos + quotes] == '"')
                {
                    quotes++;
                }

                if (quotes >= 3)
                {
                    i = pos + quotes;
                    while (i < span.Length)
                    {
                        if (span[i] == '\n')
                        {
                            line++;
                        }

                        if (span[i] == '"')
                        {
                            var closeCount = 0;
                            while (i + closeCount < span.Length && span[i + closeCount] == '"')
                            {
                                closeCount++;
                            }

                            i += closeCount;
                            if (closeCount >= quotes)
                            {
                                return true;
                            }

                            continue;
                        }

                        i++;
                    }

                    return true;
                }
            }
        }

        // C# verbatim string (@"...", $@"...", @$"...")
        if ((c == '@' && i + 1 < span.Length && span[i + 1] == '"')
            || (i + 2 < span.Length && ((c == '$' && span[i + 1] == '@') || (c == '@' && span[i + 1] == '$')) && span[i + 2] == '"'))
        {
            i += c == '@' && span[i + 1] == '"' ? 2 : 3;
            while (i < span.Length)
            {
                if (span[i] == '\n')
                {
                    line++;
                }

                if (span[i] == '"')
                {
                    if (i + 1 < span.Length && span[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }

                    i++;
                    return true;
                }

                i++;
            }

            return true;
        }

        if (c == '"' || c == '\'')
        {
            SkipSimpleQuoted(span, ref i, ref line, c);
            return true;
        }

        return false;
    }

    private static void SkipCSharpWhitespaceAndComments(ReadOnlySpan<char> span, ref int i, ref int line)
    {
        while (i < span.Length)
        {
            if (span[i] == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(span[i]))
            {
                i++;
                continue;
            }

            if (span[i] == '/' && i + 1 < span.Length)
            {
                if (span[i + 1] == '/')
                {
                    SkipToEndOfLine(span, ref i);
                    continue;
                }

                if (span[i + 1] == '*')
                {
                    SkipBlockComment(span, ref i, ref line, nested: false);
                    continue;
                }
            }

            break;
        }
    }

    private static void SkipJsWhitespaceAndComments(ReadOnlySpan<char> span, ref int i, ref int line) =>
        SkipCSharpWhitespaceAndComments(span, ref i, ref line);

    private static void SkipBalancedBracket(
        ReadOnlySpan<char> span,
        ref int i,
        ref int line,
        char open,
        char close,
        bool isCSharp)
    {
        if (i >= span.Length || span[i] != open)
        {
            return;
        }

        var depth = 0;
        while (i < span.Length)
        {
            var c = span[i];
            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (isCSharp)
            {
                if (TrySkipCSharpTriviaOrLiteral(span, ref i, ref line))
                {
                    continue;
                }
            }
            else
            {
                if (c == '/' && i + 1 < span.Length)
                {
                    if (span[i + 1] == '/')
                    {
                        SkipToEndOfLine(span, ref i);
                        continue;
                    }

                    if (span[i + 1] == '*')
                    {
                        SkipBlockComment(span, ref i, ref line, nested: false);
                        continue;
                    }
                }

                if (c is '"' or '\'' or '`')
                {
                    SkipJsString(span, ref i, ref line, c);
                    continue;
                }
            }

            if (c == open)
            {
                depth++;
                i++;
            }
            else if (c == close)
            {
                depth--;
                i++;
                if (depth == 0)
                {
                    return;
                }
            }
            else
            {
                i++;
            }
        }
    }

    private static void SkipToEndOfLine(ReadOnlySpan<char> span, ref int i)
    {
        while (i < span.Length && span[i] != '\n')
        {
            i++;
        }
    }

    private static void SkipBlockComment(ReadOnlySpan<char> span, ref int i, ref int line, bool nested)
    {
        i += 2; // consume "/*"
        var depth = 1;
        while (i < span.Length && depth > 0)
        {
            if (span[i] == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (nested && span[i] == '/' && i + 1 < span.Length && span[i + 1] == '*')
            {
                depth++;
                i += 2;
                continue;
            }

            if (span[i] == '*' && i + 1 < span.Length && span[i + 1] == '/')
            {
                depth--;
                i += 2;
                continue;
            }

            i++;
        }
    }

    private static void SkipSimpleQuoted(ReadOnlySpan<char> span, ref int i, ref int line, char quote)
    {
        i++; // consume opening quote
        while (i < span.Length)
        {
            var c = span[i];
            if (c == '\\')
            {
                i += Math.Min(2, span.Length - i);
                continue;
            }

            if (c == '\n')
            {
                line++;
                i++;
                return;
            }

            if (c == quote)
            {
                i++;
                return;
            }

            i++;
        }
    }

    private static void SkipJsString(ReadOnlySpan<char> span, ref int i, ref int line, char quote)
    {
        i++; // consume opening quote
        while (i < span.Length)
        {
            var c = span[i];
            if (c == '\\')
            {
                if (i + 1 < span.Length && span[i + 1] == '\n')
                {
                    line++;
                }

                i += Math.Min(2, span.Length - i);
                continue;
            }

            if (c == '\n')
            {
                line++;
                if (quote != '`')
                {
                    i++;
                    return;
                }

                i++;
                continue;
            }

            if (c == quote)
            {
                i++;
                return;
            }

            i++;
        }
    }

    private static string UnescapeSimpleString(ReadOnlySpan<char> raw)
    {
        if (!raw.Contains('\\'))
        {
            return raw.ToString();
        }

        Span<char> stackBuf = raw.Length <= 256 ? stackalloc char[raw.Length] : [];
        char[]? rented = raw.Length > 256 ? ArrayPool<char>.Shared.Rent(raw.Length) : null;
        var dest = rented is not null ? rented.AsSpan(0, raw.Length) : stackBuf;
        try
        {
            var written = 0;
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '\\' && i + 1 < raw.Length)
                {
                    i++;
                    dest[written++] = raw[i] switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => raw[i],
                    };
                }
                else
                {
                    dest[written++] = raw[i];
                }
            }

            return new string(dest[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }
}
