using System.Collections.Frozen;
using System.Globalization;
using AwA.Arc;
using AwA.Arc.Editor.Lsp;
using AwA.Arc.Themes.Corners;
using AwA.Code.Core.Commands;
using AwA.Code.Core.Editing;
using AwA.Code.Core.Extensions;
using AwA.Code.Core.Git;
using AwA.Code.Core.Languages;
using AwA.Code.Core.LanguageServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;
using PopoverPrimitive = AwAUI.Controls.Primitives.Popover;
using PopperAlign = AwAUI.Controls.Primitives.PopperAlign;
using Side = AwAUI.Controls.Primitives.Side;
using Svg = AwAUI.UI.Svg;
using Text = AwAUI.UI.Text;

namespace AwA.Code.Desktop;

internal readonly record struct FileVisualStatus(int ErrorCount, int WarningCount, string? GitStatusLetter);

public sealed partial class Workbench
{
    private readonly Ref<Element> workbenchRootRef = new();
    private readonly State<string?> liveColorThemeOverride = new((string?)null);
    private readonly State<string?> liveLayoutDensityOverride = new((string?)null);
    private readonly State<double?> liveZoomLevelOverride = new((double?)null);
    private readonly State<long> appearanceRevision = new(0);
    private readonly State<string?> openEditorTitleDropdownKey = new((string?)null);
    private readonly Dictionary<string, string> preferredRunCommandByLanguage = new(StringComparer.OrdinalIgnoreCase);
    private EditorTab? pendingMiddleClickCloseTab;
    private bool wrappedByExternalSettingsHarness;
    private bool startupReadmeAttempted;
    private GitRepositorySnapshot? cachedGitVisualSnapshot;
    private IReadOnlyList<GitRepositorySnapshot>? cachedGitVisualRepositories;
    private string? cachedGitVisualWorkspaceRoot;
    private FrozenDictionary<string, string> cachedGitVisualStatusByPath = FrozenDictionary<string, string>.Empty;
    private FrozenDictionary<string, (int Errors, int Warnings)>? cachedDiagVisualSource;
    private string? cachedDiagVisualWorkspaceRoot;
    private FrozenDictionary<string, (int Errors, int Warnings)> cachedDiagVisualByPath = FrozenDictionary<string, (int Errors, int Warnings)>.Empty;

    internal State<long> AppearanceRevisionState => appearanceRevision;

    internal string EffectiveColorThemeIdOnUi => liveColorThemeOverride.Value ?? CurrentColorThemeId;
    internal string EffectiveLayoutDensityOnUi => liveLayoutDensityOverride.Value ?? CurrentLayoutDensity;
    public double EffectiveZoomLevelOnUi => Math.Clamp(liveZoomLevelOverride.Value ?? CurrentZoomLevel, -3, 3);
    internal double EffectiveZoomScaleOnUi => ZoomLevelToScale(EffectiveZoomLevelOnUi);

    /// <summary>Maps <c>window.zoomLevel</c> (clamped to -3..3) to the window content scale factor.</summary>
    internal static double ZoomLevelToScale(double zoomLevel) =>
        Math.Round(Math.Pow(1.1, Math.Clamp(double.IsFinite(zoomLevel) ? zoomLevel : 0, -3, 3)), 3);
    internal bool IsLightColorThemeOnUi =>
        BuiltInColorThemeCatalog.ResolveDescriptor(EffectivePreviewOrConfiguredThemeIdOnUi).IsLight;

    public void ZoomInOnUi() => AdjustZoomLevelOnUi(1.0);
    public void ZoomOutOnUi() => AdjustZoomLevelOnUi(-1.0);
    public void ZoomResetOnUi() => SetZoomLevelOnUi(0.0);

    private void AdjustZoomLevelOnUi(double delta)
    {
        var current = Math.Clamp(liveZoomLevelOverride.Peek() ?? CurrentZoomLevel, -3, 3);
        var next = Math.Clamp(Math.Round(current + delta, 2), -3, 3);
        SetZoomLevelOnUi(next);
    }

    internal void SetZoomLevelOnUi(double level)
    {
        if (!uiDispatcher.CheckAccess() && IsMounted)
        {
            Post(() => SetZoomLevelOnUi(level));
            return;
        }

        var clamped = Math.Clamp(Math.Round(level, 2), -3, 3);
        liveZoomLevelOverride.Value = clamped;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
        PersistUserDoubleSettingFromShellOnUi("window.zoomLevel", clamped);
    }

    internal void ClearLiveZoomOverrideOnUi()
    {
        if (liveZoomLevelOverride.Peek() is not null)
            liveZoomLevelOverride.Value = null;
    }

    internal void ApplyLiveThemeOverrideOnUi(string themeId)
    {
        liveColorThemeOverride.Value = themeId;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
        SyncArcThemeForAppearanceOnUi(themeId, EffectiveLayoutDensityOnUi, CurrentMotionLevel);
    }

    internal void ApplyLiveDensityOverrideOnUi(string densityId)
    {
        liveLayoutDensityOverride.Value = densityId;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
        SyncArcThemeForAppearanceOnUi(EffectiveColorThemeIdOnUi, densityId, CurrentMotionLevel);
    }

    internal void ClearLiveAppearanceOverridesOnUi()
    {
        if (liveColorThemeOverride.Peek() is not null)
            liveColorThemeOverride.Value = null;
        if (liveLayoutDensityOverride.Peek() is not null)
            liveLayoutDensityOverride.Value = null;
        appearanceRevision.Value = appearanceRevision.Peek() + 1;
    }

    internal void SyncArcThemeForAppearanceOnUi(string themeId, string densityId, string motionLevel)
    {
        var descriptor = BuiltInColorThemeCatalog.ResolveDescriptor(themeId);
        bool isCompact = string.Equals(densityId, "compact", StringComparison.OrdinalIgnoreCase);
        var arcMotion = ParseConfiguredMotionLevel(motionLevel);
        ArcTheme.Apply(t =>
        {
            if (descriptor.IsLight) t.Light();
            else t.Dark();
            t.Accent(descriptor.Accent).Compact(isCompact).HalfCorners().Motion(arcMotion);
        });
    }

    internal static ArcMotionLevel ParseConfiguredMotionLevel(string? level)
    {
        if (string.IsNullOrEmpty(level))
            return ArcMotionLevel.Full;
        var span = level.AsSpan().Trim();
        if (span.Equals("off", StringComparison.OrdinalIgnoreCase))
            return ArcMotionLevel.Off;
        if (span.Equals("reduced", StringComparison.OrdinalIgnoreCase))
            return ArcMotionLevel.Reduced;
        return ArcMotionLevel.Full;
    }

    private ArcMotionLevel ResolveEffectiveMotionLevelOnUi()
    {
        var arcMotion = ArcThemeManager.MotionLevel;
        var configured = ParseConfiguredMotionLevel(CurrentMotionLevel);
        if (configured == ArcMotionLevel.Off || arcMotion == ArcMotionLevel.Off)
            return ArcMotionLevel.Off;
        if (configured == ArcMotionLevel.Reduced || arcMotion == ArcMotionLevel.Reduced)
            return ArcMotionLevel.Reduced;
        return ArcMotionLevel.Full;
    }

    private static string ResolveThemeRootClass(string themeId) =>
        BuiltInColorThemeCatalog.ResolveRootCssClass(themeId);

    private static string ResolveDensityRootClass(string densityId)
    {
        var span = densityId.AsSpan().Trim();
        if (span.Equals("default", StringComparison.OrdinalIgnoreCase))
            return "wb-density-default";
        if (span.Equals("comfortable", StringComparison.OrdinalIgnoreCase))
            return "wb-density-comfortable";
        return "wb-density-compact";
    }

    private static class SharedStyleSheetHolder
    {
        internal static readonly string Value = Styles();
    }

    private static int workbenchGlobalAppStyleSheetRegistered;

    internal static bool IsGlobalAppStyleSheetRegistered => Volatile.Read(ref workbenchGlobalAppStyleSheetRegistered) != 0;

    /// <summary>
    /// Registers the compacted Workbench stylesheet into AwAUI's shared <see cref="AppStyleSheets"/> registry
    /// (after Arc styles so cascade precedence is preserved) so it can be pre-parsed in parallel on background
    /// threads during platform/GPU initialization and shared across windows without per-window reparsing.
    /// </summary>
    internal static AppStyleSheet RegisterGlobalAppStyleSheet()
    {
        var sheet = AppStyleSheets.Register(SharedStyleSheetHolder.Value, "Workbench.css");
        Volatile.Write(ref workbenchGlobalAppStyleSheetRegistered, 1);
        return sheet;
    }

    protected override string? GlobalStyleSheet => IsGlobalAppStyleSheetRegistered ? null : SharedStyleSheetHolder.Value;

    private static string Styles()
    {
        using var reader = new StreamReader(typeof(Workbench).Assembly.GetManifestResourceStream("Workbench.css")!);
        var rawCss = reader.ReadToEnd();
        var motionCss = WorkbenchMotion.BuildStyleSheet();
        return CompactCssPreserveSemantics(rawCss, motionCss);
    }

    // Lossless single-pass CSS compactor: strips /* ... */ comments (outside quotes), blank lines, and leading
    // line indentation while preserving all intra-line spaces (selectors, calc(), custom properties, strings).
    private static string CompactCssPreserveSemantics(string css, string tailCss)
    {
        var sb = new System.Text.StringBuilder(css.Length + tailCss.Length + 2);
        bool inSingleQuote = false;
        bool inDoubleQuote = false;
        bool atLineStart = true;

        for (int i = 0; i < css.Length; i++)
        {
            char c = css[i];
            if (!inSingleQuote && !inDoubleQuote && c == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < css.Length && !(css[i] == '*' && css[i + 1] == '/'))
                    i++;
                i++; // skip closing '/'
                continue;
            }

            if (c == '\r')
                continue;

            if (c == '\n')
            {
                if (!atLineStart)
                {
                    sb.Append('\n');
                    atLineStart = true;
                }
                continue;
            }

            if (atLineStart && (c == ' ' || c == '\t'))
                continue;

            if (c == '\'' && !inDoubleQuote && (i == 0 || css[i - 1] != '\\'))
                inSingleQuote = !inSingleQuote;
            else if (c == '"' && !inSingleQuote && (i == 0 || css[i - 1] != '\\'))
                inDoubleQuote = !inDoubleQuote;

            atLineStart = false;
            sb.Append(c);
        }

