using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AwA.Code.Core.LanguageServices;

namespace AwA.Code.Core.Tasks;

/// <summary>
/// A single parsed diagnostic problem produced by a <see cref="TaskProblemMatcher"/> from task output.
/// </summary>
public sealed record TaskMatchedProblem(
    string FilePath,
    Uri DocumentUri,
    WorkspaceDiagnosticEntry Entry,
    string MatcherName,
    string RawLine);

/// <summary>
/// Streaming, chunk-safe line splitter supporting UTF-8 byte chunks, char spans,
/// cross-chunk <c>\r\n</c> / <c>\n</c> / <c>\r</c> boundaries, and EOF flush.
/// </summary>
public sealed class TaskIncrementalLineBuffer
{
    private const int MaxBufferedLineChars = 1_048_576;

    private readonly StringBuilder buffer = new(256);
    private readonly Decoder utf8Decoder = Encoding.UTF8.GetDecoder();
    private bool pendingCarriageReturn;

    public void FeedBytes(ReadOnlySpan<byte> bytes, Action<string> onLine)
    {
        ArgumentNullException.ThrowIfNull(onLine);
        if (bytes.IsEmpty)
            return;

        int maxCharCount = Encoding.UTF8.GetMaxCharCount(bytes.Length);
        char[] rented = ArrayPool<char>.Shared.Rent(maxCharCount);
        try
        {
            int decoded = utf8Decoder.GetChars(bytes, rented, flush: false);
            if (decoded > 0)
                FeedChars(rented.AsSpan(0, decoded), onLine);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    public void FeedChars(ReadOnlySpan<char> chars, Action<string> onLine)
    {
        ArgumentNullException.ThrowIfNull(onLine);
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (pendingCarriageReturn)
            {
                pendingCarriageReturn = false;
                if (c == '\n')
                    continue;
            }

            if (c == '\r')
            {
                EmitCurrentLine(onLine);
                pendingCarriageReturn = true;
                continue;
            }

            if (c == '\n')
            {
                EmitCurrentLine(onLine);
                continue;
            }

            if (buffer.Length < MaxBufferedLineChars)
                buffer.Append(c);
        }
    }

    public void Flush(Action<string> onLine)
    {
        ArgumentNullException.ThrowIfNull(onLine);
        Span<char> tail = stackalloc char[4];
        int flushed = utf8Decoder.GetChars(ReadOnlySpan<byte>.Empty, tail, flush: true);
        if (flushed > 0)
            FeedChars(tail[..flushed], onLine);

        pendingCarriageReturn = false;
        if (buffer.Length > 0)
            EmitCurrentLine(onLine);
    }

    public void Reset()
    {
        buffer.Clear();
        if (buffer.Capacity > 8192)
            buffer.Capacity = 256;
        utf8Decoder.Reset();
        pendingCarriageReturn = false;
    }

    private void EmitCurrentLine(Action<string> onLine)
    {
        var line = buffer.ToString();
        buffer.Clear();
        if (buffer.Capacity > 8192)
            buffer.Capacity = 256;
        onLine(line);
    }
}

/// <summary>
/// Built-in VS Code problem matcher registry (<c>$tsc</c>, <c>$tsc-watch</c>, <c>$msCompile</c>,
/// <c>$gcc</c>, <c>$eslint-compact</c>, <c>$python</c>).
/// </summary>
public static class TaskProblemMatcherCatalog
{
    public const string Tsc = "$tsc";
    public const string TscWatch = "$tsc-watch";
    public const string MsCompile = "$msCompile";
    public const string Gcc = "$gcc";
    public const string EslintCompact = "$eslint-compact";
    public const string Python = "$python";

    private static readonly TaskBackgroundPattern TscWatchBackground = new(
        ActiveOnStart: false,
        BeginsPattern: @"^\s*(?:\d{1,2}:\d{2}:\d{2}\s*(?:AM|PM)?\s*-\s*)?(?:File change detected\. Starting incremental compilation\.\.\.|Starting compilation in watch mode\.\.\.)",
        EndsPattern: @"^\s*(?:\d{1,2}:\d{2}:\d{2}\s*(?:AM|PM)?\s*-\s*)?Found\s+\d+\s+errors?\. Watching for file changes\.");

    private static readonly HashSet<string> BuiltInNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        Tsc,
        TscWatch,
        MsCompile,
        Gcc,
        EslintCompact,
        Python,
    ];

    public static bool IsKnownBuiltIn(string? name) =>
        !string.IsNullOrWhiteSpace(name) && BuiltInNames.Contains(name.Trim());