        sb.Append('\n');
        sb.Append(tailCss);
        return sb.ToString();
    }

    internal static Svg Glyph(SvgDocument icon, int size = 16, bool spin = false)
    {
        var svg = new Svg(icon)
        {
            Style = size switch
            {
                12 => "width:12px;height:12px;flex-shrink:0;pointer-events:none",
                13 => "width:13px;height:13px;flex-shrink:0;pointer-events:none",
                14 => "width:14px;height:14px;flex-shrink:0;pointer-events:none",
                15 => "width:15px;height:15px;flex-shrink:0;pointer-events:none",
                16 => "width:16px;height:16px;flex-shrink:0;pointer-events:none",
                18 => "width:18px;height:18px;flex-shrink:0;pointer-events:none",
                20 => "width:20px;height:20px;flex-shrink:0;pointer-events:none",
                22 => "width:22px;height:22px;flex-shrink:0;pointer-events:none",
                24 => "width:24px;height:24px;flex-shrink:0;pointer-events:none",
                _ => $"width:{size}px;height:{size}px;flex-shrink:0;pointer-events:none",
            },
        };
        if (spin)
            svg.Class = "wb-spin";
        return svg;
    }

    internal static Button ActionButton(string label, string cls, Action click, params Node[] children)
    {
        var button = new Button { Class = "wb-button " + cls, OnClick = _ => click(), Children = [.. children] };
        button.Attributes["type"] = "button";
        button.Attributes["title"] = label;
        button.Attributes["aria-label"] = label;
        return button;
    }

    private static Node Tool(string label, SvgDocument icon, Action click, int iconSize = 15) => new Tooltip
    {
        Key = label, Content = label, Side = Side.Bottom,
        Children = [ActionButton(label, "wb-tool", click, Glyph(icon, iconSize))],
    };

    private static class VueFileIconHolder
    {
        internal static readonly SvgDocument Value = SvgDocument.Parse(
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><path fill="#41B883" d="M1.2 2.2h3.1L8 8.6l3.7-6.4h3.1L8 14.1 1.2 2.2z"/><path fill="#35495E" d="M4.3 2.2h2.2L8 4.9l1.5-2.7h2.2L8 8.6 4.3 2.2z"/></svg>""");
    }

    internal static Svg BuildVueIcon(int size = 14) => new(VueFileIconHolder.Value)
    {
        Class = "wb-fi-vue",
        Style = size switch
        {
            14 => "width:14px;height:14px;flex-shrink:0;pointer-events:none;",
            16 => "width:16px;height:16px;flex-shrink:0;pointer-events:none;",
            _ => $"width:{size}px;height:{size}px;flex-shrink:0;pointer-events:none;",
        },
    };

    internal static Node FileIcon(string name)
    {
        var fileName = Path.GetFileName(name.AsSpan());
        if (fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(".dockerignore", StringComparison.OrdinalIgnoreCase))
        {
            var icon = Glyph(ArcIcons.Box, 14);
            icon.Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:#2496ed;";
            return icon;
        }

        if (fileName.Equals("LICENSE", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("LICENSE.", StringComparison.OrdinalIgnoreCase))
        {
            var icon = Glyph(ArcIcons.FileText, 14);
            icon.Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:#e5c07b;";
            return icon;
        }

        if (fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase))
        {
            var icon = Glyph(ArcIcons.Settings, 13);
            icon.Style = "width:13px;height:13px;flex-shrink:0;pointer-events:none;color:#858585;";
            return icon;
        }

        if (Core.LocalTextFiles.IsImageExtension(fileName))
        {
            var icon = Glyph(ArcIcons.Image, 14);
            icon.Style = "width:14px;height:14px;flex-shrink:0;pointer-events:none;color:#c586c0;";
            return icon;
        }

        var ext = Path.GetExtension(fileName);
        if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".vbproj", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".targets", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
        {
            return new Text("≡") { Class = "wb-filetype wb-fi-xml" };
        }

        if (ext.Equals(".sh", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".zsh", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".bash", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            return new Text(">_") { Class = "wb-filetype wb-fi-shell" };
        }

        if (ext.Equals(".yml", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".toml", StringComparison.OrdinalIgnoreCase))
        {
            return new Text("!") { Class = "wb-filetype wb-fi-yaml" };
        }

        var language = EditorTab.LanguageFor(name);
        return language switch
        {
            "vue" => BuildVueIcon(14),
            "csharp" => new Text("C#") { Class = "wb-filetype wb-csharp wb-fi-csharp" },
            "markdown" => new Text("M↓") { Class = "wb-filetype wb-fi-md" },
            "typescript" or "typescriptreact" => new Text("TS") { Class = "wb-filetype wb-fi-ts" },
            "javascript" or "javascriptreact" => new Text("JS") { Class = "wb-filetype wb-fi-js" },
            "python" => new Text("Py") { Class = "wb-filetype wb-fi-py" },
            "json" or "jsonc" => new Text("{}") { Class = "wb-filetype wb-fi-json" },
            "css" or "scss" or "less" => new Text("#") { Class = "wb-filetype wb-css wb-fi-css" },
            "html" => new Text("<>") { Class = "wb-filetype wb-fi-html" },
            "xml" or "sln" => new Text("≡") { Class = "wb-filetype wb-xml wb-fi-xml" },
            "awaui" => new Text("UI") { Class = "wb-filetype wb-fi-awaui" },
            "go" or "gomod" or "gosum" => new Text("Go") { Class = "wb-filetype wb-fi-go" },
            "rust" => new Text("Rs") { Class = "wb-filetype wb-fi-rust" },
            "toml" => new Text("T") { Class = "wb-filetype wb-fi-toml" },
            "cpp" or "c" => new Text("C+") { Class = "wb-filetype wb-fi-cpp" },
            _ => Glyph(language == "plaintext" ? ArcIcons.FileText : ArcIcons.FileCode, 14),
        };
    }

    internal FileVisualStatus GetFileVisualStatusOnUi(string filePath, EditorTab? tab = null)
    {
        _ = problemsStoreRevision.Value;
        var scmStatus = gitStatus.Value;

        if (string.IsNullOrWhiteSpace(filePath))
            return default;

        int errorCount = 0;
        int warningCount = 0;
        string? fastKey = null;

        if (problemCounts.Value.Total > 0)
        {
            var perFile = GetCachedDiagnosticsPerFileMapOnUi();
            if (perFile.Count > 0)
            {
                fastKey = NormalizeFastPathKeyForVisualLookup(filePath);
                if (perFile.TryGetValue(fastKey, out var counts))
                {
                    errorCount = counts.Errors;
                    warningCount = counts.Warnings;
                }
                else
                {
                    Uri? uri = null;
                    if (tab is not null && !tab.Session.IsDisposed)
                    {
                        uri = tab.Session.CanonicalUri;
                    }
                    else
                    {
                        try { uri = new Uri(Path.GetFullPath(filePath)); }
                        catch { uri = null; }
                    }

                    if (uri is not null &&
                        perFile.TryGetValue(WorkspaceDiagnosticStore.NormalizeUriKey(uri), out var resolvedCounts))
                    {
                        errorCount = resolvedCounts.Errors;
                        warningCount = resolvedCounts.Warnings;
                    }
                }
            }
        }

        string? gitLetter = null;
        if (scmStatus.IsRepository && scmStatus.HasChanges)
        {
            var gitMap = GetCachedGitVisualStatusMapOnUi(scmStatus);
            if (gitMap.Count > 0)
            {
                fastKey ??= NormalizeFastPathKeyForVisualLookup(filePath);
                gitMap.TryGetValue(fastKey, out gitLetter);
            }
        }

        return new FileVisualStatus(errorCount, warningCount, gitLetter);
    }

    private FrozenDictionary<string, (int Errors, int Warnings)> GetCachedDiagnosticsPerFileMapOnUi()
    {
        var raw = (subscribedDiagnosticStore ?? DiagnosticStore).GetPerFileCountsSnapshot();
        var workspaceRoot = folder.Peek();
        if (ReferenceEquals(cachedDiagVisualSource, raw) &&
            string.Equals(cachedDiagVisualWorkspaceRoot, workspaceRoot, StringComparison.Ordinal))
        {
            return cachedDiagVisualByPath;
        }

        cachedDiagVisualSource = raw;
        cachedDiagVisualWorkspaceRoot = workspaceRoot;

        if (raw.Count == 0)
        {
            cachedDiagVisualByPath = FrozenDictionary<string, (int Errors, int Warnings)>.Empty;
            return cachedDiagVisualByPath;
        }

        string? fastWsPrefix = null;
        string? realWsPrefix = null;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var f = NormalizeFastPathKeyForVisualLookup(workspaceRoot);
            var r = NormalizeRealPathKey(workspaceRoot);
            if (!string.Equals(f, r, StringComparison.Ordinal))
            {
                fastWsPrefix = f;
                realWsPrefix = r;
            }
        }

        if (fastWsPrefix is null || realWsPrefix is null)
        {
            cachedDiagVisualByPath = raw;
            return cachedDiagVisualByPath;
        }

        var expanded = new Dictionary<string, (int Errors, int Warnings)>(raw.Count * 2, StringComparer.Ordinal);
        foreach (var kv in raw)
        {
            expanded[kv.Key] = kv.Value;
            if (kv.Key.StartsWith(realWsPrefix, StringComparison.Ordinal) &&
                (kv.Key.Length == realWsPrefix.Length || kv.Key[realWsPrefix.Length] == Path.DirectorySeparatorChar || kv.Key[realWsPrefix.Length] == Path.AltDirectorySeparatorChar))
            {
                expanded[string.Concat(fastWsPrefix, kv.Key.AsSpan(realWsPrefix.Length))] = kv.Value;
            }
        }

        cachedDiagVisualByPath = expanded.ToFrozenDictionary(StringComparer.Ordinal);
        return cachedDiagVisualByPath;
    }

    private FrozenDictionary<string, string> GetCachedGitVisualStatusMapOnUi(GitRepositorySnapshot scmStatus)
    {
        var workspaceRoot = folder.Peek();
        var repos = gitRepositories.Value;
        if (ReferenceEquals(cachedGitVisualSnapshot, scmStatus) &&
            ReferenceEquals(cachedGitVisualRepositories, repos) &&
            string.Equals(cachedGitVisualWorkspaceRoot, workspaceRoot, StringComparison.Ordinal))
        {
            return cachedGitVisualStatusByPath;
        }

        cachedGitVisualSnapshot = scmStatus;
        cachedGitVisualRepositories = repos;
        cachedGitVisualWorkspaceRoot = workspaceRoot;

        int total = 0;
        if (repos.Count > 0)
        {
            for (int i = 0; i < repos.Count; i++)
            {
                var r = repos[i];
                total += r.MergeConflicts.Count + r.WorkingTreeChanges.Count +
                         r.StagedChanges.Count + r.UntrackedFiles.Count;
            }
        }
        else
        {
            total = scmStatus.MergeConflicts.Count + scmStatus.WorkingTreeChanges.Count +
                    scmStatus.StagedChanges.Count + scmStatus.UntrackedFiles.Count;
        }

        if (total == 0)
        {
            cachedGitVisualStatusByPath = FrozenDictionary<string, string>.Empty;
            return cachedGitVisualStatusByPath;
        }

        string? fastWsPrefix = null;
        string? realWsPrefix = null;
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var f = NormalizeFastPathKeyForVisualLookup(workspaceRoot);
            var r = NormalizeRealPathKey(workspaceRoot);
            if (!string.Equals(f, r, StringComparison.Ordinal))
            {
                fastWsPrefix = f;
                realWsPrefix = r;
            }
        }

        var map = new Dictionary<string, string>(total * 2, StringComparer.Ordinal);
        // Priority order: C > M > A > U (write lowest priority first so higher priority wins).
        if (repos.Count > 0)
        {
            for (int i = 0; i < repos.Count; i++)
                AddGitVisualEntries(map, repos[i].UntrackedFiles, "U", fastWsPrefix, realWsPrefix);
            for (int i = 0; i < repos.Count; i++)
                AddGitVisualEntries(map, repos[i].StagedChanges, "A", fastWsPrefix, realWsPrefix);
            for (int i = 0; i < repos.Count; i++)
                AddGitVisualEntries(map, repos[i].WorkingTreeChanges, "M", fastWsPrefix, realWsPrefix);
            for (int i = 0; i < repos.Count; i++)
                AddGitVisualEntries(map, repos[i].MergeConflicts, "C", fastWsPrefix, realWsPrefix);
        }
        else
        {
            AddGitVisualEntries(map, scmStatus.UntrackedFiles, "U", fastWsPrefix, realWsPrefix);
            AddGitVisualEntries(map, scmStatus.StagedChanges, "A", fastWsPrefix, realWsPrefix);
            AddGitVisualEntries(map, scmStatus.WorkingTreeChanges, "M", fastWsPrefix, realWsPrefix);
            AddGitVisualEntries(map, scmStatus.MergeConflicts, "C", fastWsPrefix, realWsPrefix);
        }

        cachedGitVisualStatusByPath = map.ToFrozenDictionary(StringComparer.Ordinal);
        return cachedGitVisualStatusByPath;

        static void AddGitVisualEntries(
            Dictionary<string, string> target,
            IReadOnlyList<GitFileChange> changes,
            string letter,
            string? fastPrefix,
            string? realPrefix)
        {
            for (int i = 0; i < changes.Count; i++)
            {
                var fullPath = changes[i].FullPath;
                if (string.IsNullOrWhiteSpace(fullPath))
                    continue;

                var fastKey = NormalizeFastPathKeyForVisualLookup(fullPath);
                target[fastKey] = letter;

                var realKey = NormalizeRealPathKey(fullPath);
                if (!string.Equals(realKey, fastKey, StringComparison.Ordinal))
                    target[realKey] = letter;

                if (fastPrefix is not null && realPrefix is not null)
                {
                    if (realKey.StartsWith(realPrefix, StringComparison.Ordinal) &&
                        (realKey.Length == realPrefix.Length || realKey[realPrefix.Length] == Path.DirectorySeparatorChar || realKey[realPrefix.Length] == Path.AltDirectorySeparatorChar))
                    {
                        target[string.Concat(fastPrefix, realKey.AsSpan(realPrefix.Length))] = letter;
                    }
                    else if (fastKey.StartsWith(fastPrefix, StringComparison.Ordinal) &&
                             (fastKey.Length == fastPrefix.Length || fastKey[fastPrefix.Length] == Path.DirectorySeparatorChar || fastKey[fastPrefix.Length] == Path.AltDirectorySeparatorChar))
                    {
                        target[string.Concat(realPrefix, fastKey.AsSpan(fastPrefix.Length))] = letter;
                    }
                }
            }
        }
    }

    private static string NormalizeFastPathKeyForVisualLookup(string path)
    {
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            full = path;
        }

        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? full.ToLowerInvariant()
            : full;
    }

    private Node TitleBar()
    {
        _ = navHistoryRevision.Value;
        bool canBack = CanNavigateBack;
        bool canForward = CanNavigateForward;

        var backBtn = ActionButton(
            L("layout.back"),
            canBack ? "wb-tool wb-nav-btn" : "wb-tool wb-nav-btn wb-nav-btn-disabled",
            () => { if (CanNavigateBack) NavigateBackOnUi(); },
            Glyph(ArcIcons.ArrowLeft, 14));
        backBtn.Disabled = !canBack;
        backBtn.OnPointerDown = StopTitleBarDrag;
        backBtn.Attributes["data-slot"] = "titlebar-nav-back";
        backBtn.Attributes["data-window-region"] = "client";
        if (!canBack)
            backBtn.Attributes["aria-disabled"] = "true";

        var forwardBtn = ActionButton(
            L("layout.forward"),
            canForward ? "wb-tool wb-nav-btn" : "wb-tool wb-nav-btn wb-nav-btn-disabled",
            () => { if (CanNavigateForward) NavigateForwardOnUi(); },
            Glyph(ArcIcons.ArrowRight, 14));
        forwardBtn.Disabled = !canForward;
        forwardBtn.OnPointerDown = StopTitleBarDrag;
        forwardBtn.Attributes["data-slot"] = "titlebar-nav-forward";
        forwardBtn.Attributes["data-window-region"] = "client";
        if (!canForward)
            forwardBtn.Attributes["aria-disabled"] = "true";

        var activeWs = currentCodeWorkspace.Value;
        var commandCenterLabel = activeWs is { FilePath.Length: > 0 } && workspaceRoots.Value.Count > 1
            ? Path.GetFileNameWithoutExtension(activeWs.FilePath) + L("layout.workspaceSuffix")
            : (FolderName is { Length: > 0 } workspaceTitle ? workspaceTitle : L("workbench.search"));
        var searchShortcutLabel = OperatingSystem.IsMacOS() ? "⌘P" : "Ctrl+P";
        var searchGlyph = Glyph(ArcIcons.Search, 13);
        searchGlyph.Style = "width:13px;height:13px;flex-shrink:0;pointer-events:none;color:var(--wb-muted);";
        var quickOpenButton = ActionButton(
            L("layout.searchFiles"),
            "wb-command",
            () => DispatchUiCommand("workbench.action.quickOpen", CommandOrigin.Toolbar),
            searchGlyph,
            new Text(commandCenterLabel) { Class = "wb-truncate wb-command-text" },
            new Text(searchShortcutLabel) { Class = "wb-command-kbd" });
        quickOpenButton.OnPointerDown = StopTitleBarDrag;
        quickOpenButton.Attributes["data-slot"] = "titlebar-quickopen";
        quickOpenButton.Attributes["data-window-region"] = "client";

        var centerCluster = new Div
        {
            Class = "wb-title-center",
            Children =
            [
                new Tooltip { Key = "back", Content = L("layout.back"), Side = Side.Bottom, Children = [backBtn] },
                new Tooltip { Key = "forward", Content = L("layout.forward"), Side = Side.Bottom, Children = [forwardBtn] },
                quickOpenButton,
            ],
        };

        bool customChrome = IsCustomWindowChromeEnabled;
        bool macControls = customChrome && UseMacWindowControls;
        bool winControls = customChrome && !UseMacWindowControls;

        var leftBrandChildren = new NodeList();
        if (macControls)
        {
            leftBrandChildren.Add(BuildMacTrafficLightsOnUi());
        }
        if (BuildTopMenuBarOnUi() is { } topMenuBar)
            leftBrandChildren.Add(topMenuBar);

        var secondarySideBarBtn = ActionButton(
            L("layout.toggleAuxiliaryBar"),
            IsSecondarySideBarVisible ? "wb-tool wb-tool-active" : "wb-tool",
            () => DispatchUiCommand("workbench.action.toggleAuxiliaryBar", CommandOrigin.Toolbar),
            Glyph(ArcIcons.PanelRight, 15));
        secondarySideBarBtn.Attributes["data-slot"] = "titlebar-toggle-secondary-sidebar";
        secondarySideBarBtn.Attributes["aria-pressed"] = IsSecondarySideBarVisible ? "true" : "false";

        var layoutTools = new Div
        {
            Class = "wb-title-tools",
            OnPointerDown = StopTitleBarDrag,
            Children =
            [
                Tool(L("layout.togglePrimarySideBar"), ArcIcons.PanelLeft, () => DispatchUiCommand("workbench.action.toggleSidebarVisibility", CommandOrigin.Toolbar)),
                Tool(L("layout.togglePanel"), PanelBottomIcon, () =>
                {
                    if (CommandService.Commands.TryGetDescriptor("workbench.action.togglePanel", out _))
                        DispatchUiCommand("workbench.action.togglePanel", CommandOrigin.Toolbar);
                    else
                        ToggleBottomPanel();
                }),
                new Tooltip { Key = "auxbar", Content = L("layout.toggleAuxiliaryBar"), Side = Side.Bottom, Children = [secondarySideBarBtn] },
                Tool(L("layout.toggleMinimap"), ArcIcons.Columns2, () => DispatchUiCommand("editor.action.toggleMinimap", CommandOrigin.Toolbar)),
                Tool(L("palette.title"), ArcIcons.Command, () => DispatchUiCommand("workbench.action.showCommands", CommandOrigin.Toolbar)),
            ],
        };
        layoutTools.Attributes["data-window-region"] = "client";

        var rightChildren = new NodeList { layoutTools };
        if (winControls)
        {
            rightChildren.Add(new Div { Class = "wb-title-divider" });
            rightChildren.Add(BuildWindowsCaptionControlsOnUi());
        }

        var titleBar = new Div
        {
            Class = customChrome
                ? (winControls ? "wb-title wb-title-custom wb-title-win" : "wb-title wb-title-custom wb-title-mac")
                : "wb-title",
            OnPointerDown = customChrome && !UsesNativeExtendedTitleBarOnUi ? OnTitleBarPointerDown : null,
            Children =
            [
                new Div { Class = "wb-title-side wb-title-left", Children = leftBrandChildren },
                centerCluster,
                new Div { Class = "wb-title-side wb-right", Children = rightChildren },
            ],
        };
        titleBar.Attributes["data-slot"] = "workbench-titlebar";
        if (customChrome)
            titleBar.Attributes["data-window-region"] = "caption";
        return titleBar;
    }

    private Node Activity(
        View id,
        SvgDocument icon,
        string label,
        int badgeCount = 0,
        string? badgeSlot = null,
        Action? onActivated = null,
        bool badgeDot = false)
    {
        var btnChildren = new NodeList { Glyph(icon, 22) };
        if (badgeCount > 0)
        {
            var badgeText = badgeCount > 99 ? "99+" : badgeCount.ToString(CultureInfo.InvariantCulture);
            var badge = new Div
            {
                Class = "wb-activity-badge",
                Children = [new Text(badgeText)],
            };
            if (!string.IsNullOrEmpty(badgeSlot))
                badge.Attributes["data-slot"] = badgeSlot;
            btnChildren.Add(badge);
        }
        else if (badgeDot)
        {
            var badge = new Div
            {
                Class = "wb-activity-badge wb-activity-badge-active",
                Children = [new Text("•")],
            };
            if (!string.IsNullOrEmpty(badgeSlot))
                badge.Attributes["data-slot"] = badgeSlot;
            btnChildren.Add(badge);
        }

        bool isSelected = activeCustomActivityContainerId.Value is null && sidebar.Value == id;
        var btn = ActionButton(
            label,
            "wb-activity" + (isSelected ? " wb-selected" : ""),
            () =>
            {
                if (activeCustomActivityContainerId.Peek() is not null)
                {
                    activeCustomActivityContainerId.Value = null;
                    sidebar.Value = id;
                    onActivated?.Invoke();
                    return;
                }

                if (sidebar.Peek() == id)
                {
                    sidebar.Value = null;
                }
                else
                {
                    sidebar.Value = id;
                    onActivated?.Invoke();
                }
            },
            [.. btnChildren]);
        btn.Attributes["data-slot"] = "activity-item";
        btn.Attributes["data-activity-id"] = id switch
        {
            View.Files => "files",
            View.Search => "search",
            View.Changes => "changes",
            View.Debug => "debug",
            View.Testing => "testing",
            View.Extensions => "extensions",
            View.Settings => "settings",
            _ => "files",
        };
        btn.Attributes["data-selected"] = isSelected ? "true" : "false";
        btn.Attributes["aria-pressed"] = isSelected ? "true" : "false";

        return new Tooltip
        {
            Content = label, Side = Side.Right,
            Children = [btn],
        };
    }

    private Node Rail()
    {
        var scmStatus = gitStatus.Value;
        var scmRepos = gitRepositories.Value;
        int gitChangeCount = 0;
        if (scmRepos.Count > 0)
        {
            for (int i = 0; i < scmRepos.Count; i++)
            {
                var r = scmRepos[i];
                if (r.IsRepository)
                    gitChangeCount += r.MergeConflicts.Count + r.StagedChanges.Count + r.WorkingTreeChanges.Count + r.UntrackedFiles.Count;
            }
        }
        else if (scmStatus.IsRepository)
        {
            gitChangeCount = scmStatus.MergeConflicts.Count + scmStatus.StagedChanges.Count + scmStatus.WorkingTreeChanges.Count + scmStatus.UntrackedFiles.Count;
        }
        int dirtyCount = CountDirtyUniqueSessionsOnUi();
        int scmBadgeCount = gitChangeCount > 0 ? gitChangeCount : dirtyCount;

        _ = DebugBreakpointsRevisionState.Value;
        var debugState = DebugSessionState.Value;
        bool debugSessionActive = debugState is Core.Debug.DebugSessionState.Initializing
            or Core.Debug.DebugSessionState.Running
            or Core.Debug.DebugSessionState.Stopped;
        int debugBadgeCount = DebugBreakpointCount;

        var accountBtn = ActionButton(L("layout.account"), "wb-activity wb-activity-utility", () => { }, Glyph(ArcIcons.User, 22));
        accountBtn.Attributes["data-slot"] = "activity-account";
        var accountTooltip = new Tooltip
        {
            Content = L("layout.accountLocal"),
            Side = Side.Right,
            Children = [accountBtn],
        };

        var manageChildren = new NodeList { Glyph(ArcIcons.Settings, 22) };
        if (HasPendingUpdateBadgeOnUi)
        {
            var updateBadge = new Div
            {
                Class = "wb-activity-badge",
                Children = [new Text("1")],
            };
            updateBadge.Attributes["data-slot"] = "activity-manage-badge";
            manageChildren.Add(updateBadge);
        }

        var manageBtn = ActionButton(
            L("workbench.manage"),
            "wb-activity wb-activity-utility" + (manageMenuOpen.Value ? " wb-activity-manage-open" : ""),
            ToggleManageMenuOnUi,
            [.. manageChildren]);
        manageBtn.Attributes["data-slot"] = "activity-manage";
        manageBtn.Attributes["aria-haspopup"] = "menu";
        manageBtn.Attributes["aria-expanded"] = manageMenuOpen.Value ? "true" : "false";
        var manageTooltip = new Tooltip
        {
            Content = L("workbench.manage"),
            Side = Side.Right,
            Children = [manageBtn],
        };

        _ = NativeTestSnapshotState.Value;
        _ = ExtensionTestingRevisionState.Value;
        int testingBadgeCount = GetTestingActivityBadgeCountOnUi();

        var railChildren = new NodeList
        {
            Activity(View.Files, ArcIcons.Copy, L("explorer.title")),
            Activity(View.Search, ArcIcons.Search, L("workbench.search")),
            Activity(View.Changes, ArcIcons.GitCompareArrows, L("workbench.scm"), badgeCount: scmBadgeCount, badgeSlot: "activity-scm-badge", onActivated: TriggerRefreshGitStatus),
            Activity(View.Debug, ArcIcons.Play, L("workbench.debug"), badgeCount: debugBadgeCount, badgeSlot: "activity-debug-badge", badgeDot: debugSessionActive),
            Activity(
                View.Testing,
                ExtensionIconResolver.BeakerIcon,
                L("workbench.testing"),
                badgeCount: testingBadgeCount,
                badgeSlot: "activity-testing-badge",
                onActivated: () =>
                {
                    if (NativeTestSnapshot.Roots.Count == 0 && !IsTestingDiscovering)
                        TriggerRefreshWorkspaceTestsFromUi();
                }),
            Activity(
                View.Extensions,
                ArcIcons.Package,
                L("workbench.extensions"),
                badgeCount: GetExtensionsUpdateBadgeCountOnUi(),
                badgeSlot: "activity-extensions-badge"),
        };
        AppendCustomActivityBarContainersOnUi(railChildren);

        int activeIndex = ResolveActiveActivityRailIndexOnUi(railChildren.Count);
        var indicatorY = activeIndex >= 0 ? activeIndex * 40 + 8 : 8;
        var indicatorOpacity = activeIndex >= 0 ? "1" : "0";
        var activeIndicator = new Div
        {
            Key = "activity-active-indicator",
            Class = "wb-activity-indicator",
            Style = string.Create(
                CultureInfo.InvariantCulture,
                $"transform:translateY({indicatorY}px);opacity:{indicatorOpacity};"),
        };
        activeIndicator.Attributes["data-slot"] = "activity-active-indicator";
        activeIndicator.Attributes["aria-hidden"] = "true";

        railChildren.Add(new Div { Class = "wb-fill" });
        railChildren.Add(accountTooltip);
        railChildren.Add(manageTooltip);
        railChildren.Add(activeIndicator);

        var rail = new Div { Class = "wb-rail", Children = railChildren };
        rail.Attributes["data-slot"] = "activity-bar";
        return rail;
    }

    private int ResolveActiveActivityRailIndexOnUi(int topActivityCount)
    {
        var customId = activeCustomActivityContainerId.Value;
        if (!string.IsNullOrWhiteSpace(customId))
        {
            var containers = GetContributedActivityBarContainersOnUi();
            for (int i = 0; i < containers.Count; i++)
            {
                if (string.Equals(containers[i].Id, customId, StringComparison.Ordinal))
                {
                    int idx = 6 + i;
                    return idx < topActivityCount ? idx : -1;
                }
            }
            return -1;
        }

        return sidebar.Value switch
        {
            View.Files => 0,
            View.Search => 1,
            View.Changes => 2,
            View.Debug => 3,
            View.Testing => 4,
            View.Extensions => 5,
            _ => -1,
        };
    }

    private int CountDirtyUniqueSessionsOnUi()
    {
        var openTabs = tabs.Value;
        if (openTabs.Length == 0)
            return 0;

        int dirtyCount = 0;
        for (int i = 0; i < openTabs.Length; i++)
        {
            var session = openTabs[i].Session;
            bool seen = false;
            for (int j = 0; j < i; j++)
            {
                if (ReferenceEquals(openTabs[j].Session, session))
                {
                    seen = true;
                    break;
                }
            }
            if (!seen && openTabs[i].Dirty.Value)
                dirtyCount++;
        }
        return dirtyCount;
    }

    internal string GetTabDisplayTitleOnUi(EditorTab tab)
    {
        if (TryGetNonTextTabPayloadOnUi(tab, out var payload))
        {
            if (payload.Value is ExtensionWebview webview)
                return webview.Title.Value;
            if (payload.Value is ExtensionDiff diff)
                return diff.Label;
        }
        return tab.Document.Name;
    }

    internal Node GetTabIconOnUi(EditorTab tab, string fallbackName)
    {
        if (GetInPlaceMarkdownPreviewOnUi(tab) is not null)
            return Glyph(ArcIcons.BookOpen, 14);
        if (TryGetNonTextTabPayloadOnUi(tab, out var payload) && payload.Value is ExtensionWebview webview)
        {
            if (webview.ViewType is { } vt && vt.StartsWith("vue.", StringComparison.OrdinalIgnoreCase))
                return BuildVueIcon(14);
            return Glyph(ArcIcons.Globe, 14);
        }
        return FileIcon(fallbackName);
    }

    private Node Tab(EditorTab tab)
    {
        _ = FileLifecycleRevisionState.Value;
        var reorderTarget = TabReorderDropState.Value;

        var webview = TryGetNonTextTabPayloadOnUi(tab, out var payload) ? payload.Value as ExtensionWebview : null;
        var diffPayload = payload.Value as ExtensionDiff;
        var name = webview?.Title.Value ?? diffPayload?.Label ?? tab.Document.Name;
        var allTabs = tabs.Value;
        bool hasDuplicateName = false;
        for (int i = 0; i < allTabs.Length; i++)
        {
            var other = allTabs[i];
            if (!ReferenceEquals(other.Session, tab.Session) &&
                string.Equals(other.Document.Name, name, StringComparison.Ordinal))
            {
                hasDuplicateName = true;
                break;
            }
        }
        var title = webview is null && diffPayload is null && hasDuplicateName && !tab.Document.IsUntitled && !string.IsNullOrWhiteSpace(folder.Value)
            ? Path.GetRelativePath(folder.Value, tab.Document.Path)
            : name;
        var visual = tab.Document.IsUntitled || webview is not null || diffPayload is not null
            ? default
            : GetFileVisualStatusOnUi(tab.Document.Path, tab);
        bool isPinned = IsTabPinnedOnUi(tab);
        bool isPreview = IsTabPreviewOnUi(tab);
        bool isDirty = tab.Dirty.Value;

        var titleClass = isPreview ? "wb-truncate wb-tab-preview" : "wb-truncate";
        if (visual.ErrorCount > 0)
            titleClass += " wb-diag-error";
        else if (visual.WarningCount > 0)
            titleClass += " wb-diag-warning";
        else if (visual.GitStatusLetter == "C")
            titleClass += " wb-diag-error";
        else if (visual.GitStatusLetter == "U")
            titleClass += " wb-git-untracked";
        else if (visual.GitStatusLetter is "M" or "A" or "D" || isDirty)
            titleClass += " wb-git-modified";

        var tabLabelChildren = new NodeList(4)
        {
            GetTabIconOnUi(tab, name),
            new Text(title) { Class = titleClass },
        };

        if (!tab.Document.IsUntitled && IsMetadataFile(tab.Document.Path))
        {
            var metaBadge = new Text("[from metadata]") { Class = "wb-metadata-badge" };
            metaBadge.Attributes["data-slot"] = "tab-metadata-badge";
            tabLabelChildren.Add(metaBadge);
        }

        if (visual.ErrorCount > 0)
        {
            var errCount = visual.ErrorCount > 9 ? "9+" : visual.ErrorCount.ToString(CultureInfo.InvariantCulture);
            var errBadge = new Text(errCount) { Class = "wb-tab-diag-badge wb-diag-error" };
            errBadge.Attributes["data-slot"] = "tab-diagnostic-badge";
            errBadge.Attributes["data-severity"] = "error";
            tabLabelChildren.Add(errBadge);
        }
        else if (visual.WarningCount > 0)
        {
            var warnIcon = new Svg(ArcIcons.TriangleAlert)
            {
                Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:#cca700;",
            };
            var warnBadge = new Div
            {
                Class = "wb-tab-diag-badge wb-diag-warning",
                Children = [warnIcon],
            };
            warnBadge.Attributes["data-slot"] = "tab-diagnostic-badge";
            warnBadge.Attributes["data-severity"] = "warning";
            warnBadge.Attributes["title"] = L("layout.tabWarnings", visual.WarningCount);
            tabLabelChildren.Add(warnBadge);
        }

        var button = ActionButton(title, "wb-tab-name", () => HandleTabButtonClickOnUi(tab), [.. tabLabelChildren]);
        button.Attributes["title"] = tab.Document.IsUntitled ? title : tab.Document.Path;
        button.OnPointerDown = e =>
        {
            if (e.Button == PointerButtons.Middle)
            {
                if (!e.IsPropagationStopped)
                    HandleTabMiddlePointerDownOnUi(tab, e);
                return;
            }
            if (e.Button == PointerButtons.Right)
            {
                pendingMiddleClickCloseTab = null;
                e.StopPropagation();
                OpenTabContextMenuOnUi(tab, e.Position);
                return;
            }
            pendingMiddleClickCloseTab = null;
            StartDrag(tab, e);
        };
        button.OnPointerMove = DragTab;
        button.OnPointerUp = e =>
        {
            if (e.Button == PointerButtons.Middle)
            {
                if (!e.IsPropagationStopped)
                    HandleTabMiddlePointerUpOnUi(tab, e);
                return;
            }
            EndDrag(e, false);
        };
        button.OnPointerCancel = e =>
        {
            if (e.Button == PointerButtons.Middle)
            {
                HandleTabMiddlePointerCancelOnUi(tab, e);
                return;
            }
            EndDrag(e, true);
        };

        bool isActiveTab = current.Value == tab && !IsWelcomeShownInGroupOnUi(tab.Group, tab);
        var tabClass = "wb-tab";
        if (isActiveTab) tabClass += " wb-active";
        else if (tab.Group.Selected.Value == tab) tabClass += " wb-inactive";
        if (isPinned) tabClass += " wb-tab-pinned";
        if (isPreview) tabClass += " wb-tab-is-preview";
        if (reorderTarget is { } rt && ReferenceEquals(rt.TargetTab, tab))
            tabClass += rt.InsertAfter ? " wb-tab-drop-after" : " wb-tab-drop-before";

        Button actionTrailingBtn;
        if (isPinned && !isDirty)
        {
            actionTrailingBtn = ActionButton(
                L("layout.unpinTab", title),
                "wb-close wb-tab-pin-btn",
                () => UnpinTabOnUi(tab),
                Glyph(TabPinIcon, 13));
            actionTrailingBtn.Attributes["data-slot"] = "editor-tab-unpin";
        }
        else
        {
            actionTrailingBtn = ActionButton(
                L("layout.closeTab", title),
                "wb-close",
                () => DispatchUiCommand("workbench.action.closeActiveEditor", CommandOrigin.Toolbar, CaptureTabTarget(tab)),
                Glyph(isDirty ? ArcIcons.CircleDot : ArcIcons.X, 14));
        }

        var tabRef = GetOrCreateTabElementRefOnUi(tab);

        var tabDiv = new Div
        {
            Key = tab,
            Ref = tabRef,
            Class = tabClass,
            OnPointerDownCapture = e =>
            {
                if (e.Button == PointerButtons.Middle)
                {
                    HandleTabMiddlePointerDownOnUi(tab, e);
                    return;
                }
                pendingMiddleClickCloseTab = null;
                if (e.Button == PointerButtons.Right)
                {
                    e.StopPropagation();
                    OpenTabContextMenuOnUi(tab, e.Position);
                }
            },
            OnPointerUpCapture = e =>
            {
                if (e.Button == PointerButtons.Middle)
                    HandleTabMiddlePointerUpOnUi(tab, e);
            },
            OnPointerCancel = e =>
            {
                if (e.Button == PointerButtons.Middle || ReferenceEquals(pendingMiddleClickCloseTab, tab))
                    HandleTabMiddlePointerCancelOnUi(tab, e);
            },
            Children = [button, actionTrailingBtn],
        };
        tabDiv.Attributes["data-slot"] = "editor-tab";
        tabDiv.Attributes["data-tab-path"] = tab.Document.Path;
        tabDiv.Attributes["data-active"] = isActiveTab ? "true" : "false";
        tabDiv.Attributes["data-pinned"] = isPinned ? "true" : "false";
        tabDiv.Attributes["data-preview"] = isPreview ? "true" : "false";
        return tabDiv;
    }

    private void HandleTabMiddlePointerDownOnUi(EditorTab tab, PointerEvent e)
    {
        e.PreventDefault();
        e.StopPropagation();
        pendingMiddleClickCloseTab = tab;
    }

    private void HandleTabMiddlePointerUpOnUi(EditorTab tab, PointerEvent e)
    {
        e.PreventDefault();
        e.StopPropagation();
        var pending = pendingMiddleClickCloseTab;
        pendingMiddleClickCloseTab = null;
        if (ReferenceEquals(pending, tab) && !tab.Session.IsDisposed && tabs.Peek().Contains(tab))
            DispatchUiCommand("workbench.action.closeActiveEditor", CommandOrigin.Toolbar, CaptureTabTarget(tab));
    }

    private void HandleTabMiddlePointerCancelOnUi(EditorTab tab, PointerEvent e)
    {
        if (e.Button == PointerButtons.Middle)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
        if (ReferenceEquals(pendingMiddleClickCloseTab, tab))
            pendingMiddleClickCloseTab = null;
    }

    private Node TabStrip(EditorGroup group, EditorTab? tab, string showTabsMode, bool showMarkdownPreview)
    {
        var actions = new NodeList(7);
        bool welcomeShown = IsWelcomeShownInGroupOnUi(group, tab);
        var newUntitledLabel = L("tabstrip.newUntitledFile", OperatingSystem.IsMacOS() ? "⌘N" : "Ctrl+N");
        var newUntitledBtn = ActionButton(
            newUntitledLabel,
            "wb-tool",
            () => DispatchUiCommand("workbench.action.files.newUntitledFile", CommandOrigin.Toolbar),
            Glyph(ArcIcons.Plus, 14));
        newUntitledBtn.Attributes["data-slot"] = "tabstrip-new-untitled";
        newUntitledBtn.Attributes["title"] = newUntitledLabel;
        actions.Add(newUntitledBtn);

        if (tab is not null && !welcomeShown)
        {
            bool isNonText = TryGetNonTextTabPayloadOnUi(tab, out _);
            if (comparison.Value?.Tab != tab)
            {
                if (!isNonText)
                {
                    if (!showMarkdownPreview)
                    {
                        actions.Add(Tool(L("layout.save"), ArcIcons.Download, () => DispatchUiCommand("workbench.action.files.save", CommandOrigin.Toolbar, CaptureTabTarget(tab)), iconSize: 14));
                        actions.Add(Tool(L("layout.find"), ArcIcons.Search, () => DispatchUiCommand("actions.find", CommandOrigin.Toolbar, CaptureTabTarget(tab)), iconSize: 14));
                        if (!tab.Document.IsUntitled)
                            actions.Add(Tool(L("layout.compareWithSaved"), ArcIcons.GitCompareArrows, () => DispatchUiCommand("workbench.action.compareSaved", CommandOrigin.Toolbar, CaptureTabTarget(tab)), iconSize: 14));
                    }
                    if (IsMarkdownPreviewSource(tab))
                    {
                        actions.Add(MarkdownPreviewTool(L("layout.openMarkdownEditor"), "tabstrip-markdown-editor", ArcIcons.Pencil,
                            () => DispatchUiCommand("markdown.openEditor", CommandOrigin.Toolbar, CaptureTabTarget(tab))));
                        actions.Add(MarkdownPreviewTool(L("layout.openPreviewToSide"), "tabstrip-markdown-preview", ArcIcons.BookOpen,
                            () => DispatchUiCommand("markdown.showPreviewToSide", CommandOrigin.Toolbar, CaptureTabTarget(tab))));
                        actions.Add(showMarkdownPreview
                            ? MarkdownPreviewReturnTool(tab)
                            : MarkdownPreviewTool(L("layout.openPreview"), "tabstrip-markdown-preview-in-place", ArcIcons.FileText,
                                () => DispatchUiCommand("markdown.showPreview", CommandOrigin.Toolbar, CaptureTabTarget(tab))));
                    }
                }
                if (GetExtensionDiff(tab) is null)
                    AppendEditorTitleExtensionActionsOnUi(actions, group, tab);
                if (groups.Value.Length < 8)
                {
                    actions.Add(Tool(L("layout.splitRight"), ArcIcons.Columns2, () => DispatchUiCommand("workbench.action.splitEditorRight", CommandOrigin.Toolbar, CaptureTabTarget(tab)), iconSize: 14));
                    actions.Add(Tool(L("layout.splitDown"), ArcIcons.Rows2, () => DispatchUiCommand("workbench.action.splitEditorDown", CommandOrigin.Toolbar, CaptureTabTarget(tab)), iconSize: 14));
                }
            }
            else
            {
                AppendEditorTitleExtensionActionsOnUi(actions, group, tab);
                actions.Add(Tool(L("layout.returnToEditor"), ArcIcons.FileCode, () => DispatchUiCommand("workbench.action.returnToEditor", CommandOrigin.Toolbar, CaptureTabTarget(tab)), iconSize: 14));
            }
        }
        else if (welcomeShown)
        {
            AppendEditorTitleExtensionActionsOnUi(actions, group, tab: null);
        }

        var allTabs = tabs.Value;
        bool showWelcomeTab = IsWelcomeTabPresentInGroupOnUi(group, tab);
        NodeList tabNodes;
        if (string.Equals(showTabsMode, "single", StringComparison.OrdinalIgnoreCase))
        {
            tabNodes = [];
            if (welcomeShown)
                tabNodes.Add(BuildWelcomeTabNodeOnUi(isActive: true));
            else if (tab is not null)
                tabNodes.Add(Tab(tab));
        }
        else
        {
            tabNodes = new NodeList(allTabs.Length + (showWelcomeTab ? 2 : 1));
            if (showWelcomeTab)
                tabNodes.Add(BuildWelcomeTabNodeOnUi(isActive: welcomeShown));
            for (int i = 0; i < allTabs.Length; i++)
            {
                if (ReferenceEquals(allTabs[i].Group, group))
                    tabNodes.Add(Tab(allTabs[i]));
            }
        }

        var emptySpacer = new Div
        {
            Key = $"tab-empty-spacer:{group.Id}",
            Class = "wb-tabs-spacer",
            OnPointerDown = e => HandleTabStripEmptyPointerDownOnUi(group, e),
        };
        emptySpacer.Attributes["data-slot"] = "editor-tabs-empty-space";
        emptySpacer.Attributes["title"] = L("tabstrip.doubleClickNewUntitled");
        tabNodes.Add(emptySpacer);

        var strip = new Div { Class = "wb-strip", Children =
        [
            new Div { Class = "wb-tabs", Children = tabNodes },
            new Div { Key = tab, Class = "wb-actions", Children = actions },
        ] };
        strip.Attributes["data-slot"] = "editor-tab-strip";
        strip.Attributes["data-show-tabs"] = showTabsMode;
        return strip;
    }

    private Node BuildWelcomeTabNodeOnUi(bool isActive)
    {
        var title = GetWelcomeTabTitleOnUi();
        var closeBtn = ActionButton(
            L("welcome.closeTab"),
            "wb-close",
            CloseWelcomeTabOnUi,
            Glyph(ArcIcons.X, 14));
        closeBtn.Attributes["data-slot"] = "welcome-tab-close";

        var nameBtn = ActionButton(
            title,
            "wb-tab-name",
            ActivateWelcomeTabOnUi,
            Glyph(ArcIcons.BookOpen, 14),
            new Text(title) { Class = "wb-truncate" });
        nameBtn.Attributes["title"] = title;

        var tabDiv = new Div
        {
            Key = "welcome-editor-tab",
            Class = isActive ? "wb-tab wb-active" : "wb-tab",
            OnPointerDownCapture = e =>
            {
                if (e.Button == PointerButtons.Middle)
                {
                    e.PreventDefault();
                    e.StopPropagation();
                    CloseWelcomeTabOnUi();
                }
            },
            Children = [nameBtn, closeBtn],
        };
        tabDiv.Attributes["data-slot"] = "welcome-tab";
        tabDiv.Attributes["data-active"] = isActive ? "true" : "false";
        return tabDiv;
    }

    private Node MarkdownPreviewTool(string label, string slot, SvgDocument icon, Action onClick)
    {
        var button = ActionButton(label, "wb-tool", onClick, Glyph(icon, 14));
        button.Attributes["data-slot"] = slot;
        return new Tooltip { Key = slot, Content = label, Side = Side.Bottom, Children = [button] };
    }

    internal readonly record struct EditorTitleExtensionAction(
        string CommandId,
        string Title,
        string? Icon,
        string? IconLight = null,
        string? IconDark = null,
        string? EntryDirectory = null,
        bool IsEnabled = true,
        string MenuId = MenuIds.EditorTitle,
        IReadOnlyList<EditorTitleExtensionAction>? SubmenuItems = null,
        string? SubmenuId = null,
        string? GroupName = null);

    private void AppendEditorTitleExtensionActionsOnUi(NodeList actions, EditorGroup group, EditorTab? tab)
    {
        var extActions = GetEditorTitleExtensionActionsOnUi(tab);
        for (int i = 0; i < extActions.Count; i++)
        {
            actions.Add(EditorTitleExtensionTool(group, tab, extActions[i]));
        }
    }

    private void InvokeEditorTitleExtensionCommandOnUi(EditorTab? tab, string commandId, bool isRunMenu)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            return;

        if (tab is not null)
        {
            if (tab.Session.IsDisposed)
                return;
            if (isRunMenu && !string.IsNullOrWhiteSpace(tab.Language))
                preferredRunCommandByLanguage[tab.Language] = commandId;
            Activate(tab);
            DispatchUiCommand(
                commandId,
                CommandOrigin.Toolbar,
                CaptureTabTarget(tab),
                contextOverride: CommandService.CaptureContextSnapshotOnUi(tab));
        }
        else
        {
            DispatchUiCommand(
                commandId,
                CommandOrigin.Toolbar,
                target: null,
                contextOverride: CommandService.CaptureContextSnapshotOnUi(explicitTarget: null));
        }
    }

    internal IReadOnlyList<EditorTitleExtensionAction> GetEditorTitleExtensionActionsOnUi(EditorTab? tab)
    {
        if (tab is not null && tab.Session.IsDisposed)
            return [];

        _ = extensionContextRevision.Value;
        _ = keybindingsRevision.Value;
        _ = appearanceRevision.Value;
        var catalog = extensionCatalog.Value;
        var menus = GetTrustedAvailableMenus(catalog);
        if (menus.Count == 0)
            return [];

        var commands = GetTrustedAvailableCommands(catalog);
        if (commands.Count == 0)
            return [];

        var submenus = GetTrustedAvailableSubmenus(catalog);

        ContextKeySnapshot? context = null;
        List<(string GroupName, int Order, int DeclOrder, EditorTitleExtensionAction Action)>? runMatched = null;
        List<(int Order, int DeclOrder, EditorTitleExtensionAction Action)>? titleMatched = null;
        HashSet<string>? seenRunCommands = null;
        HashSet<string>? seenTitleCommands = null;
        HashSet<string>? seenSubmenus = null;

        for (int i = 0; i < menus.Count; i++)
        {
            var menu = menus[i];
            if (string.Equals(menu.MenuId, MenuIds.EditorTitleRun, StringComparison.Ordinal))
            {
                if (menu.Kind != ExtensionMenuItemKind.Command || string.IsNullOrWhiteSpace(menu.CommandId))
                    continue;

                context ??= CommandService.CaptureContextSnapshotOnUi(tab);
                if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch)
                    continue;

                var command = FindTrustedCommand(commands, menu.CommandId, menu.ExtensionId);
                if (command is null)
                    continue;

                seenRunCommands ??= new HashSet<string>(StringComparer.Ordinal);
                if (!seenRunCommands.Add(command.CommandId))
                    continue;

                bool isEnabled = string.IsNullOrWhiteSpace(command.Enablement) ||
                    GetCachedWhenOnUi(command.Enablement).Evaluate(context).IsMatch;
                var entryDir = catalog.FindExtension(command.ExtensionId)?.EntryDirectory;

                runMatched ??= [];
                runMatched.Add((
                    menu.GroupName ?? string.Empty,
                    menu.GroupOrder ?? int.MaxValue,
                    menu.DeclarationOrder,
                    new EditorTitleExtensionAction(
                        command.CommandId,
                        command.ShortTitle ?? command.QualifiedTitle,
                        command.Icon,
                        command.IconLight,
                        command.IconDark,
                        entryDir,
                        IsEnabled: isEnabled,
                        MenuId: MenuIds.EditorTitleRun,
                        GroupName: menu.GroupName)));
                continue;
            }

            if (!string.Equals(menu.MenuId, MenuIds.EditorTitle, StringComparison.Ordinal))
                continue;

            if (!string.Equals(menu.GroupName, MenuGroupOrder.NavigationGroup, StringComparison.OrdinalIgnoreCase))
                continue;

            if (menu.Kind == ExtensionMenuItemKind.Command)
            {
                if (string.IsNullOrWhiteSpace(menu.CommandId))
                    continue;

                context ??= CommandService.CaptureContextSnapshotOnUi(tab);
                if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch)
                    continue;

                var command = FindTrustedCommand(commands, menu.CommandId, menu.ExtensionId);
                if (command is null)
                    continue;

                seenTitleCommands ??= new HashSet<string>(StringComparer.Ordinal);
                if (!seenTitleCommands.Add(command.CommandId))
                    continue;

                bool isEnabled = string.IsNullOrWhiteSpace(command.Enablement) ||
                    GetCachedWhenOnUi(command.Enablement).Evaluate(context).IsMatch;
                var entryDir = catalog.FindExtension(command.ExtensionId)?.EntryDirectory;

                titleMatched ??= [];
                titleMatched.Add((
                    menu.GroupOrder ?? int.MaxValue,
                    menu.DeclarationOrder,
                    new EditorTitleExtensionAction(
                        command.CommandId,
                        command.ShortTitle ?? command.QualifiedTitle,
                        command.Icon,
                        command.IconLight,
                        command.IconDark,
                        entryDir,
                        IsEnabled: isEnabled,
                        MenuId: MenuIds.EditorTitle,
                        GroupName: menu.GroupName)));
            }
            else if (menu.Kind == ExtensionMenuItemKind.Submenu && !string.IsNullOrWhiteSpace(menu.SubmenuId))
            {
                context ??= CommandService.CaptureContextSnapshotOnUi(tab);
                if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch)
                    continue;

                seenSubmenus ??= new HashSet<string>(StringComparer.Ordinal);
                if (!seenSubmenus.Add(menu.SubmenuId))
                    continue;

                var submenuDef = FindTrustedSubmenu(submenus, menu.SubmenuId, menu.ExtensionId);
                if (submenuDef is null)
                    continue;

                var children = ResolveSubmenuExtensionActionsOnUi(catalog, menus, commands, submenuDef.SubmenuId, context);
                if (children.Count == 0)
                    continue;

                var subEntryDir = catalog.FindExtension(submenuDef.ExtensionId)?.EntryDirectory;
                titleMatched ??= [];
                titleMatched.Add((
                    menu.GroupOrder ?? int.MaxValue,
                    menu.DeclarationOrder,
                    new EditorTitleExtensionAction(
                        CommandId: string.Empty,
                        Title: submenuDef.Label,
                        Icon: submenuDef.Icon,
                        IconLight: submenuDef.IconLight,
                        IconDark: submenuDef.IconDark,
                        EntryDirectory: subEntryDir,
                        IsEnabled: true,
                        MenuId: MenuIds.EditorTitle,
                        SubmenuItems: children,
                        SubmenuId: submenuDef.SubmenuId,
                        GroupName: menu.GroupName)));
            }
        }

        if (runMatched is { Count: > 0 })
        {
            runMatched.Sort(static (a, b) =>
            {
                int byGroup = MenuGroupOrder.CompareGroupNames(a.GroupName, b.GroupName);
                if (byGroup != 0) return byGroup;
                int byOrder = a.Order.CompareTo(b.Order);
                return byOrder != 0 ? byOrder : a.DeclOrder.CompareTo(b.DeclOrder);
            });

            // Remove any duplicate command that was already collected into editor/title/run.
            if (titleMatched is { Count: > 0 } && seenRunCommands is not null)
            {
                titleMatched.RemoveAll(item =>
                    !string.IsNullOrEmpty(item.Action.CommandId) &&
                    seenRunCommands.Contains(item.Action.CommandId));
            }

            EditorTitleExtensionAction runAction;
            if (runMatched.Count == 1)
            {
                runAction = runMatched[0].Action;
            }
            else
            {
                var runActions = new EditorTitleExtensionAction[runMatched.Count];
                int primaryIndex = 0;
                string? preferredCmd = tab is not null && !string.IsNullOrWhiteSpace(tab.Language) &&
                    preferredRunCommandByLanguage.TryGetValue(tab.Language, out var saved)
                    ? saved
                    : null;
                for (int r = 0; r < runMatched.Count; r++)
                {
                    runActions[r] = runMatched[r].Action;
                    if (preferredCmd is not null &&
                        string.Equals(runActions[r].CommandId, preferredCmd, StringComparison.Ordinal))
                    {
                        primaryIndex = r;
                    }
                }

                runAction = runActions[primaryIndex] with { SubmenuItems = runActions };
            }

            titleMatched ??= [];
            // VS Code mounts editor/title/run in editor/title navigation at order -1.
            titleMatched.Add((-1, runMatched[0].DeclOrder, runAction));
        }

        if (titleMatched is null || titleMatched.Count == 0)
            return [];

        titleMatched.Sort(static (a, b) =>
        {
            int byOrder = a.Order.CompareTo(b.Order);
            return byOrder != 0 ? byOrder : a.DeclOrder.CompareTo(b.DeclOrder);
        });

        var result = new EditorTitleExtensionAction[titleMatched.Count];
        for (int i = 0; i < titleMatched.Count; i++)
            result[i] = titleMatched[i].Action;
        return result;
    }

    private IReadOnlyList<EditorTitleExtensionAction> ResolveSubmenuExtensionActionsOnUi(
        ExtensionCatalogSnapshot catalog,
        IReadOnlyList<ExtensionMenuContribution> menus,
        IReadOnlyList<ExtensionCommandContribution> commands,
        string submenuId,
        ContextKeySnapshot context)
    {
        List<(string GroupName, int Order, int DeclOrder, EditorTitleExtensionAction Action)>? items = null;
        HashSet<string>? seen = null;

        for (int i = 0; i < menus.Count; i++)
        {
            var menu = menus[i];
            if (!string.Equals(menu.MenuId, submenuId, StringComparison.Ordinal) ||
                menu.Kind != ExtensionMenuItemKind.Command ||
                string.IsNullOrWhiteSpace(menu.CommandId))
            {
                continue;
            }

            if (!GetCachedWhenOnUi(menu.When).Evaluate(context).IsMatch)
                continue;

            var command = FindTrustedCommand(commands, menu.CommandId, menu.ExtensionId);
            if (command is null)
                continue;

            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seen.Add(command.CommandId))
                continue;

            bool isEnabled = string.IsNullOrWhiteSpace(command.Enablement) ||
                GetCachedWhenOnUi(command.Enablement).Evaluate(context).IsMatch;
            var entryDir = catalog.FindExtension(command.ExtensionId)?.EntryDirectory;

            items ??= [];
            items.Add((
                menu.GroupName ?? string.Empty,
                menu.GroupOrder ?? int.MaxValue,
                menu.DeclarationOrder,
                new EditorTitleExtensionAction(
                    command.CommandId,
                    command.ShortTitle ?? command.QualifiedTitle,
                    command.Icon,
                    command.IconLight,
                    command.IconDark,
                    entryDir,
                    IsEnabled: isEnabled,
                    MenuId: submenuId,
                    GroupName: menu.GroupName)));
        }

        if (items is null || items.Count == 0)
            return [];

        items.Sort(static (a, b) =>
        {
            int byGroup = MenuGroupOrder.CompareGroupNames(a.GroupName, b.GroupName);
            if (byGroup != 0) return byGroup;
            int byOrder = a.Order.CompareTo(b.Order);
            return byOrder != 0 ? byOrder : a.DeclOrder.CompareTo(b.DeclOrder);
        });

        var result = new EditorTitleExtensionAction[items.Count];
        for (int i = 0; i < items.Count; i++)
            result[i] = items[i].Action;
        return result;
    }

    internal static ExtensionCommandContribution? FindTrustedCommand(
        IReadOnlyList<ExtensionCommandContribution> commands,
        string commandId,
        string preferredExtensionId)
    {
        ExtensionCommandContribution? fallback = null;
        for (int c = 0; c < commands.Count; c++)
        {
            var candidate = commands[c];
            if (!string.Equals(candidate.CommandId, commandId, StringComparison.Ordinal))
                continue;
            if (string.Equals(candidate.ExtensionId, preferredExtensionId, StringComparison.OrdinalIgnoreCase))
                return candidate;
            fallback ??= candidate;
        }
        return fallback;
    }

    private static ExtensionSubmenuContribution? FindTrustedSubmenu(
        IReadOnlyList<ExtensionSubmenuContribution> submenus,
        string submenuId,
        string preferredExtensionId)
    {
        ExtensionSubmenuContribution? fallback = null;
        for (int s = 0; s < submenus.Count; s++)
        {
            var candidate = submenus[s];
            if (!string.Equals(candidate.SubmenuId, submenuId, StringComparison.Ordinal))
                continue;
            if (string.Equals(candidate.ExtensionId, preferredExtensionId, StringComparison.OrdinalIgnoreCase))
                return candidate;
            fallback ??= candidate;
        }
        return fallback;
    }

    private Node EditorTitleExtensionTool(EditorGroup group, EditorTab? tab, EditorTitleExtensionAction action)
    {
        bool isLight = IsLightColorThemeOnUi;
        bool isRunMenu = string.Equals(action.MenuId, MenuIds.EditorTitleRun, StringComparison.Ordinal);
        var fallbackIcon = isRunMenu ? ArcIcons.Play : null;
        var glyph = ExtensionIconResolver.BuildCommandIcon(
            action.Icon,
            action.IconLight,
            action.IconDark,
            action.EntryDirectory,
            isLight,
            size: 15,
            inheritColor: true,
            fallbackIcon: fallbackIcon);

        if (action.SubmenuItems is { Count: > 0 } items && (action.SubmenuId is not null || items.Count > 1))
        {
            string dropdownKey = action.SubmenuId is not null
                ? $"{group.Id}:sub:{action.SubmenuId}"
                : $"{group.Id}:run";
            bool isOpen = string.Equals(openEditorTitleDropdownKey.Value, dropdownKey, StringComparison.Ordinal);
            var capturedKey = dropdownKey;
            var capturedTab = tab;

            Node anchorNode;
            if (action.SubmenuId is not null)
            {
                var subBtn = ActionButton(
                    action.Title,
                    isOpen ? "wb-tool wb-tool-active" : "wb-tool",
                    () => openEditorTitleDropdownKey.Value = isOpen ? null : capturedKey,
                    glyph,
                    Glyph(ArcIcons.ChevronDown, 10));
                subBtn.Style = "width:auto;padding:0 4px;gap:2px;";
                subBtn.Attributes["data-slot"] = "tabstrip-ext-submenu";
                subBtn.Attributes["data-submenu-id"] = action.SubmenuId;
                subBtn.Attributes["aria-expanded"] = isOpen ? "true" : "false";
                anchorNode = new Tooltip
                {
                    Key = "ext-editor-sub:" + action.SubmenuId,
                    Content = action.Title,
                    Side = Side.Bottom,
                    Children = [subBtn],
                };
            }
            else
            {
                var capturedPrimary = action;
                var primaryBtn = ActionButton(
                    action.Title,
                    action.IsEnabled ? "wb-tool wb-ext-split-primary" : "wb-tool wb-ext-split-primary wb-tool-disabled",
                    () =>
                    {
                        if (!capturedPrimary.IsEnabled) return;
                        openEditorTitleDropdownKey.Value = null;
                        InvokeEditorTitleExtensionCommandOnUi(capturedTab, capturedPrimary.CommandId, isRunMenu: true);
                    },
                    glyph);
                primaryBtn.Disabled = !action.IsEnabled;
                primaryBtn.Attributes["data-slot"] = "tabstrip-ext-action";
                primaryBtn.Attributes["data-command"] = action.CommandId;
                primaryBtn.Attributes["data-menu-id"] = action.MenuId;
                if (!action.IsEnabled)
                {
                    primaryBtn.Attributes["data-disabled"] = "true";
                    primaryBtn.Attributes["aria-disabled"] = "true";
                }

                var chevronBtn = ActionButton(
                    action.Title,
                    isOpen ? "wb-tool wb-ext-split-chevron wb-tool-active" : "wb-tool wb-ext-split-chevron",
                    () => openEditorTitleDropdownKey.Value = isOpen ? null : capturedKey,
                    Glyph(ArcIcons.ChevronDown, 10));
                chevronBtn.Attributes["data-slot"] = "tabstrip-ext-run-dropdown";
                chevronBtn.Attributes["aria-expanded"] = isOpen ? "true" : "false";

                anchorNode = new Div
                {
                    Class = "wb-ext-split-tool",
                    Children =
                    [
                        new Tooltip
                        {
                            Key = "ext-editor-title:" + action.CommandId,
                            Content = action.Title,
                            Side = Side.Bottom,
                            Children = [primaryBtn],
                        },
                        chevronBtn,
                    ],
                };
            }

            NodeList popupChildren = [];
            if (isOpen)
            {
                string? prevGroup = null;
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var itemGroup = item.GroupName ?? string.Empty;
                    if (i > 0 && !string.Equals(prevGroup, itemGroup, StringComparison.OrdinalIgnoreCase))
                        popupChildren.Add(new Div { Class = "wb-menu-sep" });
                    prevGroup = itemGroup;

                    var itemIcon = ExtensionIconResolver.BuildCommandIcon(
                        item.Icon,
                        item.IconLight,
                        item.IconDark,
                        item.EntryDirectory,
                        isLight,
                        size: 14,
                        inheritColor: true,
                        fallbackIcon: isRunMenu ? ArcIcons.Play : null);

                    var capturedItem = item;
                    var itemBtn = new Button
                    {
                        Key = "ext-title-menu-item:" + item.CommandId,
                        Class = item.IsEnabled ? "wb-button wb-menu-item" : "wb-button wb-menu-item wb-menu-item-disabled",
                        Disabled = !item.IsEnabled,
                        OnClick = _ =>
                        {
                            if (!capturedItem.IsEnabled) return;
                            openEditorTitleDropdownKey.Value = null;
                            InvokeEditorTitleExtensionCommandOnUi(capturedTab, capturedItem.CommandId, isRunMenu);
                        },
                        Children =
                        [
                            itemIcon,
                            new Text(item.Title) { Class = "wb-menu-label" },
                        ],
                    };
                    itemBtn.Attributes["type"] = "button";
                    itemBtn.Attributes["data-slot"] = "tabstrip-ext-menu-item";
                    itemBtn.Attributes["data-command"] = item.CommandId;
                    if (!item.IsEnabled)
                    {
                        itemBtn.Attributes["data-disabled"] = "true";
                        itemBtn.Attributes["aria-disabled"] = "true";
                    }
                    popupChildren.Add(itemBtn);
                }
            }

            return new PopoverPrimitive.Root
            {
                Key = "ext-title-popover:" + dropdownKey,
                Open = isOpen,
                OnOpenChange = next => openEditorTitleDropdownKey.Value = next ? capturedKey : null,
                Children =
                [
                    new PopoverPrimitive.Anchor { AsChild = false, Children = [anchorNode] },
                    new PopoverPrimitive.Portal
                    {
                        Children =
                        [
                            new PopoverPrimitive.Content
                            {
                                Side = Side.Bottom,
                                SideOffset = 4,
                                Align = PopperAlign.End,
                                CollisionPadding = 8,
                                Class = "wb-ext-title-menu",
                                Attributes = new AttributeDictionary
                                {
                                    ["data-slot"] = "tabstrip-ext-dropdown-menu",
                                    ["data-menu-key"] = dropdownKey,
                                },
                                Children = popupChildren,
                            },
                        ],
                    },
                ],
            };
        }

        var capturedAction = action;
        var capturedSingleTab = tab;
        var button = ActionButton(
            action.Title,
            action.IsEnabled ? "wb-tool" : "wb-tool wb-tool-disabled",
            () =>
            {
                if (!capturedAction.IsEnabled) return;
                InvokeEditorTitleExtensionCommandOnUi(capturedSingleTab, capturedAction.CommandId, isRunMenu);
            },
            glyph);
        button.Disabled = !action.IsEnabled;
        button.Attributes["data-slot"] = "tabstrip-ext-action";
        button.Attributes["data-command"] = action.CommandId;
        button.Attributes["data-menu-id"] = action.MenuId;
        if (!action.IsEnabled)
        {
            button.Attributes["data-disabled"] = "true";
            button.Attributes["aria-disabled"] = "true";
        }
        return new Tooltip
        {
            Key = "ext-editor-title:" + action.CommandId,
            Content = action.Title,
            Side = Side.Bottom,
            Children = [button],
        };
    }

    private Node MarkdownPreviewReturnTool(EditorTab tab) =>
        MarkdownPreviewTool(L("layout.returnToSource"), "markdown-preview-return-to-source", ArcIcons.FileCode,
            () => ReturnFromMarkdownPreviewOnUi(tab));

    private Div BuildMarkdownPreviewHost(MarkdownPreviewSession session)
    {
        var host = new Div
        {
            Key = "markdown-preview-host",
            Class = "wb-markdown-preview-host",
            Style = session.IsSplitSide ? "flex:0 0 46%;min-width:260px;" : null,
            Children = [new MarkdownPreviewView(this) { Key = session.SourceTab }],
        };
        host.Attributes["data-slot"] = "markdown-preview-host";
        host.Attributes["data-split-side"] = session.IsSplitSide ? "true" : "false";
        return host;
    }

    private Node MarkdownPreviewFileBar(MarkdownPreviewSession session, bool showBreadcrumbs, bool showReturn)
    {
        var tab = session.SourceTab;
        var items = new NodeList(4);
        if (showBreadcrumbs || showReturn)
            items.Add(new Text(tab.Document.Name) { Class = "wb-truncate" });
        items.Add(new Text(session.IsLiveEditor ? "Markdown Editor" : "Markdown Preview") { Class = "wb-crumb-caption" });
        items.Add(MarkdownPreviewTool(
            session.IsLiveEditor ? L("layout.switchToPreviewOnly") : L("layout.switchToLiveEditor"),
            "markdown-editor-mode-toggle",
            session.IsLiveEditor ? ArcIcons.BookOpen : ArcIcons.Pencil,
            () => SetMarkdownPreviewLiveEditorModeOnUi(!session.IsLiveEditor)));
        if (showReturn)
            items.Add(MarkdownPreviewReturnTool(tab));
        return new Div { Class = "wb-crumbs", Children = items };
    }

    private Node Editors(EditorGroup group, EditorTab? active, MarkdownPreviewSession? inPlacePreview)
    {
        var groupIndex = Array.IndexOf(groups.Value, group);
        var panes = new NodeList();
        bool showWelcome = IsWelcomeShownInGroupOnUi(group, active);
        var mountedTabs = SelectMountedTabsForGroupOnUi(group, active);
        bool isDarkTheme = !IsLightColorThemeOnUi;
        for (int i = 0; i < mountedTabs.Count; i++)
        {
            var tab = mountedTabs[i];
            Node paneContent;
            if (TryGetNonTextTabPayloadOnUi(tab, out var nonTextPayload))
            {
                paneContent = nonTextPayload switch
                {
                    ExtensionDiff proposal => BuildExtensionDiffOnUi(tab, proposal),
                    ExtensionWebview webview => WebviewEditorOnUi(webview, tab, active, groupIndex),
                    ImagePreviewDescriptor img => new ImagePreviewView(
                        this,
                        img,
                        isDarkTheme,
                        onOpenSvgSource: img.IsSvg ? () => OpenSvgSourceFromPreviewOnUi(tab) : null,
                        onRevealInOs: () => RevealInOsFileManagerOnUi(img.FilePath),
                        onOpenInSystem: () => OpenFileInSystemAppOnUi(img.FilePath))
                    {
                        Key = $"img-preview:{tab.Session.SessionId}",
                    },
                    BinaryPlaceholderDescriptor bin => new BinaryFilePlaceholderView(
                        this,
                        bin,
                        isDarkTheme,
                        onOpenInSystem: () => OpenFileInSystemAppOnUi(bin.FilePath),
                        onRevealInOs: () => RevealInOsFileManagerOnUi(bin.FilePath))
                    {
                        Key = $"bin-placeholder:{tab.Session.SessionId}",
                    },
                    null => new Div(),
                };
            }
            else
            {
                var editorPane = new EditorPane(tab, minimap, wrap)
                {
                    OnContextMenuRequested = HandleEditorPaneContextMenuRequested,
                    OnFocusChanged = HandleEditorPaneFocusChanged,
                    IsActiveTab = t => current.Peek() == t && !WelcomeTabActiveState.Peek(),
                };

                bool showUntitledHint = tab == active &&
                                        !showWelcome &&
                                        tab.Document.IsUntitled &&
                                        !tab.Dirty.Value &&
                                        tab.Document.Text.Length == 0;
                if (showUntitledHint)
                {
                    var langShortcut = OperatingSystem.IsMacOS() ? "⌘K M" : "Ctrl+K M";
                    var langLink = ActionButton(
                        L("untitled.selectLanguage"),
                        "wb-untitled-hint-link",
                        OpenLanguageModePickerOnUi,
                        new Text(L("untitled.selectLanguage")));
                    langLink.Attributes["data-slot"] = "untitled-select-language";
                    var hintOverlay = new Div
                    {
                        Class = "wb-untitled-hint",
                        Children =
                        [
                            new Text(L("untitled.hintPrefix")) { Class = "wb-untitled-hint-text" },
                            langLink,
                            new Text(L("untitled.hintSuffix", langShortcut)) { Class = "wb-untitled-hint-text" },
                        ],
                    };
                    hintOverlay.Attributes["data-slot"] = "untitled-editor-hint";
                    paneContent = new Div
                    {
                        Class = "wb-pane wb-untitled-pane-host",
                        Children = [editorPane, hintOverlay],
                    };
                }
                else
                {
                    paneContent = editorPane;
                }
            }
            var container = new Div
            {
                Key = tab,
                Class = !showWelcome && tab == active && inPlacePreview is null && comparison.Value?.Tab != tab ? "wb-pane" : "wb-hidden",
                Children = [paneContent],
            };
            container.Attributes["data-slot"] = "editor-pane";
            container.Attributes["data-editor-id"] = tab.EditorId;
            if (groupIndex >= 0)
                container.Attributes["data-group-index"] = groupIndex.ToString();
            panes.Add(container);
        }
        if (comparison.Value is { } diff && diff.Tab == active)
        {
            _ = DiffNavRevisionState.Value;
            bool sideBySide = EffectiveDiffRenderSideBySideOnUi;
            bool ignoreTrimWs = EffectiveDiffIgnoreTrimWhitespaceOnUi;
            var isLightTheme = BuiltInColorThemeCatalog.ResolveDescriptor(ResolvedActiveColorThemeIdOnUi).IsLight;
            var overviewWidth = CurrentDiffOverviewRulerWidthPx;
            var savedHunks = AwA.Code.Core.Git.GitHunkPatchBuilder.ComputeHunks(diff.Original, diff.Tab.Document.Text);
            var activeHunkIdx = savedHunks.Count > 0 ? Math.Clamp(diffActiveHunkIndex.Peek(), 0, savedHunks.Count - 1) : -1;
            var savedHunkCount = savedHunks.Count;
            var diffHost = new Div
            {
                Key = diff,
                Style = "height:100%;width:100%;min-height:0;display:flex;flex-direction:column;",
                Children =
                [
                    SourceControlView.BuildSavedDiffHeader(this, diff.Tab.Document.Path, diff.Original, diff.Tab.Document.Text, sideBySide, ignoreTrimWs),
                    new Div
                    {
                        Key = ("saved-diff-body", diff),
                        Style = "display:flex;flex-direction:row;flex:1;min-height:0;min-width:0;width:100%;overflow:hidden;",
                        Children =
                        [
                            new DiffEditor
                            {
                                Key = diff, OriginalText = diff.Original, ModifiedText = diff.Tab.Document.Text,
                                LanguageId = diff.Tab.Language, IsReadOnly = true,
                                RenderSideBySide = sideBySide,
                                IgnoreTrimWhitespace = ignoreTrimWs,
                                HideUnchangedRegions = GitDiffHideUnchangedRegionsState.Value,
                                OnReady = RegisterActiveDiffEditorOnUi,
                                InlineStyle = "flex:1;min-width:0;min-height:0;height:100%;border-width:0;border-radius:0",
                            },
                            new DiffOverviewRuler
                            {
                                Key = ("saved-diff-overview", diff),
                                OriginalText = diff.Original,
                                ModifiedText = diff.Tab.Document.Text,
                                PrecomputedHunks = savedHunks,
                                ActiveHunkIndex = activeHunkIdx,
                                WidthPx = overviewWidth,
                                IsLightTheme = isLightTheme,
                                RenderSideBySide = sideBySide,
                                HideUnchangedRegions = GitDiffHideUnchangedRegionsState.Value,
                                OnSelectHunk = idx => JumpToDiffOverviewHunkOnUi(idx, savedHunkCount),
                                OnNavigate = (target, diffBody) => JumpToDiffOverviewTargetOnUi(
                                    target,
                                    savedHunkCount,
                                    diffBody,
                                    string.Create(
                                        CultureInfo.InvariantCulture,
                                        $"saved:{diff.Tab.Document.Path}:{(ignoreTrimWs ? 1 : 0)}:{diff.Original.Length}:{diff.Tab.Document.Text.Length}")),
                            },
                        ],
                    },
                ],
            };
            diffHost.Attributes["data-slot"] = "saved-diff-view";
            diffHost.Attributes["data-diff-side-by-side"] = sideBySide ? "true" : "false";
            diffHost.Attributes["data-diff-ignore-trim-whitespace"] = ignoreTrimWs ? "true" : "false";
            panes.Add(diffHost);
        }
        if (showWelcome)
        {
            panes.Add(new WelcomeView(this) { Key = "welcome-view" });
        }
        else if (active is null)
        {
            var emptyStage = new Div { Key = "empty-editor-stage", Class = "wb-empty-stage" };
            emptyStage.Attributes["data-slot"] = "empty-editor-stage";
            panes.Add(emptyStage);
        }
        if (inPlacePreview is not null)
            panes.Add(BuildMarkdownPreviewHost(inPlacePreview));
        return new Div { Key = "group-editor-panes", Class = "wb-editors", Children = panes };
    }

    private Node Group(EditorGroup group)
    {
        _ = SettingsUiRevisionState.Value;
        _ = appearanceRevision.Value;
        var tab = group.Selected.Value;
        var caption = comparison.Value is { } diff && diff.Tab == tab ? (diff.Conflict ? L("layout.diffDiskCurrent") : L("layout.diffSavedCurrent")) : "";
        bool showWelcome = IsWelcomeShownInGroupOnUi(group, tab);
        bool showBreadcrumbs = !showWelcome && CurrentBreadcrumbsEnabled &&
            !(tab is not null && TryGetNonTextTabPayloadOnUi(tab, out var payload) &&
              payload.Value is ExtensionWebview);
        var showTabs = CurrentShowTabs;
        var inPlacePreview = GetInPlaceMarkdownPreviewOnUi(tab);
        bool hideTabStrip = string.Equals(showTabs, "none", StringComparison.OrdinalIgnoreCase);
        Node tabStripNode;
        if (hideTabStrip)
        {
            var hiddenStrip = new Div { Class = "wb-hidden" };
            hiddenStrip.Attributes["data-slot"] = "tab-strip-hidden";
            tabStripNode = hiddenStrip;
        }
        else
        {
            tabStripNode = TabStrip(group, tab, showTabs, inPlacePreview is not null);
        }
        return new Div { Class = "wb-group", Children =
        [
            tabStripNode,
            inPlacePreview is not null ? MarkdownPreviewFileBar(inPlacePreview, showBreadcrumbs, hideTabStrip)
                : tab == null || !showBreadcrumbs ? new Div { Class = "wb-hidden" } : new BreadcrumbsBar(this, tab, caption) { Key = tab },
            Editors(group, tab, inPlacePreview),
        ] };
    }

    private string FormatStatusBarLanguage(string? languageId) => languageId switch
    {
        "csharp" => "C#",
        "typescript" => "TypeScript",
        "typescriptreact" => "TypeScript JSX",
        "javascript" => "JavaScript",
        "javascriptreact" => "JavaScript JSX",
        "python" => "Python",
        "cpp" => "C++",
        "c" => "C",
        "json" => "JSON",
        "jsonc" => "JSON with Comments",
        "markdown" => "Markdown",
        "css" => "CSS",
        "html" => "HTML",
        "xml" => "XML",
        "plaintext" => L("status.plainText"),
        var lang => LanguageRegistry.GetDisplayName(lang),
    };

    private string FormatStatusBarIndentation(EditorTab? tab)
    {
        if (tab is null)
            return "";
        var settings = tab.Settings.Value;
        var size = settings is { TabSize: > 0 } ? settings.TabSize : 4;
        var insertSpaces = settings?.InsertSpaces ?? true;
        if (settings is { DetectIndentation: true } &&
            tab.TryGetDetectedIndentation(out var detectedInsertSpaces, out var detectedTabSize))
        {
            if (!settings.HasExplicitInsertSpacesOverride)
                insertSpaces = detectedInsertSpaces;
            if (!settings.HasExplicitTabSizeOverride && detectedInsertSpaces)
                size = detectedTabSize;
        }
        return insertSpaces
            ? L("status.spaces", size)
            : L("status.tabSize", size);
    }

    private Node Status(EditorTab? tab)
    {
        _ = statusPickerRevision.Value;
        var baseline = tab?.Document.Saved;
        var host = extensionHostStatus.Value;
        var dirtyCount = CountDirtyUniqueSessionsOnUi();
        bool hasInstalledExtensions = extensionCatalog.Value.Extensions.Count > 0;
        bool hasExtensionHostError = !options.DisableExtensionHost &&
            !string.IsNullOrWhiteSpace(host.ErrorMessage) &&
            (host.BundleAvailable || hasInstalledExtensions);

        var statusChildren = new NodeList
        {
            new Div { Class = "wb-local", Children = [Glyph(ArcIcons.Code, 15)] },
            BuildStatusBarWorkspaceTrustBadgeOnUi(),
            new StatusBarGitBranchButton(this),
            BuildStatusBarProblemsButton(),
        };
        AppendExtensionStatusBarItemsOnUi(statusChildren, Core.ExtensionStatusBarAlignment.Left);
        AppendExtensionProgressItemsOnUi(statusChildren);
        statusChildren.Add(BuildStatusBarDebugIndicator());
        statusChildren.Add(BuildStatusBarTaskIndicator());
        if (BuildStatusBarUpdateIndicatorOnUi() is { } updateIndicator)
            statusChildren.Add(updateIndicator);

        if (dirtyCount > 0)
        {
            var unsavedBtn = ActionButton(
                L("explorer.unsavedChanges"),
                "wb-changes wb-status-item",
                OpenSourceControlSidebarFromCommandOnUi,
                Glyph(ArcIcons.GitCompareArrows, 13),
                new Text(L("status.changes", dirtyCount)));
            unsavedBtn.Attributes["data-slot"] = "status-unsaved-changes";
            statusChildren.Add(unsavedBtn);
        }

        if (extensionBusy.Value || hasExtensionHostError)
        {
            var extStatusBtn = ActionButton(
                hasExtensionHostError ? L("extensionHost.errorWithReason", host.ErrorMessage) : L("extensionHost.loading"),
                hasExtensionHostError ? "wb-changes wb-status-item wb-status-ext-error" : "wb-changes wb-status-item",
                () => DispatchUiCommand("workbench.view.extensions", CommandOrigin.Toolbar),
                Glyph(hasExtensionHostError ? ArcIcons.TriangleAlert : ArcIcons.LoaderCircle, 13, spin: !hasExtensionHostError),
                new Text(hasExtensionHostError ? L("extensionHost.error") : L("extensionHost.loading")));
            extStatusBtn.Attributes["data-slot"] = "status-extension-host";
            statusChildren.Add(extStatusBtn);
        }

        if (!string.IsNullOrEmpty(pendingChordHint.Value))
            statusChildren.Add(new Text(pendingChordHint.Value!) { Class = "wb-chord-hint" });
        if (busy.Value)
            statusChildren.Add(new Text(L("extensionHost.processing")) { Class = "wb-status-meta" });

        statusChildren.Add(new Div { Class = "wb-fill" });
        AppendExtensionStatusBarItemsOnUi(statusChildren, Core.ExtensionStatusBarAlignment.Right);
        statusChildren.Add(BuildStatusBarGitBlameOnUi());

        if (tab is not null)
        {
            if (comparison.Value == null)
            {
                var cursorBtn = ActionButton(
                    L("layout.gotoLineColumn"),
                    "wb-status-item",
                    () => OpenQuickOpenOnUi(":"),
                    new CursorLabel(this, tab) { Key = tab });
                cursorBtn.Attributes["data-slot"] = "status-cursor";
                statusChildren.Add(cursorBtn);
            }

            var indentText = FormatStatusBarIndentation(tab);
            if (!string.IsNullOrEmpty(indentText))
            {
                var indentBtn = ActionButton(
                    L("layout.selectIndentation"),
                    "wb-status-item",
                    OpenIndentationPickerOnUi,
                    new Text(indentText));
                indentBtn.Attributes["data-slot"] = "status-indent";
                statusChildren.Add(indentBtn);
            }

            var encodingLabel = GetEffectiveTabEncodingLabelOnUi(tab);
            if (!string.IsNullOrEmpty(encodingLabel))
            {
                var encodingBtn = ActionButton(
                    L("layout.selectEncoding"),
                    "wb-status-item",
                    OpenEncodingPickerOnUi,
                    new Text(encodingLabel));
                encodingBtn.Attributes["data-slot"] = "status-encoding";
                statusChildren.Add(encodingBtn);
            }

            if (baseline is not null)
            {
                var eolLabel = GetEffectiveTabEolOnUi(tab) == "\r\n" ? "CRLF" : "LF";
                var eolBtn = ActionButton(
                    L("layout.selectEol"),
                    "wb-status-item",
                    OpenEndOfLinePickerOnUi,
                    new Text(eolLabel));
                eolBtn.Attributes["data-slot"] = "status-eol";
                eolBtn.Attributes["data-eol"] = eolLabel;
                statusChildren.Add(eolBtn);
            }

            var langGlyph = new Text("{}") { Class = "wb-status-lang-glyph" };
            langGlyph.Attributes["data-slot"] = "status-language-glyph";
            var langBtn = ActionButton(
                L("layout.selectLanguageMode"),
                "wb-status-item wb-status-lang",
                OpenLanguageModePickerOnUi,
                langGlyph,
                new Text(FormatStatusBarLanguage(tab.Language)));
            langBtn.Attributes["data-slot"] = "status-language";
            langBtn.Attributes["data-language-id"] = tab.Language;
            statusChildren.Add(langBtn);
        }
        else if (pendingEncodingReopen.Value is { } pending)
        {
            if (!string.IsNullOrEmpty(pending.CursorText))
            {
                var cursorBtn = ActionButton(L("layout.gotoLineColumn"), "wb-status-item", () => OpenQuickOpenOnUi(":"), new Text(pending.CursorText));
                cursorBtn.Attributes["data-slot"] = "status-cursor";
                statusChildren.Add(cursorBtn);
            }
            if (!string.IsNullOrEmpty(pending.IndentText))
            {
                var indentBtn = ActionButton(L("layout.selectIndentation"), "wb-status-item", OpenIndentationPickerOnUi, new Text(pending.IndentText));
                indentBtn.Attributes["data-slot"] = "status-indent";
                statusChildren.Add(indentBtn);
            }
            if (!string.IsNullOrEmpty(pending.EncodingLabel))
            {
                var encodingBtn = ActionButton(L("layout.selectEncoding"), "wb-status-item", OpenEncodingPickerOnUi, new Text(pending.EncodingLabel));
                encodingBtn.Attributes["data-slot"] = "status-encoding";
                statusChildren.Add(encodingBtn);
            }
            if (!string.IsNullOrEmpty(pending.EolLabel))
            {
                var eolBtn = ActionButton(L("layout.selectEol"), "wb-status-item", OpenEndOfLinePickerOnUi, new Text(pending.EolLabel));
                eolBtn.Attributes["data-slot"] = "status-eol";
                eolBtn.Attributes["data-eol"] = pending.EolLabel;
                statusChildren.Add(eolBtn);
            }
            if (!string.IsNullOrEmpty(pending.LanguageId))
            {
                var langGlyph = new Text("{}") { Class = "wb-status-lang-glyph" };
                langGlyph.Attributes["data-slot"] = "status-language-glyph";
                var langBtn = ActionButton(
                    L("layout.selectLanguageMode"),
                    "wb-status-item wb-status-lang",
                    OpenLanguageModePickerOnUi,
                    langGlyph,
                    new Text(FormatStatusBarLanguage(pending.LanguageId)));
                langBtn.Attributes["data-slot"] = "status-language";
                langBtn.Attributes["data-language-id"] = pending.LanguageId;
                statusChildren.Add(langBtn);
            }
        }

        statusChildren.Add(BuildStatusBarNotificationBellOnUi());

        var statusBar = new Div { Class = "wb-status", Children = statusChildren };
        statusBar.Attributes["data-slot"] = "workbench-status-bar";
        return statusBar;
    }

    private Node BuildSettingsEditorTabHostOnUi()
    {
        var tabItems = new NodeList();
        var openTabs = tabs.Value;
        for (int i = 0; i < openTabs.Length; i++)
        {
            var openTab = openTabs[i];
            var name = GetTabDisplayTitleOnUi(openTab);
            var btn = ActionButton(
                name,
                "wb-tab-name",
                () =>
                {
                    CloseSettingsEditorTabOnUi();
                    Activate(openTab);
                },
                GetTabIconOnUi(openTab, name),
                new Text(name) { Class = "wb-truncate" });
            tabItems.Add(new Div
            {
                Key = $"settings-host-code-tab:{openTab.EditorId}",
                Class = "wb-tab",
                Children = [btn],
            });
        }

        var settingsTabLabel = ActionButton(
            L("settings.title"),
            "wb-tab-name",
            () => { },
            Glyph(ArcIcons.Settings, 14),
            new Text(L("settings.title")) { Class = "wb-truncate" });
        var settingsTabClose = ActionButton(
            L("layout.closeSettingsTab"),
            "wb-close",
            CloseSettingsEditorTabOnUi,
            Glyph(ArcIcons.X, 14));
        settingsTabClose.Attributes["data-slot"] = "settings-editor-tab-close";

        var settingsTabNode = new Div
        {
            Key = "settings-editor-tab",
            Class = "wb-tab wb-active",
            Children = [settingsTabLabel, settingsTabClose],
        };
        settingsTabNode.Attributes["data-slot"] = "settings-editor-tab";
        tabItems.Add(settingsTabNode);

        var strip = new Div
        {
            Class = "wb-strip",
            Children =
            [
                new Div { Class = "wb-tabs", Children = tabItems },
            ],
        };
        strip.Attributes["data-slot"] = "settings-editor-tab-strip";

        var pageWrap = new Div
        {
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;min-width:0;overflow:hidden;",
            Children = [RenderSettingsEditorPageOnUi()],
        };

        var host = new Div
        {
            Key = "settings-editor-tab-host",
            Class = "wb-editor-stage wb-settings-editor-tab-host",
            Children = [strip, pageWrap],
        };
        host.Attributes["data-slot"] = "settings-editor-tab-host";
        return host;
    }

    private Node CloseDialog(CloseRequest close)
    {
        string name = close.Targets.Length == 1 ? $"“{close.Targets[0].Document.Name}”" : L("layout.filesCount", close.Targets.Length);
        return new Dialog
        {
            Open = true, OnOpenChange = open => { if (!open) prompt.Value = null; },
            Children = [new DialogContent { ShowCloseButton = false, Children =
            [
                new DialogTitle { Children = [new Text(L("layout.saveChangesTitle", name))] },
                new DialogDescription { Children = [new Text(L("layout.unsavedWillLose"))] },
                new DialogFooter { Children =
                [
                    ActionButton(L("layout.saveChanges"), "wb-dialog-button wb-primary", () => Resolve(close, false), new Text(L("layout.save"))),
                    ActionButton(L("layout.dontSave"), "wb-dialog-button", () => Resolve(close, true), new Text(L("layout.dontSave"))),
                    ActionButton(L("explorer.cancel"), "wb-dialog-button", () => prompt.Value = null, new Text(L("explorer.cancel"))),
                ] },
            ] }],
        };
    }

    protected override Node Build()
    {
        _ = SettingsUiRevisionState.Value;
        _ = appearanceRevision.Value;
        MarkExplorerContextMenuHostedByWorkbenchRootOnUi();

        UseEffect(() =>
        {
            bool codeActionOrRenameOpen = false;
            QueryCodeActionOrRenameOverlayOpen(ref codeActionOrRenameOpen);
            if (!codeActionOrRenameOpen &&
                !IsQuickOpenOpenOnUi &&
                !IsTopMenuOpenOnUi &&
                !manageMenuOpen.Peek() &&
                !SettingsModalOpenState.Peek() &&
                !SettingsEditorTabOpenState.Peek() &&
                !KeybindingsEditorTabOpenState.Peek() &&
                !GitGraphOpenState.Peek() &&
                !IsExplorerOrTabContextMenuOpen &&
                GetFocusedExplorerEntryOnUi() is null &&
                !IsExplorerFilterOpen &&
                !IsVsCodeImportDialogOpenOnUi &&
                !IsFirstRunWelcomeOpenOnUi &&
                !IsGitGutterPeekOpen &&
                !IsGutterBreakpointEditorOpen &&
                prompt.Peek() is null &&
                gitPendingDiscard.Peek() is null &&
                trustPrompt.Peek() is null &&
                !IsWorkspaceTrustPromptOpenOnUi &&
                quickPick.Peek() is null &&
                contextMenu.Peek() is null)
            {
                if (GetInPlaceMarkdownPreviewOnUi(current.Peek()) is not null)
                    FocusMountedSlotElementOnUi("markdown-preview-body");
                else
                    ActiveEditor?.FocusEditor();
            }
            return null;
        }, current.Value, GetInPlaceMarkdownPreviewOnUi(current.Value) is not null, comparison.Value, prompt.Value, gitPendingDiscard.Value, trustPrompt.Value, workspaceTrustPrompt.Value, quickPick.Value, contextMenu.Value, KeybindingsEditorTabOpenState.Value, GitGraphOpenState.Value);

        UseEffect(() =>
        {
            if (HierarchyOpenState.Peek())
            {
                SelectSecondarySideBarViewOnUi(SecondarySideBarView.Hierarchy);
                SetSecondarySideBarVisibleOnUi(true);
            }
            return null;
        }, HierarchyOpenState.Value);

        UseEffect(() =>
        {
            if (!explorerFilterOpen.Peek())
                return null;

            bool cancelled = false;
            Post(() =>
            {
                if (cancelled || !explorerFilterOpen.Peek())
                    return;
                if (explorerFilterInputRef.Current is { IsAttached: true } inputEl)
                    inputEl.Focus();
                else
                    FocusMountedSlotElementOnUi("explorer-filter-input");
            });
            return () => cancelled = true;
        }, explorerFilterOpen.Value);

        UseEffect(() =>
        {
            RecordWorkspaceOpenedForLifecycle(folder.Value, workspaceFilePath: null, skipIfEmptyDirectory: true);
            return null;
        }, folder.Value);

        var welcomeStep = firstRunStep.Value;
        UseEffect(() =>
        {
            if (welcomeStep.HasValue)
                FocusMountedSlotElementOnUi("first-run-heading");
            return null;
        }, welcomeStep);
        if (welcomeStep is { } step)
        {
            var welcomeChildren = new NodeList();
            if (IsCustomWindowChromeEnabled)
                welcomeChildren.Add(BuildFirstRunWindowChrome());
            welcomeChildren.Add(BuildFirstRunWelcome(step));
            return BuildWorkbenchRoot(welcomeChildren, [], isZenMode: false, isCenteredLayout: false, onboarding: true);
        }

        var gitDiffView = BuildGitDiffViewOnUi();
        bool showGitGraphTab = !wrappedByExternalSettingsHarness &&
            gitDiffView is null &&
            GitGraphOpenState.Value;
        bool showKeybindingsEditorTab = !wrappedByExternalSettingsHarness &&
            gitDiffView is null &&
            !showGitGraphTab &&
            KeybindingsEditorTabOpenState.Value;
        bool showSettingsEditorTab = !wrappedByExternalSettingsHarness &&
            gitDiffView is null &&
            !showGitGraphTab &&
            !showKeybindingsEditorTab &&
            SettingsEditorTabOpenState.Value;
        bool showExtensionDetailTab = !wrappedByExternalSettingsHarness &&
            gitDiffView is null &&
            !showGitGraphTab &&
            !showKeybindingsEditorTab &&
            !showSettingsEditorTab &&
            ExtensionDetailTabOpenState.Value;
        bool showEditorStage = gitDiffView is null && !showGitGraphTab && !showKeybindingsEditorTab && !showSettingsEditorTab && !showExtensionDetailTab;
        var mdPreview = !wrappedByExternalSettingsHarness && showEditorStage
            ? MarkdownPreviewState.Value
            : null;
        var centerChildren = new NodeList();
        if (BuildRestrictedModeBannerOnUi() is { } restrictedBanner)
            centerChildren.Add(restrictedBanner);

        var editorStageChildren = new NodeList
        {
            new Div
            {
                Key = "editor-grid-host",
                Class = showEditorStage ? "wb-editor-stage" : "wb-hidden",
                Children = [Grid()],
            },
        };
        if (mdPreview is { IsSplitSide: true })
            editorStageChildren.Add(BuildMarkdownPreviewHost(mdPreview));

        centerChildren.Add(new Div
        {
            Key = "editor-stage-shell",
            Class = showEditorStage ? "wb-editor-stage" : "wb-hidden",
            Style = "flex-direction: row;",
            Children = editorStageChildren,
        });
        if (gitDiffView is not null)
            centerChildren.Add(gitDiffView);
        else if (showGitGraphTab)
            centerChildren.Add(BuildGitGraphTabHostOnUi());
        else if (showKeybindingsEditorTab)
            centerChildren.Add(BuildKeybindingsEditorTabHostOnUi());
        else if (showSettingsEditorTab)
            centerChildren.Add(BuildSettingsEditorTabHostOnUi());
        else if (showExtensionDetailTab)
            centerChildren.Add(BuildExtensionDetailTabHostOnUi());
        if (BuildBottomPanel() is { } bottomPanel)
            centerChildren.Add(bottomPanel);

        bool isZenMode = ZenModeActiveState.Value;
        bool isCenteredLayout = CenteredEditorLayoutState.Value;

        var mainChildren = new NodeList(4);
        if (!isZenMode)
            mainChildren.Add(Rail());
        mainChildren.Add(Sidebar());
        if (RenderPrimarySidebarSashOnUi() is { } sidebarSash)
            mainChildren.Add(sidebarSash);
        mainChildren.Add(new Div { Class = "wb-center", Ref = centerAreaRef, Children = centerChildren });
        if (BuildSecondarySideBarOnUi() is { } secondarySideBar)
            mainChildren.Add(secondarySideBar);

        var children = new NodeList();
        if (!isZenMode)
            children.Add(TitleBar());
        children.Add(new Div
        {
            Class = "wb-main",
            Children = mainChildren,
        });
        if (error.Value is { } message) children.Add(new Div { Class = "wb-error", Children =
        [
            Glyph(ArcIcons.CircleAlert), new Text(message) { Class = "wb-truncate" },
            new Div { Class = "wb-fill" }, ActionButton(L("layout.closeMessage"), "wb-tool", () => error.Value = null, Glyph(ArcIcons.X)),
        ] });
        if (CurrentStatusBarVisible && !ShouldHideStatusBarForZenModeOnUi)
            children.Add(Status(current.Value));
        if (BuildZenModeExitBadgeOnUi() is { } zenBadge)
            children.Add(zenBadge);
        // Native child windows sit above ordinary z-index layers. An AwAUI portal lets
        // UIHost detect overlap, show a snapshot and restore the same WebView on dismissal.
        // Overlays always live in that one keyed portal: choosing the parent by webview count
        // re-parented, and so remounted, every open overlay (losing quick input text, focus and
        // selection) whenever the first webview opened or the last one closed.
        var overlays = new NodeList();
        if (palette.Value) overlays.Add(new CommandPalette(this));
        if (quickPick.Value is { } activeQuickInput)
        {
            Node quickInputNode = activeQuickInput switch
            {
                QuickPickSessionOverlay qp => new QuickPickOverlay(qp.Controller) { Key = qp.Controller },
                InputBoxOverlayState ib => new InputBoxOverlay(ib.Controller) { Key = ib.Controller },
                ImperativeQuickPickOverlayState imp => new ImperativeQuickPickOverlay(imp.Controller) { Key = imp.Controller },
            };
            overlays.Add(quickInputNode);
        }
        if (contextMenu.Value is { } ctxMenu) overlays.Add(new EditorContextMenuOverlay(this, ctxMenu) { Key = ctxMenu });
        AppendCodeActionAndRenameOverlays(overlays);
        AppendQuickOpenOverlayOnUi(overlays);
        if (RenderFloatingDebugToolbarOnUi() is { } floatingDebugToolbar) overlays.Add(floatingDebugToolbar);
        if (BuildTopMenuDropdownOverlayOnUi() is { } topMenuOverlay) overlays.Add(topMenuOverlay);
        if (RenderManageMenuOverlayOnUi() is { } manageMenuOverlay) overlays.Add(manageMenuOverlay);
        if (RenderExplorerAndTabContextMenuOverlayForWorkbenchRootOnUi() is { } explorerOrTabContextOverlay)
            overlays.Add(explorerOrTabContextOverlay);
        if (!wrappedByExternalSettingsHarness && RenderSettingsModalOverlayOnUi() is { } settingsModalOverlay)
            overlays.Add(settingsModalOverlay);
        if (prompt.Value is { } question) overlays.Add(CloseDialog(question));
        if (gitPendingDiscard.Value is { } pendingGitDiscard)
            overlays.Add(SourceControlView.BuildDiscardConfirmationDialog(this, pendingGitDiscard, gitBusy.Value));
        if (trustPrompt.Value is { } trust) overlays.Add(TrustDialog(trust));
        if (RenderWorkspaceTrustDialogOnUi() is { } wsTrustDialog) overlays.Add(wsTrustDialog);
        if (RenderVsCodeImportDialogOnUi() is { } vsCodeImportDialog) overlays.Add(vsCodeImportDialog);
        if (RenderAboutDialogOverlayOnUi() is { } aboutDialog) overlays.Add(aboutDialog);
        overlays.Add(BuildChordGuideOverlayOnUi());
        if (RenderNotificationCenterOverlayOnUi() is { } notifOverlay) overlays.Add(notifOverlay);
        if (RenderExternalFileDropOverlayOnUi() is { } externalDropOverlay) overlays.Add(externalDropOverlay);
        return BuildWorkbenchRoot(children, overlays, isZenMode, isCenteredLayout);
    }

    private Node BuildWorkbenchRoot(NodeList children, NodeList overlays, bool isZenMode, bool isCenteredLayout, bool onboarding = false)
    {
        AppendWindowResizeGripsOnUi(children);

        var effectiveTheme = EffectivePreviewOrConfiguredThemeIdOnUi;
        var effectiveDensity = EffectiveLayoutDensityOnUi;
        var effectiveZoom = EffectiveZoomLevelOnUi;
        var zoomScale = EffectiveZoomScaleOnUi;
        var effectiveMotion = ResolveEffectiveMotionLevelOnUi();
        var themeClass = ResolveThemeRootClass(effectiveTheme);
        var densityClass = ResolveDensityRootClass(effectiveDensity);
        var motionClass = WorkbenchMotion.MotionRootClass(effectiveMotion);
        var frameClasses = BuildWindowFrameRootClassesOnUi();
        SyncHostClearColorOnUi();
        SyncHostWindowTitleOnUi();
        SyncHostContentScaleOnUi(zoomScale);
        var rootClassParts = new List<string>(8) { "wb-root", themeClass, densityClass };
        if (!string.IsNullOrEmpty(motionClass)) rootClassParts.Add(motionClass);
        if (!string.IsNullOrEmpty(frameClasses)) rootClassParts.Add(frameClasses);
        if (isZenMode) rootClassParts.Add("wb-zen-mode");
        if (isCenteredLayout) rootClassParts.Add("wb-centered-layout");
        var rootClass = string.Join(' ', rootClassParts);
        // window.zoomLevel scales the whole window (layout, text, hit testing, overlays and portals) through
        // UIHost.ContentScale, so CSS px stay unscaled here. --wb-zoom only lets chrome that must keep a constant
        // on-screen size (window resize grips) divide the zoom back out.
        var rootStyle = string.Create(CultureInfo.InvariantCulture, $"--wb-zoom:{zoomScale:0.###};");
        // Portal content is outside the physical workbench subtree, so events do not bubble to
        // the root below. Mirror its theme, key and external-drop handling without adding a
        // full-window hit-test surface (the drop overlay itself lives in this portal).
        if (!onboarding)
        {
            children.Add(new Portal
            {
                Key = "workbench-overlays",
                Children = [new Div
                {
                    Class = rootClass,
                    Style = rootStyle + "display:contents;",
                    OnKeyDownCapture = KeyDown,
                    OnDragEnter = HandleWorkbenchDragEnterOnUi,
                    OnDragOver = HandleWorkbenchDragOverOnUi,
                    OnDragLeave = HandleWorkbenchDragLeaveOnUi,
                    OnDrop = HandleWorkbenchDropOnUi,
                    Children = overlays,
                }],
            });
        }
        var rootDiv = new Div
        {
            Ref = workbenchRootRef,
            Class = rootClass,
            Style = rootStyle,
            OnKeyDownCapture = onboarding ? null : KeyDown,
            OnPointerDownCapture = onboarding ? null : HandleWorkbenchRootPointerDownCaptureOnUi,
            OnPointerMove = onboarding ? null : MoveExplorerViewDragOnUi,
            OnPointerUp = onboarding ? null : e => EndExplorerViewDragOnUi(e, cancel: false),
            OnPointerCancel = onboarding ? null : e => EndExplorerViewDragOnUi(e, cancel: true),
            OnDragEnter = onboarding ? null : HandleWorkbenchDragEnterOnUi,
            OnDragOver = onboarding ? null : HandleWorkbenchDragOverOnUi,
            OnDragLeave = onboarding ? null : HandleWorkbenchDragLeaveOnUi,
            OnDrop = onboarding ? null : HandleWorkbenchDropOnUi,
            Children = children,
        };
        rootDiv.Attributes["data-theme"] = effectiveTheme;
        rootDiv.Attributes["data-density"] = effectiveDensity;
        rootDiv.Attributes["data-motion"] = effectiveMotion.ToString().ToLowerInvariant();
        rootDiv.Attributes["data-zen-mode"] = isZenMode ? "true" : "false";
        rootDiv.Attributes["data-centered-layout"] = isCenteredLayout ? "true" : "false";
        rootDiv.Attributes["data-window-frame"] = IsCustomWindowChromeEnabled
            ? (windowMaximized.Value || windowFullScreen.Value ? "custom-maximized" : "custom")
            : "system";
        rootDiv.Attributes["data-window-active"] = windowActive.Value ? "true" : "false";
        rootDiv.Attributes["data-zoom-level"] = effectiveZoom.ToString("0.##", CultureInfo.InvariantCulture);
        rootDiv.Attributes["data-zoom-scale"] = zoomScale.ToString("0.###", CultureInfo.InvariantCulture);
        return rootDiv;
    }

    internal bool DismissTransientPopupMenusOnUi(bool restoreFocus)
    {
        bool dismissed = false;
        if (IsExplorerOrTabContextMenuOpen)
        {
            CloseExplorerOrTabContextMenuCoreOnUi(restoreFocus);
            dismissed = true;
        }
        if (contextMenu.Peek() is not null)
        {
            CloseEditorContextMenu(restoreFocus);
            dismissed = true;
        }
        if (IsTopMenuOpenOnUi)
        {
            CloseTopMenuOnUi();
            dismissed = true;
        }
        if (manageMenuOpen.Peek())
        {
            CloseManageMenuOnUi();
            dismissed = true;
        }
        return dismissed;
    }

    private void HandleWorkbenchRootPointerDownCaptureOnUi(PointerEvent e)
    {
        if (!DismissTransientPopupMenusOnUi(restoreFocus: true))
            return;
        e.PreventDefault();
        e.StopPropagation();
    }

    partial void AppendCodeActionAndRenameOverlays(NodeList children);
    partial void QueryCodeActionOrRenameOverlayOpen(ref bool isOpen);
}

/// <summary>
/// VS Code Dark Modern editor breadcrumbs bar displaying workspace-relative folder segments,
/// colorful file icon + filename, and the active enclosing symbol path (LSP document symbols or Markdown headings).
/// </summary>
internal sealed partial class BreadcrumbsBar(Workbench owner, EditorTab tab, string caption) : Component
{
    private Workbench owner = owner;
    private EditorTab tab = tab;
    private string caption = caption;
    private string? cachedWorkspaceRoot;
    private string? cachedFilePath;
    private string[] cachedDirSegments = [];

    protected override bool CanAdoptProps(Component other) =>
        other is BreadcrumbsBar b && ReferenceEquals(owner, b.owner) && ReferenceEquals(tab, b.tab);

    protected override void AdoptProps(Component other)
    {
        var next = (BreadcrumbsBar)other;
        owner = next.owner;
        tab = next.tab;
        caption = next.caption;
    }

    protected override Node Build()
    {
        var workspaceRoot = owner.WorkspaceFolderState.Value;
        var symbols = owner.OutlineSymbolsState.Value;

        var items = new NodeList();
        var filePath = tab.Document.Path;
        var fileName = tab.Document.Name;

        if (!string.Equals(cachedWorkspaceRoot, workspaceRoot, StringComparison.Ordinal) ||
            !string.Equals(cachedFilePath, filePath, StringComparison.Ordinal))
        {
            cachedWorkspaceRoot = workspaceRoot;
            cachedFilePath = filePath;
            cachedDirSegments = ResolveRelativeDirectorySegments(workspaceRoot, filePath);
        }
        var dirSegments = cachedDirSegments;
        string runningFolderPath = workspaceRoot;
        for (int i = 0; i < dirSegments.Length; i++)
        {
            var segText = dirSegments[i];
            runningFolderPath = string.IsNullOrWhiteSpace(runningFolderPath)
                ? segText
                : Path.Combine(runningFolderPath, segText);
            var capturedFolderPath = runningFolderPath;
            var segLabel = new Text(segText) { Class = "wb-crumb-seg" };
            segLabel.Attributes["data-slot"] = "breadcrumb-segment";

            var folderBtn = Workbench.ActionButton(
                owner.L("layout.browseSegment", segText),
                "wb-crumb-seg",
                () => owner.OpenBreadcrumbFolderPickerOnUi(capturedFolderPath),
                segLabel);
            folderBtn.Style = "height:20px;padding:0 3px;border-radius:3px;font-size:12px;color:inherit;flex-shrink:0;";
            folderBtn.Attributes["data-slot"] = "breadcrumb-folder";
            folderBtn.Attributes["data-path"] = capturedFolderPath;
            items.Add(folderBtn);
            items.Add(BuildSeparator());
        }

        var fileNodeChildren = new NodeList
        {
            Workbench.FileIcon(fileName),
            new Text(fileName) { Class = "wb-crumb-file-name wb-truncate" },
        };
        if (owner.IsMetadataFile(filePath))
        {
            var metaBadge = new Text("[from metadata]") { Class = "wb-metadata-badge" };
            metaBadge.Attributes["data-slot"] = "breadcrumb-metadata-badge";
            fileNodeChildren.Add(metaBadge);
        }

        var fileNode = Workbench.ActionButton(
            owner.L("layout.gotoSymbolInFile", fileName),
            "wb-crumb-file",
            () => owner.OpenQuickOpenOnUi("@"),
            [.. fileNodeChildren]);
        fileNode.Style = "height:20px;padding:0 4px;border-radius:3px;font-size:12px;min-width:0;flex-shrink:1;";
        fileNode.Attributes["data-slot"] = "breadcrumb-file";
        items.Add(fileNode);

        bool hasMatchingOutline = owner.OutlineDocumentUri is not null &&
            !tab.Session.IsDisposed &&
            string.Equals(
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(owner.OutlineDocumentUri),
                WorkspaceEditTransactionCoordinator.CanonicalUriKey(tab.Session.CanonicalUri),
                StringComparison.Ordinal);

        // Subscribe to tab.CursorLine ONLY when there is an active outline symbol tree or Markdown headings,
        // avoiding full BreadcrumbsBar DOM rebuild + layout on every PageDown/cursor move in plain/large files.
        if (hasMatchingOutline && symbols.Count > 0)
        {
            int cursorLine = Math.Max(1, tab.CursorLine.Value);
            var chain = ResolveEnclosingSymbolChain(symbols, cursorLine);
            for (int i = 0; i < chain.Count; i++)
            {
                var sym = chain[i];
                var (badge, color, _, _) = DocumentSymbolDisplay.DescribeKind(sym.Kind, owner.L);
                var symGlyph = FormatBreadcrumbSymbolGlyph(sym.Kind, badge);
                items.Add(BuildSeparator());
                var symBadge = new Text(symGlyph)
                {
                    Class = "wb-crumb-sym-badge",
                    Style = $"color:{color};",
                };
                symBadge.Attributes["data-slot"] = "breadcrumb-symbol-glyph";
                var symNode = Workbench.ActionButton(
                    owner.L("layout.gotoSymbol", sym.Name),
                    "wb-crumb-symbol",
                    () => owner.OpenQuickOpenOnUi("@"),
                    symBadge,
                    new Text(sym.Name) { Class = "wb-truncate" });
                symNode.Style = "height:20px;padding:0 4px;border-radius:4px;font-size:12px;min-width:0;flex-shrink:1;";
                symNode.Attributes["data-slot"] = "breadcrumb-symbol";
                symNode.Attributes["data-symbol-name"] = sym.Name;
                items.Add(symNode);
            }
        }
        else if (!tab.Session.IsDisposed && string.Equals(tab.Language, "markdown", StringComparison.OrdinalIgnoreCase))
        {
            int cursorLine = Math.Max(1, tab.CursorLine.Value);
            var heading = FindNearestMarkdownHeading(tab.Session.Buffer, cursorLine);
            if (!string.IsNullOrWhiteSpace(heading))
            {
                items.Add(BuildSeparator());
                var mdGlyph = new Text("#") { Class = "wb-crumb-sym-badge", Style = "color:#519aba;" };
                mdGlyph.Attributes["data-slot"] = "breadcrumb-symbol-glyph";
                var mdNode = Workbench.ActionButton(
                    owner.L("layout.gotoHeading", heading),
                    "wb-crumb-symbol",
                    () => owner.OpenQuickOpenOnUi("@"),
                    mdGlyph,
                    new Text(heading!) { Class = "wb-truncate" });
                mdNode.Style = "height:20px;padding:0 4px;border-radius:4px;font-size:12px;min-width:0;flex-shrink:1;";
                mdNode.Attributes["data-slot"] = "breadcrumb-symbol";
                mdNode.Attributes["data-symbol-name"] = heading!;
                items.Add(mdNode);
            }
        }

        if (!string.IsNullOrEmpty(caption))
        {
            items.Add(new Text(caption) { Class = "wb-crumb-caption" });
        }

        var bar = new Div
        {
            Class = "wb-crumbs",
            Children = items,
        };
        bar.Attributes["data-slot"] = "editor-breadcrumbs";
        return bar;
    }

    private static string FormatBreadcrumbSymbolGlyph(int kind, string fallbackBadge) => kind switch
    {
        2 or 3 or 4 or 5 or 19 or 23 => "{}",
        6 or 9 or 12 => "ƒ",
        18 => "[]",
        _ => fallbackBadge,
    };

    private static Node BuildSeparator()
    {
        var sep = new Svg(ArcIcons.ChevronRight)
        {
            Class = "wb-crumb-sep",
            Style = "width:12px;height:12px;flex-shrink:0;pointer-events:none;color:var(--wb-muted);",
        };
        return sep;
    }

    private static string[] ResolveRelativeDirectorySegments(string workspaceRoot, string filePath)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(filePath))
            return [];

        try
        {
            var rel = Path.GetRelativePath(workspaceRoot, filePath);
            if (string.IsNullOrWhiteSpace(rel) || rel.StartsWith("..", StringComparison.Ordinal))
                return [];
            var dir = Path.GetDirectoryName(rel);
            if (string.IsNullOrWhiteSpace(dir) || dir == ".")
                return [];
            return dir.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        }
        catch
        {
            return [];
        }
    }

    private static List<LanguageClientDocumentSymbol> ResolveEnclosingSymbolChain(
        IReadOnlyList<LanguageClientDocumentSymbol> roots,
        int lineNumber)
    {
        var chain = new List<LanguageClientDocumentSymbol>(4);
        CollectEnclosing(roots, lineNumber, chain);
        if (chain.Count == 0 && roots.Count > 0)
        {
            // Fallback to nearest preceding symbol using O(log N) binary search when sorted by StartLineNumber.
            int lo = 0, hi = roots.Count - 1, bestIdx = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (roots[mid].StartLineNumber <= lineNumber)
                {
                    bestIdx = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            if (bestIdx >= 0)
                chain.Add(roots[bestIdx]);
        }
        return chain;

        static void CollectEnclosing(
            IReadOnlyList<LanguageClientDocumentSymbol> list,
            int line,
            List<LanguageClientDocumentSymbol> result)
        {
            int count = list.Count;
            if (count == 0)
                return;

            // O(log N) binary search for the last symbol starting at or before `line`, then verify range.
            if (count >= 16)
            {
                int lo = 0, hi = count - 1, cand = -1;
                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (Math.Max(1, list[mid].StartLineNumber) <= line)
                    {
                        cand = mid;
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }

                if (cand >= 0)
                {
                    var s = list[cand];
                    int start = Math.Max(1, s.StartLineNumber);
                    int end = Math.Max(start, s.EndLineNumber);
                    if (line >= start && line <= end)
                    {
                        result.Add(s);
                        if (s.Children.Count > 0)
                            CollectEnclosing(s.Children, line, result);
                        return;
                    }
                }
            }

            for (int i = 0; i < count; i++)
            {
                var s = list[i];
                int start = Math.Max(1, s.StartLineNumber);
                int end = Math.Max(start, s.EndLineNumber);
                if (line >= start && line <= end)
                {
                    result.Add(s);
                    if (s.Children.Count > 0)
                        CollectEnclosing(s.Children, line, result);
                    return;
                }
            }
        }
    }

    private static string? FindNearestMarkdownHeading(EditorDocument buffer, int cursorLine)
    {
        int maxLine = Math.Min(Math.Max(1, cursorLine), Math.Max(1, buffer.LineCount));
        for (int line = maxLine; line >= 1 && maxLine - line < 400; line--)
        {
            var text = buffer.GetLineContent(line).TrimStart();
            if (text.Length > 1 && text[0] == '#')
            {
                int hashes = 0;
                while (hashes < text.Length && hashes < 6 && text[hashes] == '#')
                    hashes++;
                if (hashes < text.Length && char.IsWhiteSpace(text[hashes]))
                {
                    var title = text[hashes..].Trim();
                    if (title.Length > 0)
                        return title;
                }
            }
        }
        return null;
    }
}