    public static bool TryGetBuiltInBackgroundPattern(string name, out TaskBackgroundPattern? background)
    {
        if (string.Equals(name.Trim(), TscWatch, StringComparison.OrdinalIgnoreCase))
        {
            background = TscWatchBackground;
            return true;
        }

        background = null;
        return false;
    }
}

/// <summary>
/// Streaming problem matcher that strips ANSI escape codes, incrementally splits chunked output,
/// matches built-in VS Code and custom regex patterns, resolves relative paths against the workspace root,
/// and normalizes 1-based line and column coordinates.
/// </summary>
public sealed partial class TaskProblemMatcher
{
    private const int RegexTimeoutMs = 250;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(RegexTimeoutMs);

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex AnsiEscapeRegex();

    // $tsc classic: file.ts(10,5): error TS2322: message  (and optional endLine,endCol)
    [GeneratedRegex(@"^\s*(.+?)\((\d+)(?:,(\d+))?(?:,(\d+),(\d+))?\)\s*:\s*(error|warning|info|message)\s+(TS\d+)\s*:\s*(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex TscClassicRegex();

    // $tsc pretty: file.ts:10:5 - error TS2322: message
    [GeneratedRegex(@"^\s*(.+?):(\d+):(\d+)\s*-\s*(error|warning|info|message)\s+(TS\d+)\s*:\s*(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex TscPrettyRegex();

    // $msCompile: Program.cs(12,9): error CS0103: message [App.csproj]
    [GeneratedRegex(@"^\s*(?:\d+>)?([^\r\n(]+?)\((\d+)(?:,(\d+))?(?:,(\d+),(\d+))?\)\s*:\s*(error|warning|info)(?:\s+([A-Za-z][A-Za-z0-9]*))?\s*:\s*(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex MsCompileRegex();

    // $gcc / clang: main.cpp:8:12: error: message [-Wflag]
    [GeneratedRegex(@"^\s*(.+?):(\d+)(?::(\d+))?:\s+(fatal error|error|warning|note):\s+(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex GccRegex();

    [GeneratedRegex(@"\s+\[(-W[^\]]+)\]\s*$", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex GccTrailingFlagRegex();

    // $eslint-compact: file.js: line 3, col 5, Error - message (rule)
    [GeneratedRegex(@"^\s*(.+?):\s*line\s+(\d+),\s*col\s+(\d+),\s*(Error|Warning)\s*-\s*(.+?)(?:\s+\(([^()]+)\))?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex EslintCompactRegex();

    // $python typecheck/linter: path.py:10:5 - error: message (rule)  OR  path.py:10:5: error: message
    [GeneratedRegex(@"^\s*(.+?):(\d+)(?::(\d+))?\s*(?:-\s*|:\s*)(error|warning|information|info|note)\s*:\s*(.+?)(?:\s+\(([^()]+)\))?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeoutMs)]
    private static partial Regex PythonDiagnosticRegex();

    // $python traceback: File "path.py", line 10[, in func]
    [GeneratedRegex(@"^\s*File\s+""([^""]+)"",\s+line\s+(\d+)(?:,\s+in\s+(.+?))?\s*$", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex PythonTracebackRegex();

    private readonly string workspaceRoot;
    private readonly TaskFileLocationKind fileLocationKind;
    private readonly string fileLocationBase;
    private readonly string? defaultSource;
    private readonly WorkspaceDiagnosticSeverity defaultSeverity;
    private readonly IReadOnlyList<IPatternRule> rules;
    private readonly TaskIncrementalLineBuffer lineBuffer = new();

    public string Name { get; }

    private TaskProblemMatcher(
        string name,
        string workspaceRoot,
        TaskFileLocationKind fileLocationKind,
        string fileLocationBase,
        string? defaultSource,
        WorkspaceDiagnosticSeverity defaultSeverity,
        IReadOnlyList<IPatternRule> rules)
    {
        Name = name;
        this.workspaceRoot = workspaceRoot;
        this.fileLocationKind = fileLocationKind;
        this.fileLocationBase = fileLocationBase;
        this.defaultSource = defaultSource;
        this.defaultSeverity = defaultSeverity;
        this.rules = rules;
    }

    public static string StripAnsi(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\x1B') < 0)
            return text;

        try
        {
            return AnsiEscapeRegex().Replace(text, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    public static bool TryCreate(
        TaskProblemMatcherSpec spec,
        string workspaceRoot,
        out TaskProblemMatcher? matcher)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        var normalizedRoot = NormalizeDirectory(workspaceRoot);
        var effectiveBase = string.IsNullOrWhiteSpace(spec.FileLocationBase)
            ? normalizedRoot
            : ResolveBaseDirectory(spec.FileLocationBase, normalizedRoot);

        var rules = new List<IPatternRule>();
        string? effectiveName = spec.Name ?? spec.BaseName ?? spec.Owner ?? "custom";
        string? effectiveSource = spec.Source;

        if (spec.Pattern is not null)
        {
            if (!TryCompileCustomPattern(spec.Pattern, out var customRule))
            {
                matcher = null;
                return false;
            }
            rules.Add(customRule!);
            effectiveSource ??= spec.Owner ?? "task";
        }
        else
        {
            var builtInName = spec.Name ?? spec.BaseName;
            if (string.IsNullOrWhiteSpace(builtInName) ||
                !TryBuildBuiltInRules(builtInName, out var builtInRules, out var builtInSource, out var canonicalName))
            {
                matcher = null;
                return false;
            }

            rules.AddRange(builtInRules);
            effectiveSource ??= builtInSource;
            effectiveName = canonicalName;
        }

        matcher = new TaskProblemMatcher(
            name: effectiveName,
            workspaceRoot: normalizedRoot,
            fileLocationKind: spec.FileLocationKind,
            fileLocationBase: effectiveBase,
            defaultSource: effectiveSource,
            defaultSeverity: spec.DefaultSeverity,
            rules: rules);
        return true;
    }

    public static TaskProblemMatcher CreateBuiltIn(string builtInName, string workspaceRoot)
    {
        if (!TryCreate(TaskProblemMatcherSpec.FromName(builtInName), workspaceRoot, out var matcher) || matcher is null)
            throw new ArgumentException($"Unknown built-in problem matcher '{builtInName}'.", nameof(builtInName));
        return matcher;
    }

    /// <summary>
    /// Feeds a chunk of characters into the incremental line buffer and collects any matched problems.
    /// </summary>
    public IReadOnlyList<TaskMatchedProblem> FeedChunk(ReadOnlySpan<char> chunk)
    {
        List<TaskMatchedProblem>? matched = null;
        lineBuffer.FeedChars(chunk, line =>
        {
            if (TryMatchLine(line, out var problem) && problem is not null)
            {
                matched ??= [];
                matched.Add(problem);
            }
        });
        return matched ?? (IReadOnlyList<TaskMatchedProblem>)[];
    }

    /// <summary>
    /// Feeds a chunk of UTF-8 bytes into the incremental line buffer and collects any matched problems.
    /// </summary>
    public IReadOnlyList<TaskMatchedProblem> FeedBytes(ReadOnlySpan<byte> chunk)
    {
        List<TaskMatchedProblem>? matched = null;
        lineBuffer.FeedBytes(chunk, line =>
        {
            if (TryMatchLine(line, out var problem) && problem is not null)
            {
                matched ??= [];
                matched.Add(problem);
            }
        });
        return matched ?? (IReadOnlyList<TaskMatchedProblem>)[];
    }

    /// <summary>
    /// Flushes any trailing partial line (no trailing newline) and matches it.
    /// </summary>
    public IReadOnlyList<TaskMatchedProblem> Flush()
    {
        List<TaskMatchedProblem>? matched = null;
        lineBuffer.Flush(line =>
        {
            if (TryMatchLine(line, out var problem) && problem is not null)
            {
                matched ??= [];
                matched.Add(problem);
            }
        });
        return matched ?? (IReadOnlyList<TaskMatchedProblem>)[];
    }

    /// <summary>
    /// Matches a single complete output line (ANSI codes are stripped automatically).
    /// </summary>
    public bool TryMatchLine(string rawLine, out TaskMatchedProblem? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(rawLine))
            return false;

        var cleanLine = StripAnsi(rawLine);
        return TryMatchLine(rawLine, cleanLine, out problem);
    }

    internal bool TryMatchLine(string rawLine, string cleanLine, out TaskMatchedProblem? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(cleanLine))
            return false;

        for (int i = 0; i < rules.Count; i++)
        {
            RawProblemMatch? raw;
            try
            {
                raw = rules[i].TryMatch(cleanLine, defaultSeverity, defaultSource);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            if (raw is null || string.IsNullOrWhiteSpace(raw.FilePath))
                continue;

            var resolvedPath = ResolveProblemFilePath(raw.FilePath);
            if (resolvedPath is null)
                continue;

            Uri uri;
            try
            {
                uri = new Uri(resolvedPath);
            }
            catch (UriFormatException)
            {
                continue;
            }

            int startLine = Math.Max(1, raw.StartLine);
            int startCol = Math.Max(1, raw.StartColumn);
            int endLine = Math.Max(startLine, raw.EndLine ?? startLine);
            int endCol = raw.EndColumn.HasValue ? Math.Max(1, raw.EndColumn.Value) : startCol;
            if (endLine == startLine && endCol < startCol)
                endCol = startCol;

            var entry = new WorkspaceDiagnosticEntry(
                StartLineNumber: startLine,
                StartColumn: startCol,
                EndLineNumber: endLine,
                EndColumn: endCol,
                Severity: raw.Severity,
                Message: raw.Message,
                Source: raw.Source ?? defaultSource,
                Code: raw.Code);

            problem = new TaskMatchedProblem(
                FilePath: resolvedPath,
                DocumentUri: uri,
                Entry: entry,
                MatcherName: Name,
                RawLine: rawLine);
            return true;
        }

        return false;
    }

    private string? ResolveProblemFilePath(string rawFilePath)
    {
        var trimmed = rawFilePath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0)
            return null;

        // Normalize Windows-style backslashes when running on Unix if relative.
        var platformPath = Path.DirectorySeparatorChar == '/'
            ? trimmed.Replace('\\', '/')
            : trimmed;

        try
        {
            if (Path.IsPathFullyQualified(platformPath))
                return Path.GetFullPath(platformPath);

            if (fileLocationKind == TaskFileLocationKind.AutoDetect)
            {
                var fromBase = Path.GetFullPath(Path.Combine(fileLocationBase, platformPath));
                if (File.Exists(fromBase))
                    return fromBase;

                var fromRoot = Path.GetFullPath(Path.Combine(workspaceRoot, platformPath));
                if (File.Exists(fromRoot))
                    return fromRoot;

                return fromBase;
            }

            return Path.GetFullPath(Path.Combine(fileLocationBase, platformPath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryBuildBuiltInRules(
        string name,
        out IReadOnlyList<IPatternRule> rules,
        out string source,
        out string canonicalName)
    {
        var trimmed = name.Trim();
        if (string.Equals(trimmed, TaskProblemMatcherCatalog.Tsc, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = TaskProblemMatcherCatalog.Tsc;
            source = "ts";
            rules = [new TscRule()];
            return true;
        }
        if (string.Equals(trimmed, TaskProblemMatcherCatalog.TscWatch, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = TaskProblemMatcherCatalog.TscWatch;
            source = "ts";
            rules = [new TscRule()];
            return true;
        }
        if (string.Equals(trimmed, TaskProblemMatcherCatalog.MsCompile, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = TaskProblemMatcherCatalog.MsCompile;
            source = "msCompile";
            rules = [new MsCompileRule()];
            return true;
        }
        if (string.Equals(trimmed, TaskProblemMatcherCatalog.Gcc, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = TaskProblemMatcherCatalog.Gcc;
            source = "gcc";
            rules = [new GccRule()];
            return true;
        }
        if (string.Equals(trimmed, TaskProblemMatcherCatalog.EslintCompact, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = TaskProblemMatcherCatalog.EslintCompact;
            source = "eslint";
            rules = [new EslintCompactRule()];
            return true;
        }
        if (string.Equals(trimmed, TaskProblemMatcherCatalog.Python, StringComparison.OrdinalIgnoreCase))
        {
            canonicalName = TaskProblemMatcherCatalog.Python;
            source = "python";
            rules = [new PythonRule()];
            return true;
        }

        canonicalName = trimmed;
        source = "task";
        rules = [];
        return false;
    }

    private static bool TryCompileCustomPattern(TaskProblemPattern pattern, out IPatternRule? rule)
    {
        try
        {
            var regex = new Regex(pattern.Regexp, RegexOptions.CultureInvariant, RegexTimeout);
            rule = new CustomRegexRule(regex, pattern);
            return true;
        }
        catch (ArgumentException)
        {
            rule = null;
            return false;
        }
    }

    private static WorkspaceDiagnosticSeverity ParseSeverity(string? raw, WorkspaceDiagnosticSeverity fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var s = raw.Trim();
        if (s.Equals("error", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("err", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("fatal", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("fatal error", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceDiagnosticSeverity.Error;
        }

        if (s.Equals("warning", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("warn", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceDiagnosticSeverity.Warning;
        }

        if (s.Equals("info", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("information", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("note", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("message", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceDiagnosticSeverity.Information;
        }

        if (s.Equals("hint", StringComparison.OrdinalIgnoreCase))
        {
            return WorkspaceDiagnosticSeverity.Hint;
        }

        return fallback;
    }

    private static int ParsePositiveIntOrDefault(string? text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : fallback;

    private static int? ParseOptionalPositiveInt(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;

    private static string NormalizeDirectory(string dir)
    {
        var full = Path.GetFullPath(dir);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.Ordinal))
            return full;
        return Path.TrimEndingDirectorySeparator(full);
    }

    private static string ResolveBaseDirectory(string baseDir, string workspaceRoot)
    {
        if (Path.IsPathFullyQualified(baseDir))
            return NormalizeDirectory(baseDir);
        return NormalizeDirectory(Path.Combine(workspaceRoot, baseDir));
    }

    private sealed record RawProblemMatch(
        string FilePath,
        int StartLine,
        int StartColumn,
        int? EndLine,
        int? EndColumn,
        WorkspaceDiagnosticSeverity Severity,
        string Message,
        string? Source,
        string? Code);

    private interface IPatternRule
    {
        RawProblemMatch? TryMatch(string cleanLine, WorkspaceDiagnosticSeverity defaultSeverity, string? defaultSource);
    }

    private sealed class TscRule : IPatternRule
    {
        public RawProblemMatch? TryMatch(string cleanLine, WorkspaceDiagnosticSeverity defaultSeverity, string? defaultSource)
        {
            var m = TscClassicRegex().Match(cleanLine);
            if (m.Success)
            {
                return new RawProblemMatch(
                    FilePath: m.Groups[1].Value,
                    StartLine: ParsePositiveIntOrDefault(m.Groups[2].Value, 1),
                    StartColumn: ParsePositiveIntOrDefault(m.Groups[3].Value, 1),
                    EndLine: ParseOptionalPositiveInt(m.Groups[4].Value),
                    EndColumn: ParseOptionalPositiveInt(m.Groups[5].Value),
                    Severity: ParseSeverity(m.Groups[6].Value, defaultSeverity),
                    Message: m.Groups[8].Value.Trim(),
                    Source: defaultSource ?? "ts",
                    Code: m.Groups[7].Value.Trim());
            }

            m = TscPrettyRegex().Match(cleanLine);
            if (m.Success)
            {
                return new RawProblemMatch(
                    FilePath: m.Groups[1].Value,
                    StartLine: ParsePositiveIntOrDefault(m.Groups[2].Value, 1),
                    StartColumn: ParsePositiveIntOrDefault(m.Groups[3].Value, 1),
                    EndLine: null,
                    EndColumn: null,
                    Severity: ParseSeverity(m.Groups[4].Value, defaultSeverity),
                    Message: m.Groups[6].Value.Trim(),
                    Source: defaultSource ?? "ts",
                    Code: m.Groups[5].Value.Trim());
            }

            return null;
        }
    }

    private sealed class MsCompileRule : IPatternRule
    {
        public RawProblemMatch? TryMatch(string cleanLine, WorkspaceDiagnosticSeverity defaultSeverity, string? defaultSource)
        {
            var m = MsCompileRegex().Match(cleanLine);
            if (!m.Success)
                return null;

            var code = m.Groups[7].Success && !string.IsNullOrWhiteSpace(m.Groups[7].Value)
                ? m.Groups[7].Value.Trim()
                : null;

            return new RawProblemMatch(
                FilePath: m.Groups[1].Value,
                StartLine: ParsePositiveIntOrDefault(m.Groups[2].Value, 1),
                StartColumn: ParsePositiveIntOrDefault(m.Groups[3].Value, 1),
                EndLine: ParseOptionalPositiveInt(m.Groups[4].Value),
                EndColumn: ParseOptionalPositiveInt(m.Groups[5].Value),
                Severity: ParseSeverity(m.Groups[6].Value, defaultSeverity),
                Message: m.Groups[8].Value.Trim(),
                Source: defaultSource ?? "msCompile",
                Code: code);
        }
    }

    private sealed class GccRule : IPatternRule
    {
        public RawProblemMatch? TryMatch(string cleanLine, WorkspaceDiagnosticSeverity defaultSeverity, string? defaultSource)
        {
            var m = GccRegex().Match(cleanLine);
            if (!m.Success)
                return null;

            var message = m.Groups[5].Value.Trim();
            string? code = null;
            var flagMatch = GccTrailingFlagRegex().Match(message);
            if (flagMatch.Success)
                code = flagMatch.Groups[1].Value;

            return new RawProblemMatch(
                FilePath: m.Groups[1].Value,
                StartLine: ParsePositiveIntOrDefault(m.Groups[2].Value, 1),
                StartColumn: ParsePositiveIntOrDefault(m.Groups[3].Value, 1),
                EndLine: null,
                EndColumn: null,
                Severity: ParseSeverity(m.Groups[4].Value, defaultSeverity),
                Message: message,
                Source: defaultSource ?? "gcc",
                Code: code);
        }
    }

    private sealed class EslintCompactRule : IPatternRule
    {
        public RawProblemMatch? TryMatch(string cleanLine, WorkspaceDiagnosticSeverity defaultSeverity, string? defaultSource)
        {
            var m = EslintCompactRegex().Match(cleanLine);
            if (!m.Success)
                return null;

            var code = m.Groups[6].Success && !string.IsNullOrWhiteSpace(m.Groups[6].Value)
                ? m.Groups[6].Value.Trim()
                : null;

            return new RawProblemMatch(
                FilePath: m.Groups[1].Value,
                StartLine: ParsePositiveIntOrDefault(m.Groups[2].Value, 1),
                StartColumn: ParsePositiveIntOrDefault(m.Groups[3].Value, 1),
                EndLine: null,
                EndColumn: null,
                Severity: ParseSeverity(m.Groups[4].Value, defaultSeverity),
                Message: m.Groups[5].Value.Trim(),
                Source: defaultSource ?? "eslint",
                Code: code);
        }
    }

    private sealed class PythonRule : IPatternRule
    {
        public RawProblemMatch? TryMatch(string cleanLine, WorkspaceDiagnosticSeverity defaultSeverity, string? defaultSource)
        {
            var m = PythonDiagnosticRegex().Match(cleanLine);
            if (m.Success)
            {
                var code = m.Groups[6].Success && !string.IsNullOrWhiteSpace(m.Groups[6].Value)
                    ? m.Groups[6].Value.Trim()
                    : null;

                return new RawProblemMatch(
                    FilePath: m.Groups[1].Value,
                    StartLine: ParsePositiveIntOrDefault(m.Groups[2].Value, 1),
                    StartColumn: ParsePositiveIntOrDefault(m.Groups[3].Value, 1),
                    EndLine: null,
                    EndColumn: null,
                    Severity: ParseSeverity(m.Groups[4].Value, defaultSeverity),
                    Message: m.Groups[5].Value.Trim(),
                    Source: defaultSource ?? "python",
                    Code: code);
            }

            m = PythonTracebackRegex().Match(cleanLine);
            if (m.Success)
            {
                var func = m.Groups[3].Success ? m.Groups[3].Value.Trim() : null;
                var lineNum = ParsePositiveIntOrDefault(m.Groups[2].Value, 1);
                var message = string.IsNullOrWhiteSpace(func)
                    ? cleanLine.Trim()
                    : $"Traceback frame in {func} (line {lineNum})";

                return new RawProblemMatch(
                    FilePath: m.Groups[1].Value,
                    StartLine: lineNum,
                    StartColumn: 1,
                    EndLine: null,
                    EndColumn: null,
                    Severity: WorkspaceDiagnosticSeverity.Error,
                    Message: message,
                    Source: defaultSource ?? "python",
                    Code: null);
            }

            return null;
        }
    }

    private sealed class CustomRegexRule(Regex regex, TaskProblemPattern pattern) : IPatternRule
    {
        public RawProblemMatch? TryMatch(string cleanLine, WorkspaceDiagnosticSeverity defaultSeverity, string? defaultSource)
        {
            var m = regex.Match(cleanLine);
            if (!m.Success)
                return null;

            int fileIndex = pattern.File ?? 1;
            var filePath = TryGetGroup(m, fileIndex);
            if (string.IsNullOrWhiteSpace(filePath))
                return null;

            int startLine = 1;
            int startCol = 1;
            int? endLine = null;
            int? endCol = null;

            if (pattern.Location is { } locIndex)
            {
                ParseLocationGroup(TryGetGroup(m, locIndex), ref startLine, ref startCol, ref endLine, ref endCol);
            }
            else if (pattern.Line is null && pattern.Column is null)
            {
                // VS Code default when neither location nor line is provided: group 2 is location if present.
                var fallbackLoc = TryGetGroup(m, 2);
                if (!string.IsNullOrWhiteSpace(fallbackLoc))
                    ParseLocationGroup(fallbackLoc, ref startLine, ref startCol, ref endLine, ref endCol);
            }

            if (pattern.Line is { } lineIdx)
                startLine = ParsePositiveIntOrDefault(TryGetGroup(m, lineIdx), startLine);
            if (pattern.Column is { } colIdx)
                startCol = ParsePositiveIntOrDefault(TryGetGroup(m, colIdx), startCol);
            if (pattern.EndLine is { } endLineIdx)
                endLine = ParseOptionalPositiveInt(TryGetGroup(m, endLineIdx)) ?? endLine;
            if (pattern.EndColumn is { } endColIdx)
                endCol = ParseOptionalPositiveInt(TryGetGroup(m, endColIdx)) ?? endCol;

            var severity = pattern.Severity is { } sevIdx
                ? ParseSeverity(TryGetGroup(m, sevIdx), defaultSeverity)
                : defaultSeverity;

            var code = pattern.Code is { } codeIdx
                ? NullIfWhiteSpace(TryGetGroup(m, codeIdx))
                : null;

            int messageIdx = pattern.Message ?? 0;
            var message = TryGetGroup(m, messageIdx)?.Trim() ?? cleanLine.Trim();

            return new RawProblemMatch(
                FilePath: filePath,
                StartLine: startLine,
                StartColumn: startCol,
                EndLine: endLine,
                EndColumn: endCol,
                Severity: severity,
                Message: message,
                Source: defaultSource,
                Code: code);
        }

        private static string? TryGetGroup(Match match, int index)
        {
            if (index < 0 || index >= match.Groups.Count)
                return null;
            var g = match.Groups[index];
            return g.Success ? g.Value : null;
        }

        private static string? NullIfWhiteSpace(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static void ParseLocationGroup(
            string? location,
            ref int startLine,
            ref int startCol,
            ref int? endLine,
            ref int? endCol)
        {
            if (string.IsNullOrWhiteSpace(location))
                return;

            var parts = location.Split([',', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 1 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var l1) && l1 > 0)
                startLine = l1;
            if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c1) && c1 > 0)
                startCol = c1;
            if (parts.Length == 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c2) && c2 > 0)
            {
                endLine = startLine;
                endCol = c2;
            }
            else if (parts.Length >= 4)
            {
                if (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var l2) && l2 > 0)
                    endLine = l2;
                if (int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c2b) && c2b > 0)
                    endCol = c2b;
            }
        }
    }
}

/// <summary>
/// Thread-safe streaming problem publisher binding one or more <see cref="TaskProblemMatcher"/>s to a
/// <see cref="WorkspaceDiagnosticStore"/> under an isolated provider key (<c>task:&lt;taskId&gt;</c>)
/// and monotonic <c>sessionGeneration</c>. New runs replace only this task's diagnostics and never
/// disturb LSP or other tasks' diagnostics.
/// </summary>
public sealed class TaskProblemDiagnosticPublisher
{
    private sealed class FileDiagnosticBucket(Uri uri)
    {
        public Uri Uri { get; } = uri;
        public List<WorkspaceDiagnosticEntry> Entries { get; } = [];
        public HashSet<WorkspaceDiagnosticEntry> EntrySet { get; } = [];
        public bool Dirty { get; set; }
    }

    private readonly Lock gate = new();
    private readonly WorkspaceDiagnosticStore? store;
    private readonly IReadOnlyList<TaskProblemMatcher> matchers;
    private readonly Dictionary<string, FileDiagnosticBucket> entriesByUriKey = new(StringComparer.Ordinal);
    private readonly TaskIncrementalLineBuffer chunkBuffer = new();

    private long currentGeneration;
    private int problemCount;

    public string TaskId { get; }
    public string ProviderId { get; }

    public long CurrentGeneration
    {
        get
        {
            lock (gate)
                return currentGeneration;
        }
    }

    public int ProblemCount
    {
        get
        {
            lock (gate)
                return problemCount;
        }
    }

    public static string GetProviderId(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        return $"task:{taskId.Trim()}";
    }

    public TaskProblemDiagnosticPublisher(
        WorkspaceDiagnosticStore? store,
        string taskId,
        long initialGeneration,
        IReadOnlyList<TaskProblemMatcher> matchers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentNullException.ThrowIfNull(matchers);
        if (initialGeneration < 1)
            throw new ArgumentOutOfRangeException(nameof(initialGeneration), "Generation must be >= 1.");

        this.store = store;
        TaskId = taskId.Trim();
        ProviderId = GetProviderId(TaskId);
        currentGeneration = initialGeneration;
        this.matchers = matchers;
    }

    /// <summary>
    /// Clears any diagnostics published by previous runs (<c>&lt;= currentGeneration - 1</c>) of this task only.
    /// </summary>
    public void BeginRun()
    {
        long retiredMaxGen;
        lock (gate)
        {
            entriesByUriKey.Clear();
            problemCount = 0;
            chunkBuffer.Reset();
            retiredMaxGen = currentGeneration - 1;
        }

        store?.ClearProvider(ProviderId, maxGeneration: retiredMaxGen);
    }

    /// <summary>
    /// Starts a fresh diagnostic generation for a background watch task's next compile cycle,
    /// retiring prior cycle diagnostics for this task only.
    /// </summary>
    public void BeginNextCycle(long newGeneration)
    {
        long retiredMaxGen;
        lock (gate)
        {
            if (newGeneration <= currentGeneration)
                throw new ArgumentOutOfRangeException(nameof(newGeneration), "New generation must be strictly greater than current generation.");

            retiredMaxGen = currentGeneration;
            currentGeneration = newGeneration;
            entriesByUriKey.Clear();
            problemCount = 0;
        }

        store?.ClearProvider(ProviderId, maxGeneration: retiredMaxGen);
    }

    /// <summary>
    /// Feeds raw char chunks incrementally (handling chunk-split line endings) and publishes matched problems
    /// in a single per-file batch at the end of the chunk.
    /// </summary>
    public int FeedChunk(ReadOnlySpan<char> chunk)
    {
        int matchedTotal = 0;
        List<string> completedLines = [];
        lock (gate)
        {
            chunkBuffer.FeedChars(chunk, completedLines.Add);
        }

        for (int i = 0; i < completedLines.Count; i++)
            matchedTotal += ProcessLineInternal(completedLines[i], preStrippedCleanLine: null, publishImmediately: false);

        if (matchedTotal > 0)
            Flush();

        return matchedTotal;
    }

    /// <summary>
    /// Flushes any trailing partial line buffered in <see cref="FeedChunk"/> and publishes pending diagnostics.
    /// </summary>
    public int FlushChunks()
    {
        List<string> remaining = [];
        lock (gate)
        {
            chunkBuffer.Flush(remaining.Add);
        }

        int matchedTotal = 0;
        for (int i = 0; i < remaining.Count; i++)
            matchedTotal += ProcessLineInternal(remaining[i], preStrippedCleanLine: null, publishImmediately: false);

        Flush();
        return matchedTotal;
    }

    /// <summary>
    /// Publishes all accumulated dirty per-file diagnostic buckets to <see cref="WorkspaceDiagnosticStore"/>.
    /// </summary>
    public void Flush()
    {
        if (store is null)
            return;

        List<(Uri Uri, WorkspaceDiagnosticEntry[] Entries)>? toPublish = null;
        long publishGeneration;

        lock (gate)
        {
            publishGeneration = currentGeneration;
            foreach (var bucket in entriesByUriKey.Values)
            {
                if (!bucket.Dirty)
                    continue;

                bucket.Dirty = false;
                toPublish ??= [];
                toPublish.Add((bucket.Uri, bucket.Entries.ToArray()));
            }
        }

        if (toPublish is null)
            return;

        for (int i = 0; i < toPublish.Count; i++)
        {
            var (uri, entries) = toPublish[i];
            store.Publish(
                providerId: ProviderId,
                sessionGeneration: publishGeneration,
                documentUri: uri,
                documentVersion: null,
                diagnostics: entries);
        }
    }

    /// <summary>
    /// Processes a single complete line across all configured matchers (first matching matcher wins per line)
    /// and incrementally publishes newly matched diagnostics to <see cref="WorkspaceDiagnosticStore"/>.
    /// </summary>
    public int ProcessLine(string rawLine) =>
        ProcessLineInternal(rawLine, preStrippedCleanLine: null, publishImmediately: true);

    internal int ProcessLine(string rawLine, string preStrippedCleanLine) =>
        ProcessLineInternal(rawLine, preStrippedCleanLine, publishImmediately: true);

    private int ProcessLineInternal(string rawLine, string? preStrippedCleanLine, bool publishImmediately)
    {
        if (matchers.Count == 0 || string.IsNullOrWhiteSpace(rawLine))
            return 0;

        string cleanLine = preStrippedCleanLine ?? TaskProblemMatcher.StripAnsi(rawLine);
        if (string.IsNullOrWhiteSpace(cleanLine))
            return 0;

        TaskMatchedProblem? matched = null;
        for (int i = 0; i < matchers.Count; i++)
        {
            if (matchers[i].TryMatchLine(rawLine, cleanLine, out var candidate) && candidate is not null)
            {
                matched = candidate;
                break;
            }
        }

        if (matched is null)
            return 0;

        Uri publishUri;
        WorkspaceDiagnosticEntry[]? publishEntries = null;
        long publishGeneration;

        lock (gate)
        {
            publishGeneration = currentGeneration;
            var uriKey = WorkspaceDiagnosticStore.NormalizeUriKey(matched.DocumentUri);
            if (!entriesByUriKey.TryGetValue(uriKey, out var bucket))
            {
                bucket = new FileDiagnosticBucket(matched.DocumentUri);
                entriesByUriKey[uriKey] = bucket;
            }

            if (!bucket.EntrySet.Add(matched.Entry))
                return 0;

            bucket.Entries.Add(matched.Entry);
            problemCount++;
            publishUri = bucket.Uri;

            if (publishImmediately && store is not null)
            {
                bucket.Dirty = false;
                publishEntries = bucket.Entries.ToArray();
            }
            else
            {
                bucket.Dirty = true;
            }
        }

        if (publishEntries is not null && store is not null)
        {
            store.Publish(
                providerId: ProviderId,
                sessionGeneration: publishGeneration,
                documentUri: publishUri,
                documentVersion: null,
                diagnostics: publishEntries);
        }

        return 1;
    }
}
